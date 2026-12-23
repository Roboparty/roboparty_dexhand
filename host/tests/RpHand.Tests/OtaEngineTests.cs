using RpHand.Core.Models;
using RpHand.Core.Services;
using RpHand.Native;
using Xunit;

namespace RpHand.Tests;

public class OtaEngineTests
{
    private static string? FindRealFirmwareFile(string filename)
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            string monoCand = Path.Combine(dir, "firmware", filename);
            if (File.Exists(monoCand))
                return monoCand;
            string cand = Path.Combine(dir, "repository", "roboparty_dexhand", "firmware", filename);
            if (File.Exists(cand))
                return cand;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    [Fact]
    public void AuditRealV122Firmware_VerifiesKnownSha256AndRejectsWrongSideOrDowngrade()
    {
        string? fwPath = FindRealFirmwareFile("DH116SR-CANFD-APP-H6E001-V1.22.upd");
        Assert.NotNull(fwPath);

        // Valid upgrade Right V1.21 -> V1.22
        var okAudit = OtaEngine.AuditFirmwareFile(fwPath!, deviceDirection: "Right", deviceFirmware: "1.21");
        Assert.True(okAudit.Ok, string.Join("; ", okAudit.Errors));
        Assert.True(okAudit.ChecksumVerified);
        Assert.Equal(OtaEngine.KnownSha256["DH116SR-CANFD-APP-H6E001-V1.22.upd"], okAudit.Sha256);
        Assert.Equal("Right", okAudit.Side);
        Assert.Equal(122, okAudit.VersionRaw);

        // Wrong hand side MUST fail (hard gate)
        var wrongSide = OtaEngine.AuditFirmwareFile(fwPath!, deviceDirection: "Left", deviceFirmware: "1.21");
        Assert.False(wrongSide.Ok);
        Assert.Contains(wrongSide.Errors, e => e.Contains("左右手不匹配"));

        // FW <= 1.20 MUST fail
        var oldFw = OtaEngine.AuditFirmwareFile(fwPath!, deviceDirection: "Right", deviceFirmware: "1.20");
        Assert.False(oldFw.Ok);
        Assert.Contains(oldFw.Errors, e => e.Contains("<= 1.20"));

        // Downgrade V1.25 -> V1.22 blocked unless forceFlash=true
        var downgradeBlocked = OtaEngine.AuditFirmwareFile(fwPath!, deviceDirection: "Right", deviceFirmware: "1.25", forceFlash: false);
        Assert.False(downgradeBlocked.Ok);
        Assert.Contains(downgradeBlocked.Errors, e => e.Contains("禁止降级"));

        var downgradeForced = OtaEngine.AuditFirmwareFile(fwPath!, deviceDirection: "Right", deviceFirmware: "1.25", forceFlash: true);
        Assert.True(downgradeForced.Ok);
        Assert.Contains(downgradeForced.Warnings, w => w.Contains("强烧模式"));

        // Recovery mode skips online FW check but STILL enforces hand side!
        var recOk = OtaEngine.AuditFirmwareFile(fwPath!, deviceDirection: "--", deviceFirmware: "--", recoveryMode: true, recoverySide: "Right");
        Assert.True(recOk.Ok);
        var recWrong = OtaEngine.AuditFirmwareFile(fwPath!, deviceDirection: "--", deviceFirmware: "--", recoveryMode: true, recoverySide: "Left");
        Assert.False(recWrong.Ok);
    }

    [Fact]
    public void BuildDataBatches_SplitsInto16Packet32ByteBatchesWith0xAAAndFinal0xAB()
    {
        byte[] payload = new byte[32 * 17 + 5]; // 18 packets -> 2 batches (16 + 2)
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i & 0xFF);

        var batches = OtaEngine.BuildDataBatches(payload).ToList();
        Assert.Equal(2, batches.Count);
        Assert.Equal(16, batches[0].Packets.Count);
        Assert.False(batches[0].IsFinal);
        Assert.Equal(0xAA, batches[0].Packets[0][3]);
        Assert.Equal(0, batches[0].Packets[0][4]);
        Assert.Equal(15, batches[0].Packets[15][4]);

