using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using RpHand.Core.Constants;

namespace RpHand.Core.Services;

public sealed record SdoProbeTarget(ushort Index, byte SubIndex, string Label);

public sealed class BusHealthMetadata
{
    public string? TimestampIso { get; set; }
    public string HostVersion { get; set; } = HandConstants.HostVersion;
    public string SdkVersion { get; set; } = HandConstants.SdkVersion;
    public string ProtocolVersion { get; set; } = HandConstants.ProtocolVersion;
    public bool IsConnected { get; set; } = true;
    public bool IsDryRun { get; set; }
    public string BackendLabel { get; set; } = "--";
    public string ChannelLabel { get; set; } = "--";
    public int NodeId { get; set; } = 1;
    public string HandModel { get; set; } = "DH116S";
    public string Direction { get; set; } = "Right";
    public string FirmwareVersion { get; set; } = "--";
    public string SerialNumber { get; set; } = "--";
    public int Bitrate { get; set; } = 1_000_000;
    public int DataBitrate { get; set; } = 5_000_000;
    public string SamplePointPreset { get; set; } = string.Empty;
    public double? ExpectedFeedbackHz { get; set; }
    public int EffectiveFeedbackDivider { get; set; } = 1;
    public int? SdoPeriodRaw { get; set; }
    public ushort SdoTargetIndex { get; set; } = 0x200E;
    public byte SdoTargetSubIndex { get; set; } = 0x01;
    public string SdoTargetLabel { get; set; } = BusHealthAnalyzer.SdoProbeTargets[0].Label;
    public int? ConfiguredProbeCount { get; set; }
    public double? ConfiguredWindowS { get; set; }
}

public sealed class BusHealthReport
{
    // Environment metadata
    public string TimestampIso { get; set; } = string.Empty;
    public string HostVersion { get; set; } = HandConstants.HostVersion;
    public string SdkVersion { get; set; } = HandConstants.SdkVersion;
    public string ProtocolVersion { get; set; } = HandConstants.ProtocolVersion;
    public bool IsConnected { get; set; }
    public bool IsDryRun { get; set; }
    public string BackendLabel { get; set; } = "--";
    public string ChannelLabel { get; set; } = "--";
    public int NodeId { get; set; } = 1;
    public string HandModel { get; set; } = "DH116S";
    public string Direction { get; set; } = "Right";
    public string FirmwareVersion { get; set; } = "--";
    public string SerialNumber { get; set; } = "--";
    public int Bitrate { get; set; } = 1_000_000;
    public int DataBitrate { get; set; } = 5_000_000;
    public string SamplePointPreset { get; set; } = string.Empty;
    public double ExpectedFeedbackHz { get; set; } = 50.0;
    public int EffectiveFeedbackDivider { get; set; } = 1;
    public int? SdoPeriodRaw { get; set; }
    public ushort SdoTargetIndex { get; set; } = 0x200E;
    public byte SdoTargetSubIndex { get; set; } = 0x01;
    public string SdoTargetLabel { get; set; } = BusHealthAnalyzer.SdoProbeTargets[0].Label;
    public int ConfiguredProbeCount { get; set; } = 100;
    public double ConfiguredWindowS { get; set; } = 5.0;

    // SDO latency metrics
    public int ProbeCount { get; set; }
    public int SdoOk { get; set; }
    public int SdoErrors { get; set; }
    public Dictionary<uint, int> AbortCodes { get; set; } = new();
    public List<double> RttSamplesMs { get; set; } = [];
    public double MinMs { get; set; }
    public double MeanMs { get; set; }
    public double P50Ms { get; set; }
    public double P95Ms { get; set; }
    public double P99Ms { get; set; }
    public double MaxMs { get; set; }

    // Feedback stream metrics
    public double DurationS { get; set; }
    public double ExpectedHz { get; set; } = 50.0;
    public double MeasuredHz { get; set; }
    public int FramesReceived { get; set; }
    public int ExpectedFrames { get; set; }
    public int DroppedFrames { get; set; }
    public int GapMissedFrames { get; set; }
    public double DropRatePct { get; set; }
    public List<double> IntervalSamplesMs { get; set; } = [];
    public double IntervalMinMs { get; set; }
    public double IntervalMeanMs { get; set; }
    public double IntervalP50Ms { get; set; }
    public double IntervalP95Ms { get; set; }
    public double IntervalP99Ms { get; set; }
    public double IntervalMaxMs { get; set; }
    public double JitterStdMs { get; set; }
    public int StaleGaps { get; set; }

