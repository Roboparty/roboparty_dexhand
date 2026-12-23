using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Services;
using RpHand.Studio.Services;

namespace RpHand.Studio.Views.Dialogs;

public partial class SettingsDialog : Window
{
    private sealed record ChoiceItem<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private static readonly ChoiceItem<string>[] ThemeChoices =
    [
        new("Modern Blue", "modern_blue"),
        new("Modern Light", "modern_light"),
        new("Modern Dark", "modern_dark"),
    ];

    private static readonly ChoiceItem<string>[] LanguageChoices =
    [
        new("中文 (zh_CN)", "zh_CN"),
        new("English (en)", "en"),
    ];

    private static readonly ChoiceItem<(int Arb, int Data)>[] BaudPresets =
    [
        new("CAN-FD 1M / 5M (默认)", (1_000_000, 5_000_000)),
        new("CAN-FD 1M / 2M", (1_000_000, 2_000_000)),
        new("CAN-FD 500k / 2M", (500_000, 2_000_000)),
        new("标准 CAN 1M", (1_000_000, 1_000_000)),
        new("标准 CAN 500k", (500_000, 500_000)),
    ];

    private static readonly string[] SamplePointPresets =
    [
        "1M 80% + 5M 75% (默认)",
        "1M 80% + 2M 75%",
        "1M 75% + 5M 75%",
    ];

    private static readonly ChoiceItem<int>[] FeedbackRatePresets =
    [
        new("50 Hz (默认 div=20)", 20),
        new("100 Hz (div=10)", 10),
        new("25 Hz (div=40)", 40),
        new("10 Hz (div=100)", 100),
    ];

    private readonly HandController? _controller;
    private readonly StudioSettings? _settings;
    private bool _initializing = true;
    private bool _driveOpBusy;

    public event EventHandler<string>? ThemeChanged;
    public event EventHandler<string>? LanguageChanged;

    public SettingsDialog()
    {
        InitializeComponent();
        PopulateControls(new StudioSettings(), controller: null);
        _initializing = false;
    }

    public SettingsDialog(HandController controller, StudioSettings settings)
    {
        _controller = controller;
        _settings = settings;
        InitializeComponent();
        PopulateControls(settings, controller);
        _initializing = false;

        if (controller.IsConnected)
            _ = ReadDriveParamsAsync();
    }

    private void PopulateControls(StudioSettings s, HandController? controller)
    {
        CmbTheme.ItemsSource = ThemeChoices;
        SelectChoice(CmbTheme, s.Theme, 0);

        CmbLanguage.ItemsSource = LanguageChoices;
        SelectChoice(CmbLanguage, LocalizationService.NormalizeLanguage(s.Language), 0);

        ChkFrameLog.IsChecked = controller?.FrameLogEnabled ?? true;

        CmbBaud.ItemsSource = BaudPresets;
        SelectChoice(CmbBaud, (s.Bitrate, s.DataBitrate), 0);

        CmbSamplePoint.ItemsSource = SamplePointPresets;
        int spIdx = Array.FindIndex(SamplePointPresets, x => string.Equals(x, s.SamplePointPreset, StringComparison.Ordinal));
        CmbSamplePoint.SelectedIndex = spIdx >= 0 ? spIdx : 0;
        UpdateSamplePointLabel();

        CmbFeedbackRate.ItemsSource = FeedbackRatePresets;
        SelectChoice(CmbFeedbackRate, s.FeedbackDivider, 0);

        SpnDefaultSpeed.Minimum = HandConstants.SpeedMin;
        SpnDefaultSpeed.Maximum = HandConstants.SpeedMax;
        int initSpeed = controller is not null ? controller.Speed : s.DefaultSpeed;
        SpnDefaultSpeed.Value = Math.Clamp(initSpeed, HandConstants.SpeedMin, HandConstants.SpeedMax);

        SpnDefaultCurrent.Minimum = HandConstants.CurrentMin;
        SpnDefaultCurrent.Maximum = HandConstants.CurrentMax;
        int initCurrent = controller is not null ? controller.CurrentLimit : s.DefaultCurrentLimit;
        SpnDefaultCurrent.Value = Math.Clamp(initCurrent, HandConstants.CurrentMin, HandConstants.CurrentMax);

        ChkAngleConversion.IsChecked = controller is not null ? controller.AngleConversion : s.AngleConversion;
        ChkSafeCurrent.IsChecked = controller is not null ? controller.SafeCurrentEnable : s.SafeCurrentEnable;

        // Drive SDO Tab
        CmbDriveBaud.ItemsSource = BaudPresets;
        SelectChoice(CmbDriveBaud, (s.Bitrate, s.DataBitrate), 0);
        int initDriveNode = controller is { IsConnected: true } ? controller.Identity.NodeId : s.NodeId;
        SpnDriveNodeId.Value = Math.Clamp(initDriveNode, 1, 127);
        SpnHomingCurrent.Value = 100;

        bool connected = controller?.IsConnected == true;
        SetDriveControlsEnabled(connected);
        LblDriveSummary.Text = connected
            ? $"已连接 ({controller!.Identity.HandModel} / {controller.Identity.Direction} / Node {controller.Identity.NodeId})：可在线读写驱动器 SDO 参数。"
            : "未连接设备：请先连接真机或 DryRun 仿真设备后，再执行驱动器 SDO 在线读写。";
    }

