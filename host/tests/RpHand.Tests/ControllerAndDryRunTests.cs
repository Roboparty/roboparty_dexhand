using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;
using RpHand.Native;
using Xunit;

namespace RpHand.Tests;

public class ControllerAndDryRunTests
{
    [Fact]
    public void DryRunConnect_DefaultsTo50Hz_AndSwitchesTo100Hz()
    {
        using var ctrl = new HandController();
        var cfg = new ConnectionConfig { Backend = "dryrun", DryRunDirection = "Right" };
        Assert.Equal(20, cfg.FeedbackDivider); // 50 Hz default

        Assert.True(ctrl.ConnectDevice(cfg));
        Assert.True(ctrl.IsConnected);
        Assert.True(ctrl.IsDryRun);
        Assert.Equal("online", ctrl.LinkState);
        Assert.Equal(50.0, ctrl.ExpectedFeedbackHz, precision: 2);

        Assert.True(ctrl.SetFeedbackDivider(10));
        Assert.Equal(100.0, ctrl.ExpectedFeedbackHz, precision: 2);

        ctrl.DisconnectDevice();
        Assert.False(ctrl.IsConnected);
        Assert.Equal("disconnected", ctrl.LinkState);
    }

    [Fact]
    public void AxisStallDetector_ConfirmsSoftStallAndUnlocksOnlyOnReverse()
    {
        var det = new AxisStallDetector();
        var snap = new HandSnapshot
        {
            Connected = true,
            FeedbackValid = true,
            Positions = [2000, 0, 0, 0, 0, 0],
            TargetPositions = [5000, 0, 0, 0, 0, 0],
            Velocities = [0, 0, 0, 0, 0, 0],
            Currents = [800, 0, 0, 0, 0, 0],
            Enabled = [true, true, true, true, true, true],
            TorqueReached = [true, false, false, false, false, false],
            FaultCodes = [0, 0, 0, 0, 0, 0],
        };

        // Feed 5 samples across 0.40s (>= 0.35s & >= 4 samples)
        List<int> stalled = [];
        for (int i = 0; i < 5; i++)
            stalled = det.Update(snap, currentLimit: 800, now: 1.0 + i * 0.10);

        Assert.Contains(0, stalled);
        Assert.True(det.GetStalledCopy()[0]);
        Assert.Equal(1, det.GetStallDirsCopy()[0]);

        // Pushing further forward (pos > 2000) MUST be blocked
        var (allowFwd, effFwd) = det.CheckCommand(0, 6000);
        Assert.False(allowFwd);
        Assert.Equal(2000, effFwd);

        // Small reverse (< 60 counts) still blocked
        var (allowSmallRev, _) = det.CheckCommand(0, 1960);
        Assert.False(allowSmallRev);

        // Reverse by >= 60 counts unlocks axis 0
        var (allowRev, effRev) = det.CheckCommand(0, 1900);
        Assert.True(allowRev);
        Assert.Equal(1900, effRev);
        Assert.False(det.GetStalledCopy()[0]);
    }

    [Fact]
    public void EStop_PreemptsControlBlocksMotionAndCancelsGestures()
    {
        using var ctrl = new HandController();
        Assert.True(ctrl.ConnectDevice(new ConnectionConfig { Backend = "dryrun" }));

        var gestures = ResourceLoader.LoadPresetGestures();
        // Disabled gesture #3 must be rejected
        var g3 = gestures.First(g => g.GestureId == 3);
        Assert.False(ctrl.ExecuteGesture(g3));

        // Allowed gesture #2 runs, then E-Stop preempts it
        var g2 = gestures.First(g => g.GestureId == 2);
        string? lastPreempt = null;
        ctrl.ControlPreempted += (_, src) => lastPreempt = src;

        Assert.True(ctrl.ExecuteGesture(g2, loop: true));
        Assert.True(ctrl.IsGestureRunning);

        ctrl.TriggerEStop();
        Assert.True(ctrl.IsEStop);
        Assert.False(ctrl.IsGestureRunning);
        Assert.Equal("estop", lastPreempt);
        Assert.False(ctrl.SetPositions([5000, 5000, 5000, 5000, 5000, 5000]));
        Assert.False(ctrl.EnableHand());

        ctrl.ReleaseEStop();
        Assert.False(ctrl.IsEStop);
        Assert.True(ctrl.EnableHand());
        Assert.True(ctrl.SetPositions([1000, 1000, 1000, 1000, 1000, 1000]));
    }

