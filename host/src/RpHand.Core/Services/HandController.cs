using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Native;

namespace RpHand.Core.Services;

public sealed record LogEntryEventArgs(string Timestamp, string Level, string Message);
public sealed record LinkStateChangedEventArgs(string State, string Detail);
public sealed record GestureStateChangedEventArgs(bool Running, string Description);
public sealed record SequenceStateChangedEventArgs(bool Running, int CurrentStepIndex, string Status);

/// <summary>
/// Application-level controller mediating UI panels, native <see cref="IHandTransport"/>, DryRunHand,
/// gestures, teach sequences, Vision Teleop safety gate, and CAN-FD Bus Health diagnostics.
/// Zero Qt dependencies; uses standard C# events + INotifyPropertyChanged + PeriodicTimer (20ms).
/// </summary>
public sealed class HandController : INotifyPropertyChanged, IDisposable
{
    public const int UiDrainIntervalMs = 20;      // 50 Hz drain cadence
    public const double LinkLostDebounceS = 0.50; // 500 ms continuous invalid feedback -> link_lost
    public const int MaxRecentLogEntries = 500;

    private readonly IHandTransport _nativeTransport;
    private readonly DryRunHand _dryRun;
    private readonly AxisStallDetector _stallDetector = new(HandConstants.NumAxes);
    private readonly LocalizationService _i18n;
    private readonly object _healthLock = new();
    private readonly object _stateLock = new();
    private readonly object _logLock = new();
    private readonly Queue<string> _recentLogs = new(MaxRecentLogEntries);
    private readonly List<TransportHandSample> _drainScratch = new(64);

    private IHandTransport _activeTransport;
    private ConnectionConfig _config = new();
    private DeviceIdentity _identity = new();
    private HandSnapshot _lastSnapshot = new();
    private int[] _targetPositions = new int[HandConstants.NumAxes];
    private int _speed = HandConstants.DefaultSpeed;
    private int _currentLimit = HandConstants.DefaultCurrentLimit;
    private int _controlMode;
    private bool _angleConversion = true;
    private bool _safeCurrentEnable = true;
    private bool _estopActive;
    private string _controlSource = "manual";
    private string _lastError = string.Empty;
    private TransportSdkError _lastSdkError = TransportSdkError.Ok;
    private bool _frameCaptureEnabled;
    private bool _frameLogEnabled = true;
    private double _frameT0 = GetMonotonicSeconds();
    private string _linkState = "disconnected"; // disconnected | online | link_lost | disconnecting | reconnecting
    private double? _feedbackLostSince;
    private double _autoRecoverCooldownUntil;
    private int? _effectiveFeedbackDivider;
    private int? _sdoPeriodRaw;
    private bool _otaActive;
    private double _lastTeleopTxT;
    private readonly double _teleopMinIntervalS = 1.0 / 30.0;
    private BusHealthCounters _healthCounters = MakeEmptyHealthCounters();
    private int[] _prevFaultCodes = new int[HandConstants.NumAxes];

    private int _sampleCount;
    private double _hzWindowStart = GetMonotonicSeconds();
    private double _measuredHz;

    // Background 20ms poll loop (PeriodicTimer)
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;

    // Non-blocking gesture runner
    private CancellationTokenSource? _gestureCts;
    private PresetGesture? _activeGesture;

    // Non-blocking sequence runner
    private CancellationTokenSource? _sequenceCts;
    private bool _sequenceRunning;

    private bool _disposed;

    public HandController(
        IHandTransport? nativeTransport = null,
        DryRunHand? dryRun = null,
        LocalizationService? localization = null)
    {
        _nativeTransport = nativeTransport ?? new NativeHandClient();
        _dryRun = dryRun ?? new DryRunHand();
        _activeTransport = _dryRun;
        _i18n = localization ?? LocalizationService.Instance;
    }

    public static double GetMonotonicSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    // ------------------------------------------------------------------
    // Events & INotifyPropertyChanged
    // ------------------------------------------------------------------
    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<DeviceIdentity>? ConnectionChanged;
    public event EventHandler<LinkStateChangedEventArgs>? LinkStateChanged;
    public event EventHandler<HandSnapshot>? StateUpdated;
    public event EventHandler<IReadOnlyList<HandSnapshot>>? SamplesAcquired;
    public event EventHandler<LogEntryEventArgs>? LogEmitted;
    public event EventHandler<bool>? EStopChanged;
    public event EventHandler<GestureStateChangedEventArgs>? GestureStateChanged;
    public event EventHandler<SequenceStateChangedEventArgs>? SequenceStateChanged;
    public event EventHandler<(int AxisIdx, int TargetPos)>? TargetPositionSynced;
    public event EventHandler<string>? ControlPreempted;
    public event EventHandler<FrameRecord>? FrameRecorded;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ------------------------------------------------------------------
    // Properties & Introspection
    // ------------------------------------------------------------------
    public bool SdkAvailable => !_nativeTransport.IsDryRun &&
                                (_nativeTransport is not NativeHandClient || NativeHandClient.IsLibraryAvailable());

    public bool IsConnected => _identity.Connected;
    public bool IsDryRun => _identity.Connected && _identity.IsDryRun;
    public bool IsEStop => _estopActive;
    public bool IsOtaActive => _otaActive;
    public string LinkState => _linkState;
    public bool IsLinkLost => _linkState == "link_lost";
    public bool IsDisconnecting => _linkState == "disconnecting";
    public bool IsReconnecting => _linkState == "reconnecting";
    public string ControlSource => _controlSource;
    public bool IsGestureRunning => _activeGesture is not null;
    public bool IsSequenceRunning => _sequenceRunning;
    public DeviceIdentity Identity => _identity;
    public TransportDeviceInfo? DeviceInfo { get; private set; }
    public TransportCapabilities? Capabilities { get; private set; }
    public IReadOnlyList<TransportJointSpec> JointSpecs { get; private set; } = [];
    public HandSnapshot LastSnapshot => _lastSnapshot;
    public ConnectionConfig Config => _config;
    public string LastError => _lastError;
    public TransportSdkError LastSdkError => _lastSdkError;
    public RphandLifecycleStateC LifecycleState => IsConnected ? _activeTransport.GetLifecycleState() : RphandLifecycleStateC.Disconnected;
    public int Speed => _speed;
    public int CurrentLimit => _currentLimit;
    public int ControlMode => _controlMode;
    public bool AngleConversion => _angleConversion;
    public bool SafeCurrentEnable => _safeCurrentEnable;
    public bool FrameLogEnabled => _frameLogEnabled;
    public DryRunHand DryRun => _dryRun;
    public IHandTransport ActiveTransport => _activeTransport;
    public IHandTransport NativeTransport => _nativeTransport;
    public int? SdoPeriodRaw => _sdoPeriodRaw;

    public int EffectiveFeedbackDivider =>
        _effectiveFeedbackDivider.HasValue
            ? Math.Max(1, _effectiveFeedbackDivider.Value)
            : Math.Max(1, _config.FeedbackDivider);

    public double ExpectedFeedbackHz
    {
        get
        {
            if (IsDryRun || (!IsConnected && _config.Backend == "dryrun"))
                return 1000.0 / Math.Max(1, _config.FeedbackDivider);
            int effDiv = EffectiveFeedbackDivider;
            var fw = HandConstants.ParseFirmwareVersion(_identity.FirmwareVersion);
            bool slowBaseTick = (_sdoPeriodRaw.HasValue && _sdoPeriodRaw.Value >= 100) ||
                                (fw.HasValue && (fw.Value.Major < 1 || (fw.Value.Major == 1 && fw.Value.Minor < 22)));
            return slowBaseTick ? (50.0 / Math.Max(1, effDiv)) : (1000.0 / Math.Max(1, effDiv));
        }
    }

    public BusHealthCounters BusHealthCounters
    {
        get
        {
            lock (_healthLock)
                return _healthCounters.Clone();
        }
    }

    public BusHealthSnapshot GetBusHealthSnapshot()
    {
        BusHealthCounters counters;
        lock (_healthLock)
            counters = _healthCounters.Clone();

        var snap = _lastSnapshot;
        double sessionDurationS = Math.Max(0.0, GetMonotonicSeconds() - counters.SessionStartMono);
        return new BusHealthSnapshot(
            IsConnected: IsConnected,
            IsDryRun: IsDryRun,
            LinkState: _linkState,
            ExpectedFeedbackHz: ExpectedFeedbackHz,
            MeasuredFeedbackHz: snap.FeedbackHz,
            EffectiveFeedbackDivider: EffectiveFeedbackDivider,
            SdoPeriodRaw: _sdoPeriodRaw,
            StateQuality: snap.Quality.ToString(),
            AgeMs: snap.AgeMs,
            FrameSeq: snap.FrameSeq,
            StatusFrameSeq: snap.StatusFrameSeq,
            SessionDurationS: Math.Round(sessionDurationS, 3),
            RxFrames: counters.RxFrames,
            RxBatches: counters.RxBatches,
            SdoOk: counters.SdoOk,
            SdoErrors: counters.SdoErrors,
            TxErrors: counters.TxErrors,
            LinkLossCount: counters.LinkLossCount,
            FaultEvents: counters.FaultEvents,
            ActiveFaultCodes: (int[])snap.FaultCodes.Clone());
    }

    public RphandBackendSupportStatusC GetBackendSupportStatus(string backend)
    {
        if (string.Equals(backend, "dryrun", StringComparison.OrdinalIgnoreCase))
            return RphandBackendSupportStatusC.OfficialBaseline;
        if (string.Equals(backend, "gsusb", StringComparison.OrdinalIgnoreCase))
            return NativeHandClient.GetBackendSupportStatus(RphandBackendC.GsUsbWinUsb);
        if (string.Equals(backend, "socketcan", StringComparison.OrdinalIgnoreCase))
            return NativeHandClient.GetBackendSupportStatus(RphandBackendC.SocketCan);
        return RphandBackendSupportStatusC.Unsupported;
    }

    public (int PositionMin, int PositionMax, double MinAngle, double MaxAngle) GetAxisLimits(int axisIdx)
    {
        var specs = JointSpecs;
        if (specs.Count > 0)
        {
            TransportJointSpec? spec = null;
            for (int i = 0; i < specs.Count; i++)
            {
                if (specs[i].ArrayIndex == axisIdx)
                {
                    spec = specs[i];
                    break;
                }
            }
            if (spec is null && axisIdx >= 0 && axisIdx < specs.Count)
                spec = specs[axisIdx];

            if (spec is not null)
                return (spec.PositionMin, spec.PositionMax, spec.AngleMinDeg, spec.AngleMaxDeg);
        }

        int clampedIdx = Math.Clamp(axisIdx, 0, HandConstants.Dh116sAxes.Count - 1);
        var fallback = HandConstants.Dh116sAxes[clampedIdx];
        return (HandConstants.PositionMin, HandConstants.PositionMax, fallback.MinAngle, fallback.MaxAngle);
    }

    public IReadOnlyList<string> GetRecentLogLines()
    {
        lock (_logLock)
            return _recentLogs.ToArray();
    }

    public void ResetBusHealthCounters()
    {
        lock (_healthLock)
        {
            _healthCounters = MakeEmptyHealthCounters();
            _prevFaultCodes = new int[HandConstants.NumAxes];
        }
    }

    private static BusHealthCounters MakeEmptyHealthCounters() => new()
    {
        SessionStartMono = GetMonotonicSeconds(),
    };

    private void IncHealth(
        long rxFrames = 0,
        long rxBatches = 0,
        long sdoOk = 0,
        long sdoErrors = 0,
        long txErrors = 0,
        long linkLossCount = 0,
        long faultEvents = 0)
    {
        lock (_healthLock)
        {
            _healthCounters.RxFrames += rxFrames;
            _healthCounters.RxBatches += rxBatches;
            _healthCounters.SdoOk += sdoOk;
            _healthCounters.SdoErrors += sdoErrors;
            _healthCounters.TxErrors += txErrors;
            _healthCounters.LinkLossCount += linkLossCount;
            _healthCounters.FaultEvents += faultEvents;
        }
    }

