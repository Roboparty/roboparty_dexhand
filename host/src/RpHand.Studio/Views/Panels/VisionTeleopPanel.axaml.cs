using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;

namespace RpHand.Studio.Views.Panels;

public partial class VisionTeleopPanel : UserControl
{
    private const int PreviewTickMs = 33; // ~30 FPS coalesced JPEG preview & telemetry refresh

    private readonly HandController? _controller;
    private readonly LocalizationService _i18n = LocalizationService.Instance;
    private readonly VisionSidecarClient _sidecar;
    private readonly DispatcherTimer _previewTimer;

    private readonly ProgressBar[] _axisBars = new ProgressBar[HandConstants.NumAxes];
    private readonly TextBlock[] _axisValues = new TextBlock[HandConstants.NumAxes];

    private byte[]? _pendingJpeg;
    private VisionTelemetry? _pendingTelemetry;
    private Bitmap? _currentBitmap;

    private volatile bool _isTracking;
    private bool _hasCameras;
    private bool _updatingToggle;
    private bool _modeActive;
    private string _lastSafetyCode = "disconnected";
    private string _customPlaceholder = string.Empty;
    private VisionTelemetry? _lastRenderedTelemetry;

    public event EventHandler? ExitRequested;
    public event EventHandler? ConnectRealRequested;

    public bool IsTracking => _isTracking;

    public VisionTeleopPanel() : this(null!)
    {
    }

    public VisionTeleopPanel(HandController controller)
    {
        _controller = controller;
        _sidecar = new VisionSidecarClient();
        _sidecar.FrameReceived += OnSidecarFrameReceived;
        _sidecar.TelemetryReceived += OnSidecarTelemetryReceived;
        _sidecar.PositionsRetargeted += OnSidecarPositionsRetargeted;
        _sidecar.ErrorOccurred += OnSidecarErrorOccurred;

        InitializeComponent();
        BuildTelemetryAxisGrid();
        SetCameras([]);

        _previewTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(PreviewTickMs),
        };
        _previewTimer.Tick += OnPreviewTick;

