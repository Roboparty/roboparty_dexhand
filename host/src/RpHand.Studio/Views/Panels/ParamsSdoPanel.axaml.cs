using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;

namespace RpHand.Studio.Views.Panels;

public sealed class ParamRowVm : INotifyPropertyChanged
{
    private static readonly IBrush DirtyBgBrush = SolidColorBrush.Parse("#FEF3C7");
    private static readonly IBrush DirtyFgBrush = SolidColorBrush.Parse("#92400E");
    private static readonly IBrush TransparentBrush = Brushes.Transparent;

    private string _currentValue;
    private bool _isDirty;
    private bool _isWriteUnlocked;
    private readonly Action<ParamRowVm, string>? _onUserEdited;

    public Dh116sParam Param { get; }
    public int AxisIndex { get; }
    public string PCode => Param.PCode;
    public string ParamName => Param.ParamName;
    public string SdoAddress { get; }
    public string DefaultValue { get; }
    public string Range => $"{Param.MinValue} ~ {Param.MaxValue}";
    public string Unit => Param.Unit;
    public string Access => Param.Access;
    public bool IsWritable => Param.Access.Contains('W', StringComparison.OrdinalIgnoreCase);
    public bool IsCellReadOnly => !IsWritable || !_isWriteUnlocked;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ParamRowVm(Dh116sParam param, int axisIndex, string currentValue, bool isDirty, bool writeUnlocked, Action<ParamRowVm, string>? onUserEdited)
    {
        Param = param;
        AxisIndex = axisIndex;
        _currentValue = currentValue;
        _isDirty = isDirty;
        _isWriteUnlocked = writeUnlocked;
        _onUserEdited = onUserEdited;

        var sdo = param.SdoForAxis(axisIndex);
        SdoAddress = sdo is { Index: > 0 } ? $"0x{sdo.Value.Index:X4}:{sdo.Value.SubIndex:X2}" : "--";
        DefaultValue = axisIndex < param.AxisDefaults.Length && !string.IsNullOrEmpty(param.AxisDefaults[axisIndex])
            ? param.AxisDefaults[axisIndex]
            : param.DefaultValue;
    }

    public string CurrentValue
    {
        get => _currentValue;
        set
        {
            string trimmed = (value ?? string.Empty).Trim();
            if (trimmed == _currentValue) return;
            _currentValue = trimmed;
            OnPropertyChanged();
            _onUserEdited?.Invoke(this, trimmed);
        }
    }

