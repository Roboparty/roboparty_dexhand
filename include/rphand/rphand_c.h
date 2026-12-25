// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 Duanle

#ifndef RPHAND_C_H
#define RPHAND_C_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define RPHAND_C_ABI_VERSION 1u
#define RPHAND_C_ABI_P0_CONTRACTS 1u

#if defined(_WIN32) || defined(__CYGWIN__)
#  if defined(RPHAND_C_EXPORTS)
#    define RPHAND_C_API __declspec(dllexport)
#  else
#    define RPHAND_C_API __declspec(dllimport)
#  endif
#else
#  define RPHAND_C_API __attribute__((visibility("default")))
#endif

typedef struct rphand_hand_s rphand_hand_t;

enum {
    RPHAND_BACKEND_SOCKETCAN = 0,
    RPHAND_BACKEND_GSUSB_WINUSB = 1
};

enum {
    RPHAND_BACKEND_SUPPORT_OFFICIAL_BASELINE = 0,
    RPHAND_BACKEND_SUPPORT_EXPERIMENTAL_VERIFIED = 1,
    RPHAND_BACKEND_SUPPORT_PLANNED_UNVERIFIED = 2,
    RPHAND_BACKEND_SUPPORT_UNSUPPORTED = 3
};

enum {
    RPHAND_DIR_UNKNOWN = 0,
    RPHAND_DIR_RIGHT = 1,
    RPHAND_DIR_LEFT = 2
};

enum {
    RPHAND_LIFECYCLE_DISCONNECTED = 0,
    RPHAND_LIFECYCLE_CONNECTING = 1,
    RPHAND_LIFECYCLE_CONNECTED_DISABLED = 2,
    RPHAND_LIFECYCLE_ENABLED_IDLE = 3,
    RPHAND_LIFECYCLE_MOVING = 4,
    RPHAND_LIFECYCLE_HOMING = 5,
    RPHAND_LIFECYCLE_FAULT = 6,
    RPHAND_LIFECYCLE_ESTOP = 7,
    RPHAND_LIFECYCLE_LINK_LOST = 8,
    RPHAND_LIFECYCLE_DISCONNECTING = 9
};

enum {
    RPHAND_STATE_QUALITY_UNINITIALIZED = 0,
    RPHAND_STATE_QUALITY_OK = 1,
    RPHAND_STATE_QUALITY_STALE = 2,
    RPHAND_STATE_QUALITY_LINK_LOST = 3,
    RPHAND_STATE_QUALITY_FAULT = 4
};

enum {
    RPHAND_CMD_STATUS_REJECTED = 0,
    RPHAND_CMD_STATUS_ACCEPTED = 1,
    RPHAND_CMD_STATUS_ACKED = 2,
    RPHAND_CMD_STATUS_RUNNING = 3,
    RPHAND_CMD_STATUS_REACHED = 4,
    RPHAND_CMD_STATUS_STOPPED = 5,
    RPHAND_CMD_STATUS_CANCELLED = 6,
    RPHAND_CMD_STATUS_TIMEOUT = 7,
    RPHAND_CMD_STATUS_FAULT = 8
};

enum {
    RPHAND_ERR_DOMAIN_NONE = 0,
    RPHAND_ERR_DOMAIN_ARGUMENT = 1,
    RPHAND_ERR_DOMAIN_STATE = 2,
    RPHAND_ERR_DOMAIN_TRANSPORT = 3,
    RPHAND_ERR_DOMAIN_PROTOCOL = 4,
    RPHAND_ERR_DOMAIN_TIMEOUT = 5,
    RPHAND_ERR_DOMAIN_DEVICE_FAULT = 6,
    RPHAND_ERR_DOMAIN_STALE_FEEDBACK = 7,
    RPHAND_ERR_DOMAIN_CAPABILITY = 8,
    RPHAND_ERR_DOMAIN_IDENTITY = 9,
    RPHAND_ERR_DOMAIN_INTERNAL = 10
};