        Retranslate();
        RefreshSafetyGate();
    }

    private void BuildTelemetryAxisGrid()
    {
        TelemetryAxesGrid.Children.Clear();
        var monoFont = new FontFamily("Cascadia Mono, Consolas, Liberation Mono, Monospace");

        foreach (var spec in HandConstants.Dh116sAxes)
        {
            var cell = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                Margin = new Thickness(0, 2, 10, 2),
            };

            var nameLbl = new TextBlock
            {
                Text = $"J{spec.AxisId}",
                Width = 24,
                Foreground = SolidColorBrush.Parse(spec.ColorHex),
                FontWeight = FontWeight.Bold,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            ToolTip.SetTip(nameLbl, $"{spec.NameZh} / {spec.NameEn}");
            Grid.SetColumn(nameLbl, 0);
            cell.Children.Add(nameLbl);

            var bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = HandConstants.PositionMax,
                Value = 0,
                Height = 8,
                MinWidth = 40,
                Foreground = SolidColorBrush.Parse(spec.ColorHex),
                Background = SolidColorBrush.Parse("#1E293B"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            _axisBars[spec.Index] = bar;
            Grid.SetColumn(bar, 1);
            cell.Children.Add(bar);

            var valLbl = new TextBlock
            {
                Text = "0",
                Width = 42,
                TextAlignment = TextAlignment.Right,
                Foreground = SolidColorBrush.Parse("#CBD5E1"),
                FontFamily = monoFont,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _axisValues[spec.Index] = valLbl;
            Grid.SetColumn(valLbl, 2);
            cell.Children.Add(valLbl);

            TelemetryAxesGrid.Children.Add(cell);
        }
    }

    // ------------------------------------------------------------------
    // Public Lifecycle & MainWindow Integration Contract
    // ------------------------------------------------------------------
    public void EnterMode()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(EnterMode);
            return;
        }

        _modeActive = true;
        _customPlaceholder = string.Empty;
        ShowPlaceholder(string.Empty);
        RefreshSafetyGate();
        _previewTimer.Start();
        _ = StartSidecarAndRefreshCamerasAsync();
    }

    public async Task ExitModeAsync()
    {
        _modeActive = false;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _previewTimer.Stop();
        });

        try
        {
            if (_isTracking)
            {
                _isTracking = false;
                await _sidecar.StopTrackingAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }

        _controller?.StopTeleop();

        try
        {
            await _sidecar.StopAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        Interlocked.Exchange(ref _pendingJpeg, null);
        Interlocked.Exchange(ref _pendingTelemetry, null);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            SetTrackingButtonState(false);
            ClearPreviewBitmap();
            ShowPlaceholder(string.Empty);
        });
    }

    public void UpdateState(HandSnapshot snap)
    {
        if (!_modeActive) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefreshSafetyGate);
            return;
        }
        RefreshSafetyGate();
    }

    public void UpdateTargetDirection(string direction)
    {
        if (!_isTracking || !_sidecar.IsRunning)
            return;
        string targetDir = string.IsNullOrWhiteSpace(direction) || direction == "Unknown" ? "Right" : direction;
        _ = _sidecar.UpdateTrackingAsync(targetDirection: targetDir);
    }

    public void OnControlPreempted(string source)
    {
        if (string.Equals(source, "teleop", StringComparison.OrdinalIgnoreCase))
            return;
        if (!_isTracking)
            return;

        _ = StopTrackingInternalAsync($"控制权已被 {source} 抢占，已安全停止视觉追踪。");
    }

    public void Retranslate()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Retranslate);
            return;
        }

        LblTitle.Text = _i18n.Tr("teleop.title");
        LblCamera.Text = _i18n.Tr("teleop.camera");
        BtnRefreshCam.Content = _i18n.Tr("teleop.refresh_cam");
        BtnStartStop.Content = _isTracking ? _i18n.Tr("teleop.stop") : _i18n.Tr("teleop.start");
        ChkMirror.Content = _i18n.Tr("teleop.mirror");
        LblPreset.Text = _i18n.Tr("teleop.preset");
        ItemPresetSmooth.Content = _i18n.Tr("teleop.preset.smooth");
        ItemPresetBalanced.Content = _i18n.Tr("teleop.preset.balanced");
        ItemPresetFast.Content = _i18n.Tr("teleop.preset.fast");
        BtnEStop.Content = _i18n.Tr("teleop.estop");
        BtnExit.Content = _i18n.Tr("teleop.exit");

        BtnActConnectReal.Content = _i18n.Tr("teleop.act.connect_real");
        BtnActDryRun.Content = _i18n.Tr("teleop.act.connect_dryrun");
        BtnActRecoverLink.Content = _i18n.Tr("teleop.act.recover_link");
        BtnActReleaseEStop.Content = _i18n.Tr("teleop.act.release_estop");
        BtnActClearFaults.Content = _i18n.Tr("teleop.act.clear_faults");
        BtnActEnableHome.Content = _i18n.Tr("teleop.act.enable_home");

        if (!_hasCameras && CmbCamera.Items.Count > 0 && CmbCamera.Items[0] is ComboBoxItem noCamItem)
            noCamItem.Content = _i18n.Tr("teleop.no_camera");

        if (_currentBitmap is null && string.IsNullOrEmpty(_customPlaceholder))
            LblPlaceholder.Text = _i18n.Tr("teleop.placeholder.idle");

        RefreshSafetyGate();
        if (_lastRenderedTelemetry is not null)
            RenderTelemetry(_lastRenderedTelemetry);
        else
            LblTelemetryStatus.Text = _i18n.Tr("teleop.status.idle");
    }

    // ------------------------------------------------------------------
    // Sidecar Startup, Camera Enumeration & Tracking Control
    // ------------------------------------------------------------------
    private async Task StartSidecarAndRefreshCamerasAsync()
    {
        try
        {
            if (!_sidecar.IsRunning)
            {
                _controller?.EmitLog("INFO", $"[VisionTeleop] 启动视觉引擎 Sidecar (Python: {_sidecar.PythonExecutable})");
                bool ok = await _sidecar.StartAsync().ConfigureAwait(false);
                if (!ok)
                    return;
            }

            var cams = await _sidecar.EnumerateCamerasAsync().ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetCameras(cams);
                RefreshSafetyGate();
            });
        }
        catch (Exception exc)
        {
            _controller?.EmitLog("ERROR", $"[VisionTeleop] 视觉引擎启动/枚举摄像头失败: {exc.Message}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ShowPlaceholder(_i18n.Tr("teleop.placeholder.no_backend", ("reason", exc.Message)));
            });
        }
    }

    private void SetCameras(IReadOnlyList<VisionCameraInfo> cameras)
    {
        int prevIndex = SelectedCameraIndex;
        CmbCamera.Items.Clear();

        if (cameras.Count > 0)
        {
            _hasCameras = true;
            int restoreIdx = 0;
            for (int i = 0; i < cameras.Count; i++)
            {
                var c = cameras[i];
                string label = string.IsNullOrWhiteSpace(c.Name) ? $"Camera {c.Index}" : $"{c.Name} (#{c.Index})";
                CmbCamera.Items.Add(new ComboBoxItem { Content = label, Tag = c.Index });
                if (c.Index == prevIndex) restoreIdx = i;
            }
            CmbCamera.SelectedIndex = restoreIdx;
            CmbCamera.IsEnabled = !_isTracking;
        }
        else
        {
            _hasCameras = false;
            CmbCamera.Items.Add(new ComboBoxItem { Content = _i18n.Tr("teleop.no_camera"), Tag = -1 });
            CmbCamera.SelectedIndex = 0;
            CmbCamera.IsEnabled = false;
        }
    }

    private int SelectedCameraIndex =>
        CmbCamera.SelectedItem is ComboBoxItem item && item.Tag is int idx ? idx : -1;

    private string CurrentPreset =>
        CmbPreset.SelectedItem is ComboBoxItem item && item.Tag is string p ? p : "balanced";

    private async Task StartTrackingInternalAsync()
    {
        if (_controller is null) return;
        var safety = _controller.GetTeleopSafetyStatus();
        if (!safety.Ready)
        {
            RefreshSafetyGate();
            SetTrackingButtonState(false);
            return;
        }

        int camIdx = SelectedCameraIndex;
        if (camIdx < 0)
        {
            _controller.EmitLog("WARN", "[VisionTeleop] 未检测到可用摄像头。");
            SetTrackingButtonState(false);
            return;
        }

        try
        {
            if (!_sidecar.IsRunning)
            {
                bool started = await _sidecar.StartAsync().ConfigureAwait(false);
                if (!started)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => SetTrackingButtonState(false));
                    return;
                }
            }

            string targetDir = _controller.Identity.Direction;
            if (string.IsNullOrWhiteSpace(targetDir) || targetDir == "Unknown")
                targetDir = "Right";
            bool mirror = await Dispatcher.UIThread.InvokeAsync(() => ChkMirror.IsChecked == true);
            string preset = await Dispatcher.UIThread.InvokeAsync(() => CurrentPreset);

            _controller.ClaimControlSource("teleop");
            _isTracking = true;
            await _sidecar.StartTrackingAsync(camIdx, targetDir, mirror, preset).ConfigureAwait(false);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetTrackingButtonState(true);
                CmbCamera.IsEnabled = false;
                BtnRefreshCam.IsEnabled = false;
            });
            _controller.EmitLog("INFO", $"[VisionTeleop] 已开启视觉遥操追踪 (Cam #{camIdx}, {targetDir}, mirror={mirror}, preset={preset})。");
        }
        catch (Exception exc)
        {
            _isTracking = false;
            _controller.EmitLog("ERROR", $"[VisionTeleop] 启动追踪失败: {exc.Message}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetTrackingButtonState(false);
                ShowPlaceholder(_i18n.Tr("teleop.placeholder.no_backend", ("reason", exc.Message)));
            });
        }
    }

    private async Task StopTrackingInternalAsync(string? logReason = null)
    {
        bool wasTracking = _isTracking;
        _isTracking = false;

        try
        {
            if (_sidecar.IsRunning)
                await _sidecar.StopTrackingAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        _controller?.StopTeleop();
        if (wasTracking && !string.IsNullOrEmpty(logReason))
            _controller?.EmitLog("INFO", $"[VisionTeleop] {logReason}");

        Interlocked.Exchange(ref _pendingJpeg, null);
        Interlocked.Exchange(ref _pendingTelemetry, null);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            SetTrackingButtonState(false);
            CmbCamera.IsEnabled = _hasCameras;
            BtnRefreshCam.IsEnabled = true;
            ClearPreviewBitmap();
            ShowPlaceholder(string.Empty);
            RefreshSafetyGate();
        });
    }

    private void SetTrackingButtonState(bool tracking)
    {
        _updatingToggle = true;
        try
        {
            BtnStartStop.IsChecked = tracking;
            BtnStartStop.Content = tracking ? _i18n.Tr("teleop.stop") : _i18n.Tr("teleop.start");
        }
        finally
        {
            _updatingToggle = false;
        }
    }

    // ------------------------------------------------------------------
    // 7-Stage Safety Gate UI & Auto-Stop Protection
    // ------------------------------------------------------------------
    private void RefreshSafetyGate()
    {
        if (_controller is null) return;
        var status = _controller.GetTeleopSafetyStatus();
        _lastSafetyCode = status.Code;

        if (status.Ready)
        {
            PrecheckBar.IsVisible = false;
            bool isDryRun = _controller.IsDryRun;
            string badgeTxt = isDryRun ? _i18n.Tr("teleop.badge.dryrun") : _i18n.Tr("teleop.badge.ready");
            string fg = isDryRun ? "#0284C7" : "#059669";
            string bg = isDryRun ? "#290284C7" : "#29059669";
            string bd = isDryRun ? "#730284C7" : "#73059669";

            LblBadge.Text = badgeTxt;
            LblBadge.Foreground = SolidColorBrush.Parse(fg);
            BadgeBorder.Background = SolidColorBrush.Parse(bg);
            BadgeBorder.BorderBrush = SolidColorBrush.Parse(bd);
            BtnStartStop.IsEnabled = _isTracking || _hasCameras;
            return;
        }

        // Safety gate blocked -> immediately stop active tracking to guarantee safety
        if (_isTracking)
            _ = StopTrackingInternalAsync($"安全门禁触发 ({status.Code})，已自动中止追踪。");

        bool isCritical = status.Code is "estop" or "fault" or "link_lost" or "ota_active";
        string accentHex = isCritical ? "#DC2626" : "#D97706";
        string barBgHex = isCritical ? "#1FDC2626" : "#1FD97706";
        string barBdHex = isCritical ? "#8CDC2626" : "#8CD97706";

        LblBadge.Text = _i18n.Tr("teleop.badge.blocked");
        LblBadge.Foreground = SolidColorBrush.Parse(accentHex);
        BadgeBorder.Background = SolidColorBrush.Parse(barBgHex);
        BadgeBorder.BorderBrush = SolidColorBrush.Parse(barBdHex);

        PrecheckBar.IsVisible = true;
        PrecheckBar.Background = SolidColorBrush.Parse(barBgHex);
        PrecheckBar.BorderBrush = SolidColorBrush.Parse(barBdHex);
        PrecheckIconBorder.Background = SolidColorBrush.Parse(accentHex);
        LblPrecheckMsg.Text = status.Message;

        BtnActConnectReal.IsVisible = status.Code == "disconnected";
        BtnActDryRun.IsVisible = status.Code == "disconnected";
        BtnActRecoverLink.IsVisible = status.Code == "link_lost";
        BtnActReleaseEStop.IsVisible = status.Code == "estop";
        BtnActClearFaults.IsVisible = status.Code == "fault";
        BtnActEnableHome.IsVisible = status.Code is "not_enabled" or "not_homed";

        BtnStartStop.IsEnabled = _isTracking;
    }

    // ------------------------------------------------------------------
    // Sidecar Event Handlers (Background TCP thread -> Coalesced 30 FPS UI)
    // ------------------------------------------------------------------
    private void OnSidecarFrameReceived(object? sender, byte[] jpegBytes)
    {
        if (!_isTracking || jpegBytes.Length == 0)
            return;
        // Coalesce: keep ONLY the latest JPEG frame so UI dispatcher never backs up
        Interlocked.Exchange(ref _pendingJpeg, jpegBytes);
    }

    private void OnSidecarTelemetryReceived(object? sender, VisionTelemetry telemetry)
    {
        Interlocked.Exchange(ref _pendingTelemetry, telemetry);
    }

    private void OnSidecarPositionsRetargeted(object? sender, int[] positions)
    {
        if (!_isTracking || _controller is null)
            return;
        if (_controller.GetTeleopSafetyStatus().Ready)
            _controller.SetTeleopPositions(positions);
    }

    private void OnSidecarErrorOccurred(object? sender, string error)
    {
        bool wasTracking = _isTracking;
        _isTracking = false;
        if (wasTracking)
            _controller?.StopTeleop();

        _controller?.EmitLog("ERROR", $"[VisionTeleop] {error} (Python={_sidecar.PythonExecutable})");
        Dispatcher.UIThread.Post(() =>
        {
            if (wasTracking)
            {
                SetTrackingButtonState(false);
                CmbCamera.IsEnabled = _hasCameras;
                BtnRefreshCam.IsEnabled = true;
                ClearPreviewBitmap();
            }
            ShowPlaceholder(_i18n.Tr("teleop.placeholder.no_backend", ("reason", error)));
        });
    }

    private void OnPreviewTick(object? sender, EventArgs e)
    {
        // 1. Decode ONLY the latest JPEG frame (disposing previous Bitmap AFTER swap to prevent memory leaks)
        byte[]? jpeg = Interlocked.Exchange(ref _pendingJpeg, null);
        if (jpeg is not null && _isTracking)
        {
            try
            {
                using var ms = new MemoryStream(jpeg, writable: false);
                var nextBmp = new Bitmap(ms);
                var prevBmp = _currentBitmap;
                _currentBitmap = nextBmp;
                ImgCamera.Source = nextBmp;
                LblPlaceholder.IsVisible = false;
                prevBmp?.Dispose();
            }
            catch
            {
            }
        }

        // 2. Render latest coalesced telemetry
        var tel = Interlocked.Exchange(ref _pendingTelemetry, null);
        if (tel is not null)
        {
            _lastRenderedTelemetry = tel;
            RenderTelemetry(tel);
        }
    }

    private void RenderTelemetry(VisionTelemetry tel)
    {
        if (string.Equals(tel.Status, "idle", StringComparison.OrdinalIgnoreCase))
        {
            LblTelemetryStatus.Text = _i18n.Tr("teleop.status.idle");
            LblTelemetryStatus.Foreground = SolidColorBrush.Parse("#94A3B8");
        }
        else if (tel.Detected)
        {
            string hand = string.IsNullOrWhiteSpace(tel.Handedness) ? "-" : tel.Handedness;
            LblTelemetryStatus.Text = _i18n.Tr("teleop.status.tracking", ("fps", tel.Fps), ("hand", hand));
            LblTelemetryStatus.Foreground = SolidColorBrush.Parse("#34D399");
        }
        else
        {
            LblTelemetryStatus.Text = _i18n.Tr("teleop.status.no_hand", ("fps", tel.Fps));
            LblTelemetryStatus.Foreground = SolidColorBrush.Parse("#FBBF24");
        }

        if (tel.Detected && !string.IsNullOrWhiteSpace(tel.PinchFinger))
        {
            int pct = (int)Math.Round(Math.Clamp(tel.PinchStrength, 0.0, 1.0) * 100.0);
            LblPinch.Text = $"PINCH · {tel.PinchFinger.ToUpperInvariant()} {pct}%";
            PinchBadge.IsVisible = true;
        }
        else
        {
            PinchBadge.IsVisible = false;
        }

        for (int i = 0; i < HandConstants.NumAxes && i < tel.Positions.Length; i++)
        {
            int val = Math.Clamp(tel.Positions[i], HandConstants.PositionMin, HandConstants.PositionMax);
            _axisBars[i].Value = val;
            _axisValues[i].Text = val.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void ClearPreviewBitmap()
    {
        ImgCamera.Source = null;
        var prev = _currentBitmap;
        _currentBitmap = null;
        prev?.Dispose();
    }

    private void ShowPlaceholder(string customMessage)
    {
        _customPlaceholder = customMessage ?? string.Empty;
        LblPlaceholder.Text = string.IsNullOrEmpty(_customPlaceholder)
            ? _i18n.Tr("teleop.placeholder.idle")
            : _customPlaceholder;
        LblPlaceholder.IsVisible = true;
        _lastRenderedTelemetry = null;
        LblTelemetryStatus.Text = _i18n.Tr("teleop.status.idle");
        LblTelemetryStatus.Foreground = SolidColorBrush.Parse("#94A3B8");
        PinchBadge.IsVisible = false;
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            _axisBars[i].Value = 0;
            _axisValues[i].Text = "0";
        }
    }

    // ------------------------------------------------------------------
    // UI Event Handlers
    // ------------------------------------------------------------------
    private void OnRefreshCamerasClick(object? sender, RoutedEventArgs e)
    {
        if (!_isTracking)
            _ = StartSidecarAndRefreshCamerasAsync();
    }

    private void OnStartStopToggled(object? sender, RoutedEventArgs e)
    {
        if (_updatingToggle) return;
        if (BtnStartStop.IsChecked == true)
            _ = StartTrackingInternalAsync();
        else
            _ = StopTrackingInternalAsync("用户停止视觉追踪。");
    }

    private void OnMirrorToggled(object? sender, RoutedEventArgs e)
    {
        if (_isTracking && _sidecar.IsRunning)
            _ = _sidecar.UpdateTrackingAsync(mirror: ChkMirror.IsChecked == true);
    }

    private void OnPresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isTracking && _sidecar.IsRunning)
            _ = _sidecar.UpdateTrackingAsync(preset: CurrentPreset);
    }

    private void OnEStopClick(object? sender, RoutedEventArgs e)
    {
        _controller?.TriggerEStop();
        if (_isTracking)
            _ = StopTrackingInternalAsync("急停触发，已中止视觉遥操。");
        RefreshSafetyGate();
    }

    private void OnExitClick(object? sender, RoutedEventArgs e)
    {
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    // One-click safety recovery actions
    private void OnConnectRealClick(object? sender, RoutedEventArgs e)
    {
        ConnectRealRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnConnectDryRunClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        string dir = string.IsNullOrWhiteSpace(_controller.Config.DryRunDirection) ? "Right" : _controller.Config.DryRunDirection;
        _ = Task.Run(() =>
        {
            _controller.ConnectDevice(new ConnectionConfig { Backend = "dryrun", DryRunDirection = dir });
            _controller.EnableHand();
            _controller.HomeHand();
            Dispatcher.UIThread.Post(RefreshSafetyGate);
        });
    }

    private void OnRecoverLinkClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        _ = _controller.RecoverLinkAsync();
    }

    private void OnReleaseEStopClick(object? sender, RoutedEventArgs e)
    {
        _controller?.ReleaseEStop();
        RefreshSafetyGate();
    }

    private void OnClearFaultsClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        _ = Task.Run(() =>
        {
            _controller.ClearFaults(0);
            Dispatcher.UIThread.Post(RefreshSafetyGate);
        });
    }

    private async void OnEnableAndHomeClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_controller.IsConnected) return;

        var snap = _controller.LastSnapshot;
        bool needEnable = !snap.Enabled.All(x => x);
        bool needHome = !snap.Homed.All(x => x);

        if (!_controller.IsDryRun)
        {
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner is not null)
            {
                bool isEn = _i18n.CurrentLanguage == "en";
                bool confirmed = false;
                var dlg = new Window
                {
                    Title = isEn ? "Safety Confirmation — Enable & Home" : "安全确认 — 整手使能并回零",
                    Width = 430,
                    SizeToContent = SizeToContent.Height,
                    CanResize = false,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                };
                var btnYes = new Button { Content = isEn ? "Continue" : "确认继续", Classes = { "WarningBtn" }, MinWidth = 88 };
                var btnNo = new Button { Content = isEn ? "Cancel" : "取消", MinWidth = 84, IsCancel = true, IsDefault = true };
                btnYes.Click += (_, _) => { confirmed = true; dlg.Close(); };
                btnNo.Click += (_, _) => dlg.Close();
                dlg.Content = new StackPanel
                {
                    Margin = new Thickness(18),
                    Spacing = 14,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = isEn
                                ? "About to enable and home all 6 axes on real DH116S hardware before Vision Teleop. Verify clear workspace around the hand. Continue?"
                                : "即将对真机 DH116S 执行整手使能并回零，五指将运动至机械零位。请确认周围无障碍物后继续？",
                            TextWrapping = TextWrapping.Wrap,
                            LineHeight = 20,
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Spacing = 8,
                            Children = { btnNo, btnYes },
                        },
                    },
                };
                await dlg.ShowDialog(owner);
                if (!confirmed) return;
            }
        }

        await Task.Run(() =>
        {
            if (needEnable && !_controller.EnableHand())
                return;
            if (needHome)
                _controller.HomeHand();
        });
        RefreshSafetyGate();
    }
}