    private void SetDriveControlsEnabled(bool enabled)
    {
        bool canInteract = enabled && !_driveOpBusy;
        BtnReadDrive.IsEnabled = canInteract;
        SpnDriveNodeId.IsEnabled = canInteract;
        ChkSaveNodeEeprom.IsEnabled = canInteract;
        BtnWriteNodeId.IsEnabled = canInteract;
        CmbDriveBaud.IsEnabled = canInteract;
        ChkSaveBaudEeprom.IsEnabled = canInteract;
        BtnWriteBaud.IsEnabled = canInteract;
        SpnHomingCurrent.IsEnabled = canInteract;
        ChkSaveHomingEeprom.IsEnabled = canInteract;
        BtnWriteHomingCurrent.IsEnabled = canInteract;
    }

    private static void SelectChoice<T>(ComboBox combo, T value, int fallbackIndex)
    {
        if (combo.ItemsSource is IEnumerable<ChoiceItem<T>> items)
        {
            int idx = 0;
            foreach (var item in items)
            {
                if (EqualityComparer<T>.Default.Equals(item.Value, value))
                {
                    combo.SelectedIndex = idx;
                    return;
                }
                idx++;
            }
        }
        combo.SelectedIndex = fallbackIndex;
    }

    private void UpdateSamplePointLabel()
    {
        string preset = CmbSamplePoint.SelectedItem as string ?? SamplePointPresets[0];
        var (arb, data) = HandConstants.ParseSamplePointPreset(preset);
        LblSamplePointParsed.Text = $"仲裁段采样点 {arb * 100:F0}% · 数据段采样点 {data * 100:F0}%";
    }

