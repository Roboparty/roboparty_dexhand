using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;

namespace RpHand.Studio.Views.Dialogs;

public partial class BusHealthDialog : Window
{
    private sealed record ChoiceItem<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private sealed record ProbeSummary(
        int ProbeCount,
        int SdoOk,
        int SdoErrors,
        List<double> RttSamplesMs,
        Dictionary<uint, int> AbortCodes,
        bool Cancelled);

    private readonly HandController? _controller;
    private readonly object _sampleLock = new();

    private readonly DispatcherTimer _runTimer;
    private readonly DispatcherTimer _idleTimer;

    private CancellationTokenSource? _probeCts;
    private bool _running;
    private bool _samplesSubscribed;
    private bool _windowDone;
    private bool _probeDone;
    private bool _finalized;

    private double _windowTargetS = 5.0;
    private double _windowT0;
    private double _windowElapsedS;
    private int _probeDoneCount;
    private int _probeTotalCount = 100;
    private ProbeSummary? _probeSummary;
    private SdoProbeTarget _activeTarget = BusHealthAnalyzer.SdoProbeTargets[0];

    private List<double> _frameTimestampsS = [];
    private BusHealthCounters _baselineCounters = new();
    private int _observedLinkLosses;
    private bool _prevSnapLinkLost;
    private int[] _latestFaultCodes = new int[HandConstants.NumAxes];
    private BusHealthReport? _lastReport;

    public BusHealthReport? LastReport => _lastReport;
    public bool IsRunning => _running;

    public BusHealthDialog()
    {
        InitializeComponent();
        _runTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _runTimer.Tick += OnRunTimerTick;
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _idleTimer.Tick += OnIdleTimerTick;

        PopulateConfigCombos();
        SetVerdictBanner("IDLE", "IDLE — 待机：点击「开始一键体检」执行只读 SDO 往返延迟与反馈流质量验收");
        BtnStartDiag.IsEnabled = false;
    }

    public BusHealthDialog(HandController controller)
    {
        _controller = controller;
        InitializeComponent();

        _runTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _runTimer.Tick += OnRunTimerTick;
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _idleTimer.Tick += OnIdleTimerTick;

        PopulateConfigCombos();
        RefreshLiveEnvironment();
        SetVerdictBanner("IDLE", "IDLE — 待机：点击「开始一键体检」执行只读 SDO 往返延迟与反馈流质量验收");
        _idleTimer.Start();
    }

    private void PopulateConfigCombos()
    {
        var countItems = BusHealthAnalyzer.ProbeCountOptions
            .Select(c => new ChoiceItem<int>($"{c} 次", c))
            .ToList();
        CmbProbeCount.ItemsSource = countItems;
        int defCountIdx = countItems.FindIndex(x => x.Value == 100);
        CmbProbeCount.SelectedIndex = defCountIdx >= 0 ? defCountIdx : 0;

        var winItems = BusHealthAnalyzer.WindowSecondsOptions
            .Select(s => new ChoiceItem<double>($"{s} s", s))
            .ToList();
        CmbCaptureWindow.ItemsSource = winItems;
        int defWinIdx = winItems.FindIndex(x => Math.Abs(x.Value - 5.0) < 0.01);
        CmbCaptureWindow.SelectedIndex = defWinIdx >= 0 ? defWinIdx : 0;

        var targetItems = BusHealthAnalyzer.SdoProbeTargets
            .Select(t => new ChoiceItem<SdoProbeTarget>(t.Label, t))
            .ToList();
        CmbSdoTarget.ItemsSource = targetItems;
        CmbSdoTarget.SelectedIndex = 0;
    }

    private void OnIdleTimerTick(object? sender, EventArgs e)
    {
        RefreshLiveEnvironment();
    }

