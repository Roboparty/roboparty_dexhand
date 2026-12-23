using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Services;

namespace RpHand.Studio.Views.Dialogs;

public partial class OtaDialog : Window
{
    private sealed record ChoiceItem<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private sealed record NearbyFirmwareItem(string DisplayName, string FullPath)
    {
        public override string ToString() => DisplayName;
    }

    private static readonly ChoiceItem<(int Arb, int Data, string Preset)>[] RecoveryBaudPresets =
    [
        new("CAN-FD 1M / 5M (默认)", (1_000_000, 5_000_000, "1M 80% + 5M 75% (默认)")),
        new("CAN-FD 1M / 2M", (1_000_000, 2_000_000, "1M 80% + 2M 75%")),
        new("CAN-FD 500k / 2M", (500_000, 2_000_000, "500k 80% + 2M 75%")),
    ];

    private readonly HandController? _controller;
    private readonly OtaEngine _otaEngine = new();
    private readonly StringBuilder _logBuffer = new();
    private FirmwareAudit? _audit;
    private CancellationTokenSource? _flashCts;
    private bool _isFlashing;
    private bool _initializing = true;

    public OtaDialog()
    {
        InitializeComponent();
        SetupStaticControls();
        RefreshDeviceSummary();
        ScanNearbyFirmwareDirectory();
        _initializing = false;
        Closing += OnWindowClosing;
    }

    public OtaDialog(HandController controller)
    {
        _controller = controller;
        InitializeComponent();
        SetupStaticControls();
        RefreshDeviceSummary();
        ScanNearbyFirmwareDirectory();
        _initializing = false;

        _otaEngine.ProgressChanged += OnOtaProgressChanged;
        _otaEngine.LogLine += OnOtaLogLine;
        Closing += OnWindowClosing;
    }

    private void SetupStaticControls()
    {
        CmbRecoverySide.ItemsSource = new ChoiceItem<string>[]
        {
            new("右手 (Right)", "Right"),
            new("左手 (Left)", "Left"),
        };
        string initSide = _controller?.Identity.Direction is "Left" ? "Left" : "Right";
        CmbRecoverySide.SelectedIndex = initSide == "Left" ? 1 : 0;

        int initNode = _controller is not null
            ? (_controller.IsConnected ? _controller.Identity.NodeId : _controller.Config.NodeId)
            : 1;
        SpnRecoveryNode.Value = Math.Clamp(initNode, 1, 127);

        CmbRecoveryBaud.ItemsSource = RecoveryBaudPresets;
        CmbRecoveryBaud.SelectedIndex = 0;

        AppendLogLine("安全提示：请先选择官方原始 .upd 固件包，系统将自动执行文件名、左右手与 SHA-256 安全预检。");
    }

    private void RefreshDeviceSummary()
    {
        if (_controller is null)
        {
            LblDeviceSummary.Text = "设备状态：离线预览（未绑定控制器）";
            LblConnMode.Text = "离线";
            BdgConnMode.Background = SolidColorBrush.Parse("#475569");
            return;
        }

        var id = _controller.Identity;
        if (id.Connected)
        {
            LblDeviceSummary.Text =
                $"{id.HandModel} | 手别: {id.Direction} | 当前固件: {id.FirmwareVersion} | Node ID: {id.NodeId} | SN: {id.SerialNumber}";
            if (id.IsDryRun)
            {
                LblConnMode.Text = "DryRun 仿真";
                BdgConnMode.Background = SolidColorBrush.Parse("#2563EB");
            }
            else
            {
                LblConnMode.Text = "CAN-FD 真机在线";
                BdgConnMode.Background = SolidColorBrush.Parse("#059669");
            }
        }
        else
        {
            LblDeviceSummary.Text =
                $"未连接在线设备 (预设 Node {_controller.Config.NodeId}) — 可勾选 Recovery Mode 执行 Bootloader 救砖恢复。";
            LblConnMode.Text = "未连接";
            BdgConnMode.Background = SolidColorBrush.Parse("#DC2626");
        }
    }

