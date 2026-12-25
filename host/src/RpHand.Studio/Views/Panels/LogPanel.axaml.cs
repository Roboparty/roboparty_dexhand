using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RpHand.Core.Services;

namespace RpHand.Studio.Views.Panels;

public sealed class LogEntryVm
{
    private static readonly IBrush BrushInfo = SolidColorBrush.Parse("#38BDF8");
    private static readonly IBrush BrushWarn = SolidColorBrush.Parse("#FBBF24");
    private static readonly IBrush BrushError = SolidColorBrush.Parse("#F87171");
    private static readonly IBrush BrushCanFd = SolidColorBrush.Parse("#34D399");
    private static readonly IBrush BrushDefault = SolidColorBrush.Parse("#E2E8F0");

    public string Timestamp { get; }
    public string Level { get; }
    public string Message { get; }
    public string TimestampTag => $"[{Timestamp}]";
    public string LevelTag => $"[{Level,-6}]";
    public IBrush LevelBrush { get; }

    public LogEntryVm(string timestamp, string level, string message)
    {
        Timestamp = timestamp;
        Level = level;
        Message = message;
        LevelBrush = level.ToUpperInvariant() switch
        {
            "INFO" => BrushInfo,
            "WARN" or "WARNING" => BrushWarn,
            "ERROR" or "ERR" => BrushError,
            "CAN-FD" => BrushCanFd,
            _ => BrushDefault,
        };
    }
}

public partial class LogPanel : UserControl
{
    private const int MaxEntries = 5_000;
    private const int TrimChunk = 500;

    private readonly LocalizationService _i18n = LocalizationService.Instance;
    private readonly List<LogEntryVm> _allEntries = new(512);
    private ObservableCollection<LogEntryVm> _visibleEntries = new();
    private string _levelFilter = "ALL";
    private bool _initialized;

    public LogPanel()
    {
        InitializeComponent();
        LogList.ItemsSource = _visibleEntries;
        AttachedToVisualTree += (_, _) =>
        {
            if (ChkAutoScroll.IsChecked == true && _visibleEntries.Count > 0)
                Dispatcher.UIThread.Post(() => LogList.ScrollIntoView(_visibleEntries[^1]));
        };
        _initialized = true;
        Retranslate();
    }

    public void AppendLog(string timestamp, string level, string message)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AppendLog(timestamp, level, message));
            return;
        }

        string ts = string.IsNullOrEmpty(timestamp) ? DateTime.Now.ToString("HH:mm:ss.fff") : timestamp;
        string lv = string.IsNullOrEmpty(level) ? "INFO" : level;
        var entry = new LogEntryVm(ts, lv, message ?? string.Empty);

        _allEntries.Add(entry);
        if (_allEntries.Count > MaxEntries)
            _allEntries.RemoveRange(0, TrimChunk);

        if (MatchesLevel(entry.Level))
        {
            _visibleEntries.Add(entry);
            if (_visibleEntries.Count > MaxEntries)
            {
                var trimmed = new ObservableCollection<LogEntryVm>();
                for (int i = TrimChunk; i < _visibleEntries.Count; i++)
                    trimmed.Add(_visibleEntries[i]);
                _visibleEntries = trimmed;
                LogList.ItemsSource = _visibleEntries;
            }

            if (ChkAutoScroll.IsChecked == true && _visibleEntries.Count > 0)
                LogList.ScrollIntoView(_visibleEntries[^1]);
        }
    }

    public void ClearLogs()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ClearLogs);
            return;
        }

        _allEntries.Clear();
        _visibleEntries = new ObservableCollection<LogEntryVm>();
        LogList.ItemsSource = _visibleEntries;
    }

    public void Retranslate()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Retranslate);
            return;
        }

        LblFilter.Text = _i18n.Tr("log.filter");
        ChkAutoScroll.Content = _i18n.Tr("log.autoscroll");
        BtnCopy.Content = _i18n.CurrentLanguage == "en" ? "Copy Selected" : "复制选中";
        BtnClear.Content = _i18n.Tr("log.clear");
        BtnExport.Content = _i18n.Tr("log.export");
    }

    private bool MatchesLevel(string level)
    {
        if (_levelFilter == "ALL") return true;
        return string.Equals(level, _levelFilter, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildView()
    {
        var rebuilt = new ObservableCollection<LogEntryVm>();
        for (int i = 0; i < _allEntries.Count; i++)
        {
            if (MatchesLevel(_allEntries[i].Level))
                rebuilt.Add(_allEntries[i]);
        }
        _visibleEntries = rebuilt;
        LogList.ItemsSource = _visibleEntries;

        if (ChkAutoScroll.IsChecked == true && _visibleEntries.Count > 0)
            LogList.ScrollIntoView(_visibleEntries[^1]);
    }

    private void OnLevelFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        if (CmbLevel.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _levelFilter = tag;
            RebuildView();
        }
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        var selected = LogList.SelectedItems;
        var sb = new StringBuilder();
        if (selected is not null && selected.Count > 0)
        {
            foreach (var item in selected)
            {
                if (item is LogEntryVm r)
                    sb.Append('[').Append(r.Timestamp).Append("] [").Append(r.Level).Append("] ").AppendLine(r.Message);
            }
        }
        else if (_visibleEntries.Count > 0)
        {
            var r = _visibleEntries[^1];
            sb.Append('[').Append(r.Timestamp).Append("] [").Append(r.Level).Append("] ").AppendLine(r.Message);
        }

        if (sb.Length > 0)
            await clipboard.SetTextAsync(sb.ToString().TrimEnd());
    }

    private void OnClearClick(object? sender, RoutedEventArgs e) => ClearLogs();

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp is null) return;

        var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = _i18n.CurrentLanguage == "en" ? "Export Runtime Log" : "导出运行日志",
            SuggestedFileName = "rphand_studio.log",
            DefaultExtension = "log",
            FileTypeChoices =
            [
                new FilePickerFileType("Log Files (*.log, *.txt)") { Patterns = ["*.log", "*.txt"] },
            ],
        });
        if (file is null) return;

        var sb = new StringBuilder(_allEntries.Count * 80);
        for (int i = 0; i < _allEntries.Count; i++)
        {
            var r = _allEntries[i];
            sb.Append('[').Append(r.Timestamp).Append("] [").Append(r.Level).Append("] ").AppendLine(r.Message);
        }

        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(sb.ToString());
    }
}
