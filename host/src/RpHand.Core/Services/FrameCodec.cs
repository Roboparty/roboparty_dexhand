using System.Buffers.Binary;
using System.Text;
using RpHand.Core.Constants;
using RpHand.Core.Models;

namespace RpHand.Core.Services;

public sealed record DecodedAxisFeedback(
    int AxisId,
    int Position,
    int Velocity,
    int CurrentMa,
    byte StatusRaw,
    byte FaultCode,
    bool Enabled,
    bool Homed,
    bool PositionReached,
    bool TorqueReached,
    int RunState);

/// <summary>
/// Canonical 49-byte rev13 0x05 feedback frame encoder and 6-axis decoder.
/// Layout: byte 0 = 0x05; per axis 0..5 (8 bytes): uint16 pos, int16 vel, int16 cur, uint8 status_raw, uint8 fault_code.
/// </summary>
public static class FrameCodec
{
    public const byte FeedbackFrameType = 0x05;
    public const int FeedbackFrameLength = 1 + HandConstants.NumAxes * 8; // 49 bytes

    public static byte[] EncodeFeedbackFrame(HandSnapshot snap)
    {
        var buf = new byte[FeedbackFrameLength];
        buf[0] = FeedbackFrameType;
        Span<byte> span = buf;
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            int offset = 1 + i * 8;
            ushort pos = (ushort)Math.Clamp(snap.Positions[i], 0, 65535);
            short vel = (short)Math.Clamp(snap.Velocities[i], -32768, 32767);
            short cur = (short)Math.Clamp(snap.Currents[i], -32768, 32767);
            byte st = snap.StatusRaw[i];
            byte flt = (byte)(snap.FaultCodes[i] & 0xFF);

            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), pos);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(offset + 2, 2), vel);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(offset + 4, 2), cur);
            span[offset + 6] = st;
            span[offset + 7] = flt;
        }
        return buf;
    }

    public static DecodedAxisFeedback[] DecodeFeedbackFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < FeedbackFrameLength)
            throw new ArgumentException($"Feedback frame must be at least {FeedbackFrameLength} bytes (got {frame.Length}).", nameof(frame));
        if (frame[0] != FeedbackFrameType)
            throw new ArgumentException($"Expected frame type 0x05 (got 0x{frame[0]:X2}).", nameof(frame));

        var result = new DecodedAxisFeedback[HandConstants.NumAxes];
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            int offset = 1 + i * 8;
            ushort pos = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(offset, 2));
            short vel = BinaryPrimitives.ReadInt16LittleEndian(frame.Slice(offset + 2, 2));
            short cur = BinaryPrimitives.ReadInt16LittleEndian(frame.Slice(offset + 4, 2));
            byte st = frame[offset + 6];
            byte flt = frame[offset + 7];

            result[i] = new DecodedAxisFeedback(
                AxisId: i + 1,
                Position: pos,
                Velocity: vel,
                CurrentMa: cur,
                StatusRaw: st,
                FaultCode: flt,
                Enabled: (st & 0x01) != 0,
                Homed: (st & 0x02) != 0,
                PositionReached: (st & 0x04) != 0,
                TorqueReached: (st & 0x08) != 0,
                RunState: (st >> 5) & 0x07);
        }
        return result;
    }

    public static HandSnapshot DecodeFeedbackToSnapshot(ReadOnlySpan<byte> frame, bool angleConversion = true)
    {
        var axes = DecodeFeedbackFrame(frame);
        var snap = new HandSnapshot
        {
            Connected = true,
            FeedbackValid = true,
        };
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            var a = axes[i];
            snap.Positions[i] = a.Position;
            snap.Angles[i] = HandConstants.AngleFromPosition(i, a.Position, angleConversion);
            snap.Velocities[i] = a.Velocity;
            snap.Currents[i] = a.CurrentMa;
            snap.StatusRaw[i] = a.StatusRaw;
            snap.FaultCodes[i] = a.FaultCode;
            snap.Enabled[i] = a.Enabled;
            snap.Homed[i] = a.Homed;
            snap.PositionReached[i] = a.PositionReached;
            snap.TorqueReached[i] = a.TorqueReached;
        }
        return snap;
    }

    public static string ToHexString(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return string.Empty;
        var sb = new StringBuilder(bytes.Length * 3 - 1);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(bytes[i].ToString("X2"));
        }
        return sb.ToString();
    }

    public static string FormatAxisDetail(HandSnapshot snap)
    {
        var sb = new StringBuilder();
        sb.Append("逐轴状态解析 (DH116S 6 轴):");
        foreach (var spec in HandConstants.Dh116sAxes)
        {
            int i = spec.Index;
            string en = snap.Enabled[i] ? "使能" : "失能";
            string hm = snap.Homed[i] ? "已回零" : "未回零";
            string rc = snap.PositionReached[i] ? "到位" : "运动中";
            int flt = snap.FaultCodes[i];
            string fltTxt = flt != 0 ? $"报警 Er{flt:D2} ({HandConstants.DecodeAlarm(flt).Name})" : "正常";
            sb.Append('\n');
            sb.Append(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"  轴{spec.AxisId} {spec.NameZh,-4} | 位置={snap.Positions[i],5} ({snap.Angles[i],5:F1}°) | 速度={snap.Velocities[i],6} | 电流={snap.Currents[i],5} mA | 状态=0x{snap.StatusRaw[i]:X2} [{en}/{hm}/{rc}] | {fltTxt}"));
        }
        return sb.ToString();
    }
}