    private void RefreshLiveEnvironment()
    {
        if (_controller is null)
            return;

        var id = _controller.Identity;
        var cfg = _controller.Config;
        double expHz = _controller.ExpectedFeedbackHz;
        int effDiv = _controller.EffectiveFeedbackDivider;
        int? sdoRaw = _controller.SdoPeriodRaw;
        string baud = HandConstants.FormatBaudPair(cfg.Bitrate, cfg.DataBitrate);
        string rawNote = sdoRaw.HasValue ? $", 0x201D:14={sdoRaw.Value}" : string.Empty;

        LblEnvPrimary.Text =
            $"{id.HandModel} {id.Direction} | Node {id.NodeId} | FW {id.FirmwareVersion} | SN {id.SerialNumber} | " +
            $"{baud} | 预期反馈频率 {expHz:F0} Hz (div={effDiv}{rawNote})";

        if (_controller.IsConnected)
        {
            if (_controller.IsDryRun)
            {
                LblConnBadge.Text = "● DryRun 仿真在线";
                LblConnBadge.Foreground = SolidColorBrush.Parse("#2563EB");
            }
            else
            {
                LblConnBadge.Text = $"● CAN-FD 真机在线 ({id.ChannelLabel})";
                LblConnBadge.Foreground = SolidColorBrush.Parse("#059669");
            }
        }
        else
        {
            LblConnBadge.Text = "● 未连接设备";
            LblConnBadge.Foreground = SolidColorBrush.Parse("#DC2626");
        }

        BtnStartDiag.IsEnabled = _controller.IsConnected && !_running;

        if (!_running && _lastReport is null)
        {
            var counters = _controller.BusHealthCounters;
            var faults = BusHealthAnalyzer.NormalizeFaultCodes(_controller.LastSnapshot.FaultCodes);
            ValErrSdo.Text = $"-- / {counters.SdoErrors}";
            ValErrTx.Text = counters.TxErrors.ToString(CultureInfo.InvariantCulture);
            ValErrLinkLoss.Text = $"-- / {counters.LinkLossCount}";
            ValErrRxTotal.Text = $"{counters.RxFrames} / {counters.RxBatches}";
            SetFaultLabel(faults);
        }
    }

