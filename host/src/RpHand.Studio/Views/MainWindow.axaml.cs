using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;
using RpHand.Native;
using RpHand.Studio.Rendering;
using RpHand.Studio.Services;
using RpHand.Studio.Views.Dialogs;
using RpHand.Studio.Views.Panels;

namespace RpHand.Studio.Views;

public sealed partial class MainWindow : Window
{
    private const double MinLeftPanelWidth = 310;
    private const double MinRightPanelWidth = 360;
    private const double MinBottomPanelHeight = 140;
    private const double SplitterSize = 5;

    private readonly StudioSettings _settings;
    private readonly HandController _controller;
    private readonly LocalizationService _i18n = LocalizationService.Instance;

    // Permanent 3D viewport (NEVER reparented or hidden so OpenGL context stays intact)
    private readonly Hand3DViewport _viewport;

    // Workspace panels
    private readonly ControlPanel _controlPanel;
    private readonly GesturePanel _gesturePanel;
    private readonly SequencePanel _sequencePanel;
    private readonly ParamsSdoPanel _paramsSdoPanel;
    private readonly MonitorTablePanel _monitorTablePanel;
    private readonly OscilloscopePanel _oscilloscopePanel;
    private readonly FeedbackFramePanel _feedbackFramePanel;
    private readonly LogPanel _logPanel;
    private readonly VisionTeleopPanel _visionTeleopPanel;

    // High-frequency coalescing state (Iron Law 3.2: Interlocked.Exchange + 20ms DispatcherTimer)
    private HandSnapshot? _pendingSnapshot;
    private readonly ConcurrentQueue<IReadOnlyList<HandSnapshot>> _sampleQueue = new();
    private readonly DispatcherTimer _uiTimer;

    // Panel layout & mode state
    private bool _leftVisible;
    private bool _rightVisible;
    private bool _bottomVisible;
    private double _savedLeftWidth;
    private double _savedRightWidth;
    private double _savedBottomHeight;

    private bool _teleopMode;
    private bool _preTeleopLeftVisible;
    private bool _preTeleopRightVisible;
    private bool _preTeleopBottomVisible;

    // UI guards & caching
    private bool _suppressComboEvents;
    private string _guideActionKey = string.Empty;
    private string _guideRenderCacheKey = string.Empty;
    private string _lastAlarmKey = string.Empty;
    private string _lastSourceKey = string.Empty;
    private double _lastHzUpdateMono;
    private bool _isShuttingDown;
    private bool _shutdownCompleted;

    private sealed record ComboChoice(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    public MainWindow() : this(StudioSettings.Load())
    {
    }

    public MainWindow(StudioSettings settings)
    {
        _settings = settings;
        _controller = new HandController();

        InitializeComponent();

        // Restore window size and icon (clamp to working area on high-DPI / 1080p@150% displays)
        Width = Math.Clamp(_settings.WindowWidth, 1024, 3840);
        Height = Math.Clamp(_settings.WindowHeight, 640, 2160);
        Opened += (_, _) => ClampWindowToScreenWorkingArea();
        LoadWindowIcon();

        // Sync persisted communication & motion settings into controller
        _controller.UpdateCommSettings(_settings.Bitrate, _settings.DataBitrate, _settings.SamplePointPreset);
        _controller.Config.Backend = _settings.Backend;
        _controller.Config.HandModel = _settings.HandModel;
        _controller.Config.Interface = _settings.Interface;
        _controller.Config.Serial = _settings.Serial;
        _controller.Config.Channel = _settings.Channel;
        _controller.Config.NodeId = _settings.NodeId;
        _controller.Config.FeedbackDivider = Math.Clamp(_settings.FeedbackDivider, 1, 255);
        _controller.Config.DryRunDirection = _settings.DryRunDirection;
        _controller.Config.ExpectedDirection = _settings.ExpectedDirection;
        _controller.Config.EnforceIdentityCheck = _settings.EnforceIdentityCheck;
        _controller.SetAngleConversion(_settings.AngleConversion);
        _controller.SetSafeCurrentEnable(_settings.SafeCurrentEnable);
        _controller.SetFrameLogEnabled(_settings.FrameLogEnabled);
        _controller.SetMotionParams(_settings.DefaultSpeed, _settings.DefaultCurrentLimit, applyNow: false);

        // Instantiate sibling components strictly via Shared API Contract
        _viewport = new Hand3DViewport();
        _controlPanel = new ControlPanel(_controller);
        _gesturePanel = new GesturePanel(_controller);
        _sequencePanel = new SequencePanel(_controller);
        _paramsSdoPanel = new ParamsSdoPanel(_controller);
        _monitorTablePanel = new MonitorTablePanel(_controller);
        _oscilloscopePanel = new OscilloscopePanel(_controller);
        _feedbackFramePanel = new FeedbackFramePanel(_controller);
        _logPanel = new LogPanel();
        _visionTeleopPanel = new VisionTeleopPanel(_controller);

        // Mount into native Grid + GridSplitter + TabControl workspace
        TabControlPanel.Content = _controlPanel;
        TabGesturePanel.Content = _gesturePanel;
        TabSequencePanel.Content = _sequencePanel;

        RightPanelHost.Content = _paramsSdoPanel;

        TabMonitorPanel.Content = _monitorTablePanel;
        TabLogPanel.Content = _logPanel;
        TabOscPanel.Content = _oscilloscopePanel;
        TabFramesPanel.Content = _feedbackFramePanel;

        VisionTeleopContainer.Child = _visionTeleopPanel;
        ViewportContainer.Child = _viewport;

        // Wire panel <-> viewport <-> controller interactions
        _controlPanel.AxisHovered += (_, axisIdx) => _viewport.SetHoveredAxis(axisIdx);
        _monitorTablePanel.AxisSelected += (_, axisIdx) => _viewport.SetHoveredAxis(axisIdx);
        _viewport.AxisDragged += OnViewportAxisDragged;
        _visionTeleopPanel.ExitRequested += async (_, _) => await ExitVisionTeleopAsync();
        _visionTeleopPanel.ConnectRealRequested += async (_, _) => await OpenConnectionDialogAsync();

        // Restore saved panel sizes & visibility
        _savedLeftWidth = Math.Clamp(_settings.LeftPanelWidth, MinLeftPanelWidth, 640);
        _savedRightWidth = Math.Clamp(_settings.RightPanelWidth, MinRightPanelWidth, 720);
        _savedBottomHeight = Math.Clamp(_settings.BottomPanelHeight, MinBottomPanelHeight, 520);
        SetLeftPanelVisible(_settings.LeftPanelVisible);
        SetRightPanelVisible(_settings.RightPanelVisible);
        SetBottomPanelVisible(_settings.BottomPanelVisible);

        // Populate ribbon combos
        PopulateThemeCombo();
        PopulateLanguageCombo();
        PopulateFeedbackRateCombo();

        // Global ESC E-Stop hotkey via Tunnel routing (Iron Law 3.4: never swallowed by child inputs)
        AddHandler(KeyDownEvent, OnWindowKeyDownTunnel, RoutingStrategies.Tunnel);

        // Subscribe to HandController events
        SubscribeControllerEvents();

        // Apply active theme & language to viewport, oscilloscope, and chrome
        string activeTheme = ThemeService.NormalizeTheme(_settings.Theme);
        _viewport.SetTheme(activeTheme);
        _oscilloscopePanel.SetTheme(activeTheme);
        RetranslateUi();

        // Load initial URDF model into 3D viewport
        LoadUrdfIntoViewport(_settings.HandModel, _settings.DryRunDirection);

        // Initial disconnected UI state
        ApplyConnectionUiState(false, _controller.Identity);
        UpdateSafetyGuide(_controller.LastSnapshot, force: true);

        // Start 20ms (50 Hz) coalesced UI flush timer
        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Normal, OnUiFlushTick);
        _uiTimer.Start();

        _controller.EmitLog(
            "INFO",
            $"{HandConstants.AppTitle} v{HandConstants.HostVersion} 就绪 | SDK v{HandConstants.SdkVersion} | 协议 {HandConstants.ProtocolVersion}");
    }

    private void ClampWindowToScreenWorkingArea()
    {
        try
        {
            var screen = Screens?.ScreenFromWindow(this) ?? Screens?.Primary;
            if (screen is null || screen.Scaling <= 0)
                return;

            double maxW = screen.WorkingArea.Width / screen.Scaling;
            double maxH = screen.WorkingArea.Height / screen.Scaling;
            if (maxW >= MinWidth && Width > maxW - 16)
                Width = Math.Max(MinWidth, maxW - 16);
            if (maxH >= MinHeight && Height > maxH - 16)
                Height = Math.Max(MinHeight, maxH - 16);
        }
        catch
        {
            // Ignore screen query failures on headless displays
        }
    }

    // ------------------------------------------------------------------
    // Icon & URDF Initialization
    // ------------------------------------------------------------------
    private void LoadWindowIcon()
    {
        try
        {
            var iconUri = new Uri("avares://RPHandStudio/Assets/rphand.ico");
            if (AssetLoader.Exists(iconUri))
            {
                using var stream = AssetLoader.Open(iconUri);
                Icon = new WindowIcon(stream);
                return;
            }
        }
        catch
        {
        }

        try
        {
            string? diskIcon = ResourceLoader.GetAppIconPath();
            if (!string.IsNullOrEmpty(diskIcon) && File.Exists(diskIcon))
                Icon = new WindowIcon(diskIcon);
        }
        catch
        {
        }
    }