    // Error / fault metrics
    public int SessionSdoErrors { get; set; }
    public int SessionTxErrors { get; set; }
    public int LinkLossEvents { get; set; }
    public List<(int AxisId, int Code)> ActiveFaultCodes { get; set; } = [];

    // Acceptance verdict
    public string Verdict { get; set; } = "IDLE";
    public List<string> VerdictReasons { get; set; } = [];
}

public static class BusHealthAnalyzer
{
    public static readonly IReadOnlyList<SdoProbeTarget> SdoProbeTargets =
    [
        new SdoProbeTarget(0x200E, 0x01, "0x200E:01 固件版本 (只读)"),
        new SdoProbeTarget(0x201D, 0x14, "0x201D:14 反馈周期寄存器 (只读)"),
        new SdoProbeTarget(0x201D, 0x11, "0x201D:11 Node ID (只读)"),
    ];

    public static readonly IReadOnlyList<int> ProbeCountOptions = [50, 100, 200, 500];
    public static readonly IReadOnlyList<int> WindowSecondsOptions = [3, 5, 10, 30];

    /// <summary>
    /// Compute linear-interpolated percentile (NIST Type 7 / numpy default).
    /// </summary>
    public static double Percentile(IReadOnlyList<double> values, double pct)
    {
        if (values is null || values.Count == 0)
            return 0.0;

        double[] sorted = values.OrderBy(v => v).ToArray();
        int n = sorted.Length;
        if (n == 1)
            return sorted[0];

        double p = Math.Clamp(pct, 0.0, 100.0);
        double k = (p / 100.0) * (n - 1);
        int f = (int)Math.Floor(k);
        int c = (int)Math.Ceiling(k);
        if (f == c)
            return sorted[f];
        return sorted[f] + (k - f) * (sorted[c] - sorted[f]);
    }

    public static List<(int AxisId, int Code)> NormalizeFaultCodes(IReadOnlyList<int>? faultVector)
    {
        var result = new List<(int, int)>();
        if (faultVector is null || faultVector.Count == 0)
            return result;

        if (faultVector.Count == HandConstants.NumAxes)
        {
            for (int i = 0; i < faultVector.Count; i++)
            {
                if (faultVector[i] != 0)
                    result.Add((i + 1, faultVector[i]));
            }
            return result;
        }

        foreach (int code in faultVector)
        {
            if (code != 0)
                result.Add((0, code));
        }
        return result;
    }

    public static string FormatFaultItem(int axisId, int code)
    {
        string name = HandConstants.DecodeAlarm(code).Name;
        return axisId > 0 ? $"轴{axisId}: Er{code:D2} ({name})" : $"Er{code:D2} ({name})";
    }

