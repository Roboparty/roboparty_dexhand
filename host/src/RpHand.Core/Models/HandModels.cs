using System.Numerics;
using RpHand.Core.Constants;
using RpHand.Native;

namespace RpHand.Core.Models;

public sealed record ConnectionConfig
{
    public string Backend { get; set; } = "dryrun";                // "dryrun" | "gsusb" | "socketcan"
    public string HandModel { get; set; } = "DH116S";              // "DH116S" | "CAN_STD"
    public string Interface { get; set; } = "can0";                // SocketCAN interface
    public string Serial { get; set; } = string.Empty;             // GsUsbWinUsb serial
    public int Channel { get; set; } = 0;
    public int NodeId { get; set; } = 1;
    public int Bitrate { get; set; } = 1_000_000;
    public int DataBitrate { get; set; } = 5_000_000;
    public string SamplePointPreset { get; set; } = "1M 80% + 5M 75% (默认)";
    public int FeedbackDivider { get; set; } = 20;                 // 20 = 50 Hz default, 10 = 100 Hz on 1ms-tick FW
    public string DryRunDirection { get; set; } = "Right";         // "Right" | "Left"
    public string ExpectedDirection { get; set; } = "Any";         // "Any" | "Left" | "Right"
    public bool EnforceIdentityCheck { get; set; } = false;
}

public sealed record DeviceIdentity
{
    public bool Connected { get; init; } = false;
    public bool IsDryRun { get; init; } = false;
    public string BackendLabel { get; init; } = "未连接";
    public string ChannelLabel { get; init; } = "--";
    public int NodeId { get; init; } = 1;
    public int HandType { get; init; } = 2;
    public string HandModel { get; init; } = "DH116S";
    public string Direction { get; init; } = "Right";
    public int DofTotal { get; init; } = 11;
    public int DofActive { get; init; } = 6;
    public string FirmwareVersion { get; init; } = "--";
    public string SerialNumber { get; init; } = "--";
}

public sealed record HandSnapshot
{
    public double Timestamp { get; set; } = 0.0;
    public bool Connected { get; set; } = false;
    public bool FeedbackValid { get; set; } = false;
    public int[] Positions { get; set; } = new int[HandConstants.NumAxes];
    public int[] TargetPositions { get; set; } = new int[HandConstants.NumAxes];
    public double[] Angles { get; set; } = new double[HandConstants.NumAxes];
    public int[] Velocities { get; set; } = new int[HandConstants.NumAxes];
    public int[] Currents { get; set; } = new int[HandConstants.NumAxes];
    public bool[] Enabled { get; set; } = new bool[HandConstants.NumAxes];
    public bool[] Homed { get; set; } = new bool[HandConstants.NumAxes];
    public bool[] PositionReached { get; set; } = [true, true, true, true, true, true];
    public bool[] TorqueReached { get; set; } = new bool[HandConstants.NumAxes];
    public byte[] StatusRaw { get; set; } = new byte[HandConstants.NumAxes];
    public int[] FaultCodes { get; set; } = new int[HandConstants.NumAxes];
    public bool[] Stalled { get; set; } = new bool[HandConstants.NumAxes];
    public int[] StallDirs { get; set; } = new int[HandConstants.NumAxes];
    public double FeedbackHz { get; set; } = 0.0;
    public bool LinkLost { get; set; } = false;
    public RphandStateQualityC Quality { get; set; } = RphandStateQualityC.Uninitialized;
    public uint AgeMs { get; set; } = 0;
    public ulong FrameSeq { get; set; } = 0;
    public ulong StatusFrameSeq { get; set; } = 0;
    public ulong TimestampNs { get; set; } = 0;
    public bool[] EmergencyStopped { get; set; } = new bool[HandConstants.NumAxes];
}

public sealed record SdoResult(
    bool Ok,
    uint Value,
    uint AbortCode,
    string RawTx = "",
    string RawRx = "");

