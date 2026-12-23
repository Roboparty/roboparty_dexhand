using System.Runtime.InteropServices;
using System.Text;

namespace RpHand.Native;

public enum RphandBackendC : int
{
    SocketCan = 0,
    GsUsbWinUsb = 1,
}

public enum RphandBackendSupportStatusC : int
{
    OfficialBaseline = 0,
    ExperimentalVerified = 1,
    PlannedUnverified = 2,
    Unsupported = 3,
}

public enum RphandDirectionC : int
{
    Unknown = 0,
    Right = 1,
    Left = 2,
}

public enum RphandLifecycleStateC : int
{
    Disconnected = 0,
    Connecting = 1,
    ConnectedDisabled = 2,
    EnabledIdle = 3,
    Moving = 4,
    Homing = 5,
    Fault = 6,
    EStop = 7,
    LinkLost = 8,
    Disconnecting = 9,
}

public enum RphandStateQualityC : uint
{
    Uninitialized = 0,
    Ok = 1,
    Stale = 2,
    LinkLost = 3,
    Fault = 4,
}

public enum RphandCommandStatusC : uint
{
    Rejected = 0,
    Accepted = 1,
    Acked = 2,
    Running = 3,
    Reached = 4,
    Stopped = 5,
    Cancelled = 6,
    Timeout = 7,
    Fault = 8,
}

public enum RphandErrorDomainC : uint
{
    None = 0,
    Argument = 1,
    State = 2,
    Transport = 3,
    Protocol = 4,
    Timeout = 5,
    DeviceFault = 6,
    StaleFeedback = 7,
    Capability = 8,
    Identity = 9,
    Internal = 10,
}

public enum RphandErrorCodeC : uint
{
    Ok = 0,
    InvalidArgument = 1001,
    InvalidAxis = 1002,
    OutOfRange = 1003,
    InvalidOptions = 1004,
    NotConnected = 2001,
    AlreadyConnected = 2002,
    Busy = 2003,
    WrongLifecycleState = 2004,
    EStopActive = 2005,
    DeviceAlreadyOwned = 2006,
    TransportNotFound = 3001,
    TransportDown = 3002,
    TransportMtuMismatch = 3003,
    TransportPermissionDenied = 3004,
    TransportBusyOrLocked = 3005,
    TransportSendFailed = 3006,
    TransportReceiveFailed = 3007,
    TransportBusOff = 3008,
    TransportUnsupportedBackend = 3009,
    ProtocolMalformedFrame = 4001,
    ProtocolSdoAborted = 4002,
    ProtocolUnexpectedReply = 4003,
    TimeoutConnect = 5001,
    TimeoutSdo = 5002,
    TimeoutMotion = 5003,
    TimeoutConfirm = 5004,
    TimeoutHome = 5005,
    DeviceFaultActive = 6001,
    DeviceNotHomed = 6002,
    FeedbackMissing = 7001,
    FeedbackStale = 7002,
    CapabilityUnsupported = 8001,
    ControlModeUnsupported = 8002,
    IdentityMismatch = 9001,
    IdentityUnknown = 9002,
    Cancelled = 10001,
    InternalError = 10002,
}

[StructLayout(LayoutKind.Sequential)]
public struct RphandDofInfoC
{
    public int Total;
    public int Active;
}