    private void ScanNearbyFirmwareDirectory()
    {
        var found = new List<NearbyFirmwareItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var candidateDirs = new List<string>();
            string? dir = AppContext.BaseDirectory;
            for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(dir); depth++)
            {
                candidateDirs.Add(Path.Combine(dir, "firmware"));
                candidateDirs.Add(Path.Combine(dir, "assets", "firmware"));
                dir = Directory.GetParent(dir)?.FullName;
            }

            foreach (string folder in candidateDirs)
            {
                if (!Directory.Exists(folder))
                    continue;
                foreach (string file in Directory.EnumerateFiles(folder, "*.upd", SearchOption.TopDirectoryOnly))
                {
                    string full = Path.GetFullPath(file);
                    if (seen.Add(full))
                        found.Add(new NearbyFirmwareItem($"{Path.GetFileName(full)}  ({Path.GetDirectoryName(full)})", full));
                }
            }
        }
        catch
        {
            // Ignore unreadable directories during best-effort scan
        }

        if (found.Count > 0)
        {
            PnlNearbyFirmware.IsVisible = true;
            CmbNearbyFirmware.ItemsSource = found;
        }
    }

    private void OnNearbyFirmwareSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
            return;
        if (CmbNearbyFirmware.SelectedItem is NearbyFirmwareItem item)
        {
            TxtFirmwarePath.Text = item.FullPath;
            RunAudit();
        }
    }

    private async void OnBrowseFirmwareClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
            return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 DH116S 官方 OTA 固件 (.upd)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("DH116S Firmware (*.upd)") { Patterns = ["*.upd"] },
                FilePickerFileTypes.All,
            ],
        });

        if (files.Count == 0)
            return;

        string? localPath = files[0].TryGetLocalPath() ?? files[0].Path.LocalPath;
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            TxtFirmwarePath.Text = localPath;
            RunAudit();
        }
    }

    private void OnFirmwarePathTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_initializing || _isFlashing)
            return;
        RunAudit();
    }

    private void OnOptionCheckChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;
        UpdateExpertWarning();
        RunAudit();
    }

    private void OnRecoveryModeChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;
        bool rec = ChkRecoveryMode.IsChecked == true;
        PnlRecoveryParams.IsVisible = rec;
        UpdateExpertWarning();
        RunAudit();
    }

    private void OnRecoveryParamChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
            return;
        if (sender == CmbRecoverySide && _controller is { IsConnected: false })
        {
            string side = (CmbRecoverySide.SelectedItem as ChoiceItem<string>)?.Value ?? "Right";
            SpnRecoveryNode.Value = side == "Left" ? 2 : 1;
        }
        RunAudit();
    }

    private void OnRecoveryNodeChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_initializing)
            return;
        RunAudit();
    }

    private void UpdateExpertWarning()
    {
        bool force = ChkForceFlash.IsChecked == true;
        bool recovery = ChkRecoveryMode.IsChecked == true;
        if (!force && !recovery)
        {
            LblExpertWarning.IsVisible = false;
            return;
        }

        var parts = new List<string>();
        if (force)
            parts.Add("⚠ 已开启 Force Flash：允许同版本重刷或版本降级（左右手与原始文件名硬校验仍强制启用）。");
        if (recovery)
            parts.Add("⚠ 已开启 Recovery 救砖模式：将跳过 App SDO 版本读取，直接连接 Bootloader，请务必人工核对物理手别与 Node ID！");

        LblExpertWarning.Text = string.Join("\n", parts);
        LblExpertWarning.IsVisible = true;
    }

    private void RunAudit()
    {
        string path = (TxtFirmwarePath.Text ?? string.Empty).Trim();
        PnlAuditMessages.Children.Clear();

        if (string.IsNullOrEmpty(path))
        {
            _audit = null;
            LblAuditVerdict.Text = "待选择固件";
            BdgAuditVerdict.Background = SolidColorBrush.Parse("#475569");
            LblAuditSide.Text = "--";
            LblAuditVersion.Text = "--";
            LblSideGate.Text = "--";
            LblVersionGate.Text = "--";
            LblAuditSha.Text = "--";
            BdgChecksum.IsVisible = false;
            BtnStartOta.IsEnabled = false;
            LblOtaStatus.Text = "请选择官方 .upd 固件以执行安全预检。";
            LblOtaStatus.Foreground = SolidColorBrush.Parse("#64748B");
            return;
        }

        string devDir = _controller?.Identity.Direction ?? "Unknown";
        string devFw = _controller?.Identity.FirmwareVersion ?? "--";
        bool recovery = ChkRecoveryMode.IsChecked == true;
        string recSide = (CmbRecoverySide.SelectedItem as ChoiceItem<string>)?.Value ?? "Right";
        bool force = ChkForceFlash.IsChecked == true;

        var audit = OtaEngine.AuditFirmwareFile(
            filePath: path,
            deviceDirection: devDir,
            deviceFirmware: devFw,
            recoveryMode: recovery,
            recoverySide: recSide,
            forceFlash: force);

        _audit = audit;

        LblAuditSide.Text = $"{audit.Side} ({audit.SizeBytes:N0} Bytes)";
        LblAuditVersion.Text = audit.Version;
        LblAuditSha.Text = string.IsNullOrEmpty(audit.Sha256)
            ? "--"
            : (audit.Sha256.Length > 32 ? audit.Sha256[..32] + "..." : audit.Sha256);

        BdgChecksum.IsVisible = !string.IsNullOrEmpty(audit.Sha256);
        if (audit.ChecksumVerified)
        {
            BdgChecksum.Background = SolidColorBrush.Parse("#059669");
            LblChecksumBadge.Text = "已知官方 SHA-256 校验通过";
        }
        else if (audit.Errors.Any(err => err.Contains("SHA-256", StringComparison.OrdinalIgnoreCase)))
        {
            BdgChecksum.Background = SolidColorBrush.Parse("#DC2626");
            LblChecksumBadge.Text = "SHA-256 校验失败";
        }
        else
        {
            BdgChecksum.Background = SolidColorBrush.Parse("#D97706");
            LblChecksumBadge.Text = "非内置已知版本 (需人工核对)";
        }

        // Side Match Gate display
        string targetCompareSide = recovery ? recSide : devDir;
        bool sideBlocked = audit.Errors.Any(err => err.Contains("左右手", StringComparison.Ordinal));
        if (sideBlocked)
        {
            LblSideGate.Text = $"✕ 不匹配 ({audit.Side} ≠ {targetCompareSide})";
            LblSideGate.Foreground = SolidColorBrush.Parse("#DC2626");
        }
        else if (audit.Side is "Right" or "Left")
        {
            LblSideGate.Text = $"✓ 通过 ({audit.Side})";
            LblSideGate.Foreground = SolidColorBrush.Parse("#059669");
        }
        else
        {
            LblSideGate.Text = "✕ 文件名未识别";
            LblSideGate.Foreground = SolidColorBrush.Parse("#DC2626");
        }

        // Downgrade / Reflash Gate display
        bool versionBlocked = audit.Errors.Any(err =>
            err.Contains("降级", StringComparison.Ordinal) ||
            err.Contains("固件版本", StringComparison.Ordinal));
        if (versionBlocked)
        {
            LblVersionGate.Text = "✕ 拦截";
            LblVersionGate.Foreground = SolidColorBrush.Parse("#DC2626");
        }
        else if (recovery)
        {
            LblVersionGate.Text = "跳过 (Recovery)";
            LblVersionGate.Foreground = SolidColorBrush.Parse("#D97706");
        }
        else if (force)
        {
            LblVersionGate.Text = "强制放行 (Force)";
            LblVersionGate.Foreground = SolidColorBrush.Parse("#D97706");
        }
        else
        {
            LblVersionGate.Text = $"✓ 通过 ({devFw} → {audit.Version})";
            LblVersionGate.Foreground = SolidColorBrush.Parse("#059669");
        }

        foreach (string w in audit.Warnings)
        {
            PnlAuditMessages.Children.Add(new TextBlock
            {
                Text = $"[WARN] {w}",
                FontSize = 11.5,
                Foreground = SolidColorBrush.Parse("#D97706"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        foreach (string err in audit.Errors)
        {
            PnlAuditMessages.Children.Add(new TextBlock
            {
                Text = $"[BLOCK] {err}",
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = SolidColorBrush.Parse("#DC2626"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (audit.Ok)
        {
            LblAuditVerdict.Text = "✓ 预检通过 · 就绪";
            BdgAuditVerdict.Background = SolidColorBrush.Parse("#059669");
            LblOtaStatus.Text = "安全预检通过：可点击「开始安全刷写」。";
            LblOtaStatus.Foreground = SolidColorBrush.Parse("#059669");
        }
        else
        {
            LblAuditVerdict.Text = "✕ 门禁拦截 · 禁止刷写";
            BdgAuditVerdict.Background = SolidColorBrush.Parse("#DC2626");
            LblOtaStatus.Text = "安全预检未通过，请先修复上方红色拦截项。";
            LblOtaStatus.Foreground = SolidColorBrush.Parse("#DC2626");
        }

        bool canFlash = audit.Ok &&
                        !_isFlashing &&
                        _controller is not null &&
                        (_controller.IsConnected || (recovery && _controller.SdkAvailable));
        BtnStartOta.IsEnabled = canFlash;
    }

    private async Task<(bool Ok, string Message)> PrepareRecoveryTransportAsync()
    {
        if (_controller is null)
            return (false, "控制器未初始化");

        var cfg = _controller.Config;
        cfg.NodeId = Math.Clamp((int)(SpnRecoveryNode.Value ?? 1m), 1, 127);
        if (CmbRecoveryBaud.SelectedItem is ChoiceItem<(int Arb, int Data, string Preset)> baudItem)
        {
            cfg.Bitrate = baudItem.Value.Arb;
            cfg.DataBitrate = baudItem.Value.Data;
            cfg.SamplePointPreset = baudItem.Value.Preset;
        }

        if (_controller.IsConnected && _controller.IsDryRun)
            return (true, $"DryRun 仿真恢复通道 (Node {cfg.NodeId})");

        if (_controller.IsConnected && !_controller.IsDryRun && !string.IsNullOrWhiteSpace(cfg.Serial))
            return (true, $"USB:{cfg.Serial} | Node {cfg.NodeId} | {HandConstants.FormatBaudPair(cfg.Bitrate, cfg.DataBitrate)}");

        if (OperatingSystem.IsWindows())
        {
            cfg.Backend = "gsusb";
            var adapters = await Task.Run(() => _controller.EnumerateAdapters());
            var free = adapters.Where(a => a.Backend == "gsusb" && !a.Busy).ToList();
            var chosen = free.FirstOrDefault(a => string.Equals(a.Identifier, cfg.Serial, StringComparison.OrdinalIgnoreCase))
                         ?? free.FirstOrDefault();
            if (chosen is null)
                return (false, "未找到空闲的 USB CAN-FD 适配器（请检查连接或先关闭占用软件）。");
            cfg.Serial = chosen.Identifier;
            return (true, $"USB:{cfg.Serial} | Node {cfg.NodeId} | {HandConstants.FormatBaudPair(cfg.Bitrate, cfg.DataBitrate)}");
        }

        if (cfg.Backend == "dryrun")
            cfg.Backend = "socketcan";
        return (true, $"{cfg.Interface} | Node {cfg.NodeId}");
    }

    private async void OnStartOtaClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || _audit is null || !_audit.Ok || _isFlashing)
            return;

        bool recovery = ChkRecoveryMode.IsChecked == true;
        string modeDesc = _controller.IsDryRun
            ? "DryRun 仿真 OTA 演练"
            : (recovery ? "Bootloader Recovery 救砖刷写" : "真实 CAN-FD 固件刷写");

        string shaShort = _audit.Sha256.Length >= 24 ? _audit.Sha256[..24] + "..." : _audit.Sha256;
        bool confirmed = await ShowConfirmAsync(
            $"安全二次确认 — {modeDesc}",
            $"即将执行 {modeDesc}：\n" +
            $"  目标文件：{_audit.Filename}\n" +
            $"  目标手别：{_audit.Side} | 目标版本：{_audit.Version}\n" +
            $"  SHA-256 ：{shaShort}\n\n" +
            "刷写期间严禁断电、拔出 CAN-FD 适配器或关闭软件，是否确认继续？",
            "确认开始刷写");
        if (!confirmed)
            return;

        if (recovery)
        {
            var (okRec, recMsg) = await PrepareRecoveryTransportAsync();
            if (!okRec)
            {
                AppendLogLine($"[ERROR] Recovery 通道未就绪：{recMsg}");
                LblOtaStatus.Text = $"Recovery 通道未就绪：{recMsg}";
                LblOtaStatus.Foreground = SolidColorBrush.Parse("#DC2626");
                return;
            }
            AppendLogLine($"[Recovery] 已就绪传输通道：{recMsg}");
        }
        else if (_controller.IsConnected)
        {
            await Task.Run(() => _controller.StopMotion());
        }

        SetFlashingUiState(true);
        PrgOta.Value = 0;
        TxtAuditLogPath.Text = string.Empty;
        BtnCopyAuditPath.IsEnabled = false;
        AppendLogLine($"--- [{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}] 开始执行 {modeDesc} ---");

        _flashCts?.Dispose();
        _flashCts = new CancellationTokenSource();

        try
        {
            string appDir = Path.GetDirectoryName(Services.StudioSettings.GetSettingsPath()) ?? AppContext.BaseDirectory;
            string otaLogDir = Path.Combine(appDir, "logs");
            var result = await _otaEngine.FlashAsync(_controller, _audit, recoveryMode: recovery, logDir: otaLogDir, ct: _flashCts.Token);

            AppendLogLine($"\n{result.Summary}\n审计日志: {result.JsonlPath}");
            TxtAuditLogPath.Text = result.JsonlPath;
            BtnCopyAuditPath.IsEnabled = !string.IsNullOrWhiteSpace(result.JsonlPath);

            string firstLine = result.Summary.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? result.Summary;
            _controller.EmitLog(result.Ok ? "INFO" : "ERROR", $"[OTA] {firstLine} | 日志: {result.JsonlPath}");

            if (!_controller.IsDryRun)
            {
                bool transportDead = !_controller.NativeTransport.IsConnected;
                if (result.Ok || recovery || (_controller.IsConnected && transportDead))
                    await _controller.DisconnectDeviceAsync();
            }

            if (result.Ok)
                PrgOta.Value = 100;

            LblOtaStatus.Text = result.Ok ? "OTA 刷写完成（请重新上电或重新连接核验新版本）。" : "OTA 刷写失败或已中止，请查阅日志。";
            LblOtaStatus.Foreground = SolidColorBrush.Parse(result.Ok ? "#059669" : "#DC2626");
        }
        catch (Exception ex)
        {
            AppendLogLine($"[ERROR] OTA 执行异常: {ex.Message}");
            LblOtaStatus.Text = $"OTA 执行异常: {ex.Message}";
            LblOtaStatus.Foreground = SolidColorBrush.Parse("#DC2626");
        }
        finally
        {
            SetFlashingUiState(false);
            RefreshDeviceSummary();
            RunAudit();
        }
    }

    private void OnAbortOtaClick(object? sender, RoutedEventArgs e)
    {
        if (!_isFlashing || _flashCts is null)
            return;
        _flashCts.Cancel();
        BtnAbortOta.IsEnabled = false;
        LblOtaStatus.Text = "正在请求中止 OTA 刷写...";
        LblOtaStatus.Foreground = SolidColorBrush.Parse("#D97706");
        AppendLogLine("[WARN] 用户请求中止 OTA...");
    }

    private void SetFlashingUiState(bool flashing)
    {
        _isFlashing = flashing;
        BtnStartOta.IsEnabled = !flashing && (_audit?.Ok == true);
        BtnAbortOta.IsEnabled = flashing;
        BtnClose.IsEnabled = !flashing;
        BtnBrowseFirmware.IsEnabled = !flashing;
        TxtFirmwarePath.IsEnabled = !flashing;
        CmbNearbyFirmware.IsEnabled = !flashing;
        ChkForceFlash.IsEnabled = !flashing;
        ChkRecoveryMode.IsEnabled = !flashing;
        CmbRecoverySide.IsEnabled = !flashing;
        SpnRecoveryNode.IsEnabled = !flashing;
        CmbRecoveryBaud.IsEnabled = !flashing;
    }

    private void OnOtaProgressChanged(object? sender, (int Percent, string Status) e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            PrgOta.Value = Math.Clamp(e.Percent, 0, 100);
            LblOtaStatus.Text = e.Status;
            LblOtaStatus.Foreground = SolidColorBrush.Parse("#1D4ED8");
        });
    }

    private void OnOtaLogLine(object? sender, string line)
    {
        Dispatcher.UIThread.Post(() => AppendLogLine(line));
    }

    private void AppendLogLine(string line)
    {
        if (_logBuffer.Length > 0)
            _logBuffer.AppendLine();
        _logBuffer.Append(line);
        string text = _logBuffer.ToString();
        TxtOtaLog.Text = text;
        TxtOtaLog.CaretIndex = text.Length;
    }

    private async void OnCopyAuditPathClick(object? sender, RoutedEventArgs e)
    {
        string path = TxtAuditLogPath.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(path);
            LblOtaStatus.Text = "已复制 JSONL 审计日志路径到剪贴板。";
            LblOtaStatus.Foreground = SolidColorBrush.Parse("#059669");
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_isFlashing)
        {
            e.Cancel = true;
            LblOtaStatus.Text = "OTA 正在刷写中，禁止关闭窗口！如需停止请先点击「中止刷写」。";
            LblOtaStatus.Foreground = SolidColorBrush.Parse("#DC2626");
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _otaEngine.ProgressChanged -= OnOtaProgressChanged;
        _otaEngine.LogLine -= OnOtaLogLine;
        _flashCts?.Cancel();
        _flashCts?.Dispose();
        _flashCts = null;
        base.OnClosed(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (!_isFlashing)
            Close();
    }

    private async Task<bool> ShowConfirmAsync(string title, string message, string confirmText)
    {
        var win = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
        };

        bool accepted = false;
        var btnOk = new Button
        {
            Content = confirmText,
            MinWidth = 100,
            IsDefault = true,
        };
        btnOk.Classes.Add("WarningBtn");
        btnOk.Click += (_, _) =>
        {
            accepted = true;
            win.Close();
        };

        var btnCancel = new Button
        {
            Content = "取消",
            MinWidth = 80,
            IsCancel = true,
        };
        btnCancel.Click += (_, _) => win.Close();

        win.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 20,
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { btnOk, btnCancel },
                },
            },
        };

        await win.ShowDialog(this);
        return accepted;
    }
}