    [Fact]
    public async Task LinkLossDebounce_500msTransitionsToLinkLostAndRecovers()
    {
        using var ctrl = new HandController();
        Assert.True(ctrl.ConnectDevice(new ConnectionConfig { Backend = "dryrun" }));
        Assert.Equal("online", ctrl.LinkState);

        ctrl.DryRun.SetSimulatedLinkLost(true);
        ctrl.PollTickOnce();
        // Immediately after first invalid tick (< 500ms), still online
        Assert.Equal("online", ctrl.LinkState);

        await Task.Delay(560);
        ctrl.PollTickOnce();
        Assert.Equal("link_lost", ctrl.LinkState);
        Assert.True(ctrl.IsLinkLost);
        Assert.False(ctrl.SetPosition(1, 3000));

        // Recover restores online state
        Assert.True(await ctrl.RecoverLinkAsync());
        Assert.Equal("online", ctrl.LinkState);
        Assert.False(ctrl.IsLinkLost);
        Assert.True(ctrl.SetPosition(1, 3000));
    }

    [Fact]
    public async Task TeleopSafetyGate_EnforcesExact7LevelPriorityOrder()
    {
        using var ctrl = new HandController();

        // Level 2: disconnected
        Assert.Equal("disconnected", ctrl.GetTeleopSafetyStatus().Code);

        // Level 1: ota_active preempts even disconnected
        ctrl.SetOtaActive(true);
        Assert.Equal("ota_active", ctrl.GetTeleopSafetyStatus().Code);
        ctrl.SetOtaActive(false);

        Assert.True(ctrl.ConnectDevice(new ConnectionConfig { Backend = "dryrun" }));
        Assert.True(ctrl.GetTeleopSafetyStatus().Ready);
        Assert.Equal("ready", ctrl.GetTeleopSafetyStatus().Code);

        // Level 7: not_homed
        ctrl.DryRun.SetHomedStateForTest(false);
        ctrl.PollTickOnce();
        Assert.Equal("not_homed", ctrl.GetTeleopSafetyStatus().Code);

        // Level 6: not_enabled (higher priority than not_homed)
        ctrl.DisableHand();
        ctrl.PollTickOnce();
        Assert.Equal("not_enabled", ctrl.GetTeleopSafetyStatus().Code);

        // Level 5: fault (higher priority than not_enabled)
        ctrl.InjectDemoFault(2, 3);
        ctrl.PollTickOnce();
        Assert.Equal("fault", ctrl.GetTeleopSafetyStatus().Code);

        // Level 4: estop (higher priority than fault)
        ctrl.TriggerEStop();
        Assert.Equal("estop", ctrl.GetTeleopSafetyStatus().Code);

        // Level 3: link_lost (higher priority than estop)
        ctrl.DryRun.SetSimulatedLinkLost(true);
        await Task.Delay(560);
        ctrl.PollTickOnce();
        Assert.Equal("link_lost", ctrl.GetTeleopSafetyStatus().Code);

        // Level 1: ota_active (highest priority)
        ctrl.SetOtaActive(true);
        Assert.Equal("ota_active", ctrl.GetTeleopSafetyStatus().Code);
        ctrl.SetOtaActive(false);

        // Restore all gates and verify SetTeleopPositions works
        await ctrl.RecoverLinkAsync();
        ctrl.ReleaseEStop();
        ctrl.ClearFaults(0);
        ctrl.EnableHand();
        ctrl.DryRun.SetHomedStateForTest(true);
        ctrl.PollTickOnce();
        Assert.True(ctrl.GetTeleopSafetyStatus().Ready);
        Assert.True(ctrl.SetTeleopPositions([1200, 1300, 1400, 1500, 1600, 1700]));
    }

