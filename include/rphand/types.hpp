// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#pragma once

#include <array>
#include <cstdint>
#include <string>

namespace rphand {

enum class Backend { SocketCan, GsUsbWinUsb };
enum class BackendSupportStatus : std::uint8_t {
    OfficialBaseline = 0,     // Linux SocketCAN baseline
    ExperimentalVerified = 1, // Listed separately per actual test evidence (e.g. Windows GsUsbWinUsb)
    PlannedUnverified = 2,    // Planned direction (e.g. Windows slcan/gfcan), not yet verified
    Unsupported = 3
};
enum class HandDirection { Unknown = 0, Right = 1, Left = 2 };

enum class ControlMode : std::uint8_t {
    Position = 0,
    Velocity = 1,
    Torque = 2,
    PositionTorque = 3,
    VelocityTorque = 4,
    Home = 5
};

enum class LifecycleState : std::uint8_t {
    Disconnected = 0,
    Connecting = 1,
    ConnectedDisabled = 2,
    EnabledIdle = 3,
    Moving = 4,
    Homing = 5,
    Fault = 6,
    Estop = 7,
    LinkLost = 8,
    Disconnecting = 9
};

enum class StateQuality : std::uint8_t {
    Uninitialized = 0,
    Ok = 1,
    Stale = 2,
    LinkLost = 3,
    Fault = 4
};

enum class CommandStatus : std::uint8_t {
    Rejected = 0,
    Accepted = 1,
    Acked = 2,
    Running = 3,
    Reached = 4,
    Stopped = 5,
    Cancelled = 6,
    Timeout = 7,
    Fault = 8
};

enum class ErrorDomain : std::uint32_t {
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
    Internal = 10
};

enum class ErrorCode : std::uint32_t {
    Ok = 0,
    // Argument (1000..1999)
    InvalidArgument = 1001,
    InvalidAxis = 1002,
    OutOfRange = 1003,
    InvalidOptions = 1004,
    // State / Lifecycle (2000..2999)
    NotConnected = 2001,
    AlreadyConnected = 2002,
    Busy = 2003,
    WrongLifecycleState = 2004,
    EstopActive = 2005,
    DeviceAlreadyOwned = 2006,
    // Transport (3000..3999)
    TransportNotFound = 3001,
    TransportDown = 3002,
    TransportMtuMismatch = 3003,
    TransportPermissionDenied = 3004,
    TransportBusyOrLocked = 3005,
    TransportSendFailed = 3006,
    TransportReceiveFailed = 3007,
    TransportBusOff = 3008,
    TransportUnsupportedBackend = 3009,
    // Protocol (4000..4999)
    ProtocolMalformedFrame = 4001,
    ProtocolSdoAborted = 4002,
    ProtocolUnexpectedReply = 4003,
    // Timeout (5000..5999)
    TimeoutConnect = 5001,
    TimeoutSdo = 5002,
    TimeoutMotion = 5003,
    TimeoutConfirm = 5004,
    TimeoutHome = 5005,
    // DeviceFault (6000..6999)
    DeviceFaultActive = 6001,
    DeviceNotHomed = 6002,
    // StaleFeedback (7000..7999)
    FeedbackMissing = 7001,
    FeedbackStale = 7002,
    // Capability (8000..8999)
    CapabilityUnsupported = 8001,
    ControlModeUnsupported = 8002,
    // Identity (9000..9999)
    IdentityMismatch = 9001,
    IdentityUnknown = 9002,
    // Internal / Control flow (10000..10999)
    Cancelled = 10001,
    InternalError = 10002
};

struct SdkError {
    ErrorDomain domain = ErrorDomain::None;
    ErrorCode code = ErrorCode::Ok;
    std::int64_t raw_code = 0;   // errno / Win32 / SDO abort / device fault code
    std::uint64_t log_id = 0;    // Correlation ID into structured diagnostic event log
    bool retryable = false;
    bool auto_stopped = false;
    std::string device_id;
    std::string message;
    std::string recovery_hint;