    private void SetVerdictBanner(string verdict, string headline, IReadOnlyList<string>? reasons = null)
    {
        var (bg, border) = verdict switch
        {
            "PASS" => ("#059669", "#047857"),
            "WARN" => ("#D97706", "#B45309"),
            "FAIL" => ("#DC2626", "#991B1B"),
            "RUNNING" => ("#1D4ED8", "#1E40AF"),
            _ => ("#475569", "#334155"),
        };

        BdgVerdict.Background = SolidColorBrush.Parse(bg);
        BdgVerdict.BorderBrush = SolidColorBrush.Parse(border);
        LblVerdictMain.Text = headline;

        PnlVerdictReasons.Children.Clear();
        if (reasons is { Count: > 0 })
        {
            foreach (string reason in reasons)
            {
                PnlVerdictReasons.Children.Add(new TextBlock
                {
                    Text = $"• {reason}",
                    FontSize = 11.5,
                    Foreground = Brushes.White,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
        }
    }

    private void SetFaultLabel(IReadOnlyList<(int AxisId, int Code)> faults)
    {
        if (faults.Count == 0)
        {
            ValErrFaults.Text = "无报警";
            ValErrFaults.Foreground = SolidColorBrush.Parse("#059669");
            ValErrFaults.FontWeight = FontWeight.SemiBold;
        }
        else
        {
            ValErrFaults.Text = string.Join("; ", faults.Select(f => BusHealthAnalyzer.FormatFaultItem(f.AxisId, f.Code)));
            ValErrFaults.Foreground = SolidColorBrush.Parse("#DC2626");
            ValErrFaults.FontWeight = FontWeight.Bold;
        }
    }

    private void SetControlsRunning(bool running)
    {
        _running = running;
        BtnStartDiag.IsEnabled = !running && (_controller?.IsConnected == true);
        BtnStopDiag.IsEnabled = running;
        CmbProbeCount.IsEnabled = !running;
        CmbCaptureWindow.IsEnabled = !running;
        CmbSdoTarget.IsEnabled = !running;
        BtnResetCounters.IsEnabled = !running;

        bool hasReport = !running && _lastReport is not null;
        BtnCopyMd.IsEnabled = hasReport;
        BtnExportMd.IsEnabled = hasReport;
        BtnExportCsv.IsEnabled = hasReport;
        BtnExportJson.IsEnabled = hasReport;
    }

    private void OnStartDiagnosticsClick(object? sender, RoutedEventArgs e)
    {
        StartDiagnostics();
    }

    public void StartDiagnostics()
    {
        if (_running || _controller is null || !_controller.IsConnected)
            return;

        int probeCount = (CmbProbeCount.SelectedItem as ChoiceItem<int>)?.Value ?? 100;
        double windowS = (CmbCaptureWindow.SelectedItem as ChoiceItem<double>)?.Value ?? 5.0;
        _activeTarget = (CmbSdoTarget.SelectedItem as ChoiceItem<SdoProbeTarget>)?.Value ?? BusHealthAnalyzer.SdoProbeTargets[0];

        _windowTargetS = windowS;
        _windowT0 = HandController.GetMonotonicSeconds();
        _windowElapsedS = 0.0;
        _windowDone = false;
        _probeDone = false;
        _finalized = false;
        _probeDoneCount = 0;
        _probeTotalCount = Math.Max(1, probeCount);
        _probeSummary = null;

        lock (_sampleLock)
        {
            _frameTimestampsS = [];
            _observedLinkLosses = 0;
            var snap0 = _controller.LastSnapshot;
            _prevSnapLinkLost = snap0.LinkLost;
            _latestFaultCodes = (int[])snap0.FaultCodes.Clone();
        }
        _baselineCounters = _controller.BusHealthCounters;

        SetControlsRunning(true);
        PrgDiag.Value = 0;
        LblPhaseStatus.Text = $"探测中：SDO 0/{probeCount} | 反馈窗口 0.0/{windowS:F0}s";
        SetVerdictBanner(
            "RUNNING",
            $"RUNNING — 体检进行中：SDO {_activeTarget.Label} (0/{probeCount}) | 反馈采样 (0.0/{windowS:F0}s)");

        TxtReportPreview.Text =
            $"[{DateTime.Now:HH:mm:ss}] 启动只读总线健康体检...\n" +
            $"  • SDO 压测目标 : {_activeTarget.Label} × {probeCount} 次 (2 ms pacing)\n" +
            $"  • 反馈采样窗口 : {windowS:F1} s (预期 {_controller.ExpectedFeedbackHz:F1} Hz)\n" +
            "  • 安全保障     : 只读诊断，不上使能、不触发任何运动。\n";

        SubscribeSamples();

        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = new CancellationTokenSource();
        var ct = _probeCts.Token;
        var target = _activeTarget;

        _ = Task.Run(() => RunSdoProbeLoop(target, probeCount, ct));
        _runTimer.Start();
    }

    private void OnStopDiagnosticsClick(object? sender, RoutedEventArgs e)
    {
        StopDiagnostics();
    }

    public void StopDiagnostics()
    {
        if (!_running)
            return;

        _runTimer.Stop();
        UnsubscribeSamples();
        _windowElapsedS = Math.Max(0.0, HandController.GetMonotonicSeconds() - _windowT0);
        _windowDone = true;
        BtnStopDiag.IsEnabled = false;
        LblPhaseStatus.Text = "正在停止，等待当前 SDO 探测返回...";

        if (!_probeDone)
        {
            _probeCts?.Cancel();
            return;
        }

        FinalizeReport(cancelled: true);
    }

    private void SubscribeSamples()
    {
        if (_controller is null || _samplesSubscribed)
            return;
        _controller.SamplesAcquired += OnSamplesAcquired;
        _samplesSubscribed = true;
    }

    private void UnsubscribeSamples()
    {
        if (_controller is null || !_samplesSubscribed)
            return;
        _controller.SamplesAcquired -= OnSamplesAcquired;
        _samplesSubscribed = false;
    }

    private void OnSamplesAcquired(object? sender, IReadOnlyList<HandSnapshot> batch)
    {
        if (!_running || _windowDone)
            return;

        lock (_sampleLock)
        {
            if (!_running || _windowDone)
                return;

            for (int i = 0; i < batch.Count; i++)
            {
                var snap = batch[i];
                if (snap.LinkLost && !_prevSnapLinkLost)
                    _observedLinkLosses++;
                _prevSnapLinkLost = snap.LinkLost;

                if (snap.FaultCodes.Length == HandConstants.NumAxes)
                    Array.Copy(snap.FaultCodes, _latestFaultCodes, HandConstants.NumAxes);

                if (snap.FeedbackValid && !snap.LinkLost)
                {
                    double ts = snap.Timestamp > 0.0 ? snap.Timestamp : HandController.GetMonotonicSeconds();
                    _frameTimestampsS.Add(ts);
                }
            }
        }
    }

    private void RunSdoProbeLoop(SdoProbeTarget target, int count, CancellationToken ct)
    {
        var rttSamples = new List<double>(count);
        var abortCodes = new Dictionary<uint, int>();
        int sdoOk = 0;
        int sdoErrors = 0;
        int executed = 0;

        for (int i = 0; i < count; i++)
        {
            if (ct.IsCancellationRequested)
                break;

            double t0 = HandController.GetMonotonicSeconds();
            bool ok;
            double rttMs;
            uint abortCode;
            try
            {
                var res = _controller!.ProbeSdoLatencyOnce(target.Index, target.SubIndex, timeoutMs: 200);
                ok = res.Ok;
                rttMs = res.RttMs;
                abortCode = res.AbortCode;
            }
            catch
            {
                ok = false;
                rttMs = (HandController.GetMonotonicSeconds() - t0) * 1000.0;
                abortCode = 0x08000000;
            }

            executed++;
            if (ok)
            {
                sdoOk++;
                rttSamples.Add(Math.Max(0.0, rttMs));
            }
            else
            {
                sdoErrors++;
                uint code = abortCode != 0 ? abortCode : 0x05040000;
                abortCodes[code] = abortCodes.TryGetValue(code, out int cur) ? cur + 1 : 1;
            }

            int doneSnapshot = executed;
            Dispatcher.UIThread.Post(() =>
            {
                _probeDoneCount = doneSnapshot;
                if (_running)
                    UpdateProgressUi();
            });

            if (i + 1 < count)
            {
                if (ct.WaitHandle.WaitOne(2))
                    break;
            }
        }

        var summary = new ProbeSummary(
            ProbeCount: executed,
            SdoOk: sdoOk,
            SdoErrors: sdoErrors,
            RttSamplesMs: rttSamples,
            AbortCodes: abortCodes,
            Cancelled: ct.IsCancellationRequested);

        Dispatcher.UIThread.Post(() => OnProbeCompleted(summary));
    }

    private void OnProbeCompleted(ProbeSummary summary)
    {
        _probeSummary = summary;
        _probeDone = true;
        _probeDoneCount = summary.ProbeCount;

        if (!_running)
            return;

        if (_windowDone || summary.Cancelled)
        {
            _runTimer.Stop();
            UnsubscribeSamples();
            if (!_windowDone)
            {
                _windowElapsedS = Math.Max(0.0, HandController.GetMonotonicSeconds() - _windowT0);
                _windowDone = true;
            }
            FinalizeReport(cancelled: summary.Cancelled);
        }
        else
        {
            UpdateProgressUi();
        }
    }

    private void OnRunTimerTick(object? sender, EventArgs e)
    {
        if (!_running)
        {
            _runTimer.Stop();
            return;
        }

        double elapsed = Math.Max(0.0, HandController.GetMonotonicSeconds() - _windowT0);
        if (!_windowDone && elapsed >= _windowTargetS)
        {
            _windowElapsedS = elapsed;
            _windowDone = true;
            UnsubscribeSamples();
        }

        UpdateProgressUi();

        if (_windowDone && _probeDone)
        {
            _runTimer.Stop();
            FinalizeReport(cancelled: false);
        }
    }

    private void UpdateProgressUi()
    {
        if (_controller is null)
            return;

        double elapsed = _windowDone
            ? _windowElapsedS
            : Math.Max(0.0, HandController.GetMonotonicSeconds() - _windowT0);

        double timeRatio = Math.Min(1.0, elapsed / Math.Max(0.1, _windowTargetS));
        double probeRatio = Math.Min(1.0, _probeDoneCount / (double)Math.Max(1, _probeTotalCount));
        int pct = Math.Clamp((int)Math.Round((timeRatio * 0.5 + probeRatio * 0.5) * 100.0), 0, 100);
        PrgDiag.Value = pct;

        int rxCount;
        lock (_sampleLock)
            rxCount = _frameTimestampsS.Count;

        double expHz = _controller.ExpectedFeedbackHz;
        double liveHz = elapsed > 0.1 ? rxCount / elapsed : 0.0;

        ValFbHz.Text = $"{expHz:F1} / {liveHz:F1} Hz";
        ValFbFrames.Text = $"{rxCount} / {(int)Math.Round(expHz * _windowTargetS)}";
        ValSdoOkErr.Text = $"{_probeDoneCount} / {_probeTotalCount} (进行中)";

        string phase = $"体检进行中 ({pct}%) | SDO {_probeDoneCount}/{_probeTotalCount} | 反馈帧 {rxCount} ({Math.Min(elapsed, _windowTargetS):F1}/{_windowTargetS:F0}s)";
        LblPhaseStatus.Text = phase;
        SetVerdictBanner("RUNNING", $"RUNNING — {phase}");
    }

    private void FinalizeReport(bool cancelled)
    {
        if (_finalized || _controller is null)
            return;
        _finalized = true;

        var probe = _probeSummary ?? new ProbeSummary(0, 0, 0, [], [], cancelled);
        var counters = _controller.BusHealthCounters;

        List<double> timestampsCopy;
        int obsLinkLoss;
        int[] latestFaults;
        lock (_sampleLock)
        {
            timestampsCopy = [.. _frameTimestampsS];
            obsLinkLoss = _observedLinkLosses;
            latestFaults = (int[])_latestFaultCodes.Clone();
        }

        int deltaLinkLoss = (int)Math.Max(0, counters.LinkLossCount - _baselineCounters.LinkLossCount);
        int linkLossEvents = Math.Max(deltaLinkLoss, obsLinkLoss);

        var snapFaults = _controller.LastSnapshot.FaultCodes;
        var normFaults = BusHealthAnalyzer.NormalizeFaultCodes(snapFaults.Length == HandConstants.NumAxes ? snapFaults : latestFaults);

        var id = _controller.Identity;
        var cfg = _controller.Config;
        var metadata = new BusHealthMetadata
        {
            TimestampIso = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            HostVersion = HandConstants.HostVersion,
            SdkVersion = HandConstants.SdkVersion,
            ProtocolVersion = HandConstants.ProtocolVersion,
            IsConnected = _controller.IsConnected,
            IsDryRun = _controller.IsDryRun,
            BackendLabel = id.BackendLabel,
            ChannelLabel = id.ChannelLabel,
            NodeId = id.NodeId,
            HandModel = id.HandModel,
            Direction = id.Direction,
            FirmwareVersion = id.FirmwareVersion,
            SerialNumber = id.SerialNumber,
            Bitrate = cfg.Bitrate,
            DataBitrate = cfg.DataBitrate,
            SamplePointPreset = cfg.SamplePointPreset,
            ExpectedFeedbackHz = _controller.ExpectedFeedbackHz,
            EffectiveFeedbackDivider = _controller.EffectiveFeedbackDivider,
            SdoPeriodRaw = _controller.SdoPeriodRaw,
            SdoTargetIndex = _activeTarget.Index,
            SdoTargetSubIndex = _activeTarget.SubIndex,
            SdoTargetLabel = _activeTarget.Label,
            ConfiguredProbeCount = _probeTotalCount,
            ConfiguredWindowS = _windowTargetS,
        };

        var report = BusHealthAnalyzer.ComputeBusHealthReport(
            rttSamplesMs: probe.RttSamplesMs,
            sdoOk: probe.SdoOk,
            sdoErrors: probe.SdoErrors,
            probeCount: probe.ProbeCount,
            abortCodes: probe.AbortCodes,
            frameTimestampsS: timestampsCopy,
            durationS: _windowElapsedS,
            expectedHz: _controller.ExpectedFeedbackHz,
            sessionSdoErrors: (int)counters.SdoErrors,
            sessionTxErrors: (int)counters.TxErrors,
            linkLossEvents: linkLossEvents,
            activeFaultCodes: normFaults,
            metadata: metadata);

        _lastReport = report;
        SetControlsRunning(false);
        if (!cancelled)
            PrgDiag.Value = 100;

        RenderReport(report, counters, cancelled);
    }

    private void RenderReport(BusHealthReport r, BusHealthCounters counters, bool cancelled)
    {
        string prefix = cancelled ? "【已手动停止 · 部分结果】" : string.Empty;
        string headline = r.Verdict switch
        {
            "PASS" => $"{prefix}PASS — 总线健康验收通过 (SDO P99 {r.P99Ms:F2} ms | 丢帧率 {r.DropRatePct:F2}%)",
            "WARN" => $"{prefix}WARN — 存在告警项 ({r.VerdictReasons.Count} 项需关注)",
            _ => $"{prefix}FAIL — 验收未通过 ({r.VerdictReasons.Count} 项异常)",
        };
        SetVerdictBanner(r.Verdict, headline, r.VerdictReasons);
        LblPhaseStatus.Text = cancelled ? "体检已手动中止（已生成部分报告）" : $"体检完成 — 结论: {r.Verdict}";

        // Card 1: SDO RTT
        double errPct = r.ProbeCount > 0 ? r.SdoErrors / (double)r.ProbeCount * 100.0 : 0.0;
        ValSdoOkErr.Text = $"{r.SdoOk} / {r.ProbeCount} / {r.SdoErrors} ({errPct:F1}%)";
        ValSdoMinMean.Text = $"{r.MinMs:F2} / {r.MeanMs:F2}";
        ValSdoP50.Text = $"{r.P50Ms:F2}";
        ValSdoP95.Text = $"{r.P95Ms:F2}";
        ValSdoP99.Text = $"{r.P99Ms:F2}";
        ValSdoMax.Text = $"{r.MaxMs:F2}";
        ValSdoP99.Foreground = SolidColorBrush.Parse(
            r.P99Ms >= 40.0 ? "#DC2626" : (r.P99Ms >= 15.0 ? "#D97706" : "#059669"));

        if (r.AbortCodes.Count > 0)
        {
            ValSdoAborts.Text = string.Join("; ",
                r.AbortCodes.OrderBy(kv => kv.Key).Select(kv => $"0x{kv.Key:X8}×{kv.Value}"));
            ValSdoAborts.Foreground = SolidColorBrush.Parse("#DC2626");
        }
        else
        {
            ValSdoAborts.Text = "无";
            ValSdoAborts.Foreground = SolidColorBrush.Parse("#059669");
        }

        // Card 2: Feedback Stream
        ValFbHz.Text = $"{r.ExpectedHz:F1} / {r.MeasuredHz:F2} Hz";
        ValFbFrames.Text = $"{r.FramesReceived} / {r.ExpectedFrames}";
        ValFbDrop.Text = $"{r.DroppedFrames} ({r.DropRatePct:F2}%)";
        ValFbDrop.Foreground = SolidColorBrush.Parse(
            (r.FramesReceived == 0 || r.DropRatePct >= 5.0) ? "#DC2626" :
            (r.DropRatePct >= 1.0 ? "#D97706" : "#059669"));
        ValFbIvP50.Text = $"{r.IntervalMeanMs:F2} / {r.IntervalP50Ms:F2}";
        ValFbIvP95P99.Text = $"{r.IntervalP95Ms:F2} / {r.IntervalP99Ms:F2}";
        ValFbJitter.Text = $"{r.JitterStdMs:F2}";
        ValFbStale.Text = r.StaleGaps.ToString(CultureInfo.InvariantCulture);
        ValFbStale.Foreground = SolidColorBrush.Parse(r.StaleGaps > 0 ? "#D97706" : "#059669");

        // Card 3: Bus & Axis Errors
        ValErrTx.Text = r.SessionTxErrors.ToString(CultureInfo.InvariantCulture);
        ValErrSdo.Text = $"{r.SdoErrors} / {r.SessionSdoErrors}";
        ValErrLinkLoss.Text = $"{r.LinkLossEvents} / {counters.LinkLossCount}";
        ValErrLinkLoss.Foreground = SolidColorBrush.Parse(r.LinkLossEvents > 0 ? "#DC2626" : "#059669");
        ValErrRxTotal.Text = $"{counters.RxFrames} / {counters.RxBatches}";
        SetFaultLabel(r.ActiveFaultCodes);

        // Markdown Preview
        TxtReportPreview.Text = BusHealthAnalyzer.FormatBusHealthMarkdown(r);
    }

    private void OnResetCountersClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || _running)
            return;
        _controller.ResetBusHealthCounters();
        RefreshLiveEnvironment();
        LblExportHint.Text = $"[{DateTime.Now:HH:mm:ss}] 已重置本会话总线错误与收包累计计数。";
    }

    private string DefaultExportStem()
    {
        var r = _lastReport;
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string model = (r?.HandModel ?? "DH116S").Replace(' ', '_');
        string side = (r?.Direction ?? "Hand").Replace(' ', '_');
        string verdict = r?.Verdict ?? "REPORT";
        return $"bus_health_{model}_{side}_{verdict}_{stamp}";
    }

    private async void OnCopyMarkdownClick(object? sender, RoutedEventArgs e)
    {
        if (_lastReport is null)
            return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(BusHealthAnalyzer.FormatBusHealthMarkdown(_lastReport));
            LblExportHint.Text = "已复制 Markdown 验收报告到剪贴板。";
        }
    }

