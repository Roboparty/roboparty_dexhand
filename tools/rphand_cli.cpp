// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 Duanle

#include <rphand/hand.hpp>

#include <algorithm>
#include <array>
#include <cctype>
#include <charconv>
#include <chrono>
#include <cstdint>
#include <iomanip>
#include <iostream>
#include <limits>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

namespace {

std::string to_lower(std::string s) {
    std::transform(s.begin(), s.end(), s.begin(), [](unsigned char c) {
        return static_cast<char>(std::tolower(c));
    });
    return s;
}

const char* bool_str(bool v) { return v ? "true" : "false"; }

const char* backend_name(rphand::Backend b) {
    switch (b) {
        case rphand::Backend::SocketCan: return "SocketCan";
        case rphand::Backend::GsUsbWinUsb: return "GsUsbWinUsb";
    }
    return "Unknown";
}

const char* support_status_name(rphand::BackendSupportStatus s) {
    switch (s) {
        case rphand::BackendSupportStatus::OfficialBaseline: return "OfficialBaseline";
        case rphand::BackendSupportStatus::ExperimentalVerified: return "ExperimentalVerified";
        case rphand::BackendSupportStatus::PlannedUnverified: return "PlannedUnverified";
        case rphand::BackendSupportStatus::Unsupported: return "Unsupported";
    }
    return "Unknown";
}

const char* direction_name(rphand::HandDirection d) {
    switch (d) {
        case rphand::HandDirection::Unknown: return "Unknown";
        case rphand::HandDirection::Right: return "Right";
        case rphand::HandDirection::Left: return "Left";
    }
    return "Unknown";
}

const char* lifecycle_name(rphand::LifecycleState s) {
    switch (s) {
        case rphand::LifecycleState::Disconnected: return "Disconnected";
        case rphand::LifecycleState::Connecting: return "Connecting";
        case rphand::LifecycleState::ConnectedDisabled: return "ConnectedDisabled";
        case rphand::LifecycleState::EnabledIdle: return "EnabledIdle";
        case rphand::LifecycleState::Moving: return "Moving";
        case rphand::LifecycleState::Homing: return "Homing";
        case rphand::LifecycleState::Fault: return "Fault";
        case rphand::LifecycleState::Estop: return "Estop";
        case rphand::LifecycleState::LinkLost: return "LinkLost";
        case rphand::LifecycleState::Disconnecting: return "Disconnecting";
    }
    return "Unknown";
}

const char* state_quality_name(rphand::StateQuality q) {
    switch (q) {
        case rphand::StateQuality::Uninitialized: return "Uninitialized";
        case rphand::StateQuality::Ok: return "Ok";
        case rphand::StateQuality::Stale: return "Stale";
        case rphand::StateQuality::LinkLost: return "LinkLost";
        case rphand::StateQuality::Fault: return "Fault";
    }
    return "Unknown";
}

const char* error_domain_name(rphand::ErrorDomain d) {
    switch (d) {
        case rphand::ErrorDomain::None: return "None";
        case rphand::ErrorDomain::Argument: return "Argument";
        case rphand::ErrorDomain::State: return "State";
        case rphand::ErrorDomain::Transport: return "Transport";
        case rphand::ErrorDomain::Protocol: return "Protocol";
        case rphand::ErrorDomain::Timeout: return "Timeout";
        case rphand::ErrorDomain::DeviceFault: return "DeviceFault";
        case rphand::ErrorDomain::StaleFeedback: return "StaleFeedback";
        case rphand::ErrorDomain::Capability: return "Capability";
        case rphand::ErrorDomain::Identity: return "Identity";
        case rphand::ErrorDomain::Internal: return "Internal";
    }
    return "Unknown";
}

const char* error_code_name(rphand::ErrorCode c) {
    switch (c) {
        case rphand::ErrorCode::Ok: return "Ok";
        case rphand::ErrorCode::InvalidArgument: return "InvalidArgument";
        case rphand::ErrorCode::InvalidAxis: return "InvalidAxis";
        case rphand::ErrorCode::OutOfRange: return "OutOfRange";
        case rphand::ErrorCode::InvalidOptions: return "InvalidOptions";
        case rphand::ErrorCode::NotConnected: return "NotConnected";
        case rphand::ErrorCode::AlreadyConnected: return "AlreadyConnected";
        case rphand::ErrorCode::Busy: return "Busy";
        case rphand::ErrorCode::WrongLifecycleState: return "WrongLifecycleState";
        case rphand::ErrorCode::EstopActive: return "EstopActive";
        case rphand::ErrorCode::DeviceAlreadyOwned: return "DeviceAlreadyOwned";
        case rphand::ErrorCode::TransportNotFound: return "TransportNotFound";
        case rphand::ErrorCode::TransportDown: return "TransportDown";
        case rphand::ErrorCode::TransportMtuMismatch: return "TransportMtuMismatch";
        case rphand::ErrorCode::TransportPermissionDenied: return "TransportPermissionDenied";
        case rphand::ErrorCode::TransportBusyOrLocked: return "TransportBusyOrLocked";
        case rphand::ErrorCode::TransportSendFailed: return "TransportSendFailed";
        case rphand::ErrorCode::TransportReceiveFailed: return "TransportReceiveFailed";
        case rphand::ErrorCode::TransportBusOff: return "TransportBusOff";
        case rphand::ErrorCode::TransportUnsupportedBackend: return "TransportUnsupportedBackend";
        case rphand::ErrorCode::ProtocolMalformedFrame: return "ProtocolMalformedFrame";
        case rphand::ErrorCode::ProtocolSdoAborted: return "ProtocolSdoAborted";
        case rphand::ErrorCode::ProtocolUnexpectedReply: return "ProtocolUnexpectedReply";
        case rphand::ErrorCode::TimeoutConnect: return "TimeoutConnect";
        case rphand::ErrorCode::TimeoutSdo: return "TimeoutSdo";
        case rphand::ErrorCode::TimeoutMotion: return "TimeoutMotion";
        case rphand::ErrorCode::TimeoutConfirm: return "TimeoutConfirm";
        case rphand::ErrorCode::TimeoutHome: return "TimeoutHome";
        case rphand::ErrorCode::DeviceFaultActive: return "DeviceFaultActive";
        case rphand::ErrorCode::DeviceNotHomed: return "DeviceNotHomed";
        case rphand::ErrorCode::FeedbackMissing: return "FeedbackMissing";
        case rphand::ErrorCode::FeedbackStale: return "FeedbackStale";
        case rphand::ErrorCode::CapabilityUnsupported: return "CapabilityUnsupported";
        case rphand::ErrorCode::ControlModeUnsupported: return "ControlModeUnsupported";
        case rphand::ErrorCode::IdentityMismatch: return "IdentityMismatch";
        case rphand::ErrorCode::IdentityUnknown: return "IdentityUnknown";
        case rphand::ErrorCode::Cancelled: return "Cancelled";
        case rphand::ErrorCode::InternalError: return "InternalError";
    }
    return "Unknown";
}

std::string format_control_modes(std::uint32_t mask) {
    static constexpr std::array<const char*, 6> kModeNames = {
        "Position(0)",
        "Velocity(1)",
        "Torque(2)",
        "PositionTorque(3)",
        "VelocityTorque(4)",
        "Home(5)",
    };
    std::ostringstream oss;
    oss << "0x" << std::hex << std::setfill('0') << std::setw(2) << mask << std::dec << " [";
    bool first = true;
    for (int i = 0; i < 6; ++i) {
        if ((mask & (1u << i)) != 0u) {
            if (!first) oss << ", ";
            oss << kModeNames[static_cast<std::size_t>(i)];
            first = false;
        }
    }
    oss << "]";
    return oss.str();
}

void print_sdk_error(const rphand::SdkError& err) {
    std::cerr << "SdkError:\n"
              << "  domain:        " << error_domain_name(err.domain)
              << " (" << static_cast<std::uint32_t>(err.domain) << ")\n"
              << "  code:          " << error_code_name(err.code)
              << " (" << static_cast<std::uint32_t>(err.code) << ")\n"
              << "  raw_code:      " << err.raw_code << "\n"
              << "  retryable:     " << bool_str(err.retryable) << "\n"
              << "  auto_stopped:  " << bool_str(err.auto_stopped) << "\n"
              << "  log_id:        " << err.log_id << "\n";
    if (!err.device_id.empty()) {
        std::cerr << "  device_id:     " << err.device_id << "\n";
    }
    std::cerr << "  message:       " << (err.message.empty() ? "(none)" : err.message) << "\n"
              << "  recovery_hint: " << (err.recovery_hint.empty() ? "(none)" : err.recovery_hint) << "\n";
}

struct ScopedDisconnect {
    rphand::Hand& hand;
    ~ScopedDisconnect() {
        if (hand.is_connected()) {
            hand.disconnect();
        }
    }
};

bool parse_int(const std::string& text, int& out, int min_val, int max_val) {
    if (text.empty()) return false;
    int value = 0;
    const auto res = std::from_chars(text.data(), text.data() + text.size(), value);
    if (res.ec != std::errc{} || res.ptr != text.data() + text.size()) return false;
    if (value < min_val || value > max_val) return false;
    out = value;
    return true;
}

bool parse_backend(const std::string& text, rphand::Backend& out) {
    const std::string v = to_lower(text);
    if (v == "socketcan" || v == "socket_can" || v == "socket-can") {
        out = rphand::Backend::SocketCan;
        return true;
    }
    if (v == "gsusb" || v == "gs_usb" || v == "gs-usb" || v == "gsusb_winusb" || v == "gsusbwinusb") {
        out = rphand::Backend::GsUsbWinUsb;
        return true;
    }
    return false;
}

bool parse_direction(const std::string& text, rphand::HandDirection& out, bool allow_unknown) {
    const std::string v = to_lower(text);
    if (v == "left" || v == "l") {
        out = rphand::HandDirection::Left;
        return true;
    }
    if (v == "right" || v == "r") {
        out = rphand::HandDirection::Right;
        return true;
    }
    if (allow_unknown && (v == "unknown" || v == "any")) {
        out = rphand::HandDirection::Unknown;
        return true;
    }
    return false;
}

void print_usage(std::ostream& os) {
    os << "Usage: rphand-cli <command> [options]\n\n"
       << "Commands:\n"
       << "  version       Print SDK build info (version, git commit/dirty, protocol, OS/arch, license)\n"
       << "  discover      Enumerate platform CAN adapters; pass --scan for read-only bus scan\n"
       << "  joints        Print frozen 6-axis DH116S JointSpec table\n"
       << "  info          Connect and print DeviceInfo, Capabilities, and LifecycleState\n"
       << "  state         Connect and print StateSnapshot sample(s)\n"
       << "  stop          Connect and issue controlled stop\n"
       << "  disable       Connect and disable motor torque\n"
       << "  estop         Connect and issue urgent emergency stop\n"
       << "  bundle        Export JSON diagnostic support bundle (online or --offline)\n\n"
       << "Connection options:\n"
       << "  --backend <socketcan|gsusb>    Transport backend (default: socketcan on Linux, gsusb on Windows)\n"
       << "  --interface <can0>             Linux SocketCAN interface name (default: can0)\n"
       << "  --serial <sn>                  Windows GS-USB adapter serial (experimental)\n"
       << "  --channel <n>                  Adapter channel index (default: 0)\n"
       << "  --node-id <1..127>             CANopen node ID (default: 1)\n"
       << "  --bitrate <bps>                Arbitration bitrate in bps (default: 1000000)\n"
       << "  --data-bitrate <bps>           CAN-FD data bitrate in bps (default: 5000000)\n"
       << "  --feedback-divider <1..255>    Nominal 20 adapts to 1 for DH116S V1.22 with P50.19=200\n\n"
       << "Command options:\n"
       << "  discover: --scan [--start-id 1] [--end-id 16] [--timeout-ms 60]\n"
       << "  joints:   [--direction left|right|unknown]\n"
       << "  info:     [--expect-direction left|right] [--expect-hand-type <id>]\n"
       << "  state:    [--count 1] [--interval-ms 100] [--expect-direction left|right]\n"
       << "  stop|disable|estop: [--axis 0..6] (0=all axes)\n"
       << "  bundle:   --output <path.json> [--offline]\n\n"
       << "General:\n"
       << "  -h, --help                     Show this help message and exit 0\n";
}

struct ParsedConnArgs {
    rphand::ConnectionOptions options;
    bool backend_explicit = false;
    bool interface_explicit = false;
    bool serial_explicit = false;
};

void finalize_backend_defaults(ParsedConnArgs& conn) {
    if (!conn.backend_explicit) {
        if (conn.serial_explicit && !conn.interface_explicit) {
            conn.options.backend = rphand::Backend::GsUsbWinUsb;
        } else if (conn.interface_explicit && !conn.serial_explicit) {
            conn.options.backend = rphand::Backend::SocketCan;
        } else {
#ifdef _WIN32
            conn.options.backend = rphand::Backend::GsUsbWinUsb;
#else
            conn.options.backend = rphand::Backend::SocketCan;
#endif
        }
    }
}

bool try_parse_common_conn_flag(int argc, char** argv, int& i, ParsedConnArgs& conn,
                                bool allow_identity_filters, std::string& err_msg) {
    const std::string arg = argv[i];
    auto require_val = [&](std::string& val) -> bool {
        if (i + 1 >= argc) {
            err_msg = "Missing value for option: " + arg;
            return false;
        }
        val = argv[++i];
        return true;
    };

    if (arg == "--backend") {
        std::string val;
        if (!require_val(val)) return false;
        if (!parse_backend(val, conn.options.backend)) {
            err_msg = "Invalid --backend value '" + val + "' (expected socketcan or gsusb)";
            return false;
        }
        conn.backend_explicit = true;
        return true;
    }
    if (arg == "--interface") {
        std::string val;
        if (!require_val(val)) return false;
        if (val.empty()) {
            err_msg = "--interface must not be empty";
            return false;
        }
        conn.options.interface = val;
        conn.interface_explicit = true;
        return true;
    }
    if (arg == "--serial") {
        std::string val;
        if (!require_val(val)) return false;
        if (val.empty()) {
            err_msg = "--serial must not be empty";
            return false;
        }
        conn.options.serial = val;
        conn.serial_explicit = true;
        return true;
    }
    if (arg == "--channel") {
        std::string val;
        if (!require_val(val)) return false;
        if (!parse_int(val, conn.options.channel, 0, 15)) {
            err_msg = "Invalid --channel value '" + val + "' (expected 0..15)";
            return false;
        }
        return true;
    }
    if (arg == "--node-id") {
        std::string val;
        if (!require_val(val)) return false;
        if (!parse_int(val, conn.options.node_id, 1, 127)) {
            err_msg = "Invalid --node-id value '" + val + "' (expected 1..127)";
            return false;
        }
        return true;
    }
    if (arg == "--bitrate") {
        std::string val;
        if (!require_val(val)) return false;
        if (!parse_int(val, conn.options.bitrate, 1, std::numeric_limits<int>::max())) {
            err_msg = "Invalid --bitrate value '" + val + "'";
            return false;
        }
        return true;
    }
    if (arg == "--data-bitrate") {
        std::string val;
        if (!require_val(val)) return false;
        if (!parse_int(val, conn.options.data_bitrate, 1, std::numeric_limits<int>::max())) {
            err_msg = "Invalid --data-bitrate value '" + val + "'";
            return false;
        }
        return true;
    }
    if (arg == "--feedback-divider") {
        std::string val;
        if (!require_val(val)) return false;
        if (!parse_int(val, conn.options.feedback_divider, 1, 255)) {
            err_msg = "Invalid --feedback-divider value '" + val + "' (expected 1..255)";
            return false;
        }
        return true;
    }
    if (allow_identity_filters && arg == "--expect-direction") {
        std::string val;
        if (!require_val(val)) return false;
        if (!parse_direction(val, conn.options.expected_direction, false)) {
            err_msg = "Invalid --expect-direction value '" + val + "' (expected left or right)";
            return false;
        }
        conn.options.enforce_identity_check = true;
        return true;
    }
    if (allow_identity_filters && arg == "--expect-hand-type") {
        std::string val;
        if (!require_val(val)) return false;
        if (!parse_int(val, conn.options.expected_hand_type, 1, 255)) {
            err_msg = "Invalid --expect-hand-type value '" + val + "' (expected 1..255)";
            return false;
        }
        conn.options.enforce_identity_check = true;
        return true;
    }
    if (allow_identity_filters && arg == "--enforce-identity") {
        conn.options.enforce_identity_check = true;
        return true;
    }
    return false;
}

bool has_help_flag(int argc, char** argv, int start_index) {
    for (int i = start_index; i < argc; ++i) {
        const std::string arg = argv[i];
        if (arg == "-h" || arg == "--help") return true;
    }
    return false;
}

int cmd_version(int argc, char** argv) {
    if (has_help_flag(argc, argv, 2)) {
        print_usage(std::cout);
        return 0;
    }
    if (argc > 2) {
        std::cerr << "Unknown option for 'version': " << argv[2] << "\n";
        return 2;
    }
    const auto info = rphand::Hand::build_info();
    std::cout << "sdk_version:      " << info.sdk_version << "\n"
              << "git_commit:       " << info.git_commit << "\n"
              << "git_dirty:        " << bool_str(info.git_dirty) << "\n"
              << "protocol_version: " << info.protocol_version << "\n"
              << "target_os:        " << info.target_os << "\n"
              << "target_arch:      " << info.target_arch << "\n"
              << "license:          " << info.license << "\n";
    return 0;
}

int cmd_discover(int argc, char** argv) {
    if (has_help_flag(argc, argv, 2)) {
        print_usage(std::cout);
        return 0;
    }

    ParsedConnArgs conn;
    bool run_scan = false;
    int start_id = 1;
    int end_id = 16;
    int timeout_ms = 60;

    for (int i = 2; i < argc; ++i) {
        const std::string arg = argv[i];
        std::string err_msg;
        if (arg == "--scan") {
            run_scan = true;
        } else if (arg == "--start-id") {
            if (i + 1 >= argc || !parse_int(argv[++i], start_id, 1, 127)) {
                std::cerr << "Invalid --start-id value (expected 1..127)\n";
                return 2;
            }
        } else if (arg == "--end-id") {
            if (i + 1 >= argc || !parse_int(argv[++i], end_id, 1, 127)) {
                std::cerr << "Invalid --end-id value (expected 1..127)\n";
                return 2;
            }
        } else if (arg == "--timeout-ms") {
            if (i + 1 >= argc || !parse_int(argv[++i], timeout_ms, 1, 10000)) {
                std::cerr << "Invalid --timeout-ms value (expected 1..10000)\n";
                return 2;
            }
        } else if (try_parse_common_conn_flag(argc, argv, i, conn, false, err_msg)) {
            continue;
        } else if (!err_msg.empty()) {
            std::cerr << err_msg << "\n";
            return 2;
        } else {
            std::cerr << "Unknown option for 'discover': " << arg << "\n";
            return 2;
        }
    }

    if (start_id > end_id) {
        std::cerr << "--start-id (" << start_id << ") must be <= --end-id (" << end_id << ")\n";
        return 2;
    }

    std::cout << "Backend Support:\n"
              << "  SocketCan:   "
              << support_status_name(rphand::Hand::backend_support_status(rphand::Backend::SocketCan))
              << "\n"
              << "  GsUsbWinUsb: "
              << support_status_name(rphand::Hand::backend_support_status(rphand::Backend::GsUsbWinUsb))
              << "\n\n";

    const auto adapters = rphand::Hand::enumerate_adapters();
    std::cout << "Adapters (" << adapters.size() << "):\n";
    if (adapters.empty()) {
        std::cout << "  (none found)\n";
    } else {
        for (const auto& a : adapters) {
            std::cout << "  - id=" << a.id
                      << " backend=" << backend_name(a.backend)
                      << " support=" << support_status_name(a.support_status)
                      << " up=" << bool_str(a.is_up)
                      << " fd_ready=" << bool_str(a.is_fd_ready)
                      << " mtu=" << a.mtu
                      << " busy=" << bool_str(a.busy);
            if (a.busy_error_code != 0) {
                std::cout << " busy_err=" << a.busy_error_code;
            }
            if (!a.label.empty()) {
                std::cout << " label=\"" << a.label << "\"";
            }
            if (!a.status_note.empty()) {
                std::cout << " note=\"" << a.status_note << "\"";
            }
            std::cout << "\n";
        }
    }

    if (!run_scan) {
        return 0;
    }

    finalize_backend_defaults(conn);
    if (conn.options.backend == rphand::Backend::GsUsbWinUsb && conn.options.serial.empty()) {
        std::cerr << "Error: --scan with gsusb backend requires --serial <sn>\n";
        return 2;
    }

    std::cout << "\nBus Scan (read-only): backend=" << backend_name(conn.options.backend);
    if (conn.options.backend == rphand::Backend::SocketCan) {
        std::cout << " interface=" << conn.options.interface;
    } else {
        std::cout << " serial=" << conn.options.serial << " channel=" << conn.options.channel;
    }
    std::cout << " ids=" << start_id << ".." << end_id
              << " timeout_ms=" << timeout_ms << "\n";

    const auto nodes = rphand::Hand::scan_bus(conn.options, start_id, end_id, timeout_ms);
    std::cout << "Scanned Nodes (" << nodes.size() << "):\n";
    if (nodes.empty()) {
        std::cout << "  (no responding nodes found)\n";
        return 0;
    }

    for (const auto& n : nodes) {
        std::cout << "  - node_id=" << n.node_id
                  << " hand_type=" << n.hand_type
                  << " direction=" << direction_name(n.direction)
                  << " firmware=" << (n.firmware_version.empty() ? "(unknown)" : n.firmware_version)
                  << " bus_rate=" << n.bitrate << "/" << n.data_bitrate
                  << " sample_point=" << std::fixed << std::setprecision(2)
                  << n.arb_sample_point << "/" << n.data_sample_point;
        if (n.device_bitrate > 0 || n.device_data_bitrate > 0) {
            std::cout << " device_rate=" << n.device_bitrate << "/" << n.device_data_bitrate;
        }
        std::cout << "\n";
    }
    return 0;
}

int cmd_joints(int argc, char** argv) {
    if (has_help_flag(argc, argv, 2)) {
        print_usage(std::cout);
        return 0;
    }

    rphand::HandDirection direction = rphand::HandDirection::Unknown;
    for (int i = 2; i < argc; ++i) {
        const std::string arg = argv[i];
        if (arg == "--direction") {
            if (i + 1 >= argc || !parse_direction(argv[++i], direction, true)) {
                std::cerr << "Invalid --direction value (expected left, right, or unknown)\n";
                return 2;
            }
        } else {
            std::cerr << "Unknown option for 'joints': " << arg << "\n";
            return 2;
        }
    }

    const auto specs = rphand::Hand::dh116s_joint_specs(direction);
    std::cout << "DH116S JointSpec Table (direction=" << direction_name(direction) << "):\n";
    std::cout << std::left
              << std::setw(5) << "Axis"
              << std::setw(4) << "Idx"
              << std::setw(5) << "Code"
              << std::setw(20) << "Name"
              << std::setw(14) << "PosRange"
              << std::setw(18) << "AngleDeg"
              << std::setw(14) << "Vel(def/max)"
              << std::setw(14) << "Cur_mA(d/m)"
              << std::setw(7) << "Quad"
              << std::setw(5) << "DOF"
              << "PositiveDirection\n";
    std::cout << std::string(120, '-') << "\n";

    for (const auto& j : specs) {
        std::ostringstream pos_range;
        pos_range << j.position_min << ".." << j.position_max;

        std::ostringstream ang_range;
        ang_range << std::fixed << std::setprecision(1)
                  << j.angle_min_deg << ".." << j.angle_max_deg;

        std::ostringstream vel_range;
        vel_range << j.default_velocity << "/" << j.max_velocity;

        std::ostringstream cur_range;
        cur_range << j.default_current_ma << "/" << j.max_current_ma;

        std::cout << std::left
                  << std::setw(5) << j.axis_id
                  << std::setw(4) << j.array_index
                  << std::setw(5) << j.code
                  << std::setw(20) << j.name_en
                  << std::setw(14) << pos_range.str()
                  << std::setw(18) << ang_range.str()
                  << std::setw(14) << vel_range.str()
                  << std::setw(14) << cur_range.str()
                  << std::setw(7) << bool_str(j.uses_quadratic_linkage)
                  << std::setw(5) << j.mechanical_dof_coupled
                  << j.positive_direction << "\n";
        if (!j.left_right_mapping.empty()) {
            std::cout << "      mapping: " << j.left_right_mapping << "\n";
        }
    }
    return 0;
}

void print_capabilities(const rphand::Capabilities& caps) {
    std::cout << "Capabilities:\n"
              << "  control_mode_mask:          " << format_control_modes(caps.control_mode_mask) << "\n"
              << "  verified_control_mode_mask: " << format_control_modes(caps.verified_control_mode_mask) << "\n"
              << "  supports_canfd:             " << bool_str(caps.supports_canfd) << "\n"
              << "  supports_standard_can:      " << bool_str(caps.supports_standard_can) << "\n"
              << "  supports_sdo_read:          " << bool_str(caps.supports_sdo_read) << "\n"
              << "  supports_sdo_write:         " << bool_str(caps.supports_sdo_write) << "\n"
              << "  supports_eeprom_save:       " << bool_str(caps.supports_eeprom_save) << "\n"
              << "  supports_temperature:       " << bool_str(caps.supports_temperature) << "\n"
              << "  supports_tactile:           " << bool_str(caps.supports_tactile) << "\n"
              << "  supports_force_control:     " << bool_str(caps.supports_force_control) << "\n"
              << "  supports_ota:               " << bool_str(caps.supports_ota) << "\n";
}

int cmd_info(int argc, char** argv) {
    if (has_help_flag(argc, argv, 2)) {
        print_usage(std::cout);
        return 0;
    }

    ParsedConnArgs conn;
    for (int i = 2; i < argc; ++i) {
        std::string err_msg;
        if (try_parse_common_conn_flag(argc, argv, i, conn, true, err_msg)) {
            continue;
        }
        if (!err_msg.empty()) {
            std::cerr << err_msg << "\n";
            return 2;
        }
        std::cerr << "Unknown option for 'info': " << argv[i] << "\n";
        return 2;
    }
    finalize_backend_defaults(conn);

    rphand::Hand hand;
    ScopedDisconnect guard{hand};
    if (!hand.connect(conn.options)) {
        print_sdk_error(hand.get_last_error());
        return 1;
    }

    const auto info = hand.get_device_info();
    const auto caps = hand.get_capabilities();
    const auto lifecycle = hand.get_lifecycle_state();

    std::cout << "LifecycleState: " << lifecycle_name(lifecycle)
              << " (" << static_cast<unsigned>(lifecycle) << ")\n\n";

    std::cout << "DeviceInfo:\n"
              << "  model:              " << info.model << "\n"
              << "  hand_type:          " << info.hand_type << "\n"
              << "  hardware_hand_type: " << info.hardware_hand_type << "\n"
              << "  direction:          " << direction_name(info.direction) << "\n"
              << "  serial_number:      " << (info.serial_number.empty() ? "(unknown)" : info.serial_number) << "\n"
              << "  node_id:            " << info.node_id << "\n"
              << "  active_axes:        " << info.active_axes << "\n"
              << "  total_dof:          " << info.total_dof << "\n"
              << "  firmware_version:   " << (info.firmware_version.empty() ? "(unknown)" : info.firmware_version) << "\n"
              << "  protocol_version:   " << info.protocol_version << "\n"
              << "  backend:            " << backend_name(info.backend) << "\n"
              << "  transport_id:       " << (info.transport_id.empty() ? "(none)" : info.transport_id) << "\n"
              << "  identity_verified:  " << bool_str(info.identity_verified) << "\n\n";

    print_capabilities(caps);
    return 0;
}

template <typename T>
void print_array_line(const char* label, const std::array<T, 6>& values) {
    std::cout << "  " << std::left << std::setw(18) << label << "[";
    for (std::size_t i = 0; i < values.size(); ++i) {
        if (i > 0) std::cout << ", ";
        std::cout << values[i];
    }
    std::cout << "]\n";
}

void print_bool_array_line(const char* label, const std::array<bool, 6>& values) {
    std::cout << "  " << std::left << std::setw(18) << label << "[";
    for (std::size_t i = 0; i < values.size(); ++i) {
        if (i > 0) std::cout << ", ";
        std::cout << (values[i] ? "1" : "0");
    }
    std::cout << "]\n";
}

void print_float_array_line(const char* label, const std::array<float, 6>& values) {
    std::cout << "  " << std::left << std::setw(18) << label << "[";
    const auto old_flags = std::cout.flags();
    const auto old_prec = std::cout.precision();
    std::cout << std::fixed << std::setprecision(2);
    for (std::size_t i = 0; i < values.size(); ++i) {
        if (i > 0) std::cout << ", ";
        std::cout << values[i];
    }
    std::cout.flags(old_flags);
    std::cout.precision(old_prec);
    std::cout << "]\n";
}

int cmd_state(int argc, char** argv) {
    if (has_help_flag(argc, argv, 2)) {
        print_usage(std::cout);
        return 0;
    }

    ParsedConnArgs conn;
    int count = 1;
    int interval_ms = 100;

    for (int i = 2; i < argc; ++i) {
        const std::string arg = argv[i];
        std::string err_msg;
        if (arg == "--count") {
            if (i + 1 >= argc || !parse_int(argv[++i], count, 1, 1000000)) {
                std::cerr << "Invalid --count value (expected >= 1)\n";
                return 2;
            }
        } else if (arg == "--interval-ms") {
            if (i + 1 >= argc || !parse_int(argv[++i], interval_ms, 0, 60000)) {
                std::cerr << "Invalid --interval-ms value (expected 0..60000)\n";
                return 2;
            }
        } else if (try_parse_common_conn_flag(argc, argv, i, conn, true, err_msg)) {
            continue;
        } else if (!err_msg.empty()) {
            std::cerr << err_msg << "\n";
            return 2;
        } else {
            std::cerr << "Unknown option for 'state': " << arg << "\n";
            return 2;
        }
    }
    finalize_backend_defaults(conn);

    rphand::Hand hand;
    ScopedDisconnect guard{hand};
    if (!hand.connect(conn.options)) {
        print_sdk_error(hand.get_last_error());
        return 1;
    }

    for (int sample = 0; sample < count; ++sample) {
        if (sample > 0 && interval_ms > 0) {
            std::this_thread::sleep_for(std::chrono::milliseconds(interval_ms));
        }
        const auto snap = hand.get_state_snapshot();
        const auto lifecycle = hand.get_lifecycle_state();
        std::cout << "StateSnapshot [" << (sample + 1) << "/" << count << "]:\n"
                  << "  lifecycle:        " << lifecycle_name(lifecycle) << "\n"
                  << "  quality:          " << state_quality_name(snap.quality)
                  << " (" << static_cast<unsigned>(snap.quality) << ")\n"
                  << "  feedback_valid:   " << bool_str(snap.state.feedback_valid) << "\n"
                  << "  timestamp_ns:     " << snap.timestamp_ns << "\n"
                  << "  frame_seq:        " << snap.frame_seq << "\n"
                  << "  status_frame_seq: " << snap.status_frame_seq << "\n"
                  << "  age_ms:           " << snap.age_ms << "\n"
                  << "  temperature_valid:" << " " << bool_str(snap.temperature_valid) << "\n";
        print_array_line("positions:", snap.state.positions);
        print_float_array_line("angles_deg:", snap.state.angles);
        print_array_line("velocities:", snap.state.velocities);
        print_array_line("currents_ma:", snap.state.currents);
        print_bool_array_line("enabled:", snap.state.enabled);
        print_bool_array_line("homed:", snap.state.homed);
        print_bool_array_line("position_reached:", snap.state.position_reached);
        print_bool_array_line("torque_reached:", snap.state.torque_reached);
        print_bool_array_line("stopped:", snap.stopped);
        print_bool_array_line("emergency_stopped:", snap.emergency_stopped);
        print_array_line("fault_codes:", snap.state.fault_codes);
        if (snap.temperature_valid) {
            print_float_array_line("temperatures_c:", snap.temperatures_c);
        }
    }
    return 0;
}

int cmd_safety_action(const std::string& action, int argc, char** argv) {
    if (has_help_flag(argc, argv, 2)) {
        print_usage(std::cout);
        return 0;
    }

    ParsedConnArgs conn;
    int axis = 0;

    for (int i = 2; i < argc; ++i) {
        const std::string arg = argv[i];
        std::string err_msg;
        if (arg == "--axis") {
            if (i + 1 >= argc || !parse_int(argv[++i], axis, 0, 6)) {
                std::cerr << "Invalid --axis value (expected 0..6)\n";
                return 2;
            }
        } else if (try_parse_common_conn_flag(argc, argv, i, conn, false, err_msg)) {
            continue;
        } else if (!err_msg.empty()) {
            std::cerr << err_msg << "\n";
            return 2;
        } else {
            std::cerr << "Unknown option for '" << action << "': " << arg << "\n";
            return 2;
        }
    }
    finalize_backend_defaults(conn);

    rphand::Hand hand;
    ScopedDisconnect guard{hand};
    if (!hand.connect(conn.options)) {
        print_sdk_error(hand.get_last_error());
        return 1;
    }

    bool ok = false;
    if (action == "stop") {
        ok = hand.stop(axis);
    } else if (action == "disable") {
        ok = hand.disable(axis);
    } else if (action == "estop") {
        ok = hand.estop(axis);
    }

    if (!ok) {
        print_sdk_error(hand.get_last_error());
        return 1;
    }

    std::cout << action << " succeeded (axis=" << axis
              << ", lifecycle=" << lifecycle_name(hand.get_lifecycle_state()) << ")\n";
    return 0;
}

int cmd_bundle(int argc, char** argv) {
    if (has_help_flag(argc, argv, 2)) {
        print_usage(std::cout);
        return 0;
    }

    ParsedConnArgs conn;
    std::string output_path;
    bool offline = false;

    for (int i = 2; i < argc; ++i) {
        const std::string arg = argv[i];
        std::string err_msg;
        if (arg == "--offline") {
            offline = true;
        } else if (arg == "--output" || arg == "-o") {
            if (i + 1 >= argc) {
                std::cerr << "Missing value for " << arg << "\n";
                return 2;
            }
            output_path = argv[++i];
        } else if (try_parse_common_conn_flag(argc, argv, i, conn, true, err_msg)) {
            continue;
        } else if (!err_msg.empty()) {
            std::cerr << err_msg << "\n";
            return 2;
        } else {
            std::cerr << "Unknown option for 'bundle': " << arg << "\n";
            return 2;
        }
    }

    if (output_path.empty()) {
        std::cerr << "Error: 'bundle' requires --output <path.json>\n";
        return 2;
    }

    rphand::Hand hand;
    ScopedDisconnect guard{hand};

    if (!offline) {
        finalize_backend_defaults(conn);
        if (!hand.connect(conn.options)) {
            const auto connect_err = hand.get_last_error();
            print_sdk_error(connect_err);
            // Still attempt to export the diagnostic bundle so the connect failure event is captured.
            if (hand.export_support_bundle(output_path)) {
                std::cerr << "Diagnostic support bundle (with connect failure context) written to: "
                          << output_path << "\n";
            } else {
                std::cerr << "Additionally failed to write support bundle:\n";
                print_sdk_error(hand.get_last_error());
            }
            return 1;
        }
    }

    if (!hand.export_support_bundle(output_path)) {
        print_sdk_error(hand.get_last_error());
        return 1;
    }

    std::cout << "Support bundle exported (" << (offline ? "offline" : "online")
              << ") to: " << output_path << "\n";
    return 0;
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 2) {
        print_usage(std::cerr);
        return 2;
    }

    const std::string cmd = argv[1];
    if (cmd == "-h" || cmd == "--help" || cmd == "help") {
        print_usage(std::cout);
        return 0;
    }
    if (cmd == "version") return cmd_version(argc, argv);
    if (cmd == "discover") return cmd_discover(argc, argv);
    if (cmd == "joints") return cmd_joints(argc, argv);
    if (cmd == "info") return cmd_info(argc, argv);
    if (cmd == "state") return cmd_state(argc, argv);
    if (cmd == "stop" || cmd == "disable" || cmd == "estop") {
        return cmd_safety_action(cmd, argc, argv);
    }
    if (cmd == "bundle") return cmd_bundle(argc, argv);

    std::cerr << "Unknown command: " << cmd << "\n\n";
    print_usage(std::cerr);
    return 2;
}