    public static (string Verdict, List<string> Reasons) EvaluateAcceptanceVerdict(
        int probeCount,
        int sdoErrors,
        double sdoP99Ms,
        int framesReceived,
        double dropRatePct,
        int linkLossEvents,
        int staleGaps,
        IReadOnlyList<(int AxisId, int Code)>? activeFaultCodes = null)
    {
        var failReasons = new List<string>();
        var warnReasons = new List<string>();

        double sdoErrRatePct = probeCount > 0 ? (sdoErrors / (double)probeCount * 100.0) : 0.0;

        // FAIL criteria
        if (probeCount > 0 && sdoErrRatePct > 5.0)
            failReasons.Add($"[FAIL] SDO 错误率过高: {sdoErrors}/{probeCount} ({sdoErrRatePct:F2}% > 5.0%)");
        if (framesReceived == 0)
            failReasons.Add("[FAIL] 采样窗口内未收到任何有效反馈帧 (frames_received = 0)");
        if (dropRatePct >= 5.0)
            failReasons.Add($"[FAIL] 反馈流丢帧率超标: {dropRatePct:F2}% (>= 5.0%)");
        if (linkLossEvents > 0)
            failReasons.Add($"[FAIL] 测试期间发生通信断联事件: {linkLossEvents} 次");
        if (sdoP99Ms >= 40.0)
            failReasons.Add($"[FAIL] SDO 往返延迟 P99 超标: {sdoP99Ms:F2} ms (>= 40.0 ms)");

        // WARN criteria
        if (sdoErrors > 0 && !(probeCount > 0 && sdoErrRatePct > 5.0))
            warnReasons.Add($"[WARN] SDO 探测存在失败/超时: {sdoErrors}/{probeCount} ({sdoErrRatePct:F2}%)");
        if (dropRatePct >= 1.0 && dropRatePct < 5.0)
            warnReasons.Add($"[WARN] 反馈流丢帧率偏高: {dropRatePct:F2}% (>= 1.0%)");
        if (sdoP99Ms >= 15.0 && sdoP99Ms < 40.0)
            warnReasons.Add($"[WARN] SDO 往返延迟 P99 偏高: {sdoP99Ms:F2} ms (>= 15.0 ms)");
        if (activeFaultCodes is { Count: > 0 })
        {
            string faultTxt = string.Join(", ", activeFaultCodes.Select(x => FormatFaultItem(x.AxisId, x.Code)));
            warnReasons.Add($"[WARN] 检测到当前硬件报警码: {faultTxt}");
        }
        if (staleGaps > 0)
            warnReasons.Add($"[WARN] 反馈流出现超时空洞 (>3T): {staleGaps} 次");

        if (failReasons.Count > 0)
        {
            failReasons.AddRange(warnReasons);
            return ("FAIL", failReasons);
        }
        if (warnReasons.Count > 0)
            return ("WARN", warnReasons);
        return ("PASS", []);
    }

