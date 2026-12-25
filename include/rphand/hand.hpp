// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#pragma once

#include <rphand/types.hpp>
#include <cstdint>
#include <memory>
#include <optional>
#include <string>
#include <vector>

namespace rphand {

class Hand {
public:
    Hand();
    ~Hand();
    Hand(const Hand&) = delete;
    Hand& operator=(const Hand&) = delete;
    Hand(Hand&&) = delete;
    Hand& operator=(Hand&&) = delete;

    // Query identity, write feedback periods (up to 3 attempts per axis), send configuration 10 times at 5ms
    // intervals, then wait up to 500ms for both groups. No motor control.
    bool connect(const std::string& can_name, int node_id);
    bool connect(const ConnectionOptions& options);
    // Transport-only CAN-FD connection for Bootloader OTA (Step4 0x53 reconnect & Recovery Mode);
    // skips App SDO 0x201d writes and 0x50/0x5A feedback wait, and pauses normal monitor traffic.
    bool connect_ota(const ConnectionOptions& options);
    void disconnect();
    bool is_connected() const;
    // id: 0=all axes, 1..6=single axis.
    bool enable(int id = 0);
    bool disable(int id = 0);
    // id: 0=all axes, 1..6=one axis. Success confirms sending only.
    bool clear_faults(int id = 0);
    bool stop(int id = 0);
    // Best-effort session cleanup: one stop and one disable attempt, no retry loop.
    bool prepare_disconnect();
    // High-priority emergency stop (urgent channel) and explicit E-Stop recovery.
    // Note: disconnect() never replaces stop() or estop(); move_motors() never auto-clears E-Stop.
    bool estop(int id = 0);
    bool clear_estop(int id = 0);
    bool home(int id = 0);
    bool set_positions(const std::array<int, 6>& positions);
    bool set_position(int id, int position);
    bool set_angles(const std::array<float, 6>& angles);
    bool set_angle(int id, float angle);
    // Stage target without triggering motion; call move_motors(id) to dispatch together.
    bool set_target_position(int id, int position);
    bool set_target_angle(int id, float angle);
    bool move_motors(int id = 0);
    // Blocking motion APIs returning structured CommandResult status.
    CommandResult move_positions_and_wait(const std::array<int, 6>& positions,
                                          const MotionOptions& options = {});
    CommandResult move_position_and_wait(int id, int position,
                                         const MotionOptions& options = {});
    CommandResult move_angles_and_wait(const std::array<float, 6>& angles,
                                       const MotionOptions& options = {});
    CommandResult move_angle_and_wait(int id, float angle,
                                      const MotionOptions& options = {});
    CommandResult wait_reached(const std::array<int, 6>& target_positions,
                               const MotionOptions& options = {});
    bool cancel_motion();
    bool set_speed(int speed);
    bool set_current_limit(int current);
    // Per-axis (1..6) or whole-hand (0) motion settings and 6-mode control (0..5).
    bool set_position_velocity(int id, int speed);
    bool set_max_current(int id, int current);
    bool set_control_mode(int id, int mode);
    bool set_torque_reached_mode(bool stop_on_reached);
    bool apply_motion_params();
    bool set_safe_current_enable(bool enable);
    std::optional<bool> get_safe_current_enable();
    HandState get_state() const;
    // StateSnapshot with monotonic timestamp, frame sequence, age_ms, StateQuality, and stop/estop flags.
    StateSnapshot get_state_snapshot() const;
    // Lifecycle state and structured error inspection.
    LifecycleState get_lifecycle_state() const;
    SdkError get_last_error() const;
    // Drain timestamped feedback samples collected by the C++ receive thread (zero-drop 100Hz+).
    std::vector<HandSample> drain_feedback_samples();
    // Runtime raw divider (1..255). Actual period = base tick * divider; no auto conversion here.
    bool set_feedback_divider(int divider);
    int get_feedback_divider() const;
    // Re-send feedback period & config frames after bus recovery (LHandPro v1.4.6 parity).
    bool resend_config();

    // Device identity, capabilities, joint specs, diagnostics, and build info.
    DeviceInfo get_device_info() const;
    Capabilities get_capabilities() const;
    std::array<JointSpec, 6> get_joint_specs() const;
    static std::array<JointSpec, 6> dh116s_joint_specs(HandDirection direction = HandDirection::Unknown);
    // Export structured JSON diagnostic support bundle (identity, versions, state, recent events & errors).
    bool export_support_bundle(const std::string& output_path) const;
    std::string build_support_bundle_json() const;
    static BuildInfo build_info();
    static BackendSupportStatus backend_support_status(Backend backend);
    static std::vector<AdapterInfo> enumerate_adapters();

    // Identity, limits, and cached motion parameters (axis id: 1..6).
    std::optional<int> get_hand_type() const;
    std::optional<DofInfo> get_dof() const;
    std::optional<std::string> get_firmware_version();
    HandDirection get_hand_direction();
    std::optional<std::string> get_serial_number();
    std::optional<int> get_can_node_id();
    std::optional<AngleLimits> get_angle_limits(int id) const;
    std::optional<int> get_control_mode(int id) const;
    std::optional<int> get_position_velocity(int id) const;
    std::optional<int> get_max_current(int id) const;

    // Generic drive SDO access (byte_size: 1, 2, or 4) and verified 0x1010 EEPROM save.
    SdoValue read_sdo(std::uint16_t index, std::uint8_t subindex, int timeout_ms = 200);
    SdoValue write_sdo(std::uint16_t index, std::uint8_t subindex, std::uint32_t value,
                       int byte_size = 2, int timeout_ms = 200);
    bool save_sdo();

    // Cross-platform CAN-FD OTA transport (EFF 0x9000+node TX / 0x7000+node RX) & monitor pause.
    bool set_monitor_paused(bool paused);
    bool is_monitor_paused() const;
    bool is_receive_failed() const;
    bool set_ota_send_data(const std::vector<std::uint8_t>& data);
    std::optional<std::vector<std::uint8_t>> get_ota_recv_data(int timeout_ms = 500);
    void clear_ota_recv_queue();

    // Default CAN-FD / CAN baudrate candidates ordered fastest / factory default first.
    static std::vector<BaudrateProfile> default_scan_baudrates();

    // Read-only SDO bus probe across CAN node IDs at options' configured baudrate (zero motion).
    static std::vector<ScannedNode> scan_nodes(const ConnectionOptions& options,
                                               int start_id = 1, int end_id = 16,
                                               int timeout_ms = 60);

    // Read-only SDO auto-search across (baudrate x node_id) matrix (zero motion, zero enable).
    // On GsUsbWinUsb, sweeps candidate baudrates (default_scan_baudrates() when empty) with fast
    // bus-error fail-over; on SocketCAN (OS-managed bitrate), probes start_id..end_id once.
    static std::vector<ScannedNode> scan_bus(const ConnectionOptions& options,
                                             int start_id = 1, int end_id = 16,
                                             int timeout_ms = 60,
                                             const std::vector<BaudrateProfile>& baudrates = {},
                                             bool stop_on_first_baudrate = true);

private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};

}  // namespace rphand
