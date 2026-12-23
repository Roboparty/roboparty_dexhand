using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Native;

namespace RpHand.Core.Services;

/// <summary>
/// Realistic 6-axis DH116S kinematic + current + SDO physics simulator implementing <see cref="IHandTransport"/>.
/// Exact 1:1 port of Python DryRunHand from rphand_host/controller.py.
/// </summary>
public sealed class DryRunHand : IHandTransport
{
    private readonly object _lock = new();
    private bool _connected;
    private string _direction = "Right";
    private int _nodeId = 1;
    private int _feedbackDivider = 20; // 50 Hz default
    private readonly bool[] _enabled = new bool[HandConstants.NumAxes];
    private readonly bool[] _homed = [true, true, true, true, true, true];
    private double _homingTimer;
    private bool _estop;
    private readonly bool[] _axisEStop = new bool[HandConstants.NumAxes];
    private bool _linkLost;
    private bool _monitorPaused;
    private ulong _frameSeq;
    private ulong _statusFrameSeq;
    private double _lastFeedbackMono;
    private ulong _requestSeq;
    private ulong _errorLogSeq;
    private int _motionCancelFlag;
    private TransportSdkError _lastError = TransportSdkError.Ok;
    private readonly double[] _pos = new double[HandConstants.NumAxes];
    private readonly double[] _target = new double[HandConstants.NumAxes];
    private readonly double[] _stagedTarget = new double[HandConstants.NumAxes];
    private readonly double[] _vel = new double[HandConstants.NumAxes];
    private readonly double[] _cur = new double[HandConstants.NumAxes];
    private readonly int[] _faults = new int[HandConstants.NumAxes];
    private int _speed = HandConstants.DefaultSpeed;
    private int _currentLimit = HandConstants.DefaultCurrentLimit;
    private readonly int[] _axisSpeed = [.. Enumerable.Repeat(HandConstants.DefaultSpeed, HandConstants.NumAxes)];
    private readonly int[] _axisCurrent = [.. Enumerable.Repeat(HandConstants.DefaultCurrentLimit, HandConstants.NumAxes)];
    private readonly int[] _controlMode = new int[HandConstants.NumAxes];
    private bool _safeCurrentEnable = true;
    private bool _conversion = true;
    private readonly Dictionary<int, (double LimitPos, int BlockDir)> _obstacles = new();
    private double _lastTick = GetMonotonicSeconds();
    private double _lastDrainWall = GetMonotonicSeconds();
    private double _accumS;
    private double _simTimeS = GetMonotonicSeconds();
    private bool _hasEmittedFirstSample;

    private readonly Dictionary<(ushort Index, byte SubIndex), uint> _sdoRam = new();
    private Dictionary<(ushort Index, byte SubIndex), uint> _sdoEeprom = new();
    private readonly Queue<byte[]> _otaRxQueue = new();

    public DryRunHand(IReadOnlyList<Dh116sParam>? paramsList = null)
    {
        SeedSdo(paramsList ?? ResourceLoader.LoadDh116sParams());
    }

    public static double GetMonotonicSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public bool IsDryRun => true;
    public bool IsConnected { get { lock (_lock) return _connected; } }
    public bool IsSimulatedLinkLost { get { lock (_lock) return _linkLost; } }
    public string Direction { get { lock (_lock) return _direction; } }

    private void SeedSdo(IReadOnlyList<Dh116sParam> paramsList)
    {
        foreach (var p in paramsList)
        {
            if (p.SdoAxisIndices.Length == 0)
                continue;
            double scale = Math.Pow(10.0, Math.Max(0, p.DecPlaces));
            int n = Math.Min(HandConstants.NumAxes, p.SdoAxisIndices.Length);
            for (int ax = 0; ax < n; ax++)
            {
                int idx = p.SdoAxisIndices[ax];
                if (idx == 0)
                    continue;
                string rawStr = ax < p.AxisDefaults.Length ? p.AxisDefaults[ax] : p.DefaultValue;
                uint val = ParseParamRaw(rawStr, scale);
                _sdoRam[((ushort)idx, (byte)p.SdoSubIndex)] = val;
            }
        }
        // System / identity SDOs matching protocol.cpp & ota.py
        _sdoRam[(0x200E, 0x1E)] = 122; // V1.22
        _sdoRam[(0x200E, 0x01)] = 122;
        _sdoRam[(0x2030, 0x05)] = 1;   // Right=1, Left=2
        for (int ax = 0; ax < HandConstants.NumAxes; ax++)
            _sdoRam[((ushort)(0x2017 + 0x40 * ax), 0x01)] = 1; // P40.32 safe current
        _sdoEeprom = new Dictionary<(ushort, byte), uint>(_sdoRam);
    }

    private static uint ParseParamRaw(string? s, double scale)
    {
        string trimmed = (s ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return 0;
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hx) ? hx : 0;
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
        {
            long rounded = (long)Math.Round(dv * scale, MidpointRounding.ToEven);
            return unchecked((uint)rounded);
        }
        return 0;
    }

    public bool Connect(ConnectionConfig cfg)
    {
        lock (_lock)
        {
            _direction = string.Equals(cfg.DryRunDirection, "Left", StringComparison.OrdinalIgnoreCase) ? "Left" : "Right";
            _feedbackDivider = Math.Clamp(cfg.FeedbackDivider, 1, 255);
            return ConnectLocked(cfg.NodeId, cfg.Bitrate, cfg.DataBitrate);
        }
    }

    public bool Connect(TransportConnectionOptions options)
    {
        lock (_lock)
        {
            _feedbackDivider = Math.Clamp(options.FeedbackDivider, 1, 255);
            return ConnectLocked(options.NodeId, options.Bitrate, options.DataBitrate);
        }
    }

