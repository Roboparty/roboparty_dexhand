using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;
using Xunit;

namespace RpHand.Tests;

public class KinematicsAndConstantsTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 5000)]
    [InlineData(0, 10000)]
    [InlineData(1, 3333)]
    [InlineData(2, 0)]
    [InlineData(2, 2500)]
    [InlineData(2, 5000)]
    [InlineData(2, 7500)]
    [InlineData(2, 10000)]
    [InlineData(3, 6123)]
    [InlineData(4, 4200)]
    [InlineData(5, 8888)]
    public void PositionAngleRoundTrip_WithinOneCount(int axis, int position)
    {
        double angle = HandConstants.AngleFromPosition(axis, position, conversion: true);
        int roundTripped = HandConstants.PositionFromAngle(axis, angle, conversion: true);
        Assert.InRange(Math.Abs(roundTripped - position), 0, 1);

        double linearAngle = HandConstants.AngleFromPosition(axis, position, conversion: false);
        int linearBack = HandConstants.PositionFromAngle(axis, linearAngle, conversion: false);
        Assert.InRange(Math.Abs(linearBack - position), 0, 1);
    }

    [Fact]
    public void FourFingerQuadraticConversion_DiffersFromLinearAtMidStroke()
    {
        for (int axis = 2; axis <= 5; axis++)
        {
            double quad = HandConstants.AngleFromPosition(axis, 5000, conversion: true);
            double linear = HandConstants.AngleFromPosition(axis, 5000, conversion: false);
            Assert.NotEqual(linear, quad, precision: 2);
            Assert.True(quad > linear, $"Expected quadratic linkage angle > linear at mid-stroke for axis {axis}");
        }
    }

    [Fact]
    public void DecodeAlarm_HandlesAll10KnownCodesAndUnknown()
    {
        int[] known = [0, 1, 2, 3, 4, 5, 6, 7, 8, 15];
        Assert.Equal(10, HandConstants.AlarmCodes.Count);
        foreach (int code in known)
        {
            var (name, desc) = HandConstants.DecodeAlarm(code);
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.False(string.IsNullOrWhiteSpace(desc));
            Assert.DoesNotContain("未知报警", name);
        }

        var (unkName, _) = HandConstants.DecodeAlarm(11);
        Assert.Contains("未知报警", unkName);
    }

    [Fact]
    public void SdoAbortCodes_Has13EntriesAndFormatsHex()
    {
        Assert.Equal(13, HandConstants.SdoAbortCodes.Count);
        Assert.Equal("0x06020000 (Object does not exist in object dictionary)", HandConstants.FormatAbortCode(0x06020000u));
        Assert.Contains("Unknown SDO abort", HandConstants.FormatAbortCode(0x12345678u));
    }

    [Theory]
    [InlineData(20, "1.22", 200, 1)]  // 20ms base tick: 20/20 = 1 (50Hz)
    [InlineData(10, "1.22", 200, 1)]  // 20ms base tick: 10/20 = 0.5 -> clamped to 1 (50Hz)
    [InlineData(60, "1.21", null, 3)] // Legacy FW < 1.22: 60/20 = 3
    [InlineData(200, "1.21", null, 4)]// Legacy FW < 1.22: capped at <= 4 (<=80ms < 100ms stale)
    [InlineData(20, "1.22", 10, 20)]  // 1ms base tick on FW 1.22: unchanged (50Hz)
    [InlineData(10, "1.22", 10, 10)]  // 1ms base tick on FW 1.22: unchanged (100Hz)
    public void AdaptFeedbackDividerForFirmware_MatchesHardwareTickRules(
        int requested, string fw, int? sdoRaw, int expected)
    {
        Assert.Equal(expected, HandConstants.AdaptFeedbackDividerForFirmware(requested, fw, sdoRaw));
    }

    [Fact]
    public void FrameCodec_49ByteRev13Frame_RoundTripsLosslessly()
    {
        var snap = new HandSnapshot
        {
            Connected = true,
            FeedbackValid = true,
            Positions = [100, 2500, 5000, 7500, 9999, 0],
            Velocities = [-500, 0, 1200, -1200, 3000, 15],
            Currents = [45, 320, 800, -50, 120, 0],
            StatusRaw = [0x07, 0x23, 0x0F, 0xC1, 0xE7, 0x00],
            FaultCodes = [0, 0, 3, 0, 8, 0],
        };

        byte[] raw = FrameCodec.EncodeFeedbackFrame(snap);
        Assert.Equal(49, raw.Length);
        Assert.Equal(0x05, raw[0]);

        var decoded = FrameCodec.DecodeFeedbackFrame(raw);
        Assert.Equal(6, decoded.Length);
        for (int i = 0; i < 6; i++)
        {
            Assert.Equal(i + 1, decoded[i].AxisId);
            Assert.Equal(snap.Positions[i], decoded[i].Position);
            Assert.Equal(snap.Velocities[i], decoded[i].Velocity);
            Assert.Equal(snap.Currents[i], decoded[i].CurrentMa);
            Assert.Equal(snap.StatusRaw[i], decoded[i].StatusRaw);
            Assert.Equal(snap.FaultCodes[i], decoded[i].FaultCode);
        }
        Assert.True(decoded[2].TorqueReached);
        Assert.Equal(6, decoded[3].RunState); // 0xC1 >> 5 = 6 (E-Stop)
        Assert.Equal(7, decoded[4].RunState); // 0xE7 >> 5 = 7 (Homing)

        var decodedSnap = FrameCodec.DecodeFeedbackToSnapshot(raw);
        Assert.Equal(snap.Positions, decodedSnap.Positions);
        Assert.Contains("Er03", FrameCodec.FormatAxisDetail(decodedSnap));
    }

    [Fact]
    public void SourceCode_NoBrokenCustomNumericFormatStrings_AndNoMissingI18nArgs()
    {
        // Locate repository src/ directory relative to test binary
        string? dir = AppContext.BaseDirectory;
        string? srcDir = null;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(dir, "src");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(dir, "RPHandStudio.sln")))
            {
                srcDir = candidate;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.True(srcDir is not null, "Could not locate RPHandStudio src/ directory");

        // 1. Guard against broken .NET custom numeric format strings like ":0.1" (where '1' is a literal,
        //    turning 50.1 into "501") or Python-style ":.1f" accidentally written in C# interpolations.
        var badCustomFmt = new System.Text.RegularExpressions.Regex(@"\{[^{}?]+?:([0-9#.,]*\.[1-9][0-9#.,]*|\.[0-9]+[fF])\}");
        var badTrCall = new System.Text.RegularExpressions.Regex(@"\.Tr\(\s*""([^""]+)""([^)]*)\)");
        var placeholderRegex = new System.Text.RegularExpressions.Regex(@"\{([A-Za-z0-9_]+)(?::[^}]+)?\}");

        var i18nTable = LocalizationService.Instance.GetTable("zh_CN");
        var violations = new List<string>();

        foreach (string file in Directory.EnumerateFiles(srcDir!, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string rel = Path.GetRelativePath(srcDir!, file);
            bool isLocFile = rel.EndsWith("LocalizationService.cs", StringComparison.OrdinalIgnoreCase);
            string[] lines = File.ReadAllLines(file);
            for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
            {
                string line = lines[lineIdx];
                if (!isLocFile)
                {
                    foreach (System.Text.RegularExpressions.Match m in badCustomFmt.Matches(line))
                        violations.Add($"Bad numeric format in {rel}:{lineIdx + 1}: {m.Value}");
                }

                foreach (System.Text.RegularExpressions.Match m in badTrCall.Matches(line))
                {
                    string key = m.Groups[1].Value;
                    string rest = m.Groups[2].Value;
                    if (i18nTable.TryGetValue(key, out string? template))
                    {
                        var phs = placeholderRegex.Matches(template);
                        if (phs.Count > 0 && string.IsNullOrWhiteSpace(rest))
                            violations.Add($"Missing i18n placeholder args in {rel}:{lineIdx + 1}: Tr(\"{key}\") expects {template}");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void LocalizationService_AboutDialogTitle_ResolvesAppPlaceholder()
    {
        var i18n = new LocalizationService();
        i18n.SetLanguage("zh_CN");
        Assert.Equal("关于 RP Hand Studio", i18n.Tr("dlg.about.title", ("app", HandConstants.AppTitle)));
        i18n.SetLanguage("en");
        Assert.Equal("About RP Hand Studio", i18n.Tr("dlg.about.title", ("app", HandConstants.AppTitle)));
    }
}
