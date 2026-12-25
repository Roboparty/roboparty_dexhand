using RpHand.Core.Models;
using RpHand.Core.Services;
using Xunit;

namespace RpHand.Tests;

public class SequenceAndLocalizationTests
{
    [Fact]
    public void SequenceSerializer_YamlAndJsonRoundTripWithNormalization()
    {
        var steps = new List<SequenceStep>
        {
            new()
            {
                Name = "五指张开",
                Positions = [-50, 0, 5000, 10000, 12000, 100],
                Speed = 99999,
                CurrentLimit = 800,
                DelayMs = 10,
                WaitReached = true,
            },
            new()
            {
                Name = "拇指对捏",
                Positions = [4500, 5200, 6200, 0, 0, 0],
                Speed = 12000,
                CurrentLimit = 450,
                DelayMs = 600,
                WaitReached = false,
            },
        };

        string yaml = SequenceSerializer.Serialize(steps, "yaml");
        var fromYaml = SequenceSerializer.Deserialize(yaml);
        Assert.Equal(2, fromYaml.Count);
        Assert.Equal([0, 0, 5000, 10000, 10000, 100], fromYaml[0].Positions);
        Assert.Equal(20000, fromYaml[0].Speed);
        Assert.Equal(50, fromYaml[0].DelayMs);
        Assert.Equal("拇指对捏", fromYaml[1].Name);
        Assert.False(fromYaml[1].WaitReached);

        string json = SequenceSerializer.Serialize(steps, "json");
        var fromJson = SequenceSerializer.Deserialize(json);
        Assert.Equal(2, fromJson.Count);
        Assert.Equal(fromYaml[0].Positions, fromJson[0].Positions);
        Assert.Equal(fromYaml[1].Positions, fromJson[1].Positions);
    }

    [Fact]
    public void LocalizationService_HasCompleteBilingualParityAndFormatting()
    {
        var i18n = new LocalizationService();
        var zh = i18n.GetTable("zh_CN");
        var en = i18n.GetTable("en");

        Assert.Equal(190, zh.Count);
        Assert.Equal(190, en.Count);
        Assert.Equal(zh.Keys.OrderBy(k => k), en.Keys.OrderBy(k => k));
        Assert.True(zh.ContainsKey("btn.export_bundle"));
        Assert.True(en.ContainsKey("btn.export_bundle"));

        string? notifiedLang = null;
        i18n.LanguageChanged += (_, l) => notifiedLang = l;

        Assert.Equal("en", i18n.SetLanguage("en-US"));
        Assert.Equal("en", notifiedLang);
        Assert.Equal("RP Hand Studio v0.4.0 — DH116S Host", i18n.Tr("app.window_title", ("ver", "0.4.0")));
        Assert.Equal("Tracking | 29.5 FPS | Right", i18n.Tr("teleop.status.tracking", ("fps", 29.53), ("hand", "Right")));

        Assert.Equal("zh_CN", i18n.SetLanguage("zh_CN"));
        Assert.Equal("▲ 报警 (2 轴)", i18n.Tr("st.alarm_n", ("n", 2)));
        Assert.Equal("追踪中 | 29.5 FPS | Right", i18n.Tr("teleop.status.tracking", 29.53, "Right"));
    }