enum {
    RPHAND_ERR_OK = 0,
    RPHAND_ERR_INVALID_ARGUMENT = 1001,
    RPHAND_ERR_INVALID_AXIS = 1002,
    RPHAND_ERR_OUT_OF_RANGE = 1003,
    RPHAND_ERR_INVALID_OPTIONS = 1004,
    RPHAND_ERR_NOT_CONNECTED = 2001,
    RPHAND_ERR_ALREADY_CONNECTED = 2002,
    RPHAND_ERR_BUSY = 2003,
    RPHAND_ERR_WRONG_LIFECYCLE_STATE = 2004,
    RPHAND_ERR_ESTOP_ACTIVE = 2005,
    RPHAND_ERR_DEVICE_ALREADY_OWNED = 2006,
    RPHAND_ERR_TRANSPORT_NOT_FOUND = 3001,
    RPHAND_ERR_TRANSPORT_DOWN = 3002,
    RPHAND_ERR_TRANSPORT_MTU_MISMATCH = 3003,
    RPHAND_ERR_TRANSPORT_PERMISSION_DENIED = 3004,
    RPHAND_ERR_TRANSPORT_BUSY_OR_LOCKED = 3005,
    RPHAND_ERR_TRANSPORT_SEND_FAILED = 3006,
    RPHAND_ERR_TRANSPORT_RECEIVE_FAILED = 3007,
    RPHAND_ERR_TRANSPORT_BUS_OFF = 3008,
    RPHAND_ERR_TRANSPORT_UNSUPPORTED_BACKEND = 3009,
    RPHAND_ERR_PROTOCOL_MALFORMED_FRAME = 4001,
    RPHAND_ERR_PROTOCOL_SDO_ABORTED = 4002,
    RPHAND_ERR_PROTOCOL_UNEXPECTED_REPLY = 4003,
    RPHAND_ERR_TIMEOUT_CONNECT = 5001,
    RPHAND_ERR_TIMEOUT_SDO = 5002,
    RPHAND_ERR_TIMEOUT_MOTION = 5003,
    RPHAND_ERR_TIMEOUT_CONFIRM = 5004,
    RPHAND_ERR_TIMEOUT_HOME = 5005,
    RPHAND_ERR_DEVICE_FAULT_ACTIVE = 6001,
    RPHAND_ERR_DEVICE_NOT_HOMED = 6002,
    RPHAND_ERR_FEEDBACK_MISSING = 7001,
    RPHAND_ERR_FEEDBACK_STALE = 7002,
    RPHAND_ERR_CAPABILITY_UNSUPPORTED = 8001,
    RPHAND_ERR_CONTROL_MODE_UNSUPPORTED = 8002,
    RPHAND_ERR_IDENTITY_MISMATCH = 9001,
    RPHAND_ERR_IDENTITY_UNKNOWN = 9002,
    RPHAND_ERR_CANCELLED = 10001,
    RPHAND_ERR_INTERNAL_ERROR = 10002
};

typedef struct RphandDofInfoC {
    int32_t total;
    int32_t active;
} RphandDofInfoC;

typedef struct RphandAngleLimitsC {
    float min_angle;
    float max_angle;
} RphandAngleLimitsC;

typedef struct RphandSdoValueC {
    uint8_t ok;
    uint8_t _pad[3];
    uint32_t value;
    uint32_t abort_code;
} RphandSdoValueC;

typedef struct RphandBaudrateProfileC {
    int32_t bitrate;
    int32_t data_bitrate;
    double arb_sample_point;
    double data_sample_point;
} RphandBaudrateProfileC;

typedef struct RphandConnectionOptionsC {
    int32_t backend;
    const char* iface;
    const char* serial;
    int32_t channel;
    int32_t node_id;
    int32_t bitrate;
    int32_t data_bitrate;
    double arb_sample_point;
    double data_sample_point;
    int32_t feedback_divider;
    int32_t _pad;
} RphandConnectionOptionsC;