        Assert.Equal(2, batches[1].Packets.Count);
        Assert.True(batches[1].IsFinal);
        Assert.Equal(0xAA, batches[1].Packets[0][3]);
        Assert.Equal(0xAB, batches[1].Packets[1][3]);
        Assert.Equal(37, batches[1].Packets[1].Length);
    }

    [Fact]
    public async Task DryRunFlash_Completes100PercentAndWritesJsonlAuditLog()
    {
        string? fwPath = FindRealFirmwareFile("DH116SR-CANFD-APP-H6E001-V1.22.upd");
        Assert.NotNull(fwPath);

        using var ctrl = new HandController();
        Assert.True(ctrl.ConnectDevice(new ConnectionConfig { Backend = "dryrun", DryRunDirection = "Right" }));

        var audit = OtaEngine.AuditFirmwareFile(fwPath!, "Right", "1.22");
        Assert.True(audit.Ok);

        string tempLogDir = Path.Combine(Path.GetTempPath(), $"rphand_ota_test_{Guid.NewGuid():N}");
        try
        {
            var engine = new OtaEngine();
            int lastPct = 0;
            engine.ProgressChanged += (_, e) => lastPct = e.Percent;

            var res = await engine.FlashAsync(ctrl, audit, recoveryMode: false, logDir: tempLogDir);
            Assert.True(res.Ok, res.Summary);
            Assert.Equal(100, lastPct);
            Assert.True(File.Exists(res.JsonlPath));

            string jsonl = await File.ReadAllTextAsync(res.JsonlPath);
            Assert.Contains("\"event\":\"ota_start\"", jsonl);
            Assert.Contains("\"event\":\"ota_complete\"", jsonl);
            Assert.Contains(audit.Sha256, jsonl);
        }
        finally
        {
            if (Directory.Exists(tempLogDir))
                Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Fact]
    public async Task RecoveryMode_WithMockBootloaderTransport_Skips0x50AndCompletesFlash()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"rphand_ota_rec_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeUpd = Path.Combine(tempDir, "DH116SR-CANFD-APP-H6E001-V1.23.upd");
            await File.WriteAllBytesAsync(fakeUpd, Enumerable.Range(0, 128).Select(i => (byte)i).ToArray());

            var audit = OtaEngine.AuditFirmwareFile(fakeUpd, "--", "--", recoveryMode: true, recoverySide: "Right");
            Assert.True(audit.Ok);

            using var mock = new MockBootloaderTransport();
            using var ctrl = new HandController(nativeTransport: mock);
            ctrl.Config.Backend = "gsusb";

            var engine = new OtaEngine();
            var res = await engine.FlashAsync(ctrl, audit, recoveryMode: true, logDir: tempDir);
            Assert.True(res.Ok, res.Summary);
            Assert.DoesNotContain((byte)0x50, mock.SentCommands);
            Assert.Contains((byte)0x51, mock.SentCommands);
            Assert.Contains((byte)0x52, mock.SentCommands);
            Assert.Contains((byte)0x53, mock.SentCommands);
            Assert.Contains((byte)0xAB, mock.SentCommands);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class MockBootloaderTransport : IHandTransport
    {
        private readonly Queue<byte[]> _rx = new();
        public List<byte> SentCommands { get; } = [];
        public bool IsDryRun => false;
        public bool IsConnected { get; private set; }

        public bool Connect(TransportConnectionOptions options) { IsConnected = true; return true; }
        public bool ConnectChecked(TransportConnectionOptions options, TransportConnectFilter? filter = null) => Connect(options);
        public bool ConnectOta(TransportConnectionOptions options) { IsConnected = true; return true; }
        public void Disconnect() { IsConnected = false; }
        public void PrepareDisconnect() { }
        public RphandLifecycleStateC GetLifecycleState() => IsConnected ? RphandLifecycleStateC.EnabledIdle : RphandLifecycleStateC.Disconnected;
        public TransportSdkError GetLastSdkError() => TransportSdkError.Ok;
        public bool Enable(int axisId = 0) => true;
        public bool Disable(int axisId = 0) => true;
        public bool Stop(int axisId = 0) => true;
        public bool EStop(int axisId = 0) => true;
        public bool ClearEStop(int axisId = 0) => true;
        public bool Home(int axisId = 0) => true;
        public bool ClearFaults(int axisId = 0) => true;
        public bool SetControlMode(int axisId, int mode) => true;
        public int? GetControlMode(int axisId) => 0;
        public bool SetPositions(ReadOnlySpan<int> positions) => true;
        public bool SetPosition(int axisId, int position) => true;
        public bool SetAngles(ReadOnlySpan<float> angles) => true;
        public bool SetAngle(int axisId, float angle) => true;
        public bool SetTargetPosition(int axisId, int position) => true;
        public bool SetTargetAngle(int axisId, float angle) => true;
        public bool MoveMotors(int axisId = 0) => true;
        public TransportCommandResult MovePositionsAndWait(ReadOnlySpan<int> positions, TransportMotionOptions? options = null) =>
            new(1, 0, 0, 0, RphandCommandStatusC.Reached, 0, true, true, true, TransportSdkError.Ok);
        public TransportCommandResult MovePositionAndWait(int axisId, int position, TransportMotionOptions? options = null) =>
            new(1, 0, 0, 0, RphandCommandStatusC.Reached, 0, true, true, true, TransportSdkError.Ok);
        public TransportCommandResult MoveAnglesAndWait(ReadOnlySpan<float> angles, TransportMotionOptions? options = null) =>
            new(1, 0, 0, 0, RphandCommandStatusC.Reached, 0, true, true, true, TransportSdkError.Ok);
        public TransportCommandResult MoveAngleAndWait(int axisId, float angle, TransportMotionOptions? options = null) =>
            new(1, 0, 0, 0, RphandCommandStatusC.Reached, 0, true, true, true, TransportSdkError.Ok);
        public TransportCommandResult WaitReached(ReadOnlySpan<int> targetPositions, TransportMotionOptions? options = null) =>
            new(1, 0, 0, 0, RphandCommandStatusC.Reached, 0, true, true, true, TransportSdkError.Ok);
        public bool CancelMotion() => true;
        public bool SetSpeed(int speed) => true;
        public bool SetCurrentLimit(int currentMa) => true;
        public bool SetPositionVelocity(int axisId, int velocity) => true;
        public bool SetMaxCurrent(int axisId, int currentMa) => true;
        public bool ApplyMotionParams(int axisId = 0) => true;
        public bool ResendConfig() => true;
        public TransportHandState GetState() => new(new int[6], new double[6], new int[6], new int[6], new bool[6], new bool[6], new bool[6], new bool[6], new byte[6], new int[6], true);
        public TransportStateSnapshot GetStateSnapshot() => new(GetState(), 0, 1, 1, 0, RphandStateQualityC.Ok, new bool[6], new bool[6], false, new float[6]);
        public int DrainFeedbackSamples(List<TransportHandSample> destination) { destination.Clear(); return 0; }
        public bool SetFeedbackDivider(int divider) => true;
        public int GetFeedbackDivider() => 20;
        public TransportDeviceInfo? GetDeviceInfo() => null;
        public TransportCapabilities? GetCapabilities() => null;
        public IReadOnlyList<TransportJointSpec> GetJointSpecs() => [];
        public int? GetHandType() => 2;
        public TransportDofInfo? GetDof() => new(11, 6);
        public RphandDirectionC GetHandDirection() => RphandDirectionC.Right;
        public string? GetFirmwareVersion() => "1.22";
        public string? GetSerialNumber() => "SN-MOCK";
        public int? GetCanNodeId() => 1;
        public TransportAngleLimits? GetAngleLimits(int axisId) => new(0, 72);
        public int? GetPositionVelocity(int axisId) => 10000;
        public int? GetMaxCurrent(int axisId) => 800;
        public bool? GetSafeCurrentEnable() => true;
        public bool SetSafeCurrentEnable(bool enabled) => true;
        public TransportSdoValue ReadSdo(ushort index, byte subindex, int timeoutMs = 200) => new(true, 122, 0);
        public TransportSdoValue WriteSdo(ushort index, byte subindex, uint value, int byteSize = 2, int timeoutMs = 200) => new(true, value, 0);
        public bool SaveSdo() => true;
        public bool SetMonitorPaused(bool paused) => true;
        public bool IsMonitorPaused() => true;
        public bool IsReceiveFailed() => false;
        public void ClearOtaRecvQueue() => _rx.Clear();
        public bool ExportSupportBundle(string outputPath) => false;
        public string BuildSupportBundleJson() => "{}";

        public bool SetOtaSendData(ReadOnlySpan<byte> data)
        {
            if (data.Length < 4 || data[0] != 0xFF) return false;
            byte cmd = data[3];
            SentCommands.Add(cmd);
            if (cmd == 0x51)
                _rx.Enqueue([0xFF, 0x04, 0x00, 0x00, 0x51, 0x00]);
            else if (cmd == 0x52)
                _rx.Enqueue([0xFF, 0x04, 0x00, 0x00, 0x52, 0x00]); // Bootloader reports ver=0
            else if (cmd == 0x53)
                _rx.Enqueue([0xFF, 0x04, 0x00, 0x00, 0x53, 0x5A]);
            else if (cmd == 0xAB)
                _rx.Enqueue([0xFF, 0x04, 0x00, 0x00, 0xAB, 0x5A]);
            return true;
        }

        public byte[]? GetOtaRecvData(int timeoutMs = 500) => _rx.Count > 0 ? _rx.Dequeue() : null;
        public void Dispose() { }
    }

    [Fact]
    public void HighResWaitTimer_SixteenTwoMsWaits_DoesNotQuantizeTo15MsTick()
    {
        using var timer = new OtaEngine.HighResWaitTimer();
        if (OperatingSystem.IsWindows())
            Assert.True(timer.IsHighResolutionNative);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 16; i++)
            timer.SleepMs(2);
        sw.Stop();

        // 16 x 2ms should take ~32..60ms, NOT ~250ms (16 x 15.625ms Windows default tick)
        Assert.InRange(sw.Elapsed.TotalMilliseconds, 20.0, 120.0);
    }
}
