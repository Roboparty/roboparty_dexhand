using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;
using RpHand.Native;
using RpHand.Studio.Services;

namespace RpHand.Studio.Views.Dialogs;

public partial class ConnectionDialog : Window
{
    private sealed record ChoiceItem<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private sealed record ScannedNodeDisplay(ScannedNodeInfo Node)
    {
        public override string ToString() =>
            $"Node {Node.NodeId,-2} | {Node.Direction,-5} | FW {Node.Firmware,-10} | {HandConstants.FormatBaudPair(Node.Bitrate, Node.DataBitrate)}";
    }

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
    private bool _isScanningNodes;
    private bool _isRefreshingAdapters;

    public ConnectionConfig? ResultConfig { get; private set; }

    public ConnectionDialog()
    {
        InitializeComponent();
        PopulateStaticChoices(sdkAvailable: false, initial: new ConnectionConfig());
        _initializing = false;
        SyncBackendVisibility();
        UpdateBackendSupportBadge();
        UpdateSamplePointDetail();
        UpdateFooterSummary();
    }

    public ConnectionDialog(HandController controller, StudioSettings settings)
    {
        _controller = controller;
        _settings = settings;
        InitializeComponent();

        var initial = settings.ToConnectionConfig();
        PopulateStaticChoices(controller.SdkAvailable, initial);
        _initializing = false;
        SyncBackendVisibility();
        UpdateBackendSupportBadge();
        UpdateSamplePointDetail();
        UpdateFooterSummary();

        _ = RefreshAdaptersAsync();
    }

    private void PopulateStaticChoices(bool sdkAvailable, ConnectionConfig initial)
    {
        string hwSuffix = sdkAvailable ? string.Empty : " [SDK 未就绪]";
        CmbBackend.ItemsSource = new ChoiceItem<string>[]
        {
            new("DryRun 仿真", "dryrun"),
            new($"USB-CANFD (WinUSB / gs_usb){hwSuffix}", "gsusb"),
            new($"SocketCAN (Linux){hwSuffix}", "socketcan"),
        };
        SelectChoice(CmbBackend, initial.Backend, fallbackIndex: 0);

        CmbHandModel.ItemsSource = new ChoiceItem<string>[]
        {
            new("DH116S", "DH116S"),
            new("标准 CAN 手 (CAN_STD)", "CAN_STD"),
        };
        SelectChoice(CmbHandModel, initial.HandModel, fallbackIndex: 0);

        CmbDryRunSide.ItemsSource = new ChoiceItem<string>[]
        {
            new("右手 (Right)", "Right"),
            new("左手 (Left)", "Left"),
        };
        SelectChoice(CmbDryRunSide, initial.DryRunDirection, fallbackIndex: 0);

        TxtSerial.Text = initial.Serial;
        TxtInterface.Text = string.IsNullOrWhiteSpace(initial.Interface) ? "can0" : initial.Interface;
        SpnNodeId.Value = Math.Clamp(initial.NodeId, 1, 127);

        CmbBaudPreset.ItemsSource = BaudPresets;
        int baudIdx = Array.FindIndex(BaudPresets, b => b.Value == (initial.Bitrate, initial.DataBitrate));
        CmbBaudPreset.SelectedIndex = baudIdx >= 0 ? baudIdx : 0;

        CmbSamplePoint.ItemsSource = SamplePointPresets;
        int spIdx = Array.FindIndex(SamplePointPresets, s => string.Equals(s, initial.SamplePointPreset, StringComparison.Ordinal));
        CmbSamplePoint.SelectedIndex = spIdx >= 0 ? spIdx : 0;

        CmbFeedbackRate.ItemsSource = FeedbackRatePresets;
        int fbIdx = Array.FindIndex(FeedbackRatePresets, f => f.Value == initial.FeedbackDivider);
        CmbFeedbackRate.SelectedIndex = fbIdx >= 0 ? fbIdx : 0;

        CmbExpectedDirection.ItemsSource = new ChoiceItem<string>[]
        {
            new("不限 (Any)", "Any"),
            new("仅右手 (Right — 强校验)", "Right"),
            new("仅左手 (Left — 强校验)", "Left"),
        };
        SelectChoice(CmbExpectedDirection, initial.ExpectedDirection ?? "Any", fallbackIndex: 0);
    }