    public bool ConnectChecked(TransportConnectionOptions options, TransportConnectFilter? filter = null)
    {
        lock (_lock)
        {
            if (filter is not null)
            {
                if (filter.EnforceIdentityCheck && filter.ExpectedHandType != 0 && filter.ExpectedHandType != 2)
                {
                    SetErrorLocked(
                        RphandErrorDomainC.Identity,
                        RphandErrorCodeC.IdentityMismatch,
                        $"Expected hand_type={filter.ExpectedHandType}, actual=2 (DH116S).",
                        "Verify connected hand model or disable strict hand_type filter.");
                    return false;
                }
                if (filter.ExpectedDirection != RphandDirectionC.Unknown)
                {
                    var actualDir = _direction == "Left" ? RphandDirectionC.Left : RphandDirectionC.Right;
                    if (filter.ExpectedDirection != actualDir)
                    {
                        SetErrorLocked(
                            RphandErrorDomainC.Identity,
                            RphandErrorCodeC.IdentityMismatch,
                            $"Expected direction={filter.ExpectedDirection}, actual={actualDir}.",
                            "Select matching Left/Right hand direction before connecting.");
                        return false;
                    }
                }
            }
            _feedbackDivider = Math.Clamp(options.FeedbackDivider, 1, 255);
            return ConnectLocked(options.NodeId, options.Bitrate, options.DataBitrate);
        }
    }

    public bool ConnectOta(TransportConnectionOptions options) => Connect(options);

    private void SetErrorLocked(
        RphandErrorDomainC domain,
        RphandErrorCodeC code,
        string message,
        string recoveryHint,
        bool retryable = false,
        bool autoStopped = false,
        long rawCode = 0)
    {
        _lastError = new TransportSdkError(
            Domain: domain,
            Code: code,
            RawCode: rawCode,
            LogId: ++_errorLogSeq,
            Retryable: retryable,
            AutoStopped: autoStopped,
            DeviceId: $"sim-canfd0:node{_nodeId}",
            Message: message,
            RecoveryHint: recoveryHint);
    }

