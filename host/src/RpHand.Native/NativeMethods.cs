using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RpHand.Native;

public static unsafe partial class NativeMethods
{
    public const string LibraryName = "rphand_c";
    public const uint ExpectedAbiVersion = 1u;
    public const uint ExpectedP0Contracts = 1u;

    private static int _resolverRegistered;

    static NativeMethods()
    {
        EnsureResolverRegistered();
    }

    public static void EnsureResolverRegistered()
    {
        if (Interlocked.Exchange(ref _resolverRegistered, 1) != 0)
            return;
        NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly, ResolveNativeLibrary);
    }

    private static nint ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
            return nint.Zero;

        string fileName;
        string rid;
        if (OperatingSystem.IsWindows())
        {
            fileName = "rphand_c.dll";
            rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        }
        else if (OperatingSystem.IsLinux())
        {
            fileName = "librphand_c.so";
            rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
        }
        else if (OperatingSystem.IsMacOS())
        {
            fileName = "librphand_c.dylib";
            rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
        }
        else
        {
            fileName = libraryName;
            rid = RuntimeInformation.RuntimeIdentifier;
        }

        string baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>();
        string? envLib = Environment.GetEnvironmentVariable("RPHAND_NATIVE_LIB");
        if (!string.IsNullOrWhiteSpace(envLib))
            candidates.Add(envLib.Trim());

        candidates.Add(Path.Combine(baseDir, fileName));
        candidates.Add(Path.Combine(baseDir, "runtimes", rid, "native", fileName));

        // Dev fallback: walk up from AppContext.BaseDirectory & CWD to locate monorepo build/ or legacy repository/roboparty_dexhand/build/
        foreach (string start in new[] { baseDir, Directory.GetCurrentDirectory() })
        {
            string? dir = start;
            for (int depth = 0; depth < 7 && !string.IsNullOrEmpty(dir); depth++)
            {
                candidates.Add(Path.Combine(dir, "build", fileName));
                candidates.Add(Path.Combine(dir, "build", "Release", fileName));
                candidates.Add(Path.Combine(dir, "build", "Debug", fileName));
                candidates.Add(Path.Combine(dir, "repository", "roboparty_dexhand", "build", fileName));
                candidates.Add(Path.Combine(dir, "repository", "roboparty_dexhand", "build", "Release", fileName));
                candidates.Add(Path.Combine(dir, "repository", "roboparty_dexhand", "build", "Debug", fileName));
                dir = Directory.GetParent(dir)?.FullName;
            }
        }

        if (OperatingSystem.IsLinux())
        {
            candidates.Add("/opt/rphand-studio/librphand_c.so");
            candidates.Add("/opt/roboparty/lib/librphand_c.so");
            candidates.Add("/usr/local/lib/librphand_c.so");
        }

        foreach (string path in candidates)
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out nint handle))
                return handle;
        }

        // Fall back to default OS loader search
        return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out nint fallback)
            ? fallback
            : nint.Zero;
    }

    public static bool TryProbeAvailable(out uint abiVersion)
    {
        try
        {
            abiVersion = rphand_c_abi_version();
            return abiVersion > 0;
        }
        catch (DllNotFoundException)
        {
            abiVersion = 0;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            abiVersion = 0;
            return false;
        }
        catch (BadImageFormatException)
        {
            abiVersion = 0;
            return false;
        }
    }

    /* Versioning & Error */
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial uint rphand_c_abi_version();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_sdk_version(byte* buf, int cap);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_last_error(byte* buf, int cap);

    /* Lifecycle */
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint rphand_create();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void rphand_destroy(nint h);

    /* Connection */
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_connect(SafeHandHandle h, in RphandConnectionOptionsC opts);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_connect_ota(SafeHandHandle h, in RphandConnectionOptionsC opts);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void rphand_disconnect(SafeHandHandle h);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void rphand_prepare_disconnect(SafeHandHandle h);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_is_connected(SafeHandHandle h);

    /* Drive control */
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_enable(SafeHandHandle h, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_disable(SafeHandHandle h, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_stop(SafeHandHandle h, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_home(SafeHandHandle h, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_clear_faults(SafeHandHandle h, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_control_mode(SafeHandHandle h, int mode, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_control_mode(SafeHandHandle h, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_positions(SafeHandHandle h, int* pos);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_position(SafeHandHandle h, int axis, int pos);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_angles(SafeHandHandle h, float* ang);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_angle(SafeHandHandle h, int axis, float ang);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_target_position(SafeHandHandle h, int axis, int pos);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_target_angle(SafeHandHandle h, int axis, float ang);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_move_motors(SafeHandHandle h, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_speed(SafeHandHandle h, int speed);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_current_limit(SafeHandHandle h, int currentMa);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_position_velocity(SafeHandHandle h, int axis, int vel);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_max_current(SafeHandHandle h, int axis, int cur);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_apply_motion_params(SafeHandHandle h, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_resend_config(SafeHandHandle h);

    /* State & Feedback */
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_state(SafeHandHandle h, out RphandHandStateC outState);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_drain_feedback_samples(SafeHandHandle h, RphandHandSampleC* outBuf, int maxCount);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_feedback_divider(SafeHandHandle h, int divider);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_feedback_divider(SafeHandHandle h);

    /* Identity & Queries */
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_hand_type(SafeHandHandle h, out int outType);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_dof(SafeHandHandle h, out RphandDofInfoC outDof);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_hand_direction(SafeHandHandle h, out int outDirection);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_firmware_version(SafeHandHandle h, byte* buf, int cap);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_serial_number(SafeHandHandle h, byte* buf, int cap);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_can_node_id(SafeHandHandle h, out int outNodeId);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_angle_limits(SafeHandHandle h, int axis, out RphandAngleLimitsC outLimits);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_position_velocity(SafeHandHandle h, int axis, out int outVel);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_max_current(SafeHandHandle h, int axis, out int outCur);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_safe_current_enable(SafeHandHandle h, out byte outEnabled);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_safe_current_enable(SafeHandHandle h, byte enabled);

    /* SDO */
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_read_sdo(SafeHandHandle h, ushort index, byte sub, int timeoutMs, out RphandSdoValueC outVal);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_write_sdo(SafeHandHandle h, ushort index, byte sub, uint val, int byteSize, int timeoutMs, out RphandSdoValueC outVal);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_save_sdo(SafeHandHandle h);

    /* OTA */
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_monitor_paused(SafeHandHandle h, byte paused);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_is_monitor_paused(SafeHandHandle h);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_is_receive_failed(SafeHandHandle h);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_set_ota_send_data(SafeHandHandle h, byte* data, int len);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_ota_recv_data(SafeHandHandle h, byte* outBuf, int cap, int timeoutMs);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void rphand_clear_ota_recv_queue(SafeHandHandle h);

    /* Bus Scan & Adapter Enumeration */
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_default_scan_baudrates(RphandBaudrateProfileC* outBuf, int cap);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_scan_nodes(in RphandConnectionOptionsC opts, int idMin, int idMax, int timeoutMs, RphandScannedNodeC* outBuf, int cap);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_scan_bus(in RphandConnectionOptionsC opts, RphandBaudrateProfileC* profiles, int profileCount, int idMin, int idMax, int timeoutMs, RphandScannedNodeC* outBuf, int cap);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_enumerate_adapters(RphandAdapterInfoC* outBuf, int cap);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_backend_support_status(int backend);

    /* P0 Frozen Contract APIs (REQ-P0-01 .. REQ-P0-10) */
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_sdk_build_info(out RphandBuildInfoC outInfo);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_last_sdk_error(SafeHandHandle h, out RphandSdkErrorC outErr);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_connect_checked(SafeHandHandle h, in RphandConnectionOptionsC opts, RphandConnectFilterC* filter);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_lifecycle_state(SafeHandHandle h);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_estop(SafeHandHandle h, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_clear_estop(SafeHandHandle h, int axis);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_device_info(SafeHandHandle h, out RphandDeviceInfoC outInfo);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_capabilities(SafeHandHandle h, out RphandCapabilitiesC outCaps);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_joint_specs(SafeHandHandle h, RphandJointSpecC* outSpecs);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_dh116s_joint_specs(int direction, RphandJointSpecC* outSpecs);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_get_state_snapshot(SafeHandHandle h, out RphandStateSnapshotC outSnap);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_move_positions_and_wait(SafeHandHandle h, int* pos, RphandMotionOptionsC* opts, RphandCommandResultC* outRes);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_move_position_and_wait(SafeHandHandle h, int axis, int pos, RphandMotionOptionsC* opts, RphandCommandResultC* outRes);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_move_angles_and_wait(SafeHandHandle h, float* ang, RphandMotionOptionsC* opts, RphandCommandResultC* outRes);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_move_angle_and_wait(SafeHandHandle h, int axis, float ang, RphandMotionOptionsC* opts, RphandCommandResultC* outRes);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_wait_reached(SafeHandHandle h, int* targetPos, RphandMotionOptionsC* opts, RphandCommandResultC* outRes);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_cancel_motion(SafeHandHandle h);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_export_support_bundle(SafeHandHandle h, byte* outputPath);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int rphand_build_support_bundle_json(SafeHandHandle h, byte* buf, int cap);
}
