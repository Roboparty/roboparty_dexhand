using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;
using RpHand.Native;

namespace RpHand.Studio.Views.Panels;

public partial class ControlPanel : UserControl
{
    private const double UiThrottleSeconds = 0.08; // <= 12.5 Hz actual readout refresh

    private readonly HandController? _controller;
    private readonly LocalizationService _i18n = LocalizationService.Instance;

    private readonly Slider[] _sliders = new Slider[HandConstants.NumAxes];
    private readonly NumericUpDown[] _numerics = new NumericUpDown[HandConstants.NumAxes];
    private readonly TextBlock[] _axisTitleLabels = new TextBlock[HandConstants.NumAxes];
    private readonly TextBlock[] _actualLabels = new TextBlock[HandConstants.NumAxes];
    private readonly Button[] _jogMinusButtons = new Button[HandConstants.NumAxes];
    private readonly Button[] _jogPlusButtons = new Button[HandConstants.NumAxes];

    private bool _unitIsAngle;
    private bool _updatingUi;
    private bool _updatingMotion = true;
    private bool _connected;
    private int _lastSupportedModeId;
    private long _lastReadoutTicks;

    public event EventHandler<int?>? AxisHovered;

    public ControlPanel() : this(null!)
    {
    }

    public ControlPanel(HandController controller)
    {
        _controller = controller;
        InitializeComponent();
        _updatingMotion = false;
        BuildControlModes();
        BuildAxisCards();
        if (_controller is not null)
            _controller.PropertyChanged += OnControllerPropertyChanged;
        Retranslate();
        SetConnected(_controller?.IsConnected ?? false);
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HandController.Capabilities)
            or nameof(HandController.IsConnected)
            or nameof(HandController.JointSpecs))
        {
            Dispatcher.UIThread.Post(() =>
            {
                UpdateControlModeGating();
                RefreshAxisRangesFromController();
            });
        }
    }

    internal static bool IsModeSupported(int modeId, TransportCapabilities? capabilities)
    {
        if (capabilities is null)
            return true;
        if (modeId is < 0 or >= 32)
            return false;

        uint bit = 1u << modeId;
        if ((capabilities.ControlModeMask & bit) == 0)
            return false;

        bool isForceOrTorqueMode = modeId is 2 or 4 or 5;
        if (isForceOrTorqueMode && !capabilities.SupportsForceControl)
        {
            bool verified = capabilities.VerifiedControlModeMask != 0 &&
                            (capabilities.VerifiedControlModeMask & bit) != 0;
            if (!verified)
                return false;
        }

        return true;
    }

    private void UpdateControlModeGating()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateControlModeGating);
            return;
        }

        var caps = _connected ? _controller?.Capabilities : null;
        bool isEn = _i18n.CurrentLanguage == "en";
        string unsupportedTag = isEn ? "(Unsupported / Unverified)" : "(固件未验证/未支持)";

        _updatingUi = true;
        try
        {
            int firstSupportedIdx = -1;
            int selectedIdx = CmbMode.SelectedIndex;
            bool selectedStillSupported = false;

            for (int i = 0; i < CmbMode.Items.Count; i++)
            {
                if (CmbMode.Items[i] is not ComboBoxItem item || item.Tag is not int modeId)
                    continue;

                string baseLabel = _i18n.Tr($"mode.{modeId}");
                bool supported = IsModeSupported(modeId, caps);
                item.IsEnabled = supported;
                item.Content = supported ? baseLabel : $"{baseLabel} {unsupportedTag}";
                ToolTip.SetTip(item, supported
                    ? null
                    : (isEn
                        ? "Not enabled in firmware Capabilities (ControlModeMask / SupportsForceControl)."
                        : "当前固件能力位未支持或未验证该控制模式（ControlModeMask / SupportsForceControl）。"));

                if (supported && firstSupportedIdx < 0)
                    firstSupportedIdx = i;
                if (i == selectedIdx && supported)
                    selectedStillSupported = true;
            }

            if (!selectedStillSupported && firstSupportedIdx >= 0)
            {
                CmbMode.SelectedIndex = firstSupportedIdx;
                if (CmbMode.Items[firstSupportedIdx] is ComboBoxItem firstItem && firstItem.Tag is int firstMode)
                    _lastSupportedModeId = firstMode;
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void RefreshAxisRangesFromController()
    {
        if (_controller is null)
            return;

        _updatingUi = true;
        try
        {
            for (int i = 0; i < HandConstants.NumAxes; i++)
            {
                var (posMin, posMax, minAngle, maxAngle) = _controller.GetAxisLimits(i);
                if (_unitIsAngle)
                {
                    _sliders[i].Minimum = minAngle;
                    _sliders[i].Maximum = maxAngle;
                    _numerics[i].Minimum = (decimal)minAngle;
                    _numerics[i].Maximum = (decimal)maxAngle;
                }
                else
                {
                    _sliders[i].Minimum = posMin;
                    _sliders[i].Maximum = posMax;
                    _numerics[i].Minimum = posMin;
                    _numerics[i].Maximum = posMax;
                }
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void BuildControlModes()
    {
        _updatingUi = true;
        try
        {
            CmbMode.Items.Clear();
            foreach (var (modeId, _) in HandConstants.ControlModes)
            {
                CmbMode.Items.Add(new ComboBoxItem
                {
                    Content = _i18n.Tr($"mode.{modeId}"),
                    Tag = modeId,
                });
            }
            if (CmbMode.Items.Count > 0)
                CmbMode.SelectedIndex = 0;
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void BuildAxisCards()
    {
        AxesContainer.Children.Clear();
        var monoFont = new FontFamily("Cascadia Mono, Consolas, Liberation Mono, Monospace");

        foreach (var spec in HandConstants.Dh116sAxes)
        {
            int idx = spec.Index;
            var axisColor = SolidColorBrush.Parse(spec.ColorHex);

            var card = new Border
            {
                Padding = new Thickness(8, 6),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(64, 148, 163, 184)),
                Background = new SolidColorBrush(Color.FromArgb(20, 148, 163, 184)),
            };
            card.PointerEntered += (_, _) =>
            {
                card.BorderBrush = axisColor;
                AxisHovered?.Invoke(this, idx);
            };
            card.PointerExited += (_, _) =>
            {
                card.BorderBrush = new SolidColorBrush(Color.FromArgb(64, 148, 163, 184));
                AxisHovered?.Invoke(this, null);
            };

            var stack = new StackPanel { Spacing = 4 };

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            };

            var titleLbl = new TextBlock
            {
                Text = FormatAxisTitle(spec),
                Foreground = axisColor,
                FontWeight = FontWeight.Bold,
                FontSize = 12,
                Margin = new Thickness(0, 0, 6, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _axisTitleLabels[idx] = titleLbl;
            Grid.SetColumn(titleLbl, 0);
            headerGrid.Children.Add(titleLbl);

            var actualLbl = new TextBlock
            {
                Text = "    0 ·  0.0° ·    0mA",
                Foreground = SolidColorBrush.Parse("#64748B"),
                FontFamily = monoFont,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _actualLabels[idx] = actualLbl;
            Grid.SetColumn(actualLbl, 1);
            headerGrid.Children.Add(actualLbl);

            stack.Children.Add(headerGrid);

            var ctrlGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            };

            var btnMinus = new Button
            {
                Content = "-",
                Width = 24,
                Height = 26,
                MinHeight = 26,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 0, 4, 0),
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            btnMinus.Click += (_, _) => JogAxis(idx, -1);
            _jogMinusButtons[idx] = btnMinus;
            Grid.SetColumn(btnMinus, 0);
            ctrlGrid.Children.Add(btnMinus);

            var slider = new Slider
            {
                MinWidth = 56,
                Minimum = HandConstants.PositionMin,
                Maximum = HandConstants.PositionMax,
                Value = 0,
                SmallChange = 100,
                LargeChange = 500,
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            slider.ValueChanged += (_, e) => OnAxisSliderChanged(idx, e.NewValue);
            _sliders[idx] = slider;
            Grid.SetColumn(slider, 1);
            ctrlGrid.Children.Add(slider);

            var btnPlus = new Button
            {
                Content = "+",
                Width = 24,
                Height = 26,
                MinHeight = 26,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            btnPlus.Click += (_, _) => JogAxis(idx, +1);
            _jogPlusButtons[idx] = btnPlus;
            Grid.SetColumn(btnPlus, 2);
            ctrlGrid.Children.Add(btnPlus);

            var numeric = new NumericUpDown
            {
                Width = 98,
                Minimum = HandConstants.PositionMin,
                Maximum = HandConstants.PositionMax,
                Value = 0,
                Increment = 100,
                FormatString = "F0",
                VerticalAlignment = VerticalAlignment.Center,
            };
            numeric.ValueChanged += (_, e) => OnAxisNumericChanged(idx, e.NewValue);
            _numerics[idx] = numeric;
            Grid.SetColumn(numeric, 3);
            ctrlGrid.Children.Add(numeric);

            stack.Children.Add(ctrlGrid);
            card.Child = stack;
            AxesContainer.Children.Add(card);
        }
    }

    private string FormatAxisTitle(AxisSpec spec)
    {
        bool isEn = _i18n.CurrentLanguage == "en";
        return $"● J{spec.AxisId} {(isEn ? spec.NameEn : spec.NameZh)}";
    }

    public void UpdateState(HandSnapshot snap)
    {
        if (snap is null) return;
        long now = Stopwatch.GetTimestamp();
        if (snap.Connected && _lastReadoutTicks != 0 &&
            (now - _lastReadoutTicks) / (double)Stopwatch.Frequency < UiThrottleSeconds)
        {
            return;
        }
        _lastReadoutTicks = snap.Connected ? now : 0;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplySnapshotUi(snap));
            return;
        }
        ApplySnapshotUi(snap);
    }

    private void ApplySnapshotUi(HandSnapshot snap)
    {
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            string txt = string.Create(
                CultureInfo.InvariantCulture,
                $"{snap.Positions[i],5} · {snap.Angles[i],4:F1}° · {snap.Currents[i],4}mA");
            if (_actualLabels[i].Text != txt)
                _actualLabels[i].Text = txt;
        }
    }

    public void SyncMotionParamsFromController()
    {
        if (_controller is null) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(SyncMotionParamsFromController);
            return;
        }

        _updatingMotion = true;
        try
        {
            SldSpeed.Value = _controller.Speed;
            NumSpeed.Value = _controller.Speed;
            SldCurrent.Value = _controller.CurrentLimit;
            NumCurrent.Value = _controller.CurrentLimit;
        }
        finally
        {
            _updatingMotion = false;
        }
    }

    internal IEnumerable<NumericUpDown> GetNumericUpDownControls()
    {
        yield return NumSpeed;
        yield return NumCurrent;
        for (int i = 0; i < _numerics.Length; i++)
            yield return _numerics[i];
    }

    internal string GetActualLabelText(int axisIdx) =>
        axisIdx is >= 0 and < HandConstants.NumAxes ? (_actualLabels[axisIdx].Text ?? string.Empty) : string.Empty;

    public void SyncTargetPosition(int axisIdx, int targetPos)
    {
        if (axisIdx is < 0 or >= HandConstants.NumAxes)
            return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SyncTargetPosition(axisIdx, targetPos));
            return;
        }

        int clamped = Math.Clamp(targetPos, HandConstants.PositionMin, HandConstants.PositionMax);
        bool conv = _controller?.AngleConversion ?? true;

        _updatingUi = true;
        try
        {
            if (_unitIsAngle)
            {
                double ang = HandConstants.AngleFromPosition(axisIdx, clamped, conv);
                _sliders[axisIdx].Value = ang;
                _numerics[axisIdx].Value = (decimal)Math.Round(ang, 1);
            }
            else
            {
                _sliders[axisIdx].Value = clamped;
                _numerics[axisIdx].Value = clamped;
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    public void SetConnected(bool connected)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetConnected(connected));
            return;
        }

        _connected = connected;
        CmbMode.IsEnabled = connected;
        BtnOpenAll.IsEnabled = connected;
        BtnHalf.IsEnabled = connected;
        BtnCloseAll.IsEnabled = connected;
        BtnSync.IsEnabled = connected;
        BtnApplyMotion.IsEnabled = connected;

        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            _sliders[i].IsEnabled = connected;
            _numerics[i].IsEnabled = connected;
            _jogMinusButtons[i].IsEnabled = connected;
            _jogPlusButtons[i].IsEnabled = connected;
        }

        if (connected && _controller is not null)
        {
            RefreshAxisRangesFromController();
            SyncAllSlidersToActual();
            _updatingMotion = true;
            try
            {
                SldSpeed.Value = _controller.Speed;
                NumSpeed.Value = _controller.Speed;
                SldCurrent.Value = _controller.CurrentLimit;
                NumCurrent.Value = _controller.CurrentLimit;
            }
            finally
            {
                _updatingMotion = false;
            }
        }
        else if (!connected)
        {
            _lastReadoutTicks = 0;
            for (int i = 0; i < HandConstants.NumAxes; i++)
                _actualLabels[i].Text = "    0 ·  0.0° ·    0mA";
        }

        UpdateControlModeGating();
    }

    public void Retranslate()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Retranslate);
            return;
        }

        bool isEn = _i18n.CurrentLanguage == "en";
        LblMode.Text = _i18n.Tr("ctrl.mode");
        UpdateControlModeGating();

        BtnUnit.Content = _unitIsAngle ? _i18n.Tr("ctrl.unit_angle") : _i18n.Tr("ctrl.unit_count");
        ToolTip.SetTip(BtnUnit, isEn ? "Switch between 0..10000 counts and degrees (°)" : "在 0~10000 计数与角度 (°) 之间切换");
        BtnOpenAll.Content = _i18n.Tr("ctrl.open");
        BtnHalf.Content = _i18n.Tr("ctrl.half");
        BtnCloseAll.Content = isEn ? "Close All" : "全合拢";
        BtnSync.Content = _i18n.Tr("ctrl.sync");
        ToolTip.SetTip(BtnSync, isEn ? "Sync target sliders to current feedback positions" : "将目标滑块同步到当前反馈位置");

        LblMotionTitle.Text = _i18n.Tr("ctrl.speed_cur_box");
        LblSpeed.Text = _i18n.Tr("ctrl.speed");
        LblCurrent.Text = _i18n.Tr("ctrl.current");
        BtnApplyMotion.Content = _i18n.Tr("ctrl.apply");

        for (int i = 0; i < HandConstants.NumAxes; i++)
            _axisTitleLabels[i].Text = FormatAxisTitle(HandConstants.Dh116sAxes[i]);
    }

    private void SyncAllSlidersToActual()
    {
        if (_controller is null) return;
        var snap = _controller.LastSnapshot;
        bool conv = _controller.AngleConversion;

        _updatingUi = true;
        try
        {
            for (int i = 0; i < HandConstants.NumAxes; i++)
            {
                int pos = Math.Clamp(snap.Positions[i], HandConstants.PositionMin, HandConstants.PositionMax);
                if (_unitIsAngle)
                {
                    double ang = HandConstants.AngleFromPosition(i, pos, conv);
                    _sliders[i].Value = ang;
                    _numerics[i].Value = (decimal)Math.Round(ang, 1);
                }
                else
                {
                    _sliders[i].Value = pos;
                    _numerics[i].Value = pos;
                }
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void OnModeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _controller is null || !_connected)
            return;
        if (CmbMode.SelectedItem is ComboBoxItem item && item.Tag is int modeId)
        {
            if (!item.IsEnabled || !IsModeSupported(modeId, _controller.Capabilities))
            {
                _controller.EmitLog("WARN", $"已拦截未支持/未验证的控制模式 {modeId}（受当前固件 Capabilities 限制）。");
                _updatingUi = true;
                try
                {
                    SelectModeById(_lastSupportedModeId);
                }
                finally
                {
                    _updatingUi = false;
                }
                return;
            }

            _lastSupportedModeId = modeId;
            SyncAllSlidersToActual();
            _ = Task.Run(() => _controller.SetControlMode(modeId));
        }
    }

    private void SelectModeById(int targetModeId)
    {
        for (int i = 0; i < CmbMode.Items.Count; i++)
        {
            if (CmbMode.Items[i] is ComboBoxItem item && item.Tag is int modeId && modeId == targetModeId && item.IsEnabled)
            {
                CmbMode.SelectedIndex = i;
                return;
            }
        }
        for (int i = 0; i < CmbMode.Items.Count; i++)
        {
            if (CmbMode.Items[i] is ComboBoxItem item && item.IsEnabled)
            {
                CmbMode.SelectedIndex = i;
                return;
            }
        }
    }

    private void OnUnitToggled(object? sender, RoutedEventArgs e)
    {
        bool toAngle = BtnUnit.IsChecked == true;
        if (toAngle == _unitIsAngle)
            return;

        bool conv = _controller?.AngleConversion ?? true;
        int[] currentCounts = new int[HandConstants.NumAxes];
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            currentCounts[i] = _unitIsAngle
                ? HandConstants.PositionFromAngle(i, _sliders[i].Value, conv)
                : (int)Math.Round(_sliders[i].Value);
        }

        _unitIsAngle = toAngle;
        BtnUnit.Content = _unitIsAngle ? _i18n.Tr("ctrl.unit_angle") : _i18n.Tr("ctrl.unit_count");

        _updatingUi = true;
        try
        {
            foreach (var spec in HandConstants.Dh116sAxes)
            {
                int i = spec.Index;
                var (posMin, posMax, minAngle, maxAngle) = _controller is not null
                    ? _controller.GetAxisLimits(i)
                    : (HandConstants.PositionMin, HandConstants.PositionMax, spec.MinAngle, spec.MaxAngle);
                var sld = _sliders[i];
                var num = _numerics[i];
                if (_unitIsAngle)
                {
                    double ang = HandConstants.AngleFromPosition(i, currentCounts[i], conv);
                    sld.Minimum = minAngle;
                    sld.Maximum = maxAngle;
                    sld.SmallChange = 1.0;
                    sld.LargeChange = 5.0;
                    sld.Value = Math.Clamp(ang, minAngle, maxAngle);

                    num.Minimum = (decimal)minAngle;
                    num.Maximum = (decimal)maxAngle;
                    num.Increment = 1.0m;
                    num.FormatString = "F1";
                    num.Value = (decimal)Math.Round(Math.Clamp(ang, minAngle, maxAngle), 1);
                }
                else
                {
                    sld.Minimum = posMin;
                    sld.Maximum = posMax;
                    sld.SmallChange = 100;
                    sld.LargeChange = 500;
                    sld.Value = Math.Clamp(currentCounts[i], posMin, posMax);

                    num.Minimum = posMin;
                    num.Maximum = posMax;
                    num.Increment = 100;
                    num.FormatString = "F0";
                    num.Value = Math.Clamp(currentCounts[i], posMin, posMax);
                }
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void OnAxisSliderChanged(int axisIdx, double newValue)
    {
        if (_updatingUi) return;

        _updatingUi = true;
        try
        {
            _numerics[axisIdx].Value = _unitIsAngle
                ? (decimal)Math.Round(newValue, 1)
                : (decimal)Math.Round(newValue);
        }
        finally
        {
            _updatingUi = false;
        }

        if (_controller is null || !_connected) return;
        if (_unitIsAngle)
            _controller.SetAngle(axisIdx + 1, newValue, source: "manual");
        else
            _controller.SetPosition(axisIdx + 1, (int)Math.Round(newValue), source: "manual");
    }

    private void OnAxisNumericChanged(int axisIdx, decimal? newValue)
    {
        if (_updatingUi || !newValue.HasValue) return;
        double val = (double)newValue.Value;

        _updatingUi = true;
        try
        {
            _sliders[axisIdx].Value = val;
        }
        finally
        {
            _updatingUi = false;
        }

        if (_controller is null || !_connected) return;
        if (_unitIsAngle)
            _controller.SetAngle(axisIdx + 1, val, source: "manual");
        else
            _controller.SetPosition(axisIdx + 1, (int)Math.Round(val), source: "manual");
    }

    private void JogAxis(int axisIdx, int sign)
    {
        if (!_connected) return;
        double step = _unitIsAngle ? 3.0 : 300.0;
        double next = Math.Clamp(_sliders[axisIdx].Value + sign * step, _sliders[axisIdx].Minimum, _sliders[axisIdx].Maximum);
        _sliders[axisIdx].Value = next;
    }

    private void SetAllPositions(int pos)
    {
        int clamped = Math.Clamp(pos, HandConstants.PositionMin, HandConstants.PositionMax);
        bool conv = _controller?.AngleConversion ?? true;

        _updatingUi = true;
        try
        {
            for (int i = 0; i < HandConstants.NumAxes; i++)
            {
                if (_unitIsAngle)
                {
                    double ang = HandConstants.AngleFromPosition(i, clamped, conv);
                    _sliders[i].Value = ang;
                    _numerics[i].Value = (decimal)Math.Round(ang, 1);
                }
                else
                {
                    _sliders[i].Value = clamped;
                    _numerics[i].Value = clamped;
                }
            }
        }
        finally
        {
            _updatingUi = false;
        }

        if (_controller is null || !_connected) return;
        int[] targets = new int[HandConstants.NumAxes];
        Array.Fill(targets, clamped);
        _controller.SetPositions(targets, source: "manual");
    }

    private void OnQuickOpenClick(object? sender, RoutedEventArgs e) => SetAllPositions(0);
    private void OnQuickHalfClick(object? sender, RoutedEventArgs e) => SetAllPositions(5000);
    private void OnQuickCloseClick(object? sender, RoutedEventArgs e) => SetAllPositions(8000);
    private void OnSyncActualClick(object? sender, RoutedEventArgs e) => SyncAllSlidersToActual();

    private void OnSpeedSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingMotion) return;
        _updatingMotion = true;
        try
        {
            NumSpeed.Value = (decimal)Math.Round(e.NewValue);
        }
        finally
        {
            _updatingMotion = false;
        }
    }

    private void OnSpeedNumericChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_updatingMotion || !e.NewValue.HasValue) return;
        _updatingMotion = true;
        try
        {
            SldSpeed.Value = (double)e.NewValue.Value;
        }
        finally
        {
            _updatingMotion = false;
        }
    }

    private void OnCurrentSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingMotion) return;
        _updatingMotion = true;
        try
        {
            NumCurrent.Value = (decimal)Math.Round(e.NewValue);
        }
        finally
        {
            _updatingMotion = false;
        }
    }

    private void OnCurrentNumericChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_updatingMotion || !e.NewValue.HasValue) return;
        _updatingMotion = true;
        try
        {
            SldCurrent.Value = (double)e.NewValue.Value;
        }
        finally
        {
            _updatingMotion = false;
        }
    }

    private void OnApplyMotionClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_connected) return;
        int spd = (int)Math.Round(NumSpeed.Value ?? HandConstants.DefaultSpeed);
        int cur = (int)Math.Round(NumCurrent.Value ?? HandConstants.DefaultCurrentLimit);
        _ = Task.Run(() => _controller.SetMotionParams(spd, cur, applyNow: true));
    }
}