typedef struct RphandHandStateC {
    int32_t positions[6];
    float angles[6];
    int32_t velocities[6];
    int32_t currents[6];
    uint8_t enabled[6];
    uint8_t homed[6];
    uint8_t position_reached[6];
    uint8_t torque_reached[6];
    uint8_t status_raw[6];
    uint8_t feedback_valid;
    uint8_t _pad[1];
    int32_t fault_codes[6];
} RphandHandStateC;

typedef struct RphandHandSampleC {
    double timestamp_s;
    RphandHandStateC state;
} RphandHandSampleC;

typedef struct RphandScannedNodeC {
    int32_t node_id;
    int32_t hand_type;
    int32_t direction;
    int32_t bitrate;
    int32_t data_bitrate;
    int32_t device_bitrate;
    int32_t device_data_bitrate;
    int32_t _pad;
    double arb_sample_point;
    double data_sample_point;
    char firmware_version[64];
} RphandScannedNodeC;

typedef struct RphandAdapterInfoC {
    int32_t backend;
    uint8_t busy;
    uint8_t is_fd_ready;
    uint8_t is_up;
    uint8_t _pad;
    int32_t busy_error_code;
    int32_t _pad2;
    char id[128];
    char label[128];
} RphandAdapterInfoC;

/* Stable C ABI contract structs (fixed-width, zero C++ bool, verified by static_assert) */
typedef struct RphandSdkErrorC {
    uint32_t domain;
    uint32_t code;
    int64_t raw_code;
    uint64_t log_id;
    uint8_t retryable;
    uint8_t auto_stopped;
    uint8_t _pad[6];
    char device_id[64];
    char message[256];
    char recovery_hint[256];
} RphandSdkErrorC;

typedef struct RphandCapabilitiesC {
    uint32_t control_mode_mask;
    uint32_t verified_control_mode_mask;
    uint8_t supports_canfd;
    uint8_t supports_standard_can;
    uint8_t supports_sdo_read;
    uint8_t supports_sdo_write;
    uint8_t supports_eeprom_save;
    uint8_t supports_temperature;
    uint8_t supports_tactile;
    uint8_t supports_force_control;
    uint8_t supports_ota;
    uint8_t _pad[7];
} RphandCapabilitiesC;

typedef struct RphandDeviceInfoC {
    int32_t hand_type;
    int32_t hardware_hand_type;
    int32_t direction;
    int32_t node_id;
    int32_t active_axes;
    int32_t total_dof;
    int32_t backend;
    uint8_t identity_verified;
    uint8_t _pad[3];
    char model[32];
    char serial_number[64];
    char firmware_version[32];
    char protocol_version[32];
    char transport_id[128];
    RphandCapabilitiesC capabilities;
} RphandDeviceInfoC;

typedef struct RphandJointSpecC {
    int32_t axis_id;
    int32_t array_index;
    int32_t position_min;
    int32_t position_max;
    int32_t position_zero;
    float angle_min_deg;
    float angle_max_deg;
    float angle_zero_deg;
    int32_t default_velocity;
    int32_t min_velocity;
    int32_t max_velocity;
    int32_t default_current_ma;
    int32_t min_current_ma;
    int32_t max_current_ma;
    int32_t mechanical_dof_coupled;
    uint8_t uses_quadratic_linkage;
    uint8_t _pad[3];
    char code[16];
    char name_en[48];
    char name_zh[48];
    char positive_direction[64];
    char position_unit[32];
    char angle_unit[16];
    char left_right_mapping[96];
} RphandJointSpecC;