    private void OnSamplePointChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateSamplePointLabel();
    }

    private void OnThemeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
            return;
        if (CmbTheme.SelectedItem is ChoiceItem<string> chosen)
        {
            if (_settings is not null)
            {
                _settings.Theme = chosen.Value;
                _settings.Save();
            }
            ThemeChanged?.Invoke(this, chosen.Value);
        }
    }

    private void OnLanguageSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
            return;
        if (CmbLanguage.SelectedItem is ChoiceItem<string> chosen)
        {
            string normalized = LocalizationService.Instance.SetLanguage(chosen.Value);
            if (_settings is not null)
            {
                _settings.Language = normalized;
                _settings.Save();
            }
            LanguageChanged?.Invoke(this, normalized);
        }
    }

    private void OnReadDriveClick(object? sender, RoutedEventArgs e)
    {
        _ = ReadDriveParamsAsync();
    }

    private async Task ReadDriveParamsAsync()
    {
        if (_controller is null || !_controller.IsConnected || _driveOpBusy)
            return;

        _driveOpBusy = true;
        SetDriveControlsEnabled(true);
        LblDriveOpStatus.Text = "正在读取驱动器 SDO 参数 (0x201D:11~13, 0x200C:12)...";
        LblDriveOpStatus.Foreground = SolidColorBrush.Parse("#1D4ED8");

        try
        {
            var vals = await Task.Run(() => _controller.ReadDriveCommParams());
            Dispatcher.UIThread.Post(() =>
            {
                vals.TryGetValue("node_id", out int? nodeId);
                vals.TryGetValue("arb_kbps", out int? arbKbps);
                vals.TryGetValue("data_kbps", out int? dataKbps);
                vals.TryGetValue("homing_current", out int? homingCur);

                if (nodeId is >= 1 and <= 127)
                    SpnDriveNodeId.Value = nodeId.Value;

                if (arbKbps is > 0 && dataKbps is > 0)
                {
                    var pair = (arbKbps.Value * 1000, dataKbps.Value * 1000);
                    int idx = Array.FindIndex(BaudPresets, b => b.Value == pair);
                    if (idx >= 0)
                        CmbDriveBaud.SelectedIndex = idx;
                }

                if (homingCur is >= 10 and <= 200)
                    SpnHomingCurrent.Value = homingCur.Value;

                string nodeTxt = nodeId?.ToString() ?? "--";
                string baudTxt = (arbKbps.HasValue && dataKbps.HasValue) ? $"{arbKbps}k/{dataKbps}k" : "--";
                string curTxt = homingCur?.ToString() ?? "--";
                LblDriveSummary.Text = $"当前驱动器实测：Node ID={nodeTxt} | 波特率={baudTxt} | 回零电流={curTxt}";
                LblDriveOpStatus.Text = "驱动器 SDO 参数读取完成。";
                LblDriveOpStatus.Foreground = SolidColorBrush.Parse("#059669");
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                LblDriveOpStatus.Text = $"读取驱动器参数异常: {ex.Message}";
                LblDriveOpStatus.Foreground = SolidColorBrush.Parse("#DC2626");
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                _driveOpBusy = false;
                SetDriveControlsEnabled(_controller?.IsConnected == true);
            });
        }
    }

    private async void OnWriteNodeIdClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_controller.IsConnected || _driveOpBusy)
            return;

        int newNodeId = Math.Clamp((int)(SpnDriveNodeId.Value ?? 1m), 1, 127);
        bool saveEeprom = ChkSaveNodeEeprom.IsChecked == true;

        bool confirmed = await ShowConfirmAsync(
            "确认写入驱动器节点号",
            $"即将把驱动器 CAN Node ID (P50.16) 修改为 {newNodeId}" +
            (saveEeprom ? " 并固化至 EEPROM。" : "（仅 RAM 临时写入，未勾选 EEPROM 固化）。") +
            "\n请牢记新节点号，灵巧手重新上电后生效。是否继续？",
            "确认写入",
            isWarning: true);
        if (!confirmed)
            return;

        _driveOpBusy = true;
        SetDriveControlsEnabled(true);
        LblDriveOpStatus.Text = $"正在写入驱动器 Node ID={newNodeId}...";
        LblDriveOpStatus.Foreground = SolidColorBrush.Parse("#1D4ED8");

        try
        {
            bool ok = await Task.Run(() => _controller.WriteDriveNodeId(newNodeId, saveEeprom));
            Dispatcher.UIThread.Post(() =>
            {
                LblDriveOpStatus.Text = ok
                    ? $"Node ID={newNodeId} 写入{(saveEeprom ? "并固化 EEPROM " : "")}成功（请重上电生效）。"
                    : "写入驱动器节点号失败，请查看运行日志。";
                LblDriveOpStatus.Foreground = SolidColorBrush.Parse(ok ? "#059669" : "#DC2626");
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                LblDriveOpStatus.Text = $"写入节点号异常: {ex.Message}";
                LblDriveOpStatus.Foreground = SolidColorBrush.Parse("#DC2626");
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                _driveOpBusy = false;
                SetDriveControlsEnabled(_controller?.IsConnected == true);
            });
        }
    }

    private async void OnWriteBaudClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_controller.IsConnected || _driveOpBusy)
            return;

        var (arb, data) = (CmbDriveBaud.SelectedItem as ChoiceItem<(int Arb, int Data)>)?.Value ?? (1_000_000, 5_000_000);
        bool saveEeprom = ChkSaveBaudEeprom.IsChecked == true;
        string pairTxt = HandConstants.FormatBaudPair(arb, data);

        bool confirmed = await ShowConfirmAsync(
            "确认写入驱动器波特率",
            $"即将把驱动器 CAN-FD 波特率 (P50.17/18) 修改为 {pairTxt}" +
            (saveEeprom ? " 并固化至 EEPROM。" : "（未勾选 EEPROM 固化）。") +
            "\n重上电后需在连接对话框同步选择相同波特率重连。是否继续？",
            "确认写入",
            isWarning: true);
        if (!confirmed)
            return;

        _driveOpBusy = true;
        SetDriveControlsEnabled(true);
        LblDriveOpStatus.Text = $"正在写入驱动器波特率 {pairTxt}...";
        LblDriveOpStatus.Foreground = SolidColorBrush.Parse("#1D4ED8");

        try
        {
            bool ok = await Task.Run(() => _controller.WriteDriveBaudrate(arb, data, saveEeprom));
            Dispatcher.UIThread.Post(() =>
            {
                LblDriveOpStatus.Text = ok
                    ? $"波特率 {pairTxt} 写入{(saveEeprom ? "并固化 EEPROM " : "")}成功（请重上电生效）。"
                    : "写入驱动器波特率失败，请查看运行日志。";
                LblDriveOpStatus.Foreground = SolidColorBrush.Parse(ok ? "#059669" : "#DC2626");
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                LblDriveOpStatus.Text = $"写入波特率异常: {ex.Message}";
                LblDriveOpStatus.Foreground = SolidColorBrush.Parse("#DC2626");
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                _driveOpBusy = false;
                SetDriveControlsEnabled(_controller?.IsConnected == true);
            });
        }
    }

    private async void OnWriteHomingCurrentClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_controller.IsConnected || _driveOpBusy)
            return;

        int val = Math.Clamp((int)(SpnHomingCurrent.Value ?? 100m), 10, 200);
        bool saveEeprom = ChkSaveHomingEeprom.IsChecked == true;

        if (saveEeprom)
        {
            bool confirmed = await ShowConfirmAsync(
                "确认固化回零电流",
                $"即将把 6 轴回零电流 (P32.17) 设为 {val} 并固化至 EEPROM。是否继续？",
                "确认写入",
                isWarning: true);
            if (!confirmed)
                return;
        }

        _driveOpBusy = true;
        SetDriveControlsEnabled(true);
        LblDriveOpStatus.Text = $"正在写入 6 轴回零电流 = {val}...";
        LblDriveOpStatus.Foreground = SolidColorBrush.Parse("#1D4ED8");

        try
        {
            bool ok = await Task.Run(() => _controller.WriteHomingCurrent(val, saveEeprom));
            Dispatcher.UIThread.Post(() =>
            {
                LblDriveOpStatus.Text = ok
                    ? $"已将 6 轴回零电流 (P32.17) 设为 {val}{(saveEeprom ? " 并固化 EEPROM" : "")}。"
                    : "写入回零电流失败，请查看运行日志。";
                LblDriveOpStatus.Foreground = SolidColorBrush.Parse(ok ? "#059669" : "#DC2626");
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                LblDriveOpStatus.Text = $"写入回零电流异常: {ex.Message}";
                LblDriveOpStatus.Foreground = SolidColorBrush.Parse("#DC2626");
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                _driveOpBusy = false;
                SetDriveControlsEnabled(_controller?.IsConnected == true);
            });
        }
    }

    private void OnSaveAndCloseClick(object? sender, RoutedEventArgs e)
    {
        var (arb, data) = (CmbBaud.SelectedItem as ChoiceItem<(int Arb, int Data)>)?.Value ?? (1_000_000, 5_000_000);
        string spPreset = CmbSamplePoint.SelectedItem as string ?? SamplePointPresets[0];
        int feedbackDiv = (CmbFeedbackRate.SelectedItem as ChoiceItem<int>)?.Value ?? 20;
        int defSpeed = Math.Clamp((int)(SpnDefaultSpeed.Value ?? HandConstants.DefaultSpeed), HandConstants.SpeedMin, HandConstants.SpeedMax);
        int defCurrent = Math.Clamp((int)(SpnDefaultCurrent.Value ?? HandConstants.DefaultCurrentLimit), HandConstants.CurrentMin, HandConstants.CurrentMax);
        bool angleConv = ChkAngleConversion.IsChecked == true;
        bool safeCur = ChkSafeCurrent.IsChecked == true;
        bool frameLog = ChkFrameLog.IsChecked == true;
        string theme = (CmbTheme.SelectedItem as ChoiceItem<string>)?.Value ?? "modern_blue";
        string lang = (CmbLanguage.SelectedItem as ChoiceItem<string>)?.Value ?? "zh_CN";

        if (_settings is not null)
        {
            _settings.Theme = theme;
            _settings.Language = lang;
            _settings.Bitrate = arb;
            _settings.DataBitrate = data;
            _settings.SamplePointPreset = spPreset;
            _settings.FeedbackDivider = feedbackDiv;
            _settings.DefaultSpeed = defSpeed;
            _settings.DefaultCurrentLimit = defCurrent;
            _settings.AngleConversion = angleConv;
            _settings.SafeCurrentEnable = safeCur;
            _settings.FrameLogEnabled = frameLog;
            _settings.Save();
        }

        if (_controller is not null)
        {
            _controller.UpdateCommSettings(arb, data, spPreset);
            _controller.SetFrameLogEnabled(frameLog);
            _controller.SetAngleConversion(angleConv);
            _controller.SetSafeCurrentEnable(safeCur);
            _controller.SetFeedbackDivider(feedbackDiv);
            if (_controller.Speed != defSpeed || _controller.CurrentLimit != defCurrent)
                _controller.SetMotionParams(defSpeed, defCurrent, applyNow: _controller.IsConnected);
        }

        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }

    private async Task<bool> ShowConfirmAsync(string title, string message, string confirmText, bool isWarning = false)
    {
        var confirmWin = new Window
        {
            Title = title,
            Width = 430,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
        };

        bool accepted = false;
        var btnOk = new Button
        {
            Content = confirmText,
            MinWidth = 90,
            IsDefault = !isWarning,
        };
        btnOk.Classes.Add(isWarning ? "WarningBtn" : "PrimaryBtn");
        btnOk.Click += (_, _) =>
        {
            accepted = true;
            confirmWin.Close();
        };

        var btnCancel = new Button
        {
            Content = "取消",
            MinWidth = 80,
            IsCancel = true,
        };
        btnCancel.Click += (_, _) => confirmWin.Close();

        confirmWin.Content = new StackPanel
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

        await confirmWin.ShowDialog(this);
        return accepted;
    }
}
