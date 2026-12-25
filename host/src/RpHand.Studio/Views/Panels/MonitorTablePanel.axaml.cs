using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;

namespace RpHand.Studio.Views.Panels;

public sealed class MonitorAxisRowVm : INotifyPropertyChanged
{
    private static readonly IBrush BrushRed = SolidColorBrush.Parse("#DC2626");
    private static readonly IBrush BrushAmber = SolidColorBrush.Parse("#D97706");
    private static readonly IBrush BrushMuted = SolidColorBrush.Parse("#94A3B8");
    private static readonly IBrush BrushGreen = SolidColorBrush.Parse("#059669");
    private static readonly IBrush BrushBlue = SolidColorBrush.Parse("#2563EB");
    private static readonly IBrush BrushWhite = Brushes.White;
    private static readonly IBrush BrushTransparent = Brushes.Transparent;

    private string _axisLabel;
    private string _positionText = "--";
    private string _positionTooltip = "";
    private string _angleText = "--";
    private string _velocityText = "--";
    private string _currentText = "--";
    private string _stateText = "--";
    private string _stateTooltip = "";
    private IBrush _stateBrush = BrushMuted;
    private string _alarmText = "--";
    private string _alarmTooltip = "";
    private IBrush _alarmForeground = BrushGreen;
    private IBrush _alarmBackground = BrushTransparent;

    public AxisSpec Spec { get; }
    public IBrush AxisBrush { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MonitorAxisRowVm(AxisSpec spec)
    {
        Spec = spec;
        AxisBrush = SolidColorBrush.Parse(spec.ColorHex);
        _axisLabel = $"J{spec.AxisId} {spec.NameZh}";
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public string AxisLabel { get => _axisLabel; set => SetField(ref _axisLabel, value); }
    public string PositionText { get => _positionText; set => SetField(ref _positionText, value); }
    public string PositionTooltip { get => _positionTooltip; set => SetField(ref _positionTooltip, value); }
    public string AngleText { get => _angleText; set => SetField(ref _angleText, value); }
    public string VelocityText { get => _velocityText; set => SetField(ref _velocityText, value); }
    public string CurrentText { get => _currentText; set => SetField(ref _currentText, value); }
    public string StateText { get => _stateText; set => SetField(ref _stateText, value); }
    public string StateTooltip { get => _stateTooltip; set => SetField(ref _stateTooltip, value); }
    public IBrush StateBrush { get => _stateBrush; set => SetField(ref _stateBrush, value); }
    public string AlarmText { get => _alarmText; set => SetField(ref _alarmText, value); }
    public string AlarmTooltip { get => _alarmTooltip; set => SetField(ref _alarmTooltip, value); }
    public IBrush AlarmForeground { get => _alarmForeground; set => SetField(ref _alarmForeground, value); }
    public IBrush AlarmBackground { get => _alarmBackground; set => SetField(ref _alarmBackground, value); }

    public void UpdateInPlace(HandSnapshot snap, int i)
    {
        int pos = snap.Positions[i];
        int targetPos = snap.TargetPositions[i];
        PositionText = pos.ToString(CultureInfo.InvariantCulture);
        PositionTooltip = $"目标位: {targetPos} | 实际位: {pos}";
        AngleText = string.Create(CultureInfo.InvariantCulture, $"{snap.Angles[i]:F1}°");
        VelocityText = snap.Velocities[i].ToString(CultureInfo.InvariantCulture);
        CurrentText = snap.Currents[i].ToString(CultureInfo.InvariantCulture);

        bool stalled = i < snap.Stalled.Length && snap.Stalled[i];
        int runCode = (snap.StatusRaw[i] >> 5) & 0x07;
        string runText = HandConstants.AxisRunStates.TryGetValue(runCode, out var rt) ? rt : $"状态({runCode})";

        if (stalled)
        {
            StateText = "堵转";
            StateBrush = BrushRed;
        }
        else if (snap.TorqueReached[i])
        {
            StateText = "到力";
            StateBrush = BrushAmber;
        }
        else if (!snap.Enabled[i])
        {
            StateText = "未使能";
            StateBrush = BrushMuted;
        }
        else if (!snap.Homed[i])
        {
            StateText = "未回零";
            StateBrush = BrushAmber;
        }
        else if (snap.PositionReached[i])
        {
            StateText = "就绪 · 到位";
            StateBrush = BrushGreen;
        }
        else
        {
            StateText = "运动中";
            StateBrush = BrushBlue;
        }

        StateTooltip =
            $"使能: {(snap.Enabled[i] ? "是" : "否")} | " +
            $"回零: {(snap.Homed[i] ? "是" : "否")} | " +
            $"到位: {(snap.PositionReached[i] ? "是" : "否")} | " +
            $"运行状态: {runText} (0x{snap.StatusRaw[i]:X2})";

        int fault = snap.FaultCodes[i];
        var (alarmName, alarmTip) = HandConstants.DecodeAlarm(fault);
        AlarmText = fault == 0 ? "正常" : $"Er{fault:D2} {alarmName}";
        AlarmTooltip = alarmTip;
        if (fault == 0)
        {
            AlarmForeground = BrushGreen;
            AlarmBackground = BrushTransparent;
        }
        else
        {
            AlarmForeground = BrushWhite;
            AlarmBackground = BrushRed;
        }
    }

    public void ResetDisconnected()
    {
        PositionText = "--";
        PositionTooltip = "";
        AngleText = "--";
        VelocityText = "--";
        CurrentText = "--";
        StateText = "--";
        StateBrush = BrushMuted;
        StateTooltip = "";
        AlarmText = "--";
        AlarmForeground = BrushMuted;
        AlarmBackground = BrushTransparent;
        AlarmTooltip = "";
    }
}

public partial class MonitorTablePanel : UserControl
{
    private const double MinRefreshSeconds = 0.08; // <= 12.5 Hz human-readable refresh

    private readonly HandController? _controller;
    private readonly LocalizationService _i18n = LocalizationService.Instance;
    private readonly ObservableCollection<MonitorAxisRowVm> _rows = new();

    private long _lastRenderTicks;
    private HandSnapshot? _pendingSnap;
    private bool _connected;
    private MonitorAxisRowVm? _rightClickedRow;

    public event EventHandler<int?>? AxisSelected;

    public MonitorTablePanel() : this(null!)
    {
    }

    public MonitorTablePanel(HandController controller)
    {
        _controller = controller;
        InitializeComponent();

        // Pre-create all 6 row objects ONCE; never Clear/Add during live updates!
        foreach (var spec in HandConstants.Dh116sAxes)
            _rows.Add(new MonitorAxisRowVm(spec));

        MonitorGrid.ItemsSource = _rows;
        MonitorGrid.AddHandler(PointerPressedEvent, OnMonitorPointerPressed, RoutingStrategies.Tunnel);
        PropertyChanged += OnPanelPropertyChanged;
        Retranslate();
        SetConnected(_controller?.IsConnected ?? false);
    }

    private void OnMonitorPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(MonitorGrid).Properties.IsRightButtonPressed)
            return;

        _rightClickedRow = null;
        if (e.Source is Visual vis)
        {
            var dgRow = vis.FindAncestorOfType<DataGridRow>();
            if (dgRow?.DataContext is MonitorAxisRowVm rowVm)
            {
                _rightClickedRow = rowVm;
                MonitorGrid.SelectedItem = rowVm;
            }
        }
    }

