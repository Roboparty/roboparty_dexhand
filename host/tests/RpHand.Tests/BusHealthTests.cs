using System.Text.Json;
using RpHand.Core.Models;
using RpHand.Core.Services;
using Xunit;

namespace RpHand.Tests;

public class BusHealthTests
{
    [Fact]
    public void Percentile_MatchesLinearInterpolationNistType7()
    {
        double[] vals = [10.0, 20.0, 30.0, 40.0, 50.0];
        Assert.Equal(10.0, BusHealthAnalyzer.Percentile(vals, 0.0), precision: 6);
        Assert.Equal(30.0, BusHealthAnalyzer.Percentile(vals, 50.0), precision: 6);
        Assert.Equal(48.0, BusHealthAnalyzer.Percentile(vals, 95.0), precision: 6);
        Assert.Equal(49.6, BusHealthAnalyzer.Percentile(vals, 99.0), precision: 6);
        Assert.Equal(50.0, BusHealthAnalyzer.Percentile(vals, 100.0), precision: 6);
    }

    [Fact]
    public void EvaluateAcceptanceVerdict_DistinguishesPassWarnFail()
    {
        var (vPass, rPass) = BusHealthAnalyzer.EvaluateAcceptanceVerdict(
            probeCount: 100, sdoErrors: 0, sdoP99Ms: 4.5, framesReceived: 250,
            dropRatePct: 0.0, linkLossEvents: 0, staleGaps: 0);
        Assert.Equal("PASS", vPass);
        Assert.Empty(rPass);

        var (vWarn, rWarn) = BusHealthAnalyzer.EvaluateAcceptanceVerdict(
            probeCount: 100, sdoErrors: 1, sdoP99Ms: 22.0, framesReceived: 245,
            dropRatePct: 2.0, linkLossEvents: 0, staleGaps: 1,
            activeFaultCodes: [(3, 7)]);
        Assert.Equal("WARN", vWarn);
        Assert.Equal(5, rWarn.Count);

        var (vFail, rFail) = BusHealthAnalyzer.EvaluateAcceptanceVerdict(
            probeCount: 100, sdoErrors: 10, sdoP99Ms: 45.0, framesReceived: 0,
            dropRatePct: 100.0, linkLossEvents: 1, staleGaps: 0);
        Assert.Equal("FAIL", vFail);
        Assert.True(rFail.Count >= 5);
    }

    [Fact]
    public void ProbeSdoLatencyAndReportExport_EndToEndMdCsvJson()
    {
        using var ctrl = new HandController();
        Assert.True(ctrl.ConnectDevice(new ConnectionConfig { Backend = "dryrun" }));

        var rtts = new List<double>();
        for (int i = 0; i < 10; i++)
        {
            var (ok, rttMs, val, abort) = ctrl.ProbeSdoLatencyOnce(0x200E, 0x01);
            Assert.True(ok);
            Assert.True(rttMs >= 0.0);
            Assert.Equal(122u, val);
            Assert.Equal(0u, abort);
            rtts.Add(rttMs);
        }

        // Simulate 5 seconds of clean 50Hz feedback (250 frames @ 20ms)
        var timestamps = Enumerable.Range(0, 250).Select(i => i * 0.020).ToList();
        var report = BusHealthAnalyzer.ComputeBusHealthReport(
            rttSamplesMs: rtts,
            frameTimestampsS: timestamps,
            durationS: 5.0,
            expectedHz: 50.0,
            metadata: new BusHealthMetadata
            {
                IsConnected = true,
                IsDryRun = true,
                BackendLabel = ctrl.Identity.BackendLabel,
                ChannelLabel = ctrl.Identity.ChannelLabel,
                NodeId = ctrl.Identity.NodeId,
            });

        Assert.True(report.Verdict == "PASS", $"Expected PASS, got {report.Verdict}: {string.Join("; ", report.VerdictReasons)}");
        Assert.Equal(0.0, report.DropRatePct, precision: 2);
        Assert.Equal(50.0, report.MeasuredHz, precision: 2);
        Assert.Equal(0, report.StaleGaps);

        string md = BusHealthAnalyzer.FormatBusHealthMarkdown(report);
        Assert.Contains("通过 (PASS)", md);
        Assert.Contains("50.0 / 50.00", md);

        string tempDir = Path.Combine(Path.GetTempPath(), $"rphand_health_{Guid.NewGuid():N}");
        try
        {
            string csvPath = Path.Combine(tempDir, "health.csv");
            string jsonPath = Path.Combine(tempDir, "health.json");
            BusHealthAnalyzer.ExportBusHealthCsv(report, csvPath);
            BusHealthAnalyzer.ExportBusHealthJson(report, jsonPath);

            Assert.True(File.Exists(csvPath));
            Assert.True(File.Exists(jsonPath));

            string csvText = File.ReadAllText(csvPath);
            Assert.Contains("verdict,verdict,PASS", csvText);
            Assert.Contains("sdo_rtt_ms,10,", csvText);

            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            Assert.Equal("PASS", doc.RootElement.GetProperty("verdict").GetString());
            Assert.Equal(250, doc.RootElement.GetProperty("feedback_stream").GetProperty("frames_received").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