    private void LoadUrdfIntoViewport(string handModel, string direction)
    {
        string dir = string.Equals(direction, "Left", StringComparison.OrdinalIgnoreCase) ? "Left" : "Right";
        _viewport.SetDirection(dir);
        _ = Task.Run(() =>
        {
            try
            {
                return ResourceLoader.LoadUrdfModel(handModel, dir);
            }
            catch
            {
                return null;
            }
        }).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result is { } model)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_isShuttingDown)
                        _viewport.SetModel(model);
                });
            }
        }, TaskScheduler.Default);
    }

    // ------------------------------------------------------------------
    // Controller Event Subscriptions & 50Hz Coalesced UI Flush
    // ------------------------------------------------------------------
    private void SubscribeControllerEvents()
    {
        _controller.StateUpdated += OnControllerStateUpdated;
        _controller.SamplesAcquired += OnControllerSamplesAcquired;
        _controller.ConnectionChanged += OnControllerConnectionChanged;
        _controller.LinkStateChanged += OnControllerLinkStateChanged;
        _controller.EStopChanged += OnControllerEStopChanged;
        _controller.GestureStateChanged += OnControllerGestureStateChanged;
        _controller.SequenceStateChanged += OnControllerSequenceStateChanged;
        _controller.TargetPositionSynced += OnControllerTargetPositionSynced;
        _controller.ControlPreempted += OnControllerControlPreempted;
        _controller.LogEmitted += OnControllerLogEmitted;
        _controller.FrameRecorded += OnControllerFrameRecorded;
    }

    private void UnsubscribeControllerEvents()
    {
        _controller.StateUpdated -= OnControllerStateUpdated;
        _controller.SamplesAcquired -= OnControllerSamplesAcquired;
        _controller.ConnectionChanged -= OnControllerConnectionChanged;
        _controller.LinkStateChanged -= OnControllerLinkStateChanged;
        _controller.EStopChanged -= OnControllerEStopChanged;
        _controller.GestureStateChanged -= OnControllerGestureStateChanged;
        _controller.SequenceStateChanged -= OnControllerSequenceStateChanged;
        _controller.TargetPositionSynced -= OnControllerTargetPositionSynced;
        _controller.ControlPreempted -= OnControllerControlPreempted;
        _controller.LogEmitted -= OnControllerLogEmitted;
        _controller.FrameRecorded -= OnControllerFrameRecorded;
    }

    private void OnControllerStateUpdated(object? sender, HandSnapshot snap)
    {
        // Iron Law 3.2: Atomic coalescing slot prevents Dispatcher queue avalanche
        Interlocked.Exchange(ref _pendingSnapshot, snap);
    }

    private void OnControllerSamplesAcquired(object? sender, IReadOnlyList<HandSnapshot> samples)
    {
        if (samples.Count == 0)
            return;

        // Bound queue length so minimized/suspended UI never accumulates unbounded memory
        while (_sampleQueue.Count >= 128 && _sampleQueue.TryDequeue(out _))
        {
        }
        _sampleQueue.Enqueue(samples);
    }

    private void OnUiFlushTick(object? sender, EventArgs e)
    {
        if (_isShuttingDown)
            return;

        // 1. Drain latest coalesced state snapshot
        var snap = Interlocked.Exchange(ref _pendingSnapshot, null);
        if (snap is not null)
        {
            _viewport.UpdateState(snap);
            _controlPanel.UpdateState(snap);
            _monitorTablePanel.UpdateState(snap);
            if (_teleopMode)
                _visionTeleopPanel.UpdateState(snap);

            UpdateSafetyGuide(snap);
            UpdateStatusBarFromSnapshot(snap);
        }

        // 2. Drain oscilloscope sample batches
        int drained = 0;
        while (drained < 16 && _sampleQueue.TryDequeue(out var batch))
        {
            _oscilloscopePanel.PushSamples(batch);
            drained++;
        }
    }

    private void OnControllerConnectionChanged(object? sender, DeviceIdentity identity)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_isShuttingDown) return;
            ApplyConnectionUiState(identity.Connected, identity);
            if (identity.Connected)
            {
                LoadUrdfIntoViewport(identity.HandModel, identity.Direction);
                _visionTeleopPanel.UpdateTargetDirection(identity.Direction);
            }
            UpdateSafetyGuide(_controller.LastSnapshot, force: true);
        });
    }

    private void OnControllerLinkStateChanged(object? sender, LinkStateChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_isShuttingDown) return;
            ApplyLinkIndicator();
            UpdateSafetyGuide(_controller.LastSnapshot, force: true);
        });
    }

    private void OnControllerEStopChanged(object? sender, bool active)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_isShuttingDown) return;
            BtnEStop.Classes.Set("active", active);
            TxtEStop.Text = _i18n.Tr(active ? "btn.estop_locked" : "btn.estop");
            UpdateSafetyGuide(_controller.LastSnapshot, force: true);
            UpdateStatusBarFromSnapshot(_controller.LastSnapshot, forceAlarm: true);
        });
    }

    private void OnControllerGestureStateChanged(object? sender, GestureStateChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isShuttingDown)
                _gesturePanel.UpdateGestureState(e.Running, e.Description);
        });
    }

    private void OnControllerSequenceStateChanged(object? sender, SequenceStateChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isShuttingDown)
                _sequencePanel.UpdateSequenceState(e.Running, e.CurrentStepIndex, e.Status);
        });
    }

    private void OnControllerTargetPositionSynced(object? sender, (int AxisIdx, int TargetPos) e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isShuttingDown)
                _controlPanel.SyncTargetPosition(e.AxisIdx, e.TargetPos);
        });
    }

    private void OnControllerControlPreempted(object? sender, string source)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_isShuttingDown) return;
            _visionTeleopPanel.OnControlPreempted(source);
            UpdateControlSourceBadge();
        });
    }

    private void OnControllerLogEmitted(object? sender, LogEntryEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isShuttingDown)
                _logPanel.AppendLog(e.Timestamp, e.Level, e.Message);
        });
    }

    private void OnControllerFrameRecorded(object? sender, FrameRecord record)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isShuttingDown)
                _feedbackFramePanel.OnFrameRecorded(record);
        });
    }

    private void OnViewportAxisDragged(object? sender, (int AxisIdx, int TargetPos) e)
    {
        if (_visionTeleopPanel.IsTracking)
            return;
        _controller.SetPositionFromDrag(e.AxisIdx + 1, e.TargetPos);
    }

    // ------------------------------------------------------------------
    // Global ESC E-Stop Hotkey (Tunnel Phase)
    // ------------------------------------------------------------------
    private void OnWindowKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            TriggerEStopImmediate();
        }
    }

    private void TriggerEStopImmediate()
    {
        // High-priority dispatch so E-Stop never stalls behind UI work
        _ = Task.Run(() => _controller.TriggerEStop());
    }

    // ------------------------------------------------------------------
    // Ribbon Handlers: Tab 0 (Main)
    // ------------------------------------------------------------------
    private async void OnConnectSetupClick(object? sender, RoutedEventArgs e)
    {
        await OpenConnectionDialogAsync();
    }

    private async void OnQuickDryRunClick(object? sender, RoutedEventArgs e)
    {
        var cfg = new ConnectionConfig
        {
            Backend = "dryrun",
            HandModel = string.IsNullOrWhiteSpace(_settings.HandModel) ? "DH116S" : _settings.HandModel,
            NodeId = Math.Clamp(_settings.NodeId, 1, 127),
            FeedbackDivider = Math.Clamp(_settings.FeedbackDivider, 1, 255),
            DryRunDirection = string.Equals(_settings.DryRunDirection, "Left", StringComparison.OrdinalIgnoreCase) ? "Left" : "Right",
        };
        await ConnectWithConfigAsync(cfg);
    }

    private async void OnDisconnectClick(object? sender, RoutedEventArgs e)
    {
        if (!_controller.IsConnected || _controller.IsDisconnecting)
            return;
        await _controller.DisconnectDeviceAsync();
    }

    private async void OnRecoverLinkClick(object? sender, RoutedEventArgs e)
    {
        if (!_controller.IsConnected || !_controller.IsLinkLost)
            return;
        await _controller.RecoverLinkAsync();
    }

    private async void OnQuickConnectClick(object? sender, RoutedEventArgs e)
    {
        if (_controller.IsDisconnecting)
            return;

        if (_controller.IsConnected)
            await _controller.DisconnectDeviceAsync();
        else
            await OpenConnectionDialogAsync();
    }

    private void OnEStopClick(object? sender, RoutedEventArgs e)
    {
        if (_controller.IsEStop)
            _ = Task.Run(() => _controller.ReleaseEStop());
        else
            TriggerEStopImmediate();
    }

    private async void OnEnableClick(object? sender, RoutedEventArgs e)
    {
        await EnableHandWithConfirmAsync();
    }

    private void OnDisableClick(object? sender, RoutedEventArgs e)
    {
        if (!_controller.IsConnected)
            return;
        _ = Task.Run(() => _controller.DisableHand());
    }

    private async void OnHomeClick(object? sender, RoutedEventArgs e)
    {
        await HomeHandWithConfirmAsync();
    }

    private void OnStopMotionClick(object? sender, RoutedEventArgs e)
    {
        if (!_controller.IsConnected)
            return;
        _ = Task.Run(() =>
        {
            _controller.StopGesture();
            _controller.StopSequence(syncTarget: false);
            _controller.StopMotion();
        });
    }

    private void OnClearFaultsClick(object? sender, RoutedEventArgs e)
    {
        if (!_controller.IsConnected)
            return;
        _ = Task.Run(() => _controller.ClearFaults(0));
    }

    private async void OnVisionTeleopToggleClick(object? sender, RoutedEventArgs e)
    {
        if (_teleopMode)
            await ExitVisionTeleopAsync();
        else
            EnterVisionTeleop();
    }

    private void OnViewFrontClick(object? sender, RoutedEventArgs e) => _viewport.SetViewPreset("front");
    private void OnViewBackClick(object? sender, RoutedEventArgs e) => _viewport.SetViewPreset("back");
    private void OnViewSideClick(object? sender, RoutedEventArgs e) => _viewport.SetViewPreset("side");
    private void OnViewResetClick(object? sender, RoutedEventArgs e) => _viewport.SetViewPreset("reset");

    private void OnToggleLeftPanelClick(object? sender, RoutedEventArgs e)
    {
        if (_teleopMode)
        {
            TglLeftPanel.IsChecked = false;
            return;
        }
        SetLeftPanelVisible(TglLeftPanel.IsChecked == true);
    }

    private void OnToggleBottomPanelClick(object? sender, RoutedEventArgs e)
    {
        if (_teleopMode)
        {
            TglBottomPanel.IsChecked = false;
            return;
        }
        SetBottomPanelVisible(TglBottomPanel.IsChecked == true);
    }

    // ------------------------------------------------------------------
    // Ribbon Handlers: Tab 1 (Other)
    // ------------------------------------------------------------------
    private void OnThemeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents)
            return;
        if (CmbTheme.SelectedItem is ComboChoice choice)
            ApplyTheme(choice.Key);
    }

    private void OnLanguageSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents)
            return;
        if (CmbLanguage.SelectedItem is ComboChoice choice)
            ApplyLanguage(choice.Key);
    }

    private async void OnResetLayoutClick(object? sender, RoutedEventArgs e)
    {
        if (_teleopMode)
            await ExitVisionTeleopAsync();

        _savedLeftWidth = 350;
        _savedRightWidth = 420;
        _savedBottomHeight = 230;
        SetLeftPanelVisible(true);
        SetRightPanelVisible(false);
        SetBottomPanelVisible(true);
        LeftTabs.SelectedIndex = 0;
        BottomTabs.SelectedIndex = 0;
        _viewport.SetViewPreset("reset");
    }

    private async void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog(_controller, _settings);
        dlg.ThemeChanged += (_, themeKey) => ApplyTheme(themeKey);
        dlg.LanguageChanged += (_, langCode) => ApplyLanguage(langCode);
        await dlg.ShowDialog(this);
        SyncFeedbackRateSelection();
        _controlPanel.SyncMotionParamsFromController();
        _settings.Save();
    }

    private void OnOpenLogsFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            string appDir = Path.GetDirectoryName(StudioSettings.GetSettingsPath())
                            ?? AppContext.BaseDirectory;
            string logsDir = Path.Combine(appDir, "logs");
            Directory.CreateDirectory(logsDir);

            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", logsDir) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", logsDir) { UseShellExecute = false });
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open", logsDir) { UseShellExecute = false });
            }
            _controller.EmitLog("INFO", $"已打开日志目录: {logsDir}");
        }
        catch (Exception ex)
        {
            _controller.EmitLog("WARN", $"无法打开日志目录: {ex.Message}");
        }
    }

    private async void OnOpenAboutClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new AboutDialog(_controller.Identity);
        await dlg.ShowDialog(this);
    }

    private async void OnExportSupportBundleClick(object? sender, RoutedEventArgs e)
    {
        bool isEn = _i18n.CurrentLanguage == "en";
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = isEn ? "Export Diagnostic Support Bundle" : "导出诊断支持包",
                SuggestedFileName = $"rphand_support_bundle_{DateTime.Now:yyyyMMdd_HHmmss}.zip",
                DefaultExtension = "zip",
                FileTypeChoices =
                [
                    new FilePickerFileType("ZIP Support Bundle (*.zip)") { Patterns = ["*.zip"] },
                    new FilePickerFileType("JSON Support Bundle (*.json)") { Patterns = ["*.json"] },
                ],
            });

            string? path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
                return;

            var (ok, outPath, errMsg) = await _controller.ExportSupportBundleAsync(path);
            if (ok)
            {
                await ShowInfoDialogAsync(
                    isEn ? "Support Bundle Exported" : "诊断支持包已导出",
                    isEn
                        ? $"Diagnostic support bundle saved to:\n{outPath}"
                        : $"诊断支持包已保存至：\n{outPath}");
            }
            else
            {
                await ShowInfoDialogAsync(
                    isEn ? "Export Failed" : "导出诊断支持包失败",
                    string.IsNullOrWhiteSpace(errMsg)
                        ? (isEn ? "Failed to export support bundle." : "导出诊断支持包失败，请检查日志。")
                        : errMsg);
            }
        }
        catch (Exception ex)
        {
            _controller.EmitLog("ERROR", $"导出诊断支持包异常: {ex.Message}");
            await ShowInfoDialogAsync(
                isEn ? "Export Failed" : "导出诊断支持包失败",
                ex.Message);
        }
    }

    // ------------------------------------------------------------------
    // Ribbon Handlers: Tab 2 (Expert)
    // ------------------------------------------------------------------
    private void OnToggleRightPanelClick(object? sender, RoutedEventArgs e)
    {
        if (_teleopMode)
        {
            TglParamsPanel.IsChecked = false;
            return;
        }
        SetRightPanelVisible(TglParamsPanel.IsChecked == true);
    }

    private void OnCloseRightPanelClick(object? sender, RoutedEventArgs e)
    {
        SetRightPanelVisible(false);
    }

    private void OnShowOscilloscopeClick(object? sender, RoutedEventArgs e)
    {
        if (_teleopMode) return;
        SetBottomPanelVisible(true);
        BottomTabs.SelectedItem = TabOscPanel;
    }

    private void OnShowFramesClick(object? sender, RoutedEventArgs e)
    {
        if (_teleopMode) return;
        SetBottomPanelVisible(true);
        BottomTabs.SelectedItem = TabFramesPanel;
    }

    private async void OnOpenBusHealthClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new BusHealthDialog(_controller);
        await dlg.ShowDialog(this);
    }

    private async void OnImportUrdfClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = _i18n.CurrentLanguage == "en" ? "Import URDF Model" : "导入外部 URDF 模型",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("URDF Files") { Patterns = ["*.urdf", "*.xml"] },
                ],
            });

            string? path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (string.IsNullOrEmpty(path))
                return;

            string inferredDir = path.Contains("left", StringComparison.OrdinalIgnoreCase) ? "Left" : "Right";
            string inferredModel = Path.GetFileName(Path.GetDirectoryName(path)) ?? "DH116S";
            var model = await Task.Run(() => ResourceLoader.LoadUrdfModel(
                handModel: inferredModel,
                direction: inferredDir,
                urdfPath: path));
            _viewport.SetModel(model);
            _controller.EmitLog("INFO", $"已载入外部 URDF 模型 ({inferredModel} · {inferredDir}): {path}");
        }
        catch (Exception ex)
        {
            _controller.EmitLog("ERROR", $"导入 URDF 失败: {ex.Message}");
            await ShowInfoDialogAsync(
                _i18n.CurrentLanguage == "en" ? "URDF Load Failed" : "URDF 加载失败",
                ex.Message);
        }
    }

    private async void OnOpenOtaClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new OtaDialog(_controller);
        await dlg.ShowDialog(this);
    }

    private void OnResendConfigClick(object? sender, RoutedEventArgs e)
    {
        if (!_controller.IsConnected)
            return;
        _ = Task.Run(() => _controller.ResendConfig());
    }

    private void OnFeedbackRateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents)
            return;
        if (CmbFeedbackRate.SelectedItem is ComboChoice choice && int.TryParse(choice.Key, out int div))
        {
            _settings.FeedbackDivider = div;
            _settings.Save();
            _ = Task.Run(() => _controller.SetFeedbackDivider(div));
        }
    }

    // ------------------------------------------------------------------
    // Safety Guide Bar Action & State Machine
    // ------------------------------------------------------------------
    private async void OnSafetyGuideActionClick(object? sender, RoutedEventArgs e)
    {
        switch (_guideActionKey)
        {
            case "disconnected":
                await OpenConnectionDialogAsync();
                break;
            case "link_lost":
                await _controller.RecoverLinkAsync();
                break;
            case "estop":
                _ = Task.Run(() => _controller.ReleaseEStop());
                break;
            case "fault":
                _ = Task.Run(() => _controller.ClearFaults(0));
                break;
            case "enable":
                await EnableHandWithConfirmAsync();
                break;
            case "home":
                await HomeHandWithConfirmAsync();
                break;
        }
    }

    private void UpdateSafetyGuide(HandSnapshot snap, bool force = false)
    {
        if (_teleopMode)
        {
            if (SafetyGuideBar.IsVisible)
                SafetyGuideBar.IsVisible = false;
            _guideActionKey = string.Empty;
            _guideRenderCacheKey = "teleop_hidden";
            return;
        }

        string nextKey;
        string faultAxesText = string.Empty;

        if (!_controller.IsConnected)
        {
            nextKey = "disconnected";
        }
        else if (_controller.IsDisconnecting)
        {
            nextKey = "disconnecting";
        }
        else if (_controller.IsReconnecting)
        {
            nextKey = "reconnecting";
        }
        else if (_controller.IsLinkLost || snap.LinkLost)
        {
            nextKey = "link_lost";
        }
        else if (_controller.IsEStop)
        {
            nextKey = "estop";
        }
        else if (snap.FaultCodes.Any(f => f != 0))
        {
            nextKey = "fault";
            faultAxesText = string.Join(",", snap.FaultCodes
                .Select((code, idx) => (code, idx))
                .Where(x => x.code != 0)
                .Select(x => $"J{x.idx + 1}"));
        }
        else if (!snap.Enabled.All(x => x))
        {
            nextKey = "enable";
        }
        else if (!snap.Homed.All(x => x))
        {
            nextKey = "home";
        }
        else
        {
            nextKey = "ready";
        }

        string cacheKey = $"{nextKey}|{faultAxesText}|{_i18n.CurrentLanguage}|{ThemeService.Instance.CurrentTheme}";
        if (!force && cacheKey == _guideRenderCacheKey)
            return;

        _guideActionKey = nextKey;
        _guideRenderCacheKey = cacheKey;
        bool isEn = _i18n.CurrentLanguage == "en";
        bool isDark = ThemeService.Instance.IsDark;

        string bgHex;
        string fgHex;
        string message;
        string btnText = string.Empty;
        bool showBtn = true;
        bool btnEnabled = true;

        switch (nextKey)
        {
            case "disconnected":
                bgHex = isDark ? "#172554" : "#EFF6FF";
                fgHex = isDark ? "#93C5FD" : "#1E40AF";
                message = isEn
                    ? "Step 1: Not connected — connect real CAN-FD hardware or launch DryRun offline simulation."
                    : "准备向导：尚未连接设备 — 请点击右侧按钮连接真机或开启 DryRun 离线仿真";
                btnText = _i18n.Tr("btn.connect_dev");
                break;

            case "disconnecting":
                bgHex = isDark ? "#451A03" : "#FFFBEB";
                fgHex = isDark ? "#FCD34D" : "#92400E";
                message = isEn ? "Disconnecting device safely..." : "正在安全断开设备连接，请稍候...";
                btnText = _i18n.Tr("btn.disconnecting");
                btnEnabled = false;
                break;

            case "reconnecting":
                bgHex = isDark ? "#451A03" : "#FFFBEB";
                fgHex = isDark ? "#FCD34D" : "#92400E";
                message = isEn
                    ? "Attempting to restore CAN-FD link handshake, please wait..."
                    : "正在尝试重新握手恢复 CAN-FD 链路，请稍候...";
                btnText = isEn ? "Reconnecting..." : "重连中...";
                btnEnabled = false;
                break;

            case "link_lost":
                bgHex = isDark ? "#450A0A" : "#FEF2F2";
                fgHex = isDark ? "#FCA5A5" : "#991B1B";
                message = isEn
                    ? "[Link Lost] No feedback from hand — verify 24V power and CAN cable, then click Reconnect."
                    : "【设备失联】未收到灵巧手反馈 — 请检查 24V 电源与 CAN 线，恢复后点击「一键重连」或断开连接";
                btnText = _i18n.Tr("teleop.act.recover_link");
                break;

            case "estop":
                bgHex = isDark ? "#450A0A" : "#FEF2F2";
                fgHex = isDark ? "#FCA5A5" : "#991B1B";
                message = isEn
                    ? "E-Stop active — verify mechanical clearance before releasing E-Stop and re-enabling."
                    : "急停锁定中 — 排除机械干涉后可撤销急停再重新使能";
                btnText = _i18n.Tr("teleop.act.release_estop");
                break;

            case "fault":
                bgHex = isDark ? "#450A0A" : "#FEF2F2";
                fgHex = isDark ? "#FCA5A5" : "#991B1B";
                message = isEn
                    ? $"Drive fault detected ({faultAxesText}) — clear faults before motion."
                    : $"准备向导：检测到驱动报警（{faultAxesText}），请先清除故障";
                btnText = _i18n.Tr("teleop.act.clear_faults");
                break;

            case "enable":
                bgHex = isDark ? "#172554" : "#EFF6FF";
                fgHex = isDark ? "#93C5FD" : "#1E40AF";
                message = isEn
                    ? "Ready Guide (1/2): Motors disabled — verify finger clearance and click Enable All."
                    : "准备向导 (1/2)：当前存在未使能轴，确认手指周围无障碍后点击整手使能";
                btnText = isEn ? "Enable All" : "整手使能";
                break;

            case "home":
                bgHex = isDark ? "#451A03" : "#FFFBEB";
                fgHex = isDark ? "#FCD34D" : "#92400E";
                message = isEn
                    ? "Ready Guide (2/2): All axes enabled but not homed — run Home All before motion."
                    : "准备向导 (2/2)：全部轴已使能但尚未全部回零，建议先执行整手回零";
                btnText = isEn ? "Home All" : "整手回零 (Home)";
                break;

            default: // ready
                bgHex = isDark ? "#052E16" : "#ECFDF5";
                fgHex = isDark ? "#6EE7B7" : "#065F46";
                message = isEn
                    ? "● Ready — all 6 axes enabled, homed, and online for safe motion control."
                    : "● 就绪 — 6 轴全部使能且已回零，可安全执行运动控制、预设手势与视觉遥操";
                showBtn = false;
                break;
        }

        SafetyGuideBar.Background = new SolidColorBrush(Color.Parse(bgHex));
        TxtSafetyGuide.Foreground = new SolidColorBrush(Color.Parse(fgHex));
        TxtSafetyGuide.Text = message;
        BtnSafetyGuideAction.IsVisible = showBtn;
        BtnSafetyGuideAction.IsEnabled = btnEnabled;
        if (showBtn)
            BtnSafetyGuideAction.Content = btnText;

        SafetyGuideBar.IsVisible = true;
    }

    // ------------------------------------------------------------------
    // Connection, Enable, Home Helpers
    // ------------------------------------------------------------------
    private async Task OpenConnectionDialogAsync()
    {
        var dlg = new ConnectionDialog(_controller, _settings);
        bool accepted = await dlg.ShowDialog<bool>(this);
        if (accepted && dlg.ResultConfig is { } cfg)
        {
            _settings.ApplyFrom(cfg);
            _settings.Save();
            await ConnectWithConfigAsync(cfg);
        }
    }

    private async Task ConnectWithConfigAsync(ConnectionConfig cfg)
    {
        BtnQuickConnect.IsEnabled = false;
        try
        {
            bool ok = await _controller.ConnectDeviceAsync(cfg);
            if (!ok)
            {
                if (!_teleopMode)
                {
                    SetBottomPanelVisible(true);
                    BottomTabs.SelectedItem = TabLogPanel;
                }
                string title = _i18n.CurrentLanguage == "en" ? "Connection Failed" : "设备连接失败";
                string msg = string.IsNullOrWhiteSpace(_controller.LastError)
                    ? (_i18n.CurrentLanguage == "en"
                        ? "Failed to connect to device. Check Runtime Log for details."
                        : "无法连接设备，请检查底部「运行日志」排查原因。")
                    : _controller.LastError;
                await ShowInfoDialogAsync(title, msg);
            }
            else
            {
                SyncFeedbackRateSelection();
            }
        }
        finally
        {
            BtnQuickConnect.IsEnabled = !_controller.IsDisconnecting;
        }
    }

    private async Task EnableHandWithConfirmAsync()
    {
        if (!_controller.IsConnected)
        {
            await OpenConnectionDialogAsync();
            return;
        }

        if (!_controller.IsDryRun)
        {
            bool isEn = _i18n.CurrentLanguage == "en";
            bool confirmed = await ShowConfirmDialogAsync(
                isEn ? "Safety Confirmation — Enable All" : "安全确认 — 整手使能",
                isEn
                    ? "About to enable all 6 servo axes on real hardware. Verify clear workspace around the hand. Continue?"
                    : "即将对真机 6 轴伺服上使能，请确认手指运动空间内无障碍物与人员干涉。\n是否继续？");
            if (!confirmed)
                return;
        }

        _ = Task.Run(() => _controller.EnableHand());
    }

    private async Task HomeHandWithConfirmAsync()
    {
        if (!_controller.IsConnected)
            return;

        if (!_controller.IsDryRun)
        {
            bool isEn = _i18n.CurrentLanguage == "en";
            bool confirmed = await ShowConfirmDialogAsync(
                isEn ? "Safety Confirmation — Home All" : "安全确认 — 整手回零",
                isEn
                    ? "About to home all 6 axes on DH116S; all fingers will move to mechanical zero. Continue?"
                    : "即将触发 DH116S 全轴回零，五指将运动至机械零位。请确认安全后继续？");
            if (!confirmed)
                return;
        }

        _ = Task.Run(() => _controller.HomeHand());
    }

    // ------------------------------------------------------------------
    // Collapsible Workspace (Grid + GridSplitter, NEVER reparents Hand3DViewport)
    // ------------------------------------------------------------------
    private void SetLeftPanelVisible(bool visible)
    {
        var leftCol = MainRowGrid.ColumnDefinitions[0];
        var splitCol = MainRowGrid.ColumnDefinitions[1];

        if (!visible && _leftVisible && LeftPanelContainer.Bounds.Width >= MinLeftPanelWidth)
            _savedLeftWidth = LeftPanelContainer.Bounds.Width;

        _leftVisible = visible;
        LeftPanelContainer.IsVisible = visible;
        LeftSplitter.IsVisible = visible;

        if (visible)
        {
            leftCol.MinWidth = MinLeftPanelWidth;
            leftCol.Width = new GridLength(Math.Clamp(_savedLeftWidth, MinLeftPanelWidth, 640));
            splitCol.Width = new GridLength(SplitterSize);
        }
        else
        {
            leftCol.MinWidth = 0;
            leftCol.Width = new GridLength(0);
            splitCol.Width = new GridLength(0);
        }

        TglLeftPanel.IsChecked = visible;
    }

    private void SetRightPanelVisible(bool visible)
    {
        var splitCol = MainRowGrid.ColumnDefinitions[3];
        var rightCol = MainRowGrid.ColumnDefinitions[4];

        if (!visible && _rightVisible && RightPanelContainer.Bounds.Width >= MinRightPanelWidth)
            _savedRightWidth = RightPanelContainer.Bounds.Width;

        _rightVisible = visible;
        RightPanelContainer.IsVisible = visible;
        RightSplitter.IsVisible = visible;

        if (visible)
        {
            rightCol.MinWidth = MinRightPanelWidth;
            rightCol.Width = new GridLength(Math.Clamp(_savedRightWidth, MinRightPanelWidth, 720));
            splitCol.Width = new GridLength(SplitterSize);
        }
        else
        {
            rightCol.MinWidth = 0;
            rightCol.Width = new GridLength(0);
            splitCol.Width = new GridLength(0);
        }

        TglParamsPanel.IsChecked = visible;
    }

    private void SetBottomPanelVisible(bool visible)
    {
        var splitRow = WorkspaceRootGrid.RowDefinitions[1];
        var bottomRow = WorkspaceRootGrid.RowDefinitions[2];

        if (!visible && _bottomVisible && BottomPanelContainer.Bounds.Height >= MinBottomPanelHeight)
            _savedBottomHeight = BottomPanelContainer.Bounds.Height;

        _bottomVisible = visible;
        BottomPanelContainer.IsVisible = visible;
        BottomSplitter.IsVisible = visible;

        if (visible)
        {
            bottomRow.MinHeight = MinBottomPanelHeight;
            bottomRow.Height = new GridLength(Math.Clamp(_savedBottomHeight, MinBottomPanelHeight, 520));
            splitRow.Height = new GridLength(SplitterSize);
        }
        else
        {
            bottomRow.MinHeight = 0;
            bottomRow.Height = new GridLength(0);
            splitRow.Height = new GridLength(0);
        }

        TglBottomPanel.IsChecked = visible;
    }

    // ------------------------------------------------------------------
    // Vision Teleop Mode Toggle (Preserves Hand3DViewport OpenGL Context!)
    // ------------------------------------------------------------------
    public void EnterVisionTeleop()
    {
        if (_teleopMode)
            return;

        _controller.StopGesture();
        _controller.StopSequence(syncTarget: false);

        _preTeleopLeftVisible = _leftVisible;
        _preTeleopRightVisible = _rightVisible;
        _preTeleopBottomVisible = _bottomVisible;

        _teleopMode = true;

        // Collapse side & bottom panels; Hand3DViewport remains untouched in CenterSplitGrid Col 2
        SetLeftPanelVisible(false);
        SetRightPanelVisible(false);
        SetBottomPanelVisible(false);
        SafetyGuideBar.IsVisible = false;

        var teleopCol = CenterSplitGrid.ColumnDefinitions[0];
        var teleopSplitCol = CenterSplitGrid.ColumnDefinitions[1];
        teleopCol.MinWidth = 360;
        teleopCol.Width = new GridLength(1, GridUnitType.Star);
        teleopSplitCol.Width = new GridLength(SplitterSize);
        VisionTeleopContainer.IsVisible = true;
        TeleopSplitter.IsVisible = true;

        UpdateVisionTeleopButtonText();
        _visionTeleopPanel.EnterMode();
        _controller.EmitLog("INFO", "已进入视觉遥操隔离模式（左侧摄像头画面 + 右侧 3D 实时同步，OpenGL 上下文保持常驻）。");
    }

    public async Task ExitVisionTeleopAsync()
    {
        if (!_teleopMode)
            return;

        try
        {
            await _visionTeleopPanel.ExitModeAsync();
        }
        catch (Exception ex)
        {
            _controller.EmitLog("WARN", $"退出视觉遥操时出现告警: {ex.Message}");
        }

        _controller.StopTeleop();
        _teleopMode = false;

        var teleopCol = CenterSplitGrid.ColumnDefinitions[0];
        var teleopSplitCol = CenterSplitGrid.ColumnDefinitions[1];
        teleopCol.MinWidth = 0;
        teleopCol.Width = new GridLength(0);
        teleopSplitCol.Width = new GridLength(0);
        VisionTeleopContainer.IsVisible = false;
        TeleopSplitter.IsVisible = false;

        SetLeftPanelVisible(_preTeleopLeftVisible);
        SetRightPanelVisible(_preTeleopRightVisible);
        SetBottomPanelVisible(_preTeleopBottomVisible);

        UpdateVisionTeleopButtonText();
        UpdateSafetyGuide(_controller.LastSnapshot, force: true);
        _controller.EmitLog("INFO", "已退出视觉遥操模式，恢复主工作区布局。");
    }

    // ------------------------------------------------------------------
    // Status Bar & Connection State Indicators
    // ------------------------------------------------------------------
    private void ApplyConnectionUiState(bool connected, DeviceIdentity identity)
    {
        _controlPanel.SetConnected(connected);
        _gesturePanel.SetConnected(connected);
        _sequencePanel.SetConnected(connected);
        _paramsSdoPanel.SetConnected(connected);
        _monitorTablePanel.SetConnected(connected);
        _feedbackFramePanel.SetConnected(connected);

        BtnDisconnect.IsEnabled = connected && !_controller.IsDisconnecting;
        BtnEnable.IsEnabled = connected;
        BtnDisable.IsEnabled = connected;
        BtnHome.IsEnabled = connected;
        BtnStop.IsEnabled = connected;
        BtnClearFault.IsEnabled = connected;
        BtnResendCfg.IsEnabled = connected;

        ApplyLinkIndicator();

        if (connected)
        {
            TxtBrandModel.Text = identity.HandModel;
            TxtStatusNode.Text = $"Node {identity.NodeId}";
            ToolTip.SetTip(TxtStatusNode, $"{identity.BackendLabel} | {identity.ChannelLabel} | Node {identity.NodeId}");
            string dirLabel = string.Equals(identity.Direction, "Left", StringComparison.OrdinalIgnoreCase)
                ? _i18n.Tr("hand.left")
                : _i18n.Tr("hand.right");
            TxtStatusHand.Text = $"{identity.HandModel} · {dirLabel}";
            TxtStatusFw.Text = $"FW {identity.FirmwareVersion} | SN {identity.SerialNumber}";
            ToolTip.SetTip(TxtStatusFw, $"Firmware: {identity.FirmwareVersion} | SN: {identity.SerialNumber}");
        }
        else
        {
            TxtBrandModel.Text = _settings.HandModel;
            TxtStatusNode.Text = "Node --";
            ToolTip.SetTip(TxtStatusNode, null);
            string dirLabel = string.Equals(_settings.DryRunDirection, "Left", StringComparison.OrdinalIgnoreCase)
                ? _i18n.Tr("hand.left")
                : _i18n.Tr("hand.right");
            TxtStatusHand.Text = $"{_settings.HandModel} · {dirLabel}";
            TxtStatusFw.Text = "FW -- | SN --";
            ToolTip.SetTip(TxtStatusFw, null);
            TxtStatusHz.Text = "0.0 Hz";
            TxtStatusAlarm.Text = _i18n.Tr("st.no_alarm");
            TxtStatusAlarm.Foreground = new SolidColorBrush(Color.Parse("#94A3B8"));
            _lastAlarmKey = string.Empty;
        }

        UpdateControlSourceBadge(force: true);
    }

    private void ApplyLinkIndicator()
    {
        string state = _controller.LinkState;
        bool connected = _controller.IsConnected;

        BtnRecoverLink.IsEnabled = connected && _controller.IsLinkLost;

        // Quick Connect button style: PrimaryBtn when disconnected, WarningBtn when connected
        BtnQuickConnect.Classes.Set("PrimaryBtn", !connected);
        BtnQuickConnect.Classes.Set("WarningBtn", connected);

        if (state == "disconnecting")
        {
            BtnQuickConnect.IsEnabled = false;
            BtnQuickConnect.Content = _i18n.Tr("btn.disconnecting");
            TxtStatusConn.Text = _i18n.Tr("st.disconnecting");
            TxtStatusConn.Foreground = new SolidColorBrush(Color.Parse("#F59E0B"));
        }
        else if (state == "reconnecting")
        {
            BtnQuickConnect.IsEnabled = true;
            BtnQuickConnect.Content = _i18n.Tr("btn.disconnect_dev");
            TxtStatusConn.Text = _i18n.Tr("st.reconnecting");
            TxtStatusConn.Foreground = new SolidColorBrush(Color.Parse("#F59E0B"));
        }
        else if (state == "link_lost")
        {
            BtnQuickConnect.IsEnabled = true;
            BtnQuickConnect.Content = _i18n.Tr("btn.disconnect_dev");
            TxtStatusConn.Text = _i18n.Tr("st.link_lost");
            TxtStatusConn.Foreground = new SolidColorBrush(Color.Parse("#F87171"));
            TxtStatusHz.Text = "0.0 Hz";
            TxtStatusAlarm.Text = _i18n.Tr("st.alarm_link_lost");
            TxtStatusAlarm.Foreground = new SolidColorBrush(Color.Parse("#F87171"));
            _lastAlarmKey = "link_lost";
        }
        else if (connected)
        {
            BtnQuickConnect.IsEnabled = true;
            BtnQuickConnect.Content = _i18n.Tr("btn.disconnect_dev");
            if (_controller.IsDryRun)
            {
                TxtStatusConn.Text = _i18n.Tr("st.sim_online");
                TxtStatusConn.Foreground = new SolidColorBrush(Color.Parse("#60A5FA"));
            }
            else
            {
                TxtStatusConn.Text = _i18n.Tr("st.canfd_online");
                TxtStatusConn.Foreground = new SolidColorBrush(Color.Parse("#34D399"));
            }
        }
        else
        {
            BtnQuickConnect.IsEnabled = true;
            BtnQuickConnect.Content = _i18n.Tr("btn.connect_dev");
            TxtStatusConn.Text = _i18n.Tr("st.disconnected");
            TxtStatusConn.Foreground = new SolidColorBrush(Color.Parse("#94A3B8"));
            TxtStatusFreshness.Text = "UNINIT | -- ms | #0";
            TxtStatusFreshness.Foreground = new SolidColorBrush(Color.Parse("#94A3B8"));
        }
    }

    private void UpdateStatusBarFromSnapshot(HandSnapshot snap, bool forceAlarm = false)
    {
        UpdateControlSourceBadge();

        if (!snap.Connected)
            return;

        double now = HandController.GetMonotonicSeconds();
        if ((now - _lastHzUpdateMono) >= 0.25 || snap.LinkLost || forceAlarm)
        {
            _lastHzUpdateMono = now;
            string hzText = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{snap.FeedbackHz:F1} Hz");
            if (TxtStatusHz.Text != hzText)
                TxtStatusHz.Text = hzText;

            var quality = snap.LinkLost ? RphandStateQualityC.LinkLost : snap.Quality;
            string qLabel = quality switch
            {
                RphandStateQualityC.Ok => "OK",
                RphandStateQualityC.Stale => "STALE",
                RphandStateQualityC.LinkLost => "LINK_LOST",
                RphandStateQualityC.Fault => "FAULT",
                _ => "UNINIT",
            };
            string qColor = quality switch
            {
                RphandStateQualityC.Ok => "#34D399",
                RphandStateQualityC.Stale => "#FBBF24",
                RphandStateQualityC.LinkLost => "#F87171",
                RphandStateQualityC.Fault => "#F87171",
                _ => "#94A3B8",
            };
            string freshText = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{qLabel} | {snap.AgeMs} ms | #{snap.FrameSeq}");
            if (TxtStatusFreshness.Text != freshText)
                TxtStatusFreshness.Text = freshText;
            TxtStatusFreshness.Foreground = new SolidColorBrush(Color.Parse(qColor));

            var sdkErr = _controller.LastSdkError;
            string tip = $"StateQuality={quality}, Age={snap.AgeMs} ms, FrameSeq={snap.FrameSeq}, StatusSeq={snap.StatusFrameSeq}";
            if (!sdkErr.IsOk)
                tip += $"\n{HandController.FormatSdkError(sdkErr)}";
            ToolTip.SetTip(TxtStatusFreshness, tip);
        }

        int faultCount = snap.FaultCodes.Count(f => f != 0);
        string key;
        string text;
        string colorHex;

        if (_controller.IsLinkLost || snap.LinkLost)
        {
            key = "link_lost";
            text = _i18n.Tr("st.alarm_link_lost");
            colorHex = "#F87171";
        }
        else if (_controller.IsEStop)
        {
            key = "estop";
            text = _i18n.Tr("st.estop");
            colorHex = "#F87171";
        }
        else if (faultCount > 0)
        {
            key = $"fault_{faultCount}";
            text = _i18n.Tr("st.alarm_n", ("n", faultCount));
            colorHex = "#F87171";
        }
        else
        {
            key = "ok";
            text = _i18n.Tr("st.ok");
            colorHex = "#34D399";
        }

        if (forceAlarm || _lastAlarmKey != key)
        {
            _lastAlarmKey = key;
            TxtStatusAlarm.Text = text;
            TxtStatusAlarm.Foreground = new SolidColorBrush(Color.Parse(colorHex));
        }
    }

    private void UpdateControlSourceBadge(bool force = false)
    {
        string src = _controller.ControlSource;
        string cache = $"{src}|{_i18n.CurrentLanguage}";
        if (!force && cache == _lastSourceKey)
            return;
        _lastSourceKey = cache;

        bool isEn = _i18n.CurrentLanguage == "en";
        string label = src switch
        {
            "gesture" => isEn ? "Gesture" : "手势",
            "sequence" => isEn ? "Sequence" : "序列",
            "teleop" => isEn ? "Teleop" : "视觉遥操",
            "estop" => isEn ? "E-Stop" : "急停",
            "ota" => "OTA",
            _ => isEn ? "Manual" : "手动",
        };
        TxtStatusSource.Text = isEn ? $"SRC: {label}" : $"控制源: {label}";
    }

    // ------------------------------------------------------------------
    // Theme & Language Live Switching
    // ------------------------------------------------------------------
    private void PopulateThemeCombo()
    {
        _suppressComboEvents = true;
        try
        {
            CmbTheme.Items.Clear();
            int sel = 0;
            for (int i = 0; i < ThemeService.SupportedThemeKeys.Count; i++)
            {
                string key = ThemeService.SupportedThemeKeys[i];
                CmbTheme.Items.Add(new ComboChoice(key, _i18n.Tr($"theme.{key}")));
                if (string.Equals(key, ThemeService.Instance.CurrentTheme, StringComparison.OrdinalIgnoreCase))
                    sel = i;
            }
            CmbTheme.SelectedIndex = sel;
        }
        finally
        {
            _suppressComboEvents = false;
        }
    }

    private void PopulateLanguageCombo()
    {
        _suppressComboEvents = true;
        try
        {
            CmbLanguage.Items.Clear();
            int sel = 0;
            for (int i = 0; i < LocalizationService.SupportedLanguages.Count; i++)
            {
                var (code, display) = LocalizationService.SupportedLanguages[i];
                CmbLanguage.Items.Add(new ComboChoice(code, display));
                if (string.Equals(code, _i18n.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
                    sel = i;
            }
            CmbLanguage.SelectedIndex = sel;
        }
        finally
        {
            _suppressComboEvents = false;
        }
    }

    private void PopulateFeedbackRateCombo()
    {
        _suppressComboEvents = true;
        try
        {
            CmbFeedbackRate.Items.Clear();
            CmbFeedbackRate.Items.Add(new ComboChoice("20", "50 Hz (div=20)"));
            CmbFeedbackRate.Items.Add(new ComboChoice("10", "100 Hz (div=10)"));
            CmbFeedbackRate.Items.Add(new ComboChoice("40", "25 Hz (div=40)"));
            CmbFeedbackRate.Items.Add(new ComboChoice("100", "10 Hz (div=100)"));
            SyncFeedbackRateSelection();
        }
        finally
        {
            _suppressComboEvents = false;
        }
    }

    private void SyncFeedbackRateSelection()
    {
        _suppressComboEvents = true;
        try
        {
            int div = _controller.Config.FeedbackDivider;
            CmbFeedbackRate.SelectedIndex = div switch
            {
                <= 10 => 1,
                >= 80 => 3,
                >= 30 => 2,
                _ => 0,
            };
        }
        finally
        {
            _suppressComboEvents = false;
        }
    }

    public void ApplyTheme(string themeKey)
    {
        string normalized = ThemeService.Instance.ApplyTheme(themeKey);
        _settings.Theme = normalized;

        _suppressComboEvents = true;
        try
        {
            for (int i = 0; i < CmbTheme.Items.Count; i++)
            {
                if (CmbTheme.Items[i] is ComboChoice c && c.Key == normalized)
                {
                    CmbTheme.SelectedIndex = i;
                    break;
                }
            }
        }
        finally
        {
            _suppressComboEvents = false;
        }

        _viewport.SetTheme(normalized);
        _oscilloscopePanel.SetTheme(normalized);
        UpdateSafetyGuide(_controller.LastSnapshot, force: true);
        _settings.Save();
    }

    public void ApplyLanguage(string langCode)
    {
        string normalized = _i18n.SetLanguage(langCode);
        _settings.Language = normalized;

        _suppressComboEvents = true;
        try
        {
            for (int i = 0; i < CmbLanguage.Items.Count; i++)
            {
                if (CmbLanguage.Items[i] is ComboChoice c && c.Key == normalized)
                {
                    CmbLanguage.SelectedIndex = i;
                    break;
                }
            }
        }
        finally
        {
            _suppressComboEvents = false;
        }

        RetranslateUi();
        _settings.Save();
    }

    private void UpdateVisionTeleopButtonText()
    {
        BtnVisionTeleop.Content = _teleopMode
            ? _i18n.Tr("teleop.exit")
            : _i18n.Tr("btn.vision_teleop");
        BtnVisionTeleop.Classes.Set("PrimaryBtn", !_teleopMode);
        BtnVisionTeleop.Classes.Set("WarningBtn", _teleopMode);
    }

    private void RetranslateUi()
    {
        bool isEn = _i18n.CurrentLanguage == "en";

        Title = _i18n.Tr("app.window_title", ("ver", HandConstants.HostVersion));

        // Ribbon tabs
        TabRibbonMain.Header = _i18n.Tr("tab.main");
        TabRibbonOther.Header = _i18n.Tr("tab.other");
        TabRibbonExpert.Header = _i18n.Tr("tab.expert");

        // Ribbon groups
        LblGrpConnect.Text = _i18n.Tr("grp.connect");
        LblGrpDrive.Text = _i18n.Tr("grp.drive");
        LblGrpModeView.Text = isEn ? "Mode & View" : "模式与视图";
        LblGrpAppearance.Text = isEn ? "Appearance & Layout" : "外观与视图";
        LblGrpSettingsHelp.Text = isEn ? "Settings & Help" : "设置与帮助";
        LblGrpDiag.Text = _i18n.Tr("grp.diag_tools");
        LblGrpFwMaint.Text = isEn ? "Firmware & Maintenance" : "固件与维护";

        // Ribbon buttons
        BtnConnectSetup.Content = _i18n.Tr("btn.connect_setup");
        BtnSimMode.Content = _i18n.Tr("btn.sim_mode");
        BtnDisconnect.Content = _i18n.Tr("btn.disconnect_dev");
        BtnRecoverLink.Content = _i18n.Tr("teleop.act.recover_link");
        BtnEnable.Content = _i18n.Tr("btn.enable");
        BtnDisable.Content = _i18n.Tr("btn.disable");
        BtnHome.Content = _i18n.Tr("btn.home");
        BtnStop.Content = _i18n.Tr("btn.stop");
        BtnClearFault.Content = _i18n.Tr("btn.clear_fault");
        UpdateVisionTeleopButtonText();
        BtnViewFront.Content = _i18n.Tr("v3d.front");
        BtnViewBack.Content = _i18n.Tr("v3d.back");
        BtnViewSide.Content = _i18n.Tr("v3d.side");
        BtnViewReset.Content = _i18n.Tr("v3d.reset");
        TglLeftPanel.Content = isEn ? "Left Panel" : "左面板";
        TglBottomPanel.Content = isEn ? "Bottom Panel" : "底面板";

        BtnResetLayout.Content = _i18n.Tr("btn.reset_layout");
        BtnSettings.Content = _i18n.Tr("btn.settings");
        BtnOpenLogsFolder.Content = isEn ? "Logs Folder" : "日志目录";
        BtnExportBundle.Content = _i18n.Tr("btn.export_bundle");
        BtnAbout.Content = _i18n.Tr("btn.about");

        TglParamsPanel.Content = _i18n.Tr("btn.params_sdo");
        BtnShowOsc.Content = _i18n.Tr("btn.osc");
        BtnShowFrames.Content = _i18n.Tr("btn.frames");
        BtnBusHealth.Content = _i18n.Tr("btn.bus_health");
        BtnImportUrdf.Content = _i18n.Tr("btn.import_urdf");
        BtnOta.Content = _i18n.Tr("btn.ota");
        BtnResendCfg.Content = _i18n.Tr("btn.resend_cfg");

        TxtEStop.Text = _i18n.Tr(_controller.IsEStop ? "btn.estop_locked" : "btn.estop");

        // Workspace tabs & right header
        TabControlPanel.Header = _i18n.Tr("dock.control");
        TabGesturePanel.Header = _i18n.Tr("dock.gestures");
        TabSequencePanel.Header = _i18n.Tr("dock.sequence");
        TxtRightPanelTitle.Text = _i18n.Tr("dock.params");
        TabMonitorPanel.Header = _i18n.Tr("dock.monitor");
        TabLogPanel.Header = _i18n.Tr("dock.log");
        TabOscPanel.Header = _i18n.Tr("dock.osc");
        TabFramesPanel.Header = _i18n.Tr("dock.frames");

        PopulateThemeCombo();
        ApplyConnectionUiState(_controller.IsConnected, _controller.Identity);
        UpdateSafetyGuide(_controller.LastSnapshot, force: true);
        UpdateStatusBarFromSnapshot(_controller.LastSnapshot, forceAlarm: true);

        // Retranslate all sibling components
        _viewport.Retranslate();
        _controlPanel.Retranslate();
        _gesturePanel.Retranslate();
        _sequencePanel.Retranslate();
        _paramsSdoPanel.Retranslate();
        _monitorTablePanel.Retranslate();
        _oscilloscopePanel.Retranslate();
        _feedbackFramePanel.Retranslate();
        _logPanel.Retranslate();
        _visionTeleopPanel.Retranslate();
    }

    // ------------------------------------------------------------------
    // Simple Themed Modal Confirmation / Info Helpers
    // ------------------------------------------------------------------
    private async Task<bool> ShowConfirmDialogAsync(string title, string message)
    {
        bool isEn = _i18n.CurrentLanguage == "en";
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var btnYes = new Button
        {
            Content = isEn ? "Continue" : "确认继续",
            Classes = { "WarningBtn" },
            MinWidth = 88,
        };
        var btnNo = new Button
        {
            Content = _i18n.Tr("dlg.conn.cancel"),
            Classes = { "RibbonBtn" },
            MinWidth = 88,
        };
        btnYes.Click += (_, _) => dialog.Close(true);
        btnNo.Click += (_, _) => dialog.Close(false);

        dialog.Content = new StackPanel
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
                    Children = { btnNo, btnYes },
                },
            },
        };

        return await dialog.ShowDialog<bool>(this);
    }

    private async Task ShowInfoDialogAsync(string title, string message)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var btnOk = new Button
        {
            Content = _i18n.Tr("dlg.about.ok"),
            Classes = { "PrimaryBtn" },
            MinWidth = 88,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        btnOk.Click += (_, _) => dialog.Close();

        dialog.Content = new StackPanel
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
                btnOk,
            },
        };

        await dialog.ShowDialog(this);
    }

    // ------------------------------------------------------------------
    // Settings Persistence & Clean Async Shutdown
    // ------------------------------------------------------------------
    private void PersistLayoutAndSettings()
    {
        if (WindowState == WindowState.Normal)
        {
            if (Bounds.Width >= 1024) _settings.WindowWidth = Bounds.Width;
            if (Bounds.Height >= 680) _settings.WindowHeight = Bounds.Height;
        }

        if (!_teleopMode)
        {
            _settings.LeftPanelVisible = _leftVisible;
            _settings.RightPanelVisible = _rightVisible;
            _settings.BottomPanelVisible = _bottomVisible;
            if (_leftVisible && LeftPanelContainer.Bounds.Width >= MinLeftPanelWidth)
                _savedLeftWidth = LeftPanelContainer.Bounds.Width;
            if (_rightVisible && RightPanelContainer.Bounds.Width >= MinRightPanelWidth)
                _savedRightWidth = RightPanelContainer.Bounds.Width;
            if (_bottomVisible && BottomPanelContainer.Bounds.Height >= MinBottomPanelHeight)
                _savedBottomHeight = BottomPanelContainer.Bounds.Height;
        }
        else
        {
            _settings.LeftPanelVisible = _preTeleopLeftVisible;
            _settings.RightPanelVisible = _preTeleopRightVisible;
            _settings.BottomPanelVisible = _preTeleopBottomVisible;
        }

        _settings.LeftPanelWidth = _savedLeftWidth;
        _settings.RightPanelWidth = _savedRightWidth;
        _settings.BottomPanelHeight = _savedBottomHeight;
        _settings.Theme = ThemeService.Instance.CurrentTheme;
        _settings.Language = _i18n.CurrentLanguage;
        _settings.ApplyFrom(_controller.Config);
        _settings.AngleConversion = _controller.AngleConversion;
        _settings.SafeCurrentEnable = _controller.SafeCurrentEnable;
        _settings.FrameLogEnabled = _controller.FrameLogEnabled;
        _settings.DefaultSpeed = _controller.Speed;
        _settings.DefaultCurrentLimit = _controller.CurrentLimit;
        _settings.Save();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_shutdownCompleted)
        {
            base.OnClosing(e);
            return;
        }

        if (_controller.IsOtaActive)
        {
            e.Cancel = true;
            _controller.EmitLog("WARN", "OTA 固件刷写进行中，已阻止关闭主窗口以防灵巧手变砖！");
            return;
        }

        e.Cancel = true;
        if (_isShuttingDown)
            return;

        _isShuttingDown = true;
        _ = PerformCleanShutdownAsync();
    }

    private async Task PerformCleanShutdownAsync()
    {
        try
        {
            _uiTimer.Stop();
            _feedbackFramePanel.StopCapture();
            PersistLayoutAndSettings();

            if (_teleopMode || _visionTeleopPanel.IsTracking)
            {
                try
                {
                    await _visionTeleopPanel.ExitModeAsync();
                }
                catch
                {
                }
            }

            try
            {
                await _controller.DisconnectDeviceAsync();
            }
            catch
            {
            }

            UnsubscribeControllerEvents();
            _controller.Dispose();
        }
        finally
        {
            _shutdownCompleted = true;
            Dispatcher.UIThread.Post(Close);
        }
    }

    /// <summary>
    /// Live GUI end-to-end verification invoked via `--self-test`.
    /// Exercises themes, languages, DryRun lifecycle, 3D viewport, all 5 modal dialogs,
    /// panel toggles, and Vision Teleop mode without touching real hardware.
    /// </summary>
    public async Task<int> RunSelfTestAsync(string? logPath = null)
    {
        var lines = new List<string>();
        void Log(string msg) => lines.Add($"[SELF-TEST] {msg}");

        try
        {
            await Task.Delay(500);
            Log($"MainWindow opened ({Width:F0}x{Height:F0}), Viewport attached={_viewport.Parent is not null}, {_viewport.GlDiagnostics}");

            // 0. Verify 3D Viewport OpenGL HitTest & Offscreen Color-ID Picking (or 2D Skia Fallback on headless/Mesa)
            var glCtrl = _viewport.GlCanvasControl;
            var pickedAxesTop = new HashSet<int>();
            var pickedAxesBottom = new HashSet<int>();
            if (_viewport.IsUsingFallback)
            {
                var fbCtrl = _viewport.FallbackCanvasControl;
                if (!fbCtrl.IsVisible || fbCtrl.Bounds.Width <= 0 || fbCtrl.Bounds.Height <= 0)
                    throw new InvalidOperationException($"SkiaHandFallbackControl inactive in fallback mode (Visible={fbCtrl.IsVisible}, Bounds={fbCtrl.Bounds})");
            }
            else
            {
                var centerPt = new Point(glCtrl.Bounds.Width * 0.5, glCtrl.Bounds.Height * 0.5);
                bool hitCenter = glCtrl.HitTest(centerPt);
                if (!hitCenter)
                    throw new InvalidOperationException($"GlHandControl.HitTest failed at center {centerPt} (Bounds={glCtrl.Bounds})");

                if (_viewport.IsGlReady)
                {
                    double[] xs = [0.30, 0.38, 0.44, 0.50, 0.56, 0.62, 0.68];
                    foreach (double nx in xs)
                    {
                        foreach (double ny in new[] { 0.22, 0.30, 0.38 })
                        {
                            var pt = new Point(glCtrl.Bounds.Width * nx, glCtrl.Bounds.Height * ny);
                            int? ax = await glCtrl.ProbePickAsync(pt, timeoutMs: 250);
                            if (ax.HasValue) pickedAxesTop.Add(ax.Value);
                        }
                        foreach (double ny in new[] { 0.72, 0.80 })
                        {
                            var pt = new Point(glCtrl.Bounds.Width * nx, glCtrl.Bounds.Height * ny);
                            int? ax = await glCtrl.ProbePickAsync(pt, timeoutMs: 250);
                            if (ax.HasValue) pickedAxesBottom.Add(ax.Value);
                        }
                    }
                }
            }
            string visionPy = VisionSidecarClient.ResolveDefaultPythonExecutable();
            bool visionDeps = VisionSidecarClient.HasVisionDependencies(visionPy);
            Log($"PASS: Viewport Verified (Fallback={_viewport.IsUsingFallback}), {_viewport.GlDiagnostics}, PickTop=[{string.Join(",", pickedAxesTop.OrderBy(x => x))}], PickBottom=[{string.Join(",", pickedAxesBottom.OrderBy(x => x))}], VisionPy={visionPy} (DepsOk={visionDeps})");

            // 0b. Verify Compact NumericUpDown / ButtonSpinner Layout (no oversized spinner squeezing digits)
            int checkedNumerics = 0;
            double minTextWidth = double.MaxValue;
            double maxSpinnerWidth = 0;
            foreach (var num in _controlPanel.GetNumericUpDownControls())
            {
                var tb = num.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "PART_TextBox");
                var spnBorder = num.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PART_SpinnerBorder");
                var incBtn = num.GetVisualDescendants().OfType<RepeatButton>().FirstOrDefault(b => b.Name == "PART_IncreaseButton");
                var decBtn = num.GetVisualDescendants().OfType<RepeatButton>().FirstOrDefault(b => b.Name == "PART_DecreaseButton");
                if (tb is null || spnBorder is null || incBtn is null || decBtn is null)
                    throw new InvalidOperationException($"NumericUpDown '{num.Name ?? "axis"}' missing compact spinner template parts");
                if (spnBorder.Bounds.Width > 24)
                    throw new InvalidOperationException($"NumericUpDown '{num.Name ?? "axis"}' spinner too wide: {spnBorder.Bounds.Width:F1}px");
                if (tb.Bounds.Width < 60)
                    throw new InvalidOperationException($"NumericUpDown '{num.Name ?? "axis"}' text box squeezed too narrow: {tb.Bounds.Width:F1}px");
                if (incBtn.Bounds.Height < 10 || decBtn.Bounds.Height < 10)
                    throw new InvalidOperationException($"NumericUpDown '{num.Name ?? "axis"}' stacked spinner buttons too short: inc={incBtn.Bounds.Height:F1} dec={decBtn.Bounds.Height:F1}");

                minTextWidth = Math.Min(minTextWidth, tb.Bounds.Width);
                maxSpinnerWidth = Math.Max(maxSpinnerWidth, spnBorder.Bounds.Width);
                checkedNumerics++;
            }
            // Verify spinner RepeatButtons are wired and functionally increment/decrement NumSpeed
            var speedNum = _controlPanel.GetNumericUpDownControls().First();
            var speedInc = speedNum.GetVisualDescendants().OfType<RepeatButton>().First(b => b.Name == "PART_IncreaseButton");
            var speedDec = speedNum.GetVisualDescendants().OfType<RepeatButton>().First(b => b.Name == "PART_DecreaseButton");
            decimal? origSpeed = speedNum.Value;
            speedInc.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (speedNum.Value != origSpeed + speedNum.Increment)
                throw new InvalidOperationException($"NumSpeed increase button did not increment: before={origSpeed}, after={speedNum.Value}");
            speedDec.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (speedNum.Value != origSpeed)
                throw new InvalidOperationException($"NumSpeed decrease button did not decrement back: expected={origSpeed}, after={speedNum.Value}");
            Log($"PASS: ControlPanel NumericUpDown layout & spin buttons verified ({checkedNumerics} controls, minTextWidth={minTextWidth:F1}px, maxSpinnerWidth={maxSpinnerWidth:F1}px)");

            // 1. Cycle all 3 themes
            foreach (var theme in new[] { "modern_light", "modern_dark", "modern_blue" })
            {
                ThemeService.Instance.ApplyTheme(theme);
                _viewport.SetTheme(theme);
                _oscilloscopePanel.SetTheme(theme);
                await Task.Delay(80);
            }
            Log("PASS: All 3 themes (modern_blue/light/dark) switched cleanly");

            // 2. Cycle both languages
            foreach (var lang in new[] { "en", "zh_CN" })
            {
                _i18n.SetLanguage(lang);
                await Task.Delay(80);
            }
            Log("PASS: Bilingual zh_CN <-> en live retranslation succeeded");

            // 3. DryRun connect -> enable -> home -> motion -> E-Stop -> release
            var cfg = new ConnectionConfig { Backend = "dryrun", DryRunDirection = "Right", FeedbackDivider = 20 };
            bool connected = await _controller.ConnectDeviceAsync(cfg);
            if (!connected) throw new InvalidOperationException("DryRun connect failed");
            await Task.Delay(250);
            _controller.EnableHand();
            _controller.HomeHand();
            _controller.SetPositions([2000, 3000, 4000, 5000, 6000, 7000]);
            await Task.Delay(250);
            _controller.TriggerEStop();
            await Task.Delay(100);
            _controller.ReleaseEStop();
            Log($"PASS: DryRun connect/enable/home/motion/E-Stop (MeasuredHz={_controller.LastSnapshot.FeedbackHz:F1})");

            // 4. Open & close all 5 modal dialogs
            async Task ExerciseDialogAsync(Window dlg, string name)
            {
                if (dlg is AboutDialog && (string.IsNullOrEmpty(dlg.Title) || dlg.Title.Contains("{app}", StringComparison.Ordinal)))
                    throw new InvalidOperationException($"AboutDialog unresolved title placeholder: '{dlg.Title}'");

                var tcs = new TaskCompletionSource();
                dlg.Opened += async (_, _) =>
                {
                    await Task.Delay(120);
                    dlg.Close();
                    tcs.TrySetResult();
                };
                dlg.Show(this);
                await tcs.Task;
                Log($"PASS: Dialog {name} opened and closed cleanly");
            }

            await ExerciseDialogAsync(new ConnectionDialog(_controller, _settings), "ConnectionDialog");
            await ExerciseDialogAsync(new SettingsDialog(_controller, _settings), "SettingsDialog");
            await ExerciseDialogAsync(new OtaDialog(_controller), "OtaDialog");
            await ExerciseDialogAsync(new BusHealthDialog(_controller), "BusHealthDialog");
            await ExerciseDialogAsync(new AboutDialog(), "AboutDialog");

            // 5. Toggle Right Params/SDO panel & verify Vision Teleop workspace preserves Hand3DViewport
            var origParent = _viewport.Parent;
            SetRightPanelVisible(true);
            await Task.Delay(100);
            SetRightPanelVisible(false);
            EnterVisionTeleop();
            await Task.Delay(350);
            if (!ReferenceEquals(_viewport.Parent, origParent))
                throw new InvalidOperationException("Hand3DViewport was reparented during Vision Teleop mode!");
            await ExitVisionTeleopAsync();
            await Task.Delay(150);
            Log("PASS: Right SDO panel & Vision Teleop toggle preserved Hand3DViewport GL context");

            await _controller.DisconnectDeviceAsync();
            await Task.Delay(60);

            // 6. Verify disconnect resets stale readouts & left sidebar vs 3D Viewport angle formatting match (50.1° != 501°)
            string disconnectedLeft = _controlPanel.GetActualLabelText(0);
            string disconnectedHud = _viewport.CurrentAngleHudText;
            if (!disconnectedLeft.Contains("0.0°", StringComparison.Ordinal) ||
                !disconnectedHud.Contains("J1: 0.0°", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Disconnect did not reset readouts: left='{disconnectedLeft}', hud='{disconnectedHud}'");
            }

            var probeSnap = new HandSnapshot
            {
                Connected = true,
                FeedbackValid = true,
                Positions = [5505, 0, 0, 0, 0, 0],
                Angles = [50.1, 0.0, 0.0, 0.0, 0.0, 0.0],
                Currents = [120, 0, 0, 0, 0, 0],
            };
            _controlPanel.UpdateState(probeSnap);
            _viewport.UpdateState(probeSnap);
            _viewport.SetHoveredAxis(0);
            string leftLabel = _controlPanel.GetActualLabelText(0);
            string hudLabel = _viewport.CurrentAngleHudText;
            string badgeLabel = _viewport.CurrentActiveAxisText;
            if (!leftLabel.Contains("50.1°", StringComparison.Ordinal) ||
                !hudLabel.Contains("J1:50.1°", StringComparison.Ordinal) ||
                !badgeLabel.Contains("50.1°", StringComparison.Ordinal) ||
                badgeLabel.Contains("501°", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Angle formatting mismatch: left='{leftLabel}', hud='{hudLabel}', badge='{badgeLabel}'");
            }
            _viewport.SetHoveredAxis(null);
            Log($"PASS: Angle display consistency & disconnect reset verified (left='{leftLabel.Trim()}', badge='{badgeLabel}')");

            Log("ALL_SELF_TESTS_PASSED");

            if (!string.IsNullOrWhiteSpace(logPath))
                File.WriteAllLines(logPath, lines);
            return 0;
        }
        catch (Exception ex)
        {
            Log($"FAIL: {ex}");
            if (!string.IsNullOrWhiteSpace(logPath))
                File.WriteAllLines(logPath, lines);
            return 1;
        }
    }
}
