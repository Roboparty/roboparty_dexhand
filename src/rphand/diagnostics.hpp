// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 Duanle

#pragma once

#include <rphand/types.hpp>

#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <ctime>
#include <iomanip>
#include <mutex>
#include <sstream>
#include <string>
#include <utility>
#include <vector>

namespace rphand::detail {

inline std::uint64_t steady_now_ns() {
    const auto ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
                        std::chrono::steady_clock::now().time_since_epoch())
                        .count();
    return ns > 0 ? static_cast<std::uint64_t>(ns) : 0u;
}

inline std::string current_utc_iso8601() {
    const auto now = std::chrono::system_clock::now();
    const std::time_t tt = std::chrono::system_clock::to_time_t(now);
    std::tm utc{};
#if defined(_WIN32)
    gmtime_s(&utc, &tt);
#else
    gmtime_r(&tt, &utc);
#endif
    std::ostringstream oss;
    oss << std::put_time(&utc, "%Y-%m-%dT%H:%M:%SZ");
    return oss.str();
}

inline const char* to_string(Backend value) {
    switch (value) {
        case Backend::SocketCan: return "SocketCan";
        case Backend::GsUsbWinUsb: return "GsUsbWinUsb";
    }
    return "Unknown";
}

inline const char* to_string(BackendSupportStatus value) {
    switch (value) {
        case BackendSupportStatus::OfficialBaseline: return "OfficialBaseline";
        case BackendSupportStatus::ExperimentalVerified: return "ExperimentalVerified";
        case BackendSupportStatus::PlannedUnverified: return "PlannedUnverified";
        case BackendSupportStatus::Unsupported: return "Unsupported";
    }
    return "Unsupported";
}

inline const char* to_string(HandDirection value) {
    switch (value) {
        case HandDirection::Unknown: return "Unknown";
        case HandDirection::Right: return "Right";
        case HandDirection::Left: return "Left";
    }
    return "Unknown";
}

inline const char* to_string(LifecycleState value) {
    switch (value) {
        case LifecycleState::Disconnected: return "Disconnected";
        case LifecycleState::Connecting: return "Connecting";
        case LifecycleState::ConnectedDisabled: return "ConnectedDisabled";
        case LifecycleState::EnabledIdle: return "EnabledIdle";
        case LifecycleState::Moving: return "Moving";
        case LifecycleState::Homing: return "Homing";
        case LifecycleState::Fault: return "Fault";
        case LifecycleState::Estop: return "Estop";
        case LifecycleState::LinkLost: return "LinkLost";
        case LifecycleState::Disconnecting: return "Disconnecting";
    }
    return "Disconnected";
}

inline const char* to_string(StateQuality value) {
    switch (value) {
        case StateQuality::Uninitialized: return "Uninitialized";
        case StateQuality::Ok: return "Ok";
        case StateQuality::Stale: return "Stale";
        case StateQuality::LinkLost: return "LinkLost";
        case StateQuality::Fault: return "Fault";
    }
    return "Uninitialized";
}

inline const char* to_string(ErrorDomain value) {
    switch (value) {
        case ErrorDomain::None: return "None";
        case ErrorDomain::Argument: return "Argument";
        case ErrorDomain::State: return "State";
        case ErrorDomain::Transport: return "Transport";
        case ErrorDomain::Protocol: return "Protocol";
        case ErrorDomain::Timeout: return "Timeout";
        case ErrorDomain::DeviceFault: return "DeviceFault";
        case ErrorDomain::StaleFeedback: return "StaleFeedback";
        case ErrorDomain::Capability: return "Capability";
        case ErrorDomain::Identity: return "Identity";
        case ErrorDomain::Internal: return "Internal";
    }
    return "Internal";
}