    bool ok() const { return code == ErrorCode::Ok; }
};

struct Capabilities {
    // Bitmask of protocol-present control modes (bit 0..5 = ControlMode 0..5).
    std::uint32_t control_mode_mask = 0x3Fu;
    // Bitmask of verified control modes on DH116S (bit 0 = Position, bit 5 = Home).
    std::uint32_t verified_control_mode_mask = 0x21u;
    bool supports_canfd = true;
    bool supports_standard_can = false; // rev13 0x50/0x5A frames require CAN-FD 64-byte MTU
    bool supports_sdo_read = true;
    bool supports_sdo_write = true;
    bool supports_eeprom_save = true;
    bool supports_temperature = false;   // rev13 0x50/0x5A feedback has no temperature sensor field
    bool supports_tactile = false;       // No tactile sensor support on DH116S
    bool supports_force_control = false; // Current limit / torque_reached is NOT contact force control
    bool supports_ota = false;           // Handled by standalone maintenance tool

    bool supports_control_mode(int mode) const {
        return mode >= 0 && mode <= 5 && ((control_mode_mask & (1u << mode)) != 0u);
    }
    bool is_control_mode_verified(int mode) const {
        return mode >= 0 && mode <= 5 && ((verified_control_mode_mask & (1u << mode)) != 0u);
    }
};

struct DeviceInfo {
    std::string model = "DH116S";
    int hand_type = 0;           // SDK kinematics type (2 = DH116S)
    int hardware_hand_type = 0;  // Raw SDO 0x200e:1d (3 = DH116S)
    HandDirection direction = HandDirection::Unknown;
    std::string serial_number;
    int node_id = 0;
    int active_axes = 0;
    int total_dof = 0;
    std::string firmware_version;
    std::string protocol_version = "rev13";
    Backend backend = Backend::SocketCan;
    std::string transport_id;
    bool identity_verified = false;
    Capabilities capabilities{};
};

struct JointSpec {
    int axis_id = 0;               // 1..6
    int array_index = 0;           // 0..5
    std::string code;              // "J1".."J6"
    std::string name_en;
    std::string name_zh;
    std::string positive_direction;
    int position_min = 0;
    int position_max = 10000;
    int position_zero = 0;
    std::string position_unit = "stroke_0_10000";
    float angle_min_deg = 0.0f;
    float angle_max_deg = 0.0f;
    float angle_zero_deg = 0.0f;
    std::string angle_unit = "deg";
    int default_velocity = 20000;
    int min_velocity = 1;
    int max_velocity = 30000;
    int default_current_ma = 400;
    int min_current_ma = 0;
    int max_current_ma = 3000;
    bool uses_quadratic_linkage = false;
    int mechanical_dof_coupled = 1;
    std::string left_right_mapping;
};

struct DofInfo {
    int total = 0;
    int active = 0;
};

struct AngleLimits {
    float min_angle = 0.0f;
    float max_angle = 0.0f;
};

struct SdoValue {
    bool ok = false;
    std::uint32_t value = 0;
    std::uint32_t abort_code = 0;
};

struct BaudrateProfile {
    int bitrate = 1000000;
    int data_bitrate = 5000000;
    double arb_sample_point = 0.80;
    double data_sample_point = 0.75;
};

struct ConnectionOptions {
    Backend backend = Backend::SocketCan;
    std::string interface = "can0"; // Linux SocketCAN interface, already configured and UP.
    std::string serial;    // Windows GsUsbWinUsb (experimental/verified separately): exact USB serial.
    int channel = 0;
    int node_id = 1;
    int bitrate = 1000000; // Product default: 1 Mbps arbitration.
    int data_bitrate = 5000000; // Product default: 5 Mbps data, BRS enabled.
    double arb_sample_point = 0.80;  // CAN arbitration sample point (default 80%).
    double data_sample_point = 0.75; // CAN-FD data sample point (default 75%).
    // 1..255; nominal 20 targets 50 Hz. DH116S V1.22 with P50.19=200 uses 1 instead.
    int feedback_divider = 20;
    // Optional identity enforcement: when set, connect/motion verifies model & direction.
    int expected_hand_type = 0; // 0 = any; 2 = DH116S SDK type; 3 = DH116S SDO hardware_hand_type.
    HandDirection expected_direction = HandDirection::Unknown; // Unknown = any.
    bool enforce_identity_check = false;
};

// Order: thumb abduction, thumb flexion, index, middle, ring, little.
struct HandState {
    std::array<int, 6> positions{};
    std::array<float, 6> angles{};
    std::array<int, 6> velocities{};
    std::array<int, 6> currents{};
    std::array<bool, 6> enabled{};
    std::array<bool, 6> homed{};
    std::array<bool, 6> position_reached{};
    std::array<bool, 6> torque_reached{};
    std::array<std::uint8_t, 6> status_raw{};
    std::array<int, 6> fault_codes{};
    bool feedback_valid = false;
};

struct StateSnapshot {
    HandState state{};
    StateQuality quality = StateQuality::Uninitialized;
    std::uint64_t timestamp_ns = 0;      // Monotonic timestamp of latest feedback update
    std::uint64_t frame_seq = 0;         // Position feedback (0x50) sequence counter
    std::uint64_t status_frame_seq = 0;  // Status feedback (0x5A) sequence counter
    std::uint32_t age_ms = 0;            // Elapsed ms since oldest of latest (0x50, 0x5A) frames
    std::array<bool, 6> stopped{};
    std::array<bool, 6> emergency_stopped{};
    std::array<float, 6> temperatures_c{}; // Valid only when temperature_valid == true
    bool temperature_valid = false;        // False on DH116S rev13 (no temperature telemetry)
};

struct MotionOptions {
    int timeout_ms = 5000;
    int position_tolerance = 60;         // Counts (0..10000) considered mechanically reached
    int poll_interval_ms = 10;
    bool require_position_reached_bit = false;
};

struct CommandResult {
    std::uint64_t request_id = 0;
    std::uint64_t sent_timestamp_ns = 0;
    std::uint64_t completed_timestamp_ns = 0;
    std::uint32_t elapsed_ms = 0;
    CommandStatus status = CommandStatus::Rejected;
    bool accepted = false;
    bool acked = false;
    bool reached = false;
    int max_position_error = 0;
    SdkError error{};