    public bool IsDirty
    {
        get => _isDirty;
        set
        {
            if (_isDirty == value) return;
            _isDirty = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ValueBackground));
            OnPropertyChanged(nameof(ValueForeground));
            OnPropertyChanged(nameof(ValueFontWeight));
        }
    }

    public IBrush ValueBackground => _isDirty ? DirtyBgBrush : TransparentBrush;
    public IBrush? ValueForeground => _isDirty ? DirtyFgBrush : null;
    public FontWeight ValueFontWeight => _isDirty ? FontWeight.SemiBold : FontWeight.Normal;

    public void SetValueFromDevice(string val)
    {
        _currentValue = val;
        _isDirty = false;
        OnPropertyChanged(nameof(CurrentValue));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(ValueBackground));
        OnPropertyChanged(nameof(ValueForeground));
        OnPropertyChanged(nameof(ValueFontWeight));
    }

    public void SetWriteUnlocked(bool unlocked)
    {
        if (_isWriteUnlocked == unlocked) return;
        _isWriteUnlocked = unlocked;
        OnPropertyChanged(nameof(IsCellReadOnly));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class ParamsSdoPanel : UserControl
{
    private readonly HandController? _controller;
    private readonly LocalizationService _i18n = LocalizationService.Instance;
    private readonly List<Dh116sParam> _allParams;
    private readonly Dictionary<(int RowId, int AxisIdx), string> _dirty = new();
    private readonly ObservableCollection<ParamRowVm> _visibleRows = new();

    private bool _connected;
    private bool _writeUnlocked;
    private bool _isBusy;
    private bool _initializing = true;

    public ParamsSdoPanel() : this(null!)
    {
    }

    public ParamsSdoPanel(HandController controller)
    {
        _controller = controller;
        _allParams = ResourceLoader.LoadDh116sParams();
        InitializeComponent();

        PopulateSelectors();
        ParamsGrid.ItemsSource = _visibleRows;
        _initializing = false;

        ApplyFilter();
        Retranslate();
        SetConnected(_controller?.IsConnected ?? false);
    }

    private void PopulateSelectors()
    {
        CmbGroup.Items.Clear();
        CmbGroup.Items.Add(new ComboBoxItem { Content = $"全部分组 ({_allParams.Count})", Tag = "" });
        foreach (string group in _allParams.Select(p => p.GroupName).Distinct())
        {
            int count = _allParams.Count(p => p.GroupName == group);
            CmbGroup.Items.Add(new ComboBoxItem { Content = $"{group} ({count})", Tag = group });
        }
        CmbGroup.SelectedIndex = 0;

        CmbAxis.Items.Clear();
        foreach (var spec in HandConstants.Dh116sAxes)
        {
            CmbAxis.Items.Add(new ComboBoxItem
            {
                Content = $"轴 {spec.AxisId} ({spec.NameZh})",
                Tag = spec.Index,
            });
        }
        CmbAxis.SelectedIndex = 0;
    }

    private int SelectedAxisIndex =>
        CmbAxis.SelectedItem is ComboBoxItem item && item.Tag is int ax ? ax : 0;

    private string SelectedGroup =>
        CmbGroup.SelectedItem is ComboBoxItem item && item.Tag is string g ? g : string.Empty;

    public void SetConnected(bool connected)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetConnected(connected));
            return;
        }

        _connected = connected;
        UpdateActionButtonsState();
    }

    private void UpdateActionButtonsState()
    {
        bool canIo = _connected && !_isBusy;
        BtnReadSelected.IsEnabled = canIo;
        BtnReadVisible.IsEnabled = canIo;
        BtnWriteDirty.IsEnabled = canIo && _writeUnlocked;
        BtnSaveEeprom.IsEnabled = canIo && _writeUnlocked;
        BtnRawRead.IsEnabled = canIo;
        BtnRawWrite.IsEnabled = canIo;
        BtnRawSaveEeprom.IsEnabled = canIo;
    }

    public void Retranslate()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Retranslate);
            return;
        }

        bool isEn = _i18n.CurrentLanguage == "en";
        TabParams.Header = isEn ? $"Drive Params ({_allParams.Count})" : $"驱动参数表 ({_allParams.Count}项)";
        TabRawSdo.Header = isEn ? "Raw SDO Console" : "原生 SDO 工程师调试";

        TxtSearch.Watermark = isEn
            ? "Search P-code / name / SDO address (e.g. P40.32 or 0x2017)..."
            : "搜索 P码 / 参数名 / SDO地址 (如 P40.32 或 0x2017)...";

        UpdateWriteLockLabel();
        BtnReadSelected.Content = isEn ? "Read Selected" : "读取选中";
        BtnReadVisible.Content = isEn ? "Read Visible" : "批量读可见";
        BtnWriteDirty.Content = isEn ? "Write Dirty" : "写入修改";
        BtnSaveEeprom.Content = isEn ? "Save EEPROM" : "保存 EEPROM";
        BtnExportSnapshot.Content = isEn ? "Export JSON" : "导出快照";

        if (ParamsGrid.Columns.Count >= 8)
        {
            ParamsGrid.Columns[0].Header = isEn ? "P-Code" : "P码";
            ParamsGrid.Columns[1].Header = isEn ? "Parameter" : "参数名称";
            ParamsGrid.Columns[2].Header = isEn ? "SDO Addr" : "SDO地址";
            ParamsGrid.Columns[3].Header = isEn ? "Value (Edit)" : "当前值(双击改)";
            ParamsGrid.Columns[4].Header = isEn ? "Default" : "默认值";
            ParamsGrid.Columns[5].Header = isEn ? "Range" : "范围";
            ParamsGrid.Columns[6].Header = isEn ? "Unit" : "单位";
            ParamsGrid.Columns[7].Header = isEn ? "Access" : "权限";
        }

        LblLen.Text = isEn ? "Size:" : "长度:";
        LblVal.Text = isEn ? "Value (Dec/Hex):" : "写入值 (Dec/Hex):";
        BtnRawRead.Content = isEn ? "SDO Read (0x40)" : "SDO 读取 (0x40)";
        BtnRawWrite.Content = isEn ? "SDO Write" : "SDO 写入";
        BtnRawSaveEeprom.Content = isEn ? "Save EEPROM" : "保存 EEPROM";
        BtnClearConsole.Content = isEn ? "Clear" : "清空输出";

        if (CmbGroup.Items.Count > 0 && CmbGroup.Items[0] is ComboBoxItem allItem)
            allItem.Content = isEn ? $"All Groups ({_allParams.Count})" : $"全部分组 ({_allParams.Count})";

        for (int i = 0; i < HandConstants.Dh116sAxes.Count && i < CmbAxis.Items.Count; i++)
        {
            if (CmbAxis.Items[i] is ComboBoxItem axItem)
            {
                var spec = HandConstants.Dh116sAxes[i];
                axItem.Content = isEn ? $"Axis {spec.AxisId} ({spec.NameEn})" : $"轴 {spec.AxisId} ({spec.NameZh})";
            }
        }
    }

    private void UpdateWriteLockLabel()
    {
        bool isEn = _i18n.CurrentLanguage == "en";
        BtnWriteLock.Content = _writeUnlocked
            ? (isEn ? "Unlocked (RW)" : "已解锁写入")
            : (isEn ? "Locked (RO)" : "写入已锁定");
        ToolTip.SetTip(BtnWriteLock, isEn
            ? "Write protection: locked by default; unlock to edit & write parameters or save EEPROM"
            : "防误改保护：默认只读，点击解锁后可编辑、写入参数与保存 EEPROM");
    }

    private void OnWriteLockToggled(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _writeUnlocked = BtnWriteLock.IsChecked == true;
        UpdateWriteLockLabel();
        foreach (var row in _visibleRows)
            row.SetWriteUnlocked(_writeUnlocked);
        UpdateActionButtonsState();
    }

    private void OnFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initializing) ApplyFilter();
    }

    private void OnAxisChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initializing) ApplyFilter();
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_initializing) ApplyFilter();
    }

    private void ApplyFilter()
    {
        string grp = SelectedGroup;
        string kw = (TxtSearch.Text ?? string.Empty).Trim();
        int ax = SelectedAxisIndex;

        _visibleRows.Clear();
        foreach (var p in _allParams)
        {
            if (!string.IsNullOrEmpty(grp) && !string.Equals(p.GroupName, grp, StringComparison.Ordinal))
                continue;

            var sdo = p.SdoForAxis(ax);
            string sdoStr = sdo is { Index: > 0 } ? $"0x{sdo.Value.Index:X4}:{sdo.Value.SubIndex:X2}" : "";

            if (!string.IsNullOrEmpty(kw))
            {
                bool match = p.PCode.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                             p.ParamName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                             p.GroupName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                             sdoStr.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                             p.Description.Contains(kw, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
            }

            bool isDirty = _dirty.TryGetValue((p.RowId, ax), out var dirtyVal);
            string curVal = isDirty
                ? dirtyVal!
                : (ax < p.CurrentValues.Length && !string.IsNullOrEmpty(p.CurrentValues[ax]) ? p.CurrentValues[ax] : p.DefaultValue);

            _visibleRows.Add(new ParamRowVm(p, ax, curVal, isDirty, _writeUnlocked, OnRowUserEdited));
        }
    }

    private void OnRowUserEdited(ParamRowVm row, string newVal)
    {
        if (!row.IsWritable || !_writeUnlocked) return;
        _dirty[(row.Param.RowId, row.AxisIndex)] = newVal;
        row.IsDirty = true;
    }

    private void OnParamSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ParamsGrid.SelectedItem is ParamRowVm row)
        {
            var p = row.Param;
            string desc = string.IsNullOrWhiteSpace(p.Description) ? "无附加说明" : p.Description;
            LblDesc.Text = $"[{p.PCode}] {p.ParamName} ({p.DataAttr}, {p.Access}) — {desc}";
        }
    }

    private static string FormatRawToDisplay(Dh116sParam p, uint raw)
    {
        if (p.IsHex)
            return $"0x{raw:X4}";
        if (p.DecPlaces > 0)
        {
            double scaled = raw / Math.Pow(10, p.DecPlaces);
            return scaled.ToString($"F{p.DecPlaces}", CultureInfo.InvariantCulture);
        }
        return raw.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryParseDisplayToRaw(Dh116sParam p, string txt, out uint raw)
    {
        raw = 0;
        string s = (txt ?? string.Empty).Trim();
        if (s.Length == 0) return false;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out raw);

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            double scaled = p.DecPlaces > 0 ? d * Math.Pow(10, p.DecPlaces) : d;
            long rounded = (long)Math.Round(scaled, MidpointRounding.AwayFromZero);
            raw = unchecked((uint)rounded);
            return true;
        }
        return false;
    }

    private static bool TryParseHexOrDec(string? text, out uint value)
    {
        value = 0;
        string s = (text ?? string.Empty).Trim();
        if (s.Length == 0) return false;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        if (uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signed))
        {
            value = unchecked((uint)signed);
            return true;
        }
        return false;
    }

    private async void OnReadSelectedClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_connected || _isBusy) return;
        if (ParamsGrid.SelectedItem is not ParamRowVm row) return;

        var sdo = row.Param.SdoForAxis(row.AxisIndex);
        if (sdo is null || sdo.Value.Index == 0)
        {
            _controller.EmitLog("WARN", $"{row.PCode} 无对应 CANopen SDO 映射地址。");
            return;
        }

        _isBusy = true;
        UpdateActionButtonsState();
        try
        {
            var res = await Task.Run(() => _controller.ReadSdo((ushort)sdo.Value.Index, (byte)sdo.Value.SubIndex));
            if (res.Ok)
            {
                string disp = FormatRawToDisplay(row.Param, res.Value);
                row.Param.CurrentValues[row.AxisIndex] = disp;
                _dirty.Remove((row.Param.RowId, row.AxisIndex));
                row.SetValueFromDevice(disp);
                LblDesc.Text = $"[{row.PCode}] 读取成功：{disp} (raw={res.Value})";
            }
            else
            {
                LblDesc.Text = $"[{row.PCode}] 读取失败：{HandConstants.FormatAbortCode(res.AbortCode)}";
            }
        }
        finally
        {
            _isBusy = false;
            UpdateActionButtonsState();
        }
    }

    private async void OnReadVisibleClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_connected || _isBusy) return;

        var targets = _visibleRows.Take(40).ToList();
        if (targets.Count == 0) return;

        int ax = SelectedAxisIndex;
        _isBusy = true;
        UpdateActionButtonsState();
        LblDesc.Text = $"正在批量读取轴 {ax + 1} 参数 (共 {targets.Count} 项)...";

        try
        {
            var results = await Task.Run(() =>
            {
                var list = new List<(ParamRowVm Row, SdoResult Res)>(targets.Count);
                foreach (var row in targets)
                {
                    var sdo = row.Param.SdoForAxis(row.AxisIndex);
                    if (sdo is null || sdo.Value.Index == 0) continue;
                    var res = _controller.ReadSdo((ushort)sdo.Value.Index, (byte)sdo.Value.SubIndex);
                    list.Add((row, res));
                }
                return list;
            });

            int okCount = 0;
            foreach (var (row, res) in results)
            {
                if (res.Ok)
                {
                    string disp = FormatRawToDisplay(row.Param, res.Value);
                    row.Param.CurrentValues[row.AxisIndex] = disp;
                    _dirty.Remove((row.Param.RowId, row.AxisIndex));
                    row.SetValueFromDevice(disp);
                    okCount++;
                }
            }
            string msg = $"已读取轴 {ax + 1} 参数 {okCount}/{targets.Count} 项。";
            LblDesc.Text = msg;
            _controller.EmitLog("INFO", msg);
        }
        finally
        {
            _isBusy = false;
            UpdateActionButtonsState();
        }
    }

    private async void OnWriteDirtyClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_connected || !_writeUnlocked || _isBusy) return;
        if (_dirty.Count == 0)
        {
            LblDesc.Text = "当前无待写入的修改项，请先在表格「当前值」列双击修改参数值。";
            return;
        }

        var byId = _allParams.ToDictionary(p => p.RowId);
        var pending = _dirty.ToList();

        _isBusy = true;
        UpdateActionButtonsState();
        try
        {
            var writtenItems = await Task.Run(() =>
            {
                var done = new List<(int RowId, int Ax, string DisplayVal)>();
                foreach (var ((rid, ax), txt) in pending)
                {
                    if (!byId.TryGetValue(rid, out var p)) continue;
                    var sdo = p.SdoForAxis(ax);
                    if (sdo is null || sdo.Value.Index == 0) continue;
                    if (!TryParseDisplayToRaw(p, txt, out uint raw))
                    {
                        _controller.EmitLog("ERROR", $"{p.PCode} 非法输入值: {txt}");
                        continue;
                    }
                    var res = _controller.WriteSdo((ushort)sdo.Value.Index, (byte)sdo.Value.SubIndex, raw, p.ByteSize);
                    if (res.Ok)
                        done.Add((rid, ax, FormatRawToDisplay(p, raw)));
                }
                return done;
            });

            foreach (var (rid, ax, disp) in writtenItems)
            {
                if (byId.TryGetValue(rid, out var p) && ax < p.CurrentValues.Length)
                    p.CurrentValues[ax] = disp;
                _dirty.Remove((rid, ax));
                var row = _visibleRows.FirstOrDefault(r => r.Param.RowId == rid && r.AxisIndex == ax);
                row?.SetValueFromDevice(disp);
            }

            string msg = $"已完成 SDO 写入 {writtenItems.Count}/{pending.Count} 项（需保存 EEPROM 才会掉电保留）。";
            LblDesc.Text = msg;
            _controller.EmitLog("INFO", msg);
        }
        finally
        {
            _isBusy = false;
            UpdateActionButtonsState();
        }
    }

    private async void OnSaveEepromClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_connected || _isBusy) return;

        bool confirmed = await ShowConfirmDialogAsync(
            _i18n.CurrentLanguage == "en" ? "Confirm Save to EEPROM" : "确认保存至 EEPROM",
            _i18n.CurrentLanguage == "en"
                ? "Execute CANopen 0x1010 EEPROM store sequence (save_sdo)?\nDo NOT power off or disconnect CAN-FD cable while saving."
                : "即将执行 CANopen 两步 0x1010 EEPROM 固化序列（save_sdo），\n写入期间请勿断电或拔插 CAN-FD 线缆。是否继续？");
        if (!confirmed) return;

        _isBusy = true;
        UpdateActionButtonsState();
        try
        {
            bool ok = await Task.Run(() => _controller.SaveSdo());
            string msg = ok ? "驱动器参数已成功固化写入 EEPROM。" : "EEPROM 保存失败，请检查日志。";
            LblDesc.Text = msg;
            AppendSdoConsole(ok ? "SAVE EEPROM (0x1010) -> OK" : "SAVE EEPROM (0x1010) -> FAILED");
            await ShowInfoDialogAsync(
                _i18n.CurrentLanguage == "en"
                    ? (ok ? "EEPROM Saved" : "EEPROM Save Failed")
                    : (ok ? "EEPROM 保存成功" : "EEPROM 保存失败"),
                msg);
        }
        finally
        {
            _isBusy = false;
            UpdateActionButtonsState();
        }
    }

    private async Task ShowInfoDialogAsync(string title, string message)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        var dlg = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var btnOk = new Button
        {
            Content = _i18n.Tr("dlg.about.ok"),
            Classes = { "accent" },
            MinWidth = 84,
            HorizontalAlignment = HorizontalAlignment.Right,
            IsDefault = true,
            IsCancel = true,
        };
        btnOk.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                btnOk,
            },
        };
        await dlg.ShowDialog(owner);
    }

    private async Task<bool> ShowConfirmDialogAsync(string title, string message)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return false;

        bool accepted = false;
        var dlg = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var btnYes = new Button
        {
            Content = _i18n.CurrentLanguage == "en" ? "Confirm" : "确认继续",
            Classes = { "accent" },
            MinWidth = 88,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        var btnNo = new Button
        {
            Content = _i18n.CurrentLanguage == "en" ? "Cancel" : "取消",
            MinWidth = 88,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        btnYes.Click += (_, _) => { accepted = true; dlg.Close(); };
        btnNo.Click += (_, _) => { accepted = false; dlg.Close(); };

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { btnNo, btnYes },
        };

        dlg.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                btnRow,
            },
        };

        await dlg.ShowDialog(owner);
        return accepted;
    }

    private async void OnExportSnapshotClick(object? sender, RoutedEventArgs e)
    {
        var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp is null) return;

        var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = _i18n.CurrentLanguage == "en" ? "Export Drive Params Snapshot" : "导出参数快照 JSON",
            SuggestedFileName = "dh116s_params_snapshot.json",
            DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("JSON Files (*.json)") { Patterns = ["*.json"] }],
        });
        if (file is null) return;

        var payload = _allParams.Select(p => new
        {
            p_code = p.PCode,
            group = p.GroupName,
            name = p.ParamName,
            values = p.CurrentValues,
            defaults = p.AxisDefaults,
            unit = p.Unit,
        }).ToList();

        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        string json = JsonSerializer.Serialize(payload, opts);
        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(json);

        _controller?.EmitLog("INFO", $"已导出 {payload.Count} 项参数快照至: {file.Name}");
    }

    // ------------------------------------------------------------------
    // Tab 2: Raw SDO Engineer Console
    // ------------------------------------------------------------------
    private void OnPresetFwClick(object? sender, RoutedEventArgs e) { TxtSdoIndex.Text = "0x200E"; TxtSdoSubIndex.Text = "0x1E"; }
    private void OnPresetHandSideClick(object? sender, RoutedEventArgs e) { TxtSdoIndex.Text = "0x2030"; TxtSdoSubIndex.Text = "0x05"; }
    private void OnPresetSafeCurClick(object? sender, RoutedEventArgs e) { TxtSdoIndex.Text = "0x2017"; TxtSdoSubIndex.Text = "0x01"; }
    private void OnPresetSnClick(object? sender, RoutedEventArgs e) { TxtSdoIndex.Text = "0x2030"; TxtSdoSubIndex.Text = "0x06"; }
    private void OnClearConsoleClick(object? sender, RoutedEventArgs e) => TxtSdoOutput.Text = string.Empty;

    private int SelectedByteSize
    {
        get
        {
            if (CmbSdoSize.SelectedItem is ComboBoxItem item && item.Tag is string s && int.TryParse(s, out int v))
                return v;
            return 2;
        }
    }

    private void AppendSdoConsole(string line)
    {
        string ts = DateTime.Now.ToString("HH:mm:ss.fff");
        string entry = $"[{ts}] {line}";
        TxtSdoOutput.Text = string.IsNullOrEmpty(TxtSdoOutput.Text)
            ? entry
            : $"{TxtSdoOutput.Text}\n{entry}";
        TxtSdoOutput.CaretIndex = TxtSdoOutput.Text.Length;
    }

    private async void OnRawReadClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_connected || _isBusy) return;
        if (!TryParseHexOrDec(TxtSdoIndex.Text, out uint idxVal) || idxVal > 0xFFFF ||
            !TryParseHexOrDec(TxtSdoSubIndex.Text, out uint subVal) || subVal > 0xFF)
        {
            AppendSdoConsole("[ERR] Index 或 SubIndex 格式无效。");
            return;
        }

        ushort idx = (ushort)idxVal;
        byte sub = (byte)subVal;
        _isBusy = true;
        UpdateActionButtonsState();
        try
        {
            var res = await Task.Run(() => _controller.ReadSdo(idx, sub));
            if (res.Ok)
            {
                string rawPart = string.IsNullOrEmpty(res.RawTx) ? "" : $"\n   TX: {res.RawTx}\n   RX: {res.RawRx}";
                AppendSdoConsole($"RD 0x{idx:X4}:{sub:X2} -> OK | val={res.Value} (0x{res.Value:X8}){rawPart}");
            }
            else
            {
                AppendSdoConsole($"RD 0x{idx:X4}:{sub:X2} -> ABORT {HandConstants.FormatAbortCode(res.AbortCode)}");
            }
        }
        finally
        {
            _isBusy = false;
            UpdateActionButtonsState();
        }
    }

    private async void OnRawWriteClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || !_connected || _isBusy) return;
        if (!TryParseHexOrDec(TxtSdoIndex.Text, out uint idxVal) || idxVal > 0xFFFF ||
            !TryParseHexOrDec(TxtSdoSubIndex.Text, out uint subVal) || subVal > 0xFF ||
            !TryParseHexOrDec(TxtSdoValue.Text, out uint val))
        {
            AppendSdoConsole("[ERR] Index / SubIndex / Value 格式无效。");
            return;
        }

        ushort idx = (ushort)idxVal;
        byte sub = (byte)subVal;
        int blen = SelectedByteSize;
        _isBusy = true;
        UpdateActionButtonsState();
        try
        {
            var res = await Task.Run(() => _controller.WriteSdo(idx, sub, val, blen));
            if (res.Ok)
            {
                string rawPart = string.IsNullOrEmpty(res.RawTx) ? "" : $"\n   TX: {res.RawTx}\n   RX: {res.RawRx}";
                AppendSdoConsole($"WR 0x{idx:X4}:{sub:X2} ({blen}B) = {val} (0x{val:X}) -> OK{rawPart}");
            }
            else
            {
                AppendSdoConsole($"WR 0x{idx:X4}:{sub:X2} -> ABORT {HandConstants.FormatAbortCode(res.AbortCode)}");
            }
        }
        finally
        {
            _isBusy = false;
            UpdateActionButtonsState();
        }
    }
}
