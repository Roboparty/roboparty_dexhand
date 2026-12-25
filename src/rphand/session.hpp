// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#pragma once
#include "protocol.hpp"
#include "transport.hpp"
#include <rphand/hand.hpp>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <deque>
#include <functional>
#include <mutex>
#include <thread>
#include <vector>

namespace rphand {
using Clock = std::chrono::steady_clock;
struct Snapshot {
    HandState state;
    std::array<bool, 6> stopped{}, observed_home{}, emergency_stopped{};
    std::array<Clock::time_point, 2> last{};
    std::array<std::uint64_t, 2> sequence{};
    std::uint64_t timestamp_ns = 0;
    std::uint32_t age_ms = 0;
    StateQuality quality = StateQuality::Uninitialized;
};
struct SdoResult {
    int code = 0;
    std::uint32_t value = 0;
    bool received = false, aborted = false;
};

// Owns communication and feedback. Action retries remain in Hand.
class Session {
public:
    static constexpr int Canfd = 1, rphand = 2, Position = 0;
    static constexpr int kRcOk = 0;
    static constexpr int kRcInvalidArg = 1;
    static constexpr int kRcNotReady = 2;
    static constexpr int kRcDecodeError = 3;
    static constexpr int kRcSendFailed = 6;
    static constexpr int kRcTimeoutOrAbort = 7;
    static constexpr int kRcNotHomed = 11;
    static constexpr int kRcEstopActive = 12;
    using Send = std::function<bool(unsigned, const unsigned char*, unsigned, int)>;
    using Cancel = std::function<bool()>;
    Session();
    ~Session();
    bool open_transport(const ConnectionOptions& options);
    bool receive_failed() const { return rx_failed_; }
    unsigned long send_errors() const { return transport_ ? transport_->errors() : 0; }
    detail::TransportError last_transport_error() const;
    Snapshot snapshot(bool connected = true) const;
    bool pause(std::chrono::milliseconds duration, const Cancel& cancelled);
    void wait_for_status(std::uint64_t sequence, Clock::time_point deadline, const Cancel& cancelled);
    void wait_for_feedback_or_timeout(const std::array<std::uint64_t, 2>& prev_seq,
                                      Clock::time_point deadline, const Cancel& cancelled);
    void notify_waiters();
    void track_home(bool enabled);
    bool wait_for_feedback(const std::array<std::uint64_t, 2>& baseline,
                           Clock::time_point deadline, const Cancel& cancelled);
    SdoResult feedback_period(unsigned index, bool write, const Cancel& cancelled);
    SdoResult read_sdo_raw(std::uint16_t index, std::uint8_t sub, int timeout_ms, const Cancel& cancelled);
    SdoResult write_sdo_raw(std::uint16_t index, std::uint8_t sub, std::uint32_t value,
                            int byte_size, int timeout_ms, const Cancel& cancelled);
    int save_sdo_eeprom();
    int configure_feedback(std::uint8_t divider = 20);
    int feedback_divider() const { return feedback_divider_.load(); }
    std::vector<HandSample> drain_feedback_samples();
    void set_monitor_paused(bool paused);
    bool is_monitor_paused() const { return monitor_paused_.load(); }
    int send_ota_frame(const std::vector<std::uint8_t>& data);
    std::optional<std::vector<std::uint8_t>> recv_ota_frame(int timeout_ms, const Cancel& cancelled);
    void clear_ota_queue();
    int recover_stop(int control);
    void set_send_callback(Send callback);
    int initial(int mode, int node);
    void close();
    int get_hand_type(int* value) const;
    int get_dof(int* total, int* active) const;
    int get_limit_target_angle(int id, float* min_angle, float* max_angle) const;
    int get_control_mode(int id, int* value) const;
    int set_canfd_data_decode(unsigned id, const unsigned char* data, int size);
    int get_now_position(int id, int* value) const;
    int get_now_angle(int id, float* value) const;
    int get_now_position_velocity(int id, int* value) const;
    int get_now_current(int id, int* value) const;
    int set_move_no_home(int enable);
    int set_enable(int id, int enable);
    int set_clear_alarm(int id);
    int set_control_mode(int id, int mode);
    int stop_motors(int id);
    int estop_motors(int id);
    int clear_estop(int id);
    int home_motors(int id);
    int set_position_velocity(int id, int value);
    int set_max_current(int id, int value);
    int set_target_position(int id, int value);
    int set_target_angle(int id, float angle);
    int position_from_angle(int id, float angle, int* position) const;
    int get_position_velocity(int id, int* value) const;
    int get_max_current(int id, int* value) const;
    int set_safe_current_enable(int enable);
    int get_safe_current_enable(int* value);
    int apply_motion_params();
    int move_motors(int id);
private:
    void capture_transport_error(ErrorCode fallback_code, const char* fallback_msg,
                                 const char* fallback_hint, bool fallback_retryable = false);
    void receive_loop();
    SdoResult transact_sdo(unsigned index, unsigned sub, bool write, std::uint32_t value,
                           int timeout_ms, const Cancel& cancelled, bool configuration,
                           int byte_size = 2, bool allow_u32 = false);
    static bool valid_axis(int id) { return id >= 0 && id <= 6; }
    int send(unsigned base, const Bytes& bytes);
    int emit(Command command, unsigned char frame = 2);
    int read_sdo(unsigned index, unsigned sub, int* value, int timeout_ms = 200);
    int control(int id, int mode, int command);
    int set_axis(int id, int value, int Axis::*field, bool* dirty = nullptr);
    int get_axis(int id, int* value, int Axis::*field) const;
    int get_feedback(int id, int* value, int FeedbackAxis::*field) const;
    // Commands serialize independently of receive state: callbacks may reply inline.
    mutable std::recursive_mutex command_mutex_;
    mutable std::mutex receive_mutex_;
    mutable std::mutex transport_error_mutex_;
    detail::TransportError last_transport_error_{};
    std::condition_variable received_;
    Send callback_;
    std::unique_ptr<detail::CanTransport> transport_;
    std::thread receiver_;
    std::atomic<bool> rx_done_{true}, rx_failed_{false};
    CommandState state_;
    Kinematics kinematics_{rphand};
    std::array<FeedbackAxis, 30> feedback_{};
    Snapshot snapshot_;
    Clock::time_point session_start_{};
    std::deque<HandSample> sample_ring_;
    static constexpr std::size_t kMaxSampleRing = 1024;
    std::deque<std::vector<std::uint8_t>> ota_rx_queue_;
    static constexpr std::size_t kMaxOtaQueue = 256;
    std::atomic<int> feedback_divider_{20};
    std::atomic<bool> monitor_paused_{false};
    bool track_home_ = false;
    std::atomic<int> node_{1};
    std::atomic<bool> closed_{true}, ready_{false};
    bool velocity_dirty_ = true, current_dirty_ = true, restore_pending_ = false;
    bool allow_no_home_ = false;
    bool pending_ = false, answered_ = false;
    unsigned pending_index_ = 0, pending_sub_ = 0;
    bool pending_write_ = false, pending_configuration_ = false, pending_allow_u32_ = false;
    SdoResult sdo_;
};
}