    bool ok() const {
        return status == CommandStatus::Reached
            || status == CommandStatus::Accepted
            || status == CommandStatus::Acked;
    }
};

struct AdapterInfo {
    Backend backend = Backend::SocketCan;
    BackendSupportStatus support_status = BackendSupportStatus::Unsupported;
    bool busy = false;
    bool is_fd_ready = false;
    bool is_up = false;
    int busy_error_code = 0;
    int mtu = 0;
    std::string id;
    std::string label;
    std::string status_note;
};

struct BuildInfo {
    std::string sdk_version;
    std::string git_commit;
    bool git_dirty = false;
    std::string protocol_version;
    std::string target_os;
    std::string target_arch;
    std::string license;
};

struct HandSample {
    double timestamp_s = 0.0;
    HandState state{};
};

struct ScannedNode {
    int node_id = 0;
    int hand_type = 0;
    HandDirection direction = HandDirection::Unknown;
    std::string firmware_version;
    int bitrate = 0;             // Matched bus arbitration bitrate (bps), e.g. 1000000.
    int data_bitrate = 0;        // Matched bus data bitrate (bps), e.g. 5000000.
    double arb_sample_point = 0.80;
    double data_sample_point = 0.75;
    int device_bitrate = 0;      // Drive SDO P50.17 (0x201D:12) in bps if readable, else 0.
    int device_data_bitrate = 0; // Drive SDO P50.18 (0x201D:13) in bps if readable, else 0.
};

}  // namespace rphand