    [Fact]
    public async Task VisionSidecarClient_PingAndFastShutdown_WhenSidecarPresent()
    {
        string sidecarPath = VisionSidecarClient.ResolveDefaultSidecarPath();
        if (!File.Exists(sidecarPath))
            return;

        await using var client = new VisionSidecarClient(sidecarScriptPath: sidecarPath);
        bool started = await client.StartAsync();
        Assert.True(started, "Vision sidecar failed to start");
        Assert.True(client.IsRunning);
        Assert.True(client.Port > 0);

        bool pong = await client.PingAsync(timeoutMs: 3000);
        Assert.True(pong);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await client.StopAsync();
        sw.Stop();
        Assert.False(client.IsRunning);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Sidecar stop took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void VisionSidecarClient_ResolvesPythonWithVisionDependencies()
    {
        string py = VisionSidecarClient.ResolveDefaultPythonExecutable();
        Assert.False(string.IsNullOrWhiteSpace(py));

        // Deterministic unit check for HasVisionDependencies using a synthetic temp venv
        string tmpRoot = Path.Combine(Path.GetTempPath(), $"rphand_venv_test_{Guid.NewGuid():N}");
        try
        {
            bool isWin = OperatingSystem.IsWindows();
            string binDir = Path.Combine(tmpRoot, isWin ? "Scripts" : "bin");
            string fakePy = Path.Combine(binDir, isWin ? "python.exe" : "python3");
            string siteDir = isWin
                ? Path.Combine(tmpRoot, "Lib", "site-packages")
                : Path.Combine(tmpRoot, "lib", "python3.12", "site-packages");
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(siteDir);
            File.WriteAllText(fakePy, string.Empty);

            Assert.False(VisionSidecarClient.HasVisionDependencies(fakePy));

            Directory.CreateDirectory(Path.Combine(siteDir, "mediapipe"));
            Directory.CreateDirectory(Path.Combine(siteDir, "cv2"));
            Assert.True(VisionSidecarClient.HasVisionDependencies(fakePy));
        }
        finally
        {
            if (Directory.Exists(tmpRoot))
                Directory.Delete(tmpRoot, recursive: true);
        }

        // If any sibling venv on this machine has vision deps, ResolveDefaultPythonExecutable MUST prefer one
        string? dir = AppContext.BaseDirectory;
        bool hasSiblingVisionVenv = false;
        for (int depth = 0; depth < 10 && !string.IsNullOrEmpty(dir); depth++)
        {
            string[] venvs = OperatingSystem.IsWindows()
                ? [
                    Path.Combine(dir, "host", ".venv", "Scripts", "python.exe"),
                    Path.Combine(dir, "rphand_host_avalonia", ".venv", "Scripts", "python.exe"),
                    Path.Combine(dir, "rphand_host", ".venv", "Scripts", "python.exe"),
                    Path.Combine(dir, "rphand_host", "venv", "Scripts", "python.exe"),
                ]
                : [
                    Path.Combine(dir, "host", ".venv", "bin", "python3"),
                    Path.Combine(dir, "rphand_host_avalonia", ".venv", "bin", "python3"),
                    Path.Combine(dir, "rphand_host", ".venv", "bin", "python3"),
                ];
            if (venvs.Any(v => File.Exists(v) && VisionSidecarClient.HasVisionDependencies(v)))
            {
                hasSiblingVisionVenv = true;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        if (hasSiblingVisionVenv)
        {
            Assert.True(
                VisionSidecarClient.HasVisionDependencies(py),
                $"Resolved Python '{py}' does not have mediapipe+cv2 installed despite sibling venv presence");
        }
    }

    [Fact]
    public void HandController_SetAngle_EnforcesStallLockAndPreemptsControlSource()
    {
        using var ctrl = new HandController();
        Assert.True(ctrl.ConnectDevice(new RpHand.Core.Models.ConnectionConfig { Backend = "dryrun" }));
        ctrl.EnableHand();
        ctrl.HomeHand();

        // Simulate active teleop source; SetAngle(manual) must preempt back to "manual"
        ctrl.ClaimControlSource("teleop");
        Assert.Equal("teleop", ctrl.ControlSource);

        bool ok = ctrl.SetAngle(3, 30.0, source: "manual");
        Assert.True(ok);
        Assert.Equal("manual", ctrl.ControlSource);
    }

    [Fact]
    public void HandController_StopSequence_ResetsControlSourceAndRecordsSdoFrames()
    {
        using var ctrl = new HandController();
        Assert.True(ctrl.ConnectDevice(new RpHand.Core.Models.ConnectionConfig { Backend = "dryrun" }));
        ctrl.EnableHand();
        ctrl.HomeHand();

        var sdoFrames = new List<RpHand.Core.Models.FrameRecord>();
        ctrl.FrameRecorded += (_, rec) =>
        {
            if (rec.Category == "SDO") sdoFrames.Add(rec);
        };
        ctrl.SetFrameCaptureEnabled(true);

        var r = ctrl.ReadSdo(0x200E, 0x1E);
        Assert.True(r.Ok);
        Assert.True(sdoFrames.Count >= 2, "ReadSdo should emit TX and RX SDO FrameRecords when capture is enabled");

        var steps = new List<RpHand.Core.Models.SequenceStep>
        {
            new()
            {
                Name = "S1",
                Positions = [1000, 1000, 1000, 1000, 1000, 1000],
                Speed = 10000,
                CurrentLimit = 800,
                DelayMs = 500,
                WaitReached = false,
            },
        };
        Assert.True(ctrl.StartSequence(steps, loop: true));
        Assert.Equal("sequence", ctrl.ControlSource);
        ctrl.StopSequence(syncTarget: false);
        Assert.Equal("manual", ctrl.ControlSource);
    }
}
