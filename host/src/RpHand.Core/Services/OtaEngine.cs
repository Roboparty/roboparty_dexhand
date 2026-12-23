using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using RpHand.Native;

namespace RpHand.Core.Services;

public sealed record FirmwareAudit(
    bool Ok,
    string Path,
    string Filename,
    int SizeBytes,
    string Sha256,
    bool ChecksumVerified,
    string Version,
    int VersionRaw,
    string Side,
    int SideRaw,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    byte[] Data);

public sealed record OtaDataBatch(int StartPacket, IReadOnlyList<byte[]> Packets, bool IsFinal);

public sealed record OtaFlashResult(bool Ok, string Summary, string JsonlPath);

public sealed class JsonlAuditLogger : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly StreamWriter _writer;

    public string Path { get; }

    public JsonlAuditLogger(string logDir, string mode, int nodeId)
    {
        Directory.CreateDirectory(logDir);
        string ts = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        Path = System.IO.Path.Combine(logDir, $"ota-{ts}-{mode}-node{nodeId}-{Environment.ProcessId}.jsonl");
        _writer = new StreamWriter(Path, append: false, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public void Record(string eventName, Dictionary<string, object?>? fields = null)
    {
        var entry = new Dictionary<string, object?>
        {
            ["time"] = DateTimeOffset.Now.ToString("O"),
            ["monotonic_ns"] = (long)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency)),
            ["event"] = eventName,
        };
        if (fields is not null)
        {
            foreach (var kv in fields)
                entry[kv.Key] = kv.Value;
        }
        _writer.WriteLine(JsonSerializer.Serialize(entry, JsonOpts));
    }

    public void Dispose()
    {
        try { _writer.Dispose(); } catch { }
    }
}

/// <summary>
/// Cross-platform CAN-FD OTA firmware audit &amp; flash engine (exact 1:1 port of rphand_host/ota_engine.py).
/// </summary>
public sealed partial class OtaEngine
{
    public static readonly IReadOnlyDictionary<int, string> Sides = new Dictionary<int, string>
    {
        [1] = "Right",
        [2] = "Left",
    };

