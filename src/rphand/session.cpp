// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#include "session.hpp"
#include <algorithm>
#include <chrono>
#include <limits>
#include <thread>
#include <utility>

namespace rphand {
namespace {
using namespace std::chrono_literals;
void interval() { std::this_thread::sleep_for(5ms); }
std::uint64_t to_steady_ns(Clock::time_point tp) {
    const auto ns = std::chrono::duration_cast<std::chrono::nanoseconds>(tp.time_since_epoch()).count();
    return ns > 0 ? static_cast<std::uint64_t>(ns) : 0u;
}
std::uint32_t to_age_ms(Clock::time_point now, Clock::time_point then) {
    if (now <= then) return 0u;
    const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(now - then).count();
    if (ms <= 0) return 0u;
    constexpr auto kMaxU32 = static_cast<long long>(std::numeric_limits<std::uint32_t>::max());
    return static_cast<std::uint32_t>(ms > kMaxU32 ? kMaxU32 : ms);
}
}
Session::Session() {
    state_.axes.resize(6);
    for (auto& a : state_.axes) { a.home_function = 1; a.velocity = 20000; a.current = 400; }
}
Session::~Session() { close(); }
detail::TransportError Session::last_transport_error() const {
    std::lock_guard<std::mutex> lock(transport_error_mutex_);
    return last_transport_error_;
}
void Session::capture_transport_error(ErrorCode fallback_code, const char* fallback_msg,
                                      const char* fallback_hint, bool fallback_retryable) {
    detail::TransportError err{};
    if (transport_) err = transport_->last_error();
    if (err.code == ErrorCode::Ok) {
        err.code = fallback_code;
        err.raw_code = 0;
        err.message = fallback_msg ? fallback_msg : "";
        err.recovery_hint = fallback_hint ? fallback_hint : "";
        err.retryable = fallback_retryable;
    }
    std::lock_guard<std::mutex> lock(transport_error_mutex_);
    last_transport_error_ = std::move(err);
}
bool Session::open_transport(const ConnectionOptions& options) {
    close();
    rx_failed_ = false;
    {
        std::lock_guard<std::mutex> lock(transport_error_mutex_);
        last_transport_error_ = {};
    }
    {
        std::lock_guard<std::mutex> lock(receive_mutex_);
        feedback_ = {}; snapshot_ = {}; track_home_ = false;
    }
    transport_ = detail::make_transport(options.backend);
    if (!transport_) {
        std::lock_guard<std::mutex> lock(transport_error_mutex_);
        last_transport_error_ = {
            ErrorCode::TransportUnsupportedBackend, 0,
            "requested CAN transport backend is not supported on this platform",
            "Use SocketCan on Linux or GsUsbWinUsb on Windows",
            false
        };
        return false;
    }
    if (!transport_->open(options)) {
        capture_transport_error(
            ErrorCode::TransportNotFound,
            "failed to open CAN transport",
            "Verify adapter connection, interface/serial name, permissions, and CAN-FD configuration",
            false);
        return false;
    }
    set_send_callback([this](unsigned id, const unsigned char* data, unsigned size, int extended) {
        return transport_->send(id, data, size, extended);
    });
    rx_done_ = false;
    try { receiver_ = std::thread([this] { receive_loop(); }); }
    catch (...) { close(); throw; }
    return true;
}
void Session::receive_loop() {
    while (!rx_done_) {
        detail::CanFrame frame{};
        const int result = transport_->receive(frame);
        if (result < 0) {
            capture_transport_error(
                ErrorCode::TransportReceiveFailed,
                "CAN transport receive failed",
                "Check cable/USB connection and CAN bus health, then reconnect",
                false);
            std::lock_guard<std::mutex> lock(receive_mutex_);
            rx_failed_ = true;
            received_.notify_all();
            break;
        }
        if (result) {
            if (frame.extended) {
                if (frame.can_id == 0x7000u + node_) {
                    std::lock_guard<std::mutex> lock(receive_mutex_);
                    if (!closed_) {
                        if (ota_rx_queue_.size() >= kMaxOtaQueue) ota_rx_queue_.pop_front();
                        ota_rx_queue_.emplace_back(frame.data, frame.data + frame.len);
                        received_.notify_all();
                    }
                }
            } else {
                if (monitor_paused_.load() && frame.can_id == 0x480u + node_) continue;
                set_canfd_data_decode(frame.can_id, frame.data, frame.len);
            }
        }
    }
}
Snapshot Session::snapshot(bool connected) const {
    std::lock_guard<std::mutex> lock(receive_mutex_);
    auto result = snapshot_;
    const auto now = Clock::now();
    const bool has_pos = result.sequence[0] > 0;
    const bool has_status = result.sequence[1] > 0;
    if (has_pos && has_status) {
        result.timestamp_ns = to_steady_ns(std::max(result.last[0], result.last[1]));
        result.age_ms = to_age_ms(now, std::min(result.last[0], result.last[1]));
    } else if (has_pos) {
        result.timestamp_ns = to_steady_ns(result.last[0]);
        result.age_ms = to_age_ms(now, result.last[0]);
    } else if (has_status) {
        result.timestamp_ns = to_steady_ns(result.last[1]);
        result.age_ms = to_age_ms(now, result.last[1]);
    } else {
        result.timestamp_ns = 0u;
        result.age_ms = 0u;
    }

    result.state.feedback_valid = connected && !closed_ && !rx_failed_
        && has_pos && has_status
        && now - result.last[0] < 100ms && now - result.last[1] < 100ms;

    if (!connected || closed_) {
        result.quality = StateQuality::Uninitialized;
    } else if (rx_failed_) {
        result.quality = StateQuality::LinkLost;
    } else if (!has_pos && !has_status) {
        result.quality = StateQuality::Uninitialized;
    } else if (!has_pos || !has_status) {
        result.quality = result.age_ms >= 100u ? StateQuality::Stale : StateQuality::Uninitialized;
    } else if (!result.state.feedback_valid) {
        result.quality = StateQuality::Stale;
    } else {
        const bool any_fault = std::any_of(result.state.fault_codes.begin(),
                                           result.state.fault_codes.end(),
                                           [](int f) { return f != 0; });
        result.quality = any_fault ? StateQuality::Fault : StateQuality::Ok;
    }
    return result;
}
bool Session::pause(std::chrono::milliseconds duration, const Cancel& cancelled) {
    std::unique_lock<std::mutex> lock(receive_mutex_);
    received_.wait_for(lock, duration, cancelled);
    return !cancelled();
}
void Session::wait_for_status(std::uint64_t sequence, Clock::time_point deadline, const Cancel& cancelled) {
    std::unique_lock<std::mutex> lock(receive_mutex_);
    received_.wait_until(lock, deadline, [&] {
        return cancelled() || rx_failed_ || snapshot_.sequence[1] > sequence;
    });
}
void Session::wait_for_feedback_or_timeout(const std::array<std::uint64_t, 2>& prev_seq,
                                           Clock::time_point deadline, const Cancel& cancelled) {
    std::unique_lock<std::mutex> lock(receive_mutex_);
    received_.wait_until(lock, deadline, [&] {
        return (cancelled && cancelled()) || closed_ || rx_failed_
            || snapshot_.sequence[0] > prev_seq[0]
            || snapshot_.sequence[1] > prev_seq[1];
    });
}
void Session::notify_waiters() {
    // Synchronize external cancellation with the condition-variable predicate.
    std::lock_guard<std::mutex> lock(receive_mutex_);
    received_.notify_all();
}
void Session::track_home(bool enabled) {
    std::lock_guard<std::mutex> lock(receive_mutex_);
    if (enabled) snapshot_.observed_home.fill(false);
    track_home_ = enabled;
}
bool Session::wait_for_feedback(const std::array<std::uint64_t, 2>& baseline,
                                Clock::time_point deadline, const Cancel& cancelled) {
    std::unique_lock<std::mutex> lock(receive_mutex_);
    const auto complete = [&] {
        return snapshot_.sequence[0] > baseline[0] && snapshot_.sequence[1] > baseline[1];
    };
    received_.wait_until(lock, deadline, [&] {
        return complete() || closed_ || rx_failed_ || cancelled();
    });
    return complete() && !closed_ && !rx_failed_ && !cancelled();
}
SdoResult Session::feedback_period(unsigned index, bool write, const Cancel& cancelled) {
    return transact_sdo(index, 0x14, write, write ? 200u : 0u, 500, cancelled, true);
}
SdoResult Session::read_sdo_raw(std::uint16_t index, std::uint8_t sub, int timeout_ms, const Cancel& cancelled) {
    if (timeout_ms <= 0) return {1, 0, false, false};
    return transact_sdo(index, sub, false, 0u, timeout_ms, cancelled, false, 2, true);
}
SdoResult Session::write_sdo_raw(std::uint16_t index, std::uint8_t sub, std::uint32_t value,
                                 int byte_size, int timeout_ms, const Cancel& cancelled) {
    if (timeout_ms <= 0 || (byte_size != 1 && byte_size != 2 && byte_size != 4))
        return {1, 0, false, false};
    return transact_sdo(index, sub, true, value, timeout_ms, cancelled, false, byte_size, true);
}
int Session::save_sdo_eeprom() {
    std::lock_guard<std::recursive_mutex> serial(command_mutex_);
    if (!ready_) return 2;
    const Bytes prep{0x00, 0x10, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00};
    int rc = send(0x600, prep);
    if (rc) return rc;
    interval();
    const Bytes commit{0x2f, 0x10, 0x10, 0x01, 0x73, 0x61, 0x76, 0x65};
    return send(0x600, commit);
}
int Session::configure_feedback(std::uint8_t divider) {
    if (divider == 0) return 1;
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    feedback_divider_.store(static_cast<int>(divider));
    return send(0x500, feedback_config_payload(divider));
}
std::vector<HandSample> Session::drain_feedback_samples() {
    std::lock_guard<std::mutex> lock(receive_mutex_);
    std::vector<HandSample> out;
    out.reserve(sample_ring_.size());
    while (!sample_ring_.empty()) {
        out.push_back(sample_ring_.front());
        sample_ring_.pop_front();
    }
    return out;
}
void Session::set_monitor_paused(bool paused) {
    monitor_paused_.store(paused);
    if (transport_) transport_->set_ota_mode(paused);
    if (paused) {
        std::lock_guard<std::mutex> lock(receive_mutex_);
        sample_ring_.clear();
    }
}
int Session::send_ota_frame(const std::vector<std::uint8_t>& data) {
    if (data.empty() || data.size() > 64) return 1;
    std::lock_guard<std::recursive_mutex> serial(command_mutex_);
    Send callback;
    { std::lock_guard<std::mutex> lock(receive_mutex_); callback = callback_; }
    if (closed_) return 2;
    std::array<unsigned char, 64> padded{};
    std::copy(data.begin(), data.end(), padded.begin());
    try {
        if (callback && callback(0x9000u + node_, padded.data(), 64, 1)) return 0;
        capture_transport_error(ErrorCode::TransportSendFailed,
                                "failed to send CAN-FD OTA frame",
                                "Check CAN bus state and connection health", true);
        return 6;
    }
    catch (...) { return 6; }
}
std::optional<std::vector<std::uint8_t>> Session::recv_ota_frame(int timeout_ms, const Cancel& cancelled) {
    if (timeout_ms < 0) return std::nullopt;
    const auto stopped = [&] { return cancelled && cancelled(); };
    std::unique_lock<std::mutex> lock(receive_mutex_);
    const auto ready = [&] { return !ota_rx_queue_.empty() || closed_ || rx_failed_ || stopped(); };
    if (timeout_ms == 0) {
        if (ota_rx_queue_.empty()) return std::nullopt;
    } else if (!received_.wait_for(lock, std::chrono::milliseconds(timeout_ms), ready)) {
        return std::nullopt;
    }
    if (ota_rx_queue_.empty() || closed_ || stopped()) return std::nullopt;
    auto frame = std::move(ota_rx_queue_.front());
    ota_rx_queue_.pop_front();
    return frame;
}
void Session::clear_ota_queue() {
    std::lock_guard<std::mutex> lock(receive_mutex_);
    ota_rx_queue_.clear();
}
int Session::recover_stop(int control) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    return send(0x500, stop_recovery_payload(control));
}
void Session::set_send_callback(Send callback) {
    std::lock_guard<std::mutex> lock(receive_mutex_);
    callback_ = std::move(callback);
}
void Session::close() {
    {
        std::lock_guard<std::mutex> lock(receive_mutex_);
        closed_ = true; ready_ = false;
        sample_ring_.clear();
        ota_rx_queue_.clear();
    }
    monitor_paused_.store(false);
    rx_done_ = true;
    received_.notify_all();
    if (receiver_.joinable()) receiver_.join();
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (transport_) transport_->close();
}
int Session::send(unsigned base, const Bytes& bytes) {
    Send callback;
    { std::lock_guard<std::mutex> lock(receive_mutex_); callback = callback_; }
    if (closed_) return 2;
    try {
        if (callback && callback(base + node_, bytes.data(), static_cast<unsigned>(bytes.size()), 0))
            return 0;
        capture_transport_error(ErrorCode::TransportSendFailed,
                                "failed to send CAN-FD frame",
                                "Check CAN bus state, termination, and adapter health", true);
        return 6;
    }
    catch (...) { return 6; }
}
int Session::emit(Command command, unsigned char frame) {
    return send(0x500, command_payload(command, state_, frame));
}
int Session::read_sdo(unsigned index, unsigned sub, int* value, int timeout_ms) {
    if (!value) return 1;
    const auto result = transact_sdo(index, sub, false, 0, timeout_ms, {}, false);
    if (!result.code) *value = static_cast<int>(result.value);
    return result.code;
}
SdoResult Session::transact_sdo(unsigned index, unsigned sub, bool write, std::uint32_t value,
                                int timeout_ms, const Cancel& cancelled, bool configuration,
                                int byte_size, bool allow_u32) {
    std::lock_guard<std::recursive_mutex> serial(command_mutex_);
    {
        std::lock_guard<std::mutex> lock(receive_mutex_);
        pending_index_ = index; pending_sub_ = sub; pending_ = true; answered_ = false;
        pending_write_ = write; pending_configuration_ = configuration; pending_allow_u32_ = allow_u32; sdo_ = {};
    }
    const auto stopped = [&] { return cancelled && cancelled(); };
    const Bytes payload = write
        ? sdo_write_payload(static_cast<std::uint16_t>(index), static_cast<std::uint8_t>(sub), value, byte_size)
        : sdo_payload(SdoCommand::Read, static_cast<std::uint16_t>(index), static_cast<std::uint8_t>(sub), 0);
    int rc = stopped() ? 2 : send(0x600, payload);
    std::unique_lock<std::mutex> lock(receive_mutex_);
    if (!rc) {
        if (!received_.wait_for(lock, std::chrono::milliseconds(timeout_ms), [&] {
            return answered_ || closed_ || stopped() || (configuration && rx_failed_);
        })) rc = 7;
        else if (closed_ || stopped()) rc = 2;
        else if (configuration && rx_failed_) rc = 6;
        else rc = sdo_.code;
    }
    pending_ = false;
    pending_allow_u32_ = false;
    auto result = sdo_;
    result.code = rc;
    return result;
}
int Session::initial(int mode, int node) {
    std::lock_guard<std::recursive_mutex> serial(command_mutex_);
    if (mode != Canfd || node < 1 || node > 127) return 1;
    if (!closed_) return 1;
    node_ = node;
    {
        std::lock_guard<std::mutex> lock(receive_mutex_);
        feedback_ = {}; snapshot_ = {}; track_home_ = false;
        session_start_ = Clock::now();
        sample_ring_.clear();
        ota_rx_queue_.clear();
        closed_ = false; ready_ = true;
    }
    monitor_paused_.store(false);
    state_ = CommandState{}; state_.axes.resize(6);
    for (auto& a : state_.axes) { a.home_function = 1; a.velocity = 20000; a.current = 400; }
    velocity_dirty_ = current_dirty_ = true; restore_pending_ = allow_no_home_ = false;
    return 0;
}
int Session::get_hand_type(int* value) const {
    if (!value) return 1;
    if (!ready_) return 2;
    *value = rphand; return 0;
}
int Session::get_dof(int* total, int* active) const {
    if (!total || !active) return 1;
    if (!ready_) return 2;
    *total = 11; *active = 6; return 0;
}
int Session::get_limit_target_angle(int id, float* min_angle, float* max_angle) const {
    if (!min_angle || !max_angle || id < 1 || id > 6) return 1;
    const auto& l = kinematics_.limits(id - 1);
    *min_angle = l.min_angle;
    *max_angle = l.max_angle;
    return 0;
}
int Session::get_control_mode(int id, int* value) const {
    if (!value || id < 1 || id > 6) return 1;
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return 2;
    *value = static_cast<int>(state_.axes[id - 1].mode);
    return 0;
}
int Session::set_canfd_data_decode(unsigned id, const unsigned char* data, int size) {
    if (!data || size < 0 || size > 64) return 1;
    std::lock_guard<std::mutex> lock(receive_mutex_);
    if (closed_) return 2;
    if (id == 0x580u + node_) {
        SdoReply reply;
        if (!decode_sdo_reply(data, size, reply)) return 3;
        const bool matches = pending_ && !answered_ && reply.index == pending_index_ && reply.subindex == pending_sub_;
        // Startup/parameter registers are 16-bit; configuration and generic SDO retain full readback.
        if (reply.command == 0x43 && reply.value > 0xffff && !(matches && (pending_configuration_ || pending_allow_u32_))) return 3;
        if (matches) {
            const bool accepted = reply.command == 0x80 || (pending_write_ ? reply.command == 0x60
                : reply.command == 0x4b || reply.command == 0x43 || (!pending_configuration_ && reply.command == 0x4f));
            if (!accepted) return 0;
            sdo_ = {reply.command == 0x80 ? 7 : 0, reply.value, true, reply.command == 0x80};
            answered_ = true; received_.notify_all();
        }
        return 0;
    }
    if (id != 0x480u + node_ || size < 2) return 3;
    const unsigned type = data[0] & 0x7f;
    if (decode_motor_feedback(Bytes(data, data + size), kinematics_, feedback_) != DecodeResult::Ok) return 3;
    const int group = type == 0x50 ? 0 : 1;
    for (int i = 0; i < 6; ++i) {
        const auto& axis = feedback_[i];
        if (group == 0) {
            snapshot_.state.positions[i] = axis.position;
            snapshot_.state.angles[i] = axis.angle;
            snapshot_.state.velocities[i] = axis.position_velocity;
            snapshot_.state.currents[i] = axis.current;
        } else {
            const unsigned status = axis.status, running = axis.running_status();
            snapshot_.state.enabled[i] = status & 1;
            snapshot_.state.position_reached[i] = (status & 2) != 0;
            snapshot_.state.homed[i] = status & 0x10;
            snapshot_.state.torque_reached[i] = status & 8;
            snapshot_.state.status_raw[i] = static_cast<std::uint8_t>(status);
            snapshot_.state.fault_codes[i] = axis.alarm;
            snapshot_.stopped[i] = (status & 4) && running != 1 && running != 7;
            snapshot_.emergency_stopped[i] = running == 6;
            if (track_home_ && running == 7) snapshot_.observed_home[i] = true;
        }
    }
    const auto now = Clock::now();
    const auto prev_group0 = snapshot_.last[0];
    const bool had_group0 = snapshot_.sequence[0] > 0;
    snapshot_.last[group] = now;
    ++snapshot_.sequence[group];
    if (group == 0) {
        HandSample sample;
        sample.timestamp_s = std::chrono::duration<double>(now - session_start_).count();
        sample.state = snapshot_.state;
        const bool status_fresh = snapshot_.sequence[1] > 0 && (now - snapshot_.last[1]) < 100ms;
        const bool cadence_fresh = !had_group0 || (now - prev_group0) < 100ms;
        sample.state.feedback_valid = !closed_ && !rx_failed_ && status_fresh && cadence_fresh;
        if (sample_ring_.size() >= kMaxSampleRing) sample_ring_.pop_front();
        sample_ring_.push_back(sample);
    }
    received_.notify_all();
    return 0;
}
int Session::get_feedback(int id, int* value, int FeedbackAxis::*field) const {
    if (!value || id < 1 || id > 6) return 1;
    std::lock_guard<std::mutex> lock(receive_mutex_);
    if (closed_) return 2;
    *value = feedback_[id-1].*field; return 0;
}
int Session::get_now_position(int id, int* v) const { return get_feedback(id, v, &FeedbackAxis::position); }
int Session::get_now_angle(int id, float* value) const {
    if (!value || id < 1 || id > 6) return 1;
    std::lock_guard<std::mutex> lock(receive_mutex_);
    if (closed_) return 2;
    *value = feedback_[id - 1].angle;
    return 0;
}
int Session::get_now_position_velocity(int id, int* v) const { return get_feedback(id, v, &FeedbackAxis::position_velocity); }
int Session::get_now_current(int id, int* v) const { return get_feedback(id, v, &FeedbackAxis::current); }
int Session::set_move_no_home(int enable) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (enable != 0 && enable != 1) return 1;
    allow_no_home_ = enable; return 0;
}
int Session::control(int id, int mode, int command) {
    if (!valid_axis(id)) return 1;
    for (int i = 0; i < 6; ++i) if (!id || i == id-1) {
        state_.axes[i].mode = static_cast<std::uint8_t>(mode); state_.axes[i].control = static_cast<std::uint8_t>(command);
    }
    return emit(Command::Control);
}
int Session::set_enable(int id, int enable) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return 2;
    int rc = control(id, 0, 0); if (rc) return rc;
    interval();
    rc = control(id, 0, enable > 0 ? 1 : 2);
    if (rc == 0) velocity_dirty_ = current_dirty_ = true;
    return rc;
}
int Session::set_clear_alarm(int id) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return 2;
    // The device executes control commands only when their value changes.
    int rc = control(id, 0, 0); if (rc) return rc;
    interval(); return control(id, 0, 3);
}
int Session::set_control_mode(int id, int mode) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!valid_axis(id) || mode < 0 || mode > 5) return 1;
    if (!ready_) return 2;
    for (int i = 0; i < 6; ++i) if (!id || i == id-1) state_.axes[i].mode = static_cast<std::uint8_t>(mode);
    return emit(Command::Control);
}
int Session::stop_motors(int id) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return 2;
    if (!valid_axis(id)) return 1;
    int rc = control(id, 0, 7);
    velocity_dirty_ = current_dirty_ = true;
    if (rc) return rc;
    std::this_thread::sleep_for(100ms);
    return control(id, 0, 8);
}
int Session::estop_motors(int id) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return kRcNotReady;
    if (!valid_axis(id)) return kRcInvalidArg;
    const int rc = control(id, 0, 7);
    velocity_dirty_ = current_dirty_ = true;
    return rc;
}
int Session::clear_estop(int id) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return kRcNotReady;
    if (!valid_axis(id)) return kRcInvalidArg;
    bool already_revoke = false;
    for (int i = 0; i < 6; ++i) {
        if (!id || i == id - 1) {
            if (state_.axes[i].control == 8) already_revoke = true;
        }
    }
    if (already_revoke) {
        const int rc = control(id, 0, 0);
        if (rc) return rc;
        interval();
    }
    const int rc = control(id, 0, 8);
    if (rc) return rc;
    velocity_dirty_ = current_dirty_ = true;
    return kRcOk;
}
int Session::home_motors(int id) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return 2;
    int rc = control(id, 5, 0); if (rc) return rc;
    interval(); set_target_position(id, 0);
    rc = control(id, 5, 4); if (rc) return rc;
    for (int i = 0; i < 6; ++i) if (!id || i == id-1) { state_.axes[i].mode = 0; state_.axes[i].control = 0; }
    velocity_dirty_ = current_dirty_ = restore_pending_ = true;
    return 0;
}
int Session::set_axis(int id, int value, int Axis::*field, bool* dirty) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!valid_axis(id)) return 1;
    if (!ready_) return 2;
    for (int i = 0; i < 6; ++i) if (!id || i == id-1) {
        if (dirty && state_.axes[i].*field != value) *dirty = true;
        state_.axes[i].*field = value;
    }
    return 0;
}
int Session::set_position_velocity(int id, int v) { return set_axis(id, v, &Axis::velocity, &velocity_dirty_); }
int Session::set_max_current(int id, int v) { return set_axis(id, v, &Axis::current, &current_dirty_); }
int Session::set_target_position(int id, int v) { return set_axis(id, std::clamp(v, 0, 10000), &Axis::position); }
int Session::set_target_angle(int id, float angle) {
    if (id < 1 || id > 6) return 1;
    const int pos = kinematics_.position_from_angle(id - 1, angle);
    return set_target_position(id, pos);
}
int Session::position_from_angle(int id, float angle, int* position) const {
    if (!position || id < 1 || id > 6) return kRcInvalidArg;
    *position = kinematics_.position_from_angle(id - 1, angle);
    return kRcOk;
}
int Session::get_axis(int id, int* value, int Axis::*field) const {
    if (!value || id < 1 || id > 6) return 1;
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return 2;
    *value = state_.axes[id-1].*field; return 0;
}
int Session::get_position_velocity(int id, int* v) const { return get_axis(id, v, &Axis::velocity); }
int Session::get_max_current(int id, int* v) const { return get_axis(id, v, &Axis::current); }
int Session::set_safe_current_enable(int enable) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return 2;
    if (enable != 0 && enable != 1) return 1;
    for (unsigned i = 0; i < 6; ++i) {
        int rc = send(0x600, sdo_payload(SdoCommand::Write, static_cast<std::uint16_t>(0x2017u + 0x40u * i), 1, static_cast<std::uint16_t>(enable)));
        if (rc) return rc;
    }
    return 0;
}
int Session::get_safe_current_enable(int* value) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return 2;
    return read_sdo(0x2017, 1, value);
}
int Session::apply_motion_params() {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!ready_) return 2;
    if (restore_pending_) {
        int rc = control(0, 0, 0); if (rc) return rc;
        interval(); restore_pending_ = false;
    }
    if (velocity_dirty_) {
        int rc = emit(Command::Move, 3); if (rc) return rc;
        velocity_dirty_ = false; interval();
    }
    if (current_dirty_) {
        int rc = emit(Command::Move, 4); if (rc) return rc;
        current_dirty_ = false; interval();
    }
    return 0;
}
int Session::move_motors(int id) {
    std::lock_guard<std::recursive_mutex> lock(command_mutex_);
    if (!valid_axis(id)) return kRcInvalidArg;
    if (!ready_) return kRcNotReady;
    // Never silently auto-clear E-Stop inside move_motors().
    // Reject immediately if any target axis has E-Stop active (running_status == 6).
    bool estop_active = false, homed = true;
    {
        std::lock_guard<std::mutex> receive(receive_mutex_);
        for (int i = 0; i < 6; ++i) {
            if (!id || i == id - 1) {
                const bool axis_estop = snapshot_.sequence[1] > 0
                    ? snapshot_.emergency_stopped[i]
                    : (feedback_[i].seen && feedback_[i].running_status() == 6);
                if (axis_estop) estop_active = true;
                if (feedback_[i].seen && !(feedback_[i].status & 0x10)) homed = false;
            }
        }
    }
    if (estop_active) return kRcEstopActive;
    if (!allow_no_home_ && !homed) return kRcNotHomed;
    if (std::any_of(state_.axes.begin(), state_.axes.end(), [](const Axis& a) { return a.mode != 0; })) {
        int rc = control(0, 0, 0); if (rc) return rc;
        interval();
    }
    int rc = apply_motion_params();
    return rc ? rc : emit(Command::Move, 2);
}
}
