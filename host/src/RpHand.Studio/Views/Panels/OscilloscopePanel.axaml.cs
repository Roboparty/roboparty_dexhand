using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;
using ScottPlot.Plottables;
using SpColor = ScottPlot.Color;

namespace RpHand.Studio.Views.Panels;

public partial class OscilloscopePanel : UserControl
{
    private const int Capacity = 2000;     // 40s @ 50Hz / 20s @ 100Hz
    private const int RefreshIntervalMs = 40; // 25 Hz decoupled visible redraw

    private readonly HandController? _controller;
    private readonly LocalizationService _i18n = LocalizationService.Instance;
    private readonly object _bufLock = new();

    // Pre-allocated fixed circular ring buffers (zero allocation during 50/100Hz acquisition)
    private readonly double[] _timeRing = new double[Capacity];
    private readonly double[][] _posRing = new double[HandConstants.NumAxes][];
    private readonly double[][] _angRing = new double[HandConstants.NumAxes][];
    private readonly double[][] _curRing = new double[HandConstants.NumAxes][];
    private readonly double[][] _velRing = new double[HandConstants.NumAxes][];

    // Pre-allocated contiguous render buffers owned by ScottPlot Scatter plottables
    private readonly double[] _plotXs = new double[Capacity];
    private readonly double[][] _plotYs = new double[HandConstants.NumAxes][];
    private readonly Scatter[] _scatters = new Scatter[HandConstants.NumAxes];
    private readonly CheckBox[] _axisChecks = new CheckBox[HandConstants.NumAxes];

    private readonly DispatcherTimer _refreshTimer;

    private double? _t0;
    private int _writeIdx;
    private int _count;
    private volatile bool _dirty;
    private bool _paused;
    private bool _autoScale = true;
    private bool _initialized;
    private string _currentMetric = "pos";
    private string _lastAppliedMetric = string.Empty;
    private string _themeKey = "modern_dark";

    public OscilloscopePanel() : this(null!)
    {
    }

    public OscilloscopePanel(HandController controller)
    {
        _controller = controller;
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            _posRing[i] = new double[Capacity];
            _angRing[i] = new double[Capacity];
            _curRing[i] = new double[Capacity];
            _velRing[i] = new double[Capacity];
            _plotYs[i] = new double[Capacity];
        }