    public static BusHealthReport ComputeBusHealthReport(
        IEnumerable<double> rttSamplesMs,
        int? sdoOk = null,
        int sdoErrors = 0,
        int? probeCount = null,
        IReadOnlyDictionary<uint, int>? abortCodes = null,
        IEnumerable<double>? frameTimestampsS = null,
        double durationS = 0.0,
        double expectedHz = 50.0,
        int sessionSdoErrors = 0,
        int sessionTxErrors = 0,
        int linkLossEvents = 0,
        IReadOnlyList<(int AxisId, int Code)>? activeFaultCodes = null,
        BusHealthMetadata? metadata = null)
    {
        var meta = metadata ?? new BusHealthMetadata();

        // SDO RTT calculations
        var rtts = rttSamplesMs.Where(x => double.IsFinite(x) && x >= 0.0).ToList();
        var sortedRtts = rtts.OrderBy(x => x).ToList();
        int okCnt = sdoOk.HasValue ? Math.Max(0, sdoOk.Value) : rtts.Count;
        int errCnt = Math.Max(0, sdoErrors);
        int totalProbes = probeCount.HasValue ? Math.Max(0, probeCount.Value) : (okCnt + errCnt);

        double minMs = 0, meanMs = 0, p50Ms = 0, p95Ms = 0, p99Ms = 0, maxMs = 0;
        if (sortedRtts.Count > 0)
        {
            minMs = sortedRtts[0];
            meanMs = sortedRtts.Average();
            p50Ms = Percentile(sortedRtts, 50.0);
            p95Ms = Percentile(sortedRtts, 95.0);
            p99Ms = Percentile(sortedRtts, 99.0);
            maxMs = sortedRtts[^1];
        }

        var cleanAborts = new Dictionary<uint, int>();
        if (abortCodes is not null)
        {
            foreach (var (code, cnt) in abortCodes)
            {
                if (cnt > 0)
                    cleanAborts[code] = cnt;
            }
        }

        // Feedback stream calculations
        var ts = (frameTimestampsS ?? []).Where(double.IsFinite).ToList();
        int framesReceived = ts.Count;
        double expHz = expectedHz > 0.0 ? expectedHz : 50.0;
        double expectedPeriodMs = 1000.0 / expHz;

        double actualDurationS = Math.Max(0.0, durationS);
        if (actualDurationS <= 0.0 && framesReceived >= 2)
            actualDurationS = Math.Max(0.0, ts[^1] - ts[0]);

        var intervalsMs = new List<double>(Math.Max(0, framesReceived - 1));
        int gapMissedFrames = 0;
        int staleGaps = 0;
        double gapThreshMs = 1.75 * expectedPeriodMs;
        double staleThreshMs = 3.0 * expectedPeriodMs;

        for (int i = 1; i < framesReceived; i++)
        {
            double dtMs = Math.Max(0.0, (ts[i] - ts[i - 1]) * 1000.0);
            intervalsMs.Add(dtMs);
            if (dtMs > gapThreshMs)
                gapMissedFrames += Math.Max(1, (int)Math.Round(dtMs / expectedPeriodMs, MidpointRounding.ToEven) - 1);
            if (dtMs > staleThreshMs)
                staleGaps++;
        }

        int expectedFrames = actualDurationS > 0.0
            ? Math.Max(0, (int)Math.Round(expHz * actualDurationS, MidpointRounding.ToEven))
            : framesReceived;
        int deficitFrames = Math.Max(0, expectedFrames - framesReceived);
        int droppedFrames = Math.Max(deficitFrames, gapMissedFrames);

        int denom = Math.Max(expectedFrames, framesReceived + gapMissedFrames);
        double dropRatePct = denom > 0
            ? Math.Min(100.0, (droppedFrames / (double)denom) * 100.0)
            : (framesReceived > 0 ? 0.0 : 100.0);

        double measuredHz;
        if (actualDurationS > 1e-6)
            measuredHz = framesReceived / actualDurationS;
        else if (framesReceived >= 2 && (ts[^1] - ts[0]) > 1e-6)
            measuredHz = (framesReceived - 1) / (ts[^1] - ts[0]);
        else
            measuredHz = 0.0;

        double ivMin = 0, ivMean = 0, ivP50 = 0, ivP95 = 0, ivP99 = 0, ivMax = 0, jitterStdMs = 0;
        if (intervalsMs.Count > 0)
        {
            var sortedIv = intervalsMs.OrderBy(x => x).ToList();
            ivMin = sortedIv[0];
            ivMean = sortedIv.Average();
            ivP50 = Percentile(sortedIv, 50.0);
            ivP95 = Percentile(sortedIv, 95.0);
            ivP99 = Percentile(sortedIv, 99.0);
            ivMax = sortedIv[^1];
            if (intervalsMs.Count >= 2)
            {
                double sumSq = intervalsMs.Sum(v => (v - ivMean) * (v - ivMean));
                jitterStdMs = Math.Sqrt(sumSq / (intervalsMs.Count - 1));
            }
        }

        var normFaults = activeFaultCodes?.Where(f => f.Code != 0).ToList() ?? [];
        var (verdict, verdictReasons) = EvaluateAcceptanceVerdict(
            probeCount: totalProbes,
            sdoErrors: errCnt,
            sdoP99Ms: p99Ms,
            framesReceived: framesReceived,
            dropRatePct: dropRatePct,
            linkLossEvents: Math.Max(0, linkLossEvents),
            staleGaps: staleGaps,
            activeFaultCodes: normFaults);

        return new BusHealthReport
        {
            TimestampIso = !string.IsNullOrEmpty(meta.TimestampIso)
                ? meta.TimestampIso
                : DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            HostVersion = meta.HostVersion,
            SdkVersion = meta.SdkVersion,
            ProtocolVersion = meta.ProtocolVersion,
            IsConnected = meta.IsConnected,
            IsDryRun = meta.IsDryRun,
            BackendLabel = meta.BackendLabel,
            ChannelLabel = meta.ChannelLabel,
            NodeId = meta.NodeId,
            HandModel = meta.HandModel,
            Direction = meta.Direction,
            FirmwareVersion = meta.FirmwareVersion,
            SerialNumber = meta.SerialNumber,
            Bitrate = meta.Bitrate,
            DataBitrate = meta.DataBitrate,
            SamplePointPreset = meta.SamplePointPreset,
            ExpectedFeedbackHz = meta.ExpectedFeedbackHz ?? expHz,
            EffectiveFeedbackDivider = meta.EffectiveFeedbackDivider,
            SdoPeriodRaw = meta.SdoPeriodRaw,
            SdoTargetIndex = meta.SdoTargetIndex,
            SdoTargetSubIndex = meta.SdoTargetSubIndex,
            SdoTargetLabel = meta.SdoTargetLabel,
            ConfiguredProbeCount = meta.ConfiguredProbeCount ?? totalProbes,
            ConfiguredWindowS = meta.ConfiguredWindowS ?? actualDurationS,
            ProbeCount = totalProbes,
            SdoOk = okCnt,
            SdoErrors = errCnt,
            AbortCodes = cleanAborts,
            RttSamplesMs = rtts,
            MinMs = minMs,
            MeanMs = meanMs,
            P50Ms = p50Ms,
            P95Ms = p95Ms,
            P99Ms = p99Ms,
            MaxMs = maxMs,
            DurationS = actualDurationS,
            ExpectedHz = expHz,
            MeasuredHz = measuredHz,
            FramesReceived = framesReceived,
            ExpectedFrames = expectedFrames,
            DroppedFrames = droppedFrames,
            GapMissedFrames = gapMissedFrames,
            DropRatePct = dropRatePct,
            IntervalSamplesMs = intervalsMs,
            IntervalMinMs = ivMin,
            IntervalMeanMs = ivMean,
            IntervalP50Ms = ivP50,
            IntervalP95Ms = ivP95,
            IntervalP99Ms = ivP99,
            IntervalMaxMs = ivMax,
            JitterStdMs = jitterStdMs,
            StaleGaps = staleGaps,
            SessionSdoErrors = Math.Max(0, sessionSdoErrors),
            SessionTxErrors = Math.Max(0, sessionTxErrors),
            LinkLossEvents = Math.Max(0, linkLossEvents),
            ActiveFaultCodes = normFaults,
            Verdict = verdict,
            VerdictReasons = verdictReasons,
        };
    }

