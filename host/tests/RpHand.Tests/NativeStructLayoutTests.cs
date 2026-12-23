using System.Runtime.InteropServices;
using RpHand.Native;
using Xunit;

namespace RpHand.Tests;

public class NativeStructLayoutTests
{
    [Fact]
    public void NativeStructs_MatchExactCAbiSizes()
    {
        Assert.Equal(8, Marshal.SizeOf<RphandDofInfoC>());
        Assert.Equal(8, Marshal.SizeOf<RphandAngleLimitsC>());
        Assert.Equal(12, Marshal.SizeOf<RphandSdoValueC>());
        Assert.Equal(24, Marshal.SizeOf<RphandBaudrateProfileC>());
        Assert.Equal(152, Marshal.SizeOf<RphandHandStateC>());
        Assert.Equal(160, Marshal.SizeOf<RphandHandSampleC>());
        Assert.Equal(112, Marshal.SizeOf<RphandScannedNodeC>());
        Assert.Equal(272, Marshal.SizeOf<RphandAdapterInfoC>());

        if (nint.Size == 8)
            Assert.Equal(64, Marshal.SizeOf<RphandConnectionOptionsC>());

        // P0 Frozen Contract Structs (must match tests/test_c_api.cpp static_assert/CHECK byte-for-byte)
        Assert.Equal(608, Marshal.SizeOf<RphandSdkErrorC>());
        Assert.Equal(24, Marshal.SizeOf<RphandCapabilitiesC>());
        Assert.Equal(344, Marshal.SizeOf<RphandDeviceInfoC>());
        Assert.Equal(384, Marshal.SizeOf<RphandJointSpecC>());
        Assert.Equal(224, Marshal.SizeOf<RphandStateSnapshotC>());
        Assert.Equal(16, Marshal.SizeOf<RphandMotionOptionsC>());
        Assert.Equal(648, Marshal.SizeOf<RphandCommandResultC>());
        Assert.Equal(12, Marshal.SizeOf<RphandConnectFilterC>());
        Assert.Equal(212, Marshal.SizeOf<RphandBuildInfoC>());
    }

    [Fact]
    public void NativeStructs_MatchCriticalFieldOffsets()
    {
        Assert.Equal((nint)4, Marshal.OffsetOf<RphandSdoValueC>(nameof(RphandSdoValueC.Value)));
        Assert.Equal((nint)8, Marshal.OffsetOf<RphandSdoValueC>(nameof(RphandSdoValueC.AbortCode)));

        Assert.Equal((nint)8, Marshal.OffsetOf<RphandBaudrateProfileC>(nameof(RphandBaudrateProfileC.ArbSamplePoint)));
        Assert.Equal((nint)16, Marshal.OffsetOf<RphandBaudrateProfileC>(nameof(RphandBaudrateProfileC.DataSamplePoint)));

        Assert.Equal((nint)126, Marshal.OffsetOf<RphandHandStateC>(nameof(RphandHandStateC.FeedbackValid)));
        Assert.Equal((nint)128, Marshal.OffsetOf<RphandHandStateC>(nameof(RphandHandStateC.FaultCodes)));

        Assert.Equal((nint)8, Marshal.OffsetOf<RphandHandSampleC>(nameof(RphandHandSampleC.State)));

        Assert.Equal((nint)32, Marshal.OffsetOf<RphandScannedNodeC>(nameof(RphandScannedNodeC.ArbSamplePoint)));
        Assert.Equal((nint)48, Marshal.OffsetOf<RphandScannedNodeC>(nameof(RphandScannedNodeC.FirmwareVersion)));

        Assert.Equal((nint)8, Marshal.OffsetOf<RphandAdapterInfoC>(nameof(RphandAdapterInfoC.BusyErrorCode)));
        Assert.Equal((nint)16, Marshal.OffsetOf<RphandAdapterInfoC>(nameof(RphandAdapterInfoC.Id)));
        Assert.Equal((nint)144, Marshal.OffsetOf<RphandAdapterInfoC>(nameof(RphandAdapterInfoC.Label)));
    }