    private bool CanSendCommand() => IsConnected && _linkState == "online" && !_otaActive;

    private void SetLinkState(string state, string detail = "")
    {
        string prev = _linkState;
        if (prev == state && string.IsNullOrEmpty(detail))
            return;
        _linkState = state;
        if (state == "link_lost" && prev is not ("link_lost" or "reconnecting"))
            IncHealth(linkLossCount: 1);
        OnPropertyChanged(nameof(LinkState));
        OnPropertyChanged(nameof(IsLinkLost));
        OnPropertyChanged(nameof(IsDisconnecting));
        OnPropertyChanged(nameof(IsReconnecting));
        LinkStateChanged?.Invoke(this, new LinkStateChangedEventArgs(state, detail));
    }

    public void EmitLog(string level, string message)
    {
        if (level == "CAN-FD" && !_frameLogEnabled)
            return;
        string ts = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        string line = $"[{ts}] [{level}] {message}";
        lock (_logLock)
        {
            while (_recentLogs.Count >= MaxRecentLogEntries)
                _recentLogs.Dequeue();
            _recentLogs.Enqueue(line);
        }
        LogEmitted?.Invoke(this, new LogEntryEventArgs(ts, level, message));
    }

    public static string FormatSdkError(TransportSdkError err)
    {
        if (err.IsOk)
            return string.Empty;
        string baseMsg = $"[SDK {err.Code} ({(uint)err.Code})/{err.Domain}] {(string.IsNullOrWhiteSpace(err.Message) ? err.Code.ToString() : err.Message)}";
        if (!string.IsNullOrWhiteSpace(err.RecoveryHint))
            return $"{baseMsg} | 恢复建议: {err.RecoveryHint}";
        return baseMsg;
    }

    private TransportSdkError CaptureLastSdkError(string context, string? fallbackMessage = null, bool emitLog = true)
    {
        TransportSdkError err = TransportSdkError.Ok;
        try
        {
            err = _activeTransport.GetLastSdkError();
        }
        catch
        {
            // Ignore transport error readback failure on uninitialized handle
        }

        _lastSdkError = err;
        string formatted = !err.IsOk ? FormatSdkError(err) : (fallbackMessage ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(formatted))
            _lastError = formatted;

        OnPropertyChanged(nameof(LastSdkError));
        OnPropertyChanged(nameof(LastError));

        if (emitLog && !string.IsNullOrWhiteSpace(formatted))
            EmitLog("ERROR", $"{context}: {formatted}");
        return err;
    }