inline const char* to_string(ErrorCode value) {
    switch (value) {
        case ErrorCode::Ok: return "Ok";
        case ErrorCode::InvalidArgument: return "InvalidArgument";
        case ErrorCode::InvalidAxis: return "InvalidAxis";
        case ErrorCode::OutOfRange: return "OutOfRange";
        case ErrorCode::InvalidOptions: return "InvalidOptions";
        case ErrorCode::NotConnected: return "NotConnected";
        case ErrorCode::AlreadyConnected: return "AlreadyConnected";
        case ErrorCode::Busy: return "Busy";
        case ErrorCode::WrongLifecycleState: return "WrongLifecycleState";
        case ErrorCode::EstopActive: return "EstopActive";
        case ErrorCode::DeviceAlreadyOwned: return "DeviceAlreadyOwned";
        case ErrorCode::TransportNotFound: return "TransportNotFound";
        case ErrorCode::TransportDown: return "TransportDown";
        case ErrorCode::TransportMtuMismatch: return "TransportMtuMismatch";
        case ErrorCode::TransportPermissionDenied: return "TransportPermissionDenied";
        case ErrorCode::TransportBusyOrLocked: return "TransportBusyOrLocked";
        case ErrorCode::TransportSendFailed: return "TransportSendFailed";
        case ErrorCode::TransportReceiveFailed: return "TransportReceiveFailed";
        case ErrorCode::TransportBusOff: return "TransportBusOff";
        case ErrorCode::TransportUnsupportedBackend: return "TransportUnsupportedBackend";
        case ErrorCode::ProtocolMalformedFrame: return "ProtocolMalformedFrame";
        case ErrorCode::ProtocolSdoAborted: return "ProtocolSdoAborted";
        case ErrorCode::ProtocolUnexpectedReply: return "ProtocolUnexpectedReply";
        case ErrorCode::TimeoutConnect: return "TimeoutConnect";
        case ErrorCode::TimeoutSdo: return "TimeoutSdo";
        case ErrorCode::TimeoutMotion: return "TimeoutMotion";
        case ErrorCode::TimeoutConfirm: return "TimeoutConfirm";
        case ErrorCode::TimeoutHome: return "TimeoutHome";
        case ErrorCode::DeviceFaultActive: return "DeviceFaultActive";
        case ErrorCode::DeviceNotHomed: return "DeviceNotHomed";
        case ErrorCode::FeedbackMissing: return "FeedbackMissing";
        case ErrorCode::FeedbackStale: return "FeedbackStale";
        case ErrorCode::CapabilityUnsupported: return "CapabilityUnsupported";
        case ErrorCode::ControlModeUnsupported: return "ControlModeUnsupported";
        case ErrorCode::IdentityMismatch: return "IdentityMismatch";
        case ErrorCode::IdentityUnknown: return "IdentityUnknown";
        case ErrorCode::Cancelled: return "Cancelled";
        case ErrorCode::InternalError: return "InternalError";
    }
    return "InternalError";
}

inline std::string json_escape(const std::string& input) {
    std::string out;
    out.reserve(input.size() + 8);
    for (unsigned char ch : input) {
        switch (ch) {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\b': out += "\\b"; break;
            case '\f': out += "\\f"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if (ch < 0x20u) {
                    static constexpr char kHex[] = "0123456789abcdef";
                    out += "\\u00";
                    out.push_back(kHex[(ch >> 4) & 0x0fu]);
                    out.push_back(kHex[ch & 0x0fu]);
                } else {
                    out.push_back(static_cast<char>(ch));
                }
                break;
        }
    }
    return out;
}

inline std::string json_string(const std::string& value) {
    return "\"" + json_escape(value) + "\"";
}

inline std::string json_bool(bool value) {
    return value ? "true" : "false";
}

inline std::string json_float(float value) {
    if (!std::isfinite(value)) return "0.0";
    std::ostringstream oss;
    oss << std::fixed << std::setprecision(3) << value;
    return oss.str();
}

template <std::size_t N>
inline std::string json_int_array(const std::array<int, N>& values) {
    std::ostringstream oss;
    oss << '[';
    for (std::size_t i = 0; i < N; ++i) {
        if (i) oss << ',';
        oss << values[i];
    }
    oss << ']';
    return oss.str();
}

template <std::size_t N>
inline std::string json_u8_array(const std::array<std::uint8_t, N>& values) {
    std::ostringstream oss;
    oss << '[';
    for (std::size_t i = 0; i < N; ++i) {
        if (i) oss << ',';
        oss << static_cast<unsigned>(values[i]);
    }
    oss << ']';
    return oss.str();
}

template <std::size_t N>
inline std::string json_bool_array(const std::array<bool, N>& values) {
    std::ostringstream oss;
    oss << '[';
    for (std::size_t i = 0; i < N; ++i) {
        if (i) oss << ',';
        oss << json_bool(values[i]);
    }
    oss << ']';
    return oss.str();
}

template <std::size_t N>
inline std::string json_float_array(const std::array<float, N>& values) {
    std::ostringstream oss;
    oss << '[';
    for (std::size_t i = 0; i < N; ++i) {
        if (i) oss << ',';
        oss << json_float(values[i]);
    }
    oss << ']';
    return oss.str();
}

struct DiagnosticEvent {
    std::uint64_t timestamp_ns = 0;
    std::uint64_t log_id = 0;
    std::string event_type;
    ErrorDomain domain = ErrorDomain::None;
    ErrorCode code = ErrorCode::Ok;
    std::int64_t raw_code = 0;
    bool auto_stopped = false;
    std::string message;
    std::string recovery_hint;
};

class DiagnosticLog {
public:
    static constexpr std::size_t kCapacity = 256;

