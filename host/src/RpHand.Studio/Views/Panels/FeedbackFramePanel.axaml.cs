using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;

namespace RpHand.Studio.Views.Panels;

public sealed class FrameRowVm
{
    private static readonly IBrush BrushTx = SolidColorBrush.Parse("#2563EB");
    private static readonly IBrush BrushRx = SolidColorBrush.Parse("#059669");
    private static readonly IBrush BrushErr = SolidColorBrush.Parse("#DC2626");

    public FrameRecord Record { get; }
    public long TimestampMs => Record.TimestampMs;
    public string Direction => Record.Direction;
    public string FrameType => Record.FrameType;
    public int Length => Record.Length;
    public string RawHexPreview { get; }
    public string Summary => Record.Summary;
    public IBrush DirectionBrush { get; }

    public FrameRowVm(FrameRecord record)
    {
        Record = record;
        RawHexPreview = record.RawHex.Length > 72
            ? string.Concat(record.RawHex.AsSpan(0, 72), "...")
            : record.RawHex;

        if (string.Equals(record.Category, "ERR", StringComparison.OrdinalIgnoreCase))
            DirectionBrush = BrushErr;
        else if (string.Equals(record.Direction, "TX", StringComparison.OrdinalIgnoreCase))
            DirectionBrush = BrushTx;
        else
            DirectionBrush = BrushRx;
    }
}

public partial class FeedbackFramePanel : UserControl
{
    private const int MaxStoredRows = 20_000;
    private const int TrimChunkSize = 2_000;
    private const int MaxPendingQueue = 5_000;
    private const int FlushIntervalMs = 100; // 10 Hz batch UI flush

    private readonly HandController? _controller;
    private readonly LocalizationService _i18n = LocalizationService.Instance;
    private readonly ConcurrentQueue<FrameRecord> _pendingQueue = new();
    private readonly List<FrameRecord> _allFrames = new(2048);
    private readonly DispatcherTimer _flushTimer;

    private ObservableCollection<FrameRowVm> _visibleRows = new();
    private volatile bool _capturing;
    private bool _connected;
    private bool _initialized;
    private long _captureStartTicks;
    private string _categoryFilter = "ALL";
    private int _txCount;
    private int _rxCount;

    public FeedbackFramePanel() : this(null!)
    {
    }

    public FeedbackFramePanel(HandController controller)
    {
        _controller = controller;
        InitializeComponent();
        _initialized = true;

        FramesGrid.ItemsSource = _visibleRows;

        _flushTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(FlushIntervalMs),
        };
        _flushTimer.Tick += OnFlushTick;