        InitializeComponent();
        BuildAxisCheckboxes();
        InitializePlot();
        _initialized = true;

        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(RefreshIntervalMs),
        };
        _refreshTimer.Tick += OnRefreshTick;

        AttachedToVisualTree += (_, _) => _refreshTimer.Start();
        DetachedFromVisualTree += (_, _) => _refreshTimer.Stop();
        PropertyChanged += OnPanelPropertyChanged;

        // Disable auto-scale when user manually zooms or pans so live redraw never fights interaction
        OscPlot.AddHandler(PointerWheelChangedEvent, OnUserPlotInteract, RoutingStrategies.Tunnel);
        OscPlot.AddHandler(PointerPressedEvent, OnUserPlotInteract, RoutingStrategies.Tunnel);

        SetTheme("modern_dark");
        Retranslate();
    }

    private void OnUserPlotInteract(object? sender, RoutedEventArgs e)
    {
        if (!_autoScale) return;
        _autoScale = false;
        ChkAutoScale.IsChecked = false;
    }

    private void BuildAxisCheckboxes()
    {
        AxisChecksPanel.Children.Clear();
        foreach (var spec in HandConstants.Dh116sAxes)
        {
            var chk = new CheckBox
            {
                Content = $"J{spec.AxisId}",
                IsChecked = true,
                Foreground = SolidColorBrush.Parse(spec.ColorHex),
                FontWeight = FontWeight.Bold,
            };
            chk.IsCheckedChanged += (_, _) => RedrawPlot();
            _axisChecks[spec.Index] = chk;
            AxisChecksPanel.Children.Add(chk);
        }
    }

    private void InitializePlot()
    {
        var plot = OscPlot.Plot;
        plot.Font.Automatic();

        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            var spec = HandConstants.Dh116sAxes[i];
            var scatter = plot.Add.ScatterLine(_plotXs, _plotYs[i], SpColor.FromHex(spec.ColorHex));
            scatter.LineWidth = 2f;
            scatter.LegendText = $"J{spec.AxisId} {spec.NameZh}";
            scatter.MinRenderIndex = 0;
            scatter.MaxRenderIndex = 0;
            scatter.IsVisible = false;
            _scatters[i] = scatter;
        }

        plot.Legend.Alignment = ScottPlot.Alignment.UpperLeft;
        plot.ShowLegend();
    }

    private void OnPanelPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && IsVisible && _dirty && !_paused)
        {
            _dirty = false;
            RedrawPlot();
        }
    }

    public void PushSamples(IReadOnlyList<HandSnapshot> samples)
    {
        if (_paused || samples is null || samples.Count == 0)
            return;

        bool added = false;
        lock (_bufLock)
        {
            for (int s = 0; s < samples.Count; s++)
            {
                var snap = samples[s];
                if (!snap.Connected)
                    continue;
                _t0 ??= snap.Timestamp;
                int w = _writeIdx;
                _timeRing[w] = snap.Timestamp - _t0.Value;
                for (int ax = 0; ax < HandConstants.NumAxes; ax++)
                {
                    _posRing[ax][w] = snap.Positions[ax];
                    _angRing[ax][w] = snap.Angles[ax];
                    _curRing[ax][w] = snap.Currents[ax];
                    _velRing[ax][w] = snap.Velocities[ax];
                }
                _writeIdx = (w + 1) % Capacity;
                if (_count < Capacity) _count++;
                added = true;
            }
        }

        if (added)
            _dirty = true;
    }

    public void ClearData()
    {
        lock (_bufLock)
        {
            _t0 = null;
            _writeIdx = 0;
            _count = 0;
        }
        _dirty = false;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RedrawPlot);
            return;
        }
        RedrawPlot();
    }

    public void SetTheme(string themeKey)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetTheme(themeKey));
            return;
        }

        _themeKey = themeKey ?? "modern_dark";
        bool isDark = _themeKey.Contains("dark", StringComparison.OrdinalIgnoreCase);

        var plot = OscPlot.Plot;
        if (isDark)
        {
            plot.FigureBackground.Color = SpColor.FromHex("#0F172A");
            plot.DataBackground.Color = SpColor.FromHex("#0B1120");
            plot.Grid.MajorLineColor = SpColor.FromHex("#1E293B");
            plot.Axes.Color(SpColor.FromHex("#CBD5E1"));
            plot.Legend.BackgroundColor = SpColor.FromHex("#1E293B");
            plot.Legend.FontColor = SpColor.FromHex("#E2E8F0");
            plot.Legend.OutlineColor = SpColor.FromHex("#334155");
        }
        else
        {
            plot.FigureBackground.Color = SpColor.FromHex("#F8FAFC");
            plot.DataBackground.Color = SpColor.FromHex("#FFFFFF");
            plot.Grid.MajorLineColor = SpColor.FromHex("#E2E8F0");
            plot.Axes.Color(SpColor.FromHex("#334155"));
            plot.Legend.BackgroundColor = SpColor.FromHex("#F8FAFC");
            plot.Legend.FontColor = SpColor.FromHex("#1E293B");
            plot.Legend.OutlineColor = SpColor.FromHex("#CBD5E1");
        }

        OscPlot.Refresh();
    }

    public void Retranslate()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Retranslate);
            return;
        }

        bool isEn = _i18n.CurrentLanguage == "en";
        LblChannel.Text = _i18n.Tr("osc.channel");
        ItemPos.Content = _i18n.Tr("osc.metric.pos");
        ItemAng.Content = _i18n.Tr("osc.metric.ang");
        ItemCur.Content = _i18n.Tr("osc.metric.cur");
        ItemVel.Content = _i18n.Tr("osc.metric.vel");
        ChkAutoScale.Content = isEn ? "Auto-Scale" : "自动缩放";
        BtnResetZoom.Content = isEn ? "Reset Zoom" : "重置视角";
        BtnPause.Content = _paused ? _i18n.Tr("osc.resume") : _i18n.Tr("osc.pause");
        BtnClear.Content = _i18n.Tr("osc.clear");
        BtnExport.Content = _i18n.Tr("osc.export");

        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            var spec = HandConstants.Dh116sAxes[i];
            _scatters[i].LegendText = $"J{spec.AxisId} {(isEn ? spec.NameEn : spec.NameZh)}";
        }

        OscPlot.Plot.XLabel($"{_i18n.Tr("osc.axis_time")} (s)");
        _lastAppliedMetric = string.Empty;
        RedrawPlot();
    }

    private void OnRefreshTick(object? sender, EventArgs e)
    {
        if (!IsVisible || _paused || !_dirty)
            return;
        _dirty = false;
        RedrawPlot();
    }

    private void RedrawPlot()
    {
        var plot = OscPlot.Plot;
        double[][] srcRings = _currentMetric switch
        {
            "ang" => _angRing,
            "cur" => _curRing,
            "vel" => _velRing,
            _ => _posRing,
        };

        if (_lastAppliedMetric != _currentMetric)
        {
            _lastAppliedMetric = _currentMetric;
            string yKey = _currentMetric switch
            {
                "ang" => "osc.metric.ang",
                "cur" => "osc.metric.cur",
                "vel" => "osc.metric.vel",
                _ => "osc.metric.pos",
            };
            plot.YLabel(_i18n.Tr(yKey));
            plot.Font.Automatic();
        }

        int count;
        lock (_bufLock)
        {
            count = _count;
            if (count > 0)
            {
                int start = _count == Capacity ? _writeIdx : 0;
                int firstChunk = Math.Min(count, Capacity - start);
                int secondChunk = count - firstChunk;

                Array.Copy(_timeRing, start, _plotXs, 0, firstChunk);
                if (secondChunk > 0)
                    Array.Copy(_timeRing, 0, _plotXs, firstChunk, secondChunk);

                for (int ax = 0; ax < HandConstants.NumAxes; ax++)
                {
                    Array.Copy(srcRings[ax], start, _plotYs[ax], 0, firstChunk);
                    if (secondChunk > 0)
                        Array.Copy(srcRings[ax], 0, _plotYs[ax], firstChunk, secondChunk);
                }
            }
        }

        for (int ax = 0; ax < HandConstants.NumAxes; ax++)
        {
            bool show = count > 0 && _axisChecks[ax].IsChecked == true;
            _scatters[ax].IsVisible = show;
            if (show)
            {
                _scatters[ax].MinRenderIndex = 0;
                _scatters[ax].MaxRenderIndex = count - 1;
            }
        }

        if (count > 0 && _autoScale)
            plot.Axes.AutoScale();

        OscPlot.Refresh();
    }

    private void OnAutoScaleToggled(object? sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _autoScale = ChkAutoScale.IsChecked == true;
        if (_autoScale)
            RedrawPlot();
    }

    private void OnResetZoomClick(object? sender, RoutedEventArgs e)
    {
        _autoScale = true;
        ChkAutoScale.IsChecked = true;
        OscPlot.Plot.Axes.AutoScale();
        OscPlot.Refresh();
    }

    private void OnMetricChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        if (CmbMetric.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _currentMetric = tag;
            _autoScale = true;
            ChkAutoScale.IsChecked = true;
            RedrawPlot();
        }
    }

    private void OnPauseToggled(object? sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _paused = BtnPause.IsChecked == true;
        BtnPause.Content = _paused ? _i18n.Tr("osc.resume") : _i18n.Tr("osc.pause");
    }

    private void OnClearClick(object? sender, RoutedEventArgs e) => ClearData();

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        double[] times;
        double[][] pos = new double[HandConstants.NumAxes][];
        double[][] ang = new double[HandConstants.NumAxes][];
        double[][] vel = new double[HandConstants.NumAxes][];
        double[][] cur = new double[HandConstants.NumAxes][];

        int count;
        lock (_bufLock)
        {
            count = _count;
            if (count == 0)
            {
                _controller?.EmitLog("WARN", "示波器当前尚无采样波形数据可导出。");
                return;
            }
            int start = _count == Capacity ? _writeIdx : 0;
            int first = Math.Min(count, Capacity - start);
            int second = count - first;

            times = new double[count];
            Array.Copy(_timeRing, start, times, 0, first);
            if (second > 0) Array.Copy(_timeRing, 0, times, first, second);

            for (int ax = 0; ax < HandConstants.NumAxes; ax++)
            {
                pos[ax] = new double[count];
                ang[ax] = new double[count];
                vel[ax] = new double[count];
                cur[ax] = new double[count];

                Array.Copy(_posRing[ax], start, pos[ax], 0, first);
                Array.Copy(_angRing[ax], start, ang[ax], 0, first);
                Array.Copy(_velRing[ax], start, vel[ax], 0, first);
                Array.Copy(_curRing[ax], start, cur[ax], 0, first);
                if (second > 0)
                {
                    Array.Copy(_posRing[ax], 0, pos[ax], first, second);
                    Array.Copy(_angRing[ax], 0, ang[ax], first, second);
                    Array.Copy(_velRing[ax], 0, vel[ax], first, second);
                    Array.Copy(_curRing[ax], 0, cur[ax], first, second);
                }
            }
        }

        var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp is null) return;

        var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = _i18n.CurrentLanguage == "en" ? "Export Oscilloscope CSV" : "导出示波器波形 CSV",
            SuggestedFileName = "rphand_oscilloscope.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV Files (*.csv)") { Patterns = ["*.csv"] }],
        });
        if (file is null) return;

        var sb = new StringBuilder(count * 96);
        sb.Append("time_s");
        for (int i = 1; i <= HandConstants.NumAxes; i++)
            sb.Append($",j{i}_pos,j{i}_angle_deg,j{i}_vel,j{i}_cur_mA");
        sb.AppendLine();

        for (int r = 0; r < count; r++)
        {
            sb.Append(times[r].ToString("F4", CultureInfo.InvariantCulture));
            for (int ax = 0; ax < HandConstants.NumAxes; ax++)
            {
                sb.Append(',');
                sb.Append(pos[ax][r].ToString("F0", CultureInfo.InvariantCulture));
                sb.Append(',');
                sb.Append(ang[ax][r].ToString("F2", CultureInfo.InvariantCulture));
                sb.Append(',');
                sb.Append(vel[ax][r].ToString("F0", CultureInfo.InvariantCulture));
                sb.Append(',');
                sb.Append(cur[ax][r].ToString("F0", CultureInfo.InvariantCulture));
            }
            sb.AppendLine();
        }

        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await writer.WriteAsync(sb.ToString());

        _controller?.EmitLog("INFO", $"已导出示波器波形 ({count} 点) 至: {file.Name}");
    }
}
