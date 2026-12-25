using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;

namespace RpHand.Studio.Views.Panels;

public sealed class SequenceStepRowVm : INotifyPropertyChanged
{
    private string _name = "步骤";
    private int _j1, _j2, _j3, _j4, _j5, _j6;
    private int _speed = HandConstants.DefaultSpeed;
    private int _currentLimit = HandConstants.DefaultCurrentLimit;
    private int _delayMs = 400;
    private bool _waitReached = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public string Name
    {
        get => _name;
        set => SetField(ref _name, string.IsNullOrWhiteSpace(value) ? "步骤" : value.Trim());
    }

    public int J1 { get => _j1; set => SetField(ref _j1, Math.Clamp(value, HandConstants.PositionMin, HandConstants.PositionMax)); }
    public int J2 { get => _j2; set => SetField(ref _j2, Math.Clamp(value, HandConstants.PositionMin, HandConstants.PositionMax)); }
    public int J3 { get => _j3; set => SetField(ref _j3, Math.Clamp(value, HandConstants.PositionMin, HandConstants.PositionMax)); }
    public int J4 { get => _j4; set => SetField(ref _j4, Math.Clamp(value, HandConstants.PositionMin, HandConstants.PositionMax)); }
    public int J5 { get => _j5; set => SetField(ref _j5, Math.Clamp(value, HandConstants.PositionMin, HandConstants.PositionMax)); }
    public int J6 { get => _j6; set => SetField(ref _j6, Math.Clamp(value, HandConstants.PositionMin, HandConstants.PositionMax)); }

    public int Speed
    {
        get => _speed;
        set => SetField(ref _speed, Math.Clamp(value, HandConstants.SpeedMin, HandConstants.SpeedMax));
    }

    public int CurrentLimit
    {
        get => _currentLimit;
        set => SetField(ref _currentLimit, Math.Clamp(value, HandConstants.CurrentMin, HandConstants.CurrentMax));
    }

    public int DelayMs
    {
        get => _delayMs;
        set => SetField(ref _delayMs, Math.Clamp(value, 50, 60000));
    }

    public bool WaitReached
    {
        get => _waitReached;
        set => SetField(ref _waitReached, value);
    }

    public SequenceStep ToStep() => new SequenceStep
    {
        Name = Name,
        Positions = [J1, J2, J3, J4, J5, J6],
        Speed = Speed,
        CurrentLimit = CurrentLimit,
        DelayMs = DelayMs,
        WaitReached = WaitReached,
    }.Normalized();

    public static SequenceStepRowVm FromStep(SequenceStep step)
    {
        var n = step.Normalized();
        return new SequenceStepRowVm
        {
            Name = n.Name,
            J1 = n.Positions[0],
            J2 = n.Positions[1],
            J3 = n.Positions[2],
            J4 = n.Positions[3],
            J5 = n.Positions[4],
            J6 = n.Positions[5],
            Speed = n.Speed,
            CurrentLimit = n.CurrentLimit,
            DelayMs = n.DelayMs,
            WaitReached = n.WaitReached,
        };
    }

    public SequenceStepRowVm Clone(string suffix = " (副本)") => new()
    {
        Name = Name + suffix,
        J1 = J1,
        J2 = J2,
        J3 = J3,
        J4 = J4,
        J5 = J5,
        J6 = J6,
        Speed = Speed,
        CurrentLimit = CurrentLimit,
        DelayMs = DelayMs,
        WaitReached = WaitReached,
    };
}

public partial class SequencePanel : UserControl
{
    private readonly HandController? _controller;
    private readonly LocalizationService _i18n = LocalizationService.Instance;
    private readonly ObservableCollection<SequenceStepRowVm> _rows = new();
    private bool _connected;
    private bool _running;

    public SequencePanel() : this(null!)
    {
    }

    public SequencePanel(HandController controller)
    {
        _controller = controller;
        InitializeComponent();

        // Starter demo sequence aligned with Qt baseline
        _rows.Add(SequenceStepRowVm.FromStep(new SequenceStep { Name = "五指张开", Positions = [0, 0, 0, 0, 0, 0], Speed = 15000, CurrentLimit = 450, DelayMs = 500, WaitReached = true }));
        _rows.Add(SequenceStepRowVm.FromStep(new SequenceStep { Name = "半握预备", Positions = [2500, 3500, 5000, 5000, 5000, 5000], Speed = 12000, CurrentLimit = 450, DelayMs = 600, WaitReached = true }));
        _rows.Add(SequenceStepRowVm.FromStep(new SequenceStep { Name = "拇指对捏", Positions = [4500, 5200, 6200, 0, 0, 0], Speed = 12000, CurrentLimit = 450, DelayMs = 600, WaitReached = true }));

        StepsGrid.ItemsSource = _rows;
        Retranslate();
        SetConnected(_controller?.IsConnected ?? false);
    }

