// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 Duanle

#include <rphand/rphand_c.h>
#include <rphand/hand.hpp>

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <exception>
#include <string>
#include <type_traits>
#include <vector>

#ifndef RPHAND_SDK_VERSION
#  define RPHAND_SDK_VERSION "0.8.0"
#endif

// Exact C ABI layout verification (MUST match C# RpHand.Native byte-for-byte)
// Existing v1 structs (preserved 100% binary-compatible)
static_assert(std::is_standard_layout_v<RphandDofInfoC>);
static_assert(std::is_trivially_copyable_v<RphandDofInfoC>);
static_assert(sizeof(RphandDofInfoC) == 8, "RphandDofInfoC must be 8 bytes");

static_assert(std::is_standard_layout_v<RphandAngleLimitsC>);
static_assert(std::is_trivially_copyable_v<RphandAngleLimitsC>);
static_assert(sizeof(RphandAngleLimitsC) == 8, "RphandAngleLimitsC must be 8 bytes");

static_assert(std::is_standard_layout_v<RphandSdoValueC>);
static_assert(std::is_trivially_copyable_v<RphandSdoValueC>);
static_assert(sizeof(RphandSdoValueC) == 12, "RphandSdoValueC must be 12 bytes");
static_assert(offsetof(RphandSdoValueC, value) == 4);
static_assert(offsetof(RphandSdoValueC, abort_code) == 8);

static_assert(std::is_standard_layout_v<RphandBaudrateProfileC>);
static_assert(std::is_trivially_copyable_v<RphandBaudrateProfileC>);
static_assert(sizeof(RphandBaudrateProfileC) == 24, "RphandBaudrateProfileC must be 24 bytes");
static_assert(offsetof(RphandBaudrateProfileC, arb_sample_point) == 8);
static_assert(offsetof(RphandBaudrateProfileC, data_sample_point) == 16);

static_assert(std::is_standard_layout_v<RphandConnectionOptionsC>);
static_assert(std::is_trivially_copyable_v<RphandConnectionOptionsC>);
static_assert(sizeof(RphandConnectionOptionsC) == (sizeof(void*) == 8 ? 64 : 56),
              "RphandConnectionOptionsC size mismatch");

static_assert(std::is_standard_layout_v<RphandHandStateC>);
static_assert(std::is_trivially_copyable_v<RphandHandStateC>);
static_assert(sizeof(RphandHandStateC) == 152, "RphandHandStateC must be 152 bytes");
static_assert(offsetof(RphandHandStateC, enabled) == 96);
static_assert(offsetof(RphandHandStateC, feedback_valid) == 126);
static_assert(offsetof(RphandHandStateC, fault_codes) == 128);

static_assert(std::is_standard_layout_v<RphandHandSampleC>);
static_assert(std::is_trivially_copyable_v<RphandHandSampleC>);
static_assert(sizeof(RphandHandSampleC) == 160, "RphandHandSampleC must be 160 bytes");
static_assert(offsetof(RphandHandSampleC, state) == 8);

static_assert(std::is_standard_layout_v<RphandScannedNodeC>);
static_assert(std::is_trivially_copyable_v<RphandScannedNodeC>);
static_assert(sizeof(RphandScannedNodeC) == 112, "RphandScannedNodeC must be 112 bytes");
static_assert(offsetof(RphandScannedNodeC, arb_sample_point) == 32);
static_assert(offsetof(RphandScannedNodeC, firmware_version) == 48);

static_assert(std::is_standard_layout_v<RphandAdapterInfoC>);
static_assert(std::is_trivially_copyable_v<RphandAdapterInfoC>);
static_assert(sizeof(RphandAdapterInfoC) == 272, "RphandAdapterInfoC must be 272 bytes");
static_assert(offsetof(RphandAdapterInfoC, busy_error_code) == 8);
static_assert(offsetof(RphandAdapterInfoC, id) == 16);
static_assert(offsetof(RphandAdapterInfoC, label) == 144);

// Extended C ABI contract structs
static_assert(std::is_standard_layout_v<RphandSdkErrorC>);
static_assert(std::is_trivially_copyable_v<RphandSdkErrorC>);
static_assert(sizeof(RphandSdkErrorC) == 608, "RphandSdkErrorC must be 608 bytes");
static_assert(offsetof(RphandSdkErrorC, domain) == 0);
static_assert(offsetof(RphandSdkErrorC, code) == 4);
static_assert(offsetof(RphandSdkErrorC, raw_code) == 8);
static_assert(offsetof(RphandSdkErrorC, log_id) == 16);
static_assert(offsetof(RphandSdkErrorC, retryable) == 24);
static_assert(offsetof(RphandSdkErrorC, auto_stopped) == 25);
static_assert(offsetof(RphandSdkErrorC, device_id) == 32);
static_assert(offsetof(RphandSdkErrorC, message) == 96);
static_assert(offsetof(RphandSdkErrorC, recovery_hint) == 352);

static_assert(std::is_standard_layout_v<RphandCapabilitiesC>);
static_assert(std::is_trivially_copyable_v<RphandCapabilitiesC>);
static_assert(sizeof(RphandCapabilitiesC) == 24, "RphandCapabilitiesC must be 24 bytes");
static_assert(offsetof(RphandCapabilitiesC, control_mode_mask) == 0);
static_assert(offsetof(RphandCapabilitiesC, verified_control_mode_mask) == 4);
static_assert(offsetof(RphandCapabilitiesC, supports_canfd) == 8);
static_assert(offsetof(RphandCapabilitiesC, supports_ota) == 16);

static_assert(std::is_standard_layout_v<RphandDeviceInfoC>);
static_assert(std::is_trivially_copyable_v<RphandDeviceInfoC>);
static_assert(sizeof(RphandDeviceInfoC) == 344, "RphandDeviceInfoC must be 344 bytes");
static_assert(offsetof(RphandDeviceInfoC, hand_type) == 0);
static_assert(offsetof(RphandDeviceInfoC, identity_verified) == 28);
static_assert(offsetof(RphandDeviceInfoC, model) == 32);
static_assert(offsetof(RphandDeviceInfoC, serial_number) == 64);
static_assert(offsetof(RphandDeviceInfoC, firmware_version) == 128);
static_assert(offsetof(RphandDeviceInfoC, protocol_version) == 160);
static_assert(offsetof(RphandDeviceInfoC, transport_id) == 192);
static_assert(offsetof(RphandDeviceInfoC, capabilities) == 320);

static_assert(std::is_standard_layout_v<RphandJointSpecC>);
static_assert(std::is_trivially_copyable_v<RphandJointSpecC>);
static_assert(sizeof(RphandJointSpecC) == 384, "RphandJointSpecC must be 384 bytes");
static_assert(offsetof(RphandJointSpecC, axis_id) == 0);
static_assert(offsetof(RphandJointSpecC, uses_quadratic_linkage) == 60);
static_assert(offsetof(RphandJointSpecC, code) == 64);
static_assert(offsetof(RphandJointSpecC, name_en) == 80);
static_assert(offsetof(RphandJointSpecC, name_zh) == 128);
static_assert(offsetof(RphandJointSpecC, positive_direction) == 176);
static_assert(offsetof(RphandJointSpecC, position_unit) == 240);
static_assert(offsetof(RphandJointSpecC, angle_unit) == 272);
static_assert(offsetof(RphandJointSpecC, left_right_mapping) == 288);

