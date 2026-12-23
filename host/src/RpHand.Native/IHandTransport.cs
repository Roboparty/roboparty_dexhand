namespace RpHand.Native;

public sealed record TransportConnectionOptions(
    RphandBackendC Backend,
    string Interface,
    string Serial,
    int Channel,
    int NodeId,
    int Bitrate,
    int DataBitrate,
    double ArbSamplePoint,
    double DataSamplePoint,
    int FeedbackDivider);

public sealed record TransportDofInfo(int Total, int Active);

public sealed record TransportAngleLimits(float MinAngle, float MaxAngle);

public sealed record TransportSdoValue(
    bool Ok,
    uint Value,
    uint AbortCode,
    string RawTx = "",
    string RawRx = "");

public sealed record TransportHandState(
    int[] Positions,
    double[] Angles,
    int[] Velocities,
    int[] Currents,
    bool[] Enabled,
    bool[] Homed,
    bool[] PositionReached,
    bool[] TorqueReached,
    byte[] StatusRaw,
    int[] FaultCodes,
    bool FeedbackValid);

public sealed record TransportHandSample(
    double TimestampS,
    TransportHandState State);

public sealed record TransportBaudrateProfile(
    int Bitrate,
    int DataBitrate,
    double ArbSamplePoint,
    double DataSamplePoint);

public sealed record TransportScannedNode(
    int NodeId,
    int HandType,
    RphandDirectionC Direction,
    string FirmwareVersion,
    int Bitrate,
    int DataBitrate,
    double ArbSamplePoint,
    double DataSamplePoint,
    int DeviceBitrate,
    int DeviceDataBitrate);

public sealed record TransportAdapterInfo(
    RphandBackendC Backend,
    string Id,
    string Label,
    bool Busy,
    bool IsFdReady,
    bool IsUp,
    int BusyErrorCode);

public sealed record TransportBuildInfo(
    bool GitDirty,
    string SdkVersion,
    string GitCommit,
    string ProtocolVersion,
    string TargetOs,
    string TargetArch,
    string License);

public sealed record TransportSdkError(
    RphandErrorDomainC Domain,
    RphandErrorCodeC Code,
    long RawCode,
    ulong LogId,
    bool Retryable,
    bool AutoStopped,
    string DeviceId,
    string Message,
    string RecoveryHint)
{
    public bool IsOk => Code == RphandErrorCodeC.Ok;

    public static TransportSdkError Ok => new(
        RphandErrorDomainC.None,
        RphandErrorCodeC.Ok,
        0,
        0,
        false,
        false,
        string.Empty,
        string.Empty,
        string.Empty);
}

public sealed record TransportCapabilities(
    uint ControlModeMask,
    uint VerifiedControlModeMask,
    bool SupportsCanfd,
    bool SupportsStandardCan,
    bool SupportsSdoRead,
    bool SupportsSdoWrite,
    bool SupportsEepromSave,
    bool SupportsTemperature,
    bool SupportsTactile,
    bool SupportsForceControl,
    bool SupportsOta);

public sealed record TransportDeviceInfo(
    int HandType,
    int HardwareHandType,
    RphandDirectionC Direction,
    int NodeId,
    int ActiveAxes,
    int TotalDof,
    RphandBackendC Backend,
    bool IdentityVerified,
    string Model,
    string SerialNumber,
    string FirmwareVersion,
    string ProtocolVersion,
    string TransportId,
    TransportCapabilities Capabilities);

public sealed record TransportJointSpec(
    int AxisId,
    int ArrayIndex,
    int PositionMin,
    int PositionMax,
    int PositionZero,
    float AngleMinDeg,
    float AngleMaxDeg,
    float AngleZeroDeg,
    int DefaultVelocity,
    int MinVelocity,
    int MaxVelocity,
    int DefaultCurrentMa,
    int MinCurrentMa,
    int MaxCurrentMa,
    int MechanicalDofCoupled,
    bool UsesQuadraticLinkage,
    string Code,
    string NameEn,
    string NameZh,
    string PositiveDirection,
    string PositionUnit,
    string AngleUnit,
    string LeftRightMapping);

public sealed record TransportStateSnapshot(
    TransportHandState State,
    ulong TimestampNs,
    ulong FrameSeq,
    ulong StatusFrameSeq,
    uint AgeMs,
    RphandStateQualityC Quality,
    bool[] Stopped,
    bool[] EmergencyStopped,
    bool TemperatureValid,
    float[] TemperaturesC);

