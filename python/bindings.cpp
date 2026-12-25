// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#include <rphand/hand.hpp>
#include <pybind11/pybind11.h>
#include <pybind11/stl.h>

#include <array>
#include <cmath>
#include <cstdint>
#include <limits>
#include <memory>
#include <string>

namespace py = pybind11;
namespace {
int integer(py::handle value) {
    if (!PyLong_Check(value.ptr()) || PyBool_Check(value.ptr()))
        throw py::type_error("expected an integer (bool and float are not accepted)");
    int overflow = 0;
    const long long result = PyLong_AsLongLongAndOverflow(value.ptr(), &overflow);
    if (PyErr_Occurred()) throw py::error_already_set();
    if (overflow || result < std::numeric_limits<int>::min() || result > std::numeric_limits<int>::max())
        throw py::value_error("integer is outside the C++ int representation range");
    return static_cast<int>(result);
}

std::uint32_t uinteger(py::handle value, std::uint64_t max_value) {
    if (!PyLong_Check(value.ptr()) || PyBool_Check(value.ptr()))
        throw py::type_error("expected an unsigned integer (bool and float are not accepted)");
    int overflow = 0;
    const long long result = PyLong_AsLongLongAndOverflow(value.ptr(), &overflow);
    if (PyErr_Occurred()) throw py::error_already_set();
    if (overflow || result < 0 || static_cast<std::uint64_t>(result) > max_value)
        throw py::value_error("integer is outside the allowed unsigned range");
    return static_cast<std::uint32_t>(result);
}

float number(py::handle value) {
    if (PyBool_Check(value.ptr()) || (!PyFloat_Check(value.ptr()) && !PyLong_Check(value.ptr())))
        throw py::type_error("expected a real number (bool is not accepted)");
    const double result = PyFloat_AsDouble(value.ptr());
    if (PyErr_Occurred()) throw py::error_already_set();
    return static_cast<float>(result);
}

bool strict_bool(py::handle value, const char* name) {
    if (!PyBool_Check(value.ptr()))
        throw py::type_error(std::string(name) + " must be bool");
    return value.cast<bool>();
}

int control_mode_arg(py::handle value) {
    if (py::isinstance<rphand::ControlMode>(value))
        return static_cast<int>(value.cast<rphand::ControlMode>());
    return integer(value);
}

std::string path_string(py::handle value, const char* name) {
    if (py::isinstance<py::str>(value)) return value.cast<std::string>();
    if (py::hasattr(value, "__fspath__")) {
        py::object fspath = value.attr("__fspath__")();
        if (py::isinstance<py::str>(fspath)) return fspath.cast<std::string>();
    }
    throw py::type_error(std::string(name) + " must be str or os.PathLike[str]");
}

std::array<int, 6> int_axes(py::handle values, const char* name) {
    if (!py::isinstance<py::list>(values) && !py::isinstance<py::tuple>(values))
        throw py::type_error(std::string(name) + " must be a list or tuple of six integers");
    const auto seq = values.cast<py::sequence>();
    if (seq.size() != 6)
        throw py::value_error(std::string(name) + " must contain exactly six integers");
    std::array<int, 6> out{};
    for (std::size_t i = 0; i < out.size(); ++i) out[i] = integer(seq[i]);
    return out;
}

std::array<float, 6> float_axes(py::handle values, const char* name) {
    if (!py::isinstance<py::list>(values) && !py::isinstance<py::tuple>(values))
        throw py::type_error(std::string(name) + " must be a list or tuple of six numbers");
    const auto seq = values.cast<py::sequence>();
    if (seq.size() != 6)
        throw py::value_error(std::string(name) + " must contain exactly six numbers");
    std::array<float, 6> out{};
    for (std::size_t i = 0; i < out.size(); ++i) out[i] = number(seq[i]);
    return out;
}

struct PythonHand {
    std::unique_ptr<rphand::Hand> hand = std::make_unique<rphand::Hand>();
    ~PythonHand() {
        // Joining native workers must not prevent other Python threads from progressing.
        if (PyGILState_Check()) {
            py::gil_scoped_release release;
            hand.reset();
        } else {
            hand.reset();
        }
    }
};

template <typename T>
py::tuple snapshot(const std::array<T, 6>& values) {
    py::tuple result(6);
    for (std::size_t i = 0; i < values.size(); ++i) result[i] = py::cast(values[i]);
    return result;
}
}

