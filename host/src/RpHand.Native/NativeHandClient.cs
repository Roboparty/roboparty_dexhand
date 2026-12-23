using System.Runtime.InteropServices;
using System.Text;

namespace RpHand.Native;

/// <summary>
/// Ergonomic managed wrapper over <see cref="SafeHandHandle"/> and <see cref="NativeMethods"/>
/// implementing <see cref="IHandTransport"/>.
/// </summary>
public sealed unsafe class NativeHandClient : IHandTransport
{
    private const int DrainBatchCapacity = 128;
    private readonly RphandHandSampleC[] _drainBuffer = new RphandHandSampleC[DrainBatchCapacity];
    private SafeHandHandle? _handle;
    private bool _disposed;

    public bool IsDryRun => false;

    public bool IsConnected =>
        _handle is not null && !_handle.IsInvalid && !_handle.IsClosed &&
        NativeMethods.rphand_is_connected(_handle) == 1;

    private SafeHandHandle EnsureHandle()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _handle ??= SafeHandHandle.Create();
        return _handle;
    }

    public static bool IsLibraryAvailable() => NativeMethods.TryProbeAvailable(out _);

    public static uint GetAbiVersion() => NativeMethods.rphand_c_abi_version();

    public static string GetSdkVersion()
    {
        try
        {
            byte* buf = stackalloc byte[64];
            buf[0] = 0;
            int n = NativeMethods.rphand_sdk_version(buf, 64);
            return n > 0 ? NativeStringHelper.ReadUtf8Fixed(buf, 64) : string.Empty;
        }
        catch (DllNotFoundException)
        {
            return string.Empty;
        }
        catch (EntryPointNotFoundException)
        {
            return string.Empty;
        }
    }

    public static TransportBuildInfo? GetSdkBuildInfo()
    {
        try
        {
            if (NativeMethods.rphand_sdk_build_info(out var raw) == 1)
            {
                return new TransportBuildInfo(
                    GitDirty: raw.GitDirty != 0,
                    SdkVersion: raw.GetSdkVersionString(),
                    GitCommit: raw.GetGitCommitString(),
                    ProtocolVersion: raw.GetProtocolVersionString(),
                    TargetOs: raw.GetTargetOsString(),
                    TargetArch: raw.GetTargetArchString(),
                    License: raw.GetLicenseString());
            }
            return null;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    public static RphandBackendSupportStatusC GetBackendSupportStatus(RphandBackendC backend)
    {
        try
        {
            int status = NativeMethods.rphand_backend_support_status((int)backend);
            return status is >= 0 and <= 3
                ? (RphandBackendSupportStatusC)status
                : RphandBackendSupportStatusC.Unsupported;
        }
        catch (DllNotFoundException)
        {
            return RphandBackendSupportStatusC.Unsupported;
        }
        catch (EntryPointNotFoundException)
        {
            return RphandBackendSupportStatusC.Unsupported;
        }
    }

    public static IReadOnlyList<TransportJointSpec> GetDh116sJointSpecs(RphandDirectionC direction = RphandDirectionC.Unknown)
    {
        try
        {
            var raw = new RphandJointSpecC[6];
            fixed (RphandJointSpecC* p = raw)
            {
                // C ABI contract: returns 1 on success (all 6 entries populated), <=0 on error
                int rc = NativeMethods.rphand_dh116s_joint_specs((int)direction, p);
                return rc == 1 ? ConvertJointSpecs(raw, raw.Length) : [];
            }
        }
        catch (DllNotFoundException)
        {
            return [];
        }
        catch (EntryPointNotFoundException)
        {
            return [];
        }
    }

    public static string GetLastError()
    {
        try
        {
            byte* buf = stackalloc byte[512];
            buf[0] = 0;
            int n = NativeMethods.rphand_get_last_error(buf, 512);
            return n > 0 ? NativeStringHelper.ReadUtf8Fixed(buf, 512) : string.Empty;
        }
        catch (DllNotFoundException)
        {
            return string.Empty;
        }
        catch (EntryPointNotFoundException)
        {
            return string.Empty;
        }
    }

    public bool Connect(TransportConnectionOptions options)
    {
        var h = EnsureHandle();
        return WithNativeOptions(options, nativeOpts => NativeMethods.rphand_connect(h, in nativeOpts) == 1);
    }

    public bool ConnectChecked(TransportConnectionOptions options, TransportConnectFilter? filter = null)
    {
        var h = EnsureHandle();
        return WithNativeOptions(options, nativeOpts =>
        {
            if (filter is null)
                return NativeMethods.rphand_connect_checked(h, in nativeOpts, null) == 1;

            var nativeFilter = new RphandConnectFilterC
            {
                ExpectedHandType = filter.ExpectedHandType,
                ExpectedDirection = (int)filter.ExpectedDirection,
                EnforceIdentityCheck = filter.EnforceIdentityCheck ? (byte)1 : (byte)0,
            };
            return NativeMethods.rphand_connect_checked(h, in nativeOpts, &nativeFilter) == 1;
        });
    }

    public bool ConnectOta(TransportConnectionOptions options)
    {
        var h = EnsureHandle();
        return WithNativeOptions(options, nativeOpts => NativeMethods.rphand_connect_ota(h, in nativeOpts) == 1);
    }

    public void Disconnect()
    {
        if (_handle is not null && !_handle.IsInvalid && !_handle.IsClosed)
            NativeMethods.rphand_disconnect(_handle);
    }

    public void PrepareDisconnect()
    {
        if (_handle is not null && !_handle.IsInvalid && !_handle.IsClosed)
            NativeMethods.rphand_prepare_disconnect(_handle);
    }

    public RphandLifecycleStateC GetLifecycleState()
    {
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
            return RphandLifecycleStateC.Disconnected;
        int rc = NativeMethods.rphand_get_lifecycle_state(_handle);
        return rc is >= 0 and <= 9 ? (RphandLifecycleStateC)rc : RphandLifecycleStateC.Disconnected;
    }

    public TransportSdkError GetLastSdkError()
    {
        if (NativeMethods.rphand_get_last_sdk_error(EnsureHandle(), out var raw) == 1)
            return ConvertSdkError(in raw);
        return TransportSdkError.Ok;
    }

    public bool Enable(int axisId = 0) => NativeMethods.rphand_enable(EnsureHandle(), axisId) == 1;
    public bool Disable(int axisId = 0) => NativeMethods.rphand_disable(EnsureHandle(), axisId) == 1;
    public bool Stop(int axisId = 0) => NativeMethods.rphand_stop(EnsureHandle(), axisId) == 1;
    public bool EStop(int axisId = 0) => NativeMethods.rphand_estop(EnsureHandle(), axisId) == 1;
    public bool ClearEStop(int axisId = 0) => NativeMethods.rphand_clear_estop(EnsureHandle(), axisId) == 1;
    public bool Home(int axisId = 0) => NativeMethods.rphand_home(EnsureHandle(), axisId) == 1;
    public bool ClearFaults(int axisId = 0) => NativeMethods.rphand_clear_faults(EnsureHandle(), axisId) == 1;

    // Note: C ABI signature is rphand_set_control_mode(h, mode, axis)
    public bool SetControlMode(int axisId, int mode) =>
        NativeMethods.rphand_set_control_mode(EnsureHandle(), mode, axisId) == 1;

    public int? GetControlMode(int axisId)
    {
        int rc = NativeMethods.rphand_get_control_mode(EnsureHandle(), axisId);
        return rc >= 0 ? rc : null;
    }

    public bool SetPositions(ReadOnlySpan<int> positions)
    {
        if (positions.Length < 6)
            return false;
        fixed (int* p = positions)
        {
            return NativeMethods.rphand_set_positions(EnsureHandle(), p) == 1;
        }
    }

    public bool SetPosition(int axisId, int position) =>
        NativeMethods.rphand_set_position(EnsureHandle(), axisId, position) == 1;

    public bool SetAngles(ReadOnlySpan<float> angles)
    {
        if (angles.Length < 6)
            return false;
        fixed (float* p = angles)
        {
            return NativeMethods.rphand_set_angles(EnsureHandle(), p) == 1;
        }
    }

    public bool SetAngle(int axisId, float angle) =>
        NativeMethods.rphand_set_angle(EnsureHandle(), axisId, angle) == 1;

    public bool SetTargetPosition(int axisId, int position) =>
        NativeMethods.rphand_set_target_position(EnsureHandle(), axisId, position) == 1;

    public bool SetTargetAngle(int axisId, float angle) =>
        NativeMethods.rphand_set_target_angle(EnsureHandle(), axisId, angle) == 1;

    public bool MoveMotors(int axisId = 0) =>
        NativeMethods.rphand_move_motors(EnsureHandle(), axisId) == 1;

    public TransportCommandResult MovePositionsAndWait(ReadOnlySpan<int> positions, TransportMotionOptions? options = null)
    {
        if (positions.Length < 6)
            return RejectedInvalidArgs("positions must have at least 6 elements");
        var nativeOpts = ToNativeMotionOptions(options);
        RphandCommandResultC res = default;
        fixed (int* p = positions)
        {
            NativeMethods.rphand_move_positions_and_wait(
                EnsureHandle(),
                p,
                options is null ? null : &nativeOpts,
                &res);
        }
        return ConvertCommandResult(in res);
    }

    public TransportCommandResult MovePositionAndWait(int axisId, int position, TransportMotionOptions? options = null)
    {
        var nativeOpts = ToNativeMotionOptions(options);
        RphandCommandResultC res = default;
        NativeMethods.rphand_move_position_and_wait(
            EnsureHandle(),
            axisId,
            position,
            options is null ? null : &nativeOpts,
            &res);
        return ConvertCommandResult(in res);
    }

    public TransportCommandResult MoveAnglesAndWait(ReadOnlySpan<float> angles, TransportMotionOptions? options = null)
    {
        if (angles.Length < 6)
            return RejectedInvalidArgs("angles must have at least 6 elements");
        var nativeOpts = ToNativeMotionOptions(options);
        RphandCommandResultC res = default;
        fixed (float* p = angles)
        {
            NativeMethods.rphand_move_angles_and_wait(
                EnsureHandle(),
                p,
                options is null ? null : &nativeOpts,
                &res);
        }
        return ConvertCommandResult(in res);
    }

    public TransportCommandResult MoveAngleAndWait(int axisId, float angle, TransportMotionOptions? options = null)
    {
        var nativeOpts = ToNativeMotionOptions(options);
        RphandCommandResultC res = default;
        NativeMethods.rphand_move_angle_and_wait(
            EnsureHandle(),
            axisId,
            angle,
            options is null ? null : &nativeOpts,
            &res);
        return ConvertCommandResult(in res);
    }

    public TransportCommandResult WaitReached(ReadOnlySpan<int> targetPositions, TransportMotionOptions? options = null)
    {
        if (targetPositions.Length < 6)
            return RejectedInvalidArgs("targetPositions must have at least 6 elements");
        var nativeOpts = ToNativeMotionOptions(options);
        RphandCommandResultC res = default;
        fixed (int* p = targetPositions)
        {
            NativeMethods.rphand_wait_reached(
                EnsureHandle(),
                p,
                options is null ? null : &nativeOpts,
                &res);
        }
        return ConvertCommandResult(in res);
    }

    public bool CancelMotion() =>
        NativeMethods.rphand_cancel_motion(EnsureHandle()) == 1;

    public bool SetSpeed(int speed) =>
        NativeMethods.rphand_set_speed(EnsureHandle(), speed) == 1;

    public bool SetCurrentLimit(int currentMa) =>
        NativeMethods.rphand_set_current_limit(EnsureHandle(), currentMa) == 1;

    public bool SetPositionVelocity(int axisId, int velocity) =>
        NativeMethods.rphand_set_position_velocity(EnsureHandle(), axisId, velocity) == 1;

    public bool SetMaxCurrent(int axisId, int currentMa) =>
        NativeMethods.rphand_set_max_current(EnsureHandle(), axisId, currentMa) == 1;

    public bool ApplyMotionParams(int axisId = 0) =>
        NativeMethods.rphand_apply_motion_params(EnsureHandle(), axisId) == 1;

    public bool ResendConfig() =>
        NativeMethods.rphand_resend_config(EnsureHandle()) == 1;

    public TransportHandState GetState()
    {
        if (NativeMethods.rphand_get_state(EnsureHandle(), out RphandHandStateC raw) == 1)
            return ConvertState(in raw);
        return EmptyState();
    }

    public TransportStateSnapshot GetStateSnapshot()
    {
        if (NativeMethods.rphand_get_state_snapshot(EnsureHandle(), out RphandStateSnapshotC raw) == 1)
            return ConvertStateSnapshot(in raw);
        return new TransportStateSnapshot(
            EmptyState(),
            0,
            0,
            0,
            0,
            RphandStateQualityC.Uninitialized,
            new bool[6],
            new bool[6],
            false,
            new float[6]);
    }

    public int DrainFeedbackSamples(List<TransportHandSample> destination)
    {
        destination.Clear();
        var h = EnsureHandle();
        int total = 0;
        fixed (RphandHandSampleC* buf = _drainBuffer)
        {
            while (true)
            {
                int n = NativeMethods.rphand_drain_feedback_samples(h, buf, DrainBatchCapacity);
                if (n <= 0)
                    break;
                for (int i = 0; i < n; i++)
                    destination.Add(new TransportHandSample(buf[i].TimestampS, ConvertState(in buf[i].State)));
                total += n;
                if (n < DrainBatchCapacity)
                    break;
            }
        }
        return total;
    }

    public bool SetFeedbackDivider(int divider) =>
        NativeMethods.rphand_set_feedback_divider(EnsureHandle(), divider) == 1;

    public int GetFeedbackDivider() =>
        NativeMethods.rphand_get_feedback_divider(EnsureHandle());

    public TransportDeviceInfo? GetDeviceInfo()
    {
        if (NativeMethods.rphand_get_device_info(EnsureHandle(), out var raw) == 1)
            return ConvertDeviceInfo(in raw);
        return null;
    }

    public TransportCapabilities? GetCapabilities()
    {
        if (NativeMethods.rphand_get_capabilities(EnsureHandle(), out var raw) == 1)
            return ConvertCapabilities(in raw);
        return null;
    }

    public IReadOnlyList<TransportJointSpec> GetJointSpecs()
    {
        var raw = new RphandJointSpecC[6];
        fixed (RphandJointSpecC* p = raw)
        {
            // C ABI contract: returns 1 on success (all 6 entries populated), <=0 on error
            int rc = NativeMethods.rphand_get_joint_specs(EnsureHandle(), p);
            return rc == 1 ? ConvertJointSpecs(raw, raw.Length) : [];
        }
    }

    public int? GetHandType() =>
        NativeMethods.rphand_get_hand_type(EnsureHandle(), out int v) == 1 ? v : null;

    public TransportDofInfo? GetDof() =>
        NativeMethods.rphand_get_dof(EnsureHandle(), out var d) == 1
            ? new TransportDofInfo(d.Total, d.Active)
            : null;

    public RphandDirectionC GetHandDirection() =>
        NativeMethods.rphand_get_hand_direction(EnsureHandle(), out int d) == 1
            ? (RphandDirectionC)d
            : RphandDirectionC.Unknown;

    public string? GetFirmwareVersion()
    {
        byte* buf = stackalloc byte[128];
        buf[0] = 0;
        // C ABI contract: returns 1 = has value (NUL-terminated string in buf), 0 = nullopt, <0 = error
        int rc = NativeMethods.rphand_get_firmware_version(EnsureHandle(), buf, 128);
        if (rc <= 0)
            return null;
        string s = NativeStringHelper.ReadUtf8Fixed(buf, 128);
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public string? GetSerialNumber()
    {
        byte* buf = stackalloc byte[128];
        buf[0] = 0;
        // C ABI contract: returns 1 = has value (NUL-terminated string in buf), 0 = nullopt, <0 = error
        int rc = NativeMethods.rphand_get_serial_number(EnsureHandle(), buf, 128);
        if (rc <= 0)
            return null;
        string s = NativeStringHelper.ReadUtf8Fixed(buf, 128);
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public int? GetCanNodeId() =>
        NativeMethods.rphand_get_can_node_id(EnsureHandle(), out int nid) == 1 ? nid : null;

    public TransportAngleLimits? GetAngleLimits(int axisId) =>
        NativeMethods.rphand_get_angle_limits(EnsureHandle(), axisId, out var lim) == 1
            ? new TransportAngleLimits(lim.MinAngle, lim.MaxAngle)
            : null;

    public int? GetPositionVelocity(int axisId) =>
        NativeMethods.rphand_get_position_velocity(EnsureHandle(), axisId, out int v) == 1 ? v : null;

    public int? GetMaxCurrent(int axisId) =>
        NativeMethods.rphand_get_max_current(EnsureHandle(), axisId, out int c) == 1 ? c : null;

    public bool? GetSafeCurrentEnable() =>
        NativeMethods.rphand_get_safe_current_enable(EnsureHandle(), out byte b) == 1 ? b != 0 : null;

    public bool SetSafeCurrentEnable(bool enabled) =>
        NativeMethods.rphand_set_safe_current_enable(EnsureHandle(), enabled ? (byte)1 : (byte)0) == 1;

    public TransportSdoValue ReadSdo(ushort index, byte subindex, int timeoutMs = 200)
    {
        if (NativeMethods.rphand_read_sdo(EnsureHandle(), index, subindex, timeoutMs, out var res) >= 0)
            return new TransportSdoValue(res.Ok != 0, res.Value, res.AbortCode);
        return new TransportSdoValue(false, 0, 0x05040000);
    }

    public TransportSdoValue WriteSdo(ushort index, byte subindex, uint value, int byteSize = 2, int timeoutMs = 200)
    {
        if (NativeMethods.rphand_write_sdo(EnsureHandle(), index, subindex, value, byteSize, timeoutMs, out var res) >= 0)
            return new TransportSdoValue(res.Ok != 0, res.Value, res.AbortCode);
        return new TransportSdoValue(false, 0, 0x05040000);
    }

    public bool SaveSdo() => NativeMethods.rphand_save_sdo(EnsureHandle()) == 1;

    public bool SetMonitorPaused(bool paused) =>
        NativeMethods.rphand_set_monitor_paused(EnsureHandle(), paused ? (byte)1 : (byte)0) == 1;

    public bool IsMonitorPaused() =>
        NativeMethods.rphand_is_monitor_paused(EnsureHandle()) == 1;

    public bool IsReceiveFailed()
    {
        try
        {
            return NativeMethods.rphand_is_receive_failed(EnsureHandle()) == 1;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public bool SetOtaSendData(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return false;
        fixed (byte* p = data)
        {
            return NativeMethods.rphand_set_ota_send_data(EnsureHandle(), p, data.Length) == 1;
        }
    }

    public byte[]? GetOtaRecvData(int timeoutMs = 500)
    {
        byte* buf = stackalloc byte[128];
        int n = NativeMethods.rphand_get_ota_recv_data(EnsureHandle(), buf, 128, timeoutMs);
        if (n <= 0)
            return null;
        var outArr = new byte[Math.Min(n, 128)];
        Marshal.Copy((nint)buf, outArr, 0, outArr.Length);
        return outArr;
    }

    public void ClearOtaRecvQueue() =>
        NativeMethods.rphand_clear_ota_recv_queue(EnsureHandle());

    public bool ExportSupportBundle(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            return false;
        nint pPath = Marshal.StringToCoTaskMemUTF8(outputPath);
        try
        {
            return NativeMethods.rphand_export_support_bundle(EnsureHandle(), (byte*)pPath) == 1;
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUTF8(pPath);
        }
    }

    public string BuildSupportBundleJson()
    {
        var h = EnsureHandle();
        int required = NativeMethods.rphand_build_support_bundle_json(h, null, 0);
        if (required <= 0)
            return string.Empty;
        var buf = new byte[required + 1];
        fixed (byte* p = buf)
        {
            int written = NativeMethods.rphand_build_support_bundle_json(h, p, buf.Length);
            return written > 0 ? NativeStringHelper.ReadUtf8Fixed(p, buf.Length) : string.Empty;
        }
    }

    /* Static Bus Scan & Adapter Enumeration */
    public static List<TransportBaudrateProfile> DefaultScanBaudrates()
    {
        var buf = new RphandBaudrateProfileC[32];
        fixed (RphandBaudrateProfileC* p = buf)
        {
            int n = NativeMethods.rphand_default_scan_baudrates(p, buf.Length);
            var list = new List<TransportBaudrateProfile>(Math.Max(0, n));
            for (int i = 0; i < Math.Min(n, buf.Length); i++)
            {
                list.Add(new TransportBaudrateProfile(
                    buf[i].Bitrate,
                    buf[i].DataBitrate,
                    buf[i].ArbSamplePoint,
                    buf[i].DataSamplePoint));
            }
            return list;
        }
    }

    public static List<TransportScannedNode> ScanNodes(
        TransportConnectionOptions options,
        int idMin = 1,
        int idMax = 16,
        int timeoutMs = 60)
    {
        return WithNativeOptions(options, nativeOpts =>
        {
            var buf = new RphandScannedNodeC[32];
            fixed (RphandScannedNodeC* p = buf)
            {
                int n = NativeMethods.rphand_scan_nodes(in nativeOpts, idMin, idMax, timeoutMs, p, buf.Length);
                return ConvertScannedNodes(buf, n);
            }
        });
    }

    public static List<TransportScannedNode> ScanBus(
        TransportConnectionOptions options,
        IReadOnlyList<TransportBaudrateProfile>? profiles = null,
        int idMin = 1,
        int idMax = 16,
        int timeoutMs = 60)
    {
        return WithNativeOptions(options, nativeOpts =>
        {
            var buf = new RphandScannedNodeC[32];
            RphandBaudrateProfileC[]? nativeProfiles = null;
            if (profiles is { Count: > 0 })
            {
                nativeProfiles = new RphandBaudrateProfileC[profiles.Count];
                for (int i = 0; i < profiles.Count; i++)
                {
                    nativeProfiles[i] = new RphandBaudrateProfileC
                    {
                        Bitrate = profiles[i].Bitrate,
                        DataBitrate = profiles[i].DataBitrate,
                        ArbSamplePoint = profiles[i].ArbSamplePoint,
                        DataSamplePoint = profiles[i].DataSamplePoint,
                    };
                }
            }

            fixed (RphandScannedNodeC* pOut = buf)
            fixed (RphandBaudrateProfileC* pProf = nativeProfiles)
            {
                int n = NativeMethods.rphand_scan_bus(
                    in nativeOpts,
                    pProf,
                    nativeProfiles?.Length ?? 0,
                    idMin,
                    idMax,
                    timeoutMs,
                    pOut,
                    buf.Length);
                return ConvertScannedNodes(buf, n);
            }
        });
    }

    public static List<TransportAdapterInfo> EnumerateAdapters()
    {
        var buf = new RphandAdapterInfoC[32];
        fixed (RphandAdapterInfoC* p = buf)
        {
            int n = NativeMethods.rphand_enumerate_adapters(p, buf.Length);
            var list = new List<TransportAdapterInfo>(Math.Max(0, n));
            for (int i = 0; i < Math.Min(n, buf.Length); i++)
            {
                list.Add(new TransportAdapterInfo(
                    (RphandBackendC)buf[i].Backend,
                    buf[i].GetIdString(),
                    buf[i].GetLabelString(),
                    buf[i].Busy != 0,
                    buf[i].IsFdReady != 0,
                    buf[i].IsUp != 0,
                    buf[i].BusyErrorCode));
            }
            return list;
        }
    }

    private static List<TransportScannedNode> ConvertScannedNodes(RphandScannedNodeC[] buf, int count)
    {
        var list = new List<TransportScannedNode>(Math.Max(0, count));
        for (int i = 0; i < Math.Min(count, buf.Length); i++)
        {
            list.Add(new TransportScannedNode(
                buf[i].NodeId,
                buf[i].HandType,
                (RphandDirectionC)buf[i].Direction,
                buf[i].GetFirmwareVersionString(),
                buf[i].Bitrate,
                buf[i].DataBitrate,
                buf[i].ArbSamplePoint,
                buf[i].DataSamplePoint,
                buf[i].DeviceBitrate,
                buf[i].DeviceDataBitrate));
        }
        return list;
    }

    private static T WithNativeOptions<T>(TransportConnectionOptions options, Func<RphandConnectionOptionsC, T> action)
    {
        nint pIface = Marshal.StringToCoTaskMemUTF8(options.Interface ?? string.Empty);
        nint pSerial = Marshal.StringToCoTaskMemUTF8(options.Serial ?? string.Empty);
        try
        {
            var native = new RphandConnectionOptionsC
            {
                Backend = (int)options.Backend,
                Iface = pIface,
                Serial = pSerial,
                Channel = options.Channel,
                NodeId = options.NodeId,
                Bitrate = options.Bitrate,
                DataBitrate = options.DataBitrate,
                ArbSamplePoint = options.ArbSamplePoint,
                DataSamplePoint = options.DataSamplePoint,
                FeedbackDivider = options.FeedbackDivider,
            };
            return action(native);
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUTF8(pIface);
            Marshal.ZeroFreeCoTaskMemUTF8(pSerial);
        }
    }

    private static TransportHandState ConvertState(in RphandHandStateC raw)
    {
        var pos = new int[6];
        var ang = new double[6];
        var vel = new int[6];
        var cur = new int[6];
        var en = new bool[6];
        var hm = new bool[6];
        var pr = new bool[6];
        var tr = new bool[6];
        var sr = new byte[6];
        var flt = new int[6];

        fixed (RphandHandStateC* p = &raw)
        {
            for (int i = 0; i < 6; i++)
            {
                pos[i] = p->Positions[i];
                ang[i] = p->Angles[i];
                vel[i] = p->Velocities[i];
                cur[i] = p->Currents[i];
                en[i] = p->Enabled[i] != 0;
                hm[i] = p->Homed[i] != 0;
                pr[i] = p->PositionReached[i] != 0;
                tr[i] = p->TorqueReached[i] != 0;
                sr[i] = p->StatusRaw[i];
                flt[i] = p->FaultCodes[i];
            }
        }
        return new TransportHandState(pos, ang, vel, cur, en, hm, pr, tr, sr, flt, raw.FeedbackValid != 0);
    }

    private static TransportHandState EmptyState() =>
        new(new int[6], new double[6], new int[6], new int[6],
            new bool[6], new bool[6], [true, true, true, true, true, true],
            new bool[6], new byte[6], new int[6], false);

    private static RphandMotionOptionsC ToNativeMotionOptions(TransportMotionOptions? options)
    {
        var opts = options ?? new TransportMotionOptions();
        return new RphandMotionOptionsC
        {
            TimeoutMs = opts.TimeoutMs,
            PositionTolerance = opts.PositionTolerance,
            PollIntervalMs = opts.PollIntervalMs,
            RequirePositionReached = opts.RequirePositionReached ? (byte)1 : (byte)0,
        };
    }

    private static TransportSdkError ConvertSdkError(in RphandSdkErrorC raw) =>
        new(
            Domain: (RphandErrorDomainC)raw.Domain,
            Code: (RphandErrorCodeC)raw.Code,
            RawCode: raw.RawCode,
            LogId: raw.LogId,
            Retryable: raw.Retryable != 0,
            AutoStopped: raw.AutoStopped != 0,
            DeviceId: raw.GetDeviceIdString(),
            Message: raw.GetMessageString(),
            RecoveryHint: raw.GetRecoveryHintString());

    private static TransportCapabilities ConvertCapabilities(in RphandCapabilitiesC raw) =>
        new(
            ControlModeMask: raw.ControlModeMask,
            VerifiedControlModeMask: raw.VerifiedControlModeMask,
            SupportsCanfd: raw.SupportsCanfd != 0,
            SupportsStandardCan: raw.SupportsStandardCan != 0,
            SupportsSdoRead: raw.SupportsSdoRead != 0,
            SupportsSdoWrite: raw.SupportsSdoWrite != 0,
            SupportsEepromSave: raw.SupportsEepromSave != 0,
            SupportsTemperature: raw.SupportsTemperature != 0,
            SupportsTactile: raw.SupportsTactile != 0,
            SupportsForceControl: raw.SupportsForceControl != 0,
            SupportsOta: raw.SupportsOta != 0);

    private static TransportDeviceInfo ConvertDeviceInfo(in RphandDeviceInfoC raw) =>
        new(
            HandType: raw.HandType,
            HardwareHandType: raw.HardwareHandType,
            Direction: (RphandDirectionC)raw.Direction,
            NodeId: raw.NodeId,
            ActiveAxes: raw.ActiveAxes,
            TotalDof: raw.TotalDof,
            Backend: (RphandBackendC)raw.Backend,
            IdentityVerified: raw.IdentityVerified != 0,
            Model: raw.GetModelString(),
            SerialNumber: raw.GetSerialNumberString(),
            FirmwareVersion: raw.GetFirmwareVersionString(),
            ProtocolVersion: raw.GetProtocolVersionString(),
            TransportId: raw.GetTransportIdString(),
            Capabilities: ConvertCapabilities(in raw.Capabilities));

    private static List<TransportJointSpec> ConvertJointSpecs(RphandJointSpecC[] buf, int count)
    {
        int n = Math.Clamp(count, 0, buf.Length);
        var list = new List<TransportJointSpec>(n);
        for (int i = 0; i < n; i++)
        {
            ref readonly var s = ref buf[i];
            list.Add(new TransportJointSpec(
                AxisId: s.AxisId,
                ArrayIndex: s.ArrayIndex,
                PositionMin: s.PositionMin,
                PositionMax: s.PositionMax,
                PositionZero: s.PositionZero,
                AngleMinDeg: s.AngleMinDeg,
                AngleMaxDeg: s.AngleMaxDeg,
                AngleZeroDeg: s.AngleZeroDeg,
                DefaultVelocity: s.DefaultVelocity,
                MinVelocity: s.MinVelocity,
                MaxVelocity: s.MaxVelocity,
                DefaultCurrentMa: s.DefaultCurrentMa,
                MinCurrentMa: s.MinCurrentMa,
                MaxCurrentMa: s.MaxCurrentMa,
                MechanicalDofCoupled: s.MechanicalDofCoupled,
                UsesQuadraticLinkage: s.UsesQuadraticLinkage != 0,
                Code: s.GetCodeString(),
                NameEn: s.GetNameEnString(),
                NameZh: s.GetNameZhString(),
                PositiveDirection: s.GetPositiveDirectionString(),
                PositionUnit: s.GetPositionUnitString(),
                AngleUnit: s.GetAngleUnitString(),
                LeftRightMapping: s.GetLeftRightMappingString()));
        }
        return list;
    }

    private static TransportStateSnapshot ConvertStateSnapshot(in RphandStateSnapshotC raw)
    {
        var stopped = new bool[6];
        var estop = new bool[6];
        var temps = new float[6];
        fixed (RphandStateSnapshotC* p = &raw)
        {
            for (int i = 0; i < 6; i++)
            {
                stopped[i] = p->Stopped[i] != 0;
                estop[i] = p->EmergencyStopped[i] != 0;
                temps[i] = p->TemperaturesC[i];
            }
        }
        return new TransportStateSnapshot(
            State: ConvertState(in raw.State),
            TimestampNs: raw.TimestampNs,
            FrameSeq: raw.FrameSeq,
            StatusFrameSeq: raw.StatusFrameSeq,
            AgeMs: raw.AgeMs,
            Quality: (RphandStateQualityC)raw.Quality,
            Stopped: stopped,
            EmergencyStopped: estop,
            TemperatureValid: raw.TemperatureValid != 0,
            TemperaturesC: temps);
    }

    private static TransportCommandResult ConvertCommandResult(in RphandCommandResultC raw) =>
        new(
            RequestId: raw.RequestId,
            SentTimestampNs: raw.SentTimestampNs,
            CompletedTimestampNs: raw.CompletedTimestampNs,
            ElapsedMs: raw.ElapsedMs,
            Status: (RphandCommandStatusC)raw.Status,
            MaxPositionError: raw.MaxPositionError,
            Accepted: raw.Accepted != 0,
            Acked: raw.Acked != 0,
            Reached: raw.Reached != 0,
            Error: ConvertSdkError(in raw.Error));

    private static TransportCommandResult RejectedInvalidArgs(string message) =>
        new(
            RequestId: 0,
            SentTimestampNs: 0,
            CompletedTimestampNs: 0,
            ElapsedMs: 0,
            Status: RphandCommandStatusC.Rejected,
            MaxPositionError: 0,
            Accepted: false,
            Acked: false,
            Reached: false,
            Error: new TransportSdkError(
                RphandErrorDomainC.Argument,
                RphandErrorCodeC.InvalidArgument,
                0,
                0,
                false,
                false,
                string.Empty,
                message,
                "Check array length (must be 6) and parameter ranges."));

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _handle?.Dispose();
        _handle = null;
    }
}