    [Fact]
    public void P0StateSnapshotFreshness_AndEStopNonAutoClear_SurfaceStructuredSdkError()
    {
        using var ctrl = new HandController();
        Assert.True(ctrl.ConnectDevice(new ConnectionConfig { Backend = "dryrun", DryRunDirection = "Right" }));

        ctrl.PollTickOnce();
        var snap = ctrl.LastSnapshot;
        Assert.Equal(RphandStateQualityC.Ok, snap.Quality);
        Assert.True(snap.FrameSeq >= 1);
        Assert.True(snap.AgeMs < 100u);
        Assert.All(snap.EmergencyStopped, e => Assert.False(e));

        // Trigger E-Stop -> lifecycle enters EStop, EmergencyStopped flags set, motion NEVER auto-clears E-Stop
        ctrl.TriggerEStop();
        Assert.Equal(RphandLifecycleStateC.EStop, ctrl.LifecycleState);
        ctrl.PollTickOnce();
        Assert.All(ctrl.LastSnapshot.EmergencyStopped, e => Assert.True(e));

        Assert.False(ctrl.SetPositions([2000, 2000, 2000, 2000, 2000, 2000]));
        Assert.True(ctrl.IsEStop);
        Assert.Equal(RphandErrorCodeC.EStopActive, ctrl.LastSdkError.Code);
        Assert.NotEmpty(ctrl.LastSdkError.RecoveryHint);
        Assert.Contains("EStopActive", ctrl.LastError, StringComparison.Ordinal);

        Assert.False(ctrl.EnableHand());
        Assert.Equal(RphandErrorCodeC.EStopActive, ctrl.LastSdkError.Code);

        // Explicit ReleaseEStop clears E-Stop without auto-enabling motors
        ctrl.ReleaseEStop();
        Assert.False(ctrl.IsEStop);
        Assert.Equal(RphandLifecycleStateC.ConnectedDisabled, ctrl.LifecycleState);
        ctrl.PollTickOnce();
        Assert.All(ctrl.LastSnapshot.EmergencyStopped, e => Assert.False(e));

        Assert.True(ctrl.EnableHand());
        Assert.Equal(RphandLifecycleStateC.EnabledIdle, ctrl.LifecycleState);
    }