typedef struct RphandStateSnapshotC {
    RphandHandStateC state;
    uint64_t timestamp_ns;
    uint64_t frame_seq;
    uint64_t status_frame_seq;
    uint32_t age_ms;
    uint32_t quality;
    uint8_t stopped[6];
    uint8_t emergency_stopped[6];
    uint8_t temperature_valid;
    uint8_t _pad[3];
    float temperatures_c[6];
} RphandStateSnapshotC;

typedef struct RphandMotionOptionsC {
    int32_t timeout_ms;
    int32_t position_tolerance;
    int32_t poll_interval_ms;
    uint8_t require_position_reached;
    uint8_t _pad[3];
} RphandMotionOptionsC;

typedef struct RphandCommandResultC {
    uint64_t request_id;
    uint64_t sent_timestamp_ns;
    uint64_t completed_timestamp_ns;
    uint32_t elapsed_ms;
    uint32_t status;
    int32_t max_position_error;
    uint8_t accepted;
    uint8_t acked;
    uint8_t reached;
    uint8_t _pad;
    RphandSdkErrorC error;
} RphandCommandResultC;

typedef struct RphandConnectFilterC {
    int32_t expected_hand_type;
    int32_t expected_direction;
    uint8_t enforce_identity_check;
    uint8_t _pad[3];
} RphandConnectFilterC;

typedef struct RphandBuildInfoC {
    uint8_t git_dirty;
    uint8_t _pad[3];
    char sdk_version[32];
    char git_commit[48];
    char protocol_version[32];
    char target_os[32];
    char target_arch[32];
    char license[32];
} RphandBuildInfoC;

/* Versioning & Error */
RPHAND_C_API uint32_t rphand_c_abi_version(void);
RPHAND_C_API int32_t rphand_sdk_version(char* buf, int32_t cap);
RPHAND_C_API int32_t rphand_get_last_error(char* buf, int32_t cap);

/* Lifecycle */
RPHAND_C_API rphand_hand_t* rphand_create(void);
RPHAND_C_API void rphand_destroy(rphand_hand_t* h);

/* Connection */
RPHAND_C_API int32_t rphand_connect(rphand_hand_t* h, const RphandConnectionOptionsC* opts);
RPHAND_C_API int32_t rphand_connect_ota(rphand_hand_t* h, const RphandConnectionOptionsC* opts);
RPHAND_C_API void rphand_disconnect(rphand_hand_t* h);
RPHAND_C_API void rphand_prepare_disconnect(rphand_hand_t* h);
RPHAND_C_API int32_t rphand_is_connected(const rphand_hand_t* h);

/* Drive control (1 = ok, 0 = fail, <0 = invalid handle/args) */
RPHAND_C_API int32_t rphand_enable(rphand_hand_t* h, int32_t axis);
RPHAND_C_API int32_t rphand_disable(rphand_hand_t* h, int32_t axis);
RPHAND_C_API int32_t rphand_stop(rphand_hand_t* h, int32_t axis);
RPHAND_C_API int32_t rphand_home(rphand_hand_t* h, int32_t axis);
RPHAND_C_API int32_t rphand_clear_faults(rphand_hand_t* h, int32_t axis);
RPHAND_C_API int32_t rphand_set_control_mode(rphand_hand_t* h, int32_t mode, int32_t axis);
RPHAND_C_API int32_t rphand_get_control_mode(const rphand_hand_t* h, int32_t axis);
RPHAND_C_API int32_t rphand_set_positions(rphand_hand_t* h, const int32_t pos[6]);
RPHAND_C_API int32_t rphand_set_position(rphand_hand_t* h, int32_t axis, int32_t pos);
RPHAND_C_API int32_t rphand_set_angles(rphand_hand_t* h, const float ang[6]);
RPHAND_C_API int32_t rphand_set_angle(rphand_hand_t* h, int32_t axis, float ang);
RPHAND_C_API int32_t rphand_set_target_position(rphand_hand_t* h, int32_t axis, int32_t pos);
RPHAND_C_API int32_t rphand_set_target_angle(rphand_hand_t* h, int32_t axis, float ang);
RPHAND_C_API int32_t rphand_move_motors(rphand_hand_t* h, int32_t axis);
RPHAND_C_API int32_t rphand_set_speed(rphand_hand_t* h, int32_t speed);
RPHAND_C_API int32_t rphand_set_current_limit(rphand_hand_t* h, int32_t current_ma);
RPHAND_C_API int32_t rphand_set_position_velocity(rphand_hand_t* h, int32_t axis, int32_t vel);
RPHAND_C_API int32_t rphand_set_max_current(rphand_hand_t* h, int32_t axis, int32_t cur);
RPHAND_C_API int32_t rphand_apply_motion_params(rphand_hand_t* h, int32_t axis);
RPHAND_C_API int32_t rphand_resend_config(rphand_hand_t* h);