static_assert(std::is_standard_layout_v<RphandStateSnapshotC>);
static_assert(std::is_trivially_copyable_v<RphandStateSnapshotC>);
static_assert(sizeof(RphandStateSnapshotC) == 224, "RphandStateSnapshotC must be 224 bytes");
static_assert(offsetof(RphandStateSnapshotC, state) == 0);
static_assert(offsetof(RphandStateSnapshotC, timestamp_ns) == 152);
static_assert(offsetof(RphandStateSnapshotC, frame_seq) == 160);
static_assert(offsetof(RphandStateSnapshotC, status_frame_seq) == 168);
static_assert(offsetof(RphandStateSnapshotC, age_ms) == 176);
static_assert(offsetof(RphandStateSnapshotC, quality) == 180);
static_assert(offsetof(RphandStateSnapshotC, stopped) == 184);
static_assert(offsetof(RphandStateSnapshotC, emergency_stopped) == 190);
static_assert(offsetof(RphandStateSnapshotC, temperature_valid) == 196);
static_assert(offsetof(RphandStateSnapshotC, temperatures_c) == 200);

static_assert(std::is_standard_layout_v<RphandMotionOptionsC>);
static_assert(std::is_trivially_copyable_v<RphandMotionOptionsC>);
static_assert(sizeof(RphandMotionOptionsC) == 16, "RphandMotionOptionsC must be 16 bytes");
static_assert(offsetof(RphandMotionOptionsC, timeout_ms) == 0);
static_assert(offsetof(RphandMotionOptionsC, position_tolerance) == 4);
static_assert(offsetof(RphandMotionOptionsC, poll_interval_ms) == 8);
static_assert(offsetof(RphandMotionOptionsC, require_position_reached) == 12);

static_assert(std::is_standard_layout_v<RphandCommandResultC>);
static_assert(std::is_trivially_copyable_v<RphandCommandResultC>);
static_assert(sizeof(RphandCommandResultC) == 648, "RphandCommandResultC must be 648 bytes");
static_assert(offsetof(RphandCommandResultC, request_id) == 0);
static_assert(offsetof(RphandCommandResultC, sent_timestamp_ns) == 8);
static_assert(offsetof(RphandCommandResultC, completed_timestamp_ns) == 16);
static_assert(offsetof(RphandCommandResultC, elapsed_ms) == 24);
static_assert(offsetof(RphandCommandResultC, status) == 28);
static_assert(offsetof(RphandCommandResultC, max_position_error) == 32);
static_assert(offsetof(RphandCommandResultC, accepted) == 36);
static_assert(offsetof(RphandCommandResultC, acked) == 37);
static_assert(offsetof(RphandCommandResultC, reached) == 38);
static_assert(offsetof(RphandCommandResultC, error) == 40);

static_assert(std::is_standard_layout_v<RphandConnectFilterC>);
static_assert(std::is_trivially_copyable_v<RphandConnectFilterC>);
static_assert(sizeof(RphandConnectFilterC) == 12, "RphandConnectFilterC must be 12 bytes");
static_assert(offsetof(RphandConnectFilterC, expected_hand_type) == 0);
static_assert(offsetof(RphandConnectFilterC, expected_direction) == 4);
static_assert(offsetof(RphandConnectFilterC, enforce_identity_check) == 8);

static_assert(std::is_standard_layout_v<RphandBuildInfoC>);
static_assert(std::is_trivially_copyable_v<RphandBuildInfoC>);
static_assert(sizeof(RphandBuildInfoC) == 212, "RphandBuildInfoC must be 212 bytes");
static_assert(offsetof(RphandBuildInfoC, git_dirty) == 0);
static_assert(offsetof(RphandBuildInfoC, sdk_version) == 4);
static_assert(offsetof(RphandBuildInfoC, git_commit) == 36);
static_assert(offsetof(RphandBuildInfoC, protocol_version) == 84);
static_assert(offsetof(RphandBuildInfoC, target_os) == 116);
static_assert(offsetof(RphandBuildInfoC, target_arch) == 148);
static_assert(offsetof(RphandBuildInfoC, license) == 180);

struct rphand_hand_s {
    rphand::Hand hand;
};