public sealed record FrameRecord(
    long TimestampMs,
    string Direction,       // "TX" | "RX"
    string FrameType,
    string Category,        // "RX_FB" | "TX_CMD" | "SDO" | "OTA"
    int Length,
    string RawHex,
    string Summary,
    string Detail = "");

public sealed record AdapterInfo(
    string Backend,         // "gsusb" | "socketcan"
    string Name,
    string Identifier,      // USB hex serial or interface name
    string DevicePath = "",
    bool Busy = false,
    string BusyReason = "")
{
    public string Label()
    {
        if (string.Equals(Backend, "gsusb", StringComparison.OrdinalIgnoreCase))
        {
            string state = Busy ? $" [占用: {BusyReason}]" : " [可用]";
            return $"{Name} — SN: {Identifier}{state}";
        }
        return $"{Name} ({Identifier})";
    }
}

public sealed record ScannedNodeInfo(
    int NodeId,
    int HandType,
    string Direction,
    string Firmware,
    int Bitrate,
    int DataBitrate,
    double ArbSamplePoint,
    double DataSamplePoint,
    int DeviceBitrate,
    int DeviceDataBitrate);

public sealed class SequenceStep
{
    public string Name { get; set; } = "步骤";
    public int[] Positions { get; set; } = new int[HandConstants.NumAxes];
    public int Speed { get; set; } = HandConstants.DefaultSpeed;
    public int CurrentLimit { get; set; } = HandConstants.DefaultCurrentLimit;
    public int DelayMs { get; set; } = 400;
    public bool WaitReached { get; set; } = true;

    public SequenceStep Normalized()
    {
        int[] pos = new int[HandConstants.NumAxes];
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            int raw = i < Positions.Length ? Positions[i] : 0;
            pos[i] = Math.Clamp(raw, HandConstants.PositionMin, HandConstants.PositionMax);
        }
        return new SequenceStep
        {
            Name = string.IsNullOrWhiteSpace(Name) ? "步骤" : Name,
            Positions = pos,
            Speed = Math.Clamp(Speed, HandConstants.SpeedMin, HandConstants.SpeedMax),
            CurrentLimit = Math.Clamp(CurrentLimit, HandConstants.CurrentMin, HandConstants.CurrentMax),
            DelayMs = Math.Clamp(DelayMs, 50, 60000),
            WaitReached = WaitReached,
        };
    }
}

public sealed record SdoAddressEntry(
    int GroupIndex,
    int GroupSubIndex,
    string ParaName,
    int[] AxisIndices,
    int SubIndex,
    string ModbusAddr,
    int DecPlaces,
    string Units);

public sealed class Dh116sParam
{
    public int RowId { get; init; }
    public string GroupName { get; init; } = string.Empty;
    public string ParamName { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public string DataAttr { get; init; } = "uint16";
    public string[] AxisDefaults { get; init; } = new string[HandConstants.NumAxes];
    public string MinValue { get; init; } = string.Empty;
    public string MaxValue { get; init; } = string.Empty;
    public string DefaultValue { get; init; } = string.Empty;
    public int DecPlaces { get; init; }
    public string Unit { get; init; } = string.Empty;
    public string Access { get; init; } = "RW";
    public string Description { get; init; } = string.Empty;
    public int GroupIndex { get; init; }
    public int GroupSubIndex { get; init; }
    public int[] SdoAxisIndices { get; init; } = [];
    public int SdoSubIndex { get; init; }
    public string[] CurrentValues { get; set; } = new string[HandConstants.NumAxes];

    public string PCode => $"P{GroupIndex:D2}.{GroupSubIndex:D2}";

    public int ByteSize
    {
        get
        {
            string attr = DataAttr.ToLowerInvariant();
            if (attr.Contains("32")) return 4;
            if (attr.Contains('8')) return 1;
            return 2;
        }
    }

    public bool IsHex =>
        Unit.Trim().Equals("hex", StringComparison.OrdinalIgnoreCase) ||
        DefaultValue.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase);