    public static string FormatBusHealthMarkdown(BusHealthReport report)
    {
        var ci = CultureInfo.InvariantCulture;
        string baudStr = HandConstants.FormatBaudPair(report.Bitrate, report.DataBitrate);
        string modeStr = report.IsDryRun ? "DryRun 仿真" : (report.IsConnected ? "CAN-FD 真机" : "未连接");
        double sdoErrRate = report.ProbeCount > 0 ? (report.SdoErrors / (double)report.ProbeCount * 100.0) : 0.0;
        string sdoRawStr = report.SdoPeriodRaw.HasValue ? report.SdoPeriodRaw.Value.ToString(ci) : "--";

        string abortSummary = report.AbortCodes.Count > 0
            ? string.Join("; ", report.AbortCodes.OrderBy(k => k.Key).Select(kv => $"{HandConstants.FormatAbortCode(kv.Key)} × {kv.Value}"))
            : "无";

        string faultSummary = report.ActiveFaultCodes.Count > 0
            ? string.Join(", ", report.ActiveFaultCodes.Select(x => FormatFaultItem(x.AxisId, x.Code)))
            : "无报警";

        string verdictDesc = report.Verdict switch
        {
            "PASS" => "通过 (PASS)",
            "WARN" => "告警 (WARN — 建议排查异常项)",
            "FAIL" => "不通过 (FAIL — 存在严重通信或丢帧异常)",
            _ => report.Verdict,
        };

        var lines = new List<string>
        {
            "# CAN-FD 总线健康体检与压测验收报告",
            "",
            $"- **验收结论**: **{verdictDesc}**",
            $"- **体检时间**: `{report.TimestampIso}`",
            "- **诊断模式**: 只读诊断（不上使能、不触发任何运动）",
            "",
            "## 1. 判定明细",
        };
        if (report.VerdictReasons.Count > 0)
        {
            foreach (string reason in report.VerdictReasons)
                lines.Add($"- {reason}");
        }
        else
        {
            lines.Add("- 所有 SDO 延迟、实时反馈流丢帧率、断联与硬件报警指标均满足验收通过标准。");
        }

        lines.AddRange([
            "",
            "## 2. 测试环境与设备信息",
            "| 项目 | 值 |",
            "| :--- | :--- |",
            $"| 上位机 / SDK / 协议 | `v{report.HostVersion}` / `SDK {report.SdkVersion}` / `{report.ProtocolVersion}` |",
            $"| 连接模式 / 后端 | {modeStr} (`{report.BackendLabel}`) |",
            $"| 通道 / Node ID | `{report.ChannelLabel}` / `Node {report.NodeId}` |",
            $"| 设备型号 / 手别 | `{report.HandModel}` / `{report.Direction}` |",
            $"| 固件版本 / 序列号 (SN) | `{report.FirmwareVersion}` / `{report.SerialNumber}` |",
            $"| 波特率 / 采样点 | `{baudStr}` ({(string.IsNullOrEmpty(report.SamplePointPreset) ? "--" : report.SamplePointPreset)}) |",
            $"| 预期反馈频率 / 分频 / 0x201D:14 | `{report.ExpectedFeedbackHz.ToString("F1", ci)} Hz` / `div={report.EffectiveFeedbackDivider}` / `raw={sdoRawStr}` |",
            $"| 压测参数 | SDO 目标 `{report.SdoTargetLabel}` × `{report.ConfiguredProbeCount}` 次；反馈窗口 `{report.ConfiguredWindowS.ToString("F1", ci)} s` |",
            "",
            "## 3. SDO 往返延迟 (RTT) 统计",
            "| 指标 | 实测值 |",
            "| :--- | ---: |",
            $"| 探测总数 / 成功 / 失败 | {report.ProbeCount} / {report.SdoOk} / {report.SdoErrors} ({sdoErrRate.ToString("F2", ci)}%) |",
            $"| Min / Mean (ms) | {report.MinMs.ToString("F2", ci)} / {report.MeanMs.ToString("F2", ci)} |",
            $"| **P50** / P95 (ms) | **{report.P50Ms.ToString("F2", ci)}** / {report.P95Ms.ToString("F2", ci)} |",
            $"| **P99** / Max (ms) | **{report.P99Ms.ToString("F2", ci)}** / {report.MaxMs.ToString("F2", ci)} |",
            $"| SDO Abort 统计 | {abortSummary} |",
            "",
            "## 4. 实时反馈流质量分析",
            "| 指标 | 实测值 |",
            "| :--- | ---: |",
            $"| 实际采样时长 (s) | {report.DurationS.ToString("F2", ci)} |",
            $"| 预期频率 / 实测频率 (Hz) | {report.ExpectedHz.ToString("F1", ci)} / {report.MeasuredHz.ToString("F2", ci)} |",
            $"| 实收帧数 / 预期帧数 | {report.FramesReceived} / {report.ExpectedFrames} |",
            $"| 估算丢帧 (空洞漏帧) / **丢帧率 (%)** | {report.DroppedFrames} ({report.GapMissedFrames}) / **{report.DropRatePct.ToString("F2", ci)}%** |",
            $"| 帧间隔 Min / Mean (ms) | {report.IntervalMinMs.ToString("F2", ci)} / {report.IntervalMeanMs.ToString("F2", ci)} |",
            $"| 帧间隔 P50 / P95 (ms) | {report.IntervalP50Ms.ToString("F2", ci)} / {report.IntervalP95Ms.ToString("F2", ci)} |",
            $"| 帧间隔 P99 / Max (ms) | {report.IntervalP99Ms.ToString("F2", ci)} / {report.IntervalMaxMs.ToString("F2", ci)} |",
            $"| 帧间隔抖动 Jitter std (ms) | {report.JitterStdMs.ToString("F2", ci)} |",
            $"| 超时空洞 (>3T) 次数 | {report.StaleGaps} |",
            "",
            "## 5. 总线错误与硬件故障统计",
            "| 指标 | 实测值 |",
            "| :--- | ---: |",
            $"| 本会话累计 SDO 错误 | {report.SessionSdoErrors} |",
            $"| 本会话累计 TX 错误 | {report.SessionTxErrors} |",
            $"| 测试期间断联事件 | {report.LinkLossEvents} |",
            $"| 当前硬件报警码 | {faultSummary} |",
            "",
            "## 6. 验收判据参考",
            "- **FAIL**: SDO 错误率 > 5% | 实收帧数 = 0 | 丢帧率 >= 5.0% | 发生断联 | SDO P99 >= 40.0 ms",
            "- **WARN**: SDO 错误 > 0 | 丢帧率 >= 1.0% | SDO P99 >= 15.0 ms | 存在硬件报警 | 出现 >3T 超时空洞",
            "- **PASS**: 以上异常均未触发",
        ]);

        return string.Join("\n", lines) + "\n";
    }

