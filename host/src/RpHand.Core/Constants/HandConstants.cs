using System.Text.RegularExpressions;

namespace RpHand.Core.Constants;

public sealed record AxisSpec(
    int Index,
    int AxisId,
    string NameZh,
    string NameEn,
    string ShortName,
    double MinAngle,
    double MaxAngle,
    string ColorHex);

public static partial class HandConstants
{
    public const string DefaultHostVersion = "0.3.0";
    public static string HostVersion { get; } = ResolveHostVersion();
    public const string SdkVersion = "0.8.0";
    public const string ProtocolVersion = "rev13";
    public const string AppTitle = "RP Hand Studio";
    public const string OrgName = "Roboparty";
    public const string AppName = "RPHandStudio";

    public static string ResolveHostVersion()
    {
        try
        {
            string? dir = AppContext.BaseDirectory;
            for (int depth = 0; depth < 7 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(dir, "VERSION");
                if (File.Exists(candidate))
                {
                    string ver = File.ReadAllText(candidate).Trim();
                    if (!string.IsNullOrWhiteSpace(ver))
                        return ver;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        catch
        {
            // Fall back to default host version when VERSION file is unreadable
        }

        return DefaultHostVersion;
    }

    public const int NumAxes = 6;
    public const int PositionMin = 0;
    public const int PositionMax = 10000;
    public const int SpeedMin = 1;
    public const int SpeedMax = 20000;
    public const int DefaultSpeed = 10000;
    public const int CurrentMin = 0;
    public const int CurrentMax = 5000;
    public const int DefaultCurrentLimit = 800;

    public static readonly IReadOnlyList<AxisSpec> Dh116sAxes =
    [
        new AxisSpec(0, 1, "拇指旋转", "Thumb Rot", "J1 拇指旋", 0.0, 91.0, "#2563EB"),
        new AxisSpec(1, 2, "拇指弯曲", "Thumb Flex", "J2 拇指弯", 0.0, 59.0, "#0891B2"),
        new AxisSpec(2, 3, "食指弯曲", "Index Flex", "J3 食指", 0.0, 72.0, "#059669"),
        new AxisSpec(3, 4, "中指弯曲", "Middle Flex", "J4 中指", 0.0, 72.0, "#D97706"),
        new AxisSpec(4, 5, "无名指弯曲", "Ring Flex", "J5 无名指", 0.0, 72.0, "#DC2626"),
        new AxisSpec(5, 6, "小指弯曲", "Pinky Flex", "J6 小指", 0.0, 74.0, "#7C3AED"),
    ];

    // Exact quadratic linkage calibration coefficients from roboparty_dexhand/src/rphand/protocol.cpp
    private static readonly (double A, double B, double C)[] FourFingerFormula =
    [
        (-0.0051, 1.4017, 0.4650), // Axis 2 (Index)
        (-0.0043, 1.3244, 0.2225), // Axis 3 (Middle)
        (-0.0048, 1.3605, 0.3793), // Axis 4 (Ring)
        (-0.0056, 1.4499, 0.4579), // Axis 5 (Pinky)
    ];

    public static double FingerToLinkage(int axis, double angle, bool conversion = true)
    {
        if (!(conversion && axis is >= 2 and <= 5))
            return angle;

        var (a, b, c) = FourFingerFormula[axis - 2];
        if (Math.Abs(a) < 1e-6)
            return Math.Abs(b) <= 1e-6 ? 0.0 : (angle - c) / b;

        double disc = b * b - (c - angle) * a * 4.0;
        if (disc < 0.0)
            return 0.0;

        double root = Math.Sqrt(disc);
        double denom = a + a;
        return Math.Min((root - b) / denom, (-b - root) / denom);
    }

    public static double LinkageToFinger(int axis, double angle, bool conversion = true)
    {
        if (!(conversion && axis is >= 2 and <= 5))
            return angle;

        var (a, b, c) = FourFingerFormula[axis - 2];
        return c + a * angle * angle + b * angle;
    }

    public static double AngleFromPosition(int axis, int position, bool conversion = true)
    {
        AxisSpec spec = Dh116sAxes[axis];
        int pos = Math.Clamp(position, PositionMin, PositionMax);
        double low = FingerToLinkage(axis, spec.MinAngle, conversion);
        double high = FingerToLinkage(axis, spec.MaxAngle, conversion);
        double raw = (pos - PositionMin) / (double)(PositionMax - PositionMin) * (high - low) + low;
        double ang = LinkageToFinger(axis, raw, conversion);
        return Math.Clamp(ang, spec.MinAngle, spec.MaxAngle);
    }

    public static int PositionFromAngle(int axis, double angle, bool conversion = true)
    {
        AxisSpec spec = Dh116sAxes[axis];
        double clamped = Math.Clamp(angle, spec.MinAngle, spec.MaxAngle);
        double low = FingerToLinkage(axis, spec.MinAngle, conversion);
        double high = FingerToLinkage(axis, spec.MaxAngle, conversion);
        double span = high - low;
        if (Math.Abs(span) <= 1e-6)
            return PositionMin;

        double ratio = (FingerToLinkage(axis, clamped, conversion) - low) / span;
        int pos = (int)Math.Round(ratio * (PositionMax - PositionMin), MidpointRounding.ToEven) + PositionMin;
        return Math.Clamp(pos, PositionMin, PositionMax);
    }

    // 0x5A Byte0 bit5..7 axis run state enum
    public static readonly IReadOnlyDictionary<int, string> AxisRunStates = new Dictionary<int, string>
    {
        [0] = "静止",
        [1] = "运行",
        [2] = "正常停止",
        [3] = "正限位",
        [4] = "负限位",
        [5] = "正负限位",
        [6] = "急停",
        [7] = "回零中",
    };

    // 0x5A Byte1 bit0..3 alarm code lookup (10 codes from rev13 protocol sheet)
    public static readonly IReadOnlyDictionary<int, (string Name, string Description)> AlarmCodes =
        new Dictionary<int, (string, string)>
        {
            [0] = ("正常", "正常运行状态，无报警。"),
            [1] = ("位置超差", "跟随误差超过 P40 设定阈值；请排查机械卡滞、目标突变或伺服增益过低。"),
            [2] = ("超速报警", "电机转速超过保护上限；请排查速度指令或编码器干扰。"),
            [3] = ("过流报警", "相电流超限；请立即停止并检查机械堵转或硬件驱动板。"),
            [4] = ("过载报警", "持续高负载热积累保护；请检查安全电流功能 (P40.32) 与负载周期。"),
            [5] = ("过压报警", "母线供电电压过高；请检查供电电压与再生泄放。"),
            [6] = ("欠压报警", "母线供电电压过低；请检查供电电源功率及压降（多指同动常见掉压）。"),
            [7] = ("编码器错误", "磁编/光编通信或计数异常；典型硬件/线束故障，请保留日志反馈硬件部。"),
            [8] = ("堵转报警", "持续受阻且位置不变化；请检查 P40.38/39 堵转阈值及手指机械干涉。"),
            [15] = ("其他报警", "未归类的系统/固件异常；请读取扩展报警 SDO 并保留报文日志。"),
        };

    public static (string Name, string Description) DecodeAlarm(int code)
    {
        if (AlarmCodes.TryGetValue(code & 0x0F, out var info))
            return info;
        return ($"未知报警({code})", "请查阅 rev13 协议手册并保留日志。");
    }

    // 6 control modes (aligned with LHandPro / rev13)
    public static readonly IReadOnlyList<(int ModeId, string Label)> ControlModes =
    [
        (0, "位置模式"),
        (1, "速度模式"),
        (2, "力矩模式"),
        (3, "位置 + 速度"),
        (4, "位置 + 力矩"),
        (5, "速度 + 力矩"),
    ];

    // Friendly Chinese names for the 12 gestures in assets/yaml_preset_gestures.yaml
    public static readonly IReadOnlyDictionary<int, (string Name, string Description)> PresetGestureMeta =
        new Dictionary<int, (string, string)>
        {
            [1] = ("数字 1 / 指点", "食指伸直，其余手指收拢"),
            [2] = ("五指张开", "全部 6 轴回 0 位完全舒展"),
            [3] = ("标准握拳", "三步防干涉握拳（四指先收、拇指压合）"),
            [4] = ("OK 手势", "拇指与食指对捏，中/无名/小指伸直"),
            [5] = ("点赞", "拇指竖起，四指收拢"),
            [6] = ("摇滚 / ILY", "拇指、食指、小指伸直，中指无名指收拢"),
            [7] = ("球形抓握", "五指自然半握呈圆柱/球形包络姿态"),
            [8] = ("比耶 / 数字 2", "食指与中指伸直，其余收拢"),
            [9] = ("数字 3", "食指、中指、无名指伸直"),
            [10] = ("数字 4", "四指伸直，拇指内收"),
            [11] = ("666 / 打电话", "拇指与小指伸直，中间三指收拢"),
            [12] = ("数字 8 / 手枪", "拇指与食指伸直，后三指收拢"),
        };

    // Preset gestures disabled due to confirmed 3D / mechanical self-collision risk
    public static readonly IReadOnlySet<int> DisabledGestureIds = new HashSet<int> { 3 };

    public static readonly IReadOnlyDictionary<int, string> DisabledGestureReasons = new Dictionary<int, string>
    {
        [3] = "3D 全路径碰撞审计确认拇指与食指/中指存在严重穿模干涉（终点穿透 4.7~9.6 mm，插值轨迹峰值穿透 11.2 mm），已出于安全禁止执行。",
    };

    // Preset gestures allowed but near finger clearance boundary (shown in tooltip)
    public static readonly IReadOnlySet<int> CautionGestures = new HashSet<int> { 1, 4 };

    public static readonly IReadOnlyDictionary<int, string> CautionGestureNotes = new Dictionary<int, string>
    {
        [1] = "【注意】拇指压在中指上间隙极小（约 +0.9 mm，按纯 URDF/LHandPro 耦合比存在轻碰风险），建议低速并限流 ≤ 400 mA 下运行。",
        [4] = "【提示】OK 对捏动作设计为拇指与食指指腹轻触，建议保持安全电流保护 (P40.32) 开启。",
    };

    // SDO Abort Code human-readable dictionary (CiA 301 - 13 entries)
    public static readonly IReadOnlyDictionary<uint, string> SdoAbortCodes = new Dictionary<uint, string>
    {
        [0x00000000] = "OK",
        [0x05030000] = "Toggle bit not alternated",
        [0x05040000] = "SDO protocol timed out",
        [0x05040001] = "Client/server command specifier not valid",
        [0x06010000] = "Unsupported access to an object",
        [0x06010001] = "Attempt to read a write-only object",
        [0x06010002] = "Attempt to write a read-only object",
        [0x06020000] = "Object does not exist in object dictionary",
        [0x06070010] = "Data type / parameter length mismatch",
        [0x06090011] = "Sub-index does not exist",
        [0x06090030] = "Value range of parameter exceeded",
        [0x08000000] = "General error",
        [0x08000020] = "Data cannot be transferred or stored",
    };

    public static string FormatAbortCode(uint code)
    {
        string desc = SdoAbortCodes.TryGetValue(code, out var d) ? d : "Unknown SDO abort";
        return $"0x{code:X8} ({desc})";
    }

    public static string FormatAbortCode(int code) => FormatAbortCode(unchecked((uint)code));

    public static (double ArbSp, double DataSp) ParseSamplePointPreset(string? preset)
    {
        string text = (preset ?? string.Empty).Trim();
        string firstPart = text.Split('+')[0];
        if (firstPart.Contains("75%", StringComparison.Ordinal))
            return (0.75, 0.75);
        return (0.80, 0.75);
    }

    public static string FormatBaudPair(int arbBps, int dataBps)
    {
        static string Fmt(int bps)
        {
            if (bps >= 1_000_000 && bps % 1_000_000 == 0)
                return $"{bps / 1_000_000}M";
            if (bps >= 1_000 && bps % 1_000 == 0)
                return $"{bps / 1_000}k";
            return bps.ToString();
        }
        return $"{Fmt(arbBps)}/{Fmt(dataBps)}";
    }

    [GeneratedRegex(@"(\d+)\.(\d+)")]
    private static partial Regex FirmwareVersionRegex();

    public static (int Major, int Minor)? ParseFirmwareVersion(string? fwStr)
    {
        if (string.IsNullOrWhiteSpace(fwStr))
            return null;
        var m = FirmwareVersionRegex().Match(fwStr);
        if (!m.Success)
            return null;
        return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
    }

    /// <summary>
    /// Adapt 1ms-basis divider (10=100Hz, 20=50Hz) when drive uses a 20ms base tick.
    /// Hardware verified on both DH116S FW 1.21 and FW 1.22 when EEPROM SDO 0x201D:0x14 == 200:
    /// each feedback_divider unit equals 20 ms (div=1 -> 20ms/50Hz; div=10 -> 200ms/5Hz which trips 100ms stale check).
    /// </summary>
    public static int AdaptFeedbackDividerForFirmware(int requestedDivider, string? fwVersion, int? sdoPeriodRaw = null)
    {
        int div = Math.Clamp(requestedDivider, 1, 255);
        var fw = ParseFirmwareVersion(fwVersion);
        bool slowBaseTick = (sdoPeriodRaw.HasValue && sdoPeriodRaw.Value >= 100) ||
                            (fw.HasValue && (fw.Value.Major < 1 || (fw.Value.Major == 1 && fw.Value.Minor < 22)));
        if (slowBaseTick)
        {
            int adapted = (int)Math.Round(div / 20.0, MidpointRounding.ToEven);
            return Math.Clamp(adapted, 1, 4);
        }
        return div;
    }
}