    private static string MaskSerialValue(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial) || serial == "--")
            return serial ?? string.Empty;
        string trimmed = serial.Trim();
        return trimmed.Length <= 4 ? "***" + trimmed : "***" + trimmed[^4..];
    }

    private string ApplySerialMaskIfNeeded(string content, bool maskSerial)
    {
        if (!maskSerial || string.IsNullOrEmpty(content))
            return content;

        string result = content;
        string[] candidates = [_identity.SerialNumber, DeviceInfo?.SerialNumber ?? string.Empty, _config.Serial];
        foreach (string raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw == "--")
                continue;
            string masked = MaskSerialValue(raw);
            if (!string.Equals(raw, masked, StringComparison.Ordinal))
                result = result.Replace(raw, masked, StringComparison.Ordinal);
        }
        return result;
    }

    public async Task<(bool Ok, string OutputPath, string ErrorMessage)> ExportSupportBundleAsync(
        string? outputPath = null,
        bool maskSerial = false,
        CancellationToken ct = default)
    {
        string targetPath = outputPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string baseDir = !string.IsNullOrWhiteSpace(localApp)
                ? Path.Combine(localApp, HandConstants.OrgName, HandConstants.AppName)
                : AppContext.BaseDirectory;
            string logsDir = Path.Combine(baseDir, "logs");
            Directory.CreateDirectory(logsDir);
            targetPath = Path.Combine(logsDir, $"rphand_support_bundle_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
        }

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string? dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                var jsonOpts = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                };

                if (targetPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    string sdkJson = string.Empty;
                    try
                    {
                        sdkJson = _activeTransport.BuildSupportBundleJson();
                    }
                    catch (Exception ex)
                    {
                        sdkJson = JsonSerializer.Serialize(new { error = ex.Message }, jsonOpts);
                    }

                    if (string.IsNullOrWhiteSpace(sdkJson))
                    {
                        sdkJson = JsonSerializer.Serialize(new
                        {
                            warning = "SDK did not return support bundle JSON.",
                        }, jsonOpts);
                    }
                    sdkJson = ApplySerialMaskIfNeeded(sdkJson, maskSerial);

                    string sdkVer = NativeHandClient.GetSdkVersion();
                    if (string.IsNullOrWhiteSpace(sdkVer))
                        sdkVer = HandConstants.SdkVersion;

                    var maskedConfig = _config with
                    {
                        Serial = maskSerial ? MaskSerialValue(_config.Serial) : _config.Serial,
                    };
                    var maskedIdentity = _identity with
                    {
                        SerialNumber = maskSerial ? MaskSerialValue(_identity.SerialNumber) : _identity.SerialNumber,
                    };

                    var hostInfo = new
                    {
                        host_version = HandConstants.HostVersion,
                        sdk_version = sdkVer,
                        protocol_version = HandConstants.ProtocolVersion,
                        os = RuntimeInformation.OSDescription,
                        dotnet_version = Environment.Version.ToString(),
                        link_state = _linkState,
                        lifecycle_state = LifecycleState.ToString(),
                        connection_config = maskedConfig,
                        device_identity = maskedIdentity,
                        capabilities = Capabilities,
                        joint_specs_count = JointSpecs.Count,
                        last_sdk_error = _lastSdkError,
                    };
                    string hostInfoJson = ApplySerialMaskIfNeeded(
                        JsonSerializer.Serialize(hostInfo, jsonOpts),
                        maskSerial);
                    string recentLogsText = ApplySerialMaskIfNeeded(
                        string.Join("\n", GetRecentLogLines()),
                        maskSerial);
                    string busHealthJson = JsonSerializer.Serialize(GetBusHealthSnapshot(), jsonOpts);

                    using (var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
                    {
                        static void WriteZipEntry(ZipArchive zip, string entryName, string text, Encoding enc)
                        {
                            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                            using var writer = new StreamWriter(entry.Open(), enc);
                            writer.Write(text);
                        }

                        WriteZipEntry(archive, "sdk_support_bundle.json", sdkJson, utf8NoBom);
                        WriteZipEntry(archive, "host_info.json", hostInfoJson, utf8NoBom);
                        WriteZipEntry(archive, "host_recent_logs.txt", recentLogsText, utf8NoBom);
                        WriteZipEntry(archive, "bus_health_summary.json", busHealthJson, utf8NoBom);
                    }

                    EmitLog("INFO", $"已导出诊断支持包 (ZIP): {targetPath}");
                    return (true, targetPath, string.Empty);
                }

                if (!maskSerial)
                {
                    bool ok = _activeTransport.ExportSupportBundle(targetPath);
                    if (ok)
                    {
                        EmitLog("INFO", $"已导出诊断支持包: {targetPath}");
                        return (true, targetPath, string.Empty);
                    }
                }

                // Build JSON directly (used when maskSerial is true or as fallback if direct export returned false)
                string json = _activeTransport.BuildSupportBundleJson();
                if (!string.IsNullOrWhiteSpace(json))
                {
                    json = ApplySerialMaskIfNeeded(json, maskSerial);
                    File.WriteAllText(targetPath, json, utf8NoBom);
                    EmitLog("INFO", $"已导出诊断支持包: {targetPath}");
                    return (true, targetPath, string.Empty);
                }

                var err = CaptureLastSdkError("导出诊断支持包", "导出诊断支持包失败（底层未返回诊断数据）。");
                string msg = !err.IsOk ? FormatSdkError(err) : _lastError;
                return (false, targetPath, msg);
            }
            catch (Exception ex)
            {
                _lastError = $"导出诊断支持包失败: {ex.Message}";
                OnPropertyChanged(nameof(LastError));
                EmitLog("ERROR", _lastError);
                return (false, targetPath, _lastError);
            }
        }, ct).ConfigureAwait(false);
    }

    public void SetFrameLogEnabled(bool enabled) => _frameLogEnabled = enabled;

    public void SetFrameCaptureEnabled(bool enabled)
    {
        _frameCaptureEnabled = enabled;
        if (enabled)
            _frameT0 = GetMonotonicSeconds();
    }

    private void RecordFrame(string direction, string frameType, string category, ReadOnlySpan<byte> rawBytes, string summary, string detail = "")
    {
        if (!_frameCaptureEnabled)
            return;
        long ms = (long)((GetMonotonicSeconds() - _frameT0) * 1000.0);
        string hexStr = FrameCodec.ToHexString(rawBytes);
        FrameRecorded?.Invoke(this, new FrameRecord(
            TimestampMs: ms,
            Direction: direction,
            FrameType: frameType,
            Category: category,
            Length: rawBytes.Length,
            RawHex: hexStr,
            Summary: summary,
            Detail: string.IsNullOrEmpty(detail) ? $"{frameType} ({rawBytes.Length} B)\nHEX: {hexStr}\n{summary}" : detail));
    }

    public void ClaimControlSource(string source)
    {
        if (source != "gesture" && _activeGesture is not null)
            StopGesture();
        if (source != "sequence" && _sequenceRunning)
            StopSequence(syncTarget: false);
        _controlSource = source;
        OnPropertyChanged(nameof(ControlSource));
        ControlPreempted?.Invoke(this, source);
    }

    public void SyncTargetToActual()
    {
        var snap = _lastSnapshot;
        if (!snap.Connected)
            return;
        _targetPositions = (int[])snap.Positions.Clone();
        for (int i = 0; i < HandConstants.NumAxes; i++)
            TargetPositionSynced?.Invoke(this, (i, _targetPositions[i]));
    }

    public void UpdateCommSettings(int bitrate, int dataBitrate, string samplePointPreset)
    {
        _config.Bitrate = bitrate;
        _config.DataBitrate = dataBitrate;
        _config.SamplePointPreset = string.IsNullOrWhiteSpace(samplePointPreset) ? "1M 80% + 5M 75% (默认)" : samplePointPreset;
        EmitLog("INFO", $"通信参数已更新：{HandConstants.FormatBaudPair(_config.Bitrate, _config.DataBitrate)} | 采样点 {_config.SamplePointPreset}");
    }

    public TransportConnectionOptions BuildTransportOptions(ConnectionConfig cfg)
    {
        var (arbSp, dataSp) = HandConstants.ParseSamplePointPreset(cfg.SamplePointPreset);
        var backend = string.Equals(cfg.Backend, "gsusb", StringComparison.OrdinalIgnoreCase)
            ? RphandBackendC.GsUsbWinUsb
            : RphandBackendC.SocketCan;
        int effDiv = _effectiveFeedbackDivider ?? cfg.FeedbackDivider;
        return new TransportConnectionOptions(
            Backend: backend,
            Interface: string.IsNullOrWhiteSpace(cfg.Interface) ? "can0" : cfg.Interface.Trim(),
            Serial: cfg.Serial.Trim(),
            Channel: cfg.Channel,
            NodeId: cfg.NodeId,
            Bitrate: cfg.Bitrate,
            DataBitrate: cfg.DataBitrate,
            ArbSamplePoint: arbSp,
            DataSamplePoint: dataSp,
            FeedbackDivider: Math.Clamp(effDiv, 1, 255));
    }

    public static TransportConnectFilter BuildConnectFilter(ConnectionConfig cfg)
    {
        string expected = (cfg.ExpectedDirection ?? "Any").Trim();
        if (string.Equals(expected, "Left", StringComparison.OrdinalIgnoreCase))
        {
            return new TransportConnectFilter(
                ExpectedHandType: 0,
                ExpectedDirection: RphandDirectionC.Left,
                EnforceIdentityCheck: true);
        }
        if (string.Equals(expected, "Right", StringComparison.OrdinalIgnoreCase))
        {
            return new TransportConnectFilter(
                ExpectedHandType: 0,
                ExpectedDirection: RphandDirectionC.Right,
                EnforceIdentityCheck: true);
        }
        return new TransportConnectFilter(
            ExpectedHandType: 0,
            ExpectedDirection: RphandDirectionC.Unknown,
            EnforceIdentityCheck: cfg.EnforceIdentityCheck);
    }

    private void RefreshDeviceCapabilitiesAndSpecs()
    {
        TransportDeviceInfo? devInfo = null;
        TransportCapabilities? caps = null;
        IReadOnlyList<TransportJointSpec> specs = [];

        try { devInfo = _activeTransport.GetDeviceInfo(); } catch { }
        try { caps = _activeTransport.GetCapabilities() ?? devInfo?.Capabilities; } catch { caps = devInfo?.Capabilities; }
        try { specs = _activeTransport.GetJointSpecs() ?? []; } catch { specs = []; }

        DeviceInfo = devInfo;
        Capabilities = caps;
        JointSpecs = specs;

        OnPropertyChanged(nameof(DeviceInfo));
        OnPropertyChanged(nameof(Capabilities));
        OnPropertyChanged(nameof(JointSpecs));
    }

    private void ClearDeviceCapabilitiesAndSpecs()
    {
        DeviceInfo = null;
        Capabilities = null;
        JointSpecs = [];

        OnPropertyChanged(nameof(DeviceInfo));
        OnPropertyChanged(nameof(Capabilities));
        OnPropertyChanged(nameof(JointSpecs));
    }

    // ------------------------------------------------------------------
    // Adapter & Bus Discovery
    // ------------------------------------------------------------------
    public List<AdapterInfo> EnumerateAdapters()
    {
        var list = new List<AdapterInfo>();
        if (!NativeHandClient.IsLibraryAvailable())
            return list;
        foreach (var a in NativeHandClient.EnumerateAdapters())
        {
            string bStr = a.Backend == RphandBackendC.GsUsbWinUsb ? "gsusb" : "socketcan";
            string busyReason = a.Busy
                ? (a.BusyErrorCode is 5 or 32 ? "被其他程序占用(如 RPHand 1.4.0)" : $"打开失败 err={a.BusyErrorCode}")
                : string.Empty;
            list.Add(new AdapterInfo(bStr, a.Label, a.Id, "", a.Busy, busyReason));
        }
        return list;
    }

    public List<ScannedNodeInfo> ScanBusNodes(
        ConnectionConfig cfg,
        int startId = 1,
        int endId = 16,
        int timeoutMs = 60,
        bool autoBaudrate = true)
    {
        var (arbSp, dataSp) = HandConstants.ParseSamplePointPreset(cfg.SamplePointPreset);
        if (string.Equals(cfg.Backend, "dryrun", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                new ScannedNodeInfo(1, 3, "Right", "1.22-sim", cfg.Bitrate, cfg.DataBitrate, arbSp, dataSp, cfg.Bitrate, cfg.DataBitrate),
                new ScannedNodeInfo(2, 3, "Left", "1.22-sim", cfg.Bitrate, cfg.DataBitrate, arbSp, dataSp, cfg.Bitrate, cfg.DataBitrate),
            ];
        }

        if (!NativeHandClient.IsLibraryAvailable())
            return [];

        var opts = BuildTransportOptions(cfg);
        var found = autoBaudrate
            ? NativeHandClient.ScanBus(opts, null, startId, endId, timeoutMs)
            : NativeHandClient.ScanNodes(opts, startId, endId, timeoutMs);

        return found.Select(n =>
        {
            string dir = n.Direction switch
            {
                RphandDirectionC.Right => "Right",
                RphandDirectionC.Left => "Left",
                _ => "Unknown",
            };
            int matchedArb = n.Bitrate > 0 ? n.Bitrate : cfg.Bitrate;
            int matchedData = n.DataBitrate > 0 ? n.DataBitrate : cfg.DataBitrate;
            return new ScannedNodeInfo(
                NodeId: n.NodeId,
                HandType: n.HandType,
                Direction: dir,
                Firmware: n.FirmwareVersion,
                Bitrate: n.DeviceBitrate > 0 ? n.DeviceBitrate : matchedArb,
                DataBitrate: n.DeviceDataBitrate > 0 ? n.DeviceDataBitrate : matchedData,
                ArbSamplePoint: n.ArbSamplePoint > 0 ? n.ArbSamplePoint : arbSp,
                DataSamplePoint: n.DataSamplePoint > 0 ? n.DataSamplePoint : dataSp,
                DeviceBitrate: n.DeviceBitrate,
                DeviceDataBitrate: n.DeviceDataBitrate);
        }).ToList();
    }

    // ------------------------------------------------------------------
    // Connection Lifecycle (Sync & Async with CancellationToken)
    // ------------------------------------------------------------------
    public Task<bool> ConnectDeviceAsync(ConnectionConfig cfg, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return ConnectDevice(cfg);
        }, ct);

    public bool ConnectDevice(ConnectionConfig cfg)
    {
        if (IsConnected)
            DisconnectDevice();

        _config = cfg with { };
        _lastError = string.Empty;
        _estopActive = false;
        _stallDetector.Reset();
        OnPropertyChanged(nameof(IsEStop));
        EStopChanged?.Invoke(this, false);

        if (string.Equals(cfg.Backend, "dryrun", StringComparison.OrdinalIgnoreCase))
        {
            _activeTransport = _dryRun;
            _dryRun.SetDirection(_config.DryRunDirection);
            var dryOpts = BuildTransportOptions(_config);
            var dryFilter = BuildConnectFilter(_config);
            if (!_activeTransport.ConnectChecked(dryOpts, dryFilter))
            {
                CaptureLastSdkError("连接 DryRun 仿真设备", "DryRun 离线仿真启动失败。");
                return false;
            }
            _lastSdkError = TransportSdkError.Ok;
            OnPropertyChanged(nameof(LastSdkError));
            _sdoPeriodRaw = null;
            _effectiveFeedbackDivider = null;
            RefreshDeviceCapabilitiesAndSpecs();
            _identity = new DeviceIdentity
            {
                Connected = true,
                IsDryRun = true,
                BackendLabel = "DryRun 离线仿真",
                ChannelLabel = "sim-canfd0",
                NodeId = cfg.NodeId,
                HandType = DeviceInfo?.HandType ?? 2,
                HandModel = cfg.HandModel,
                Direction = cfg.DryRunDirection,
                DofTotal = DeviceInfo?.TotalDof ?? 11,
                DofActive = DeviceInfo?.ActiveAxes ?? 6,
                FirmwareVersion = DeviceInfo?.FirmwareVersion is { Length: > 0 } dryFw ? dryFw : "V1.22.0-sim",
                SerialNumber = DeviceInfo?.SerialNumber is { Length: > 0 } drySn ? drySn : $"RP116S-SIM-{cfg.DryRunDirection[0]}{cfg.NodeId:D3}",
            };
            _targetPositions = new int[HandConstants.NumAxes];
            _sampleCount = 0;
            double now = GetMonotonicSeconds();
            _hzWindowStart = now;
            int div = Math.Clamp(cfg.FeedbackDivider, 1, 255);
            _measuredHz = 1000.0 / div;
            _feedbackLostSince = null;
            ResetBusHealthCounters();
            SetLinkState("online", "");
            StartPollLoop();
            EmitLog("INFO", string.Create(CultureInfo.InvariantCulture, $"已进入 DryRun 离线仿真模式（{cfg.HandModel} / {cfg.DryRunDirection} / Node {cfg.NodeId} / {1000.0 / div:F0}Hz 采集）。"));
            EmitLog("CAN-FD", string.Create(CultureInfo.InvariantCulture, $"TX [0x{cfg.NodeId:X3}] 00 04 50 {div:X2} 5A {div:X2}  (Config 0x50@{div}ms, 0x5A@{div}ms -> {1000.0 / div:F0}Hz)"));
            NotifyConnectionChanged(true);
            PollTickOnce();
            return true;
        }

        // Real hardware via IHandTransport (NativeHandClient or injected mock)
        _activeTransport = _nativeTransport;
        var opts = BuildTransportOptions(_config);
        var filter = BuildConnectFilter(_config);
        string backendLabel = opts.Backend == RphandBackendC.GsUsbWinUsb
            ? "Windows GsUsbWinUsb (CAN-FD)"
            : "Linux SocketCAN (CAN-FD)";
        string channelLabel = opts.Backend == RphandBackendC.GsUsbWinUsb
            ? $"USB:{opts.Serial} ch{opts.Channel}"
            : opts.Interface;

        EmitLog("INFO", $"正在连接 {backendLabel} ({channelLabel}, Node {cfg.NodeId}) ...");
        bool ok;
        try
        {
            ok = _activeTransport.ConnectChecked(opts, filter);
        }
        catch (Exception exc)
        {
            _lastError = $"SDK 连接异常: {exc.Message}";
            OnPropertyChanged(nameof(LastError));
            EmitLog("ERROR", _lastError);
            return false;
        }

        if (!ok)
        {
            string fallback = $"适配器 ({channelLabel}) 已打开，但未收到灵巧手 CAN-FD 应答（Node {cfg.NodeId}，{HandConstants.FormatBaudPair(cfg.Bitrate, cfg.DataBitrate)}）。";
            CaptureLastSdkError("连接设备", fallback);
            return false;
        }

        _lastSdkError = TransportSdkError.Ok;
        OnPropertyChanged(nameof(LastSdkError));
        RefreshDeviceCapabilitiesAndSpecs();

        int handType = DeviceInfo?.HandType ?? _nativeTransport.GetHandType() ?? 2;
        var dof = _nativeTransport.GetDof();
        string fw = (DeviceInfo?.FirmwareVersion is { Length: > 0 } devFw ? devFw : _nativeTransport.GetFirmwareVersion()) ?? "Unknown";
        string sn = (DeviceInfo?.SerialNumber is { Length: > 0 } devSn ? devSn : _nativeTransport.GetSerialNumber()) ?? "--";
        var rawDir = DeviceInfo is not null && DeviceInfo.Direction != RphandDirectionC.Unknown
            ? DeviceInfo.Direction
            : _nativeTransport.GetHandDirection();
        string dirStr = rawDir switch
        {
            RphandDirectionC.Right => "Right",
            RphandDirectionC.Left => "Left",
            _ => "Unknown",
        };
        bool? safeCur = _nativeTransport.GetSafeCurrentEnable();
        if (safeCur.HasValue)
            _safeCurrentEnable = safeCur.Value;

        int? sdoPeriodRaw = null;
        try
        {
            var pRes = _nativeTransport.ReadSdo(0x201D, 0x14, 200);
            if (pRes.Ok)
                sdoPeriodRaw = (int)pRes.Value;
        }
        catch
        {
        }
        _sdoPeriodRaw = sdoPeriodRaw;
        int adaptedDiv = HandConstants.AdaptFeedbackDividerForFirmware(cfg.FeedbackDivider, fw, sdoPeriodRaw);
        _effectiveFeedbackDivider = adaptedDiv;
        if (adaptedDiv != opts.FeedbackDivider && _nativeTransport.SetFeedbackDivider(adaptedDiv))
        {
            Thread.Sleep(60);
            _nativeTransport.DrainFeedbackSamples(_drainScratch);
            EmitLog("INFO", string.Create(CultureInfo.InvariantCulture, $"检测到手端固件 V{fw}（0x201D:0x14={sdoPeriodRaw}，20 ms 基础节拍），已自动适配 feedback_divider={adaptedDiv}（~{50.0 / adaptedDiv:F0} Hz）。"));
        }

        _identity = new DeviceIdentity
        {
            Connected = true,
            IsDryRun = false,
            BackendLabel = backendLabel,
            ChannelLabel = channelLabel,
            NodeId = cfg.NodeId,
            HandType = handType,
            HandModel = DeviceInfo?.Model is { Length: > 0 } devModel ? devModel : (handType == 2 ? "DH116S" : $"Type-{handType}"),
            Direction = dirStr,
            DofTotal = DeviceInfo?.TotalDof ?? dof?.Total ?? 11,
            DofActive = DeviceInfo?.ActiveAxes ?? dof?.Active ?? 6,
            FirmwareVersion = fw,
            SerialNumber = sn,
        };
        var state = _nativeTransport.GetState();
        _targetPositions = (int[])state.Positions.Clone();
        _sampleCount = 0;
        _hzWindowStart = GetMonotonicSeconds();
        _measuredHz = 0.0;
        _feedbackLostSince = null;
        _autoRecoverCooldownUntil = 0.0;
        ResetBusHealthCounters();
        SetLinkState("online", "");
        StartPollLoop();
        EmitLog("INFO", $"真机连接成功：{_identity.HandModel} ({dirStr}) | FW={fw} | SN={sn}");
        NotifyConnectionChanged(true);
        PollTickOnce();
        return true;
    }

    public async Task DisconnectDeviceAsync(CancellationToken ct = default)
    {
        StopGesture();
        StopSequence(syncTarget: false);
        StopPollLoop();

        if (!IsConnected)
        {
            if (_linkState != "disconnected")
                SetLinkState("disconnected", "");
            return;
        }

        if (_identity.IsDryRun)
        {
            bool wasLive = _lastSnapshot.FeedbackValid && !IsLinkLost;
            if (wasLive)
            {
                _dryRun.Stop(0);
                _dryRun.Disable(0);
            }
            _dryRun.Disconnect();
            EmitLog("INFO", wasLive ? "已安全断开 DryRun 仿真会话（已执行联动停机与断使能）。" : "已快速断开失联状态的 DryRun 仿真会话。");
            FinishDisconnect(wasLive, "", emitRealLog: false);
            return;
        }

        bool live = _lastSnapshot.FeedbackValid && !IsLinkLost;
        SetLinkState("disconnecting", "正在断开真机连接...");
        string warn = string.Empty;
        await Task.Run(() =>
        {
            try
            {
                if (live)
                    _nativeTransport.PrepareDisconnect();
                _nativeTransport.Disconnect();
            }
            catch (Exception exc)
            {
                warn = exc.Message;
            }
        }, ct).ConfigureAwait(false);
        FinishDisconnect(live, warn, emitRealLog: true);
    }

    public void DisconnectDevice() => DisconnectDeviceAsync().GetAwaiter().GetResult();

    private void FinishDisconnect(bool ranPrepare, string warnMsg, bool emitRealLog)
    {
        if (emitRealLog)
        {
            if (!string.IsNullOrEmpty(warnMsg))
                EmitLog("WARN", $"断开真机时出现告警: {warnMsg}");
            EmitLog("INFO", ranPrepare
                ? "已安全断开真机连接（已执行 prepare_disconnect + disconnect）。"
                : "手端已失联，已跳过停机确认并快速断开真机连接。");
        }
        _estopActive = false;
        _feedbackLostSince = null;
        _autoRecoverCooldownUntil = 0.0;
        _effectiveFeedbackDivider = null;
        _sdoPeriodRaw = null;
        lock (_healthLock)
            _prevFaultCodes = new int[HandConstants.NumAxes];
        _stallDetector.Reset();
        OnPropertyChanged(nameof(IsEStop));
        EStopChanged?.Invoke(this, false);
        _identity = new DeviceIdentity();
        _lastSnapshot = new HandSnapshot();
        ClearDeviceCapabilitiesAndSpecs();
        SetLinkState("disconnected", "");
        NotifyConnectionChanged(false);
        StateUpdated?.Invoke(this, _lastSnapshot);
    }

    public async Task<bool> RecoverLinkAsync(bool auto = false, bool preferReconfig = false, CancellationToken ct = default)
    {
        if (!IsConnected || !IsLinkLost || IsDisconnecting || IsReconnecting)
            return false;

        if (IsDryRun)
        {
            _dryRun.SetSimulatedLinkLost(false);
            _feedbackLostSince = null;
            _autoRecoverCooldownUntil = 0.0;
            _lastSnapshot.LinkLost = false;
            _lastSnapshot.FeedbackValid = true;
            SetLinkState("online", "DryRun 链路已恢复在线。");
            EmitLog("INFO", "[DryRun] 链路已恢复在线。");
            PollTickOnce();
            return true;
        }

        StopPollLoop();
        SetLinkState("reconnecting", auto ? "检测到手端重新上报，正在自动重配高频反馈并恢复链路..." : "正在尝试重新握手恢复 CAN-FD 链路...");
        var opts = BuildTransportOptions(_config);
        var filter = BuildConnectFilter(_config);

        var (ok, method, errMsg) = await Task.Run(() =>
        {
            if (preferReconfig)
            {
                try
                {
                    if (_nativeTransport.ResendConfig())
                        return (true, "reconfig", "");
                }
                catch
                {
                }
            }
            try
            {
                _nativeTransport.Disconnect();
                bool connected = _activeTransport.ConnectChecked(opts, filter);
                return (connected, "reconnect", connected ? "" : "未收到灵巧手 CAN-FD 应答");
            }
            catch (Exception exc)
            {
                return (false, "reconnect", exc.Message);
            }
        }, ct).ConfigureAwait(false);

        if (!IsConnected || IsDisconnecting)
            return false;

        if (ok)
        {
            RefreshDeviceCapabilitiesAndSpecs();
            _nativeTransport.DrainFeedbackSamples(_drainScratch);
            var st = _nativeTransport.GetState();
            _targetPositions = (int[])st.Positions.Clone();
            _sampleCount = 0;
            _hzWindowStart = GetMonotonicSeconds();
            _measuredHz = 0.0;
            _feedbackLostSince = null;
            _autoRecoverCooldownUntil = 0.0;
            _stallDetector.Reset();
            _lastSnapshot.LinkLost = false;
            _lastSnapshot.FeedbackValid = true;
            SetLinkState("online", method == "reconfig" ? "已自动重新下发高频反馈配置，CAN-FD 链路恢复在线。" : "CAN-FD 链路重连恢复成功。");
            EmitLog("INFO", method == "reconfig" ? "已自动重新下发高频反馈配置，CAN-FD 链路已恢复正常频率并在线。" : "CAN-FD 链路重连恢复成功，已重新同步设备状态。");
            NotifyConnectionChanged(true);
            StartPollLoop();
            PollTickOnce();
            return true;
        }

        var sdkErr = CaptureLastSdkError("重连恢复", errMsg, emitLog: false);
        string detailedErr = !sdkErr.IsOk ? FormatSdkError(sdkErr) : (string.IsNullOrEmpty(errMsg) ? "未收到应答" : errMsg);
        _autoRecoverCooldownUntil = GetMonotonicSeconds() + 2.0;
        _feedbackLostSince = GetMonotonicSeconds() - LinkLostDebounceS;
        SetLinkState("link_lost", $"重连失败：{detailedErr}");
        EmitLog("WARN", $"重连恢复失败（{detailedErr}），请确认 24V 电源与 CAN 线已恢复，或点击「断开连接」。");
        StartPollLoop();
        return false;
    }

    private void NotifyConnectionChanged(bool connected)
    {
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsDryRun));
        OnPropertyChanged(nameof(Identity));
        ConnectionChanged?.Invoke(this, _identity);
    }

    // ------------------------------------------------------------------
    // OTA Bus Ownership Helpers
    // ------------------------------------------------------------------
    public void SetOtaActive(bool active)
    {
        _otaActive = active;
        OnPropertyChanged(nameof(IsOtaActive));
        if (active)
        {
            StopGesture();
            StopSequence(syncTarget: false);
            ControlPreempted?.Invoke(this, "ota");
            StopPollLoop();
            _feedbackLostSince = null;
        }
        else
        {
            _feedbackLostSince = null;
            if (IsConnected && !IsDisconnecting && !IsReconnecting)
                StartPollLoop();
        }
    }

    public bool ReconnectTransportForOta(double settleS = 0.25)
    {
        if (IsDryRun)
            return true;
        try
        {
            _nativeTransport.Disconnect();
            if (settleS > 0.0)
                Thread.Sleep((int)Math.Round(settleS * 1000.0));
            var opts = BuildTransportOptions(_config);
            return _nativeTransport.ConnectOta(opts);
        }
        catch (Exception exc)
        {
            EmitLog("WARN", $"OTA 重建 Bootloader 传输通道异常: {exc.Message}");
            return false;
        }
    }

    public void DisconnectOtaTransport()
    {
        if (IsDryRun)
            return;
        try
        {
            _nativeTransport.Disconnect();
        }
        catch
        {
        }
    }

    // ------------------------------------------------------------------
    // Safety & Motion Control
    // ------------------------------------------------------------------
    public bool EnableHand(int? axis = null)
    {
        if (!CanSendCommand())
        {
            EmitLog("WARN", "设备未在线或已失联，无法使能。");
            return false;
        }
        if (_estopActive)
        {
            _lastSdkError = new TransportSdkError(
                RphandErrorDomainC.State,
                RphandErrorCodeC.EStopActive,
                0,
                0,
                false,
                true,
                _identity.SerialNumber,
                "Cannot enable while E-Stop is active.",
                "Verify mechanical safety, release E-Stop (ClearEStop), and re-enable axes manually.");
            _lastError = FormatSdkError(_lastSdkError);
            OnPropertyChanged(nameof(LastSdkError));
            OnPropertyChanged(nameof(LastError));
            EmitLog("WARN", $"处于急停锁定状态，请先撤销急停再使能。{_lastError}");
            return false;
        }
        int sdkId = axis.HasValue ? axis.Value + 1 : 0;
        bool ok = _activeTransport.Enable(sdkId);
        if (!ok)
        {
            if (!IsDryRun)
                IncHealth(txErrors: 1);
            CaptureLastSdkError("使能轴", null, emitLog: false);
        }
        if (IsDryRun)
            EmitLog("CAN-FD", $"TX [0x{_identity.NodeId:X3}] 01 06 ... (Enable axis={(sdkId == 0 ? "ALL" : sdkId.ToString())})");
        string suffix = !ok && !_lastSdkError.IsOk ? $" {FormatSdkError(_lastSdkError)}" : string.Empty;
        EmitLog(ok ? "INFO" : "ERROR", $"{(axis.HasValue ? $"轴 {axis.Value + 1}" : "整手")}使能{(ok ? "成功" : "失败")}。{suffix}");
        return ok;
    }

    public bool DisableHand(int? axis = null)
    {
        if (!CanSendCommand())
            return false;
        ClaimControlSource("manual");
        _stallDetector.Reset(axis);
        int sdkId = axis.HasValue ? axis.Value + 1 : 0;
        bool ok = _activeTransport.Disable(sdkId);
        if (!ok && !IsDryRun)
            IncHealth(txErrors: 1);
        EmitLog(ok ? "INFO" : "WARN", $"{(axis.HasValue ? $"轴 {axis.Value + 1}" : "整手")}已断使能。");
        return ok;
    }

    public bool HomeHand(int? axis = null)
    {
        if (!CanSendCommand() || _estopActive)
        {
            EmitLog("WARN", "设备未在线、已失联或处于急停状态，无法回零。");
            return false;
        }
        ClaimControlSource("manual");
        _stallDetector.Reset(axis);
        int sdkId = axis.HasValue ? axis.Value + 1 : 0;
        bool ok = _activeTransport.Home(sdkId);
        if (ok)
        {
            if (axis is null)
                Array.Clear(_targetPositions);
            else if (axis.Value is >= 0 and < HandConstants.NumAxes)
                _targetPositions[axis.Value] = 0;
        }
        else if (!IsDryRun)
        {
            IncHealth(txErrors: 1);
        }
        EmitLog(ok ? "INFO" : "ERROR", $"{(axis.HasValue ? $"轴 {axis.Value + 1}" : "整手")}回零指令{(ok ? "已完成" : "执行失败")}。");
        return ok;
    }

    public bool StopMotion(int? axis = null)
    {
        ClaimControlSource("manual");
        if (!CanSendCommand())
            return false;
        int sdkId = axis.HasValue ? axis.Value + 1 : 0;
        bool ok = _activeTransport.Stop(sdkId);
        if (!ok && !IsDryRun)
            IncHealth(txErrors: 1);
        _targetPositions = (int[])_lastSnapshot.Positions.Clone();
        EmitLog("WARN", $"{(axis.HasValue ? $"轴 {axis.Value + 1}" : "整手")}已触发运动停止并同步当前目标位置。");
        return ok;
    }

    public void TriggerEStop()
    {
        StopGesture();
        StopSequence(syncTarget: false);
        _estopActive = true;
        if (CanSendCommand())
        {
            bool estopOk = _activeTransport.EStop(0);
            if (!estopOk && !IsDryRun)
            {
                IncHealth(txErrors: 1);
                CaptureLastSdkError("触发急停 (rphand_estop)", null, emitLog: true);
                // Belt-and-suspenders safety fallback if EStop failed on transport
                if (!_nativeTransport.Stop(0)) IncHealth(txErrors: 1);
                if (!_nativeTransport.Disable(0)) IncHealth(txErrors: 1);
            }
        }
        _controlSource = "estop";
        OnPropertyChanged(nameof(IsEStop));
        OnPropertyChanged(nameof(ControlSource));
        OnPropertyChanged(nameof(LifecycleState));
        ControlPreempted?.Invoke(this, "estop");
        EStopChanged?.Invoke(this, true);
        EmitLog("ERROR", "【紧急停止】已立即触发 rphand_estop 急停并断开所有轴使能！运动下发已锁定（须手动解除急停后重新使能）。");
    }

    public void ReleaseEStop()
    {
        if (!_estopActive)
            return;
        if (IsConnected)
        {
            bool cleared = _activeTransport.ClearEStop(0);
            if (!cleared && !IsDryRun)
            {
                IncHealth(txErrors: 1);
                CaptureLastSdkError("撤销急停 (rphand_clear_estop)", null, emitLog: true);
            }
            // Enforce safe ConnectedDisabled state after releasing E-Stop latch on V1.22 hardware
            // so axes never remain energized unintentionally; operator must explicitly re-enable.
            if (!_activeTransport.Disable(0) && !IsDryRun)
                IncHealth(txErrors: 1);
        }
        else if (IsDryRun)
        {
            _dryRun.ClearEStop(0);
        }
        _estopActive = false;
        if (_controlSource == "estop")
            _controlSource = "manual";
        OnPropertyChanged(nameof(IsEStop));
        OnPropertyChanged(nameof(ControlSource));
        OnPropertyChanged(nameof(LifecycleState));
        EStopChanged?.Invoke(this, false);
        EmitLog("INFO", "已执行 rphand_clear_estop 撤销急停锁定。请确认机械安全后手动重新使能。");
    }

    public bool ClearFaults(int axisId = 0)
    {
        if (!CanSendCommand())
            return false;
        _stallDetector.Reset(axisId == 0 ? null : axisId - 1);
        bool ok = _activeTransport.ClearFaults(axisId);
        if (!ok && !IsDryRun)
            IncHealth(txErrors: 1);
        EmitLog(ok ? "INFO" : "ERROR", $"{(axisId == 0 ? "整手" : $"轴 {axisId}")}报警清除{(ok ? "完成" : "失败")}。");
        return ok;
    }

    public void InjectDemoFault(int axisZeroBased, int faultCode)
    {
        if (!IsDryRun)
        {
            EmitLog("WARN", "故障模拟注入仅在 DryRun 模式下可用。");
            return;
        }
        _dryRun.InjectFault(axisZeroBased, faultCode);
        var (name, tip) = HandConstants.DecodeAlarm(faultCode);
        EmitLog("ERROR", $"[DryRun 故障注入] 轴 {axisZeroBased + 1} 触发报警 {faultCode} ({name})：{tip}");
    }

    /// <summary>
    /// 7-level Vision Teleop safety precheck gate in strict priority order:
    /// 1. ota_active -> 2. disconnected -> 3. link_lost -> 4. estop -> 5. fault -> 6. not_enabled -> 7. not_homed -> ready.
    /// </summary>
    public TeleopSafetyStatus GetTeleopSafetyStatus()
    {
        if (_otaActive)
            return new TeleopSafetyStatus(false, "ota_active", _i18n.Tr("teleop.precheck.ota_active"));
        if (!IsConnected)
            return new TeleopSafetyStatus(false, "disconnected", _i18n.Tr("teleop.precheck.disconnected"));
        if (_linkState != "online")
            return new TeleopSafetyStatus(false, "link_lost", _i18n.Tr("teleop.precheck.link_lost"));
        if (_estopActive)
            return new TeleopSafetyStatus(false, "estop", _i18n.Tr("teleop.precheck.estop"));
        var snap = _lastSnapshot;
        if (snap.FaultCodes.Any(f => f != 0))
            return new TeleopSafetyStatus(false, "fault", _i18n.Tr("teleop.precheck.fault"));
        if (!snap.Enabled.All(e => e))
            return new TeleopSafetyStatus(false, "not_enabled", _i18n.Tr("teleop.precheck.not_enabled"));
        if (!snap.Homed.All(h => h))
            return new TeleopSafetyStatus(false, "not_homed", _i18n.Tr("teleop.precheck.not_homed"));
        return new TeleopSafetyStatus(true, "ready", IsDryRun ? _i18n.Tr("teleop.badge.dryrun") : _i18n.Tr("teleop.badge.ready"));
    }

    public bool SetTeleopPositions(IReadOnlyList<int> values)
    {
        if (!GetTeleopSafetyStatus().Ready)
            return false;
        double now = GetMonotonicSeconds();
        if (_lastTeleopTxT > 0.0 && (now - _lastTeleopTxT) < _teleopMinIntervalS)
            return true;
        _lastTeleopTxT = now;
        return SetPositions(values, source: "teleop");
    }

    public void StopTeleop()
    {
        SyncTargetToActual();
        _lastTeleopTxT = 0.0;
        if (_controlSource == "teleop")
        {
            _controlSource = "manual";
            OnPropertyChanged(nameof(ControlSource));
        }
    }

    public bool SetPositions(IReadOnlyList<int> values, string source = "manual")
    {
        if (_estopActive)
        {
            _lastSdkError = new TransportSdkError(
                RphandErrorDomainC.State,
                RphandErrorCodeC.EStopActive,
                0,
                0,
                false,
                true,
                _identity.SerialNumber,
                "Motion blocked: E-Stop is active.",
                "Verify mechanical safety, release E-Stop (ClearEStop), and re-enable axes manually.");
            _lastError = FormatSdkError(_lastSdkError);
            OnPropertyChanged(nameof(LastSdkError));
            OnPropertyChanged(nameof(LastError));
            return false;
        }
        if (!CanSendCommand() || values.Count < HandConstants.NumAxes)
            return false;
        if (source == "manual")
            ClaimControlSource("manual");
        else if (source == "teleop" && _controlSource != "teleop")
            ClaimControlSource("teleop");

        var effective = new int[HandConstants.NumAxes];
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            int clamped = Math.Clamp(values[i], HandConstants.PositionMin, HandConstants.PositionMax);
            var (allowed, eff) = _stallDetector.CheckCommand(i, clamped);
            effective[i] = allowed ? eff : _targetPositions[i];
        }
        _targetPositions = effective;

        if (_frameCaptureEnabled)
        {
            Span<byte> payload = stackalloc byte[2 + HandConstants.NumAxes * 2];
            payload[0] = 0x02;
            payload[1] = HandConstants.NumAxes;
            for (int i = 0; i < HandConstants.NumAxes; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(2 + i * 2, 2), (ushort)Math.Clamp(effective[i], 0, 65535));
            RecordFrame("TX", $"0x02 位置指令 (0x{0x500 + _identity.NodeId:X3})", "TX_CMD", payload, $"target=[{string.Join(", ", effective)}] (src={source})");
        }

        bool ok = _activeTransport.SetPositions(effective);
        if (!ok)
        {
            if (!IsDryRun)
                IncHealth(txErrors: 1);
            CaptureLastSdkError("下发位置指令", null, emitLog: false);
        }
        return ok;
    }

    public bool SetPosition(int axisId, int position, string source = "manual")
    {
        if (_estopActive)
        {
            _lastSdkError = new TransportSdkError(
                RphandErrorDomainC.State,
                RphandErrorCodeC.EStopActive,
                0,
                0,
                false,
                true,
                _identity.SerialNumber,
                "Motion blocked: E-Stop is active.",
                "Verify mechanical safety, release E-Stop (ClearEStop), and re-enable axes manually.");
            _lastError = FormatSdkError(_lastSdkError);
            OnPropertyChanged(nameof(LastSdkError));
            OnPropertyChanged(nameof(LastError));
            return false;
        }
        if (!CanSendCommand() || axisId is < 1 or > HandConstants.NumAxes)
            return false;
        if (source == "manual")
            ClaimControlSource("manual");
        int pos = Math.Clamp(position, HandConstants.PositionMin, HandConstants.PositionMax);
        var (allowed, eff) = _stallDetector.CheckCommand(axisId - 1, pos);
        if (!allowed)
            return false;
        _targetPositions[axisId - 1] = eff;
        bool ok = _activeTransport.SetPosition(axisId, eff);
        if (!ok)
        {
            if (!IsDryRun)
                IncHealth(txErrors: 1);
            CaptureLastSdkError($"轴 {axisId} 下发位置指令", null, emitLog: false);
        }
        return ok;
    }

    public (bool Ok, int EffectivePos) SetPositionFromDrag(int axisId, int position)
    {
        if (!CanSendCommand() || _estopActive || axisId is < 1 or > HandConstants.NumAxes)
        {
            int cur = axisId is >= 1 and <= HandConstants.NumAxes ? _lastSnapshot.Positions[axisId - 1] : 0;
            return (false, cur);
        }
        int idx = axisId - 1;
        int pos = Math.Clamp(position, HandConstants.PositionMin, HandConstants.PositionMax);
        var (allowed, eff) = _stallDetector.CheckCommand(idx, pos);
        if (!allowed)
            return (false, eff);
        if (!_lastSnapshot.Enabled[idx] || _lastSnapshot.FaultCodes[idx] != 0)
            return (false, _lastSnapshot.Positions[idx]);
        bool ok = SetPosition(axisId, eff, source: "manual");
        if (ok)
            TargetPositionSynced?.Invoke(this, (idx, eff));
        return (ok, eff);
    }

    public bool SetAngle(int axisId, double angleDeg, string source = "manual")
    {
        if (!CanSendCommand() || _estopActive || axisId is < 1 or > HandConstants.NumAxes)
            return false;
        if (source == "manual")
            ClaimControlSource("manual");
        int idx = axisId - 1;
        int pos = HandConstants.PositionFromAngle(idx, angleDeg, _angleConversion);
        var (allowed, eff) = _stallDetector.CheckCommand(idx, pos);
        if (!allowed)
            return false;
        _targetPositions[idx] = eff;
        double effAngle = eff == pos
            ? angleDeg
            : HandConstants.AngleFromPosition(idx, eff, _angleConversion);
        bool ok = IsDryRun
            ? _dryRun.SetPosition(axisId, eff)
            : _nativeTransport.SetAngle(axisId, (float)effAngle);
        if (!ok && !IsDryRun)
            IncHealth(txErrors: 1);
        return ok;
    }

    public bool SetMotionParams(int speed, int currentLimit, bool applyNow = true)
    {
        _speed = Math.Clamp(speed, HandConstants.SpeedMin, HandConstants.SpeedMax);
        _currentLimit = Math.Clamp(currentLimit, HandConstants.CurrentMin, HandConstants.CurrentMax);
        OnPropertyChanged(nameof(Speed));
        OnPropertyChanged(nameof(CurrentLimit));
        if (!CanSendCommand())
            return false;
        bool ok = _activeTransport.SetSpeed(_speed) && _activeTransport.SetCurrentLimit(_currentLimit);
        if (applyNow && ok && !IsDryRun)
            ok = _activeTransport.ApplyMotionParams(0);
        if (!ok && !IsDryRun)
            IncHealth(txErrors: 1);
        EmitLog(ok ? "INFO" : "WARN", $"运动参数已更新：速度={_speed}，限流={_currentLimit} mA");
        return ok;
    }

    public bool SetControlMode(int mode)
    {
        _controlMode = mode;
        OnPropertyChanged(nameof(ControlMode));
        if (!CanSendCommand())
            return false;
        _targetPositions = (int[])_lastSnapshot.Positions.Clone();
        bool ok = _activeTransport.SetControlMode(0, mode);
        if (!ok && !IsDryRun)
            IncHealth(txErrors: 1);
        EmitLog(ok ? "INFO" : "ERROR", $"控制模式写入模式 {mode} {(ok ? "成功（已先同步当前位置防飞车）" : "失败")}。");
        return ok;
    }

    public void SetAngleConversion(bool enabled)
    {
        _angleConversion = enabled;
        _dryRun.SetConversion(enabled);
        OnPropertyChanged(nameof(AngleConversion));
        EmitLog("INFO", $"四指二次连杆角度换算已{(enabled ? "开启" : "关闭")}。");
    }

    public bool SetSafeCurrentEnable(bool enabled)
    {
        _safeCurrentEnable = enabled;
        OnPropertyChanged(nameof(SafeCurrentEnable));
        if (!CanSendCommand())
            return false;
        bool ok = _activeTransport.SetSafeCurrentEnable(enabled);
        if (!ok && !IsDryRun)
            IncHealth(txErrors: 1);
        EmitLog(ok ? "INFO" : "ERROR", $"安全电流保护 (P40.32) 已{(ok ? (enabled ? "开启" : "关闭") : "设置失败")}。");
        return ok;
    }

    public bool ResendConfig()
    {
        if (!IsConnected)
            return false;
        bool ok = _activeTransport.ResendConfig();
        if (!ok && !IsDryRun)
            IncHealth(txErrors: 1);
        EmitLog(ok ? "INFO" : "ERROR", $"重发配置帧 (resend_config) {(ok ? "成功" : "失败")}。");
        return ok;
    }

    public bool SetFeedbackDivider(int divider)
    {
        int div = Math.Clamp(divider, 1, 255);
        _config.FeedbackDivider = div;
        if (!IsConnected)
            return true;
        if (IsDryRun)
        {
            _dryRun.SetFeedbackDivider(div);
            EmitLog("CAN-FD", $"TX [0x{_identity.NodeId:X3}] 00 04 50 {div:X2} 5A {div:X2} ({ExpectedFeedbackHz:F0}Hz)");
            OnPropertyChanged(nameof(ExpectedFeedbackHz));
            return true;
        }
        int effDiv = HandConstants.AdaptFeedbackDividerForFirmware(div, _identity.FirmwareVersion, _sdoPeriodRaw);
        _effectiveFeedbackDivider = effDiv;
        bool ok = _nativeTransport.SetFeedbackDivider(effDiv);
        if (!ok)
            IncHealth(txErrors: 1);
        OnPropertyChanged(nameof(EffectiveFeedbackDivider));
        OnPropertyChanged(nameof(ExpectedFeedbackHz));
        EmitLog(ok ? "INFO" : "WARN", $"CAN-FD 反馈分频切换为 N={effDiv} (~{ExpectedFeedbackHz:F0}Hz) {(ok ? "成功" : "失败")}。");
        return ok;
    }

    // ------------------------------------------------------------------
    // Preset Gesture & Sequence Playback Orchestration
    // ------------------------------------------------------------------
    public bool ExecuteGesture(PresetGesture gesture, bool loop = false)
    {
        if (HandConstants.DisabledGestureReasons.TryGetValue(gesture.GestureId, out var reason))
        {
            EmitLog("WARN", $"预设手势 #{gesture.GestureId:D2}「{gesture.Name}」已禁用：{reason}");
            GestureStateChanged?.Invoke(this, new GestureStateChangedEventArgs(false, $"已拦截禁用手势：{gesture.Name}"));
            return false;
        }
        if (!CanSendCommand() || _estopActive || gesture.Actions.Count == 0)
        {
            EmitLog("WARN", "设备未在线、已失联或处于急停状态，无法执行手势。");
            return false;
        }

        ClaimControlSource("gesture");
        StopGesture();
        _activeGesture = gesture;
        _controlSource = "gesture";
        var cts = new CancellationTokenSource();
        _gestureCts = cts;
        EmitLog("INFO", $"开始执行预设手势 #{gesture.GestureId}「{gesture.Name}」（共 {gesture.Actions.Count} 步）。");

        _ = RunGestureLoopAsync(gesture, loop, cts.Token);
        return true;
    }

    public void StopGesture()
    {
        var cts = Interlocked.Exchange(ref _gestureCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
        if (_activeGesture is not null)
        {
            string name = _activeGesture.Name;
            _activeGesture = null;
            if (_controlSource == "gesture")
                _controlSource = "manual";
            GestureStateChanged?.Invoke(this, new GestureStateChangedEventArgs(false, $"已停止手势「{name}」"));
        }
    }

    private async Task RunGestureLoopAsync(PresetGesture gesture, bool loop, CancellationToken ct)
    {
        try
        {
            do
            {
                for (int idx = 0; idx < gesture.Actions.Count; idx++)
                {
                    if (ct.IsCancellationRequested || !CanSendCommand() || _estopActive)
                        return;

                    var act = gesture.Actions[idx];
                    int rawSpd = act.Velocities.Length > 0 ? act.Velocities.Max() : _speed;
                    int rawCur = act.Currents.Length > 0 ? act.Currents.Max() : _currentLimit;
                    int effSpd = Math.Clamp(Math.Min(_speed, rawSpd), HandConstants.SpeedMin, HandConstants.SpeedMax);
                    int effCur = Math.Clamp(Math.Min(_currentLimit, rawCur), HandConstants.CurrentMin, HandConstants.CurrentMax);

                    if (!_activeTransport.SetSpeed(effSpd) && !IsDryRun) IncHealth(txErrors: 1);
                    if (!_activeTransport.SetCurrentLimit(effCur) && !IsDryRun) IncHealth(txErrors: 1);
                    SetPositions(act.Positions, source: "gesture");
                    GestureStateChanged?.Invoke(this, new GestureStateChangedEventArgs(true, $"执行中：{gesture.Name}（步骤 {idx + 1}/{gesture.Actions.Count}）"));

                    await Task.Delay(Math.Max(250, act.DelayMs), ct).ConfigureAwait(false);
                }
            }
            while (loop && !ct.IsCancellationRequested);

            if (!ct.IsCancellationRequested)
            {
                _activeGesture = null;
                if (_controlSource == "gesture") _controlSource = "manual";
                GestureStateChanged?.Invoke(this, new GestureStateChangedEventArgs(false, $"手势「{gesture.Name}」执行完成"));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public bool StartSequence(IReadOnlyList<SequenceStep> steps, bool loop = false, bool skipOnFault = false)
    {
        if (steps.Count == 0 || !CanSendCommand() || _estopActive)
            return false;

        ClaimControlSource("sequence");
        StopSequence(syncTarget: false);
        _sequenceRunning = true;
        var cts = new CancellationTokenSource();
        _sequenceCts = cts;
        var copy = steps.Select(s => s.Normalized()).ToList();
        _ = RunSequenceLoopAsync(copy, loop, skipOnFault, cts.Token);
        return true;
    }

    public void StopSequence(bool syncTarget = true)
    {
        var cts = Interlocked.Exchange(ref _sequenceCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
        if (!_sequenceRunning)
            return;
        _sequenceRunning = false;
        if (_controlSource == "sequence")
        {
            _controlSource = "manual";
            OnPropertyChanged(nameof(ControlSource));
        }
        if (syncTarget && IsConnected)
            SyncTargetToActual();
        SequenceStateChanged?.Invoke(this, new SequenceStateChangedEventArgs(false, -1, "序列已停止。"));
        EmitLog("INFO", "[教导序列] 已停止运行并同步当前位置。");
    }

    private async Task RunSequenceLoopAsync(List<SequenceStep> steps, bool loop, bool skipOnFault, CancellationToken ct)
    {
        bool abortedEarly = false;
        try
        {
            do
            {
                for (int idx = 0; idx < steps.Count; idx++)
                {
                    if (ct.IsCancellationRequested)
                        return;
                    if (!CanSendCommand() || _estopActive)
                    {
                        abortedEarly = true;
                        return;
                    }

                    var step = steps[idx];
                    double delayS = step.DelayMs / 1000.0;
                    double dispatchedT = GetMonotonicSeconds();

                    SetMotionParams(step.Speed, step.CurrentLimit, applyNow: true);
                    SequenceStateChanged?.Invoke(this, new SequenceStateChangedEventArgs(true, idx, $"[{(loop ? "循环" : "单次")}] 执行第 {idx + 1}/{steps.Count} 步：{step.Name}"));

                    if (step.WaitReached)
                    {
                        var effective = new int[HandConstants.NumAxes];
                        for (int i = 0; i < HandConstants.NumAxes; i++)
                        {
                            int clamped = Math.Clamp(step.Positions[i], HandConstants.PositionMin, HandConstants.PositionMax);
                            var (allowed, eff) = _stallDetector.CheckCommand(i, clamped);
                            effective[i] = allowed ? eff : _targetPositions[i];
                        }
                        _targetPositions = effective;

                        if (_frameCaptureEnabled)
                        {
                            byte[] payload = new byte[2 + HandConstants.NumAxes * 2];
                            payload[0] = 0x02;
                            payload[1] = HandConstants.NumAxes;
                            for (int i = 0; i < HandConstants.NumAxes; i++)
                                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2 + i * 2, 2), (ushort)Math.Clamp(effective[i], 0, 65535));
                            RecordFrame("TX", $"0x02 位置指令 (0x{0x500 + _identity.NodeId:X3})", "TX_CMD", payload, $"target=[{string.Join(", ", effective)}] (src=sequence)");
                        }

                        int timeoutMs = (int)Math.Round(Math.Max(4.0, delayS + 3.0) * 1000.0);
                        var motionOpts = new TransportMotionOptions(
                            TimeoutMs: timeoutMs,
                            PositionTolerance: 60,
                            PollIntervalMs: 20,
                            RequirePositionReached: true);

                        TransportCommandResult result;
                        using (ct.Register(() =>
                        {
                            try { _activeTransport.CancelMotion(); } catch { }
                        }))
                        {
                            result = await Task.Run(() =>
                            {
                                if (ct.IsCancellationRequested)
                                {
                                    return new TransportCommandResult(
                                        0, 0, 0, 0,
                                        RphandCommandStatusC.Cancelled,
                                        0, false, false, false,
                                        new TransportSdkError(
                                            RphandErrorDomainC.Internal,
                                            RphandErrorCodeC.Cancelled,
                                            0, 0, false, false,
                                            _identity.SerialNumber,
                                            "Sequence motion cancelled before dispatch.",
                                            string.Empty));
                                }
                                return _activeTransport.MovePositionsAndWait(effective, motionOpts);
                            }, CancellationToken.None).ConfigureAwait(false);
                        }

                        if (!result.Error.IsOk)
                        {
                            _lastSdkError = result.Error;
                            _lastError = FormatSdkError(result.Error);
                            OnPropertyChanged(nameof(LastSdkError));
                            OnPropertyChanged(nameof(LastError));
                        }

                        switch (result.Status)
                        {
                            case RphandCommandStatusC.Reached:
                            {
                                double elapsedMs = (GetMonotonicSeconds() - dispatchedT) * 1000.0;
                                int remainingDwellMs = (int)Math.Round(step.DelayMs - elapsedMs);
                                if (remainingDwellMs > 0)
                                    await Task.Delay(remainingDwellMs, ct).ConfigureAwait(false);
                                break;
                            }
                            case RphandCommandStatusC.Fault:
                            {
                                string errText = !result.Error.IsOk ? FormatSdkError(result.Error) : "Drive fault";
                                if (skipOnFault)
                                {
                                    EmitLog("WARN", $"[教导序列] 步骤「{step.Name}」检测到报警 ({errText})，已按设置自动清障并跳过当前步。");
                                    ClearFaults(0);
                                    break;
                                }
                                EmitLog("ERROR", $"[教导序列] 步骤「{step.Name}」检测到驱动报警，序列已安全中止。{errText}");
                                StopSequence(syncTarget: true);
                                return;
                            }
                            case RphandCommandStatusC.Stopped:
                            case RphandCommandStatusC.Cancelled:
                            case RphandCommandStatusC.Rejected:
                            {
                                string errText = !result.Error.IsOk ? FormatSdkError(result.Error) : result.Status.ToString();
                                if (ct.IsCancellationRequested)
                                    return;
                                EmitLog("WARN", $"[教导序列] 步骤「{step.Name}」运动中止 ({result.Status})：{errText}");
                                StopSequence(syncTarget: !_estopActive);
                                return;
                            }
                            case RphandCommandStatusC.Timeout:
                            {
                                string errText = !result.Error.IsOk ? FormatSdkError(result.Error) : $"max_error={result.MaxPositionError}";
                                EmitLog("WARN", $"[教导序列] 步骤「{step.Name}」等待到位超时 ({errText})，继续下一步。");
                                break;
                            }
                            default:
                            {
                                string errText = !result.Error.IsOk ? FormatSdkError(result.Error) : result.Status.ToString();
                                EmitLog("WARN", $"[教导序列] 步骤「{step.Name}」返回状态 {result.Status} ({errText})。");
                                break;
                            }
                        }
                    }
                    else
                    {
                        SetPositions(step.Positions, source: "sequence");

                        while (!ct.IsCancellationRequested)
                        {
                            await Task.Delay(40, ct).ConfigureAwait(false);
                            if (!CanSendCommand() || _estopActive)
                            {
                                abortedEarly = true;
                                return;
                            }

                            var cur = _lastSnapshot;
                            if (cur.FaultCodes.Any(f => f != 0))
                            {
                                if (skipOnFault)
                                {
                                    EmitLog("WARN", "[教导序列] 检测到报警，已按设置自动清障并跳过当前步。");
                                    ClearFaults(0);
                                    break;
                                }
                                EmitLog("ERROR", "[教导序列] 检测到驱动报警，序列已安全中止。");
                                StopSequence(syncTarget: true);
                                return;
                            }

                            double elapsed = GetMonotonicSeconds() - dispatchedT;
                            if (elapsed >= delayS)
                                break;
                        }
                    }
                }
            }
            while (loop && !ct.IsCancellationRequested);

            if (!ct.IsCancellationRequested)
            {
                _sequenceRunning = false;
                if (_controlSource == "sequence")
                {
                    _controlSource = "manual";
                    OnPropertyChanged(nameof(ControlSource));
                }
                SequenceStateChanged?.Invoke(this, new SequenceStateChangedEventArgs(false, -1, "序列执行完成。"));
                EmitLog("INFO", "[教导序列] 单次序列执行完毕。");
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (abortedEarly && _sequenceRunning)
            {
                _sequenceRunning = false;
                if (_controlSource == "sequence")
                {
                    _controlSource = "manual";
                    OnPropertyChanged(nameof(ControlSource));
                }
                SequenceStateChanged?.Invoke(this, new SequenceStateChangedEventArgs(false, -1, "设备离线或急停，序列已中止。"));
            }
        }
    }

    // ------------------------------------------------------------------
    // SDO Read / Write / Save EEPROM & Thread-safe Bus Health Probe
    // ------------------------------------------------------------------
    public SdoResult ReadSdo(ushort index, byte subindex, int timeoutMs = 200)
    {
        if (!CanSendCommand())
            return new SdoResult(false, 0, 0x05040000);

        var sv = _activeTransport.ReadSdo(index, subindex, timeoutMs);
        var res = new SdoResult(sv.Ok, sv.Value, sv.AbortCode, sv.RawTx, sv.RawRx);
        if (_frameCaptureEnabled)
        {
            byte[] txBytes = [0x40, (byte)(index & 0xFF), (byte)((index >> 8) & 0xFF), subindex, 0, 0, 0, 0];
            RecordFrame("TX", $"SDO读 (0x{0x600 + _identity.NodeId:X3})", "SDO", txBytes,
                $"RD 0x{index:X4}:{subindex:X2}", $"TX: {res.RawTx}");
            byte[] rxBytes = new byte[8];
            rxBytes[0] = res.Ok ? (byte)0x43 : (byte)0x80;
            rxBytes[1] = (byte)(index & 0xFF);
            rxBytes[2] = (byte)((index >> 8) & 0xFF);
            rxBytes[3] = subindex;
            BinaryPrimitives.WriteUInt32LittleEndian(rxBytes.AsSpan(4, 4), res.Ok ? res.Value : res.AbortCode);
            RecordFrame("RX", $"SDO应答 (0x{0x580 + _identity.NodeId:X3})", res.Ok ? "SDO" : "ERR", rxBytes,
                res.Ok ? $"RD 0x{index:X4}:{subindex:X2} = {res.Value} (0x{res.Value:X})" : $"RD 0x{index:X4}:{subindex:X2} ABORT {HandConstants.FormatAbortCode(res.AbortCode)}",
                $"RX: {res.RawRx}");
        }
        if (res.Ok)
        {
            IncHealth(sdoOk: 1);
            EmitLog("CAN-FD", $"SDO RD 0x{index:X4}:{subindex:X2} = {res.Value} (0x{res.Value:X})");
        }
        else
        {
            IncHealth(sdoErrors: 1);
            EmitLog("ERROR", $"SDO RD 0x{index:X4}:{subindex:X2} 失败: {HandConstants.FormatAbortCode(res.AbortCode)}");
        }
        return res;
    }

    public SdoResult WriteSdo(ushort index, byte subindex, uint value, int byteSize = 2, int timeoutMs = 200)
    {
        if (!CanSendCommand())
            return new SdoResult(false, 0, 0x05040000);

        var sv = _activeTransport.WriteSdo(index, subindex, value, byteSize, timeoutMs);
        var res = new SdoResult(sv.Ok, sv.Value, sv.AbortCode, sv.RawTx, sv.RawRx);
        if (_frameCaptureEnabled)
        {
            byte cs = byteSize switch { 1 => 0x2F, 2 => 0x2B, _ => 0x23 };
            byte[] txBytes = new byte[8];
            txBytes[0] = cs;
            txBytes[1] = (byte)(index & 0xFF);
            txBytes[2] = (byte)((index >> 8) & 0xFF);
            txBytes[3] = subindex;
            BinaryPrimitives.WriteUInt32LittleEndian(txBytes.AsSpan(4, 4), value);
            RecordFrame("TX", $"SDO写 (0x{0x600 + _identity.NodeId:X3})", "SDO", txBytes,
                $"WR 0x{index:X4}:{subindex:X2} ({byteSize}B) = {value}", $"TX: {res.RawTx}");
            byte[] rxBytes = new byte[8];
            rxBytes[0] = res.Ok ? (byte)0x60 : (byte)0x80;
            rxBytes[1] = (byte)(index & 0xFF);
            rxBytes[2] = (byte)((index >> 8) & 0xFF);
            rxBytes[3] = subindex;
            BinaryPrimitives.WriteUInt32LittleEndian(rxBytes.AsSpan(4, 4), res.Ok ? 0u : res.AbortCode);
            RecordFrame("RX", $"SDO应答 (0x{0x580 + _identity.NodeId:X3})", res.Ok ? "SDO" : "ERR", rxBytes,
                res.Ok ? $"WR 0x{index:X4}:{subindex:X2} OK" : $"WR 0x{index:X4}:{subindex:X2} ABORT {HandConstants.FormatAbortCode(res.AbortCode)}",
                $"RX: {res.RawRx}");
        }
        if (res.Ok)
        {
            IncHealth(sdoOk: 1);
            EmitLog("CAN-FD", $"SDO WR 0x{index:X4}:{subindex:X2} ({byteSize}B) = {value} OK");
        }
        else
        {
            IncHealth(sdoErrors: 1);
            EmitLog("ERROR", $"SDO WR 0x{index:X4}:{subindex:X2} 失败: {HandConstants.FormatAbortCode(res.AbortCode)}");
        }
        return res;
    }

    public bool SaveSdo()
    {
        if (!CanSendCommand())
            return false;
        bool ok = _activeTransport.SaveSdo();
        if (_frameCaptureEnabled)
        {
            byte[] txBytes = [0x23, 0x10, 0x10, 0x01, 0x73, 0x61, 0x76, 0x65]; // "save"
            RecordFrame("TX", $"SDO保存 (0x{0x600 + _identity.NodeId:X3})", "SDO", txBytes,
                ok ? "SAVE EEPROM (0x1010) -> OK" : "SAVE EEPROM (0x1010) -> FAILED");
        }
        if (ok) IncHealth(sdoOk: 1); else IncHealth(sdoErrors: 1);
        EmitLog(ok ? "INFO" : "ERROR", $"EEPROM 参数固化 (save_sdo) {(ok ? "成功" : "失败")}。");
        return ok;
    }

    public Dictionary<string, int?> ReadDriveCommParams()
    {
        var outDict = new Dictionary<string, int?>
        {
            ["node_id"] = null,
            ["arb_kbps"] = null,
            ["data_kbps"] = null,
            ["homing_current"] = null,
        };
        if (!IsConnected)
            return outDict;
        var rNode = ReadSdo(0x201D, 0x11); if (rNode.Ok) outDict["node_id"] = (int)rNode.Value;
        var rArb = ReadSdo(0x201D, 0x12); if (rArb.Ok) outDict["arb_kbps"] = (int)rArb.Value;
        var rData = ReadSdo(0x201D, 0x13); if (rData.Ok) outDict["data_kbps"] = (int)rData.Value;
        var rHc = ReadSdo(0x200C, 0x12); if (rHc.Ok) outDict["homing_current"] = (int)rHc.Value;
        return outDict;
    }

    public bool WriteDriveNodeId(int nodeId, bool saveEeprom = true)
    {
        if (!IsConnected || nodeId is < 1 or > 127)
            return false;
        var res = WriteSdo(0x201D, 0x11, (uint)nodeId, 2);
        if (!res.Ok) return false;
        if (saveEeprom && !SaveSdo()) return false;
        EmitLog("INFO", $"已写入驱动器 Node ID (P50.16) = {nodeId}（重上电后生效）。");
        return true;
    }

    public bool WriteDriveBaudrate(int arbBps, int dataBps, bool saveEeprom = true)
    {
        if (!IsConnected) return false;
        int arbKbps = arbBps / 1000;
        int dataKbps = dataBps / 1000;
        if (arbKbps is < 10 or > 1000 || dataKbps is < 10 or > 8000)
            return false;
        var r1 = WriteSdo(0x201D, 0x12, (uint)arbKbps, 2);
        var r2 = WriteSdo(0x201D, 0x13, (uint)dataKbps, 2);
        if (!r1.Ok || !r2.Ok) return false;
        if (saveEeprom && !SaveSdo()) return false;
        EmitLog("INFO", $"已写入驱动器 CAN-FD 波特率 (P50.17/18) = {HandConstants.FormatBaudPair(arbBps, dataBps)}（重上电后生效）。");
        return true;
    }

    public bool WriteHomingCurrent(int current, bool saveEeprom = false)
    {
        if (!IsConnected) return false;
        int val = Math.Clamp(current, 10, 200);
        for (int ax = 0; ax < HandConstants.NumAxes; ax++)
        {
            if (!WriteSdo((ushort)(0x200C + 0x40 * ax), 0x12, (uint)val, 2).Ok)
                return false;
        }
        if (saveEeprom && !SaveSdo()) return false;
        EmitLog("INFO", $"已应用 6 轴回零电流/力矩 (P32.17) = {val}。");
        return true;
    }

    /// <summary>
    /// Thread-safe, strictly read-only single SDO round-trip latency probe (does not raise log/UI events).
    /// </summary>
    public (bool Ok, double RttMs, uint Value, uint AbortCode) ProbeSdoLatencyOnce(
        ushort index = 0x200E,
        byte subindex = 0x01,
        int timeoutMs = 200)
    {
        if (!IsConnected || IsDisconnecting || IsReconnecting || _otaActive)
            return (false, 0.0, 0, uint.MaxValue);

        if (IsDryRun)
        {
            double t0 = GetMonotonicSeconds();
            // High-resolution ~1.2 ms simulated CAN-FD SDO round-trip (sleep1Threshold: -1 avoids 15.6 ms Windows quantum)
            var sw = new SpinWait();
            while ((GetMonotonicSeconds() - t0) < 0.0012)
                sw.SpinOnce(sleep1Threshold: -1);
            if (_dryRun.IsSimulatedLinkLost)
            {
                double rttLost = (GetMonotonicSeconds() - t0) * 1000.0;
                IncHealth(sdoErrors: 1);
                return (false, rttLost, 0, 0x05040000);
            }
            var res = _dryRun.ReadSdo(index, subindex, timeoutMs);
            double rtt = (GetMonotonicSeconds() - t0) * 1000.0;
            if (res.Ok) IncHealth(sdoOk: 1); else IncHealth(sdoErrors: 1);
            return (res.Ok, rtt, res.Value, res.AbortCode);
        }

        double start = GetMonotonicSeconds();
        try
        {
            var sv = _nativeTransport.ReadSdo(index, subindex, timeoutMs);
            double rtt = (GetMonotonicSeconds() - start) * 1000.0;
            if (sv.Ok) IncHealth(sdoOk: 1); else IncHealth(sdoErrors: 1);
            return (sv.Ok, rtt, sv.Value, sv.AbortCode);
        }
        catch
        {
            double rtt = (GetMonotonicSeconds() - start) * 1000.0;
            IncHealth(sdoErrors: 1);
            return (false, rtt, 0, 0xFFFFFFFE);
        }
    }

    // ------------------------------------------------------------------
    // Background PeriodicTimer (20 ms) Feedback Drain & Link-Loss Debounce
    // ------------------------------------------------------------------
    private void StartPollLoop()
    {
        StopPollLoop();
        var cts = new CancellationTokenSource();
        _pollCts = cts;
        _pollTask = Task.Run(() => PollLoopAsync(cts.Token));
    }

    private void StopPollLoop()
    {
        var cts = Interlocked.Exchange(ref _pollCts, null);
        var task = Interlocked.Exchange(ref _pollTask, null);
        if (cts is not null)
        {
            cts.Cancel();
            if (task is not null && Task.CurrentId != task.Id)
            {
                try { task.Wait(500); } catch { }
            }
            cts.Dispose();
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(UiDrainIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                PollTickOnce();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void PollTickOnce()
    {
        bool triggerAutoRecover = false;
        lock (_stateLock)
        {
            if (!IsConnected || IsDisconnecting || IsReconnecting || _otaActive)
                return;

            double now = GetMonotonicSeconds();
            int acquiredCount = _activeTransport.DrainFeedbackSamples(_drainScratch);
            var transportSnap = _activeTransport.GetStateSnapshot();
            var batch = new List<HandSnapshot>(Math.Max(1, acquiredCount));

            if (acquiredCount > 0)
            {
                for (int i = 0; i < _drainScratch.Count; i++)
                {
                    var sample = _drainScratch[i];
                    batch.Add(SnapshotFromTransportState(sample.State, sample.TimestampS));
                }
            }
            else
            {
                batch.Add(SnapshotFromTransportState(transportSnap.State, now));
            }

            _sampleCount += acquiredCount;
            if (acquiredCount > 0)
                IncHealth(rxFrames: acquiredCount, rxBatches: 1);

            double elapsed = now - _hzWindowStart;
            if (elapsed >= 0.5)
            {
                _measuredHz = _sampleCount / elapsed;
                _sampleCount = 0;
                _hzWindowStart = now;
            }

            var finalized = new List<HandSnapshot>(batch.Count);
            foreach (var snap in batch)
            {
                snap.FeedbackHz = _measuredHz;
                finalized.Add(FinalizeSnapshot(snap, snap.Timestamp));
            }

            var latest = finalized[^1];
            latest.Quality = transportSnap.Quality;
            latest.AgeMs = transportSnap.AgeMs;
            latest.FrameSeq = transportSnap.FrameSeq;
            latest.StatusFrameSeq = transportSnap.StatusFrameSeq;
            latest.TimestampNs = transportSnap.TimestampNs;
            latest.EmergencyStopped = (bool[])transportSnap.EmergencyStopped.Clone();

            // Real-time online / link-loss detection (debounced 500 ms)
            if (_linkState == "link_lost")
            {
                if (IsDryRun)
                {
                    if (latest.FeedbackValid)
                    {
                        _feedbackLostSince = null;
                        _targetPositions = (int[])latest.Positions.Clone();
                        SetLinkState("online", "已重新收到灵巧手反馈，链路已恢复在线。");
                        EmitLog("INFO", "检测到手端反馈恢复，CAN-FD 链路已自动恢复在线。");
                    }
                }
                else
                {
                    _measuredHz = 0.0;
                    latest.FeedbackHz = 0.0;
                    if ((acquiredCount > 0 || latest.FeedbackValid) && now >= _autoRecoverCooldownUntil)
                    {
                        triggerAutoRecover = true;
                    }
                }
            }
            else if (latest.FeedbackValid)
            {
                _feedbackLostSince = null;
            }
            else
            {
                _feedbackLostSince ??= now;
                if ((now - _feedbackLostSince.Value) >= LinkLostDebounceS)
                {
                    _measuredHz = 0.0;
                    latest.FeedbackHz = 0.0;
                    StopGesture();
                    StopSequence(syncTarget: false);
                    ControlPreempted?.Invoke(this, "link_lost");
                    _stallDetector.Reset();
                    SetLinkState("link_lost", "连续 500 ms 未收到有效高频反馈（可能已断电重启或 CAN 线断开）。");
                    EmitLog("ERROR", "【设备失联】连续 500 ms 未收到灵巧手有效反馈（手端可能已断电或 CAN 总线中断），已锁定运动下发。");
                }
            }

            if (triggerAutoRecover)
                return;

            latest.LinkLost = _linkState == "link_lost";
            _lastSnapshot = latest;
            if (acquiredCount > 0)
                SamplesAcquired?.Invoke(this, finalized);
            StateUpdated?.Invoke(this, latest);
        }

        // Dispatch auto-recovery OUTSIDE _stateLock & off the poll thread to prevent self-deadlock
        if (triggerAutoRecover)
            _ = Task.Run(() => RecoverLinkAsync(auto: true, preferReconfig: true));
    }

    private HandSnapshot SnapshotFromTransportState(TransportHandState st, double ts)
    {
        double[] angles;
        if (!_angleConversion)
        {
            angles = new double[HandConstants.NumAxes];
            for (int i = 0; i < HandConstants.NumAxes; i++)
            {
                int pos = i < st.Positions.Length ? st.Positions[i] : 0;
                angles[i] = HandConstants.AngleFromPosition(i, pos, conversion: false);
            }
        }
        else
        {
            angles = (double[])st.Angles.Clone();
        }

        return new HandSnapshot
        {
            Timestamp = ts,
            Connected = _activeTransport.IsConnected,
            FeedbackValid = st.FeedbackValid,
            Positions = (int[])st.Positions.Clone(),
            TargetPositions = (int[])_targetPositions.Clone(),
            Angles = angles,
            Velocities = (int[])st.Velocities.Clone(),
            Currents = (int[])st.Currents.Clone(),
            Enabled = (bool[])st.Enabled.Clone(),
            Homed = (bool[])st.Homed.Clone(),
            PositionReached = (bool[])st.PositionReached.Clone(),
            TorqueReached = (bool[])st.TorqueReached.Clone(),
            StatusRaw = (byte[])st.StatusRaw.Clone(),
            FaultCodes = (int[])st.FaultCodes.Clone(),
            FeedbackHz = _measuredHz,
        };
    }

    private HandSnapshot FinalizeSnapshot(HandSnapshot snap, double now)
    {
        if (snap.Connected && snap.FeedbackValid)
        {
            lock (_healthLock)
            {
                int newFaults = 0;
                for (int i = 0; i < snap.FaultCodes.Length; i++)
                {
                    int code = snap.FaultCodes[i];
                    if (code != 0 && (i >= _prevFaultCodes.Length || _prevFaultCodes[i] != code))
                        newFaults++;
                }
                _prevFaultCodes = (int[])snap.FaultCodes.Clone();
                if (newFaults > 0)
                    _healthCounters.FaultEvents += newFaults;
            }
        }

        var newlyStalled = _stallDetector.Update(snap, _currentLimit, now);
        foreach (int ax in newlyStalled)
        {
            int holdPos = snap.Positions[ax];
            _targetPositions[ax] = holdPos;
            if (!_activeTransport.SetPosition(ax + 1, holdPos) && !IsDryRun)
                IncHealth(txErrors: 1);
            TargetPositionSynced?.Invoke(this, (ax, holdPos));
            var spec = HandConstants.Dh116sAxes[ax];
            EmitLog("WARN", $"检测到 J{spec.AxisId}({spec.NameZh}) 持续到力堵转（位于 {holdPos}），已停止继续下发同向位置，请反向拖动解除。");
        }

        snap.TargetPositions = (int[])_targetPositions.Clone();
        snap.Stalled = _stallDetector.GetStalledCopy();
        snap.StallDirs = _stallDetector.GetStallDirsCopy();
        return snap;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopGesture();
        StopSequence(syncTarget: false);
        StopPollLoop();
        _dryRun.Dispose();
        _nativeTransport.Dispose();
    }
}