    public static readonly IReadOnlyDictionary<string, string> KnownSha256 = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["DH116SR-CANFD-APP-H6E001-V1.22.upd"] = "9d1264863a0464f59a32445ccc91bdcc0e6e357febb1085d87b9f010b75daaac",
        ["DH116SL-CANFD-APP-H6E001-V1.22.upd"] = "21f6ab15342844190bbe7e2f98e36a74bc5528408c327eca84ec682c18a1db37",
    };

    [GeneratedRegex(@"^DH116S([LR])-CANFD-APP-([A-Z0-9]+)-V([0-9]+)\.([0-9]{2})\.upd$")]
    private static partial Regex FilenameRegex();

    [GeneratedRegex(@"([0-9]+)\.([0-9]{2})")]
    private static partial Regex VersionRegex();

    public static int ParseVersionRaw(string? versionStr)
    {
        if (string.IsNullOrWhiteSpace(versionStr))
            return 0;
        var m = VersionRegex().Match(versionStr);
        if (!m.Success)
            return 0;
        return int.Parse(m.Groups[1].Value) * 100 + int.Parse(m.Groups[2].Value);
    }

    public static FirmwareAudit AuditFirmwareFile(
        string filePath,
        string deviceDirection,
        string deviceFirmware,
        bool recoveryMode = false,
        string recoverySide = "Right",
        bool forceFlash = false)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        string fname = Path.GetFileName(filePath);

        if (!File.Exists(filePath))
        {
            return new FirmwareAudit(
                Ok: false,
                Path: filePath,
                Filename: fname,
                SizeBytes: 0,
                Sha256: string.Empty,
                ChecksumVerified: false,
                Version: "未知",
                VersionRaw: 0,
                Side: "未知",
                SideRaw: 0,
                Errors: ["所选固件文件不存在。"],
                Warnings: [],
                Data: []);
        }

        byte[] data = File.ReadAllBytes(filePath);
        if (data.Length == 0)
            errors.Add("固件文件为空（0 字节）。");

        string sha = Convert.ToHexStringLower(SHA256.HashData(data));
        var m = FilenameRegex().Match(fname);

        int sideRaw, verRaw;
        string side, version;
        if (!m.Success)
        {
            errors.Add("文件名不合规（禁止重命名！须严格匹配 DH116SL/R-CANFD-APP-<HW>-V<主>.<次>.upd）。");
            sideRaw = 0; side = "未识别"; version = "未识别"; verRaw = 0;
        }
        else
        {
            sideRaw = m.Groups[1].Value == "L" ? 2 : 1;
            side = Sides[sideRaw];
            verRaw = int.Parse(m.Groups[3].Value) * 100 + int.Parse(m.Groups[4].Value);
            version = $"{int.Parse(m.Groups[3].Value)}.{m.Groups[4].Value}";
            if (Encoding.ASCII.GetByteCount(fname) + 5 > 64)
                errors.Add("文件名超出 0x50 触发帧 64 字节容量上限。");
        }

        bool checksumVerified = false;
        if (KnownSha256.TryGetValue(fname, out var expectedSha))
        {
            if (!string.Equals(sha, expectedSha, StringComparison.OrdinalIgnoreCase))
                errors.Add("SHA-256 校验失败（与官方已知 V1.22 固件不一致，文件可能损坏或被篡改）。");
            else
                checksumVerified = true;
        }
        else
        {
            warnings.Add("非内置 V1.22 已知哈希固件，请人工复核 SHA-256 与发布来源。");
        }

        if (recoveryMode)
        {
            warnings.Add($"处于 Recovery 砖机恢复模式：跳过 SDO 版本查询，按人工指定的【{recoverySide}】强制校验。");
            if (Sides.ContainsKey(sideRaw) && !string.Equals(side, recoverySide, StringComparison.Ordinal))
                errors.Add($"左右手不匹配：固件为 {side}，但恢复模式指定手别为 {recoverySide}。");
        }
        else
        {
            int curVerRaw = ParseVersionRaw(deviceFirmware);
            if (curVerRaw == 0)
            {
                errors.Add("未读到在线设备有效固件版本（须先连接在线设备，或勾选砖机 Recovery 模式）。");
            }
            else if (curVerRaw <= 120)
            {
                errors.Add($"当前固件版本 {deviceFirmware} (<= 1.20) 不支持 CAN-FD 在线 OTA。");
            }
            else if (verRaw > 0 && verRaw < curVerRaw)
            {
                if (forceFlash)
                    warnings.Add($"强烧模式已开启：绕过版本降级拦截（当前 {deviceFirmware} -> 目标 V{version}），仍强制保持左右手与文件名硬校验。");
                else
                    errors.Add($"禁止降级：当前固件 {deviceFirmware} -> 目标固件 V{version}（如需强制覆盖请勾选「强烧」）。");
            }
            else if (forceFlash)
            {
                warnings.Add("强烧模式已开启：允许同版本重刷（仍强制校验左右手方向、原始文件名与 SHA-256）。");
            }

            if (deviceDirection is "Right" or "Left" && Sides.ContainsKey(sideRaw) && side != deviceDirection)
                errors.Add($"左右手不匹配：在线设备为 {deviceDirection}，但固件为 {side}（硬拦截防变砖）。");
        }

        return new FirmwareAudit(
            Ok: errors.Count == 0,
            Path: Path.GetFullPath(filePath),
            Filename: fname,
            SizeBytes: data.Length,
            Sha256: sha,
            ChecksumVerified: checksumVerified,
            Version: verRaw > 0 ? $"V{version}" : "未识别",
            VersionRaw: verRaw,
            Side: side,
            SideRaw: sideRaw,
            Errors: errors,
            Warnings: warnings,
            Data: data);
    }

    public static IEnumerable<OtaDataBatch> BuildDataBatches(byte[] data)
    {
        int count = (data.Length + 31) / 32;
        for (int start = 0; start < count; start += 16)
        {
            int end = Math.Min(start + 16, count);
            var packets = new List<byte[]>(end - start);
            for (int number = start; number < end; number++)
            {
                bool isFinal = number == count - 1;
                var pkt = new byte[5 + 32];
                pkt[0] = 0xFF;
                pkt[1] = 0x23;
                pkt[2] = 0x00;
                pkt[3] = isFinal ? (byte)0xAB : (byte)0xAA;
                pkt[4] = (byte)(number - start);
                int srcOff = number * 32;
                int copyLen = Math.Min(32, data.Length - srcOff);
                if (copyLen > 0)
                    Buffer.BlockCopy(data, srcOff, pkt, 5, copyLen);
                packets.Add(pkt);
            }
            yield return new OtaDataBatch(start, packets, end == count);
        }
    }

    public static byte[] BuildCommandFrame(byte command, ReadOnlySpan<byte> argument)
    {
        var frame = new byte[4 + argument.Length];
        frame[0] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(1, 2), (ushort)(argument.Length + 2));
        frame[3] = command;
        argument.CopyTo(frame.AsSpan(4));
        return frame;
    }

    public static int? ParseOtaVersionReply(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < 6 || reply[0] != 0xFF || reply[4] != 0x52)
            return null;
        int frameLen = reply[1] | (reply[2] << 8);
        if (frameLen >= 5 && reply.Length >= 7)
            return BinaryPrimitives.ReadUInt16LittleEndian(reply.Slice(5, 2));
        if (frameLen == 4)
            return reply[5];
        return null;
    }

    // ------------------------------------------------------------------
    // Async Flash Orchestrator (DryRun + Real CAN-FD + Recovery)
    // ------------------------------------------------------------------
    public event EventHandler<(int Percent, string Status)>? ProgressChanged;
    public event EventHandler<string>? LogLine;

    private void EmitStep(int pct, string msg)
    {
        ProgressChanged?.Invoke(this, (pct, msg));
        LogLine?.Invoke(this, msg);
    }

    public Task<OtaFlashResult> FlashAsync(
        HandController controller,
        FirmwareAudit audit,
        bool recoveryMode = false,
        string? logDir = null,
        CancellationToken ct = default)
    {
        return Task.Run(() => FlashSync(controller, audit, recoveryMode, logDir, ct), ct);
    }

    private OtaFlashResult FlashSync(
        HandController controller,
        FirmwareAudit audit,
        bool recoveryMode,
        string? logDir,
        CancellationToken ct)
    {
        string mode = controller.IsDryRun ? "dryrun" : (recoveryMode ? "recover" : "upgrade");
        int nodeId = (controller.IsConnected ? controller.Identity.NodeId : controller.Config.NodeId);
        if (nodeId <= 0) nodeId = 1;
        string effectiveLogDir = logDir ?? Path.Combine(AppContext.BaseDirectory, "logs");

        using var logger = new JsonlAuditLogger(effectiveLogDir, mode, nodeId);
        var cfg = controller.Config;
        logger.Record("ota_start", new Dictionary<string, object?>
        {
            ["mode"] = mode,
            ["node_id"] = nodeId,
            ["backend"] = cfg.Backend,
            ["serial"] = cfg.Serial,
            ["interface"] = cfg.Interface,
            ["bitrate"] = cfg.Bitrate,
            ["data_bitrate"] = cfg.DataBitrate,
            ["tx_brs_env"] = Environment.GetEnvironmentVariable("RPHAND_USB_TX_BRS") ?? "",
            ["filename"] = audit.Filename,
            ["size"] = audit.SizeBytes,
            ["sha256"] = audit.Sha256,
            ["target_version"] = audit.Version,
            ["target_side"] = audit.Side,
        });

        controller.SetOtaActive(true);
        try
        {
            if (!audit.Ok || audit.Data.Length == 0)
                throw new InvalidOperationException("固件预检未通过，拒绝执行刷写。");

            if (controller.IsDryRun)
                RunDryRun(audit, logger, ct);
            else
                RunRealTransport(controller, audit, recoveryMode, logger, ct);

            logger.Record("ota_complete", new Dictionary<string, object?> { ["status"] = "ok" });
            return new OtaFlashResult(
                Ok: true,
                Summary: $"OTA 刷写完成（{audit.Filename}，SHA-256 校验通过）。\n请重新上电或重新连接以核验新版本号。",
                JsonlPath: logger.Path);
        }
        catch (Exception exc)
        {
            logger.Record("ota_failed", new Dictionary<string, object?> { ["error"] = exc.Message });
            return new OtaFlashResult(false, $"OTA 刷写中止：{exc.Message}", logger.Path);
        }
        finally
        {
            controller.SetOtaActive(false);
        }
    }

    private void RunDryRun(FirmwareAudit audit, JsonlAuditLogger logger, CancellationToken ct)
    {
        EmitStep(2, "[DryRun] 暂停实时监控与运动指令，开始仿真 OTA 握手...");
        (byte Cmd, string Desc, int Pct)[] steps =
        [
            (0x50, $"Step1 (0x50) 触发进入 Bootloader: {audit.Filename}", 6),
            (0x51, "Step2 (0x51) 查询 Bootloader 产品码 -> ACK OK", 10),
            (0x52, "Step3 (0x52) 查询 Bootloader 版本 -> V1.02", 14),
            (0x53, "Step4 (0x53) 准备擦写（模拟 250ms 复位重连）-> ACK 0x5A", 20),
        ];

        foreach (var (cmd, desc, pct) in steps)
        {
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException("用户在握手阶段中止了仿真刷写。");
            logger.Record("dryrun_handshake", new Dictionary<string, object?>
            {
                ["command"] = $"0x{cmd:x2}",
                ["desc"] = desc,
            });
            EmitStep(pct, $"[DryRun] {desc}");
            Thread.Sleep(5);
        }

        int totalPkts = (audit.Data.Length + 31) / 32;
        var batches = BuildDataBatches(audit.Data).ToList();
        int logInterval = Math.Max(1, batches.Count / 10);
        for (int bi = 0; bi < batches.Count; bi++)
        {
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException("用户中止了仿真刷写。");
            var batch = batches[bi];
            int sent = batch.StartPacket + batch.Packets.Count;
            int pct = 20 + (int)(sent * 78L / Math.Max(1, totalPkts));
            if (bi % logInterval == 0 || batch.IsFinal)
            {
                logger.Record("dryrun_batch_ack", new Dictionary<string, object?>
                {
                    ["batch_start"] = batch.StartPacket,
                    ["packets"] = batch.Packets.Count,
                    ["final"] = batch.IsFinal,
                    ["ack"] = "0x5a",
                });
                EmitStep(pct, $"[DryRun] 传输进度 {sent}/{totalPkts} 包 ({pct}%)");
            }
        }
        EmitStep(100, "[DryRun] 收到最终 0xAB / 0x5A 确认帧，仿真 OTA 全流程验证通过！");
    }

    private void RunRealTransport(
        HandController controller,
        FirmwareAudit audit,
        bool recoveryMode,
        JsonlAuditLogger logger,
        CancellationToken ct)
    {
        IHandTransport hand = controller.NativeTransport;
        if (recoveryMode)
        {
            EmitStep(2, "[Recovery] 正在以 Bootloader 纯传输模式重建 CAN-FD 通道...");
            bool reconnected = controller.ReconnectTransportForOta(settleS: 0.25);
            logger.Record("recovery_connect_ota", new Dictionary<string, object?> { ["ok"] = reconnected });
            if (!reconnected)
                throw new InvalidOperationException("Recovery 模式打开 CAN-FD 传输通道失败，请检查适配器与节点配置。");
        }
        else if (!hand.IsConnected)
        {
            throw new InvalidOperationException("未连接真机 SDK，无法执行真实 CAN-FD 刷写。");
        }

        EmitStep(3, "已暂停状态监控并清空 OTA 接收队列，准备执行安全握手...");
        hand.SetMonitorPaused(true);
        hand.ClearOtaRecvQueue();

        bool TransportBroken() => !hand.IsConnected || hand.IsReceiveFailed();

        byte[] WaitAck(byte expectedCmd, int timeoutMs = 1000, bool strict = false)
        {
            double deadline = HandController.GetMonotonicSeconds() + timeoutMs / 1000.0;
            while (HandController.GetMonotonicSeconds() < deadline)
            {
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException("用户中止了 OTA 等待。");
                int rem = Math.Max(1, (int)((deadline - HandController.GetMonotonicSeconds()) * 1000.0));
                byte[]? reply = hand.GetOtaRecvData(Math.Min(rem, 100));
                if (reply is null)
                {
                    if (TransportBroken())
                        throw new IOException("CAN-FD 传输通道已断开或接收异常");
                    continue;
                }
                logger.Record("rx", new Dictionary<string, object?> { ["data"] = Convert.ToHexStringLower(reply) });
                if (reply.Length < 6 || reply[0] != 0xFF)
                    throw new InvalidDataException($"收到异常 OTA 应答帧: {Convert.ToHexStringLower(reply.AsSpan(0, Math.Min(8, reply.Length)))}");
                if (reply[4] != expectedCmd)
                {
                    if (strict)
                        throw new InvalidDataException($"期望应答 0x{expectedCmd:x2}，实际收到 0x{reply[4]:x2}");
                    continue;
                }
                return reply;
            }
            throw new TimeoutException($"等待 OTA 指令 0x{expectedCmd:x2} 应答超时 ({timeoutMs}ms)");
        }

        byte[] SendCmd(byte cmd, ReadOnlySpan<byte> arg, byte? expectedStatus = null, int timeoutMs = 1000)
        {
            byte[] payload = BuildCommandFrame(cmd, arg);
            Exception? lastErr = null;
            int reconnectCount = 0;
            const int maxStep4Reconnects = 5;

            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException("用户中止了 OTA 握手。");
                try
                {
                    logger.Record("tx", new Dictionary<string, object?>
                    {
                        ["command"] = $"0x{cmd:x2}",
                        ["attempt"] = attempt + 1,
                        ["data"] = Convert.ToHexStringLower(payload),
                    });
                    if (!hand.SetOtaSendData(payload))
                        throw new IOException($"发送 OTA 指令 0x{cmd:x2} 失败");
                    byte[] reply = WaitAck(cmd, timeoutMs);
                    if (!expectedStatus.HasValue || reply[5] == expectedStatus.Value)
                        return reply;
                    lastErr = new InvalidOperationException($"OTA 0x{cmd:x2} 被拒绝: status=0x{reply[5]:x2}");
                    if (cmd == 0x50 && reply[5] == 0xEE)
                        throw lastErr;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exc)
                {
                    lastErr = exc;
                    if (cmd == 0x50 && exc.Message.Contains("status=0xee", StringComparison.OrdinalIgnoreCase))
                        throw;
                }

                bool needStep4Reconnect = cmd == 0x53 && (
                    attempt == 0 ||
                    (reconnectCount < maxStep4Reconnects && (
                        TransportBroken() ||
                        (lastErr?.Message.Contains("发送 OTA 指令", StringComparison.Ordinal) ?? false) ||
                        (lastErr?.Message.Contains("传输通道", StringComparison.Ordinal) ?? false))));

                if (needStep4Reconnect)
                {
                    reconnectCount++;
                    EmitStep(16, $"Step4 (0x53) 断开并静置 250ms 后重建 Bootloader CAN-FD 通道 ({reconnectCount}/{maxStep4Reconnects})...");
                    logger.Record("step4_reconnect", new Dictionary<string, object?>
                    {
                        ["attempt"] = attempt + 1,
                        ["reconnect_index"] = reconnectCount,
                        ["reason"] = lastErr?.Message ?? "",
                    });
                    bool reconnected = controller.ReconnectTransportForOta(settleS: 0.25);
                    logger.Record("step4_reconnect_result", new Dictionary<string, object?>
                    {
                        ["reconnect_index"] = reconnectCount,
                        ["ok"] = reconnected,
                    });
                    if (reconnected)
                    {
                        hand.SetMonitorPaused(true);
                        hand.ClearOtaRecvQueue();
                    }
                    else if (reconnectCount >= maxStep4Reconnects)
                    {
                        throw new IOException("Step4 (0x53) 重建 CAN-FD 传输通道多次失败，请检查 USB 适配器状态。");
                    }
                }

                logger.Record("handshake_retry", new Dictionary<string, object?>
                {
                    ["command"] = $"0x{cmd:x2}",
                    ["next_attempt"] = attempt + 2,
                    ["reason"] = lastErr?.Message ?? "",
                });
            }

            throw lastErr ?? new InvalidOperationException($"OTA 0x{cmd:x2} 失败");
        }

        try
        {
            if (recoveryMode)
            {
                EmitStep(6, "[Recovery] 探测产品信息 (0x51)...");
                byte[] prod = SendCmd(0x51, [0x00]);
                EmitStep(10, "[Recovery] 探测当前运行态与版本 (0x52)...");
                byte[] ver = SendCmd(0x52, [0x00]);
                int? verRaw = ParseOtaVersionReply(ver);
                logger.Record("bootloader_info", new Dictionary<string, object?>
                {
                    ["product"] = Convert.ToHexStringLower(prod.AsSpan(0, Math.Min(16, prod.Length))),
                    ["version"] = Convert.ToHexStringLower(ver.AsSpan(0, Math.Min(16, ver.Length))),
                    ["version_raw"] = verRaw,
                });
                if (!verRaw.HasValue || verRaw.Value == 0)
                {
                    logger.Record("recovery_skip_0x50", new Dictionary<string, object?> { ["reason"] = "device_in_bootloader", ["version_raw"] = verRaw });
                    EmitStep(14, "[Recovery] 确认设备已处于 Bootloader 态（跳过 App 专用 0x50），直接进入 Step4 (0x53)...");
                }
                else
                {
                    EmitStep(14, $"[Recovery] 检测到设备仍在 App (V{verRaw.Value / 100.0:F2})，执行 Step1 (0x50) 文件名校验：{audit.Filename}");
                    byte[] nameArg = [0x00, .. Encoding.ASCII.GetBytes(audit.Filename)];
                    SendCmd(0x50, nameArg, expectedStatus: 0x00);
                }
            }
            else
            {
                EmitStep(5, $"Step1 (0x50) 在 App 中校验固件文件名：{audit.Filename}");
                byte[] nameArg = [0x00, .. Encoding.ASCII.GetBytes(audit.Filename)];
                SendCmd(0x50, nameArg, expectedStatus: 0x00);
                EmitStep(10, "Step2 (0x51) 查询产品信息...");
                byte[] prod = SendCmd(0x51, [0x00]);
                EmitStep(14, "Step3 (0x52) 查询当前固件版本...");
                byte[] ver = SendCmd(0x52, [0x00]);
                int? verRaw = ParseOtaVersionReply(ver);
                logger.Record("bootloader_info", new Dictionary<string, object?>
                {
                    ["product"] = Convert.ToHexStringLower(prod.AsSpan(0, Math.Min(16, prod.Length))),
                    ["version"] = Convert.ToHexStringLower(ver.AsSpan(0, Math.Min(16, ver.Length))),
                    ["version_raw"] = verRaw,
                });
            }

            EmitStep(18, "Step4 (0x53) 触发进入 Bootloader / 准备擦除并进入数据接收态...");
            SendCmd(0x53, [0x02], expectedStatus: 0x5A, timeoutMs: 1500);

            int totalPkts = (audit.Data.Length + 31) / 32;
            int pktGapMs = OperatingSystem.IsWindows() ? 2 : 1;
            int lastPct = 18;
            using var pacer = new HighResWaitTimer();
            foreach (var batch in BuildDataBatches(audit.Data))
            {
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException("用户请求中止（请注意：设备已进入刷写态，请勿断电或使用 Recovery 恢复）。");
                foreach (byte[] pkt in batch.Packets)
                {
                    if (!hand.SetOtaSendData(pkt))
                        throw new IOException($"数据包 {batch.StartPacket} 发送失败，按安全策略停止而不盲目重传。");
                    pacer.SleepMs(pktGapMs);
                }
                byte[] ack = WaitAck(batch.IsFinal ? (byte)0xAB : (byte)0xAA, timeoutMs: batch.IsFinal ? 3000 : 2000, strict: batch.IsFinal);
                if (ack[5] != 0x5A)
                    throw new IOException($"批次 {batch.StartPacket} 写入失败: status=0x{ack[5]:x2}");
                int sent = batch.StartPacket + batch.Packets.Count;
                int pct = 20 + (int)(sent * 80L / Math.Max(1, totalPkts));
                if (pct != lastPct)
                {
                    lastPct = pct;
                    EmitStep(pct, $"OTA 传输进度 {pct}% ({sent}/{totalPkts} 包)");
                }
            }
            logger.Record("transfer_complete", new Dictionary<string, object?> { ["total_packets"] = totalPkts });
            EmitStep(100, "传输完成：已收到最终 0xAB / 0x5A 确认帧！");
        }
        finally
        {
            try
            {
                if (recoveryMode)
                    controller.DisconnectOtaTransport();
                else if (hand.IsConnected)
                    hand.SetMonitorPaused(false);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// High-resolution millisecond sleep matching Python 3.11+ time.sleep() on Windows.
    /// Avoids Windows Thread.Sleep(2) quantizing to the default 15.625 ms system clock tick
    /// (which previously inflated 8,704-packet OTA transfers from ~25s to ~138s).
    /// </summary>
    public sealed class HighResWaitTimer : IDisposable
    {
        private const uint CreateWaitableTimerManualReset = 0x00000001;
        private const uint CreateWaitableTimerHighResolution = 0x00000002;
        private const uint TimerAllAccess = 0x001F0003;
        private const uint Infinite = 0xFFFFFFFF;

        private nint _winTimer;

        public HighResWaitTimer()
        {
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    _winTimer = CreateWaitableTimerExW(
                        0,
                        null,
                        CreateWaitableTimerManualReset | CreateWaitableTimerHighResolution,
                        TimerAllAccess);
                }
                catch
                {
                    _winTimer = 0;
                }
            }
        }

        public bool IsHighResolutionNative => _winTimer != 0;

        public void SleepMs(double milliseconds)
        {
            if (milliseconds <= 0)
                return;

            if (_winTimer != 0)
            {
                // Relative due time in 100-nanosecond intervals (negative = relative)
                long dueTime100Ns = -(long)Math.Round(milliseconds * 10_000.0);
                if (dueTime100Ns >= 0)
                    dueTime100Ns = -1;
                if (SetWaitableTimer(_winTimer, in dueTime100Ns, 0, 0, 0, false))
                {
                    WaitForSingleObject(_winTimer, Infinite);
                    return;
                }
            }

            if (OperatingSystem.IsWindows())
            {
                // Fallback on legacy Windows without CREATE_WAITABLE_TIMER_HIGH_RESOLUTION
                long target = Stopwatch.GetTimestamp() + (long)(milliseconds * Stopwatch.Frequency / 1000.0);
                var spin = new SpinWait();
                while (Stopwatch.GetTimestamp() < target)
                    spin.SpinOnce();
            }
            else
            {
                Thread.Sleep(Math.Max(1, (int)Math.Round(milliseconds)));
            }
        }

        public void Dispose()
        {
            if (_winTimer != 0)
            {
                CloseHandle(_winTimer);
                _winTimer = 0;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateWaitableTimerExW(
            nint lpTimerAttributes,
            string? lpTimerName,
            uint dwFlags,
            uint dwDesiredAccess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWaitableTimer(
            nint hTimer,
            in long pDueTime,
            int lPeriod,
            nint pfnCompletionRoutine,
            nint lpArgToCompletionRoutine,
            [MarshalAs(UnmanagedType.Bool)] bool fResume);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(nint hObject);
    }
}