    [Fact]
    public async Task P0ExportSupportBundleAsync_WritesValidJsonBundle_AndHostVersionMatchesVersionFile()
    {
        Assert.Equal("0.3.0", HandConstants.HostVersion);

        using var ctrl = new HandController();
        Assert.True(ctrl.ConnectDevice(new ConnectionConfig { Backend = "dryrun", DryRunDirection = "Left" }));
        ctrl.PollTickOnce();

        string tempPath = Path.Combine(Path.GetTempPath(), $"rphand_test_bundle_{Guid.NewGuid():N}.json");
        try
        {
            var (ok, outPath, errMsg) = await ctrl.ExportSupportBundleAsync(tempPath);
            Assert.True(ok, errMsg);
            Assert.Equal(tempPath, outPath);
            Assert.True(File.Exists(tempPath));

            string json = await File.ReadAllTextAsync(tempPath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal("rphand.support_bundle.v1", root.GetProperty("schema").GetString());
            Assert.Equal(HandConstants.HostVersion, root.GetProperty("host_version").GetString());
            Assert.Equal("DH116S", root.GetProperty("device_info").GetProperty("Model").GetString());
            Assert.True(root.GetProperty("capabilities").GetProperty("SupportsCanfd").GetBoolean());
            Assert.False(root.GetProperty("capabilities").GetProperty("SupportsTemperature").GetBoolean());
            Assert.Equal("Ok", root.GetProperty("state_snapshot").GetProperty("quality").GetString());
            Assert.Equal(0u, root.GetProperty("last_error").GetProperty("code").GetUInt32());
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Fact]
    public void DryRunP0ContractParity_ConnectCheckedAndMoveAndWait_MatchSpec()
    {
        using var hand = new DryRunHand();
        var opts = new TransportConnectionOptions(
            RphandBackendC.SocketCan, "vcan0", string.Empty, 0, 1, 1_000_000, 5_000_000, 0.80, 0.75, 20);

        // Enforce identity check with wrong direction -> rejected with IdentityMismatch
        hand.SetDirection("Right");
        bool mismatchOk = hand.ConnectChecked(opts, new TransportConnectFilter(
            ExpectedHandType: 2,
            ExpectedDirection: RphandDirectionC.Left,
            EnforceIdentityCheck: true));
        Assert.False(mismatchOk);
        Assert.Equal(RphandErrorCodeC.IdentityMismatch, hand.GetLastSdkError().Code);

        // Matching identity succeeds
        Assert.True(hand.ConnectChecked(opts, new TransportConnectFilter(
            ExpectedHandType: 2,
            ExpectedDirection: RphandDirectionC.Right,
            EnforceIdentityCheck: true)));
        var dev = hand.GetDeviceInfo();
        Assert.NotNull(dev);
        Assert.Equal("DH116S", dev!.Model);
        Assert.Equal(6, dev.ActiveAxes);
        Assert.Equal(11, dev.TotalDof);
        Assert.Equal(6, hand.GetJointSpecs().Count);

        Assert.True(hand.Enable(0));
        var moveRes = hand.MovePositionsAndWait([1000, 1000, 1000, 1000, 1000, 1000], new TransportMotionOptions(TimeoutMs: 2000, PositionTolerance: 100));
        Assert.Equal(RphandCommandStatusC.Reached, moveRes.Status);
        Assert.True(moveRes.Accepted);
        Assert.True(moveRes.Reached);
    }

    [Fact]
    public void ConnectChecked_ExpectedDirection_MatchesAndRejectsMismatchWithIdentityMismatch()
    {
        using var ctrl = new HandController();
        Assert.Equal(RphandBackendSupportStatusC.OfficialBaseline, ctrl.GetBackendSupportStatus("dryrun"));

        // Mismatched expected direction -> rejected with IdentityMismatch
        bool mismatchOk = ctrl.ConnectDevice(new ConnectionConfig
        {
            Backend = "dryrun",
            DryRunDirection = "Right",
            ExpectedDirection = "Left",
            EnforceIdentityCheck = true,
        });
        Assert.False(mismatchOk);
        Assert.False(ctrl.IsConnected);
        Assert.Equal(RphandErrorDomainC.Identity, ctrl.LastSdkError.Domain);
        Assert.Equal(RphandErrorCodeC.IdentityMismatch, ctrl.LastSdkError.Code);
        Assert.Contains("IdentityMismatch", ctrl.LastError, StringComparison.Ordinal);

        // Matching expected direction -> succeeds
        bool matchOk = ctrl.ConnectDevice(new ConnectionConfig
        {
            Backend = "dryrun",
            DryRunDirection = "Right",
            ExpectedDirection = "Right",
            EnforceIdentityCheck = true,
        });
        Assert.True(matchOk);
        Assert.True(ctrl.IsConnected);
        Assert.True(ctrl.LastSdkError.IsOk);
        Assert.Equal("Right", ctrl.Identity.Direction);

        // Any expected direction -> connects regardless of hand side
        bool anyOk = ctrl.ConnectDevice(new ConnectionConfig
        {
            Backend = "dryrun",
            DryRunDirection = "Left",
            ExpectedDirection = "Any",
            EnforceIdentityCheck = false,
        });
        Assert.True(anyOk);
        Assert.True(ctrl.IsConnected);
        Assert.Equal("Left", ctrl.Identity.Direction);
    }

    [Fact]
    public void DeviceInfo_Capabilities_And_JointSpecs_PopulatedOnConnect_AndClearedOnDisconnect()
    {
        using var ctrl = new HandController();
        var changedProps = new List<string>();
        ctrl.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
                changedProps.Add(e.PropertyName);
        };

        Assert.Null(ctrl.DeviceInfo);
        Assert.Null(ctrl.Capabilities);
        Assert.Empty(ctrl.JointSpecs);
        var fallbackLim = ctrl.GetAxisLimits(0);
        Assert.Equal(HandConstants.PositionMin, fallbackLim.PositionMin);
        Assert.Equal(HandConstants.PositionMax, fallbackLim.PositionMax);
        Assert.Equal(HandConstants.Dh116sAxes[0].MaxAngle, fallbackLim.MaxAngle, precision: 3);

        Assert.True(ctrl.ConnectDevice(new ConnectionConfig { Backend = "dryrun", DryRunDirection = "Right", NodeId = 3 }));

        Assert.NotNull(ctrl.DeviceInfo);
        Assert.Equal("DH116S", ctrl.DeviceInfo!.Model);
        Assert.Equal(6, ctrl.DeviceInfo.ActiveAxes);
        Assert.Equal(11, ctrl.DeviceInfo.TotalDof);
        Assert.Equal(3, ctrl.DeviceInfo.NodeId);

        Assert.NotNull(ctrl.Capabilities);
        Assert.Equal(0x3Fu, ctrl.Capabilities!.ControlModeMask);
        Assert.True(ctrl.Capabilities.SupportsCanfd);
        Assert.False(ctrl.Capabilities.SupportsForceControl);

        Assert.Equal(HandConstants.NumAxes, ctrl.JointSpecs.Count);
        var liveLim = ctrl.GetAxisLimits(0);
        Assert.Equal(ctrl.JointSpecs[0].PositionMin, liveLim.PositionMin);
        Assert.Equal(ctrl.JointSpecs[0].PositionMax, liveLim.PositionMax);
        Assert.Equal((double)ctrl.JointSpecs[0].AngleMaxDeg, liveLim.MaxAngle, precision: 3);

        Assert.Contains(nameof(HandController.DeviceInfo), changedProps);
        Assert.Contains(nameof(HandController.Capabilities), changedProps);
        Assert.Contains(nameof(HandController.JointSpecs), changedProps);

        changedProps.Clear();
        ctrl.DisconnectDevice();

        Assert.Null(ctrl.DeviceInfo);
        Assert.Null(ctrl.Capabilities);
        Assert.Empty(ctrl.JointSpecs);
        Assert.Contains(nameof(HandController.DeviceInfo), changedProps);
        Assert.Contains(nameof(HandController.Capabilities), changedProps);
        Assert.Contains(nameof(HandController.JointSpecs), changedProps);
    }

    [Fact]
    public async Task SequenceExecution_UsesMovePositionsAndWait_AndCancelsCleanlyViaCancelMotion()
    {
        using var ctrl = new HandController();
        Assert.True(ctrl.ConnectDevice(new ConnectionConfig { Backend = "dryrun", DryRunDirection = "Right" }));

        var completedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ctrl.SequenceStateChanged += (_, e) =>
        {
            if (!e.Running)
                completedTcs.TrySetResult(e.Status);
        };

        var fastSteps = new List<SequenceStep>
        {
            new() { Name = "Step1", Positions = [1200, 1200, 1200, 1200, 1200, 1200], Speed = 20000, CurrentLimit = 800, DelayMs = 60, WaitReached = true },
            new() { Name = "Step2", Positions = [200, 200, 200, 200, 200, 200], Speed = 20000, CurrentLimit = 800, DelayMs = 60, WaitReached = true },
        };

        Assert.True(ctrl.StartSequence(fastSteps, loop: false, skipOnFault: false));
        var finishedTask = await Task.WhenAny(completedTcs.Task, Task.Delay(5000));
        Assert.Same(completedTcs.Task, finishedTask);
        Assert.False(ctrl.IsSequenceRunning);
        ctrl.PollTickOnce();
        Assert.All(ctrl.LastSnapshot.Positions, p => Assert.InRange(p, 140, 260));

        // Now start a slow long-travel step and cancel mid-flight via StopSequence -> CancelMotion
        var slowSteps = new List<SequenceStep>
        {
            new() { Name = "SlowMove", Positions = [10000, 10000, 10000, 10000, 10000, 10000], Speed = 500, CurrentLimit = 800, DelayMs = 5000, WaitReached = true },
        };

        Assert.True(ctrl.StartSequence(slowSteps, loop: false, skipOnFault: false));
        Assert.True(ctrl.IsSequenceRunning);
        await Task.Delay(120);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        ctrl.StopSequence(syncTarget: true);
        sw.Stop();

        Assert.False(ctrl.IsSequenceRunning);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"StopSequence took too long: {sw.ElapsedMilliseconds} ms");

        // Wait briefly to confirm the cancelled MovePositionsAndWait exited cleanly and stopped advancing
        await Task.Delay(120);
        ctrl.PollTickOnce();
        Assert.All(ctrl.LastSnapshot.Positions, p => Assert.True(p < 9000, $"Expected cancelled motion to stop well before 10000, got {p}"));
    }