    public (int Index, int SubIndex)? SdoForAxis(int axisZeroBased)
    {
        if (axisZeroBased >= 0 && axisZeroBased < SdoAxisIndices.Length)
            return (SdoAxisIndices[axisZeroBased], SdoSubIndex);
        return null;
    }
}

public sealed record GestureAction(
    string ActionType,
    int[] Ids,
    int[] Positions,
    int[] Velocities,
    int[] Currents,
    int DelayMs = 450);

public sealed record PresetGesture(
    int GestureId,
    string Name,
    string Description,
    IReadOnlyList<GestureAction> Actions);

public sealed record UrdfVisual(
    string StlPath,
    Vector3 OriginXyz,
    Vector3 OriginRpy,
    Vector3 Scale,
    Vector3 ColorRgb);

public sealed record UrdfLink(
    string Name,
    IReadOnlyList<UrdfVisual> Visuals);

public sealed record UrdfMimic(
    string Joint,
    double Multiplier = 1.0,
    double Offset = 0.0);

public sealed record UrdfJoint(
    string Name,
    string JointType,
    string Parent,
    string Child,
    Vector3 OriginXyz,
    Vector3 OriginRpy,
    Vector3 Axis,
    double Lower = 0.0,
    double Upper = 0.0,
    UrdfMimic? Mimic = null);

public sealed class UrdfModel
{
    public string RobotName { get; init; } = string.Empty;
    public string ModelKey { get; init; } = "DH116S";
    public string Direction { get; init; } = "Right";
    public string UrdfPath { get; init; } = string.Empty;
    public string RootLink { get; init; } = "base_link";
    public IReadOnlyDictionary<string, UrdfLink> Links { get; init; } = new Dictionary<string, UrdfLink>();
    public IReadOnlyDictionary<string, UrdfJoint> Joints { get; init; } = new Dictionary<string, UrdfJoint>();
    public IReadOnlyDictionary<string, List<UrdfJoint>> ChildrenMap { get; init; } = new Dictionary<string, List<UrdfJoint>>();
    public IReadOnlyList<string> ActiveJoints { get; init; } = [];
    public IReadOnlyDictionary<string, int> LinkToAxis { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, int> LinkActiveDepth { get; init; } = new Dictionary<string, int>();
    public Vector3 RootRotationDeg { get; init; } = Vector3.Zero;
    public bool ClampMimic { get; init; } = true;
    public string DriveMode { get; init; } = "urdf_limit";

    public int VisualLinkCount => Links.Values.Count(l => l.Visuals.Count > 0);
}

public sealed record StlMesh(
    float[] Vertices,   // N * 3 * 3 floats (x,y,z per vertex)
    float[] Normals,    // N * 3 * 3 floats (nx,ny,nz per vertex)
    int VertexCount);

public sealed class BusHealthCounters
{
    public long RxFrames { get; set; }
    public long RxBatches { get; set; }
    public long SdoOk { get; set; }
    public long SdoErrors { get; set; }
    public long TxErrors { get; set; }
    public long LinkLossCount { get; set; }
    public long FaultEvents { get; set; }
    public double SessionStartMono { get; set; }

    public BusHealthCounters Clone() => (BusHealthCounters)MemberwiseClone();
}

public sealed record BusHealthSnapshot(
    bool IsConnected,
    bool IsDryRun,
    string LinkState,
    double ExpectedFeedbackHz,
    double MeasuredFeedbackHz,
    int EffectiveFeedbackDivider,
    int? SdoPeriodRaw,
    string StateQuality,
    uint AgeMs,
    ulong FrameSeq,
    ulong StatusFrameSeq,
    double SessionDurationS,
    long RxFrames,
    long RxBatches,
    long SdoOk,
    long SdoErrors,
    long TxErrors,
    long LinkLossCount,
    long FaultEvents,
    int[] ActiveFaultCodes);

public sealed record TeleopSafetyStatus(
    bool Ready,
    string Code,
    string Message);