    public void SetConnected(bool connected)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetConnected(connected));
            return;
        }

        _connected = connected;
        BtnRun.IsEnabled = connected && !_running;
        BtnStop.IsEnabled = connected && _running;
    }

    public void UpdateSequenceState(bool running, int currentStepIndex, string status)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => UpdateSequenceState(running, currentStepIndex, status));
            return;
        }

        _running = running;
        BtnRun.IsEnabled = _connected && !running;
        BtnStop.IsEnabled = _connected && running;
        StepsGrid.IsReadOnly = running;

        if (currentStepIndex >= 0 && currentStepIndex < _rows.Count)
        {
            StepsGrid.SelectedIndex = currentStepIndex;
            StepsGrid.ScrollIntoView(_rows[currentStepIndex], null);
        }

        if (!string.IsNullOrWhiteSpace(status))
            LblStatus.Text = status;
    }

    public void Retranslate()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Retranslate);
            return;
        }

        bool isEn = _i18n.CurrentLanguage == "en";
        BtnAddStep.Content = isEn ? "Add Step" : "新增步骤";
        BtnCapture.Content = isEn ? "Capture Pose" : "捕获当前姿态";
        BtnDuplicate.Content = isEn ? "Duplicate" : "复制";
        BtnMoveUp.Content = isEn ? "Up" : "上移";
        BtnMoveDown.Content = isEn ? "Down" : "下移";
        BtnDelete.Content = isEn ? "Delete" : "删除";
        BtnRun.Content = isEn ? "Run" : "运行序列";
        BtnStop.Content = isEn ? "Stop" : "停止序列";
        ChkLoop.Content = isEn ? "Loop" : "循环运行";
        ChkSkipFault.Content = isEn ? "Skip on Fault" : "报警跳过";
        ToolTip.SetTip(ChkSkipFault, isEn
            ? "Auto-clear non-E-Stop faults and skip step; unchecked aborts sequence safely"
            : "某步出现非急停报警时自动清障并跳到下一步；未勾选则立即中止序列");
        BtnImport.Content = isEn ? "Import" : "导入 YAML/JSON";
        BtnExport.Content = isEn ? "Export" : "导出 YAML/JSON";

        if (StepsGrid.Columns.Count >= 11)
        {
            StepsGrid.Columns[0].Header = isEn ? "Name" : "名称";
            StepsGrid.Columns[7].Header = isEn ? "Speed" : "速度";
            StepsGrid.Columns[8].Header = isEn ? "Current" : "限流";
            StepsGrid.Columns[9].Header = isEn ? "Delay(ms)" : "延时(ms)";
            StepsGrid.Columns[10].Header = isEn ? "Wait" : "等待到位";
        }

        if (!_running)
        {
            LblStatus.Text = isEn
                ? "Ready (capture current pose or double-click cells to edit)"
                : "就绪（可捕获当前姿态，或直接双击单元格修改参数）";
        }
    }

    private void OnAddStepClick(object? sender, RoutedEventArgs e)
    {
        if (_running) return;
        bool isEn = _i18n.CurrentLanguage == "en";
        var row = new SequenceStepRowVm
        {
            Name = isEn ? $"Step {_rows.Count + 1}" : $"步骤 {_rows.Count + 1}",
            Speed = _controller?.Speed ?? HandConstants.DefaultSpeed,
            CurrentLimit = _controller?.CurrentLimit ?? HandConstants.DefaultCurrentLimit,
            DelayMs = 500,
            WaitReached = true,
        };
        _rows.Add(row);
        StepsGrid.SelectedItem = row;
    }

    private void OnCaptureClick(object? sender, RoutedEventArgs e)
    {
        if (_running) return;
        bool isEn = _i18n.CurrentLanguage == "en";
        var snap = _controller?.LastSnapshot;
        int[] pos = snap is { Connected: true }
            ? (int[])snap.Positions.Clone()
            : new int[HandConstants.NumAxes];

        var step = new SequenceStep
        {
            Name = isEn ? $"Pose {_rows.Count + 1}" : $"姿态 {_rows.Count + 1}",
            Positions = pos,
            Speed = _controller?.Speed ?? HandConstants.DefaultSpeed,
            CurrentLimit = _controller?.CurrentLimit ?? HandConstants.DefaultCurrentLimit,
            DelayMs = 500,
            WaitReached = true,
        }.Normalized();

        var row = SequenceStepRowVm.FromStep(step);
        _rows.Add(row);
        StepsGrid.SelectedItem = row;
        StepsGrid.ScrollIntoView(row, null);
        _controller?.EmitLog("INFO", $"[教导序列] 已捕获当前姿态为「{step.Name}」: [{string.Join(", ", step.Positions)}]");
    }

    private void OnDuplicateClick(object? sender, RoutedEventArgs e)
    {
        if (_running) return;
        int idx = StepsGrid.SelectedIndex;
        if (idx < 0 || idx >= _rows.Count) return;
        var copy = _rows[idx].Clone(_i18n.CurrentLanguage == "en" ? " (Copy)" : " (副本)");
        _rows.Insert(idx + 1, copy);
        StepsGrid.SelectedIndex = idx + 1;
    }

    private void OnMoveUpClick(object? sender, RoutedEventArgs e) => MoveSelected(-1);
    private void OnMoveDownClick(object? sender, RoutedEventArgs e) => MoveSelected(+1);

    private void MoveSelected(int delta)
    {
        if (_running) return;
        int idx = StepsGrid.SelectedIndex;
        int target = idx + delta;
        if (idx < 0 || idx >= _rows.Count || target < 0 || target >= _rows.Count)
            return;
        _rows.Move(idx, target);
        StepsGrid.SelectedIndex = target;
    }

    private void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (_running) return;
        int idx = StepsGrid.SelectedIndex;
        if (idx < 0 || idx >= _rows.Count) return;
        _rows.RemoveAt(idx);
        if (_rows.Count > 0)
            StepsGrid.SelectedIndex = Math.Min(idx, _rows.Count - 1);
    }

    private void OnRunClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        if (_rows.Count == 0)
        {
            LblStatus.Text = _i18n.CurrentLanguage == "en" ? "Sequence is empty." : "序列为空，请先捕获或导入步骤。";
            return;
        }
        var steps = _rows.Select(r => r.ToStep()).ToList();
        bool loop = ChkLoop.IsChecked == true;
        bool skipFault = ChkSkipFault.IsChecked == true;
        if (!_controller.StartSequence(steps, loop, skipFault))
        {
            _controller.EmitLog("WARN", "请先连接设备并确保未急停后再运行教导序列。");
        }
    }

    private void OnStopClick(object? sender, RoutedEventArgs e)
    {
        _controller?.StopSequence(syncTarget: true);
    }

    private async void OnImportClick(object? sender, RoutedEventArgs e)
    {
        if (_running) return;
        var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp is null) return;

        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = _i18n.CurrentLanguage == "en" ? "Import Teach Sequence" : "导入教导序列",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Sequence Files (*.yaml, *.yml, *.json)") { Patterns = ["*.yaml", "*.yml", "*.json"] },
                FilePickerFileTypes.All,
            ],
        });
        if (files is null || files.Count == 0) return;

        try
        {
            await using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string text = await reader.ReadToEndAsync();
            var loaded = SequenceSerializer.Deserialize(text);

            _rows.Clear();
            foreach (var step in loaded)
                _rows.Add(SequenceStepRowVm.FromStep(step));

            LblStatus.Text = $"已导入 {loaded.Count} 步序列：{files[0].Name}";
            _controller?.EmitLog("INFO", $"[教导序列] 已导入 {loaded.Count} 步序列：{files[0].Name}");
        }
        catch (Exception exc)
        {
            LblStatus.Text = $"导入失败：{exc.Message}";
            _controller?.EmitLog("ERROR", $"[教导序列] 导入失败：{exc.Message}");
        }
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp is null) return;

        var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = _i18n.CurrentLanguage == "en" ? "Export Teach Sequence" : "导出教导序列",
            SuggestedFileName = "dh116s_sequence.yaml",
            DefaultExtension = "yaml",
            FileTypeChoices =
            [
                new FilePickerFileType("YAML Files (*.yaml)") { Patterns = ["*.yaml", "*.yml"] },
                new FilePickerFileType("JSON Files (*.json)") { Patterns = ["*.json"] },
            ],
        });
        if (file is null) return;

        try
        {
            string fmt = file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "json" : "yaml";
            string payload = SequenceSerializer.Serialize(_rows.Select(r => r.ToStep()), fmt);
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(payload);

            LblStatus.Text = $"已导出 {_rows.Count} 步序列至 {file.Name}";
            _controller?.EmitLog("INFO", $"[教导序列] 已导出 {_rows.Count} 步序列至 {file.Name}");
        }
        catch (Exception exc)
        {
            LblStatus.Text = $"导出失败：{exc.Message}";
            _controller?.EmitLog("ERROR", $"[教导序列] 导出失败：{exc.Message}");
        }
    }
}
