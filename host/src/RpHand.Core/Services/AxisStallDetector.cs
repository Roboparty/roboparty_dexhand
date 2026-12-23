using RpHand.Core.Constants;
using RpHand.Core.Models;

namespace RpHand.Core.Services;

/// <summary>
/// Anti-latency per-axis stall confirmation &amp; one-way drag lock state machine.
/// Distinguishes real mechanical stall from communication/motion latency by requiring
/// either a firmware hard fault (Er03/04/08) or sustained torque-limit obstruction
/// with negligible position progress over &gt;= StallConfirmSec.
/// </summary>
public sealed class AxisStallDetector
{
    public const double StallConfirmSec = 0.35;
    public const int StallMinSamples = 4;
    public const int StallMinErrorCounts = 250;
    public const int StallMaxProgressCounts = 45;
    public const int StallMaxAbsVel = 150;
    public const int StallMinCurrentMa = 150;
    public const double StallCurrentRatio = 0.95;
    public const int StallReverseReleaseCounts = 60;

    private static readonly int[] StallHardFaults = [3, 4, 8];

    private readonly int _n;
    private readonly bool[] _stalled;
    private readonly bool[] _hardFault;
    private readonly int[] _stallDir;
    private readonly int[] _stallPos;
    private readonly int[] _watchDir;
    private readonly double[] _watchStartT;
    private readonly int[] _watchStartPos;
    private readonly int[] _watchSamples;

    public AxisStallDetector(int numAxes = HandConstants.NumAxes)
    {
        _n = numAxes;
        _stalled = new bool[_n];
        _hardFault = new bool[_n];
        _stallDir = new int[_n];
        _stallPos = new int[_n];
        _watchDir = new int[_n];
        _watchStartT = new double[_n];
        _watchStartPos = new int[_n];
        _watchSamples = new int[_n];
    }

    public void Reset(int? axisIdx = null)
    {
        if (axisIdx is null)
        {
            Array.Clear(_stalled);
            Array.Clear(_hardFault);
            Array.Clear(_stallDir);
            Array.Clear(_stallPos);
            Array.Clear(_watchDir);
            Array.Clear(_watchStartT);
            Array.Clear(_watchStartPos);
            Array.Clear(_watchSamples);
        }
        else if (axisIdx.Value >= 0 && axisIdx.Value < _n)
        {
            int i = axisIdx.Value;
            _stalled[i] = false;
            _hardFault[i] = false;
            _stallDir[i] = 0;
            _stallPos[i] = 0;
            _watchDir[i] = 0;
            _watchStartT[i] = 0.0;
            _watchStartPos[i] = 0;
            _watchSamples[i] = 0;
        }
    }

    public bool[] GetStalledCopy() => (bool[])_stalled.Clone();
    public int[] GetStallDirsCopy() => (int[])_stallDir.Clone();

    public List<int> Update(HandSnapshot snap, int currentLimit, double now)
    {
        var newlySoftStalled = new List<int>();
        if (!snap.Connected)
        {
            Reset();
            return newlySoftStalled;
        }
        if (!snap.FeedbackValid)
        {
            // Never treat stale/delayed telemetry as mechanical stall
            for (int i = 0; i < _n; i++)
            {
                _watchDir[i] = 0;
                _watchSamples[i] = 0;
            }
            return newlySoftStalled;
        }

        int curThresh = Math.Max(
            StallMinCurrentMa,
            (int)Math.Round(currentLimit * StallCurrentRatio, MidpointRounding.ToEven));

        int count = Math.Min(_n, snap.Positions.Length);
        for (int i = 0; i < count; i++)
        {
            int fault = snap.FaultCodes[i];
            int pos = snap.Positions[i];
            int tgt = snap.TargetPositions[i];
            int err = tgt - pos;

            // 1) Firmware-confirmed hard stall / overcurrent / overload fault
            if (Array.IndexOf(StallHardFaults, fault) >= 0)
            {
                _stalled[i] = true;
                _hardFault[i] = true;
                _stallPos[i] = pos;
                if (_stallDir[i] == 0)
                {
                    if (err >= 50) _stallDir[i] = 1;
                    else if (err <= -50) _stallDir[i] = -1;
                }
                _watchDir[i] = 0;
                _watchSamples[i] = 0;
                continue;
            }

            if (_hardFault[i] && fault == 0)
                Reset(i);

            if (!snap.Enabled[i])
            {
                _watchDir[i] = 0;
                _watchSamples[i] = 0;
                if (_stalled[i] && !_hardFault[i])
                    Reset(i);
                continue;
            }

            // 2) Already soft-stalled: remain red & locked until reversed or backed away
            if (_stalled[i])
            {
                if (_stallDir[i] == 1 && pos <= _stallPos[i] - StallReverseReleaseCounts * 2)
                    Reset(i);
                else if (_stallDir[i] == -1 && pos >= _stallPos[i] + StallReverseReleaseCounts * 2)
                    Reset(i);
                continue;
            }

            // 3) Soft stall confirmation: sustained error + torque/current ceiling + no progress
            int pushDir = err >= StallMinErrorCounts ? 1 : (err <= -StallMinErrorCounts ? -1 : 0);
            bool highLoad = snap.TorqueReached[i] && snap.Currents[i] >= curThresh;
            bool lowVel = Math.Abs(snap.Velocities[i]) <= StallMaxAbsVel;

            if (pushDir != 0 && highLoad && lowVel)
            {
                if (_watchDir[i] != pushDir)
                {
                    _watchDir[i] = pushDir;
                    _watchStartT[i] = now;
                    _watchStartPos[i] = pos;
                    _watchSamples[i] = 1;
                }
                else
                {
                    _watchSamples[i]++;
                    int progress = (pos - _watchStartPos[i]) * pushDir;
                    if (progress >= StallMaxProgressCounts)
                    {
                        // Axis is actually moving toward target -> reset timer (not stalled)
                        _watchStartT[i] = now;
                        _watchStartPos[i] = pos;
                        _watchSamples[i] = 1;
                    }
                    else if ((now - _watchStartT[i]) >= StallConfirmSec && _watchSamples[i] >= StallMinSamples)
                    {
                        _stalled[i] = true;
                        _hardFault[i] = false;
                        _stallDir[i] = pushDir;
                        _stallPos[i] = pos;
                        _watchDir[i] = 0;
                        _watchSamples[i] = 0;
                        newlySoftStalled.Add(i);
                    }
                }
            }
            else
            {
                _watchDir[i] = 0;
                _watchSamples[i] = 0;
            }
        }

        return newlySoftStalled;
    }

    public (bool Allowed, int EffectivePos) CheckCommand(int axisIdx, int desiredPos)
    {
        if (axisIdx < 0 || axisIdx >= _n || !_stalled[axisIdx])
            return (true, desiredPos);
        if (_hardFault[axisIdx])
            return (false, _stallPos[axisIdx]);

        int sdir = _stallDir[axisIdx];
        int spos = _stallPos[axisIdx];
        if (sdir == 1)
        {
            if (desiredPos <= spos - StallReverseReleaseCounts)
            {
                Reset(axisIdx);
                return (true, desiredPos);
            }
            return (false, spos);
        }
        if (sdir == -1)
        {
            if (desiredPos >= spos + StallReverseReleaseCounts)
            {
                Reset(axisIdx);
                return (true, desiredPos);
            }
            return (false, spos);
        }
        return (false, spos);
    }
}