    std::uint64_t record(std::string event_type,
                         ErrorDomain domain,
                         ErrorCode code,
                         std::int64_t raw_code,
                         std::string message,
                         std::string recovery_hint = {},
                         bool auto_stopped = false) {
        const std::uint64_t id = next_log_id_.fetch_add(1u, std::memory_order_relaxed);
        DiagnosticEvent ev{};
        ev.timestamp_ns = steady_now_ns();
        ev.log_id = id;
        ev.event_type = std::move(event_type);
        ev.domain = domain;
        ev.code = code;
        ev.raw_code = raw_code;
        ev.auto_stopped = auto_stopped;
        ev.message = std::move(message);
        ev.recovery_hint = std::move(recovery_hint);

        std::lock_guard<std::mutex> lock(mutex_);
        ring_[head_] = std::move(ev);
        head_ = (head_ + 1u) % kCapacity;
        if (count_ < kCapacity) ++count_;
        return id;
    }

    std::vector<DiagnosticEvent> snapshot() const {
        std::lock_guard<std::mutex> lock(mutex_);
        std::vector<DiagnosticEvent> out;
        out.reserve(count_);
        const std::size_t start = count_ < kCapacity ? 0u : head_;
        for (std::size_t i = 0; i < count_; ++i) {
            out.push_back(ring_[(start + i) % kCapacity]);
        }
        return out;
    }

private:
    mutable std::mutex mutex_;
    std::array<DiagnosticEvent, kCapacity> ring_{};
    std::size_t head_ = 0;
    std::size_t count_ = 0;
    std::atomic<std::uint64_t> next_log_id_{1};
};