    [Fact]
    public async Task ExportSupportBundleAsync_WritesZipArchiveWithAll4Entries_AndMasksSerial()
    {
        using var ctrl = new HandController();
        Assert.True(ctrl.ConnectDevice(new ConnectionConfig
        {
            Backend = "dryrun",
            DryRunDirection = "Right",
            NodeId = 7,
            Serial = "USB-ADAPTER-987654",
        }));
        ctrl.PollTickOnce();
        ctrl.EmitLog("INFO", "ZIP bundle verification log marker RP116S-SIM-R007");

        string fullDeviceSn = ctrl.Identity.SerialNumber;
        Assert.Equal("RP116S-SIM-R007", fullDeviceSn);

        string tempZip = Path.Combine(Path.GetTempPath(), $"rphand_test_bundle_{Guid.NewGuid():N}.zip");
        try
        {
            var (ok, outPath, errMsg) = await ctrl.ExportSupportBundleAsync(tempZip, maskSerial: true);
            Assert.True(ok, errMsg);
            Assert.Equal(tempZip, outPath);
            Assert.True(File.Exists(tempZip));

            using var archive = ZipFile.OpenRead(tempZip);
            var entryNames = archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("sdk_support_bundle.json", entryNames);
            Assert.Contains("host_info.json", entryNames);
            Assert.Contains("host_recent_logs.txt", entryNames);
            Assert.Contains("bus_health_summary.json", entryNames);
            Assert.Equal(4, archive.Entries.Count);

            static string ReadEntry(ZipArchive zip, string name)
            {
                var entry = zip.GetEntry(name);
                Assert.NotNull(entry);
                using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
                return reader.ReadToEnd();
            }

            string sdkJson = ReadEntry(archive, "sdk_support_bundle.json");
            string hostInfoJson = ReadEntry(archive, "host_info.json");
            string recentLogs = ReadEntry(archive, "host_recent_logs.txt");
            string busHealthJson = ReadEntry(archive, "bus_health_summary.json");

            // Full serials must be redacted everywhere; masked forms must appear
            Assert.DoesNotContain(fullDeviceSn, sdkJson, StringComparison.Ordinal);
            Assert.Contains("***R007", sdkJson, StringComparison.Ordinal);

            Assert.DoesNotContain(fullDeviceSn, hostInfoJson, StringComparison.Ordinal);
            Assert.DoesNotContain("USB-ADAPTER-987654", hostInfoJson, StringComparison.Ordinal);
            Assert.Contains("***R007", hostInfoJson, StringComparison.Ordinal);
            Assert.Contains("***7654", hostInfoJson, StringComparison.Ordinal);

            Assert.DoesNotContain(fullDeviceSn, recentLogs, StringComparison.Ordinal);
            Assert.Contains("ZIP bundle verification log marker ***R007", recentLogs, StringComparison.Ordinal);

            using (var sdkDoc = JsonDocument.Parse(sdkJson))
                Assert.Equal("rphand.support_bundle.v1", sdkDoc.RootElement.GetProperty("schema").GetString());

            using (var hostDoc = JsonDocument.Parse(hostInfoJson))
            {
                Assert.Equal(HandConstants.HostVersion, hostDoc.RootElement.GetProperty("host_version").GetString());
                Assert.Equal(HandConstants.NumAxes, hostDoc.RootElement.GetProperty("joint_specs_count").GetInt32());
                Assert.Equal("***R007", hostDoc.RootElement.GetProperty("device_identity").GetProperty("SerialNumber").GetString());
            }

            using (var healthDoc = JsonDocument.Parse(busHealthJson))
            {
                Assert.True(healthDoc.RootElement.GetProperty("IsConnected").GetBoolean());
                Assert.True(healthDoc.RootElement.GetProperty("RxFrames").GetInt64() >= 1);
            }
        }
        finally
        {
            if (File.Exists(tempZip))
                File.Delete(tempZip);
        }
    }
}