namespace {

thread_local std::string g_last_error;
thread_local RphandSdkErrorC g_last_sdk_error{};
thread_local bool g_last_sdk_error_from_c_api = false;
thread_local const rphand_hand_t* g_last_sdk_error_handle = nullptr;

void copy_fixed_cstr(char* dst, std::size_t dst_cap, const char* src) {
    if (!dst || dst_cap == 0) return;
    if (!src) {
        dst[0] = '\0';
        return;
    }
    const std::size_t src_len = std::strlen(src);
    const std::size_t n = std::min(src_len, dst_cap - 1);
    if (n > 0) std::memcpy(dst, src, n);
    dst[n] = '\0';
}

void copy_fixed_str(char* dst, std::size_t dst_cap, const std::string& src) {
    if (!dst || dst_cap == 0) return;
    const std::size_t n = std::min(src.size(), dst_cap - 1);
    if (n > 0) std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

void to_c_sdk_error(const rphand::SdkError& src, RphandSdkErrorC& dst) {
    std::memset(&dst, 0, sizeof(dst));
    dst.domain = static_cast<uint32_t>(src.domain);
    dst.code = static_cast<uint32_t>(src.code);
    dst.raw_code = static_cast<int64_t>(src.raw_code);
    dst.log_id = static_cast<uint64_t>(src.log_id);
    dst.retryable = src.retryable ? 1u : 0u;
    dst.auto_stopped = src.auto_stopped ? 1u : 0u;
    copy_fixed_str(dst.device_id, sizeof(dst.device_id), src.device_id);
    copy_fixed_str(dst.message, sizeof(dst.message), src.message);
    copy_fixed_str(dst.recovery_hint, sizeof(dst.recovery_hint), src.recovery_hint);
}

void clear_last_error() {
    g_last_error.clear();
    std::memset(&g_last_sdk_error, 0, sizeof(g_last_sdk_error));
    g_last_sdk_error_from_c_api = false;
    g_last_sdk_error_handle = nullptr;
}

void set_c_api_error(uint32_t domain, uint32_t code, const char* msg,
                     const char* hint = nullptr,
                     const rphand_hand_t* handle = nullptr) {
    const char* safe_msg = msg ? msg : "";
    std::memset(&g_last_sdk_error, 0, sizeof(g_last_sdk_error));
    g_last_sdk_error.domain = domain;
    g_last_sdk_error.code = code;
    copy_fixed_cstr(g_last_sdk_error.message, sizeof(g_last_sdk_error.message), safe_msg);
    if (hint && hint[0] != '\0') {
        copy_fixed_cstr(g_last_sdk_error.recovery_hint, sizeof(g_last_sdk_error.recovery_hint), hint);
    }
    g_last_sdk_error_from_c_api = true;
    g_last_sdk_error_handle = handle;
    try {
        g_last_error = safe_msg;
    } catch (...) {
    }
}

void set_arg_error(const char* msg,
                   const rphand_hand_t* handle = nullptr,
                   uint32_t code = RPHAND_ERR_INVALID_ARGUMENT) {
    set_c_api_error(RPHAND_ERR_DOMAIN_ARGUMENT, code, msg,
                    "Verify handle and argument pointers/ranges.", handle);
}

void set_exception_error(const char* msg, const rphand_hand_t* handle = nullptr) {
    set_c_api_error(RPHAND_ERR_DOMAIN_INTERNAL, RPHAND_ERR_INTERNAL_ERROR, msg,
                    "Inspect diagnostic logs or retry with valid inputs.", handle);
}

void set_hand_error(const rphand_hand_t* h, const char* fallback_msg) {
    const char* fb = fallback_msg ? fallback_msg : "operation failed";
    if (!h) {
        set_arg_error("null hand handle", nullptr);
        return;
    }
    const rphand::SdkError err = h->hand.get_last_error();
    to_c_sdk_error(err, g_last_sdk_error);
    if (g_last_sdk_error.message[0] == '\0') {
        copy_fixed_cstr(g_last_sdk_error.message, sizeof(g_last_sdk_error.message), fb);
    }
    if (g_last_sdk_error.code == RPHAND_ERR_OK) {
        g_last_sdk_error.domain = RPHAND_ERR_DOMAIN_INTERNAL;
        g_last_sdk_error.code = RPHAND_ERR_INTERNAL_ERROR;
    }
    g_last_sdk_error_from_c_api = false;
    g_last_sdk_error_handle = h;
    try {
        g_last_error = !err.message.empty() ? err.message : std::string(fb);
    } catch (...) {
    }
}

void set_command_result_error(const rphand_hand_t* h,
                              const rphand::CommandResult& res,
                              const char* fallback_msg) {
    if (res.ok() && res.error.ok()) {
        return;
    }
    if (!res.error.ok() || !res.error.message.empty()) {
        const char* fb = fallback_msg ? fallback_msg : "motion command failed";
        to_c_sdk_error(res.error, g_last_sdk_error);
        if (g_last_sdk_error.message[0] == '\0') {
            copy_fixed_cstr(g_last_sdk_error.message, sizeof(g_last_sdk_error.message), fb);
        }
        g_last_sdk_error_from_c_api = false;
        g_last_sdk_error_handle = h;
        try {
            g_last_error = !res.error.message.empty() ? res.error.message : std::string(fb);
        } catch (...) {
        }
    } else {
        set_hand_error(h, fallback_msg);
    }
}

void fill_rejected_result(RphandCommandResultC* out_res) {
    if (!out_res) return;
    std::memset(out_res, 0, sizeof(*out_res));
    out_res->status = RPHAND_CMD_STATUS_REJECTED;
    out_res->error = g_last_sdk_error;
}

int32_t copy_out_str(const std::string& src, char* buf, int32_t cap,
                     const rphand_hand_t* handle = nullptr) {
    if (cap < 0) {
        set_arg_error("negative buffer capacity", handle);
        return -1;
    }
    if (!buf) {
        if (cap == 0) return static_cast<int32_t>(src.size());
        set_arg_error("null output buffer", handle);
        return -1;
    }
    if (cap == 0) {
        return static_cast<int32_t>(src.size());
    }
    const std::size_t n = std::min(src.size(), static_cast<std::size_t>(cap - 1));
    if (n > 0) std::memcpy(buf, src.data(), n);
    buf[n] = '\0';
    return static_cast<int32_t>(n);
}

bool to_cpp_options(const RphandConnectionOptionsC* opts,
                    rphand::ConnectionOptions& out,
                    const rphand_hand_t* handle = nullptr) {
    if (!opts) {
        set_arg_error("null connection options", handle, RPHAND_ERR_INVALID_OPTIONS);
        return false;
    }
    if (opts->backend == RPHAND_BACKEND_SOCKETCAN) {
        out.backend = rphand::Backend::SocketCan;
    } else if (opts->backend == RPHAND_BACKEND_GSUSB_WINUSB) {
        out.backend = rphand::Backend::GsUsbWinUsb;
    } else {
        set_arg_error("invalid backend value", handle, RPHAND_ERR_INVALID_OPTIONS);
        return false;
    }
    out.interface = opts->iface ? std::string(opts->iface) : std::string();
    out.serial = opts->serial ? std::string(opts->serial) : std::string();
    out.channel = opts->channel;
    out.node_id = opts->node_id;
    out.bitrate = opts->bitrate;
    out.data_bitrate = opts->data_bitrate;
    out.arb_sample_point = (opts->arb_sample_point == 0.0) ? 0.80 : opts->arb_sample_point;
    out.data_sample_point = (opts->data_sample_point == 0.0) ? 0.75 : opts->data_sample_point;
    out.feedback_divider = (opts->feedback_divider == 0) ? 20 : opts->feedback_divider;
    return true;
}

bool to_cpp_motion_options(const RphandMotionOptionsC* opts,
                           rphand::MotionOptions& out,
                           const rphand_hand_t* handle = nullptr) {
    out = rphand::MotionOptions{};
    if (!opts) {
        return true;
    }
    if (opts->timeout_ms < 0 || opts->position_tolerance < 0 || opts->poll_interval_ms < 0) {
        set_arg_error("negative field in RphandMotionOptionsC", handle, RPHAND_ERR_INVALID_OPTIONS);
        return false;
    }
    if (opts->timeout_ms > 0) {
        out.timeout_ms = opts->timeout_ms;
    }
    if (opts->position_tolerance > 0) {
        out.position_tolerance = opts->position_tolerance;
    }
    if (opts->poll_interval_ms > 0) {
        out.poll_interval_ms = opts->poll_interval_ms;
    }
    out.require_position_reached_bit = (opts->require_position_reached != 0u);
    return true;
}

void to_c_state(const rphand::HandState& src, RphandHandStateC& dst) {
    std::memset(&dst, 0, sizeof(dst));
    for (std::size_t i = 0; i < 6; ++i) {
        dst.positions[i] = static_cast<int32_t>(src.positions[i]);
        dst.angles[i] = src.angles[i];
        dst.velocities[i] = static_cast<int32_t>(src.velocities[i]);
        dst.currents[i] = static_cast<int32_t>(src.currents[i]);
        dst.enabled[i] = src.enabled[i] ? 1u : 0u;
        dst.homed[i] = src.homed[i] ? 1u : 0u;
        dst.position_reached[i] = src.position_reached[i] ? 1u : 0u;
        dst.torque_reached[i] = src.torque_reached[i] ? 1u : 0u;
        dst.status_raw[i] = src.status_raw[i];
        dst.fault_codes[i] = static_cast<int32_t>(src.fault_codes[i]);
    }
    dst.feedback_valid = src.feedback_valid ? 1u : 0u;
    dst._pad[0] = 0u;
}

void to_c_scanned_node(const rphand::ScannedNode& src, RphandScannedNodeC& dst) {
    std::memset(&dst, 0, sizeof(dst));
    dst.node_id = static_cast<int32_t>(src.node_id);
    dst.hand_type = static_cast<int32_t>(src.hand_type);
    dst.direction = static_cast<int32_t>(src.direction);
    dst.bitrate = static_cast<int32_t>(src.bitrate);
    dst.data_bitrate = static_cast<int32_t>(src.data_bitrate);
    dst.device_bitrate = static_cast<int32_t>(src.device_bitrate);
    dst.device_data_bitrate = static_cast<int32_t>(src.device_data_bitrate);
    dst._pad = 0;
    dst.arb_sample_point = src.arb_sample_point;
    dst.data_sample_point = src.data_sample_point;
    copy_fixed_str(dst.firmware_version, sizeof(dst.firmware_version), src.firmware_version);
}

void to_c_adapter_info(const rphand::AdapterInfo& src, RphandAdapterInfoC& dst) {
    std::memset(&dst, 0, sizeof(dst));
    dst.backend = static_cast<int32_t>(src.backend);
    dst.busy = src.busy ? 1u : 0u;
    dst.is_fd_ready = src.is_fd_ready ? 1u : 0u;
    dst.is_up = src.is_up ? 1u : 0u;
    dst._pad = 0u;
    dst.busy_error_code = static_cast<int32_t>(src.busy_error_code);
    dst._pad2 = 0;
    copy_fixed_str(dst.id, sizeof(dst.id), src.id);
    copy_fixed_str(dst.label, sizeof(dst.label), src.label);
}

void to_c_capabilities(const rphand::Capabilities& src, RphandCapabilitiesC& dst) {
    std::memset(&dst, 0, sizeof(dst));
    dst.control_mode_mask = src.control_mode_mask;
    dst.verified_control_mode_mask = src.verified_control_mode_mask;
    dst.supports_canfd = src.supports_canfd ? 1u : 0u;
    dst.supports_standard_can = src.supports_standard_can ? 1u : 0u;
    dst.supports_sdo_read = src.supports_sdo_read ? 1u : 0u;
    dst.supports_sdo_write = src.supports_sdo_write ? 1u : 0u;
    dst.supports_eeprom_save = src.supports_eeprom_save ? 1u : 0u;
    dst.supports_temperature = src.supports_temperature ? 1u : 0u;
    dst.supports_tactile = src.supports_tactile ? 1u : 0u;
    dst.supports_force_control = src.supports_force_control ? 1u : 0u;
    dst.supports_ota = src.supports_ota ? 1u : 0u;
}

void to_c_device_info(const rphand::DeviceInfo& src, RphandDeviceInfoC& dst) {
    std::memset(&dst, 0, sizeof(dst));
    dst.hand_type = static_cast<int32_t>(src.hand_type);
    dst.hardware_hand_type = static_cast<int32_t>(src.hardware_hand_type);
    dst.direction = static_cast<int32_t>(src.direction);
    dst.node_id = static_cast<int32_t>(src.node_id);
    dst.active_axes = static_cast<int32_t>(src.active_axes);
    dst.total_dof = static_cast<int32_t>(src.total_dof);
    dst.backend = static_cast<int32_t>(src.backend);
    dst.identity_verified = src.identity_verified ? 1u : 0u;
    copy_fixed_str(dst.model, sizeof(dst.model), src.model);
    copy_fixed_str(dst.serial_number, sizeof(dst.serial_number), src.serial_number);
    copy_fixed_str(dst.firmware_version, sizeof(dst.firmware_version), src.firmware_version);
    copy_fixed_str(dst.protocol_version, sizeof(dst.protocol_version), src.protocol_version);
    copy_fixed_str(dst.transport_id, sizeof(dst.transport_id), src.transport_id);
    to_c_capabilities(src.capabilities, dst.capabilities);
}

void to_c_joint_spec(const rphand::JointSpec& src, RphandJointSpecC& dst) {
    std::memset(&dst, 0, sizeof(dst));
    dst.axis_id = static_cast<int32_t>(src.axis_id);
    dst.array_index = static_cast<int32_t>(src.array_index);
    dst.position_min = static_cast<int32_t>(src.position_min);
    dst.position_max = static_cast<int32_t>(src.position_max);
    dst.position_zero = static_cast<int32_t>(src.position_zero);
    dst.angle_min_deg = src.angle_min_deg;
    dst.angle_max_deg = src.angle_max_deg;
    dst.angle_zero_deg = src.angle_zero_deg;
    dst.default_velocity = static_cast<int32_t>(src.default_velocity);
    dst.min_velocity = static_cast<int32_t>(src.min_velocity);
    dst.max_velocity = static_cast<int32_t>(src.max_velocity);
    dst.default_current_ma = static_cast<int32_t>(src.default_current_ma);
    dst.min_current_ma = static_cast<int32_t>(src.min_current_ma);
    dst.max_current_ma = static_cast<int32_t>(src.max_current_ma);
    dst.mechanical_dof_coupled = static_cast<int32_t>(src.mechanical_dof_coupled);
    dst.uses_quadratic_linkage = src.uses_quadratic_linkage ? 1u : 0u;
    copy_fixed_str(dst.code, sizeof(dst.code), src.code);
    copy_fixed_str(dst.name_en, sizeof(dst.name_en), src.name_en);
    copy_fixed_str(dst.name_zh, sizeof(dst.name_zh), src.name_zh);
    copy_fixed_str(dst.positive_direction, sizeof(dst.positive_direction), src.positive_direction);
    copy_fixed_str(dst.position_unit, sizeof(dst.position_unit), src.position_unit);
    copy_fixed_str(dst.angle_unit, sizeof(dst.angle_unit), src.angle_unit);
    copy_fixed_str(dst.left_right_mapping, sizeof(dst.left_right_mapping), src.left_right_mapping);
}

void to_c_state_snapshot(const rphand::StateSnapshot& src, RphandStateSnapshotC& dst) {
    std::memset(&dst, 0, sizeof(dst));
    to_c_state(src.state, dst.state);
    dst.timestamp_ns = src.timestamp_ns;
    dst.frame_seq = src.frame_seq;
    dst.status_frame_seq = src.status_frame_seq;
    dst.age_ms = src.age_ms;
    dst.quality = static_cast<uint32_t>(src.quality);
    for (std::size_t i = 0; i < 6; ++i) {
        dst.stopped[i] = src.stopped[i] ? 1u : 0u;
        dst.emergency_stopped[i] = src.emergency_stopped[i] ? 1u : 0u;
        dst.temperatures_c[i] = src.temperatures_c[i];
    }
    dst.temperature_valid = src.temperature_valid ? 1u : 0u;
}

void to_c_command_result(const rphand::CommandResult& src, RphandCommandResultC& dst) {
    std::memset(&dst, 0, sizeof(dst));
    dst.request_id = src.request_id;
    dst.sent_timestamp_ns = src.sent_timestamp_ns;
    dst.completed_timestamp_ns = src.completed_timestamp_ns;
    dst.elapsed_ms = src.elapsed_ms;
    dst.status = static_cast<uint32_t>(src.status);
    dst.max_position_error = static_cast<int32_t>(src.max_position_error);
    dst.accepted = src.accepted ? 1u : 0u;
    dst.acked = src.acked ? 1u : 0u;
    dst.reached = src.reached ? 1u : 0u;
    dst._pad = 0u;
    to_c_sdk_error(src.error, dst.error);
}

void to_c_build_info(const rphand::BuildInfo& src, RphandBuildInfoC& dst) {
    std::memset(&dst, 0, sizeof(dst));
    dst.git_dirty = src.git_dirty ? 1u : 0u;
    copy_fixed_str(dst.sdk_version, sizeof(dst.sdk_version), src.sdk_version);
    copy_fixed_str(dst.git_commit, sizeof(dst.git_commit), src.git_commit);
    copy_fixed_str(dst.protocol_version, sizeof(dst.protocol_version), src.protocol_version);
    copy_fixed_str(dst.target_os, sizeof(dst.target_os), src.target_os);
    copy_fixed_str(dst.target_arch, sizeof(dst.target_arch), src.target_arch);
    copy_fixed_str(dst.license, sizeof(dst.license), src.license);
}

}  // namespace

extern "C" {

RPHAND_C_API uint32_t rphand_c_abi_version(void) {
    return RPHAND_C_ABI_VERSION;
}

RPHAND_C_API int32_t rphand_sdk_version(char* buf, int32_t cap) {
    try {
        clear_last_error();
        return copy_out_str(RPHAND_SDK_VERSION, buf, cap);
    } catch (const std::exception& e) {
        set_exception_error(e.what());
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_sdk_version");
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_last_error(char* buf, int32_t cap) {
    try {
        return copy_out_str(g_last_error, buf, cap);
    } catch (...) {
        return -1;
    }
}

RPHAND_C_API rphand_hand_t* rphand_create(void) {
    try {
        clear_last_error();
        return new rphand_hand_s{};
    } catch (const std::exception& e) {
        set_exception_error(e.what());
        return nullptr;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_create");
        return nullptr;
    }
}

RPHAND_C_API void rphand_destroy(rphand_hand_t* h) {
    try {
        if (g_last_sdk_error_handle == h) {
            g_last_sdk_error_handle = nullptr;
        }
        delete h;
    } catch (const std::exception& e) {
        set_exception_error(e.what());
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_destroy");
    }
}

RPHAND_C_API int32_t rphand_connect(rphand_hand_t* h, const RphandConnectionOptionsC* opts) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        rphand::ConnectionOptions cpp_opts{};
        if (!to_cpp_options(opts, cpp_opts, h)) return -1;
        const bool ok = h->hand.connect(cpp_opts);
        if (!ok) set_hand_error(h, "connect failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_connect", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_connect_ota(rphand_hand_t* h, const RphandConnectionOptionsC* opts) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        rphand::ConnectionOptions cpp_opts{};
        if (!to_cpp_options(opts, cpp_opts, h)) return -1;
        const bool ok = h->hand.connect_ota(cpp_opts);
        if (!ok) set_hand_error(h, "connect_ota failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_connect_ota", h);
        return -1;
    }
}

RPHAND_C_API void rphand_disconnect(rphand_hand_t* h) {
    try {
        clear_last_error();
        if (!h) return;
        h->hand.disconnect();
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_disconnect", h);
    }
}

RPHAND_C_API void rphand_prepare_disconnect(rphand_hand_t* h) {
    try {
        clear_last_error();
        if (!h) return;
        (void)h->hand.prepare_disconnect();
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_prepare_disconnect", h);
    }
}

RPHAND_C_API int32_t rphand_is_connected(const rphand_hand_t* h) {
    try {
        if (!h) {
            set_arg_error("null hand handle");
            return 0;
        }
        return h->hand.is_connected() ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return 0;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_is_connected", h);
        return 0;
    }
}

RPHAND_C_API int32_t rphand_enable(rphand_hand_t* h, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.enable(axis);
        if (!ok) set_hand_error(h, "enable failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_enable", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_disable(rphand_hand_t* h, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.disable(axis);
        if (!ok) set_hand_error(h, "disable failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_disable", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_stop(rphand_hand_t* h, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.stop(axis);
        if (!ok) set_hand_error(h, "stop failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_stop", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_home(rphand_hand_t* h, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.home(axis);
        if (!ok) set_hand_error(h, "home failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_home", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_clear_faults(rphand_hand_t* h, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.clear_faults(axis);
        if (!ok) set_hand_error(h, "clear_faults failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_clear_faults", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_control_mode(rphand_hand_t* h, int32_t mode, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_control_mode(axis, mode);
        if (!ok) set_hand_error(h, "set_control_mode failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_control_mode", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_control_mode(const rphand_hand_t* h, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const auto mode = h->hand.get_control_mode(axis);
        if (!mode.has_value()) return -1;
        return static_cast<int32_t>(*mode);
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_control_mode", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_positions(rphand_hand_t* h, const int32_t pos[6]) {
    try {
        clear_last_error();
        if (!h || !pos) {
            set_arg_error("null hand handle or positions array", h);
            return -1;
        }
        std::array<int, 6> arr{};
        for (std::size_t i = 0; i < 6; ++i) arr[i] = static_cast<int>(pos[i]);
        const bool ok = h->hand.set_positions(arr);
        if (!ok) set_hand_error(h, "set_positions failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_positions", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_position(rphand_hand_t* h, int32_t axis, int32_t pos) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_position(axis, pos);
        if (!ok) set_hand_error(h, "set_position failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_position", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_angles(rphand_hand_t* h, const float ang[6]) {
    try {
        clear_last_error();
        if (!h || !ang) {
            set_arg_error("null hand handle or angles array", h);
            return -1;
        }
        std::array<float, 6> arr{};
        for (std::size_t i = 0; i < 6; ++i) arr[i] = ang[i];
        const bool ok = h->hand.set_angles(arr);
        if (!ok) set_hand_error(h, "set_angles failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_angles", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_angle(rphand_hand_t* h, int32_t axis, float ang) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_angle(axis, ang);
        if (!ok) set_hand_error(h, "set_angle failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_angle", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_target_position(rphand_hand_t* h, int32_t axis, int32_t pos) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_target_position(axis, pos);
        if (!ok) set_hand_error(h, "set_target_position failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_target_position", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_target_angle(rphand_hand_t* h, int32_t axis, float ang) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_target_angle(axis, ang);
        if (!ok) set_hand_error(h, "set_target_angle failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_target_angle", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_move_motors(rphand_hand_t* h, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.move_motors(axis);
        if (!ok) set_hand_error(h, "move_motors failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_move_motors", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_speed(rphand_hand_t* h, int32_t speed) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_speed(speed);
        if (!ok) set_hand_error(h, "set_speed failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_speed", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_current_limit(rphand_hand_t* h, int32_t current_ma) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_current_limit(current_ma);
        if (!ok) set_hand_error(h, "set_current_limit failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_current_limit", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_position_velocity(rphand_hand_t* h, int32_t axis, int32_t vel) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_position_velocity(axis, vel);
        if (!ok) set_hand_error(h, "set_position_velocity failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_position_velocity", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_max_current(rphand_hand_t* h, int32_t axis, int32_t cur) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_max_current(axis, cur);
        if (!ok) set_hand_error(h, "set_max_current failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_max_current", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_apply_motion_params(rphand_hand_t* h, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        if (axis < 0 || axis > 6) {
            set_arg_error("invalid axis (expected 0..6)", h, RPHAND_ERR_INVALID_AXIS);
            return 0;
        }
        const bool ok = h->hand.apply_motion_params();
        if (!ok) set_hand_error(h, "apply_motion_params failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_apply_motion_params", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_resend_config(rphand_hand_t* h) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.resend_config();
        if (!ok) set_hand_error(h, "resend_config failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_resend_config", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_state(const rphand_hand_t* h, RphandHandStateC* out_state) {
    try {
        clear_last_error();
        if (!h || !out_state) {
            set_arg_error("null hand handle or out_state", h);
            return -1;
        }
        const auto st = h->hand.get_state();
        to_c_state(st, *out_state);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_state", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_drain_feedback_samples(rphand_hand_t* h, RphandHandSampleC* out_buf, int32_t max_count) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        if (max_count < 0 || (max_count > 0 && !out_buf)) {
            set_arg_error("invalid output buffer or max_count", h);
            return -1;
        }
        const auto samples = h->hand.drain_feedback_samples();
        if (max_count == 0) return 0;
        const std::size_t n = std::min(samples.size(), static_cast<std::size_t>(max_count));
        for (std::size_t i = 0; i < n; ++i) {
            out_buf[i].timestamp_s = samples[i].timestamp_s;
            to_c_state(samples[i].state, out_buf[i].state);
        }
        return static_cast<int32_t>(n);
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_drain_feedback_samples", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_feedback_divider(rphand_hand_t* h, int32_t divider) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_feedback_divider(divider);
        if (!ok) set_hand_error(h, "set_feedback_divider failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_feedback_divider", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_feedback_divider(const rphand_hand_t* h) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        return static_cast<int32_t>(h->hand.get_feedback_divider());
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_feedback_divider", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_hand_type(const rphand_hand_t* h, int32_t* out) {
    try {
        clear_last_error();
        if (!h || !out) {
            set_arg_error("null hand handle or output pointer", h);
            return -1;
        }
        const auto v = h->hand.get_hand_type();
        if (!v.has_value()) return 0;
        *out = static_cast<int32_t>(*v);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_hand_type", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_dof(const rphand_hand_t* h, RphandDofInfoC* out) {
    try {
        clear_last_error();
        if (!h || !out) {
            set_arg_error("null hand handle or output pointer", h);
            return -1;
        }
        const auto v = h->hand.get_dof();
        if (!v.has_value()) return 0;
        out->total = static_cast<int32_t>(v->total);
        out->active = static_cast<int32_t>(v->active);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_dof", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_hand_direction(rphand_hand_t* h, int32_t* out) {
    try {
        clear_last_error();
        if (!h || !out) {
            set_arg_error("null hand handle or output pointer", h);
            return -1;
        }
        const auto dir = h->hand.get_hand_direction();
        *out = static_cast<int32_t>(dir);
        return (dir != rphand::HandDirection::Unknown) ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_hand_direction", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_firmware_version(rphand_hand_t* h, char* buf, int32_t cap) {
    try {
        clear_last_error();
        if (!h || !buf || cap <= 0) {
            set_arg_error("null hand handle or invalid output buffer", h);
            return -1;
        }
        const auto v = h->hand.get_firmware_version();
        if (!v.has_value()) {
            buf[0] = '\0';
            return 0;
        }
        copy_fixed_str(buf, static_cast<std::size_t>(cap), *v);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_firmware_version", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_serial_number(rphand_hand_t* h, char* buf, int32_t cap) {
    try {
        clear_last_error();
        if (!h || !buf || cap <= 0) {
            set_arg_error("null hand handle or invalid output buffer", h);
            return -1;
        }
        const auto v = h->hand.get_serial_number();
        if (!v.has_value()) {
            buf[0] = '\0';
            return 0;
        }
        copy_fixed_str(buf, static_cast<std::size_t>(cap), *v);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_serial_number", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_can_node_id(rphand_hand_t* h, int32_t* out) {
    try {
        clear_last_error();
        if (!h || !out) {
            set_arg_error("null hand handle or output pointer", h);
            return -1;
        }
        const auto v = h->hand.get_can_node_id();
        if (!v.has_value()) return 0;
        *out = static_cast<int32_t>(*v);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_can_node_id", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_angle_limits(const rphand_hand_t* h, int32_t axis, RphandAngleLimitsC* out) {
    try {
        clear_last_error();
        if (!h || !out) {
            set_arg_error("null hand handle or output pointer", h);
            return -1;
        }
        const auto v = h->hand.get_angle_limits(axis);
        if (!v.has_value()) return 0;
        out->min_angle = v->min_angle;
        out->max_angle = v->max_angle;
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_angle_limits", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_position_velocity(const rphand_hand_t* h, int32_t axis, int32_t* out) {
    try {
        clear_last_error();
        if (!h || !out) {
            set_arg_error("null hand handle or output pointer", h);
            return -1;
        }
        const auto v = h->hand.get_position_velocity(axis);
        if (!v.has_value()) return 0;
        *out = static_cast<int32_t>(*v);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_position_velocity", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_max_current(const rphand_hand_t* h, int32_t axis, int32_t* out) {
    try {
        clear_last_error();
        if (!h || !out) {
            set_arg_error("null hand handle or output pointer", h);
            return -1;
        }
        const auto v = h->hand.get_max_current(axis);
        if (!v.has_value()) return 0;
        *out = static_cast<int32_t>(*v);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_max_current", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_safe_current_enable(rphand_hand_t* h, uint8_t* out) {
    try {
        clear_last_error();
        if (!h || !out) {
            set_arg_error("null hand handle or output pointer", h);
            return -1;
        }
        const auto v = h->hand.get_safe_current_enable();
        if (!v.has_value()) return 0;
        *out = *v ? 1u : 0u;
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_safe_current_enable", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_safe_current_enable(rphand_hand_t* h, uint8_t enabled) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_safe_current_enable(enabled != 0u);
        if (!ok) set_hand_error(h, "set_safe_current_enable failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_safe_current_enable", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_read_sdo(rphand_hand_t* h, uint16_t index, uint8_t sub, int32_t timeout_ms, RphandSdoValueC* out) {
    try {
        clear_last_error();
        if (!h || !out) {
            set_arg_error("null hand handle or output pointer", h);
            return -1;
        }
        const auto res = h->hand.read_sdo(index, sub, timeout_ms);
        std::memset(out, 0, sizeof(*out));
        out->ok = res.ok ? 1u : 0u;
        out->value = res.value;
        out->abort_code = res.abort_code;
        if (!res.ok) set_hand_error(h, "read_sdo failed");
        return res.ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_read_sdo", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_write_sdo(rphand_hand_t* h, uint16_t index, uint8_t sub, uint32_t val, int32_t byte_size, int32_t timeout_ms, RphandSdoValueC* out) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const auto res = h->hand.write_sdo(index, sub, val, byte_size, timeout_ms);
        if (out) {
            std::memset(out, 0, sizeof(*out));
            out->ok = res.ok ? 1u : 0u;
            out->value = res.value;
            out->abort_code = res.abort_code;
        }
        if (!res.ok) set_hand_error(h, "write_sdo failed");
        return res.ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_write_sdo", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_save_sdo(rphand_hand_t* h) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.save_sdo();
        if (!ok) set_hand_error(h, "save_sdo failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_save_sdo", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_set_monitor_paused(rphand_hand_t* h, uint8_t paused) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.set_monitor_paused(paused != 0u);
        if (!ok) set_hand_error(h, "set_monitor_paused failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_monitor_paused", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_is_monitor_paused(const rphand_hand_t* h) {
    try {
        if (!h) {
            set_arg_error("null hand handle");
            return 0;
        }
        return h->hand.is_monitor_paused() ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return 0;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_is_monitor_paused", h);
        return 0;
    }
}

RPHAND_C_API int32_t rphand_set_ota_send_data(rphand_hand_t* h, const uint8_t* data, int32_t len) {
    try {
        clear_last_error();
        if (!h || !data || len <= 0) {
            set_arg_error("invalid hand handle, data pointer, or length", h);
            return -1;
        }
        std::vector<std::uint8_t> payload(data, data + static_cast<std::size_t>(len));
        const bool ok = h->hand.set_ota_send_data(payload);
        if (!ok) set_hand_error(h, "set_ota_send_data failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_set_ota_send_data", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_ota_recv_data(rphand_hand_t* h, uint8_t* out_buf, int32_t cap, int32_t timeout_ms) {
    try {
        clear_last_error();
        if (!h || !out_buf || cap <= 0 || timeout_ms < 0) {
            set_arg_error("invalid arguments to rphand_get_ota_recv_data", h);
            return -1;
        }
        const auto frame = h->hand.get_ota_recv_data(timeout_ms);
        if (!frame.has_value()) return 0;
        const std::size_t n = std::min(frame->size(), static_cast<std::size_t>(cap));
        if (n > 0) std::memcpy(out_buf, frame->data(), n);
        return static_cast<int32_t>(n);
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_ota_recv_data", h);
        return -1;
    }
}

RPHAND_C_API void rphand_clear_ota_recv_queue(rphand_hand_t* h) {
    try {
        clear_last_error();
        if (!h) return;
        h->hand.clear_ota_recv_queue();
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_clear_ota_recv_queue", h);
    }
}

RPHAND_C_API int32_t rphand_default_scan_baudrates(RphandBaudrateProfileC* out_buf, int32_t cap) {
    try {
        clear_last_error();
        if (cap < 0 || (cap > 0 && !out_buf)) {
            set_arg_error("invalid output buffer or capacity");
            return -1;
        }
        const auto profiles = rphand::Hand::default_scan_baudrates();
        if (cap == 0) return static_cast<int32_t>(profiles.size());
        const std::size_t n = std::min(profiles.size(), static_cast<std::size_t>(cap));
        for (std::size_t i = 0; i < n; ++i) {
            out_buf[i].bitrate = static_cast<int32_t>(profiles[i].bitrate);
            out_buf[i].data_bitrate = static_cast<int32_t>(profiles[i].data_bitrate);
            out_buf[i].arb_sample_point = profiles[i].arb_sample_point;
            out_buf[i].data_sample_point = profiles[i].data_sample_point;
        }
        return static_cast<int32_t>(n);
    } catch (const std::exception& e) {
        set_exception_error(e.what());
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_default_scan_baudrates");
        return -1;
    }
}

RPHAND_C_API int32_t rphand_scan_nodes(const RphandConnectionOptionsC* opts, int32_t id_min, int32_t id_max, int32_t timeout_ms, RphandScannedNodeC* out_buf, int32_t cap) {
    try {
        clear_last_error();
        if (cap < 0 || (cap > 0 && !out_buf)) {
            set_arg_error("invalid output buffer or capacity");
            return -1;
        }
        rphand::ConnectionOptions cpp_opts{};
        if (!to_cpp_options(opts, cpp_opts)) return -1;
        const auto found = rphand::Hand::scan_nodes(cpp_opts, id_min, id_max, timeout_ms);
        if (cap == 0) return static_cast<int32_t>(found.size());
        const std::size_t n = std::min(found.size(), static_cast<std::size_t>(cap));
        for (std::size_t i = 0; i < n; ++i) {
            to_c_scanned_node(found[i], out_buf[i]);
        }
        return static_cast<int32_t>(n);
    } catch (const std::exception& e) {
        set_exception_error(e.what());
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_scan_nodes");
        return -1;
    }
}

RPHAND_C_API int32_t rphand_scan_bus(const RphandConnectionOptionsC* opts, const RphandBaudrateProfileC* profiles, int32_t profile_count, int32_t id_min, int32_t id_max, int32_t timeout_ms, RphandScannedNodeC* out_buf, int32_t cap) {
    try {
        clear_last_error();
        if (profile_count < 0 || (profile_count > 0 && !profiles)) {
            set_arg_error("invalid baudrate profiles array");
            return -1;
        }
        if (cap < 0 || (cap > 0 && !out_buf)) {
            set_arg_error("invalid output buffer or capacity");
            return -1;
        }
        rphand::ConnectionOptions cpp_opts{};
        if (!to_cpp_options(opts, cpp_opts)) return -1;
        std::vector<rphand::BaudrateProfile> cpp_profiles;
        cpp_profiles.reserve(static_cast<std::size_t>(profile_count));
        for (int32_t i = 0; i < profile_count; ++i) {
            rphand::BaudrateProfile p{};
            p.bitrate = profiles[i].bitrate;
            p.data_bitrate = profiles[i].data_bitrate;
            p.arb_sample_point = profiles[i].arb_sample_point;
            p.data_sample_point = profiles[i].data_sample_point;
            cpp_profiles.push_back(p);
        }
        const auto found = rphand::Hand::scan_bus(cpp_opts, id_min, id_max, timeout_ms, cpp_profiles, true);
        if (cap == 0) return static_cast<int32_t>(found.size());
        const std::size_t n = std::min(found.size(), static_cast<std::size_t>(cap));
        for (std::size_t i = 0; i < n; ++i) {
            to_c_scanned_node(found[i], out_buf[i]);
        }
        return static_cast<int32_t>(n);
    } catch (const std::exception& e) {
        set_exception_error(e.what());
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_scan_bus");
        return -1;
    }
}

RPHAND_C_API int32_t rphand_enumerate_adapters(RphandAdapterInfoC* out_buf, int32_t cap) {
    try {
        clear_last_error();
        if (cap < 0 || (cap > 0 && !out_buf)) {
            set_arg_error("invalid output buffer or capacity");
            return -1;
        }
        const auto adapters = rphand::Hand::enumerate_adapters();
        if (cap == 0) return static_cast<int32_t>(adapters.size());
        const std::size_t n = std::min(adapters.size(), static_cast<std::size_t>(cap));
        for (std::size_t i = 0; i < n; ++i) {
            to_c_adapter_info(adapters[i], out_buf[i]);
        }
        return static_cast<int32_t>(n);
    } catch (const std::exception& e) {
        set_exception_error(e.what());
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_enumerate_adapters");
        return -1;
    }
}

RPHAND_C_API int32_t rphand_backend_support_status(int32_t backend) {
    try {
        clear_last_error();
        if (backend == RPHAND_BACKEND_SOCKETCAN) {
            return static_cast<int32_t>(
                rphand::Hand::backend_support_status(rphand::Backend::SocketCan));
        }
        if (backend == RPHAND_BACKEND_GSUSB_WINUSB) {
            return static_cast<int32_t>(
                rphand::Hand::backend_support_status(rphand::Backend::GsUsbWinUsb));
        }
        set_arg_error("invalid backend value");
        return RPHAND_BACKEND_SUPPORT_UNSUPPORTED;
    } catch (const std::exception& e) {
        set_exception_error(e.what());
        return RPHAND_BACKEND_SUPPORT_UNSUPPORTED;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_backend_support_status");
        return RPHAND_BACKEND_SUPPORT_UNSUPPORTED;
    }
}

/* Extended C ABI APIs */

RPHAND_C_API int32_t rphand_sdk_build_info(RphandBuildInfoC* out_info) {
    try {
        clear_last_error();
        if (!out_info) {
            set_arg_error("null out_info pointer");
            return -1;
        }
        const auto info = rphand::Hand::build_info();
        to_c_build_info(info, *out_info);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what());
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_sdk_build_info");
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_last_sdk_error(const rphand_hand_t* h, RphandSdkErrorC* out_err) {
    try {
        if (!out_err) {
            set_arg_error("null out_err pointer", h);
            return -1;
        }
        if (!h) {
            *out_err = g_last_sdk_error;
            return 1;
        }
        if (g_last_sdk_error_from_c_api &&
            (g_last_sdk_error_handle == h || g_last_sdk_error_handle == nullptr)) {
            *out_err = g_last_sdk_error;
            return 1;
        }
        const auto err = h->hand.get_last_error();
        if (!err.ok()) {
            to_c_sdk_error(err, *out_err);
        } else if (g_last_sdk_error_handle == h && g_last_sdk_error.code != RPHAND_ERR_OK) {
            *out_err = g_last_sdk_error;
        } else {
            to_c_sdk_error(err, *out_err);
        }
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_last_sdk_error", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_connect_checked(rphand_hand_t* h,
                                            const RphandConnectionOptionsC* opts,
                                            const RphandConnectFilterC* filter) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        rphand::ConnectionOptions cpp_opts{};
        if (!to_cpp_options(opts, cpp_opts, h)) return -1;
        if (filter) {
            if (filter->expected_direction != RPHAND_DIR_UNKNOWN &&
                filter->expected_direction != RPHAND_DIR_RIGHT &&
                filter->expected_direction != RPHAND_DIR_LEFT) {
                set_arg_error("invalid expected_direction in RphandConnectFilterC",
                              h, RPHAND_ERR_INVALID_OPTIONS);
                return -1;
            }
            cpp_opts.expected_hand_type = filter->expected_hand_type;
            cpp_opts.expected_direction = static_cast<rphand::HandDirection>(filter->expected_direction);
            cpp_opts.enforce_identity_check = (filter->enforce_identity_check != 0u);
        }
        const bool ok = h->hand.connect(cpp_opts);
        if (!ok) set_hand_error(h, "connect_checked failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_connect_checked", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_lifecycle_state(const rphand_hand_t* h) {
    try {
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        return static_cast<int32_t>(h->hand.get_lifecycle_state());
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_lifecycle_state", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_is_receive_failed(const rphand_hand_t* h) {
    try {
        if (!h) {
            set_arg_error("null hand handle");
            return 0;
        }
        return h->hand.is_receive_failed() ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return 0;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_is_receive_failed", h);
        return 0;
    }
}

RPHAND_C_API int32_t rphand_estop(rphand_hand_t* h, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.estop(axis);
        if (!ok) set_hand_error(h, "estop failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_estop", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_clear_estop(rphand_hand_t* h, int32_t axis) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.clear_estop(axis);
        if (!ok) set_hand_error(h, "clear_estop failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_clear_estop", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_device_info(const rphand_hand_t* h, RphandDeviceInfoC* out_info) {
    try {
        clear_last_error();
        if (!h || !out_info) {
            set_arg_error("null hand handle or out_info", h);
            return -1;
        }
        const auto info = h->hand.get_device_info();
        to_c_device_info(info, *out_info);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_device_info", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_capabilities(const rphand_hand_t* h, RphandCapabilitiesC* out_caps) {
    try {
        clear_last_error();
        if (!h || !out_caps) {
            set_arg_error("null hand handle or out_caps", h);
            return -1;
        }
        const auto caps = h->hand.get_capabilities();
        to_c_capabilities(caps, *out_caps);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_capabilities", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_joint_specs(const rphand_hand_t* h, RphandJointSpecC out_specs[6]) {
    try {
        clear_last_error();
        if (!h || !out_specs) {
            set_arg_error("null hand handle or out_specs", h);
            return -1;
        }
        const auto specs = h->hand.get_joint_specs();
        for (std::size_t i = 0; i < 6; ++i) {
            to_c_joint_spec(specs[i], out_specs[i]);
        }
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_joint_specs", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_dh116s_joint_specs(int32_t direction, RphandJointSpecC out_specs[6]) {
    try {
        clear_last_error();
        if (!out_specs) {
            set_arg_error("null out_specs pointer");
            return -1;
        }
        if (direction != RPHAND_DIR_UNKNOWN &&
            direction != RPHAND_DIR_RIGHT &&
            direction != RPHAND_DIR_LEFT) {
            set_arg_error("invalid hand direction");
            return -1;
        }
        const auto specs = rphand::Hand::dh116s_joint_specs(
            static_cast<rphand::HandDirection>(direction));
        for (std::size_t i = 0; i < 6; ++i) {
            to_c_joint_spec(specs[i], out_specs[i]);
        }
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what());
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_dh116s_joint_specs");
        return -1;
    }
}

RPHAND_C_API int32_t rphand_get_state_snapshot(const rphand_hand_t* h, RphandStateSnapshotC* out_snap) {
    try {
        clear_last_error();
        if (!h || !out_snap) {
            set_arg_error("null hand handle or out_snap", h);
            return -1;
        }
        const auto snap = h->hand.get_state_snapshot();
        to_c_state_snapshot(snap, *out_snap);
        return 1;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_get_state_snapshot", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_move_positions_and_wait(rphand_hand_t* h,
                                                    const int32_t pos[6],
                                                    const RphandMotionOptionsC* opts,
                                                    RphandCommandResultC* out_res) {
    try {
        clear_last_error();
        if (!h || !pos) {
            set_arg_error("null hand handle or positions array", h);
            fill_rejected_result(out_res);
            return -1;
        }
        rphand::MotionOptions cpp_opts{};
        if (!to_cpp_motion_options(opts, cpp_opts, h)) {
            fill_rejected_result(out_res);
            return -1;
        }
        std::array<int, 6> arr{};
        for (std::size_t i = 0; i < 6; ++i) arr[i] = static_cast<int>(pos[i]);
        const auto res = h->hand.move_positions_and_wait(arr, cpp_opts);
        if (out_res) to_c_command_result(res, *out_res);
        if (!res.ok()) set_command_result_error(h, res, "move_positions_and_wait failed");
        return res.ok() ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        fill_rejected_result(out_res);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_move_positions_and_wait", h);
        fill_rejected_result(out_res);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_move_position_and_wait(rphand_hand_t* h,
                                                   int32_t axis,
                                                   int32_t pos,
                                                   const RphandMotionOptionsC* opts,
                                                   RphandCommandResultC* out_res) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            fill_rejected_result(out_res);
            return -1;
        }
        rphand::MotionOptions cpp_opts{};
        if (!to_cpp_motion_options(opts, cpp_opts, h)) {
            fill_rejected_result(out_res);
            return -1;
        }
        const auto res = h->hand.move_position_and_wait(axis, pos, cpp_opts);
        if (out_res) to_c_command_result(res, *out_res);
        if (!res.ok()) set_command_result_error(h, res, "move_position_and_wait failed");
        return res.ok() ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        fill_rejected_result(out_res);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_move_position_and_wait", h);
        fill_rejected_result(out_res);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_move_angles_and_wait(rphand_hand_t* h,
                                                 const float ang[6],
                                                 const RphandMotionOptionsC* opts,
                                                 RphandCommandResultC* out_res) {
    try {
        clear_last_error();
        if (!h || !ang) {
            set_arg_error("null hand handle or angles array", h);
            fill_rejected_result(out_res);
            return -1;
        }
        rphand::MotionOptions cpp_opts{};
        if (!to_cpp_motion_options(opts, cpp_opts, h)) {
            fill_rejected_result(out_res);
            return -1;
        }
        std::array<float, 6> arr{};
        for (std::size_t i = 0; i < 6; ++i) arr[i] = ang[i];
        const auto res = h->hand.move_angles_and_wait(arr, cpp_opts);
        if (out_res) to_c_command_result(res, *out_res);
        if (!res.ok()) set_command_result_error(h, res, "move_angles_and_wait failed");
        return res.ok() ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        fill_rejected_result(out_res);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_move_angles_and_wait", h);
        fill_rejected_result(out_res);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_move_angle_and_wait(rphand_hand_t* h,
                                                int32_t axis,
                                                float ang,
                                                const RphandMotionOptionsC* opts,
                                                RphandCommandResultC* out_res) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            fill_rejected_result(out_res);
            return -1;
        }
        rphand::MotionOptions cpp_opts{};
        if (!to_cpp_motion_options(opts, cpp_opts, h)) {
            fill_rejected_result(out_res);
            return -1;
        }
        const auto res = h->hand.move_angle_and_wait(axis, ang, cpp_opts);
        if (out_res) to_c_command_result(res, *out_res);
        if (!res.ok()) set_command_result_error(h, res, "move_angle_and_wait failed");
        return res.ok() ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        fill_rejected_result(out_res);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_move_angle_and_wait", h);
        fill_rejected_result(out_res);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_wait_reached(rphand_hand_t* h,
                                         const int32_t target_pos[6],
                                         const RphandMotionOptionsC* opts,
                                         RphandCommandResultC* out_res) {
    try {
        clear_last_error();
        if (!h || !target_pos) {
            set_arg_error("null hand handle or target_pos array", h);
            fill_rejected_result(out_res);
            return -1;
        }
        rphand::MotionOptions cpp_opts{};
        if (!to_cpp_motion_options(opts, cpp_opts, h)) {
            fill_rejected_result(out_res);
            return -1;
        }
        std::array<int, 6> arr{};
        for (std::size_t i = 0; i < 6; ++i) arr[i] = static_cast<int>(target_pos[i]);
        const auto res = h->hand.wait_reached(arr, cpp_opts);
        if (out_res) to_c_command_result(res, *out_res);
        if (!res.ok()) set_command_result_error(h, res, "wait_reached failed");
        return res.ok() ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        fill_rejected_result(out_res);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_wait_reached", h);
        fill_rejected_result(out_res);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_cancel_motion(rphand_hand_t* h) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        const bool ok = h->hand.cancel_motion();
        if (!ok) set_hand_error(h, "cancel_motion failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_cancel_motion", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_export_support_bundle(const rphand_hand_t* h, const char* output_path) {
    try {
        clear_last_error();
        if (!h || !output_path || output_path[0] == '\0') {
            set_arg_error("null hand handle or empty output_path", h);
            return -1;
        }
        const bool ok = h->hand.export_support_bundle(std::string(output_path));
        if (!ok) set_hand_error(h, "export_support_bundle failed");
        return ok ? 1 : 0;
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_export_support_bundle", h);
        return -1;
    }
}

RPHAND_C_API int32_t rphand_build_support_bundle_json(const rphand_hand_t* h, char* buf, int32_t cap) {
    try {
        clear_last_error();
        if (!h) {
            set_arg_error("null hand handle");
            return -1;
        }
        if (cap < 0 || (cap > 0 && !buf)) {
            set_arg_error("invalid output buffer or capacity", h);
            return -1;
        }
        const std::string json = h->hand.build_support_bundle_json();
        return copy_out_str(json, buf, cap, h);
    } catch (const std::exception& e) {
        set_exception_error(e.what(), h);
        return -1;
    } catch (...) {
        set_exception_error("unknown C++ exception in rphand_build_support_bundle_json", h);
        return -1;
    }
}

}  // extern "C"