    private static void SelectChoice<T>(ComboBox combo, T target, int fallbackIndex = 0)
    {
        if (combo.ItemsSource is IEnumerable<ChoiceItem<T>> items)
        {
            int idx = 0;
            foreach (var item in items)
            {
                if (EqualityComparer<T>.Default.Equals(item.Value, target))
                {
                    combo.SelectedIndex = idx;
                    return;
                }
                idx++;
            }
        }
        combo.SelectedIndex = fallbackIndex;
    }

    private string SelectedBackend =>
        (CmbBackend.SelectedItem as ChoiceItem<string>)?.Value ?? "dryrun";

    private void OnBackendSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
            return;
        SyncBackendVisibility();
        UpdateBackendSupportBadge();
        UpdateFooterSummary();
        if (SelectedBackend is "gsusb" or "socketcan")
            _ = RefreshAdaptersAsync();
    }

    private void UpdateBackendSupportBadge()
    {
        string backend = SelectedBackend;
        if (backend == "dryrun")
        {
            LblBackendSupportBadge.Text = "DryRun: 离线仿真 (内置 6 轴物理仿真器)";
            LblBackendSupportBadge.Foreground = SolidColorBrush.Parse("#2563EB");
            return;
        }

        bool sdkAvailable = _controller?.SdkAvailable ?? false;
        var status = _controller is not null
            ? _controller.GetBackendSupportStatus(backend)
            : RphandBackendSupportStatusC.Unsupported;

        if (backend == "socketcan")
        {
            (LblBackendSupportBadge.Text, string color) = status switch
            {
                RphandBackendSupportStatusC.OfficialBaseline => ("SocketCAN: 官方基线 (OfficialBaseline)", "#059669"),
                RphandBackendSupportStatusC.ExperimentalVerified => ("SocketCAN: 实验验证项 (ExperimentalVerified)", "#D97706"),
                RphandBackendSupportStatusC.PlannedUnverified => ("SocketCAN: 计划中/未验证 (PlannedUnverified)", "#D97706"),
                _ => sdkAvailable
                    ? ("SocketCAN: 当前平台不支持 (Unsupported)", "#DC2626")
                    : ("SocketCAN: 官方基线 (OfficialBaseline — 本地 SDK 未就绪)", "#64748B"),
            };
            LblBackendSupportBadge.Foreground = SolidColorBrush.Parse(color);
            return;
        }

        if (backend == "gsusb")
        {
            (LblBackendSupportBadge.Text, string color) = status switch
            {
                RphandBackendSupportStatusC.OfficialBaseline => ("WinUSB gs_usb: 官方基线 (OfficialBaseline)", "#059669"),
                RphandBackendSupportStatusC.ExperimentalVerified => ("WinUSB gs_usb: 实验验证项 (ExperimentalVerified, 仅限 A8FA:8598 ch0)", "#D97706"),
                RphandBackendSupportStatusC.PlannedUnverified => ("WinUSB gs_usb: 计划中/未验证 (PlannedUnverified)", "#D97706"),
                _ => sdkAvailable
                    ? ("WinUSB gs_usb: 当前平台不支持 (Unsupported)", "#DC2626")
                    : ("WinUSB gs_usb: 实验验证项 (ExperimentalVerified, 仅限 A8FA:8598 ch0 — 本地 SDK 未就绪)", "#64748B"),
            };
            LblBackendSupportBadge.Foreground = SolidColorBrush.Parse(color);
            return;
        }

        LblBackendSupportBadge.Text = $"后端支持状态: {status}";
        LblBackendSupportBadge.Foreground = SolidColorBrush.Parse("#64748B");
    }

    private void OnSamplePointChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateSamplePointDetail();
        UpdateFooterSummary();
    }

    private void SyncBackendVisibility()
    {
        string backend = SelectedBackend;
        bool isDry = backend == "dryrun";
        bool isGsUsb = backend == "gsusb";
        bool isSocketCan = backend == "socketcan";

        LblDryRunSide.IsVisible = isDry;
        CmbDryRunSide.IsVisible = isDry;

        LblUsbAdapter.IsVisible = isGsUsb;
        PnlUsbAdapter.IsVisible = isGsUsb;

        LblSocketCan.IsVisible = isSocketCan;
        TxtInterface.IsVisible = isSocketCan;
    }

    private void UpdateSamplePointDetail()
    {
        string preset = CmbSamplePoint.SelectedItem as string ?? SamplePointPresets[0];
        var (arbSp, dataSp) = HandConstants.ParseSamplePointPreset(preset);
        LblSamplePointDetail.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"解析采样点: 仲裁段 {arbSp * 100:F0}% / 数据段 {dataSp * 100:F0}%");
    }

    private void UpdateFooterSummary()
    {
        var baud = (CmbBaudPreset.SelectedItem as ChoiceItem<(int Arb, int Data)>)?.Value ?? (1_000_000, 5_000_000);
        int div = (CmbFeedbackRate.SelectedItem as ChoiceItem<int>)?.Value ?? 20;
        string expectedDir = (CmbExpectedDirection.SelectedItem as ChoiceItem<string>)?.Value ?? "Any";
        string dirSuffix = string.Equals(expectedDir, "Any", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $" · 校验 {expectedDir}";
        LblFooterSummary.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{SelectedBackend.ToUpperInvariant()} · Node {(int)(SpnNodeId.Value ?? 1m)} · {HandConstants.FormatBaudPair(baud.Arb, baud.Data)} · {1000.0 / Math.Max(1, div):F0} Hz{dirSuffix}");
    }

    private void OnRefreshAdaptersClick(object? sender, RoutedEventArgs e)
    {
        _ = RefreshAdaptersAsync();
    }

    private async Task RefreshAdaptersAsync()
    {
        if (_controller is null || _isRefreshingAdapters)
            return;

        _isRefreshingAdapters = true;
        BtnRefreshAdapters.IsEnabled = false;
        LblAdapterStatus.Text = "正在枚举 CAN-FD 适配器...";
        LblAdapterStatus.Foreground = SolidColorBrush.Parse("#64748B");

        try
        {
            string backend = SelectedBackend;
            var allAdapters = await Task.Run(() => _controller.EnumerateAdapters());
            var filtered = allAdapters
                .Where(a => string.Equals(a.Backend, backend, StringComparison.OrdinalIgnoreCase))
                .ToList();

            Dispatcher.UIThread.Post(() =>
            {
                if (backend == "gsusb")
                {
                    var items = filtered.Select(a => new ChoiceItem<AdapterInfo>(a.Label(), a)).ToList();
                    CmbAdapters.ItemsSource = items;

                    if (items.Count > 0)
                    {
                        string prevSerial = ExtractSerial(TxtSerial.Text);
                        int chosenIdx = 0;
                        bool matchedPrev = false;
                        for (int i = 0; i < items.Count; i++)
                        {
                            if (!string.IsNullOrEmpty(prevSerial) &&
                                string.Equals(items[i].Value.Identifier, prevSerial, StringComparison.OrdinalIgnoreCase))
                            {
                                chosenIdx = i;
                                matchedPrev = true;
                                break;
                            }
                        }
                        if (!matchedPrev)
                        {
                            int freeIdx = items.FindIndex(x => !x.Value.Busy);
                            if (freeIdx >= 0)
                                chosenIdx = freeIdx;
                        }

                        CmbAdapters.SelectedIndex = chosenIdx;
                        TxtSerial.Text = items[chosenIdx].Value.Identifier;

                        int busyCount = filtered.Count(a => a.Busy);
                        if (busyCount == filtered.Count)
                        {
                            LblAdapterStatus.Text = $"发现 {filtered.Count} 个 USB 适配器，但均被其他程序占用。";
                            LblAdapterStatus.Foreground = SolidColorBrush.Parse("#D97706");
                        }
                        else
                        {
                            LblAdapterStatus.Text = $"已检测到 {filtered.Count} 个 USB CAN-FD 适配器（空闲 {filtered.Count - busyCount} 个）。";
                            LblAdapterStatus.Foreground = SolidColorBrush.Parse("#059669");
                        }
                    }
                    else
                    {
                        LblAdapterStatus.Text = _controller.SdkAvailable
                            ? "未检测到 USB CAN-FD 适配器，请检查 USB 连接或手动填写序列号。"
                            : "本地 rphand_c SDK 未就绪，仅 DryRun 仿真可用。";
                        LblAdapterStatus.Foreground = SolidColorBrush.Parse("#DC2626");
                    }
                }
                else if (backend == "socketcan")
                {
                    if (filtered.Count > 0 && string.IsNullOrWhiteSpace(TxtInterface.Text))
                        TxtInterface.Text = filtered[0].Identifier;
                    LblAdapterStatus.Text = filtered.Count > 0
                        ? $"已检测到 {filtered.Count} 个 SocketCAN 接口（默认 {filtered[0].Identifier}）。"
                        : "请填写已配置为 CAN-FD 1M/5M 的 SocketCAN 接口名（如 can0）。";
                    LblAdapterStatus.Foreground = SolidColorBrush.Parse(filtered.Count > 0 ? "#059669" : "#64748B");
                }
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                LblAdapterStatus.Text = $"适配器枚举异常: {ex.Message}";
                LblAdapterStatus.Foreground = SolidColorBrush.Parse("#DC2626");
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                _isRefreshingAdapters = false;
                BtnRefreshAdapters.IsEnabled = true;
            });
        }
    }

    private void OnAdapterSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (CmbAdapters.SelectedItem is ChoiceItem<AdapterInfo> item)
            TxtSerial.Text = item.Value.Identifier;
    }

    private async void OnScanNodesClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || _isScanningNodes)
            return;

        _isScanningNodes = true;
        BtnScanNodes.IsEnabled = false;
        LstScannedNodes.ItemsSource = Array.Empty<ScannedNodeDisplay>();
        LblNodeScanStatus.Text = "正在扫描总线节点 (Node 1~16，自动波特率探测)...";
        LblNodeScanStatus.Foreground = SolidColorBrush.Parse("#1D4ED8");

        var cfg = BuildCurrentConfig();
        try
        {
            var nodes = await Task.Run(() => _controller.ScanBusNodes(cfg, startId: 1, endId: 16, timeoutMs: 60, autoBaudrate: true));
            Dispatcher.UIThread.Post(() =>
            {
                var display = nodes.Select(n => new ScannedNodeDisplay(n)).ToList();
                LstScannedNodes.ItemsSource = display;
                if (display.Count > 0)
                {
                    LblNodeScanStatus.Text = $"扫描完成：发现 {display.Count} 个在线节点，点击条目可自动填充配置。";
                    LblNodeScanStatus.Foreground = SolidColorBrush.Parse("#059669");
                }
                else
                {
                    LblNodeScanStatus.Text = "未发现响应节点，请检查 24V 供电、终端电阻及 CAN-FD 线束。";
                    LblNodeScanStatus.Foreground = SolidColorBrush.Parse("#D97706");
                }
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                LblNodeScanStatus.Text = $"节点扫描失败: {ex.Message}";
                LblNodeScanStatus.Foreground = SolidColorBrush.Parse("#DC2626");
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                _isScanningNodes = false;
                BtnScanNodes.IsEnabled = true;
            });
        }
    }

    private void OnScannedNodeSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (LstScannedNodes.SelectedItem is ScannedNodeDisplay display)
            ApplyScannedNode(display.Node);
    }

    private void OnScannedNodeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (LstScannedNodes.SelectedItem is ScannedNodeDisplay display)
            ApplyScannedNode(display.Node);
    }

    private void OnConfigFieldChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (!_initializing)
            UpdateFooterSummary();
    }

    private void OnConfigComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initializing)
            UpdateFooterSummary();
    }

    private void ApplyScannedNode(ScannedNodeInfo node)
    {
        SpnNodeId.Value = Math.Clamp(node.NodeId, 1, 127);

        int baudIdx = Array.FindIndex(BaudPresets, b => b.Value == (node.Bitrate, node.DataBitrate));
        if (baudIdx >= 0)
            CmbBaudPreset.SelectedIndex = baudIdx;

        if (SelectedBackend == "dryrun" && node.Direction is "Right" or "Left")
            SelectChoice(CmbDryRunSide, node.Direction, fallbackIndex: 0);

        LblNodeScanStatus.Text =
            $"已套用节点配置：Node {node.NodeId} ({node.Direction}, FW {node.Firmware}, {HandConstants.FormatBaudPair(node.Bitrate, node.DataBitrate)})";
        LblNodeScanStatus.Foreground = SolidColorBrush.Parse("#059669");
        UpdateFooterSummary();
    }

    private static string ExtractSerial(string? text)
    {
        string raw = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
            return string.Empty;
        var m = Regex.Match(raw, @"SN:\s*([0-9A-Fa-f]+)");
        return m.Success ? m.Groups[1].Value.Trim() : raw;
    }

    private ConnectionConfig BuildCurrentConfig()
    {
        string backend = SelectedBackend;
        string model = (CmbHandModel.SelectedItem as ChoiceItem<string>)?.Value ?? "DH116S";
        string dryDir = (CmbDryRunSide.SelectedItem as ChoiceItem<string>)?.Value ?? "Right";
        var baud = (CmbBaudPreset.SelectedItem as ChoiceItem<(int Arb, int Data)>)?.Value ?? (1_000_000, 5_000_000);
        string spPreset = CmbSamplePoint.SelectedItem as string ?? SamplePointPresets[0];
        int divider = (CmbFeedbackRate.SelectedItem as ChoiceItem<int>)?.Value ?? 20;
        int nodeId = Math.Clamp((int)(SpnNodeId.Value ?? 1m), 1, 127);

        // Validate sample point parsing
        _ = HandConstants.ParseSamplePointPreset(spPreset);

        string iface = string.IsNullOrWhiteSpace(TxtInterface.Text) ? "can0" : TxtInterface.Text.Trim();
        string serial = ExtractSerial(TxtSerial.Text);
        string expectedDir = (CmbExpectedDirection.SelectedItem as ChoiceItem<string>)?.Value ?? "Any";
        bool enforceIdentity = !string.Equals(expectedDir, "Any", StringComparison.OrdinalIgnoreCase);

        return new ConnectionConfig
        {
            Backend = backend,
            HandModel = model,
            Interface = iface,
            Serial = serial,
            Channel = 0,
            NodeId = nodeId,
            Bitrate = baud.Arb,
            DataBitrate = baud.Data,
            SamplePointPreset = spPreset,
            FeedbackDivider = divider,
            DryRunDirection = dryDir,
            ExpectedDirection = expectedDir,
            EnforceIdentityCheck = enforceIdentity,
        };
    }

    private void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        var cfg = BuildCurrentConfig();
        ResultConfig = cfg;
        if (_settings is not null)
        {
            _settings.ApplyFrom(cfg);
            _settings.Save();
        }
        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        ResultConfig = null;
        Close(false);
    }
}