/* State & Feedback */
RPHAND_C_API int32_t rphand_get_state(const rphand_hand_t* h, RphandHandStateC* out_state);
RPHAND_C_API int32_t rphand_drain_feedback_samples(rphand_hand_t* h, RphandHandSampleC* out_buf, int32_t max_count);
RPHAND_C_API int32_t rphand_set_feedback_divider(rphand_hand_t* h, int32_t divider);
RPHAND_C_API int32_t rphand_get_feedback_divider(const rphand_hand_t* h);

/* Identity & Queries (1 = has value, 0 = nullopt, <0 = error) */
RPHAND_C_API int32_t rphand_get_hand_type(const rphand_hand_t* h, int32_t* out);
RPHAND_C_API int32_t rphand_get_dof(const rphand_hand_t* h, RphandDofInfoC* out);
RPHAND_C_API int32_t rphand_get_hand_direction(rphand_hand_t* h, int32_t* out);
RPHAND_C_API int32_t rphand_get_firmware_version(rphand_hand_t* h, char* buf, int32_t cap);
RPHAND_C_API int32_t rphand_get_serial_number(rphand_hand_t* h, char* buf, int32_t cap);
RPHAND_C_API int32_t rphand_get_can_node_id(rphand_hand_t* h, int32_t* out);
RPHAND_C_API int32_t rphand_get_angle_limits(const rphand_hand_t* h, int32_t axis, RphandAngleLimitsC* out);
RPHAND_C_API int32_t rphand_get_position_velocity(const rphand_hand_t* h, int32_t axis, int32_t* out);
RPHAND_C_API int32_t rphand_get_max_current(const rphand_hand_t* h, int32_t axis, int32_t* out);
RPHAND_C_API int32_t rphand_get_safe_current_enable(rphand_hand_t* h, uint8_t* out);
RPHAND_C_API int32_t rphand_set_safe_current_enable(rphand_hand_t* h, uint8_t enabled);

/* SDO */
RPHAND_C_API int32_t rphand_read_sdo(rphand_hand_t* h, uint16_t index, uint8_t sub, int32_t timeout_ms, RphandSdoValueC* out);
RPHAND_C_API int32_t rphand_write_sdo(rphand_hand_t* h, uint16_t index, uint8_t sub, uint32_t val, int32_t byte_size, int32_t timeout_ms, RphandSdoValueC* out);
RPHAND_C_API int32_t rphand_save_sdo(rphand_hand_t* h);

/* OTA */
RPHAND_C_API int32_t rphand_set_monitor_paused(rphand_hand_t* h, uint8_t paused);
RPHAND_C_API int32_t rphand_is_monitor_paused(const rphand_hand_t* h);
RPHAND_C_API int32_t rphand_set_ota_send_data(rphand_hand_t* h, const uint8_t* data, int32_t len);
RPHAND_C_API int32_t rphand_get_ota_recv_data(rphand_hand_t* h, uint8_t* out_buf, int32_t cap, int32_t timeout_ms);
RPHAND_C_API void rphand_clear_ota_recv_queue(rphand_hand_t* h);