    private void OnMonitorSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        int? ax = MonitorGrid.SelectedItem is MonitorAxisRowVm row ? row.Spec.Index : null;
        AxisSelected?.Invoke(this, ax);
    }

    private void OnPanelPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && IsVisible && _pendingSnap is not null)
        {
            var snap = _pendingSnap;
            _pendingSnap = null;
            RenderSnapshotInPlace(snap);
        }
    }

    public void UpdateState(HandSnapshot snap)
    {
        if (snap is null) return;
        _pendingSnap = snap;
        if (!IsVisible)
            return;

        long now = Stopwatch.GetTimestamp();
        if (_lastRenderTicks != 0 &&
            (now - _lastRenderTicks) / (double)Stopwatch.Frequency < MinRefreshSeconds)
        {
            return;
        }
        _lastRenderTicks = now;
        _pendingSnap = null;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => RenderSnapshotInPlace(snap));
            return;
        }
        RenderSnapshotInPlace(snap);
    }

    private void RenderSnapshotInPlace(HandSnapshot snap)
    {
        for (int i = 0; i < HandConstants.NumAxes && i < _rows.Count; i++)
            _rows[i].UpdateInPlace(snap, i);
    }

    public void SetConnected(bool connected)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetConnected(connected));
            return;
        }

        _connected = connected;
        if (!connected)
        {
            _pendingSnap = null;
            for (int i = 0; i < _rows.Count; i++)
                _rows[i].ResetDisconnected();
        }
    }

    public void Retranslate()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Retranslate);
            return;
        }

        if (MonitorGrid.Columns.Count >= 7)
        {
            MonitorGrid.Columns[0].Header = _i18n.Tr("mon.col.joint");
            MonitorGrid.Columns[1].Header = _i18n.Tr("mon.col.pos");
            MonitorGrid.Columns[2].Header = _i18n.Tr("mon.col.angle");
            MonitorGrid.Columns[3].Header = _i18n.Tr("mon.col.vel");
            MonitorGrid.Columns[4].Header = _i18n.Tr("mon.col.cur");
            MonitorGrid.Columns[5].Header = _i18n.Tr("mon.col.state");
            MonitorGrid.Columns[6].Header = _i18n.Tr("mon.col.alarm");
        }

        bool isEn = _i18n.CurrentLanguage == "en";
        foreach (var row in _rows)
            row.AxisLabel = $"J{row.Spec.AxisId} {(isEn ? row.Spec.NameEn : row.Spec.NameZh)}";
    }

    private void OnContextMenuOpening(object? sender, CancelEventArgs e)
    {
        RowContextMenu.Items.Clear();
        var row = _rightClickedRow ?? (MonitorGrid.SelectedItem as MonitorAxisRowVm);
        _rightClickedRow = null;
        if (_controller is null || row is null)
        {
            e.Cancel = true;
            return;
        }

        int axIdx = row.Spec.Index;
        int axId = row.Spec.AxisId;
        bool isEn = _i18n.CurrentLanguage == "en";
        string axName = isEn ? row.Spec.NameEn : row.Spec.NameZh;

        MenuItem MakeItem(string header, Action action, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => action();
            return mi;
        }

        RowContextMenu.Items.Add(MakeItem(
            isEn ? $"Enable J{axId} ({axName})" : $"单轴使能 J{axId} ({axName})",
            () => _ = ConfirmAndRunRealHardwareAxisOpAsync(
                isEn ? $"Confirm Enable J{axId}" : $"安全确认 — 单轴使能 J{axId}",
                isEn ? $"Enable motor J{axId} ({axName}) on real hardware? Verify clear workspace."
                     : $"即将对真机 J{axId}（{axName}）上使能，请确认手指运动空间无障碍。是否继续？",
                () => _controller.EnableHand(axIdx)),
            _connected));

        RowContextMenu.Items.Add(MakeItem(
            isEn ? $"Disable J{axId}" : $"单轴断使能 J{axId}",
            () => _ = Task.Run(() => _controller.DisableHand(axIdx)),
            _connected));

        RowContextMenu.Items.Add(MakeItem(
            isEn ? $"Home J{axId}" : $"单轴回零 (Home) J{axId}",
            () => _ = ConfirmAndRunRealHardwareAxisOpAsync(
                isEn ? $"Confirm Home J{axId}" : $"安全确认 — 单轴回零 J{axId}",
                isEn ? $"Home axis J{axId} ({axName}) on real hardware? Finger will move to mechanical zero."
                     : $"即将触发真机 J{axId}（{axName}）回零，手指将运动至机械零位。是否继续？",
                () => _controller.HomeHand(axIdx)),
            _connected));

        RowContextMenu.Items.Add(MakeItem(
            isEn ? $"Stop J{axId}" : $"单轴停止 J{axId}",
            () => _ = Task.Run(() => _controller.StopMotion(axIdx)),
            _connected));

        RowContextMenu.Items.Add(MakeItem(
            isEn ? $"Clear Fault J{axId}" : $"清除 J{axId} 报警",
            () => _ = Task.Run(() => _controller.ClearFaults(axId)),
            _connected));

        if (_controller.IsDryRun)
        {
            RowContextMenu.Items.Add(new Separator());
            var faultSub = new MenuItem
            {
                Header = isEn ? "[DryRun] Inject Demo Fault" : "[DryRun] 注入测试报警",
            };
            faultSub.Items.Add(MakeItem("Er08 堵转报警", () => _controller.InjectDemoFault(axIdx, 8)));
            faultSub.Items.Add(MakeItem("Er03 过流报警", () => _controller.InjectDemoFault(axIdx, 3)));
            faultSub.Items.Add(MakeItem("Er07 编码器错误", () => _controller.InjectDemoFault(axIdx, 7)));
            RowContextMenu.Items.Add(faultSub);
        }
    }

    private async Task ConfirmAndRunRealHardwareAxisOpAsync(string title, string message, Action action)
    {
        if (_controller is null) return;
        if (!_controller.IsDryRun && _controller.IsConnected)
        {
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner is not null)
            {
                bool isEn = _i18n.CurrentLanguage == "en";
                bool confirmed = false;
                var dlg = new Window
                {
                    Title = title,
                    Width = 410,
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
                        new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 20 },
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
        await Task.Run(action);
    }
}