    private static string CsvEscape(string? val)
    {
        string s = val ?? string.Empty;
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }

    public static void ExportBusHealthCsv(BusHealthReport report, string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        void Row(params string[] cols) => sb.AppendLine(string.Join(",", cols.Select(CsvEscape)));

        Row("section", "metric", "value");
        Row("meta", "timestamp_iso", report.TimestampIso);
        Row("meta", "host_version", report.HostVersion);
        Row("meta", "sdk_version", report.SdkVersion);
        Row("meta", "protocol_version", report.ProtocolVersion);
        Row("meta", "backend_label", report.BackendLabel);
        Row("meta", "channel_label", report.ChannelLabel);
        Row("meta", "node_id", report.NodeId.ToString(ci));
        Row("meta", "hand_model", report.HandModel);
        Row("meta", "direction", report.Direction);
        Row("meta", "firmware_version", report.FirmwareVersion);
        Row("meta", "serial_number", report.SerialNumber);
        Row("meta", "bitrate", report.Bitrate.ToString(ci));
        Row("meta", "data_bitrate", report.DataBitrate.ToString(ci));
        Row("meta", "expected_feedback_hz", report.ExpectedFeedbackHz.ToString("F3", ci));
        Row("meta", "effective_feedback_divider", report.EffectiveFeedbackDivider.ToString(ci));
        Row("meta", "sdo_period_raw", report.SdoPeriodRaw?.ToString(ci) ?? "");
        Row("verdict", "verdict", report.Verdict);
        Row("verdict", "reasons", string.Join(" | ", report.VerdictReasons));
        Row("sdo", "probe_count", report.ProbeCount.ToString(ci));
        Row("sdo", "sdo_ok", report.SdoOk.ToString(ci));
        Row("sdo", "sdo_errors", report.SdoErrors.ToString(ci));
        Row("sdo", "min_ms", report.MinMs.ToString("F4", ci));
        Row("sdo", "mean_ms", report.MeanMs.ToString("F4", ci));
        Row("sdo", "p50_ms", report.P50Ms.ToString("F4", ci));
        Row("sdo", "p95_ms", report.P95Ms.ToString("F4", ci));
        Row("sdo", "p99_ms", report.P99Ms.ToString("F4", ci));
        Row("sdo", "max_ms", report.MaxMs.ToString("F4", ci));
        Row("feedback", "duration_s", report.DurationS.ToString("F4", ci));
        Row("feedback", "expected_hz", report.ExpectedHz.ToString("F3", ci));
        Row("feedback", "measured_hz", report.MeasuredHz.ToString("F4", ci));
        Row("feedback", "frames_received", report.FramesReceived.ToString(ci));
        Row("feedback", "expected_frames", report.ExpectedFrames.ToString(ci));
        Row("feedback", "dropped_frames", report.DroppedFrames.ToString(ci));
        Row("feedback", "gap_missed_frames", report.GapMissedFrames.ToString(ci));
        Row("feedback", "drop_rate_pct", report.DropRatePct.ToString("F4", ci));
        Row("feedback", "interval_min_ms", report.IntervalMinMs.ToString("F4", ci));
        Row("feedback", "interval_mean_ms", report.IntervalMeanMs.ToString("F4", ci));
        Row("feedback", "interval_p50_ms", report.IntervalP50Ms.ToString("F4", ci));
        Row("feedback", "interval_p95_ms", report.IntervalP95Ms.ToString("F4", ci));
        Row("feedback", "interval_p99_ms", report.IntervalP99Ms.ToString("F4", ci));
        Row("feedback", "interval_max_ms", report.IntervalMaxMs.ToString("F4", ci));
        Row("feedback", "jitter_std_ms", report.JitterStdMs.ToString("F4", ci));
        Row("feedback", "stale_gaps", report.StaleGaps.ToString(ci));
        Row("errors", "session_sdo_errors", report.SessionSdoErrors.ToString(ci));
        Row("errors", "session_tx_errors", report.SessionTxErrors.ToString(ci));
        Row("errors", "link_loss_events", report.LinkLossEvents.ToString(ci));
        Row("errors", "active_fault_codes", string.Join("; ", report.ActiveFaultCodes.Select(x => FormatFaultItem(x.AxisId, x.Code))));

        sb.AppendLine();
        Row("sample_type", "sample_index", "value_ms");
        for (int i = 0; i < report.RttSamplesMs.Count; i++)
            Row("sdo_rtt_ms", (i + 1).ToString(ci), report.RttSamplesMs[i].ToString("F4", ci));
        for (int i = 0; i < report.IntervalSamplesMs.Count; i++)
            Row("feedback_interval_ms", (i + 1).ToString(ci), report.IntervalSamplesMs[i].ToString("F4", ci));

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    public static void ExportBusHealthJson(BusHealthReport report, string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var payload = new
        {
            metadata = new
            {
                timestamp_iso = report.TimestampIso,
                host_version = report.HostVersion,
                sdk_version = report.SdkVersion,
                protocol_version = report.ProtocolVersion,
                is_connected = report.IsConnected,
                is_dryrun = report.IsDryRun,
                backend_label = report.BackendLabel,
                channel_label = report.ChannelLabel,
                node_id = report.NodeId,
                hand_model = report.HandModel,
                direction = report.Direction,
                firmware_version = report.FirmwareVersion,
                serial_number = report.SerialNumber,
                bitrate = report.Bitrate,
                data_bitrate = report.DataBitrate,
                sample_point_preset = report.SamplePointPreset,
                expected_feedback_hz = report.ExpectedFeedbackHz,
                effective_feedback_divider = report.EffectiveFeedbackDivider,
                sdo_period_raw = report.SdoPeriodRaw,
                sdo_target_index = $"0x{report.SdoTargetIndex:X4}",
                sdo_target_subindex = $"0x{report.SdoTargetSubIndex:X2}",
                sdo_target_label = report.SdoTargetLabel,
                configured_probe_count = report.ConfiguredProbeCount,
                configured_window_s = report.ConfiguredWindowS,
            },
            sdo_latency = new
            {
                probe_count = report.ProbeCount,
                sdo_ok = report.SdoOk,
                sdo_errors = report.SdoErrors,
                abort_codes = report.AbortCodes
                    .OrderBy(kv => kv.Key)
                    .ToDictionary(
                        kv => $"0x{kv.Key:X8}",
                        kv => new { count = kv.Value, description = HandConstants.FormatAbortCode(kv.Key) }),
                min_ms = Math.Round(report.MinMs, 4),
                mean_ms = Math.Round(report.MeanMs, 4),
                p50_ms = Math.Round(report.P50Ms, 4),
                p95_ms = Math.Round(report.P95Ms, 4),
                p99_ms = Math.Round(report.P99Ms, 4),
                max_ms = Math.Round(report.MaxMs, 4),
                rtt_samples_ms = report.RttSamplesMs.Select(v => Math.Round(v, 4)).ToList(),
            },
            feedback_stream = new
            {
                duration_s = Math.Round(report.DurationS, 4),
                expected_hz = Math.Round(report.ExpectedHz, 3),
                measured_hz = Math.Round(report.MeasuredHz, 4),
                frames_received = report.FramesReceived,
                expected_frames = report.ExpectedFrames,
                dropped_frames = report.DroppedFrames,
                gap_missed_frames = report.GapMissedFrames,
                drop_rate_pct = Math.Round(report.DropRatePct, 4),
                interval_min_ms = Math.Round(report.IntervalMinMs, 4),
                interval_mean_ms = Math.Round(report.IntervalMeanMs, 4),
                interval_p50_ms = Math.Round(report.IntervalP50Ms, 4),
                interval_p95_ms = Math.Round(report.IntervalP95Ms, 4),
                interval_p99_ms = Math.Round(report.IntervalP99Ms, 4),
                interval_max_ms = Math.Round(report.IntervalMaxMs, 4),
                jitter_std_ms = Math.Round(report.JitterStdMs, 4),
                stale_gaps = report.StaleGaps,
                interval_samples_ms = report.IntervalSamplesMs.Select(v => Math.Round(v, 4)).ToList(),
            },
            errors_and_faults = new
            {
                session_sdo_errors = report.SessionSdoErrors,
                session_tx_errors = report.SessionTxErrors,
                link_loss_events = report.LinkLossEvents,
                active_fault_codes = report.ActiveFaultCodes
                    .Select(x => new { axis_id = x.AxisId, code = x.Code, label = FormatFaultItem(x.AxisId, x.Code) })
                    .ToList(),
            },
            verdict = report.Verdict,
            verdict_reasons = report.VerdictReasons,
        };

        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload, opts) + "\n", Encoding.UTF8);
    }
}