    [Fact]
    public void P0NativeStructs_MatchExactCAbiFieldOffsets()
    {
        // RphandSdkErrorC (608 bytes)
        Assert.Equal((nint)0, Marshal.OffsetOf<RphandSdkErrorC>(nameof(RphandSdkErrorC.Domain)));
        Assert.Equal((nint)4, Marshal.OffsetOf<RphandSdkErrorC>(nameof(RphandSdkErrorC.Code)));
        Assert.Equal((nint)8, Marshal.OffsetOf<RphandSdkErrorC>(nameof(RphandSdkErrorC.RawCode)));
        Assert.Equal((nint)16, Marshal.OffsetOf<RphandSdkErrorC>(nameof(RphandSdkErrorC.LogId)));
        Assert.Equal((nint)24, Marshal.OffsetOf<RphandSdkErrorC>(nameof(RphandSdkErrorC.Retryable)));
        Assert.Equal((nint)25, Marshal.OffsetOf<RphandSdkErrorC>(nameof(RphandSdkErrorC.AutoStopped)));
        Assert.Equal((nint)32, Marshal.OffsetOf<RphandSdkErrorC>(nameof(RphandSdkErrorC.DeviceId)));
        Assert.Equal((nint)96, Marshal.OffsetOf<RphandSdkErrorC>(nameof(RphandSdkErrorC.Message)));
        Assert.Equal((nint)352, Marshal.OffsetOf<RphandSdkErrorC>(nameof(RphandSdkErrorC.RecoveryHint)));

        // RphandCapabilitiesC (24 bytes)
        Assert.Equal((nint)0, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.ControlModeMask)));
        Assert.Equal((nint)4, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.VerifiedControlModeMask)));
        Assert.Equal((nint)8, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.SupportsCanfd)));
        Assert.Equal((nint)9, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.SupportsStandardCan)));
        Assert.Equal((nint)10, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.SupportsSdoRead)));
        Assert.Equal((nint)11, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.SupportsSdoWrite)));
        Assert.Equal((nint)12, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.SupportsEepromSave)));
        Assert.Equal((nint)13, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.SupportsTemperature)));
        Assert.Equal((nint)14, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.SupportsTactile)));
        Assert.Equal((nint)15, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.SupportsForceControl)));
        Assert.Equal((nint)16, Marshal.OffsetOf<RphandCapabilitiesC>(nameof(RphandCapabilitiesC.SupportsOta)));

        // RphandDeviceInfoC (344 bytes)
        Assert.Equal((nint)0, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.HandType)));
        Assert.Equal((nint)4, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.HardwareHandType)));
        Assert.Equal((nint)8, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.Direction)));
        Assert.Equal((nint)12, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.NodeId)));
        Assert.Equal((nint)16, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.ActiveAxes)));
        Assert.Equal((nint)20, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.TotalDof)));
        Assert.Equal((nint)24, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.Backend)));
        Assert.Equal((nint)28, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.IdentityVerified)));
        Assert.Equal((nint)32, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.Model)));
        Assert.Equal((nint)64, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.SerialNumber)));
        Assert.Equal((nint)128, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.FirmwareVersion)));
        Assert.Equal((nint)160, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.ProtocolVersion)));
        Assert.Equal((nint)192, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.TransportId)));
        Assert.Equal((nint)320, Marshal.OffsetOf<RphandDeviceInfoC>(nameof(RphandDeviceInfoC.Capabilities)));

        // RphandJointSpecC (384 bytes)
        Assert.Equal((nint)0, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.AxisId)));
        Assert.Equal((nint)4, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.ArrayIndex)));
        Assert.Equal((nint)8, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.PositionMin)));
        Assert.Equal((nint)12, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.PositionMax)));
        Assert.Equal((nint)16, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.PositionZero)));
        Assert.Equal((nint)20, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.AngleMinDeg)));
        Assert.Equal((nint)24, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.AngleMaxDeg)));
        Assert.Equal((nint)28, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.AngleZeroDeg)));
        Assert.Equal((nint)32, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.DefaultVelocity)));
        Assert.Equal((nint)36, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.MinVelocity)));
        Assert.Equal((nint)40, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.MaxVelocity)));
        Assert.Equal((nint)44, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.DefaultCurrentMa)));
        Assert.Equal((nint)48, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.MinCurrentMa)));
        Assert.Equal((nint)52, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.MaxCurrentMa)));
        Assert.Equal((nint)56, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.MechanicalDofCoupled)));
        Assert.Equal((nint)60, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.UsesQuadraticLinkage)));
        Assert.Equal((nint)64, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.Code)));
        Assert.Equal((nint)80, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.NameEn)));
        Assert.Equal((nint)128, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.NameZh)));
        Assert.Equal((nint)176, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.PositiveDirection)));
        Assert.Equal((nint)240, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.PositionUnit)));
        Assert.Equal((nint)272, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.AngleUnit)));
        Assert.Equal((nint)288, Marshal.OffsetOf<RphandJointSpecC>(nameof(RphandJointSpecC.LeftRightMapping)));

        // RphandStateSnapshotC (224 bytes)
        Assert.Equal((nint)0, Marshal.OffsetOf<RphandStateSnapshotC>(nameof(RphandStateSnapshotC.State)));
        Assert.Equal((nint)152, Marshal.OffsetOf<RphandStateSnapshotC>(nameof(RphandStateSnapshotC.TimestampNs)));
        Assert.Equal((nint)160, Marshal.OffsetOf<RphandStateSnapshotC>(nameof(RphandStateSnapshotC.FrameSeq)));
        Assert.Equal((nint)168, Marshal.OffsetOf<RphandStateSnapshotC>(nameof(RphandStateSnapshotC.StatusFrameSeq)));
        Assert.Equal((nint)176, Marshal.OffsetOf<RphandStateSnapshotC>(nameof(RphandStateSnapshotC.AgeMs)));
        Assert.Equal((nint)180, Marshal.OffsetOf<RphandStateSnapshotC>(nameof(RphandStateSnapshotC.Quality)));
        Assert.Equal((nint)184, Marshal.OffsetOf<RphandStateSnapshotC>(nameof(RphandStateSnapshotC.Stopped)));
        Assert.Equal((nint)190, Marshal.OffsetOf<RphandStateSnapshotC>(nameof(RphandStateSnapshotC.EmergencyStopped)));
        Assert.Equal((nint)196, Marshal.OffsetOf<RphandStateSnapshotC>(nameof(RphandStateSnapshotC.TemperatureValid)));
        Assert.Equal((nint)200, Marshal.OffsetOf<RphandStateSnapshotC>(nameof(RphandStateSnapshotC.TemperaturesC)));

        // RphandMotionOptionsC (16 bytes)
        Assert.Equal((nint)0, Marshal.OffsetOf<RphandMotionOptionsC>(nameof(RphandMotionOptionsC.TimeoutMs)));
        Assert.Equal((nint)4, Marshal.OffsetOf<RphandMotionOptionsC>(nameof(RphandMotionOptionsC.PositionTolerance)));
        Assert.Equal((nint)8, Marshal.OffsetOf<RphandMotionOptionsC>(nameof(RphandMotionOptionsC.PollIntervalMs)));
        Assert.Equal((nint)12, Marshal.OffsetOf<RphandMotionOptionsC>(nameof(RphandMotionOptionsC.RequirePositionReached)));

        // RphandCommandResultC (648 bytes)
        Assert.Equal((nint)0, Marshal.OffsetOf<RphandCommandResultC>(nameof(RphandCommandResultC.RequestId)));
        Assert.Equal((nint)8, Marshal.OffsetOf<RphandCommandResultC>(nameof(RphandCommandResultC.SentTimestampNs)));
        Assert.Equal((nint)16, Marshal.OffsetOf<RphandCommandResultC>(nameof(RphandCommandResultC.CompletedTimestampNs)));
        Assert.Equal((nint)24, Marshal.OffsetOf<RphandCommandResultC>(nameof(RphandCommandResultC.ElapsedMs)));
        Assert.Equal((nint)28, Marshal.OffsetOf<RphandCommandResultC>(nameof(RphandCommandResultC.Status)));
        Assert.Equal((nint)32, Marshal.OffsetOf<RphandCommandResultC>(nameof(RphandCommandResultC.MaxPositionError)));
        Assert.Equal((nint)36, Marshal.OffsetOf<RphandCommandResultC>(nameof(RphandCommandResultC.Accepted)));
        Assert.Equal((nint)37, Marshal.OffsetOf<RphandCommandResultC>(nameof(RphandCommandResultC.Acked)));
        Assert.Equal((nint)38, Marshal.OffsetOf<RphandCommandResultC>(nameof(RphandCommandResultC.Reached)));
        Assert.Equal((nint)40, Marshal.OffsetOf<RphandCommandResultC>(nameof(RphandCommandResultC.Error)));

        // RphandConnectFilterC (12 bytes)
        Assert.Equal((nint)0, Marshal.OffsetOf<RphandConnectFilterC>(nameof(RphandConnectFilterC.ExpectedHandType)));
        Assert.Equal((nint)4, Marshal.OffsetOf<RphandConnectFilterC>(nameof(RphandConnectFilterC.ExpectedDirection)));
        Assert.Equal((nint)8, Marshal.OffsetOf<RphandConnectFilterC>(nameof(RphandConnectFilterC.EnforceIdentityCheck)));

        // RphandBuildInfoC (212 bytes)
        Assert.Equal((nint)0, Marshal.OffsetOf<RphandBuildInfoC>(nameof(RphandBuildInfoC.GitDirty)));
        Assert.Equal((nint)4, Marshal.OffsetOf<RphandBuildInfoC>(nameof(RphandBuildInfoC.SdkVersion)));
        Assert.Equal((nint)36, Marshal.OffsetOf<RphandBuildInfoC>(nameof(RphandBuildInfoC.GitCommit)));
        Assert.Equal((nint)84, Marshal.OffsetOf<RphandBuildInfoC>(nameof(RphandBuildInfoC.ProtocolVersion)));
        Assert.Equal((nint)116, Marshal.OffsetOf<RphandBuildInfoC>(nameof(RphandBuildInfoC.TargetOs)));
        Assert.Equal((nint)148, Marshal.OffsetOf<RphandBuildInfoC>(nameof(RphandBuildInfoC.TargetArch)));
        Assert.Equal((nint)180, Marshal.OffsetOf<RphandBuildInfoC>(nameof(RphandBuildInfoC.License)));
    }

    [Fact]
    public void NativeStructs_ContainZeroBoolFieldsAcrossPInvokeBoundary()
    {
        var abiStructTypes = typeof(RphandSdkErrorC).Assembly
            .GetTypes()
            .Where(t => t.IsValueType && !t.IsEnum && t.Name.StartsWith("Rphand", StringComparison.Ordinal) && t.Name.EndsWith("C", StringComparison.Ordinal))
            .ToList();

        Assert.True(abiStructTypes.Count >= 18, $"Expected at least 18 Rphand*C ABI structs, found {abiStructTypes.Count}");
        foreach (var t in abiStructTypes)
        {
            var boolFields = t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .Where(f => f.FieldType == typeof(bool))
                .ToList();
            Assert.Empty(boolFields);
        }
    }

    [Fact]
    public void NativeMethods_DeclaresAllExpectedCAbiExports()
    {
        var methods = typeof(NativeMethods)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(m => m.Name.StartsWith("rphand_", StringComparison.Ordinal))
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(methods.Count >= 78, $"Expected at least 78 rphand_* declarations, found {methods.Count}");
        string[] required =
        [
            "rphand_c_abi_version",
            "rphand_create",
            "rphand_destroy",
            "rphand_connect",
            "rphand_connect_ota",
            "rphand_drain_feedback_samples",
            "rphand_read_sdo",
            "rphand_write_sdo",
            "rphand_save_sdo",
            "rphand_scan_bus",
            "rphand_enumerate_adapters",
            "rphand_backend_support_status",
            "rphand_sdk_build_info",
            "rphand_get_last_sdk_error",
            "rphand_connect_checked",
            "rphand_get_lifecycle_state",
            "rphand_is_receive_failed",
            "rphand_estop",
            "rphand_clear_estop",
            "rphand_get_device_info",
            "rphand_get_capabilities",
            "rphand_get_joint_specs",
            "rphand_dh116s_joint_specs",
            "rphand_get_state_snapshot",
            "rphand_move_positions_and_wait",
            "rphand_move_position_and_wait",
            "rphand_move_angles_and_wait",
            "rphand_move_angle_and_wait",
            "rphand_wait_reached",
            "rphand_cancel_motion",
            "rphand_export_support_bundle",
            "rphand_build_support_bundle_json",
        ];
        foreach (string name in required)
            Assert.Contains(name, methods);
    }

    [Fact]
    public void NativeLibrary_WhenPresent_MatchesAbiVersion1()
    {
        if (!NativeHandClient.IsLibraryAvailable())
            return; // Dev/CI machine without built rphand_c.dll skips live call gracefully

        Assert.Equal(NativeMethods.ExpectedAbiVersion, NativeHandClient.GetAbiVersion());
        string sdkVer = NativeHandClient.GetSdkVersion();
        Assert.NotEmpty(sdkVer);
        Assert.Contains(".", sdkVer);
        var baudrates = NativeHandClient.DefaultScanBaudrates();
        Assert.NotEmpty(baudrates);

        // P0 live ABI smoke assertions (no hardware required)
        var buildInfo = NativeHandClient.GetSdkBuildInfo();
        Assert.NotNull(buildInfo);
        Assert.NotEmpty(buildInfo!.SdkVersion);
        Assert.Equal("rev13", buildInfo.ProtocolVersion);

        var specs = NativeHandClient.GetDh116sJointSpecs(RphandDirectionC.Right);
        Assert.Equal(6, specs.Count);
        Assert.Equal(1, specs[0].AxisId);
        Assert.Equal(6, specs[5].AxisId);

        _ = NativeHandClient.GetBackendSupportStatus(RphandBackendC.SocketCan);
        _ = NativeHandClient.GetBackendSupportStatus(RphandBackendC.GsUsbWinUsb);

        // Offline client must return null/Disconnected cleanly without throwing or returning garbage
        using var client = new NativeHandClient();
        Assert.Equal(RphandLifecycleStateC.Disconnected, client.GetLifecycleState());
        Assert.Null(client.GetFirmwareVersion());
        Assert.Null(client.GetSerialNumber());
        var snap = client.GetStateSnapshot();
        Assert.Equal(RphandStateQualityC.Uninitialized, snap.Quality);
        string bundleJson = client.BuildSupportBundleJson();
        Assert.NotEmpty(bundleJson);
    }

    [Fact]
    public void FixedCString_ReadsFullNullTerminatedFirmwareVersionWithoutTruncation()
    {
        // Regression test: C API rphand_get_firmware_version / rphand_get_serial_number return
        // 1 (has value), NOT byte length. Reading NUL-terminated fixed UTF-8 buffers must return
        // full "1.22" instead of truncating to 1 byte ("1").
        int size = Marshal.SizeOf<RphandScannedNodeC>();
        int fwOffset = (int)Marshal.OffsetOf<RphandScannedNodeC>(nameof(RphandScannedNodeC.FirmwareVersion));
        nint ptr = Marshal.AllocHGlobal(size);
        try
        {
            byte[] zeros = new byte[size];
            Marshal.Copy(zeros, 0, ptr, size);
            byte[] fwBytes = System.Text.Encoding.UTF8.GetBytes("1.22\0");
            Marshal.Copy(fwBytes, 0, ptr + fwOffset, fwBytes.Length);

            var node = Marshal.PtrToStructure<RphandScannedNodeC>(ptr);
            string fw = node.GetFirmwareVersionString();
            Assert.Equal("1.22", fw);
            Assert.Equal(122, RpHand.Core.Services.OtaEngine.ParseVersionRaw(fw));
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