    private async void OnExportMarkdownClick(object? sender, RoutedEventArgs e)
    {
        if (_lastReport is null)
            return;
        var path = await PickSavePathAsync("导出总线健康验收报告 (.md)", $"{DefaultExportStem()}.md", "md", "Markdown Report (*.md)", ["*.md"]);
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            await File.WriteAllTextAsync(path, BusHealthAnalyzer.FormatBusHealthMarkdown(_lastReport), new UTF8Encoding(false));
            LblExportHint.Text = $"Markdown 报告已导出：{path}";
        }
        catch (Exception ex)
        {
            LblExportHint.Text = $"导出 .md 失败：{ex.Message}";
        }
    }

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (_lastReport is null)
            return;
        var path = await PickSavePathAsync("导出原始诊断数据 (.csv)", $"{DefaultExportStem()}.csv", "csv", "CSV Raw Samples (*.csv)", ["*.csv"]);
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            var report = _lastReport;
            await Task.Run(() => BusHealthAnalyzer.ExportBusHealthCsv(report, path));
            LblExportHint.Text = $"CSV 原始采样数据已导出：{path}";
        }
        catch (Exception ex)
        {
            LblExportHint.Text = $"导出 .csv 失败：{ex.Message}";
        }
    }

    private async void OnExportJsonClick(object? sender, RoutedEventArgs e)
    {
        if (_lastReport is null)
            return;
        var path = await PickSavePathAsync("导出结构化诊断报告 (.json)", $"{DefaultExportStem()}.json", "json", "JSON Diagnostic Report (*.json)", ["*.json"]);
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            var report = _lastReport;
            await Task.Run(() => BusHealthAnalyzer.ExportBusHealthJson(report, path));
            LblExportHint.Text = $"JSON 诊断报告已导出：{path}";
        }
        catch (Exception ex)
        {
            LblExportHint.Text = $"导出 .json 失败：{ex.Message}";
        }
    }

    private async Task<string?> PickSavePathAsync(
        string title,
        string suggestedFileName,
        string defaultExt,
        string filterName,
        IReadOnlyList<string> patterns)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
            return null;

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = defaultExt,
            FileTypeChoices =
            [
                new FilePickerFileType(filterName) { Patterns = patterns },
                FilePickerFileTypes.All,
            ],
        });

        return file?.TryGetLocalPath() ?? file?.Path.LocalPath;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _running = false;
        _runTimer.Stop();
        _idleTimer.Stop();
        UnsubscribeSamples();
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = null;
        base.OnClosed(e);
    }
}