inline std::string build_support_bundle_json(const BuildInfo& build,
                                             BackendSupportStatus support_status,
                                             const DeviceInfo& device,
                                             LifecycleState lifecycle,
                                             const StateSnapshot& snap,
                                             const SdkError& last_error,
                                             const std::vector<DiagnosticEvent>& events) {
    std::ostringstream oss;
    oss << "{\n";
    oss << "  \"schema_version\": \"1.0\",\n";
    oss << "  \"generated_utc\": " << json_string(current_utc_iso8601()) << ",\n";
    oss << "  \"generated_monotonic_ns\": " << steady_now_ns() << ",\n";

    oss << "  \"build_info\": {\n";
    oss << "    \"sdk_version\": " << json_string(build.sdk_version) << ",\n";
    oss << "    \"git_commit\": " << json_string(build.git_commit) << ",\n";
    oss << "    \"git_dirty\": " << json_bool(build.git_dirty) << ",\n";
    oss << "    \"protocol_version\": " << json_string(build.protocol_version) << ",\n";
    oss << "    \"target_os\": " << json_string(build.target_os) << ",\n";
    oss << "    \"target_arch\": " << json_string(build.target_arch) << ",\n";
    oss << "    \"license\": " << json_string(build.license) << "\n";
    oss << "  },\n";

    oss << "  \"backend_support_status\": " << json_string(to_string(support_status)) << ",\n";

    oss << "  \"device_info\": {\n";
    oss << "    \"model\": " << json_string(device.model) << ",\n";
    oss << "    \"hand_type\": " << device.hand_type << ",\n";
    oss << "    \"hardware_hand_type\": " << device.hardware_hand_type << ",\n";
    oss << "    \"direction\": " << json_string(to_string(device.direction)) << ",\n";
    oss << "    \"serial_number\": " << json_string(device.serial_number) << ",\n";
    oss << "    \"node_id\": " << device.node_id << ",\n";
    oss << "    \"active_axes\": " << device.active_axes << ",\n";
    oss << "    \"total_dof\": " << device.total_dof << ",\n";
    oss << "    \"firmware_version\": " << json_string(device.firmware_version) << ",\n";
    oss << "    \"protocol_version\": " << json_string(device.protocol_version) << ",\n";
    oss << "    \"backend\": " << json_string(to_string(device.backend)) << ",\n";
    oss << "    \"transport_id\": " << json_string(device.transport_id) << ",\n";
    oss << "    \"identity_verified\": " << json_bool(device.identity_verified) << ",\n";
    oss << "    \"capabilities\": {\n";
    oss << "      \"control_mode_mask\": " << device.capabilities.control_mode_mask << ",\n";
    oss << "      \"verified_control_mode_mask\": " << device.capabilities.verified_control_mode_mask << ",\n";
    oss << "      \"supports_canfd\": " << json_bool(device.capabilities.supports_canfd) << ",\n";
    oss << "      \"supports_standard_can\": " << json_bool(device.capabilities.supports_standard_can) << ",\n";
    oss << "      \"supports_sdo_read\": " << json_bool(device.capabilities.supports_sdo_read) << ",\n";
    oss << "      \"supports_sdo_write\": " << json_bool(device.capabilities.supports_sdo_write) << ",\n";
    oss << "      \"supports_eeprom_save\": " << json_bool(device.capabilities.supports_eeprom_save) << ",\n";
    oss << "      \"supports_temperature\": " << json_bool(device.capabilities.supports_temperature) << ",\n";
    oss << "      \"supports_tactile\": " << json_bool(device.capabilities.supports_tactile) << ",\n";
    oss << "      \"supports_force_control\": " << json_bool(device.capabilities.supports_force_control) << ",\n";
    oss << "      \"supports_ota\": " << json_bool(device.capabilities.supports_ota) << "\n";
    oss << "    }\n";
    oss << "  },\n";

    oss << "  \"lifecycle_state\": " << json_string(to_string(lifecycle)) << ",\n";

    oss << "  \"state_snapshot\": {\n";
    oss << "    \"quality\": " << json_string(to_string(snap.quality)) << ",\n";
    oss << "    \"timestamp_ns\": " << snap.timestamp_ns << ",\n";
    oss << "    \"frame_seq\": " << snap.frame_seq << ",\n";
    oss << "    \"status_frame_seq\": " << snap.status_frame_seq << ",\n";
    oss << "    \"age_ms\": " << snap.age_ms << ",\n";
    oss << "    \"feedback_valid\": " << json_bool(snap.state.feedback_valid) << ",\n";
    oss << "    \"positions\": " << json_int_array(snap.state.positions) << ",\n";
    oss << "    \"angles\": " << json_float_array(snap.state.angles) << ",\n";
    oss << "    \"velocities\": " << json_int_array(snap.state.velocities) << ",\n";
    oss << "    \"currents\": " << json_int_array(snap.state.currents) << ",\n";
    oss << "    \"enabled\": " << json_bool_array(snap.state.enabled) << ",\n";
    oss << "    \"homed\": " << json_bool_array(snap.state.homed) << ",\n";
    oss << "    \"position_reached\": " << json_bool_array(snap.state.position_reached) << ",\n";
    oss << "    \"torque_reached\": " << json_bool_array(snap.state.torque_reached) << ",\n";
    oss << "    \"status_raw\": " << json_u8_array(snap.state.status_raw) << ",\n";
    oss << "    \"fault_codes\": " << json_int_array(snap.state.fault_codes) << ",\n";
    oss << "    \"stopped\": " << json_bool_array(snap.stopped) << ",\n";
    oss << "    \"emergency_stopped\": " << json_bool_array(snap.emergency_stopped) << ",\n";
    oss << "    \"temperatures_c\": " << json_float_array(snap.temperatures_c) << ",\n";
    oss << "    \"temperature_valid\": " << json_bool(snap.temperature_valid) << "\n";
    oss << "  },\n";

    oss << "  \"last_error\": {\n";
    oss << "    \"domain\": " << json_string(to_string(last_error.domain)) << ",\n";
    oss << "    \"code\": " << json_string(to_string(last_error.code)) << ",\n";
    oss << "    \"code_value\": " << static_cast<std::uint32_t>(last_error.code) << ",\n";
    oss << "    \"raw_code\": " << last_error.raw_code << ",\n";
    oss << "    \"log_id\": " << last_error.log_id << ",\n";
    oss << "    \"retryable\": " << json_bool(last_error.retryable) << ",\n";
    oss << "    \"auto_stopped\": " << json_bool(last_error.auto_stopped) << ",\n";
    oss << "    \"device_id\": " << json_string(last_error.device_id) << ",\n";
    oss << "    \"message\": " << json_string(last_error.message) << ",\n";
    oss << "    \"recovery_hint\": " << json_string(last_error.recovery_hint) << "\n";
    oss << "  },\n";

    oss << "  \"events\": [";
    if (!events.empty()) oss << '\n';
    for (std::size_t i = 0; i < events.size(); ++i) {
        const auto& ev = events[i];
        oss << "    {"
            << "\"timestamp_ns\":" << ev.timestamp_ns << ","
            << "\"log_id\":" << ev.log_id << ","
            << "\"event_type\":" << json_string(ev.event_type) << ","
            << "\"domain\":" << json_string(to_string(ev.domain)) << ","
            << "\"code\":" << json_string(to_string(ev.code)) << ","
            << "\"code_value\":" << static_cast<std::uint32_t>(ev.code) << ","
            << "\"raw_code\":" << ev.raw_code << ","
            << "\"auto_stopped\":" << json_bool(ev.auto_stopped) << ","
            << "\"message\":" << json_string(ev.message) << ","
            << "\"recovery_hint\":" << json_string(ev.recovery_hint)
            << "}";
        if (i + 1u < events.size()) oss << ',';
        oss << '\n';
    }
    if (!events.empty()) oss << "  ";
    oss << "]\n";
    oss << "}\n";
    return oss.str();
}

}  // namespace rphand::detail