[StructLayout(LayoutKind.Sequential)]
public struct RphandAngleLimitsC
{
    public float MinAngle;
    public float MaxAngle;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandSdoValueC
{
    public byte Ok;
    private fixed byte _pad[3];
    public uint Value;
    public uint AbortCode;
}

[StructLayout(LayoutKind.Sequential)]
public struct RphandBaudrateProfileC
{
    public int Bitrate;
    public int DataBitrate;
    public double ArbSamplePoint;
    public double DataSamplePoint;
}

[StructLayout(LayoutKind.Sequential)]
public struct RphandConnectionOptionsC
{
    public int Backend;
    public nint Iface;          // const char* (UTF-8)
    public nint Serial;         // const char* (UTF-8)
    public int Channel;
    public int NodeId;
    public int Bitrate;
    public int DataBitrate;
    public double ArbSamplePoint;
    public double DataSamplePoint;
    public int FeedbackDivider;
    private int _pad;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandHandStateC
{
    public fixed int Positions[6];
    public fixed float Angles[6];
    public fixed int Velocities[6];
    public fixed int Currents[6];
    public fixed byte Enabled[6];
    public fixed byte Homed[6];
    public fixed byte PositionReached[6];
    public fixed byte TorqueReached[6];
    public fixed byte StatusRaw[6];
    public byte FeedbackValid;
    private byte _pad;
    public fixed int FaultCodes[6];
}

[StructLayout(LayoutKind.Sequential)]
public struct RphandHandSampleC
{
    public double TimestampS;
    public RphandHandStateC State;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandScannedNodeC
{
    public int NodeId;
    public int HandType;
    public int Direction;
    public int Bitrate;
    public int DataBitrate;
    public int DeviceBitrate;
    public int DeviceDataBitrate;
    private int _pad;
    public double ArbSamplePoint;
    public double DataSamplePoint;
    public fixed byte FirmwareVersion[64];

    public readonly string GetFirmwareVersionString()
    {
        fixed (byte* p = FirmwareVersion)
        {
            return NativeStringHelper.ReadUtf8Fixed(p, 64);
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandAdapterInfoC
{
    public int Backend;
    public byte Busy;
    public byte IsFdReady;
    public byte IsUp;
    private byte _pad;
    public int BusyErrorCode;
    private int _pad2;
    public fixed byte Id[128];
    public fixed byte Label[128];

    public readonly string GetIdString()
    {
        fixed (byte* p = Id)
        {
            return NativeStringHelper.ReadUtf8Fixed(p, 128);
        }
    }

    public readonly string GetLabelString()
    {
        fixed (byte* p = Label)
        {
            return NativeStringHelper.ReadUtf8Fixed(p, 128);
        }
    }
}

/* P0 Frozen Contract Structs (fixed-width, zero bool, verified byte-for-byte against rphand_c.h) */

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandSdkErrorC
{
    public uint Domain;
    public uint Code;
    public long RawCode;
    public ulong LogId;
    public byte Retryable;
    public byte AutoStopped;
    private fixed byte _pad[6];
    public fixed byte DeviceId[64];
    public fixed byte Message[256];
    public fixed byte RecoveryHint[256];

    public readonly string GetDeviceIdString()
    {
        fixed (byte* p = DeviceId)
            return NativeStringHelper.ReadUtf8Fixed(p, 64);
    }

    public readonly string GetMessageString()
    {
        fixed (byte* p = Message)
            return NativeStringHelper.ReadUtf8Fixed(p, 256);
    }

    public readonly string GetRecoveryHintString()
    {
        fixed (byte* p = RecoveryHint)
            return NativeStringHelper.ReadUtf8Fixed(p, 256);
    }
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandCapabilitiesC
{
    public uint ControlModeMask;
    public uint VerifiedControlModeMask;
    public byte SupportsCanfd;
    public byte SupportsStandardCan;
    public byte SupportsSdoRead;
    public byte SupportsSdoWrite;
    public byte SupportsEepromSave;
    public byte SupportsTemperature;
    public byte SupportsTactile;
    public byte SupportsForceControl;
    public byte SupportsOta;
    private fixed byte _pad[7];
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandDeviceInfoC
{
    public int HandType;
    public int HardwareHandType;
    public int Direction;
    public int NodeId;
    public int ActiveAxes;
    public int TotalDof;
    public int Backend;
    public byte IdentityVerified;
    private fixed byte _pad[3];
    public fixed byte Model[32];
    public fixed byte SerialNumber[64];
    public fixed byte FirmwareVersion[32];
    public fixed byte ProtocolVersion[32];
    public fixed byte TransportId[128];
    public RphandCapabilitiesC Capabilities;

    public readonly string GetModelString()
    {
        fixed (byte* p = Model)
            return NativeStringHelper.ReadUtf8Fixed(p, 32);
    }

    public readonly string GetSerialNumberString()
    {
        fixed (byte* p = SerialNumber)
            return NativeStringHelper.ReadUtf8Fixed(p, 64);
    }

    public readonly string GetFirmwareVersionString()
    {
        fixed (byte* p = FirmwareVersion)
            return NativeStringHelper.ReadUtf8Fixed(p, 32);
    }

    public readonly string GetProtocolVersionString()
    {
        fixed (byte* p = ProtocolVersion)
            return NativeStringHelper.ReadUtf8Fixed(p, 32);
    }

    public readonly string GetTransportIdString()
    {
        fixed (byte* p = TransportId)
            return NativeStringHelper.ReadUtf8Fixed(p, 128);
    }
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandJointSpecC
{
    public int AxisId;
    public int ArrayIndex;
    public int PositionMin;
    public int PositionMax;
    public int PositionZero;
    public float AngleMinDeg;
    public float AngleMaxDeg;
    public float AngleZeroDeg;
    public int DefaultVelocity;
    public int MinVelocity;
    public int MaxVelocity;
    public int DefaultCurrentMa;
    public int MinCurrentMa;
    public int MaxCurrentMa;
    public int MechanicalDofCoupled;
    public byte UsesQuadraticLinkage;
    private fixed byte _pad[3];
    public fixed byte Code[16];
    public fixed byte NameEn[48];
    public fixed byte NameZh[48];
    public fixed byte PositiveDirection[64];
    public fixed byte PositionUnit[32];
    public fixed byte AngleUnit[16];
    public fixed byte LeftRightMapping[96];

    public readonly string GetCodeString()
    {
        fixed (byte* p = Code)
            return NativeStringHelper.ReadUtf8Fixed(p, 16);
    }

    public readonly string GetNameEnString()
    {
        fixed (byte* p = NameEn)
            return NativeStringHelper.ReadUtf8Fixed(p, 48);
    }

    public readonly string GetNameZhString()
    {
        fixed (byte* p = NameZh)
            return NativeStringHelper.ReadUtf8Fixed(p, 48);
    }

    public readonly string GetPositiveDirectionString()
    {
        fixed (byte* p = PositiveDirection)
            return NativeStringHelper.ReadUtf8Fixed(p, 64);
    }

    public readonly string GetPositionUnitString()
    {
        fixed (byte* p = PositionUnit)
            return NativeStringHelper.ReadUtf8Fixed(p, 32);
    }

    public readonly string GetAngleUnitString()
    {
        fixed (byte* p = AngleUnit)
            return NativeStringHelper.ReadUtf8Fixed(p, 16);
    }

    public readonly string GetLeftRightMappingString()
    {
        fixed (byte* p = LeftRightMapping)
            return NativeStringHelper.ReadUtf8Fixed(p, 96);
    }
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandStateSnapshotC
{
    public RphandHandStateC State;
    public ulong TimestampNs;
    public ulong FrameSeq;
    public ulong StatusFrameSeq;
    public uint AgeMs;
    public uint Quality;
    public fixed byte Stopped[6];
    public fixed byte EmergencyStopped[6];
    public byte TemperatureValid;
    private fixed byte _pad[3];
    public fixed float TemperaturesC[6];
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandMotionOptionsC
{
    public int TimeoutMs;
    public int PositionTolerance;
    public int PollIntervalMs;
    public byte RequirePositionReached;
    private fixed byte _pad[3];
}

[StructLayout(LayoutKind.Sequential)]
public struct RphandCommandResultC
{
    public ulong RequestId;
    public ulong SentTimestampNs;
    public ulong CompletedTimestampNs;
    public uint ElapsedMs;
    public uint Status;
    public int MaxPositionError;
    public byte Accepted;
    public byte Acked;
    public byte Reached;
    private byte _pad;
    public RphandSdkErrorC Error;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandConnectFilterC
{
    public int ExpectedHandType;
    public int ExpectedDirection;
    public byte EnforceIdentityCheck;
    private fixed byte _pad[3];
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct RphandBuildInfoC
{
    public byte GitDirty;
    private fixed byte _pad[3];
    public fixed byte SdkVersion[32];
    public fixed byte GitCommit[48];
    public fixed byte ProtocolVersion[32];
    public fixed byte TargetOs[32];
    public fixed byte TargetArch[32];
    public fixed byte License[32];

    public readonly string GetSdkVersionString()
    {
        fixed (byte* p = SdkVersion)
            return NativeStringHelper.ReadUtf8Fixed(p, 32);
    }

    public readonly string GetGitCommitString()
    {
        fixed (byte* p = GitCommit)
            return NativeStringHelper.ReadUtf8Fixed(p, 48);
    }

    public readonly string GetProtocolVersionString()
    {
        fixed (byte* p = ProtocolVersion)
            return NativeStringHelper.ReadUtf8Fixed(p, 32);
    }

    public readonly string GetTargetOsString()
    {
        fixed (byte* p = TargetOs)
            return NativeStringHelper.ReadUtf8Fixed(p, 32);
    }

    public readonly string GetTargetArchString()
    {
        fixed (byte* p = TargetArch)
            return NativeStringHelper.ReadUtf8Fixed(p, 32);
    }

    public readonly string GetLicenseString()
    {
        fixed (byte* p = License)
            return NativeStringHelper.ReadUtf8Fixed(p, 32);
    }
}

internal static unsafe class NativeStringHelper
{
    public static string ReadUtf8Fixed(byte* ptr, int capacity)
    {
        if (ptr == null || capacity <= 0)
            return string.Empty;
        int len = 0;
        while (len < capacity && ptr[len] != 0)
            len++;
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(ptr, len);
    }
}