    private bool ConnectLocked(int nodeId, int bitrate, int dataBitrate)
    {
        _connected = true;
        _nodeId = nodeId;
        _sdoRam[(0x2030, 0x05)] = _direction == "Left" ? 2u : 1u;
        _sdoRam[(0x201D, 0x11)] = (uint)nodeId;
        _sdoRam[(0x201D, 0x12)] = (uint)Math.Max(10, bitrate / 1000);
        _sdoRam[(0x201D, 0x13)] = (uint)Math.Max(10, dataBitrate / 1000);
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            _enabled[i] = true;
            _homed[i] = true;
            _faults[i] = 0;
            _axisEStop[i] = false;
            _pos[i] = 0.0;
            _target[i] = 0.0;
            _stagedTarget[i] = 0.0;
            _vel[i] = 0.0;
            _cur[i] = 0.0;
        }
        _estop = false;
        _linkLost = false;
        _monitorPaused = false;
        _obstacles.Clear();
        double now = GetMonotonicSeconds();
        _lastTick = now;
        _lastDrainWall = now;
        _accumS = 0.0;
        _simTimeS = now;
        _hasEmittedFirstSample = false;
        _frameSeq = 0;
        _statusFrameSeq = 0;
        _lastFeedbackMono = now;
        _lastError = TransportSdkError.Ok;
        Interlocked.Exchange(ref _motionCancelFlag, 0);
        return true;
    }

    public void SetDirection(string direction)
    {
        lock (_lock)
        {
            _direction = string.Equals(direction, "Left", StringComparison.OrdinalIgnoreCase) ? "Left" : "Right";
            _sdoRam[(0x2030, 0x05)] = _direction == "Left" ? 2u : 1u;
        }
    }

    public void SetSimulatedLinkLost(bool lost)
    {
        lock (_lock)
        {
            _linkLost = lost;
            if (!lost)
            {
                double dtStep = Math.Max(0.001, _feedbackDivider / 1000.0);
                _lastDrainWall = GetMonotonicSeconds() - Math.Max(0.02, dtStep);
            }
        }
    }

    public void Disconnect()
    {
        lock (_lock)
        {
            Array.Clear(_enabled);
            Array.Clear(_vel);
            Array.Clear(_cur);
            _connected = false;
        }
    }

    public void PrepareDisconnect()
    {
        Stop(0);
        Disable(0);
    }

    public void SetConversion(bool enabled)
    {
        lock (_lock) _conversion = enabled;
    }

    public RphandLifecycleStateC GetLifecycleState()
    {
        lock (_lock)
        {
            if (!_connected)
                return RphandLifecycleStateC.Disconnected;
            if (_linkLost)
                return RphandLifecycleStateC.LinkLost;
            if (_estop)
                return RphandLifecycleStateC.EStop;
            for (int i = 0; i < HandConstants.NumAxes; i++)
            {
                if (_faults[i] != 0)
                    return RphandLifecycleStateC.Fault;
            }
            if (_homingTimer > 0.0)
                return RphandLifecycleStateC.Homing;
            bool anyEnabled = false;
            bool anyMoving = false;
            for (int i = 0; i < HandConstants.NumAxes; i++)
            {
                if (_enabled[i]) anyEnabled = true;
                if (Math.Abs(_vel[i]) > 10.0) anyMoving = true;
            }
            if (!anyEnabled)
                return RphandLifecycleStateC.ConnectedDisabled;
            return anyMoving ? RphandLifecycleStateC.Moving : RphandLifecycleStateC.EnabledIdle;
        }
    }

    public TransportSdkError GetLastSdkError()
    {
        lock (_lock)
            return _lastError;
    }

    public bool Enable(int axisId = 0)
    {
        lock (_lock)
        {
            if (!_connected)
            {
                SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.NotConnected,
                    "Device is not connected.", "Connect to the hand before enabling axes.");
                return false;
            }
            if (_estop)
            {
                SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.EStopActive,
                    "Cannot enable while E-Stop is active.", "Verify clearance and call ClearEStop() first.",
                    autoStopped: true);
                return false;
            }
            if (axisId == 0)
            {
                for (int i = 0; i < HandConstants.NumAxes; i++)
                {
                    if (_faults[i] == 0)
                    {
                        _enabled[i] = true;
                        _target[i] = _pos[i];
                    }
                }
            }
            else if (axisId is >= 1 and <= HandConstants.NumAxes && _faults[axisId - 1] == 0)
            {
                int i = axisId - 1;
                _enabled[i] = true;
                _target[i] = _pos[i];
            }
            _lastError = TransportSdkError.Ok;
            return true;
        }
    }

    public bool Disable(int axisId = 0)
    {
        lock (_lock)
        {
            if (!_connected)
                return false;
            if (axisId == 0)
            {
                Array.Clear(_enabled);
                Array.Clear(_vel);
            }
            else if (axisId is >= 1 and <= HandConstants.NumAxes)
            {
                int i = axisId - 1;
                _enabled[i] = false;
                _vel[i] = 0.0;
            }
            return true;
        }
    }

    public bool Stop(int axisId = 0)
    {
        lock (_lock)
        {
            if (!_connected)
                return false;
            int start = axisId == 0 ? 0 : axisId - 1;
            int end = axisId == 0 ? HandConstants.NumAxes : axisId;
            for (int i = start; i < end; i++)
            {
                if (i is >= 0 and < HandConstants.NumAxes)
                {
                    _target[i] = _pos[i];
                    _vel[i] = 0.0;
                }
            }
            return true;
        }
    }

    public bool EStop(int axisId = 0)
    {
        lock (_lock)
        {
            if (!_connected)
            {
                SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.NotConnected,
                    "Cannot trigger E-Stop while disconnected.", "Connect to a device first.");
                return false;
            }
            if (axisId is < 0 or > HandConstants.NumAxes)
            {
                SetErrorLocked(RphandErrorDomainC.Argument, RphandErrorCodeC.InvalidAxis,
                    $"Invalid axis id {axisId}.", "Use 0 for all axes or 1..6 for a single axis.");
                return false;
            }
            Interlocked.Exchange(ref _motionCancelFlag, 1);
            _estop = true;
            int start = axisId == 0 ? 0 : axisId - 1;
            int end = axisId == 0 ? HandConstants.NumAxes : axisId;
            for (int i = start; i < end; i++)
            {
                _axisEStop[i] = true;
                _target[i] = _pos[i];
                _vel[i] = 0.0;
                _enabled[i] = false;
            }
            _lastError = TransportSdkError.Ok;
            return true;
        }
    }

    public bool ClearEStop(int axisId = 0)
    {
        lock (_lock)
        {
            if (!_connected)
            {
                SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.NotConnected,
                    "Cannot clear E-Stop while disconnected.", "Connect to a device first.");
                return false;
            }
            if (axisId is < 0 or > HandConstants.NumAxes)
            {
                SetErrorLocked(RphandErrorDomainC.Argument, RphandErrorCodeC.InvalidAxis,
                    $"Invalid axis id {axisId}.", "Use 0 for all axes or 1..6 for a single axis.");
                return false;
            }
            if (axisId == 0)
            {
                Array.Clear(_axisEStop);
                _estop = false;
            }
            else
            {
                _axisEStop[axisId - 1] = false;
                _estop = _axisEStop.Any(x => x);
            }
            // Note: ClearEStop intentionally does NOT re-enable motors; user must manually Enable().
            _lastError = TransportSdkError.Ok;
            return true;
        }
    }

    public void SetEStop(bool active)
    {
        if (active)
            EStop(0);
        else
            ClearEStop(0);
    }

    public bool Home(int axisId = 0)
    {
        lock (_lock)
        {
            if (!_connected || _estop)
                return false;
            int start = axisId == 0 ? 0 : axisId - 1;
            int end = axisId == 0 ? HandConstants.NumAxes : axisId;
            for (int i = start; i < end; i++)
            {
                if (i is >= 0 and < HandConstants.NumAxes)
                {
                    _enabled[i] = true;
                    _homed[i] = false;
                    _target[i] = 0.0;
                }
            }
            _homingTimer = 0.65;
            return true;
        }
    }

    public bool ClearFaults(int axisId = 0)
    {
        lock (_lock)
        {
            if (!_connected)
                return false;
            if (axisId == 0)
                Array.Clear(_faults);
            else if (axisId is >= 1 and <= HandConstants.NumAxes)
                _faults[axisId - 1] = 0;
            return true;
        }
    }

    public void InjectFault(int axisZeroBased, int faultCode)
    {
        lock (_lock)
        {
            if (axisZeroBased is >= 0 and < HandConstants.NumAxes)
            {
                _faults[axisZeroBased] = faultCode & 0x0F;
                if (faultCode != 0)
                {
                    _enabled[axisZeroBased] = false;
                    _vel[axisZeroBased] = 0.0;
                }
            }
        }
    }

    public void SetSimulatedObstacle(int axisZeroBased, int limitPos, int blockDir = 1)
    {
        lock (_lock)
        {
            if (axisZeroBased is >= 0 and < HandConstants.NumAxes)
            {
                _obstacles[axisZeroBased] = (
                    Math.Clamp(limitPos, HandConstants.PositionMin, HandConstants.PositionMax),
                    blockDir >= 0 ? 1 : -1);
            }
        }
    }

    public void ClearSimulatedObstacle(int? axisZeroBased = null)
    {
        lock (_lock)
        {
            if (axisZeroBased is null)
                _obstacles.Clear();
            else
                _obstacles.Remove(axisZeroBased.Value);
        }
    }

    public void SetHomedStateForTest(bool homed)
    {
        lock (_lock)
        {
            for (int i = 0; i < HandConstants.NumAxes; i++)
                _homed[i] = homed;
        }
    }

    public bool SetPositions(ReadOnlySpan<int> positions)
    {
        lock (_lock)
        {
            if (!_connected)
            {
                SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.NotConnected,
                    "Device is not connected.", "Connect to the hand before commanding motion.");
                return false;
            }
            if (_estop)
            {
                SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.EStopActive,
                    "Motion blocked: E-Stop is active.", "Clear E-Stop and re-enable axes manually before commanding motion.",
                    autoStopped: true);
                return false;
            }
            if (positions.Length != HandConstants.NumAxes)
            {
                SetErrorLocked(RphandErrorDomainC.Argument, RphandErrorCodeC.InvalidArgument,
                    $"Expected {HandConstants.NumAxes} axis positions, got {positions.Length}.",
                    "Pass an array of 6 integer positions [0..10000].");
                return false;
            }
            for (int i = 0; i < HandConstants.NumAxes; i++)
            {
                if (_enabled[i] && _faults[i] == 0)
                    _target[i] = Math.Clamp(positions[i], HandConstants.PositionMin, HandConstants.PositionMax);
            }
            _lastError = TransportSdkError.Ok;
            return true;
        }
    }

    public bool SetPosition(int axisId, int position)
    {
        lock (_lock)
        {
            if (!_connected)
            {
                SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.NotConnected,
                    "Device is not connected.", "Connect to the hand before commanding motion.");
                return false;
            }
            if (_estop)
            {
                SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.EStopActive,
                    "Motion blocked: E-Stop is active.", "Clear E-Stop and re-enable axes manually before commanding motion.",
                    autoStopped: true);
                return false;
            }
            if (axisId is < 1 or > HandConstants.NumAxes)
            {
                SetErrorLocked(RphandErrorDomainC.Argument, RphandErrorCodeC.InvalidAxis,
                    $"Invalid axis id {axisId}.", "Axis id must be in range 1..6.");
                return false;
            }
            int i = axisId - 1;
            if (_enabled[i] && _faults[i] == 0)
            {
                _target[i] = Math.Clamp(position, HandConstants.PositionMin, HandConstants.PositionMax);
                _lastError = TransportSdkError.Ok;
                return true;
            }
            SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.WrongLifecycleState,
                $"Axis {axisId} is disabled or faulted.", "Clear faults and enable the axis before commanding motion.");
            return false;
        }
    }

    public bool SetAngles(ReadOnlySpan<float> angles)
    {
        if (angles.Length != HandConstants.NumAxes)
            return false;
        Span<int> pos = stackalloc int[HandConstants.NumAxes];
        bool conv;
        lock (_lock) conv = _conversion;
        for (int i = 0; i < HandConstants.NumAxes; i++)
            pos[i] = HandConstants.PositionFromAngle(i, angles[i], conv);
        return SetPositions(pos);
    }

    public bool SetAngle(int axisId, float angle)
    {
        if (axisId is < 1 or > HandConstants.NumAxes)
            return false;
        bool conv;
        lock (_lock) conv = _conversion;
        int pos = HandConstants.PositionFromAngle(axisId - 1, angle, conv);
        return SetPosition(axisId, pos);
    }

    public bool SetTargetPosition(int axisId, int position)
    {
        lock (_lock)
        {
            if (!_connected || axisId is < 1 or > HandConstants.NumAxes)
                return false;
            _stagedTarget[axisId - 1] = Math.Clamp(position, HandConstants.PositionMin, HandConstants.PositionMax);
            return true;
        }
    }

    public bool SetTargetAngle(int axisId, float angle)
    {
        if (axisId is < 1 or > HandConstants.NumAxes)
            return false;
        bool conv;
        lock (_lock) conv = _conversion;
        return SetTargetPosition(axisId, HandConstants.PositionFromAngle(axisId - 1, angle, conv));
    }

    public bool MoveMotors(int axisId = 0)
    {
        lock (_lock)
        {
            if (!_connected || _estop)
                return false;
            int start = axisId == 0 ? 0 : axisId - 1;
            int end = axisId == 0 ? HandConstants.NumAxes : axisId;
            for (int i = start; i < end; i++)
            {
                if (i is >= 0 and < HandConstants.NumAxes && _enabled[i] && _faults[i] == 0)
                    _target[i] = _stagedTarget[i];
            }
            return true;
        }
    }

    public TransportCommandResult MovePositionsAndWait(ReadOnlySpan<int> positions, TransportMotionOptions? options = null)
    {
        if (!SetPositions(positions))
            return BuildRejectedResult();
        return WaitReached(positions, options);
    }

    public TransportCommandResult MovePositionAndWait(int axisId, int position, TransportMotionOptions? options = null)
    {
        if (!SetPosition(axisId, position))
            return BuildRejectedResult();
        int[] target = new int[HandConstants.NumAxes];
        lock (_lock)
        {
            for (int i = 0; i < HandConstants.NumAxes; i++)
                target[i] = (int)Math.Round(_target[i], MidpointRounding.ToEven);
        }
        return WaitReached(target, options);
    }

    public TransportCommandResult MoveAnglesAndWait(ReadOnlySpan<float> angles, TransportMotionOptions? options = null)
    {
        if (angles.Length != HandConstants.NumAxes)
        {
            lock (_lock)
            {
                SetErrorLocked(RphandErrorDomainC.Argument, RphandErrorCodeC.InvalidArgument,
                    $"Expected {HandConstants.NumAxes} angles, got {angles.Length}.",
                    "Pass an array of 6 joint angles in degrees.");
            }
            return BuildRejectedResult();
        }
        int[] pos = new int[HandConstants.NumAxes];
        bool conv;
        lock (_lock) conv = _conversion;
        for (int i = 0; i < HandConstants.NumAxes; i++)
            pos[i] = HandConstants.PositionFromAngle(i, angles[i], conv);
        return MovePositionsAndWait(pos, options);
    }

    public TransportCommandResult MoveAngleAndWait(int axisId, float angle, TransportMotionOptions? options = null)
    {
        if (axisId is < 1 or > HandConstants.NumAxes)
        {
            lock (_lock)
            {
                SetErrorLocked(RphandErrorDomainC.Argument, RphandErrorCodeC.InvalidAxis,
                    $"Invalid axis id {axisId}.", "Axis id must be in range 1..6.");
            }
            return BuildRejectedResult();
        }
        bool conv;
        lock (_lock) conv = _conversion;
        int pos = HandConstants.PositionFromAngle(axisId - 1, angle, conv);
        return MovePositionAndWait(axisId, pos, options);
    }

    public TransportCommandResult WaitReached(ReadOnlySpan<int> targetPositions, TransportMotionOptions? options = null)
    {
        var opts = options ?? new TransportMotionOptions();
        ulong reqId;
        double startMono = GetMonotonicSeconds();
        ulong sentNs = (ulong)(startMono * 1e9);
        lock (_lock)
        {
            reqId = ++_requestSeq;
            if (!_connected)
            {
                SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.NotConnected,
                    "Device is not connected.", "Connect to the hand first.");
                return BuildRejectedResult(reqId, sentNs);
            }
            if (_estop)
            {
                SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.EStopActive,
                    "Motion wait rejected: E-Stop active.", "Clear E-Stop and re-enable axes.", autoStopped: true);
                return BuildRejectedResult(reqId, sentNs);
            }
            if (targetPositions.Length < HandConstants.NumAxes)
            {
                SetErrorLocked(RphandErrorDomainC.Argument, RphandErrorCodeC.InvalidArgument,
                    "targetPositions must have at least 6 elements.", "Provide 6 target positions.");
                return BuildRejectedResult(reqId, sentNs);
            }
        }

        Interlocked.Exchange(ref _motionCancelFlag, 0);
        int timeoutMs = Math.Max(1, opts.TimeoutMs);
        int pollMs = Math.Clamp(opts.PollIntervalMs, 1, 100);
        int tol = Math.Max(0, opts.PositionTolerance);
        int maxErr = int.MaxValue;

        while (true)
        {
            if (Volatile.Read(ref _motionCancelFlag) != 0)
            {
                lock (_lock)
                {
                    SetErrorLocked(RphandErrorDomainC.Internal, RphandErrorCodeC.Cancelled,
                        "Motion wait cancelled.", "Re-issue command if motion is still desired.");
                    return BuildTerminalResult(reqId, sentNs, startMono, RphandCommandStatusC.Cancelled, maxErr, false, _lastError);
                }
            }

            lock (_lock)
            {
                double now = GetMonotonicSeconds();
                var (_, st) = StepAndBuildStateLocked(pollMs / 1000.0, now);
                if (_estop)
                {
                    SetErrorLocked(RphandErrorDomainC.State, RphandErrorCodeC.EStopActive,
                        "Motion stopped by E-Stop.", "Clear E-Stop before commanding motion.", autoStopped: true);
                    return BuildTerminalResult(reqId, sentNs, startMono, RphandCommandStatusC.Stopped, maxErr, false, _lastError);
                }
                if (_linkLost)
                {
                    SetErrorLocked(RphandErrorDomainC.StaleFeedback, RphandErrorCodeC.FeedbackMissing,
                        "Link lost while waiting for motion completion.", "Verify power and CAN-FD link.", retryable: true);
                    return BuildTerminalResult(reqId, sentNs, startMono, RphandCommandStatusC.Fault, maxErr, false, _lastError);
                }
                if (st.FaultCodes.Any(f => f != 0))
                {
                    SetErrorLocked(RphandErrorDomainC.DeviceFault, RphandErrorCodeC.DeviceFaultActive,
                        "Drive fault active during motion.", "Inspect fault codes and clear faults.", autoStopped: true);
                    return BuildTerminalResult(reqId, sentNs, startMono, RphandCommandStatusC.Fault, maxErr, false, _lastError);
                }

                maxErr = 0;
                bool allReached = true;
                for (int i = 0; i < HandConstants.NumAxes; i++)
                {
                    int err = Math.Abs(st.Positions[i] - targetPositions[i]);
                    if (err > maxErr) maxErr = err;
                    bool axisOk = err <= tol && (!opts.RequirePositionReached || st.PositionReached[i]);
                    if (!axisOk) allReached = false;
                }

                if (allReached)
                {
                    _lastError = TransportSdkError.Ok;
                    return BuildTerminalResult(reqId, sentNs, startMono, RphandCommandStatusC.Reached, maxErr, true, TransportSdkError.Ok);
                }

                double elapsedMs = (now - startMono) * 1000.0;
                if (elapsedMs >= timeoutMs)
                {
                    SetErrorLocked(RphandErrorDomainC.Timeout, RphandErrorCodeC.TimeoutMotion,
                        $"Motion timed out after {timeoutMs} ms (max_error={maxErr}).",
                        "Increase timeout_ms or verify axes are enabled and unobstructed.", retryable: true);
                    return BuildTerminalResult(reqId, sentNs, startMono, RphandCommandStatusC.Timeout, maxErr, false, _lastError);
                }
            }

            Thread.Sleep(pollMs);
        }
    }

    public bool CancelMotion()
    {
        Interlocked.Exchange(ref _motionCancelFlag, 1);
        return true;
    }

    private TransportCommandResult BuildRejectedResult(ulong reqId = 0, ulong sentNs = 0)
    {
        TransportSdkError err;
        lock (_lock) err = _lastError;
        return new TransportCommandResult(
            RequestId: reqId,
            SentTimestampNs: sentNs,
            CompletedTimestampNs: sentNs,
            ElapsedMs: 0,
            Status: RphandCommandStatusC.Rejected,
            MaxPositionError: 0,
            Accepted: false,
            Acked: false,
            Reached: false,
            Error: err);
    }

    private static TransportCommandResult BuildTerminalResult(
        ulong reqId,
        ulong sentNs,
        double startMono,
        RphandCommandStatusC status,
        int maxErr,
        bool reached,
        TransportSdkError err)
    {
        double now = GetMonotonicSeconds();
        uint elapsedMs = (uint)Math.Max(0, (long)Math.Round((now - startMono) * 1000.0));
        return new TransportCommandResult(
            RequestId: reqId,
            SentTimestampNs: sentNs,
            CompletedTimestampNs: (ulong)(now * 1e9),
            ElapsedMs: elapsedMs,
            Status: status,
            MaxPositionError: maxErr == int.MaxValue ? 0 : maxErr,
            Accepted: true,
            Acked: true,
            Reached: reached,
            Error: err);
    }

    public bool SetSpeed(int speed)
    {
        lock (_lock)
        {
            _speed = Math.Clamp(speed, HandConstants.SpeedMin, HandConstants.SpeedMax);
            Array.Fill(_axisSpeed, _speed);
            return true;
        }
    }

    public bool SetCurrentLimit(int currentMa)
    {
        lock (_lock)
        {
            _currentLimit = Math.Clamp(currentMa, HandConstants.CurrentMin, HandConstants.CurrentMax);
            Array.Fill(_axisCurrent, _currentLimit);
            return true;
        }
    }

    public bool SetPositionVelocity(int axisId, int velocity)
    {
        lock (_lock)
        {
            int v = Math.Clamp(velocity, HandConstants.SpeedMin, HandConstants.SpeedMax);
            if (axisId == 0)
            {
                _speed = v;
                Array.Fill(_axisSpeed, v);
            }
            else if (axisId is >= 1 and <= HandConstants.NumAxes)
            {
                _axisSpeed[axisId - 1] = v;
            }
            return true;
        }
    }

    public bool SetMaxCurrent(int axisId, int currentMa)
    {
        lock (_lock)
        {
            int c = Math.Clamp(currentMa, HandConstants.CurrentMin, HandConstants.CurrentMax);
            if (axisId == 0)
            {
                _currentLimit = c;
                Array.Fill(_axisCurrent, c);
            }
            else if (axisId is >= 1 and <= HandConstants.NumAxes)
            {
                _axisCurrent[axisId - 1] = c;
            }
            return true;
        }
    }

    public bool ApplyMotionParams(int axisId = 0) => IsConnected;
    public bool ResendConfig() => IsConnected;

    public bool SetControlMode(int axisId, int mode)
    {
        lock (_lock)
        {
            if (axisId == 0)
            {
                Array.Fill(_controlMode, mode);
                for (int i = 0; i < HandConstants.NumAxes; i++)
                    _target[i] = _pos[i];
            }
            else if (axisId is >= 1 and <= HandConstants.NumAxes)
            {
                _controlMode[axisId - 1] = mode;
                _target[axisId - 1] = _pos[axisId - 1];
            }
            return true;
        }
    }

    public int? GetControlMode(int axisId)
    {
        lock (_lock)
        {
            int idx = axisId is >= 1 and <= HandConstants.NumAxes ? axisId - 1 : 0;
            return _controlMode[idx];
        }
    }

    public bool SetSafeCurrentEnable(bool enabled)
    {
        lock (_lock)
        {
            _safeCurrentEnable = enabled;
            uint val = enabled ? 1u : 0u;
            for (int ax = 0; ax < HandConstants.NumAxes; ax++)
                _sdoRam[((ushort)(0x2017 + 0x40 * ax), 0x01)] = val;
            return true;
        }
    }

    public bool? GetSafeCurrentEnable() { lock (_lock) return _safeCurrentEnable; }

    public bool SetFeedbackDivider(int divider)
    {
        lock (_lock)
        {
            _feedbackDivider = Math.Clamp(divider, 1, 255);
            return true;
        }
    }

    public int GetFeedbackDivider() { lock (_lock) return _feedbackDivider; }

    public int? GetHandType() => 2;
    public TransportDofInfo? GetDof() => new(11, 6);
    public RphandDirectionC GetHandDirection() { lock (_lock) return _direction == "Left" ? RphandDirectionC.Left : RphandDirectionC.Right; }
    public string? GetFirmwareVersion() => "V1.22.0-sim";
    public string? GetSerialNumber() { lock (_lock) return $"RP116S-SIM-{_direction[0]}{_nodeId:D3}"; }
    public int? GetCanNodeId() { lock (_lock) return _nodeId; }

    public TransportCapabilities? GetCapabilities() => new(
        ControlModeMask: 0x3Fu,
        VerifiedControlModeMask: 0x01u,
        SupportsCanfd: true,
        SupportsStandardCan: false,
        SupportsSdoRead: true,
        SupportsSdoWrite: true,
        SupportsEepromSave: true,
        SupportsTemperature: false,
        SupportsTactile: false,
        SupportsForceControl: false,
        SupportsOta: false);

    public TransportDeviceInfo? GetDeviceInfo()
    {
        lock (_lock)
        {
            return new TransportDeviceInfo(
                HandType: 2,
                HardwareHandType: 2,
                Direction: _direction == "Left" ? RphandDirectionC.Left : RphandDirectionC.Right,
                NodeId: _nodeId,
                ActiveAxes: HandConstants.NumAxes,
                TotalDof: 11,
                Backend: RphandBackendC.SocketCan,
                IdentityVerified: _connected,
                Model: "DH116S",
                SerialNumber: $"RP116S-SIM-{_direction[0]}{_nodeId:D3}",
                FirmwareVersion: "V1.22.0-sim",
                ProtocolVersion: HandConstants.ProtocolVersion,
                TransportId: "sim-canfd0",
                Capabilities: GetCapabilities()!);
        }
    }

    public IReadOnlyList<TransportJointSpec> GetJointSpecs()
    {
        int[] coupledDof = [1, 2, 2, 2, 2, 2];
        var list = new List<TransportJointSpec>(HandConstants.NumAxes);
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            var ax = HandConstants.Dh116sAxes[i];
            list.Add(new TransportJointSpec(
                AxisId: ax.AxisId,
                ArrayIndex: i,
                PositionMin: HandConstants.PositionMin,
                PositionMax: HandConstants.PositionMax,
                PositionZero: 0,
                AngleMinDeg: (float)ax.MinAngle,
                AngleMaxDeg: (float)ax.MaxAngle,
                AngleZeroDeg: 0f,
                DefaultVelocity: HandConstants.DefaultSpeed,
                MinVelocity: HandConstants.SpeedMin,
                MaxVelocity: HandConstants.SpeedMax,
                DefaultCurrentMa: HandConstants.DefaultCurrentLimit,
                MinCurrentMa: HandConstants.CurrentMin,
                MaxCurrentMa: HandConstants.CurrentMax,
                MechanicalDofCoupled: coupledDof[i],
                UsesQuadraticLinkage: i >= 2,
                Code: $"J{ax.AxisId}",
                NameEn: ax.NameEn,
                NameZh: ax.NameZh,
                PositiveDirection: i == 0 ? "Opposition / Adduction" : "Flexion",
                PositionUnit: "counts [0..10000]",
                AngleUnit: "deg",
                LeftRightMapping: "Symmetric 0..10000 joint space; mirrored URDF frame"));
        }
        return list;
    }
    public TransportAngleLimits? GetAngleLimits(int axisId) =>
        axisId is >= 1 and <= HandConstants.NumAxes
            ? new((float)HandConstants.Dh116sAxes[axisId - 1].MinAngle, (float)HandConstants.Dh116sAxes[axisId - 1].MaxAngle)
            : null;
    public int? GetPositionVelocity(int axisId) { lock (_lock) return axisId is >= 1 and <= HandConstants.NumAxes ? _axisSpeed[axisId - 1] : _speed; }
    public int? GetMaxCurrent(int axisId) { lock (_lock) return axisId is >= 1 and <= HandConstants.NumAxes ? _axisCurrent[axisId - 1] : _currentLimit; }

    public TransportSdoValue ReadSdo(ushort index, byte subindex, int timeoutMs = 200)
    {
        lock (_lock)
        {
            string tx = $"40 {index & 0xFF:X2} {(index >> 8) & 0xFF:X2} {subindex:X2} 00 00 00 00";
            if (_sdoRam.TryGetValue((index, subindex), out uint v))
            {
                string rx = $"43 {index & 0xFF:X2} {(index >> 8) & 0xFF:X2} {subindex:X2} {v & 0xFF:X2} {(v >> 8) & 0xFF:X2} {(v >> 16) & 0xFF:X2} {(v >> 24) & 0xFF:X2}";
                return new TransportSdoValue(true, v, 0, tx, rx);
            }
            if (index is >= 0x2000 and <= 0x21FF)
            {
                string rx = $"4B {index & 0xFF:X2} {(index >> 8) & 0xFF:X2} {subindex:X2} 00 00 00 00";
                return new TransportSdoValue(true, 0, 0, tx, rx);
            }
            string abortRx = $"80 {index & 0xFF:X2} {(index >> 8) & 0xFF:X2} {subindex:X2} 00 00 02 06";
            return new TransportSdoValue(false, 0, 0x06020000, tx, abortRx);
        }
    }

    public TransportSdoValue WriteSdo(ushort index, byte subindex, uint value, int byteSize = 2, int timeoutMs = 200)
    {
        lock (_lock)
        {
            byte cmd = byteSize switch { 1 => 0x2F, 4 => 0x23, _ => 0x2B };
            string tx = $"{cmd:X2} {index & 0xFF:X2} {(index >> 8) & 0xFF:X2} {subindex:X2} {value & 0xFF:X2} {(value >> 8) & 0xFF:X2} {(value >> 16) & 0xFF:X2} {(value >> 24) & 0xFF:X2}";
            _sdoRam[(index, subindex)] = value;
            if (index >= 0x2017 && index <= 0x2157 && (index - 0x2017) % 0x40 == 0 && subindex == 1)
                _safeCurrentEnable = value != 0;
            string rx = $"60 {index & 0xFF:X2} {(index >> 8) & 0xFF:X2} {subindex:X2} 00 00 00 00";
            return new TransportSdoValue(true, value, 0, tx, rx);
        }
    }

    public bool SaveSdo()
    {
        lock (_lock)
        {
            _sdoEeprom = new Dictionary<(ushort, byte), uint>(_sdoRam);
            return true;
        }
    }

    public bool SetMonitorPaused(bool paused) { lock (_lock) { _monitorPaused = paused; return true; } }
    public bool IsMonitorPaused() { lock (_lock) return _monitorPaused; }
    public bool IsReceiveFailed() { lock (_lock) return _linkLost; }
    public bool SetOtaSendData(ReadOnlySpan<byte> data) => IsConnected && !data.IsEmpty;
    public byte[]? GetOtaRecvData(int timeoutMs = 500) { lock (_lock) return _otaRxQueue.Count > 0 ? _otaRxQueue.Dequeue() : null; }
    public void ClearOtaRecvQueue() { lock (_lock) _otaRxQueue.Clear(); }

    public TransportHandState GetState()
    {
        lock (_lock)
        {
            return StepAndBuildStateLocked(dtOverride: 0.0, now: GetMonotonicSeconds()).State;
        }
    }

    public TransportStateSnapshot GetStateSnapshot()
    {
        lock (_lock)
        {
            double now = GetMonotonicSeconds();
            var (_, st) = StepAndBuildStateLocked(dtOverride: 0.0, now: now);
            uint ageMs = _frameSeq == 0
                ? 0u
                : (uint)Math.Max(0, (long)Math.Round((now - _lastFeedbackMono) * 1000.0));
            RphandStateQualityC quality;
            if (!_connected || _frameSeq == 0)
                quality = RphandStateQualityC.Uninitialized;
            else if (_linkLost)
                quality = RphandStateQualityC.LinkLost;
            else if (_faults.Any(f => f != 0))
                quality = RphandStateQualityC.Fault;
            else if (ageMs > 100u)
                quality = RphandStateQualityC.Stale;
            else
                quality = RphandStateQualityC.Ok;

            var stopped = new bool[HandConstants.NumAxes];
            for (int i = 0; i < HandConstants.NumAxes; i++)
                stopped[i] = Math.Abs(_vel[i]) <= 10.0;

            return new TransportStateSnapshot(
                State: st,
                TimestampNs: (ulong)(now * 1e9),
                FrameSeq: _frameSeq,
                StatusFrameSeq: _statusFrameSeq,
                AgeMs: ageMs,
                Quality: quality,
                Stopped: stopped,
                EmergencyStopped: (bool[])_axisEStop.Clone(),
                TemperatureValid: false,
                TemperaturesC: new float[HandConstants.NumAxes]);
        }
    }

    public string BuildSupportBundleJson()
    {
        var dev = GetDeviceInfo();
        var caps = GetCapabilities();
        var snap = GetStateSnapshot();
        var err = GetLastSdkError();
        var lifecycle = GetLifecycleState();

        var payload = new
        {
            schema = "rphand.support_bundle.v1",
            generated_utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            mode = "dryrun",
            host_version = HandConstants.HostVersion,
            sdk_version = HandConstants.SdkVersion,
            protocol_version = HandConstants.ProtocolVersion,
            lifecycle_state = lifecycle.ToString(),
            device_info = dev,
            capabilities = caps,
            state_snapshot = new
            {
                quality = snap.Quality.ToString(),
                age_ms = snap.AgeMs,
                frame_seq = snap.FrameSeq,
                status_frame_seq = snap.StatusFrameSeq,
                timestamp_ns = snap.TimestampNs,
                feedback_valid = snap.State.FeedbackValid,
                positions = snap.State.Positions,
                currents = snap.State.Currents,
                enabled = snap.State.Enabled,
                homed = snap.State.Homed,
                fault_codes = snap.State.FaultCodes,
                emergency_stopped = snap.EmergencyStopped,
                temperature_valid = snap.TemperatureValid,
            },
            last_error = new
            {
                domain = err.Domain.ToString(),
                code = (uint)err.Code,
                code_name = err.Code.ToString(),
                raw_code = err.RawCode,
                log_id = err.LogId,
                retryable = err.Retryable,
                auto_stopped = err.AutoStopped,
                device_id = err.DeviceId,
                message = err.Message,
                recovery_hint = err.RecoveryHint,
            },
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    public bool ExportSupportBundle(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            lock (_lock)
            {
                SetErrorLocked(RphandErrorDomainC.Argument, RphandErrorCodeC.InvalidArgument,
                    "Support bundle output path is empty.", "Provide a valid destination .json file path.");
            }
            return false;
        }
        try
        {
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string json = BuildSupportBundleJson();
            File.WriteAllText(outputPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                SetErrorLocked(RphandErrorDomainC.Internal, RphandErrorCodeC.InternalError,
                    $"Failed to write support bundle: {ex.Message}",
                    "Check destination directory permissions and disk space.");
            }
            return false;
        }
    }

    public int DrainFeedbackSamples(List<TransportHandSample> destination)
    {
        destination.Clear();
        lock (_lock)
        {
            if (!_connected || _linkLost)
                return 0;

            double now = GetMonotonicSeconds();
            double dtStep = Math.Max(0.001, _feedbackDivider / 1000.0);
            double wallDt = Math.Clamp(now - _lastDrainWall, 0.0, 0.15);
            _lastDrainWall = now;
            _accumS += wallDt;
            int steps = (int)(_accumS / dtStep);
            if (steps <= 0)
            {
                if (!_hasEmittedFirstSample)
                    steps = 1;
                else
                    return 0;
            }
            steps = Math.Min(steps, 12);
            _accumS = Math.Max(0.0, _accumS - steps * dtStep);
            _hasEmittedFirstSample = true;

            for (int s = 0; s < steps; s++)
            {
                _simTimeS += dtStep;
                var (_, state) = StepAndBuildStateLocked(dtStep, _simTimeS);
                _frameSeq++;
                _statusFrameSeq++;
                destination.Add(new TransportHandSample(_simTimeS, state));
            }
            _lastFeedbackMono = now;
            return destination.Count;
        }
    }

    public HandSnapshot StepAndSnapshot(double? dt = null)
    {
        lock (_lock)
        {
            double now = GetMonotonicSeconds();
            double stepDt = dt ?? Math.Clamp(now - _lastTick, 0.001, 0.1);
            var (targets, st) = StepAndBuildStateLocked(stepDt, now);
            bool linkOk = _connected && !_linkLost;
            return new HandSnapshot
            {
                Timestamp = now,
                Connected = _connected,
                FeedbackValid = linkOk,
                Positions = st.Positions,
                TargetPositions = targets,
                Angles = st.Angles,
                Velocities = st.Velocities,
                Currents = st.Currents,
                Enabled = st.Enabled,
                Homed = st.Homed,
                PositionReached = st.PositionReached,
                TorqueReached = st.TorqueReached,
                StatusRaw = st.StatusRaw,
                FaultCodes = st.FaultCodes,
                FeedbackHz = linkOk ? (1000.0 / Math.Max(1, _feedbackDivider)) : 0.0,
                LinkLost = _linkLost,
            };
        }
    }

    private (int[] Targets, TransportHandState State) StepAndBuildStateLocked(double dtOverride, double now)
    {
        double dt = dtOverride;
        _lastTick = now;

        if (dt > 0.0 && _homingTimer > 0.0)
        {
            _homingTimer = Math.Max(0.0, _homingTimer - dt);
            if (_homingTimer == 0.0)
            {
                for (int i = 0; i < HandConstants.NumAxes; i++)
                {
                    if (!_homed[i] && _pos[i] < 25.0)
                        _homed[i] = true;
                }
            }
        }

        double maxStep = _speed * dt;
        var positions = new int[HandConstants.NumAxes];
        var targets = new int[HandConstants.NumAxes];
        var angles = new double[HandConstants.NumAxes];
        var vels = new int[HandConstants.NumAxes];
        var curs = new int[HandConstants.NumAxes];
        var reached = new bool[HandConstants.NumAxes];
        var torqueReached = new bool[HandConstants.NumAxes];
        var statusRaw = new byte[HandConstants.NumAxes];

        double tPhase = now * 3.1;
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            bool blocked = false;
            if (dt > 0.0)
            {
                if (_connected && _enabled[i] && !_estop && _faults[i] == 0)
                {
                    double err = _target[i] - _pos[i];
                    bool hasObs = _obstacles.TryGetValue(i, out var obs);
                    if (Math.Abs(err) <= Math.Max(12.0, maxStep * 0.25))
                    {
                        _pos[i] = _target[i];
                        _vel[i] = 0.0;
                    }
                    else
                    {
                        double mag = Math.Min(_speed, Math.Max(600.0, Math.Abs(err) * 7.5));
                        double desiredV = Math.CopySign(mag, err);
                        double nextPos = Math.Clamp(_pos[i] + desiredV * dt, 0.0, 10000.0);
                        if (hasObs)
                        {
                            if (obs.BlockDir > 0 && nextPos >= obs.LimitPos && err > 0)
                            {
                                nextPos = obs.LimitPos;
                                blocked = true;
                            }
                            else if (obs.BlockDir < 0 && nextPos <= obs.LimitPos && err < 0)
                            {
                                nextPos = obs.LimitPos;
                                blocked = true;
                            }
                        }
                        _pos[i] = nextPos;
                        _vel[i] = blocked ? 0.0 : desiredV;
                    }

                    double speedRatio = Math.Abs(_vel[i]) / HandConstants.SpeedMax;
                    double ripple = 6.0 * Math.Sin(tPhase + i * 1.1);
                    double simCur = blocked
                        ? _currentLimit
                        : Math.Clamp(28.0 + speedRatio * 340.0 + (_pos[i] / 10000.0) * 35.0 + ripple, 0.0, _currentLimit);
                    _cur[i] = simCur;
                }
                else
                {
                    _vel[i] = 0.0;
                    _cur[i] = 0.0;
                }
            }

            int posI = (int)Math.Round(_pos[i], MidpointRounding.ToEven);
            int tgtI = (int)Math.Round(_target[i], MidpointRounding.ToEven);
            bool isReached = Math.Abs(tgtI - posI) <= 15;
            bool isTorque = _cur[i] >= Math.Max(100.0, _currentLimit * 0.96);

            int runState = _estop ? 6 : (_homingTimer > 0.0 ? 7 : (Math.Abs(_vel[i]) > 10.0 ? 1 : 0));
            byte rawB0 = (byte)(
                (_enabled[i] ? 1 : 0) |
                ((_homed[i] ? 1 : 0) << 1) |
                ((isReached ? 1 : 0) << 2) |
                ((isTorque ? 1 : 0) << 3) |
                ((runState & 0x07) << 5));

            positions[i] = posI;
            targets[i] = tgtI;
            angles[i] = HandConstants.AngleFromPosition(i, posI, _conversion);
            vels[i] = (int)Math.Round(_vel[i], MidpointRounding.ToEven);
            curs[i] = (int)Math.Round(_cur[i], MidpointRounding.ToEven);
            reached[i] = isReached;
            torqueReached[i] = isTorque;
            statusRaw[i] = rawB0;
        }

        bool linkOk = _connected && !_linkLost;
        var state = new TransportHandState(
            positions,
            angles,
            vels,
            curs,
            (bool[])_enabled.Clone(),
            (bool[])_homed.Clone(),
            reached,
            torqueReached,
            statusRaw,
            (int[])_faults.Clone(),
            linkOk);

        return (targets, state);
    }

    public void Dispose()
    {
        Disconnect();
    }
}