        Retranslate();
        SetConnected(_controller?.IsConnected ?? false);
    }

    public void StopCapture() => SetCapturing(false);

    public void OnFrameRecorded(FrameRecord record)
    {
        // Zero work when capture is OFF
        if (!_capturing || record is null)
            return;

        if (_pendingQueue.Count >= MaxPendingQueue)
            _pendingQueue.TryDequeue(out _);

        _pendingQueue.Enqueue(record);
    }

    private void OnControllerSamplesAcquired(object? sender, IReadOnlyList<HandSnapshot> samples)
    {
        if (!_capturing || samples is null || samples.Count == 0)
            return;

        // Capture latest sample per drain batch as canonical 49-byte rev13 0x05 feedback frame
        var snap = samples[^1];
        byte[] raw = FrameCodec.EncodeFeedbackFrame(snap);
        string hex = FrameCodec.ToHexString(raw);
        int nid = _controller?.Identity.NodeId ?? 1;
        long ms = (long)((Stopwatch.GetTimestamp() - _captureStartTicks) * 1000.0 / Stopwatch.Frequency);

        bool hasFault = false;
        for (int i = 0; i < snap.FaultCodes.Length; i++)
        {
            if (snap.FaultCodes[i] != 0)
            {
                hasFault = true;
                break;
            }
        }

        string summary = $"Pos=[{string.Join(", ", snap.Positions)}] | Cur=[{string.Join(", ", snap.Currents)}] mA | Fault=[{string.Join(", ", snap.FaultCodes)}]";
        var rec = new FrameRecord(
            TimestampMs: ms,
            Direction: "RX",
            FrameType: $"0x05 PDO反馈 (0x{0x480 + nid:X3})",
            Category: hasFault ? "ERR" : "RX_FB",
            Length: raw.Length,
            RawHex: hex,
            Summary: summary,
            Detail: $"COB-ID: 0x{0x480 + nid:X3} | DLC: {raw.Length} B\nHEX: {hex}\n\n{FrameCodec.FormatAxisDetail(snap)}");

        OnFrameRecorded(rec);
    }

    public void SetConnected(bool connected)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetConnected(connected));
            return;
        }
        _connected = connected;
    }

    public void Retranslate()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Retranslate);
            return;
        }

        bool isEn = _i18n.CurrentLanguage == "en";
        BtnCapture.Content = _capturing ? _i18n.Tr("fv.stop") : _i18n.Tr("fv.start");
        BtnClear.Content = _i18n.Tr("fv.clear");
        BtnCopyHex.Content = _i18n.Tr("fv.copy");
        BtnExportCsv.Content = _i18n.Tr("fv.export");
        ChkAutoScroll.Content = _i18n.Tr("fv.autoscroll");
        LblFilter.Text = _i18n.Tr("fv.type");

        if (FramesGrid.Columns.Count >= 6)
        {
            FramesGrid.Columns[0].Header = isEn ? "Time(ms)" : "时间(ms)";
            FramesGrid.Columns[1].Header = isEn ? "Dir" : "方向";
            FramesGrid.Columns[2].Header = isEn ? "Type" : "类型";
            FramesGrid.Columns[3].Header = isEn ? "Len" : "长度";
            FramesGrid.Columns[4].Header = isEn ? "Raw HEX" : "原始数据";
            FramesGrid.Columns[5].Header = isEn ? "Summary" : "解析摘要";
        }

        UpdateStatusAndStats();
    }

    private void OnCaptureToggled(object? sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        SetCapturing(BtnCapture.IsChecked == true);
    }

    private void SetCapturing(bool enabled)
    {
        if (_capturing == enabled) return;
        _capturing = enabled;

        if (_controller is not null)
        {
            _controller.SetFrameCaptureEnabled(enabled);
            if (enabled)
                _controller.SamplesAcquired += OnControllerSamplesAcquired;
            else
                _controller.SamplesAcquired -= OnControllerSamplesAcquired;
        }

        if (enabled)
        {
            _captureStartTicks = Stopwatch.GetTimestamp();
            _flushTimer.Start();
            BtnCapture.Content = _i18n.Tr("fv.stop");
            LblCaptureStatus.Foreground = SolidColorBrush.Parse("#059669");
        }
        else
        {
            _flushTimer.Stop();
            // Drain any remaining queued frames so stopping never strands recent frames
            OnFlushTick(this, EventArgs.Empty);
            BtnCapture.Content = _i18n.Tr("fv.start");
            LblCaptureStatus.Foreground = SolidColorBrush.Parse("#64748B");
        }

        if (BtnCapture.IsChecked != enabled)
            BtnCapture.IsChecked = enabled;

        UpdateStatusAndStats();
    }

    private void OnFlushTick(object? sender, EventArgs e)
    {
        if (_pendingQueue.IsEmpty)
            return;

        bool appendedVisible = false;
        while (_pendingQueue.TryDequeue(out var rec))
        {
            _allFrames.Add(rec);
            if (string.Equals(rec.Direction, "TX", StringComparison.OrdinalIgnoreCase))
                _txCount++;
            else
                _rxCount++;

            if (MatchesFilter(rec))
            {
                _visibleRows.Add(new FrameRowVm(rec));
                appendedVisible = true;
            }
        }

        // Chunk-trim at 20,000 cap and keep _visibleRows synchronized with _allFrames
        bool trimmedAll = false;
        if (_allFrames.Count > MaxStoredRows)
        {
            int removeCount = Math.Max(TrimChunkSize, _allFrames.Count - MaxStoredRows);
            for (int i = 0; i < removeCount; i++)
            {
                if (string.Equals(_allFrames[i].Direction, "TX", StringComparison.OrdinalIgnoreCase))
                    _txCount--;
                else
                    _rxCount--;
            }
            _allFrames.RemoveRange(0, removeCount);
            trimmedAll = true;
        }

        if (trimmedAll)
        {
            RebuildVisibleRows();
            return;
        }

        if (_visibleRows.Count > MaxStoredRows)
        {
            int drop = Math.Max(TrimChunkSize, _visibleRows.Count - MaxStoredRows);
            var trimmed = new ObservableCollection<FrameRowVm>();
            for (int i = drop; i < _visibleRows.Count; i++)
                trimmed.Add(_visibleRows[i]);
            _visibleRows = trimmed;
            FramesGrid.ItemsSource = _visibleRows;
            appendedVisible = true;
        }

        if (appendedVisible && ChkAutoScroll.IsChecked == true && _visibleRows.Count > 0)
            FramesGrid.ScrollIntoView(_visibleRows[^1], null);

        UpdateStatusAndStats();
    }

    private bool MatchesFilter(FrameRecord rec)
    {
        return _categoryFilter switch
        {
            "ALL" => true,
            "RX" => rec.Category.Equals("RX_FB", StringComparison.OrdinalIgnoreCase),
            "TX" => rec.Category.Equals("TX_CMD", StringComparison.OrdinalIgnoreCase),
            "SDO" => rec.Category.Equals("SDO", StringComparison.OrdinalIgnoreCase),
            "OTA" => rec.Category.Equals("OTA", StringComparison.OrdinalIgnoreCase),
            "ERR" => rec.Category.Equals("ERR", StringComparison.OrdinalIgnoreCase) ||
                     rec.Summary.Contains("ABORT", StringComparison.OrdinalIgnoreCase) ||
                     rec.Summary.Contains("ERR", StringComparison.OrdinalIgnoreCase),
            _ => true,
        };
    }

    private void RebuildVisibleRows()
    {
        var rebuilt = new ObservableCollection<FrameRowVm>();
        for (int i = 0; i < _allFrames.Count; i++)
        {
            var rec = _allFrames[i];
            if (MatchesFilter(rec))
                rebuilt.Add(new FrameRowVm(rec));
        }
        _visibleRows = rebuilt;
        FramesGrid.ItemsSource = _visibleRows;

        if (ChkAutoScroll.IsChecked == true && _visibleRows.Count > 0)
            FramesGrid.ScrollIntoView(_visibleRows[^1], null);

        UpdateStatusAndStats();
    }

    private void UpdateStatusAndStats()
    {
        bool isEn = _i18n.CurrentLanguage == "en";
        int total = _allFrames.Count;
        int shown = _visibleRows.Count;

        LblCaptureStatus.Text = _capturing
            ? (isEn ? $"Capturing ({total})" : $"采集中 ({total} 帧)")
            : _i18n.Tr("fv.stopped");

        LblStats.Text = total == 0
            ? (isEn ? "No frames captured" : "无数据")
            : (isEn
                ? $"Total {total} frames (Shown {shown} | TX {_txCount} / RX {_rxCount})"
                : $"总计 {total} 帧 (显示 {shown} 帧 | TX {_txCount} / RX {_rxCount})");
    }

    private void OnCategoryChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        if (CmbCategory.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _categoryFilter = tag;
            RebuildVisibleRows();
        }
    }

    private void OnClearClick(object? sender, RoutedEventArgs e)
    {
        while (_pendingQueue.TryDequeue(out _)) { }
        _allFrames.Clear();
        _txCount = 0;
        _rxCount = 0;
        _visibleRows = new ObservableCollection<FrameRowVm>();
        FramesGrid.ItemsSource = _visibleRows;
        TxtDetail.Text = _i18n.CurrentLanguage == "en"
            ? "Select a row to inspect full HEX payload and rev13 0x05 decoded axes"
            : "选中一行可查看完整 HEX 与 rev13 0x05 逐轴解码详情";
        UpdateStatusAndStats();
    }

    private void OnFrameSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (FramesGrid.SelectedItem is not FrameRowVm row)
            return;

        var rec = row.Record;
        if (TryDecodeRev13FeedbackDetail(rec, out string decoded))
        {
            TxtDetail.Text = decoded;
        }
        else
        {
            TxtDetail.Text = !string.IsNullOrWhiteSpace(rec.Detail)
                ? rec.Detail
                : $"{rec.FrameType} ({rec.Length} B)\nHEX: {rec.RawHex}\n{rec.Summary}";
        }
    }

    private bool TryDecodeRev13FeedbackDetail(FrameRecord rec, out string formatted)
    {
        formatted = string.Empty;
        if (string.IsNullOrWhiteSpace(rec.RawHex))
            return false;

        if (!TryParseHexBytes(rec.RawHex, out byte[] bytes))
            return false;

        if (bytes.Length < FrameCodec.FeedbackFrameLength || bytes[0] != FrameCodec.FeedbackFrameType)
            return false;

        try
        {
            var decodedAxes = FrameCodec.DecodeFeedbackFrame(bytes);
            bool angleConv = _controller?.AngleConversion ?? true;

            var sb = new StringBuilder(512);
            sb.AppendLine($"{rec.FrameType} | DLC: {bytes.Length} B | t={rec.TimestampMs} ms");
            sb.AppendLine($"HEX: {rec.RawHex}");
            sb.AppendLine("rev13 0x05 逐轴解码 (FrameCodec.DecodeFeedbackFrame):");
            for (int i = 0; i < decodedAxes.Length && i < HandConstants.Dh116sAxes.Count; i++)
            {
                var ax = decodedAxes[i];
                var spec = HandConstants.Dh116sAxes[i];
                double angle = HandConstants.AngleFromPosition(i, ax.Position, angleConv);
                string en = ax.Enabled ? "使能" : "失能";
                string hm = ax.Homed ? "已回零" : "未回零";
                string rc = ax.PositionReached ? "到位" : "运动中";
                string run = HandConstants.AxisRunStates.TryGetValue(ax.RunState, out var rs) ? rs : $"S{ax.RunState}";
                string fltTxt = ax.FaultCode != 0
                    ? $"报警 Er{ax.FaultCode:D2} ({HandConstants.DecodeAlarm(ax.FaultCode).Name})"
                    : "正常";
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  J{ax.AxisId} {spec.NameZh,-4} | Pos={ax.Position,5} ({angle,5:F1}°) | Vel={ax.Velocity,6} | Cur={ax.CurrentMa,5} mA | St=0x{ax.StatusRaw:X2} [{en}/{hm}/{rc}/{run}] | {fltTxt}"));
            }
            formatted = sb.ToString().TrimEnd();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseHexBytes(string hex, out byte[] bytes)
    {
        string[] tokens = hex.Split([' ', '\t', '-', ','], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            bytes = [];
            return false;
        }
        bytes = new byte[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            if (!byte.TryParse(tokens[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                return false;
        }
        return true;
    }

    private async void OnCopyHexClick(object? sender, RoutedEventArgs e)
    {
        if (FramesGrid.SelectedItem is not FrameRowVm row) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
            await clipboard.SetTextAsync(row.Record.RawHex);
    }

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (_allFrames.Count == 0) return;
        var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp is null) return;

        var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = _i18n.CurrentLanguage == "en" ? "Export Captured Frames CSV" : "导出反馈帧记录",
            SuggestedFileName = "rphand_frames.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV Files (*.csv)") { Patterns = ["*.csv"] }],
        });
        if (file is null) return;

        static string CsvEscape(string s)
        {
            if (s.IndexOfAny([',', '"', '\r', '\n']) < 0) return s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        var sb = new StringBuilder(_visibleRows.Count * 128);
        sb.AppendLine("timestamp_ms,direction,frame_type,category,length,raw_hex,summary");
        foreach (var row in _visibleRows)
        {
            var r = row.Record;
            sb.Append(r.TimestampMs).Append(',')
              .Append(CsvEscape(r.Direction)).Append(',')
              .Append(CsvEscape(r.FrameType)).Append(',')
              .Append(CsvEscape(r.Category)).Append(',')
              .Append(r.Length).Append(',')
              .Append(CsvEscape(r.RawHex)).Append(',')
              .AppendLine(CsvEscape(r.Summary));
        }

        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await writer.WriteAsync(sb.ToString());

        _controller?.EmitLog("INFO", $"已导出 {_visibleRows.Count} 条反馈帧记录至: {file.Name}");
    }
}