public sealed record TransportMotionOptions(
    int TimeoutMs = 3000,
    int PositionTolerance = 60,
    int PollIntervalMs = 10,
    bool RequirePositionReached = false);

public sealed record TransportCommandResult(
    ulong RequestId,
    ulong SentTimestampNs,
    ulong CompletedTimestampNs,
    uint ElapsedMs,
    RphandCommandStatusC Status,
    int MaxPositionError,
    bool Accepted,
    bool Acked,
    bool Reached,
    TransportSdkError Error);

public sealed record TransportConnectFilter(
    int ExpectedHandType = 0,
    RphandDirectionC ExpectedDirection = RphandDirectionC.Unknown,
    bool EnforceIdentityCheck = false);

/// <summary>
/// Clean transport abstraction implemented by both <see cref="NativeHandClient"/> and DryRunHand
/// so HandController can swap transports transparently without Qt or P/Invoke coupling.
/// </summary>
public interface IHandTransport : IDisposable
{
    bool IsDryRun { get; }
    bool IsConnected { get; }

    bool Connect(TransportConnectionOptions options);
    bool ConnectChecked(TransportConnectionOptions options, TransportConnectFilter? filter = null);
    bool ConnectOta(TransportConnectionOptions options);
    void Disconnect();
    void PrepareDisconnect();

    RphandLifecycleStateC GetLifecycleState();
    TransportSdkError GetLastSdkError();

    bool Enable(int axisId = 0);
    bool Disable(int axisId = 0);
    bool Stop(int axisId = 0);
    bool EStop(int axisId = 0);
    bool ClearEStop(int axisId = 0);
    bool Home(int axisId = 0);
    bool ClearFaults(int axisId = 0);

    bool SetControlMode(int axisId, int mode);
    int? GetControlMode(int axisId);

    bool SetPositions(ReadOnlySpan<int> positions);
    bool SetPosition(int axisId, int position);
    bool SetAngles(ReadOnlySpan<float> angles);
    bool SetAngle(int axisId, float angle);
    bool SetTargetPosition(int axisId, int position);
    bool SetTargetAngle(int axisId, float angle);
    bool MoveMotors(int axisId = 0);

    TransportCommandResult MovePositionsAndWait(ReadOnlySpan<int> positions, TransportMotionOptions? options = null);
    TransportCommandResult MovePositionAndWait(int axisId, int position, TransportMotionOptions? options = null);
    TransportCommandResult MoveAnglesAndWait(ReadOnlySpan<float> angles, TransportMotionOptions? options = null);
    TransportCommandResult MoveAngleAndWait(int axisId, float angle, TransportMotionOptions? options = null);
    TransportCommandResult WaitReached(ReadOnlySpan<int> targetPositions, TransportMotionOptions? options = null);
    bool CancelMotion();

    bool SetSpeed(int speed);
    bool SetCurrentLimit(int currentMa);
    bool SetPositionVelocity(int axisId, int velocity);
    bool SetMaxCurrent(int axisId, int currentMa);
    bool ApplyMotionParams(int axisId = 0);
    bool ResendConfig();

    TransportHandState GetState();
    TransportStateSnapshot GetStateSnapshot();
    int DrainFeedbackSamples(List<TransportHandSample> destination);
    bool SetFeedbackDivider(int divider);
    int GetFeedbackDivider();

    TransportDeviceInfo? GetDeviceInfo();
    TransportCapabilities? GetCapabilities();
    IReadOnlyList<TransportJointSpec> GetJointSpecs();

    int? GetHandType();
    TransportDofInfo? GetDof();
    RphandDirectionC GetHandDirection();
    string? GetFirmwareVersion();
    string? GetSerialNumber();
    int? GetCanNodeId();
    TransportAngleLimits? GetAngleLimits(int axisId);
    int? GetPositionVelocity(int axisId);
    int? GetMaxCurrent(int axisId);
    bool? GetSafeCurrentEnable();
    bool SetSafeCurrentEnable(bool enabled);

    TransportSdoValue ReadSdo(ushort index, byte subindex, int timeoutMs = 200);
    TransportSdoValue WriteSdo(ushort index, byte subindex, uint value, int byteSize = 2, int timeoutMs = 200);
    bool SaveSdo();

    bool SetMonitorPaused(bool paused);
    bool IsMonitorPaused();
    bool IsReceiveFailed();
    bool SetOtaSendData(ReadOnlySpan<byte> data);
    byte[]? GetOtaRecvData(int timeoutMs = 500);
    void ClearOtaRecvQueue();

    bool ExportSupportBundle(string outputPath);
    string BuildSupportBundleJson();
}