PYBIND11_MODULE(_core, m) {
    m.doc() = "rphand native bindings; positions use stroke units, not degrees.";

    py::enum_<rphand::Backend>(m, "Backend", "CAN transport backend selector.")
        .value("SocketCan", rphand::Backend::SocketCan)
        .value("GsUsbWinUsb", rphand::Backend::GsUsbWinUsb);
    py::enum_<rphand::BackendSupportStatus>(m, "BackendSupportStatus",
        "Platform and verification support tier for a CAN backend.")
        .value("OfficialBaseline", rphand::BackendSupportStatus::OfficialBaseline)
        .value("ExperimentalVerified", rphand::BackendSupportStatus::ExperimentalVerified)
        .value("PlannedUnverified", rphand::BackendSupportStatus::PlannedUnverified)
        .value("Unsupported", rphand::BackendSupportStatus::Unsupported);
    py::enum_<rphand::HandDirection>(m, "HandDirection", "Hand handedness.")
        .value("Unknown", rphand::HandDirection::Unknown)
        .value("Right", rphand::HandDirection::Right)
        .value("Left", rphand::HandDirection::Left);
    py::enum_<rphand::ControlMode>(m, "ControlMode", "Per-axis drive control mode.")
        .value("Position", rphand::ControlMode::Position)
        .value("Velocity", rphand::ControlMode::Velocity)
        .value("Torque", rphand::ControlMode::Torque)
        .value("PositionTorque", rphand::ControlMode::PositionTorque)
        .value("VelocityTorque", rphand::ControlMode::VelocityTorque)
        .value("Home", rphand::ControlMode::Home);
    py::enum_<rphand::LifecycleState>(m, "LifecycleState", "SDK connection and safety lifecycle state.")
        .value("Disconnected", rphand::LifecycleState::Disconnected)
        .value("Connecting", rphand::LifecycleState::Connecting)
        .value("ConnectedDisabled", rphand::LifecycleState::ConnectedDisabled)
        .value("EnabledIdle", rphand::LifecycleState::EnabledIdle)
        .value("Moving", rphand::LifecycleState::Moving)
        .value("Homing", rphand::LifecycleState::Homing)
        .value("Fault", rphand::LifecycleState::Fault)
        .value("Estop", rphand::LifecycleState::Estop)
        .value("LinkLost", rphand::LifecycleState::LinkLost)
        .value("Disconnecting", rphand::LifecycleState::Disconnecting);
    py::enum_<rphand::StateQuality>(m, "StateQuality", "Freshness and health quality of a StateSnapshot.")
        .value("Uninitialized", rphand::StateQuality::Uninitialized)
        .value("Ok", rphand::StateQuality::Ok)
        .value("Stale", rphand::StateQuality::Stale)
        .value("LinkLost", rphand::StateQuality::LinkLost)
        .value("Fault", rphand::StateQuality::Fault);
    py::enum_<rphand::CommandStatus>(m, "CommandStatus", "Terminal or intermediate status of a motion command.")
        .value("Rejected", rphand::CommandStatus::Rejected)
        .value("Accepted", rphand::CommandStatus::Accepted)
        .value("Acked", rphand::CommandStatus::Acked)
        .value("Running", rphand::CommandStatus::Running)
        .value("Reached", rphand::CommandStatus::Reached)
        .value("Stopped", rphand::CommandStatus::Stopped)
        .value("Cancelled", rphand::CommandStatus::Cancelled)
        .value("Timeout", rphand::CommandStatus::Timeout)
        .value("Fault", rphand::CommandStatus::Fault);
    py::enum_<rphand::ErrorDomain>(m, "ErrorDomain",
        "Structured SDK error domain. None_ maps to C++ ErrorDomain::None (None is a Python keyword).")
        .value("None_", rphand::ErrorDomain::None)
        .value("Argument", rphand::ErrorDomain::Argument)
        .value("State", rphand::ErrorDomain::State)
        .value("Transport", rphand::ErrorDomain::Transport)
        .value("Protocol", rphand::ErrorDomain::Protocol)
        .value("Timeout", rphand::ErrorDomain::Timeout)
        .value("DeviceFault", rphand::ErrorDomain::DeviceFault)
        .value("StaleFeedback", rphand::ErrorDomain::StaleFeedback)
        .value("Capability", rphand::ErrorDomain::Capability)
        .value("Identity", rphand::ErrorDomain::Identity)
        .value("Internal", rphand::ErrorDomain::Internal);
    py::enum_<rphand::ErrorCode>(m, "ErrorCode", "Structured SDK error code.")
        .value("Ok", rphand::ErrorCode::Ok)
        .value("InvalidArgument", rphand::ErrorCode::InvalidArgument)
        .value("InvalidAxis", rphand::ErrorCode::InvalidAxis)
        .value("OutOfRange", rphand::ErrorCode::OutOfRange)
        .value("InvalidOptions", rphand::ErrorCode::InvalidOptions)
        .value("NotConnected", rphand::ErrorCode::NotConnected)
        .value("AlreadyConnected", rphand::ErrorCode::AlreadyConnected)
        .value("Busy", rphand::ErrorCode::Busy)
        .value("WrongLifecycleState", rphand::ErrorCode::WrongLifecycleState)
        .value("EstopActive", rphand::ErrorCode::EstopActive)
        .value("DeviceAlreadyOwned", rphand::ErrorCode::DeviceAlreadyOwned)
        .value("TransportNotFound", rphand::ErrorCode::TransportNotFound)
        .value("TransportDown", rphand::ErrorCode::TransportDown)
        .value("TransportMtuMismatch", rphand::ErrorCode::TransportMtuMismatch)
        .value("TransportPermissionDenied", rphand::ErrorCode::TransportPermissionDenied)
        .value("TransportBusyOrLocked", rphand::ErrorCode::TransportBusyOrLocked)
        .value("TransportSendFailed", rphand::ErrorCode::TransportSendFailed)
        .value("TransportReceiveFailed", rphand::ErrorCode::TransportReceiveFailed)
        .value("TransportBusOff", rphand::ErrorCode::TransportBusOff)
        .value("TransportUnsupportedBackend", rphand::ErrorCode::TransportUnsupportedBackend)
        .value("ProtocolMalformedFrame", rphand::ErrorCode::ProtocolMalformedFrame)
        .value("ProtocolSdoAborted", rphand::ErrorCode::ProtocolSdoAborted)
        .value("ProtocolUnexpectedReply", rphand::ErrorCode::ProtocolUnexpectedReply)
        .value("TimeoutConnect", rphand::ErrorCode::TimeoutConnect)
        .value("TimeoutSdo", rphand::ErrorCode::TimeoutSdo)
        .value("TimeoutMotion", rphand::ErrorCode::TimeoutMotion)
        .value("TimeoutConfirm", rphand::ErrorCode::TimeoutConfirm)
        .value("TimeoutHome", rphand::ErrorCode::TimeoutHome)
        .value("DeviceFaultActive", rphand::ErrorCode::DeviceFaultActive)
        .value("DeviceNotHomed", rphand::ErrorCode::DeviceNotHomed)
        .value("FeedbackMissing", rphand::ErrorCode::FeedbackMissing)
        .value("FeedbackStale", rphand::ErrorCode::FeedbackStale)
        .value("CapabilityUnsupported", rphand::ErrorCode::CapabilityUnsupported)
        .value("ControlModeUnsupported", rphand::ErrorCode::ControlModeUnsupported)
        .value("IdentityMismatch", rphand::ErrorCode::IdentityMismatch)
        .value("IdentityUnknown", rphand::ErrorCode::IdentityUnknown)
        .value("Cancelled", rphand::ErrorCode::Cancelled)
        .value("InternalError", rphand::ErrorCode::InternalError);

    py::class_<rphand::SdkError>(m, "SdkError", "Structured SDK error record with recovery guidance.")
        .def_readonly("domain", &rphand::SdkError::domain)
        .def_readonly("code", &rphand::SdkError::code)
        .def_readonly("raw_code", &rphand::SdkError::raw_code)
        .def_readonly("log_id", &rphand::SdkError::log_id)
        .def_readonly("retryable", &rphand::SdkError::retryable)
        .def_readonly("auto_stopped", &rphand::SdkError::auto_stopped)
        .def_readonly("device_id", &rphand::SdkError::device_id)
        .def_readonly("message", &rphand::SdkError::message)
        .def_readonly("recovery_hint", &rphand::SdkError::recovery_hint)
        .def("ok", &rphand::SdkError::ok, "Return True when code == ErrorCode.Ok.");
    py::class_<rphand::Capabilities>(m, "Capabilities", "Hardware and protocol capability flags.")
        .def_readonly("control_mode_mask", &rphand::Capabilities::control_mode_mask)
        .def_readonly("verified_control_mode_mask", &rphand::Capabilities::verified_control_mode_mask)
        .def_readonly("supports_canfd", &rphand::Capabilities::supports_canfd)
        .def_readonly("supports_standard_can", &rphand::Capabilities::supports_standard_can)
        .def_readonly("supports_sdo_read", &rphand::Capabilities::supports_sdo_read)
        .def_readonly("supports_sdo_write", &rphand::Capabilities::supports_sdo_write)
        .def_readonly("supports_eeprom_save", &rphand::Capabilities::supports_eeprom_save)
        .def_readonly("supports_temperature", &rphand::Capabilities::supports_temperature)
        .def_readonly("supports_tactile", &rphand::Capabilities::supports_tactile)
        .def_readonly("supports_force_control", &rphand::Capabilities::supports_force_control)
        .def_readonly("supports_ota", &rphand::Capabilities::supports_ota)
        .def("supports_control_mode", [](const rphand::Capabilities& c, py::object mode) {
            return c.supports_control_mode(control_mode_arg(mode));
        }, py::arg("mode"), "Return True if protocol supports the given ControlMode or mode index (0..5).")
        .def("is_control_mode_verified", [](const rphand::Capabilities& c, py::object mode) {
            return c.is_control_mode_verified(control_mode_arg(mode));
        }, py::arg("mode"), "Return True if the given ControlMode or mode index (0..5) is verified.");
    py::class_<rphand::DeviceInfo>(m, "DeviceInfo", "Connected hand identity, versions, and capabilities.")
        .def_readonly("model", &rphand::DeviceInfo::model)
        .def_readonly("hand_type", &rphand::DeviceInfo::hand_type)
        .def_readonly("hardware_hand_type", &rphand::DeviceInfo::hardware_hand_type)
        .def_readonly("direction", &rphand::DeviceInfo::direction)
        .def_readonly("serial_number", &rphand::DeviceInfo::serial_number)
        .def_readonly("node_id", &rphand::DeviceInfo::node_id)
        .def_readonly("active_axes", &rphand::DeviceInfo::active_axes)
        .def_readonly("total_dof", &rphand::DeviceInfo::total_dof)
        .def_readonly("firmware_version", &rphand::DeviceInfo::firmware_version)
        .def_readonly("protocol_version", &rphand::DeviceInfo::protocol_version)
        .def_readonly("backend", &rphand::DeviceInfo::backend)
        .def_readonly("transport_id", &rphand::DeviceInfo::transport_id)
        .def_readonly("identity_verified", &rphand::DeviceInfo::identity_verified)
        .def_readonly("capabilities", &rphand::DeviceInfo::capabilities);
    py::class_<rphand::JointSpec>(m, "JointSpec", "Canonical SDK specification for one active hand axis.")
        .def_readonly("axis_id", &rphand::JointSpec::axis_id)
        .def_readonly("array_index", &rphand::JointSpec::array_index)
        .def_readonly("code", &rphand::JointSpec::code)
        .def_readonly("name_en", &rphand::JointSpec::name_en)
        .def_readonly("name_zh", &rphand::JointSpec::name_zh)
        .def_readonly("positive_direction", &rphand::JointSpec::positive_direction)
        .def_readonly("position_min", &rphand::JointSpec::position_min)
        .def_readonly("position_max", &rphand::JointSpec::position_max)
        .def_readonly("position_zero", &rphand::JointSpec::position_zero)
        .def_readonly("position_unit", &rphand::JointSpec::position_unit)
        .def_readonly("angle_min_deg", &rphand::JointSpec::angle_min_deg)
        .def_readonly("angle_max_deg", &rphand::JointSpec::angle_max_deg)
        .def_readonly("angle_zero_deg", &rphand::JointSpec::angle_zero_deg)
        .def_readonly("angle_unit", &rphand::JointSpec::angle_unit)
        .def_readonly("default_velocity", &rphand::JointSpec::default_velocity)
        .def_readonly("min_velocity", &rphand::JointSpec::min_velocity)
        .def_readonly("max_velocity", &rphand::JointSpec::max_velocity)
        .def_readonly("default_current_ma", &rphand::JointSpec::default_current_ma)
        .def_readonly("min_current_ma", &rphand::JointSpec::min_current_ma)
        .def_readonly("max_current_ma", &rphand::JointSpec::max_current_ma)
        .def_readonly("uses_quadratic_linkage", &rphand::JointSpec::uses_quadratic_linkage)
        .def_readonly("mechanical_dof_coupled", &rphand::JointSpec::mechanical_dof_coupled)
        .def_readonly("left_right_mapping", &rphand::JointSpec::left_right_mapping);
    py::class_<rphand::DofInfo>(m, "DofInfo")
        .def_readonly("total", &rphand::DofInfo::total)
        .def_readonly("active", &rphand::DofInfo::active);
    py::class_<rphand::AngleLimits>(m, "AngleLimits")
        .def_readonly("min_angle", &rphand::AngleLimits::min_angle)
        .def_readonly("max_angle", &rphand::AngleLimits::max_angle);
    py::class_<rphand::SdoValue>(m, "SdoValue")
        .def_readonly("ok", &rphand::SdoValue::ok)
        .def_readonly("value", &rphand::SdoValue::value)
        .def_readonly("abort_code", &rphand::SdoValue::abort_code);
    py::class_<rphand::BaudrateProfile>(m, "BaudrateProfile")
        .def(py::init<>())
        .def(py::init([](py::object bitrate, py::object data_bitrate,
                         py::object arb_sp, py::object data_sp) {
            rphand::BaudrateProfile p{};
            p.bitrate = integer(bitrate);
            p.data_bitrate = integer(data_bitrate);
            p.arb_sample_point = static_cast<double>(number(arb_sp));
            p.data_sample_point = static_cast<double>(number(data_sp));
            return p;
        }), py::arg("bitrate") = 1000000, py::arg("data_bitrate") = 5000000,
            py::arg("arb_sample_point") = 0.80, py::arg("data_sample_point") = 0.75)
        .def_property("bitrate",
            [](const rphand::BaudrateProfile& p) { return p.bitrate; },
            [](rphand::BaudrateProfile& p, py::object v) { p.bitrate = integer(v); })
        .def_property("data_bitrate",
            [](const rphand::BaudrateProfile& p) { return p.data_bitrate; },
            [](rphand::BaudrateProfile& p, py::object v) { p.data_bitrate = integer(v); })
        .def_property("arb_sample_point",
            [](const rphand::BaudrateProfile& p) { return p.arb_sample_point; },
            [](rphand::BaudrateProfile& p, py::object v) { p.arb_sample_point = static_cast<double>(number(v)); })
        .def_property("data_sample_point",
            [](const rphand::BaudrateProfile& p) { return p.data_sample_point; },
            [](rphand::BaudrateProfile& p, py::object v) { p.data_sample_point = static_cast<double>(number(v)); });
    auto options = py::class_<rphand::ConnectionOptions>(m, "ConnectionOptions",
        "Default: SocketCAN/can0, node 1, CAN FD 1 Mbps / 5 Mbps. "
        "Windows: select GsUsbWinUsb and set serial. Linux rates are configured by the OS.")
        .def(py::init<>())
        .def_readwrite("backend", &rphand::ConnectionOptions::backend)
        .def_readwrite("interface", &rphand::ConnectionOptions::interface)
        .def_readwrite("serial", &rphand::ConnectionOptions::serial)
        .def_readwrite("expected_direction", &rphand::ConnectionOptions::expected_direction);
    auto int_option = [&](const char* name, int rphand::ConnectionOptions::*field) {
        options.def_property(name,
            [field](const rphand::ConnectionOptions& o) { return o.*field; },
            [field](rphand::ConnectionOptions& o, py::object value) { o.*field = integer(value); });
    };
    int_option("node_id", &rphand::ConnectionOptions::node_id);
    int_option("channel", &rphand::ConnectionOptions::channel);
    int_option("bitrate", &rphand::ConnectionOptions::bitrate);
    int_option("data_bitrate", &rphand::ConnectionOptions::data_bitrate);
    int_option("feedback_divider", &rphand::ConnectionOptions::feedback_divider);
    int_option("expected_hand_type", &rphand::ConnectionOptions::expected_hand_type);
    options.def_property("arb_sample_point",
        [](const rphand::ConnectionOptions& o) { return o.arb_sample_point; },
        [](rphand::ConnectionOptions& o, py::object value) { o.arb_sample_point = static_cast<double>(number(value)); });
    options.def_property("data_sample_point",
        [](const rphand::ConnectionOptions& o) { return o.data_sample_point; },
        [](rphand::ConnectionOptions& o, py::object value) { o.data_sample_point = static_cast<double>(number(value)); });
    options.def_property("enforce_identity_check",
        [](const rphand::ConnectionOptions& o) { return o.enforce_identity_check; },
        [](rphand::ConnectionOptions& o, py::object value) {
            o.enforce_identity_check = strict_bool(value, "enforce_identity_check");
        });
    py::class_<rphand::HandState>(m, "HandState")
        .def_property_readonly("positions", [](const rphand::HandState& s) { return snapshot(s.positions); })
        .def_property_readonly("angles", [](const rphand::HandState& s) { return snapshot(s.angles); })
        .def_property_readonly("velocities", [](const rphand::HandState& s) { return snapshot(s.velocities); })
        .def_property_readonly("currents", [](const rphand::HandState& s) { return snapshot(s.currents); })
        .def_property_readonly("enabled", [](const rphand::HandState& s) { return snapshot(s.enabled); })
        .def_property_readonly("homed", [](const rphand::HandState& s) { return snapshot(s.homed); })
        .def_property_readonly("position_reached", [](const rphand::HandState& s) { return snapshot(s.position_reached); })
        .def_property_readonly("torque_reached", [](const rphand::HandState& s) { return snapshot(s.torque_reached); })
        .def_property_readonly("status_raw", [](const rphand::HandState& s) { return snapshot(s.status_raw); })
        .def_property_readonly("fault_codes", [](const rphand::HandState& s) { return snapshot(s.fault_codes); })
        .def_readonly("feedback_valid", &rphand::HandState::feedback_valid);
    py::class_<rphand::StateSnapshot>(m, "StateSnapshot",
        "Timestamped feedback snapshot with freshness age, StateQuality, and stop/estop flags.")
        .def_readonly("state", &rphand::StateSnapshot::state)
        .def_readonly("quality", &rphand::StateSnapshot::quality)
        .def_readonly("timestamp_ns", &rphand::StateSnapshot::timestamp_ns)
        .def_readonly("frame_seq", &rphand::StateSnapshot::frame_seq)
        .def_readonly("status_frame_seq", &rphand::StateSnapshot::status_frame_seq)
        .def_readonly("age_ms", &rphand::StateSnapshot::age_ms)
        .def_property_readonly("stopped", [](const rphand::StateSnapshot& s) { return snapshot(s.stopped); })
        .def_property_readonly("emergency_stopped",
            [](const rphand::StateSnapshot& s) { return snapshot(s.emergency_stopped); })
        .def_property_readonly("temperatures_c",
            [](const rphand::StateSnapshot& s) { return snapshot(s.temperatures_c); })
        .def_readonly("temperature_valid", &rphand::StateSnapshot::temperature_valid);
    py::class_<rphand::MotionOptions>(m, "MotionOptions",
        "Options for blocking move_*_and_wait and wait_reached calls.")
        .def(py::init<>())
        .def(py::init([](py::object timeout_ms, py::object position_tolerance,
                         py::object poll_interval_ms, py::object require_position_reached_bit) {
            rphand::MotionOptions mopts{};
            mopts.timeout_ms = integer(timeout_ms);
            mopts.position_tolerance = integer(position_tolerance);
            mopts.poll_interval_ms = integer(poll_interval_ms);
            mopts.require_position_reached_bit =
                strict_bool(require_position_reached_bit, "require_position_reached_bit");
            return mopts;
        }), py::arg("timeout_ms") = 5000, py::arg("position_tolerance") = 60,
            py::arg("poll_interval_ms") = 10, py::arg("require_position_reached_bit") = false)
        .def_property("timeout_ms",
            [](const rphand::MotionOptions& o) { return o.timeout_ms; },
            [](rphand::MotionOptions& o, py::object v) { o.timeout_ms = integer(v); })
        .def_property("position_tolerance",
            [](const rphand::MotionOptions& o) { return o.position_tolerance; },
            [](rphand::MotionOptions& o, py::object v) { o.position_tolerance = integer(v); })
        .def_property("poll_interval_ms",
            [](const rphand::MotionOptions& o) { return o.poll_interval_ms; },
            [](rphand::MotionOptions& o, py::object v) { o.poll_interval_ms = integer(v); })
        .def_property("require_position_reached_bit",
            [](const rphand::MotionOptions& o) { return o.require_position_reached_bit; },
            [](rphand::MotionOptions& o, py::object v) {
                o.require_position_reached_bit = strict_bool(v, "require_position_reached_bit");
            });
    py::class_<rphand::CommandResult>(m, "CommandResult",
        "Structured outcome of a move_*_and_wait or wait_reached call.")
        .def_readonly("request_id", &rphand::CommandResult::request_id)
        .def_readonly("sent_timestamp_ns", &rphand::CommandResult::sent_timestamp_ns)
        .def_readonly("completed_timestamp_ns", &rphand::CommandResult::completed_timestamp_ns)
        .def_readonly("elapsed_ms", &rphand::CommandResult::elapsed_ms)
        .def_readonly("status", &rphand::CommandResult::status)
        .def_readonly("accepted", &rphand::CommandResult::accepted)
        .def_readonly("acked", &rphand::CommandResult::acked)
        .def_readonly("reached", &rphand::CommandResult::reached)
        .def_readonly("max_position_error", &rphand::CommandResult::max_position_error)
        .def_readonly("error", &rphand::CommandResult::error)
        .def("ok", &rphand::CommandResult::ok,
            "Return True when status is Reached, Accepted, or Acked.");
    py::class_<rphand::AdapterInfo>(m, "AdapterInfo", "Discovered CAN-FD adapter descriptor.")
        .def_readonly("backend", &rphand::AdapterInfo::backend)
        .def_readonly("support_status", &rphand::AdapterInfo::support_status)
        .def_readonly("busy", &rphand::AdapterInfo::busy)
        .def_readonly("is_fd_ready", &rphand::AdapterInfo::is_fd_ready)
        .def_readonly("is_up", &rphand::AdapterInfo::is_up)
        .def_readonly("busy_error_code", &rphand::AdapterInfo::busy_error_code)
        .def_readonly("mtu", &rphand::AdapterInfo::mtu)
        .def_readonly("id", &rphand::AdapterInfo::id)
        .def_readonly("label", &rphand::AdapterInfo::label)
        .def_readonly("status_note", &rphand::AdapterInfo::status_note);
    py::class_<rphand::BuildInfo>(m, "BuildInfo", "Compiled SDK build metadata.")
        .def_readonly("sdk_version", &rphand::BuildInfo::sdk_version)
        .def_readonly("git_commit", &rphand::BuildInfo::git_commit)
        .def_readonly("git_dirty", &rphand::BuildInfo::git_dirty)
        .def_readonly("protocol_version", &rphand::BuildInfo::protocol_version)
        .def_readonly("target_os", &rphand::BuildInfo::target_os)
        .def_readonly("target_arch", &rphand::BuildInfo::target_arch)
        .def_readonly("license", &rphand::BuildInfo::license);
    py::class_<rphand::HandSample>(m, "HandSample")
        .def_readonly("timestamp_s", &rphand::HandSample::timestamp_s)
        .def_readonly("state", &rphand::HandSample::state);
    py::class_<rphand::ScannedNode>(m, "ScannedNode")
        .def_readonly("node_id", &rphand::ScannedNode::node_id)
        .def_readonly("hand_type", &rphand::ScannedNode::hand_type)
        .def_readonly("direction", &rphand::ScannedNode::direction)
        .def_readonly("firmware_version", &rphand::ScannedNode::firmware_version)
        .def_readonly("bitrate", &rphand::ScannedNode::bitrate)
        .def_readonly("data_bitrate", &rphand::ScannedNode::data_bitrate)
        .def_readonly("arb_sample_point", &rphand::ScannedNode::arb_sample_point)
        .def_readonly("data_sample_point", &rphand::ScannedNode::data_sample_point)
        .def_readonly("device_bitrate", &rphand::ScannedNode::device_bitrate)
        .def_readonly("device_data_bitrate", &rphand::ScannedNode::device_data_bitrate);

    auto hand = py::class_<PythonHand>(m, "Hand").def(py::init<>());
    hand.def("connect", [](PythonHand& self, py::object name, py::object node) {
        if (!py::isinstance<py::str>(name)) throw py::type_error("can_name must be str");
        const auto can = name.cast<std::string>();
        const int id = integer(node);
        py::gil_scoped_release release;
        return self.hand->connect(can, id);
    }, py::arg("can_name"), py::arg("node_id"));
    hand.def("connect", [](PythonHand& self, rphand::ConnectionOptions options) {
        py::gil_scoped_release release;
        return self.hand->connect(options);
    }, py::arg("options"));
    hand.def("connect_ota", [](PythonHand& self, rphand::ConnectionOptions options) {
        py::gil_scoped_release release;
        return self.hand->connect_ota(options);
    }, py::arg("options"),
       "Transport-only CAN-FD connection for Bootloader OTA/Recovery (skips App SDO & feedback wait).");
    hand.def("set_positions", [](PythonHand& self, py::object values) {
        const auto positions = int_axes(values, "values");
        py::gil_scoped_release release;
        return self.hand->set_positions(positions);
    }, py::arg("values"));
    hand.def("set_position", [](PythonHand& self, py::object axis, py::object value) {
        const int id = integer(axis), position = integer(value);
        py::gil_scoped_release release;
        return self.hand->set_position(id, position);
    }, py::arg("id"), py::arg("position"));
    hand.def("clear_faults", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->clear_faults(id);
    }, py::arg("id") = 0,
       "Send alarm clear commands (0: all axes, 1..6: one axis); does not confirm fault recovery.");
    hand.def("set_speed", [](PythonHand& self, py::object value) {
        const int speed = integer(value);
        py::gil_scoped_release release;
        return self.hand->set_speed(speed);
    }, py::arg("speed"));
    hand.def("set_current_limit", [](PythonHand& self, py::object value) {
        const int current = integer(value);
        py::gil_scoped_release release;
        return self.hand->set_current_limit(current);
    }, py::arg("current"));
    hand.def("set_torque_reached_mode", [](PythonHand& self, py::object value) {
        const bool stop = strict_bool(value, "stop_on_reached");
        py::gil_scoped_release release;
        return self.hand->set_torque_reached_mode(stop);
    }, py::arg("stop_on_reached"));
    hand.def("set_angles", [](PythonHand& self, py::object values) {
        const auto angles = float_axes(values, "values");
        py::gil_scoped_release release;
        return self.hand->set_angles(angles);
    }, py::arg("values"));
    hand.def("set_angle", [](PythonHand& self, py::object axis, py::object value) {
        const int id = integer(axis);
        const float angle = number(value);
        py::gil_scoped_release release;
        return self.hand->set_angle(id, angle);
    }, py::arg("id"), py::arg("angle"));
    hand.def("set_safe_current_enable", [](PythonHand& self, py::object value) {
        const bool enable = strict_bool(value, "enable");
        py::gil_scoped_release release;
        return self.hand->set_safe_current_enable(enable);
    }, py::arg("enable"));
    hand.def("get_safe_current_enable", [](PythonHand& s) {
        py::gil_scoped_release release;
        return s.hand->get_safe_current_enable();
    });
    hand.def("apply_motion_params", [](PythonHand& s) { return s.hand->apply_motion_params(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("get_hand_type", [](PythonHand& s) { return s.hand->get_hand_type(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("get_dof", [](PythonHand& s) { return s.hand->get_dof(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("get_firmware_version", [](PythonHand& s) { return s.hand->get_firmware_version(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("get_hand_direction", [](PythonHand& s) { return s.hand->get_hand_direction(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("get_serial_number", [](PythonHand& s) { return s.hand->get_serial_number(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("get_angle_limits", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->get_angle_limits(id);
    }, py::arg("id"));
    hand.def("get_control_mode", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->get_control_mode(id);
    }, py::arg("id"));
    hand.def("get_position_velocity", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->get_position_velocity(id);
    }, py::arg("id"));
    hand.def("get_max_current", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->get_max_current(id);
    }, py::arg("id"));
    hand.def("read_sdo", [](PythonHand& self, py::object idx, py::object sub, py::object timeout) {
        const auto index = static_cast<std::uint16_t>(uinteger(idx, 0xffffu));
        const auto subindex = static_cast<std::uint8_t>(uinteger(sub, 0xffu));
        const int timeout_ms = integer(timeout);
        py::gil_scoped_release release;
        return self.hand->read_sdo(index, subindex, timeout_ms);
    }, py::arg("index"), py::arg("subindex"), py::arg("timeout_ms") = 200);
    hand.def("write_sdo", [](PythonHand& self, py::object idx, py::object sub, py::object val,
                             py::object size, py::object timeout) {
        const auto index = static_cast<std::uint16_t>(uinteger(idx, 0xffffu));
        const auto subindex = static_cast<std::uint8_t>(uinteger(sub, 0xffu));
        const auto value = uinteger(val, 0xffffffffu);
        const int byte_size = integer(size);
        const int timeout_ms = integer(timeout);
        py::gil_scoped_release release;
        return self.hand->write_sdo(index, subindex, value, byte_size, timeout_ms);
    }, py::arg("index"), py::arg("subindex"), py::arg("value"),
       py::arg("byte_size") = 2, py::arg("timeout_ms") = 200);
    hand.def("save_sdo", [](PythonHand& s) { return s.hand->save_sdo(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("prepare_disconnect", [](PythonHand& s) { return s.hand->prepare_disconnect(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("disconnect", [](PythonHand& s) { s.hand->disconnect(); }, py::call_guard<py::gil_scoped_release>());
    hand.def("is_connected", [](PythonHand& s) { return s.hand->is_connected(); }, py::call_guard<py::gil_scoped_release>());
    hand.def("enable", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->enable(id);
    }, py::arg("id") = 0);
    hand.def("disable", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->disable(id);
    }, py::arg("id") = 0);
    hand.def("stop", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->stop(id);
    }, py::arg("id") = 0);
    hand.def("estop", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->estop(id);
    }, py::arg("id") = 0,
       "High-priority emergency stop (0: all axes, 1..6: one axis); requires clear_estop() to recover.");
    hand.def("clear_estop", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->clear_estop(id);
    }, py::arg("id") = 0,
       "Explicitly clear E-Stop state (0: all axes, 1..6: one axis).");
    hand.def("home", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->home(id);
    }, py::arg("id") = 0);
    hand.def("set_target_position", [](PythonHand& self, py::object axis, py::object value) {
        const int id = integer(axis), position = integer(value);
        py::gil_scoped_release release;
        return self.hand->set_target_position(id, position);
    }, py::arg("id"), py::arg("position"));
    hand.def("set_target_angle", [](PythonHand& self, py::object axis, py::object value) {
        const int id = integer(axis);
        const float angle = number(value);
        py::gil_scoped_release release;
        return self.hand->set_target_angle(id, angle);
    }, py::arg("id"), py::arg("angle"));
    hand.def("move_motors", [](PythonHand& self, py::object axis) {
        const int id = integer(axis);
        py::gil_scoped_release release;
        return self.hand->move_motors(id);
    }, py::arg("id") = 0);
    hand.def("move_positions_and_wait",
        [](PythonHand& self, py::object positions, const rphand::MotionOptions& options) {
            const auto targets = int_axes(positions, "positions");
            py::gil_scoped_release release;
            return self.hand->move_positions_and_wait(targets, options);
        }, py::arg("positions"), py::arg("options") = rphand::MotionOptions{},
           "Move all 6 axes to target stroke positions and wait until reached, stopped, cancelled, timed out, or faulted.");
    hand.def("move_position_and_wait",
        [](PythonHand& self, py::object axis, py::object position, const rphand::MotionOptions& options) {
            const int id = integer(axis);
            const int pos = integer(position);
            py::gil_scoped_release release;
            return self.hand->move_position_and_wait(id, pos, options);
        }, py::arg("id"), py::arg("position"), py::arg("options") = rphand::MotionOptions{},
           "Move a single axis (1..6) to target stroke position and wait for completion.");
    hand.def("move_angles_and_wait",
        [](PythonHand& self, py::object angles, const rphand::MotionOptions& options) {
            const auto targets = float_axes(angles, "angles");
            py::gil_scoped_release release;
            return self.hand->move_angles_and_wait(targets, options);
        }, py::arg("angles"), py::arg("options") = rphand::MotionOptions{},
           "Move all 6 axes to target angles (deg) and wait for completion.");
    hand.def("move_angle_and_wait",
        [](PythonHand& self, py::object axis, py::object angle, const rphand::MotionOptions& options) {
            const int id = integer(axis);
            const float ang = number(angle);
            py::gil_scoped_release release;
            return self.hand->move_angle_and_wait(id, ang, options);
        }, py::arg("id"), py::arg("angle"), py::arg("options") = rphand::MotionOptions{},
           "Move a single axis (1..6) to target angle (deg) and wait for completion.");
    hand.def("wait_reached",
        [](PythonHand& self, py::object target_positions, const rphand::MotionOptions& options) {
            const auto targets = int_axes(target_positions, "target_positions");
            py::gil_scoped_release release;
            return self.hand->wait_reached(targets, options);
        }, py::arg("target_positions"), py::arg("options") = rphand::MotionOptions{},
           "Wait until all 6 axes reach target_positions within options.position_tolerance.");
    hand.def("cancel_motion", [](PythonHand& s) { return s.hand->cancel_motion(); },
             py::call_guard<py::gil_scoped_release>(),
             "Cancel an in-flight blocking move_*_and_wait or wait_reached call.");
    hand.def("set_position_velocity", [](PythonHand& self, py::object axis, py::object value) {
        const int id = integer(axis), speed = integer(value);
        py::gil_scoped_release release;
        return self.hand->set_position_velocity(id, speed);
    }, py::arg("id"), py::arg("speed"));
    hand.def("set_max_current", [](PythonHand& self, py::object axis, py::object value) {
        const int id = integer(axis), current = integer(value);
        py::gil_scoped_release release;
        return self.hand->set_max_current(id, current);
    }, py::arg("id"), py::arg("current"));
    hand.def("set_control_mode", [](PythonHand& self, py::object axis, py::object value) {
        const int id = integer(axis);
        const int mode = control_mode_arg(value);
        py::gil_scoped_release release;
        return self.hand->set_control_mode(id, mode);
    }, py::arg("id"), py::arg("mode"));
    hand.def("get_can_node_id", [](PythonHand& s) { return s.hand->get_can_node_id(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("resend_config", [](PythonHand& s) { return s.hand->resend_config(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("set_monitor_paused", [](PythonHand& self, py::object value) {
        const bool paused = strict_bool(value, "paused");
        py::gil_scoped_release release;
        return self.hand->set_monitor_paused(paused);
    }, py::arg("paused"));
    hand.def("is_monitor_paused", [](PythonHand& s) { return s.hand->is_monitor_paused(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("is_receive_failed", [](PythonHand& s) { return s.hand->is_receive_failed(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("set_ota_send_data", [](PythonHand& self, py::bytes payload) {
        std::string raw = payload;
        std::vector<std::uint8_t> vec(raw.begin(), raw.end());
        py::gil_scoped_release release;
        return self.hand->set_ota_send_data(vec);
    }, py::arg("data"));
    hand.def("get_ota_recv_data", [](PythonHand& self, py::object timeout) -> py::object {
        const int timeout_ms = integer(timeout);
        std::optional<std::vector<std::uint8_t>> reply;
        {
            py::gil_scoped_release release;
            reply = self.hand->get_ota_recv_data(timeout_ms);
        }
        if (!reply) return py::none();
        return py::bytes(reinterpret_cast<const char*>(reply->data()), reply->size());
    }, py::arg("timeout_ms") = 500);
    hand.def("clear_ota_recv_queue", [](PythonHand& s) { s.hand->clear_ota_recv_queue(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("get_state", [](PythonHand& s) { return s.hand->get_state(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("get_state_snapshot", [](PythonHand& s) { return s.hand->get_state_snapshot(); },
             py::call_guard<py::gil_scoped_release>(),
             "Return a timestamped StateSnapshot with freshness age, StateQuality, and stop/estop flags.");
    hand.def("get_lifecycle_state", [](PythonHand& s) { return s.hand->get_lifecycle_state(); },
             py::call_guard<py::gil_scoped_release>(),
             "Return the current SDK LifecycleState.");
    hand.def("get_last_error", [](PythonHand& s) { return s.hand->get_last_error(); },
             py::call_guard<py::gil_scoped_release>(),
             "Return the most recent structured SdkError.");
    hand.def("get_device_info", [](PythonHand& s) { return s.hand->get_device_info(); },
             py::call_guard<py::gil_scoped_release>(),
             "Return cached DeviceInfo for the connected hand.");
    hand.def("get_capabilities", [](PythonHand& s) { return s.hand->get_capabilities(); },
             py::call_guard<py::gil_scoped_release>(),
             "Return hardware and protocol Capabilities.");
    hand.def("get_joint_specs", [](PythonHand& self) {
        std::array<rphand::JointSpec, 6> specs{};
        {
            py::gil_scoped_release release;
            specs = self.hand->get_joint_specs();
        }
        return snapshot(specs);
    }, "Return the 6-axis JointSpec tuple for the hand.");
    hand.def_static("dh116s_joint_specs", [](rphand::HandDirection direction) {
        std::array<rphand::JointSpec, 6> specs{};
        {
            py::gil_scoped_release release;
            specs = rphand::Hand::dh116s_joint_specs(direction);
        }
        return snapshot(specs);
    }, py::arg("direction") = rphand::HandDirection::Unknown,
       "Return the canonical 6-axis DH116S JointSpec tuple.");
    hand.def("export_support_bundle", [](PythonHand& self, py::object output_path) {
        const std::string path = path_string(output_path, "output_path");
        py::gil_scoped_release release;
        return self.hand->export_support_bundle(path);
    }, py::arg("output_path"),
       "Write a structured JSON diagnostic support bundle to output_path.");
    hand.def("build_support_bundle_json", [](PythonHand& s) { return s.hand->build_support_bundle_json(); },
             py::call_guard<py::gil_scoped_release>(),
             "Build and return the structured JSON diagnostic support bundle string.");
    hand.def_static("build_info", &rphand::Hand::build_info,
                    "Return compiled SDK BuildInfo metadata.");
    hand.def_static("backend_support_status", &rphand::Hand::backend_support_status,
                    py::arg("backend"),
                    "Return the support status tier for a given Backend.");
    hand.def_static("enumerate_adapters", &rphand::Hand::enumerate_adapters,
                    py::call_guard<py::gil_scoped_release>(),
                    "Discover available CAN-FD adapters on the host.");
    hand.def_static("default_scan_baudrates", &rphand::Hand::default_scan_baudrates);
    hand.def_static("scan_nodes", [](rphand::ConnectionOptions options, py::object start_id,
                                     py::object end_id, py::object timeout_ms) {
        const int s_id = integer(start_id);
        const int e_id = integer(end_id);
        const int t_ms = integer(timeout_ms);
        py::gil_scoped_release release;
        return rphand::Hand::scan_nodes(options, s_id, e_id, t_ms);
    }, py::arg("options"), py::arg("start_id") = 1, py::arg("end_id") = 16, py::arg("timeout_ms") = 60);
    hand.def_static("scan_bus", [](rphand::ConnectionOptions options, py::object start_id,
                                   py::object end_id, py::object timeout_ms,
                                   std::vector<rphand::BaudrateProfile> baudrates,
                                   py::object stop_on_first) {
        const int s_id = integer(start_id);
        const int e_id = integer(end_id);
        const int t_ms = integer(timeout_ms);
        const bool stop_first = strict_bool(stop_on_first, "stop_on_first_baudrate");
        py::gil_scoped_release release;
        return rphand::Hand::scan_bus(options, s_id, e_id, t_ms, baudrates, stop_first);
    }, py::arg("options"), py::arg("start_id") = 1, py::arg("end_id") = 16, py::arg("timeout_ms") = 60,
       py::arg("baudrates") = std::vector<rphand::BaudrateProfile>{},
       py::arg("stop_on_first_baudrate") = true);
    hand.def("drain_feedback_samples", [](PythonHand& s) { return s.hand->drain_feedback_samples(); },
             py::call_guard<py::gil_scoped_release>());
    hand.def("set_feedback_divider", [](PythonHand& self, py::object value) {
        const int div = integer(value);
        py::gil_scoped_release release;
        return self.hand->set_feedback_divider(div);
    }, py::arg("divider"));
    hand.def("get_feedback_divider", [](PythonHand& s) { return s.hand->get_feedback_divider(); },
             py::call_guard<py::gil_scoped_release>());
}