/* Bus Scan & Adapter Enumeration */
RPHAND_C_API int32_t rphand_default_scan_baudrates(RphandBaudrateProfileC* out_buf, int32_t cap);
RPHAND_C_API int32_t rphand_scan_nodes(const RphandConnectionOptionsC* opts, int32_t id_min, int32_t id_max, int32_t timeout_ms, RphandScannedNodeC* out_buf, int32_t cap);
RPHAND_C_API int32_t rphand_scan_bus(const RphandConnectionOptionsC* opts, const RphandBaudrateProfileC* profiles, int32_t profile_count, int32_t id_min, int32_t id_max, int32_t timeout_ms, RphandScannedNodeC* out_buf, int32_t cap);
RPHAND_C_API int32_t rphand_enumerate_adapters(RphandAdapterInfoC* out_buf, int32_t cap);
RPHAND_C_API int32_t rphand_backend_support_status(int32_t backend);

/* Extended C ABI APIs (identity, safety, snapshots, blocking motion, diagnostics) */
RPHAND_C_API int32_t rphand_sdk_build_info(RphandBuildInfoC* out_info);
RPHAND_C_API int32_t rphand_get_last_sdk_error(const rphand_hand_t* h, RphandSdkErrorC* out_err);
RPHAND_C_API int32_t rphand_connect_checked(rphand_hand_t* h, const RphandConnectionOptionsC* opts, const RphandConnectFilterC* filter);
RPHAND_C_API int32_t rphand_get_lifecycle_state(const rphand_hand_t* h);
RPHAND_C_API int32_t rphand_is_receive_failed(const rphand_hand_t* h);
RPHAND_C_API int32_t rphand_estop(rphand_hand_t* h, int32_t axis);
RPHAND_C_API int32_t rphand_clear_estop(rphand_hand_t* h, int32_t axis);
RPHAND_C_API int32_t rphand_get_device_info(const rphand_hand_t* h, RphandDeviceInfoC* out_info);
RPHAND_C_API int32_t rphand_get_capabilities(const rphand_hand_t* h, RphandCapabilitiesC* out_caps);
RPHAND_C_API int32_t rphand_get_joint_specs(const rphand_hand_t* h, RphandJointSpecC out_specs[6]);
RPHAND_C_API int32_t rphand_dh116s_joint_specs(int32_t direction, RphandJointSpecC out_specs[6]);
RPHAND_C_API int32_t rphand_get_state_snapshot(const rphand_hand_t* h, RphandStateSnapshotC* out_snap);
RPHAND_C_API int32_t rphand_move_positions_and_wait(rphand_hand_t* h, const int32_t pos[6], const RphandMotionOptionsC* opts, RphandCommandResultC* out_res);
RPHAND_C_API int32_t rphand_move_position_and_wait(rphand_hand_t* h, int32_t axis, int32_t pos, const RphandMotionOptionsC* opts, RphandCommandResultC* out_res);
RPHAND_C_API int32_t rphand_move_angles_and_wait(rphand_hand_t* h, const float ang[6], const RphandMotionOptionsC* opts, RphandCommandResultC* out_res);
RPHAND_C_API int32_t rphand_move_angle_and_wait(rphand_hand_t* h, int32_t axis, float ang, const RphandMotionOptionsC* opts, RphandCommandResultC* out_res);
RPHAND_C_API int32_t rphand_wait_reached(rphand_hand_t* h, const int32_t target_pos[6], const RphandMotionOptionsC* opts, RphandCommandResultC* out_res);
RPHAND_C_API int32_t rphand_cancel_motion(rphand_hand_t* h);
RPHAND_C_API int32_t rphand_export_support_bundle(const rphand_hand_t* h, const char* output_path);
RPHAND_C_API int32_t rphand_build_support_bundle_json(const rphand_hand_t* h, char* buf, int32_t cap);

#ifdef __cplusplus
}
#endif

#endif /* RPHAND_C_H */
