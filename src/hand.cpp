// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#include <rphand/hand.hpp>
#include "rphand/diagnostics.hpp"
#include "rphand/session.hpp"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <fstream>
#include <functional>
#include <future>
#include <iomanip>
#include <iostream>
#include <limits>
#include <mutex>
#include <set>
#include <sstream>
#include <thread>
#include <utility>

#ifndef RPHAND_SDK_VERSION
#  define RPHAND_SDK_VERSION "0.8.0"
#endif
#ifndef RPHAND_GIT_COMMIT
#  define RPHAND_GIT_COMMIT "unknown"
#endif
#ifndef RPHAND_GIT_DIRTY
#  define RPHAND_GIT_DIRTY 0
#endif
#ifndef RPHAND_TARGET_OS
#  if defined(_WIN32)
#    define RPHAND_TARGET_OS "windows"
#  elif defined(__linux__)
#    define RPHAND_TARGET_OS "linux"
#  elif defined(__APPLE__)
#    define RPHAND_TARGET_OS "macos"
#  else
#    define RPHAND_TARGET_OS "unknown"
#  endif
#endif
#ifndef RPHAND_TARGET_ARCH
#  if defined(_M_X64) || defined(__x86_64__)
#    define RPHAND_TARGET_ARCH "x86_64"
#  elif defined(_M_ARM64) || defined(__aarch64__)
#    define RPHAND_TARGET_ARCH "arm64"
#  elif defined(_M_IX86) || defined(__i386__)
#    define RPHAND_TARGET_ARCH "x86"
#  elif defined(__arm__) || defined(_M_ARM)
#    define RPHAND_TARGET_ARCH "arm"
#  else
#    define RPHAND_TARGET_ARCH "unknown"
#  endif
#endif

namespace rphand {
namespace {
using namespace std::chrono_literals;
std::mutex owners_mutex, log_mutex;
std::set<std::pair<std::string, int>> owners;

void log_stderr(const std::string& message) {
    std::lock_guard<std::mutex> lock(log_mutex);
    std::cerr << "[rphand] " << message << '\n';
}

std::uint32_t elapsed_ms_u32(std::uint64_t start_ns, std::uint64_t end_ns) {
    if (end_ns <= start_ns) return 0u;
    const std::uint64_t ms = (end_ns - start_ns) / 1000000ull;
    constexpr std::uint64_t kMax = std::numeric_limits<std::uint32_t>::max();
    return static_cast<std::uint32_t>(ms > kMax ? kMax : ms);
}

std::string format_firmware_version(std::uint32_t raw) {
    std::ostringstream oss;
    oss << (raw / 100u) << '.' << std::setw(2) << std::setfill('0') << (raw % 100u);
    return oss.str();
}

std::string format_serial_words(const std::array<std::uint32_t, 6>& words) {
    std::ostringstream oss;
    oss << std::uppercase << std::hex << words[0];
    for (std::size_t i = 1; i < words.size(); ++i) {
        oss << std::setw(4) << std::setfill('0') << words[i];
    }
    return oss.str();
}

struct ScopedFlag {
    std::atomic<bool>& flag;
    explicit ScopedFlag(std::atomic<bool>& f) : flag(f) { flag.store(true); }
    ~ScopedFlag() { flag.store(false); }
    ScopedFlag(const ScopedFlag&) = delete;
    ScopedFlag& operator=(const ScopedFlag&) = delete;
};
}  // namespace

struct Hand::Impl {
    Session session;
    std::atomic<bool> connected{false}, closing{false}, connecting{false};
    std::atomic<bool> homing_active{false}, motion_active{false};
    std::atomic<std::uint64_t> generation{0};
    std::atomic<std::uint64_t> cancel_epoch{0};
    std::atomic<std::uint64_t> next_request_id{1};
    std::thread worker;
    std::mutex lifecycle_mutex, queue_mutex;
    mutable std::mutex error_mutex, info_mutex;
    std::condition_variable queue_cv;
    struct Job {
        std::function<bool(std::uint64_t)> call;
        std::promise<bool> result;
        std::uint64_t token;
        bool urgent;
    };
    std::deque<std::shared_ptr<Job>> queue;
    bool worker_exit = false, ordinary_busy = false;
    unsigned urgent_count = 0;
    std::string interface;
    ConnectionOptions options;
    std::pair<std::string, int> owner_key;
    int node = 0;
    bool owns_device = false;
    DeviceInfo device_info_{};
    mutable SdkError last_error_{};
    mutable detail::DiagnosticLog diagnostics_;

    ~Impl() { disconnect(); }

    std::string current_device_id() const {
        std::lock_guard<std::mutex> lock(info_mutex);
        if (device_info_.transport_id.empty() || device_info_.node_id <= 0) return {};
        return device_info_.transport_id + ":node" + std::to_string(device_info_.node_id);
    }

    void record_event(const char* event_type,
                      std::string message,
                      bool auto_stopped = false) const {
        diagnostics_.record(event_type ? event_type : "event",
                            ErrorDomain::None,
                            ErrorCode::Ok,
                            0,
                            std::move(message),
                            {},
                            auto_stopped);
    }

    SdkError record_error(ErrorDomain domain,
                          ErrorCode code,
                          std::string message,
                          std::string recovery_hint = {},
                          std::int64_t raw_code = 0,
                          bool retryable = false,
                          bool auto_stopped = false,
                          const char* event_type = "error") const {
        const std::uint64_t log_id = diagnostics_.record(
            event_type ? event_type : "error",
            domain,
            code,
            raw_code,
            message,
            recovery_hint,
            auto_stopped);
        SdkError err{};
        err.domain = domain;
        err.code = code;
        err.raw_code = raw_code;
        err.log_id = log_id;
        err.retryable = retryable;
        err.auto_stopped = auto_stopped;
        err.device_id = current_device_id();
        err.message = message;
        err.recovery_hint = std::move(recovery_hint);
        {
            std::lock_guard<std::mutex> lock(error_mutex);
            last_error_ = err;
        }
        log_stderr(err.message);
        return err;
    }

    bool fail_error(ErrorDomain domain,
                    ErrorCode code,
                    std::string message,
                    std::string recovery_hint = {},
                    std::int64_t raw_code = 0,
                    bool retryable = false,
                    bool auto_stopped = false,
                    const char* event_type = "error") const {
        (void)record_error(domain, code, std::move(message), std::move(recovery_hint),
                           raw_code, retryable, auto_stopped, event_type);
        return false;
    }

    void clear_last_error() const {
        std::lock_guard<std::mutex> lock(error_mutex);
        last_error_ = {};
    }

    SdkError get_last_error() const {
        std::lock_guard<std::mutex> lock(error_mutex);
        return last_error_;
    }

    SdkError record_transport_failure(ErrorCode fallback_code,
                                      const char* fallback_msg,
                                      const char* fallback_hint,
                                      bool fallback_retryable = false,
                                      const char* event_type = "error") const {
        const auto terr = session.last_transport_error();
        if (terr.code != ErrorCode::Ok) {
            return record_error(
                ErrorDomain::Transport,
                terr.code,
                terr.message.empty() ? (fallback_msg ? fallback_msg : "CAN transport failure") : terr.message,
                terr.recovery_hint.empty() ? (fallback_hint ? fallback_hint : "") : terr.recovery_hint,
                terr.raw_code,
                terr.retryable,
                false,
                event_type);
        }
        return record_error(
            ErrorDomain::Transport,
            fallback_code,
            fallback_msg ? fallback_msg : "CAN transport failure",
            fallback_hint ? fallback_hint : "",
            0,
            fallback_retryable,
            false,
            event_type);
    }

    SdkError record_session_rc(int rc, const char* operation) const {
        const std::string op = operation ? operation : "operation";
        const std::string prefix = interface + " node=" + std::to_string(node) + " " + op
            + " backend_rc=" + std::to_string(rc);
        switch (rc) {
            case Session::kRcInvalidArg:
                return record_error(ErrorDomain::Argument, ErrorCode::InvalidArgument,
                                    prefix + ": invalid argument", {}, rc);
            case Session::kRcNotReady:
                return record_error(ErrorDomain::State, ErrorCode::NotConnected,
                                    prefix + ": session not ready", "Connect to the hand first", rc);
            case Session::kRcDecodeError:
                return record_error(ErrorDomain::Protocol, ErrorCode::ProtocolMalformedFrame,
                                    prefix + ": malformed protocol frame", {}, rc);
            case Session::kRcSendFailed:
                return record_transport_failure(
                    ErrorCode::TransportSendFailed,
                    (prefix + ": CAN-FD transmit failed").c_str(),
                    "Check CAN bus state, termination, and adapter health",
                    true);
            case Session::kRcTimeoutOrAbort:
                return record_error(ErrorDomain::Timeout, ErrorCode::TimeoutSdo,
                                    prefix + ": SDO timeout or abort", {}, rc, true);
            case Session::kRcNotHomed:
                return record_error(ErrorDomain::DeviceFault, ErrorCode::DeviceNotHomed,
                                    prefix + ": target axis is not homed",
                                    "Call home() before commanding motion", rc);
            case Session::kRcEstopActive:
                return record_error(ErrorDomain::State, ErrorCode::EstopActive,
                                    prefix + ": E-Stop is active on target axis",
                                    "Call clear_estop() explicitly before resuming motion", rc);
            default:
                return record_error(ErrorDomain::Internal, ErrorCode::InternalError,
                                    prefix, {}, rc);
        }
    }

    bool cancelled(std::uint64_t token) const { return closing || generation != token; }
    bool pause(std::uint64_t token, std::chrono::milliseconds duration) {
        return session.pause(duration, [&] { return cancelled(token); });
    }
    Snapshot snapshot(bool initializing = false) const {
        return session.snapshot(connected || initializing);
    }
    bool check(int rc, const char* operation) {
        if (rc == 0) return true;
        (void)record_session_rc(rc, operation);
        return false;
    }
    template<class F> bool command(const char* name, F call) {
        const auto before = session.send_errors();
        const bool ok = check(call(), name);
        if (!ok) return false;
        if (before != session.send_errors()) {
            (void)record_transport_failure(
                ErrorCode::TransportSendFailed,
                (std::string(name) + " encountered transport send errors").c_str(),
                "Check CAN bus state and adapter health",
                true);
            return false;
        }
        return true;
    }
    void run() {
        for (;;) {
            std::shared_ptr<Job> job;
            {
                std::unique_lock<std::mutex> lock(queue_mutex);
                queue_cv.wait(lock, [&] { return worker_exit || !queue.empty(); });
                if (worker_exit && queue.empty()) break;
                job = queue.front();
                queue.pop_front();
            }
            bool ok = false;
            try {
                if (!cancelled(job->token)) {
                    ok = job->call(job->token);
                } else {
                    (void)record_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                       "operation cancelled before execution");
                }
            } catch (const std::exception& e) {
                (void)record_error(ErrorDomain::Internal, ErrorCode::InternalError,
                                   std::string("operation failed: ") + e.what());
            } catch (...) {
                (void)record_error(ErrorDomain::Internal, ErrorCode::InternalError,
                                   "unexpected backend failure");
            }
            {
                std::lock_guard<std::mutex> lock(queue_mutex);
                if (job->urgent) --urgent_count;
                else ordinary_busy = false;
            }
            job->result.set_value(ok);
        }
        cleanup();
    }
    bool submit(std::function<bool(std::uint64_t)> call, bool urgent = false) {
        auto job = std::make_shared<Job>();
        auto result = job->result.get_future();
        {
            std::lock_guard<std::mutex> lock(queue_mutex);
            if (!connected || closing || worker_exit) {
                return fail_error(ErrorDomain::State, ErrorCode::NotConnected,
                                  "NotConnected/closing", "Call connect() before invoking hand operations");
            }
            if (!urgent && (ordinary_busy || urgent_count)) {
                return fail_error(ErrorDomain::State, ErrorCode::Busy,
                                  "Busy: another operation is active",
                                  "Wait for the active operation to complete or call cancel_motion()/stop()",
                                  0, true);
            }
            job->call = std::move(call);
            job->urgent = urgent;
            if (urgent) {
                job->token = ++generation;
                ++urgent_count;
                queue.push_front(job);
            } else {
                job->token = generation;
                ordinary_busy = true;
                queue.push_back(job);
            }
        }
        session.notify_waiters();
        queue_cv.notify_one();
        return result.get();
    }
    void cleanup_attempt() {
        connected = false;
        connecting = false;
        homing_active = false;
        motion_active = false;
        session.close();
        {
            std::lock_guard<std::mutex> lock(info_mutex);
            device_info_ = DeviceInfo{};
        }
    }
    void cleanup() {
        cleanup_attempt();
        if (owns_device) {
            std::lock_guard<std::mutex> lock(owners_mutex);
            owners.erase(owner_key);
            owns_device = false;
        }
    }
    void disconnect(std::uint64_t expected_generation = 0) {
        std::lock_guard<std::mutex> lifecycle(lifecycle_mutex);
        if (expected_generation && generation != expected_generation) return;
        bool had_session = false;
        {
            std::lock_guard<std::mutex> lock(queue_mutex);
            had_session = connected || connecting || worker.joinable();
            closing = true;
            connected = false;
            connecting = false;
            ++generation;
            worker_exit = true;
        }
        session.notify_waiters();
        queue_cv.notify_all();
        if (worker.joinable()) worker.join();
        {
            std::lock_guard<std::mutex> lock(queue_mutex);
            closing = false;
            worker_exit = false;
            ordinary_busy = false;
            urgent_count = 0;
            queue.clear();
        }
        if (had_session && expected_generation == 0) {
            record_event("disconnect", "disconnected from hand");
        }
    }
    bool write_feedback_period(unsigned index, std::uint64_t token) {
        for (int attempt = 1; attempt <= 3; ++attempt) {
            if (cancelled(token)) {
                return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                  "connect cancelled during feedback period configuration",
                                  {}, 0, false, false, "connect");
            }
            if (session.receive_failed()) {
                (void)record_transport_failure(
                    ErrorCode::TransportReceiveFailed,
                    "CAN receive failed during feedback period configuration",
                    "Check cable/USB connection and CAN bus bitrate",
                    false, "connect");
                return false;
            }
            const auto response = session.feedback_period(index, true, [&] { return cancelled(token); });
            if (cancelled(token)) {
                return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                  "connect cancelled during feedback period configuration",
                                  {}, 0, false, false, "connect");
            }
            if (session.receive_failed()) {
                (void)record_transport_failure(
                    ErrorCode::TransportReceiveFailed,
                    "CAN receive failed during feedback period configuration",
                    "Check cable/USB connection and CAN bus bitrate",
                    false, "connect");
                return false;
            }
            if (response.code == 0 && response.received && !response.aborted) return true;
            {
                std::lock_guard<std::mutex> log_lock(log_mutex);
                std::cerr << "[rphand] SDO write index=0x"
                          << std::hex << index << " response=0x" << response.value << std::dec
                          << " attempt=" << attempt << "/3 code=" << response.code
                          << " received=" << response.received << " abort=" << response.aborted << '\n';
            }
            // Only retry transport send failures and unanswered requests. A late
            // acknowledgement is valid because every attempt writes the same value.
            if (response.aborted) {
                return fail_error(ErrorDomain::Protocol, ErrorCode::ProtocolSdoAborted,
                                  "SDO feedback period write aborted by device",
                                  "Verify firmware protocol rev13 compatibility",
                                  static_cast<std::int64_t>(response.value), false, false, "connect");
            }
            if (response.code != 6 && !(response.code == 7 && !response.received)) {
                (void)record_session_rc(response.code, "write_feedback_period");
                return false;
            }
            if (attempt < 3 && !pause(token, 50ms)) {
                return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                  "connect cancelled between SDO retries",
                                  {}, 0, false, false, "connect");
            }
            if (attempt == 3) {
                if (response.code == 6) {
                    (void)record_transport_failure(
                        ErrorCode::TransportSendFailed,
                        "failed to send SDO feedback period write after 3 attempts",
                        "Check CAN bus state, termination, and bitrate",
                        true, "connect");
                } else {
                    (void)record_error(ErrorDomain::Timeout, ErrorCode::TimeoutSdo,
                                       "SDO feedback period write timed out after 3 attempts",
                                       "Verify node_id, bitrate, and device power",
                                       0, true, false, "connect");
                }
            }
        }
        return false;
    }
    bool configure_feedback(std::uint64_t token, bool check_default_tick = false) {
        for (unsigned index : {0x201du, 0x205du, 0x209du, 0x20ddu, 0x211du, 0x215du}) {
            if (!write_feedback_period(index, token)) return false;
        }
        if (check_default_tick && options.feedback_divider == 20) {
            // On DH116S V1.22 a P50.19 readback of 200 means one 20 ms tick.
            // Applying the nominal 1 kHz divider again would give 400 ms feedback.
            const auto period = session.read_sdo_raw(0x201d, 0x14, 120, [&] { return cancelled(token); });
            if (period.code == 0 && period.received && !period.aborted && period.value == 200u) {
                options.feedback_divider = 1;
                record_event("feedback", "P50.19=200: use divider 1 for 20 ms feedback");
            }
        }
        // Count only feedback received since this configuration began, including
        // frames arriving while the repeated configuration sends are in progress.
        const auto baseline = session.snapshot().sequence;
        const auto divider = static_cast<std::uint8_t>(std::clamp(options.feedback_divider, 1, 255));
        for (int attempt = 0; attempt < 10; ++attempt) {
            if (cancelled(token)) {
                return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                  "configure_feedback cancelled");
            }
            if (session.receive_failed()) {
                (void)record_transport_failure(
                    ErrorCode::TransportReceiveFailed,
                    "CAN receive failed during configure_feedback",
                    "Check CAN bus health and reconnect");
                return false;
            }
            if (!command("configure_feedback", [&] { return session.configure_feedback(divider); })) return false;
            if (attempt < 9 && !pause(token, 5ms)) {
                return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                  "configure_feedback cancelled");
            }
        }
        if (session.wait_for_feedback(baseline, Clock::now() + 500ms, [&] { return cancelled(token); })) {
            return true;
        }
        if (cancelled(token)) {
            return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                              "waiting for feedback cancelled");
        }
        if (session.receive_failed()) {
            (void)record_transport_failure(
                ErrorCode::TransportReceiveFailed,
                "CAN receive failed while waiting for 0x50 and 0x5A feedback",
                "Check cable/USB connection and CAN-FD bitrate");
            return false;
        }
        return fail_error(ErrorDomain::Timeout, ErrorCode::TimeoutConnect,
                          interface + " node=" + std::to_string(node)
                              + " waiting for 0x50 and 0x5A feedback timed out (500ms)",
                          "Verify CAN-FD 64-byte MTU, bitrate, node_id, and device power",
                          0, true, false, "connect");
    }
    bool query_and_verify_identity(std::uint64_t token, DeviceInfo& info) {
        const auto is_cancelled = [&] { return cancelled(token); };
        bool hw_type_ok = false;

        if (!cancelled(token) && !session.receive_failed()) {
            const auto res = session.read_sdo_raw(0x200e, 0x1d, 120, is_cancelled);
            if (res.code == 0 && res.received && !res.aborted) {
                hw_type_ok = true;
                info.hardware_hand_type = static_cast<int>(res.value);
            }
        }
        if (!cancelled(token) && !session.receive_failed()) {
            const auto res = session.read_sdo_raw(0x200e, 0x1e, 120, is_cancelled);
            if (res.code == 0 && res.received && !res.aborted && res.value != 0u) {
                info.firmware_version = format_firmware_version(res.value);
            }
        }
        if (!cancelled(token) && !session.receive_failed()) {
            const auto res = session.read_sdo_raw(0x2030, 0x05, 120, is_cancelled);
            if (res.code == 0 && res.received && !res.aborted) {
                if (res.value == 1u) info.direction = HandDirection::Right;
                else if (res.value == 2u) info.direction = HandDirection::Left;
            }
        }
        if (!cancelled(token) && !session.receive_failed()) {
            constexpr std::array<std::uint16_t, 6> kSnIndices{0x2030, 0x2070, 0x20b0, 0x20f0, 0x2130, 0x2170};
            std::array<std::uint32_t, 6> words{};
            bool all_ok = true;
            bool any_nonzero = false;
            for (std::size_t i = 0; i < kSnIndices.size(); ++i) {
                if (cancelled(token) || session.receive_failed()) {
                    all_ok = false;
                    break;
                }
                const auto res = session.read_sdo_raw(kSnIndices[i], 0x06, 120, is_cancelled);
                if (res.code != 0 || !res.received || res.aborted || res.value > 0xffffu) {
                    all_ok = false;
                    break;
                }
                words[i] = res.value;
                any_nonzero = any_nonzero || (res.value != 0u);
            }
            if (all_ok && any_nonzero) {
                info.serial_number = format_serial_words(words);
            }
        }

        info.identity_verified = (hw_type_ok && info.hardware_hand_type == 3
                                  && info.direction != HandDirection::Unknown);

        const bool need_check = options.enforce_identity_check
            || options.expected_hand_type != 0
            || options.expected_direction != HandDirection::Unknown;
        if (!need_check) {
            record_event("identity",
                         "identity queried (hw_type=" + std::to_string(info.hardware_hand_type)
                             + ", dir=" + detail::to_string(info.direction)
                             + ", verified=" + detail::json_bool(info.identity_verified) + ")");
            return true;
        }

        if (options.expected_hand_type != 0) {
            if (!hw_type_ok || info.hardware_hand_type == 0) {
                return fail_error(ErrorDomain::Identity, ErrorCode::IdentityUnknown,
                                  "hand type identity SDO (0x200e:1d) unavailable",
                                  "Check firmware SDO support or disable enforce_identity_check",
                                  0, false, false, "identity");
            }
            const bool matches = (options.expected_hand_type == 2)
                ? (info.hardware_hand_type == 3)
                : (info.hardware_hand_type == options.expected_hand_type);
            if (!matches) {
                return fail_error(ErrorDomain::Identity, ErrorCode::IdentityMismatch,
                                  "hand type mismatch: expected "
                                      + std::to_string(options.expected_hand_type)
                                      + ", got hardware_hand_type="
                                      + std::to_string(info.hardware_hand_type),
                                  "Connect to the expected hand model or update expected_hand_type",
                                  info.hardware_hand_type, false, false, "identity");
            }
        } else if (options.enforce_identity_check) {
            if (!hw_type_ok || info.hardware_hand_type == 0) {
                return fail_error(ErrorDomain::Identity, ErrorCode::IdentityUnknown,
                                  "hand type identity SDO (0x200e:1d) unavailable",
                                  "Verify device identity SDO or disable enforce_identity_check",
                                  0, false, false, "identity");
            }
            if (info.hardware_hand_type != 3) {
                return fail_error(ErrorDomain::Identity, ErrorCode::IdentityMismatch,
                                  "expected DH116S (hardware_hand_type=3), got "
                                      + std::to_string(info.hardware_hand_type),
                                  "Connect a DH116S device",
                                  info.hardware_hand_type, false, false, "identity");
            }
        }

        if (options.expected_direction != HandDirection::Unknown) {
            if (info.direction == HandDirection::Unknown) {
                return fail_error(ErrorDomain::Identity, ErrorCode::IdentityUnknown,
                                  "hand direction SDO (0x2030:05) returned Unknown/unavailable",
                                  "Check hand direction configuration or disable expected_direction",
                                  0, false, false, "identity");
            }
            if (info.direction != options.expected_direction) {
                return fail_error(ErrorDomain::Identity, ErrorCode::IdentityMismatch,
                                  std::string("hand direction mismatch: expected ")
                                      + detail::to_string(options.expected_direction)
                                      + ", got " + detail::to_string(info.direction),
                                  "Connect the matching Left/Right hand or update expected_direction",
                                  static_cast<std::int64_t>(info.direction), false, false, "identity");
            }
        } else if (options.enforce_identity_check && info.direction == HandDirection::Unknown) {
            return fail_error(ErrorDomain::Identity, ErrorCode::IdentityUnknown,
                              "hand direction SDO (0x2030:05) returned Unknown/unavailable",
                              "Verify hand direction configuration or disable enforce_identity_check",
                              0, false, false, "identity");
        }

        record_event("identity",
                     "identity verified (hw_type=" + std::to_string(info.hardware_hand_type)
                         + ", dir=" + detail::to_string(info.direction) + ")");
        return true;
    }
    bool open_device(std::uint64_t token, bool ota_only = false) {
        if (cancelled(token)) {
            cleanup();
            return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                              ota_only ? "connect_ota cancelled" : "connect cancelled",
                              {}, 0, false, false, "connect");
        }
        if (!session.open_transport(options)) {
            (void)record_transport_failure(
                ErrorCode::TransportNotFound,
                "failed to open CAN transport",
                "Verify adapter connection, interface/serial name, permissions, and CAN-FD configuration",
                false, "connect");
            cleanup();
            return false;
        }
        if (!check(session.initial(Session::Canfd, node), "initial")) {
            cleanup();
            return false;
        }

        DeviceInfo info{};
        info.model = "DH116S";
        info.hand_type = Session::rphand;
        info.node_id = node;
        info.active_axes = 6;
        info.total_dof = 11;
        info.protocol_version = "rev13";
        info.backend = options.backend;
        info.transport_id = interface;
        info.capabilities = Capabilities{};

        if (!ota_only) {
            // A rejected hand must not receive even a volatile feedback configuration.
            if (!query_and_verify_identity(token, info)) {
                cleanup();
                return false;
            }
            if (!check(session.set_move_no_home(1), "set_move_no_home")) {
                cleanup();
                return false;
            }
            if (!configure_feedback(token, info.identity_verified && info.firmware_version == "1.22")) {
                cleanup();
                return false;
            }
        } else {
            session.set_monitor_paused(true);
            session.clear_ota_queue();
        }

        if (cancelled(token)) {
            cleanup();
            return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                              ota_only ? "connect_ota cancelled" : "connect cancelled",
                              {}, 0, false, false, "connect");
        }
        if (session.receive_failed()) {
            (void)record_transport_failure(
                ErrorCode::TransportReceiveFailed,
                "CAN transport receive failed during connect",
                "Check cable/USB connection and CAN bus health",
                false, "connect");
            cleanup();
            return false;
        }

        {
            std::lock_guard<std::mutex> lock(info_mutex);
            device_info_ = std::move(info);
        }
        connected = true;
        connecting = false;
        clear_last_error();
        record_event("connect",
                     (ota_only ? "connected (OTA) to " : "connected to ")
                         + interface + " node=" + std::to_string(node));
        return true;
    }
    bool connect(const ConnectionOptions& requested, bool ota_only = false) {
        const bool usb = requested.backend == Backend::GsUsbWinUsb;
        const auto& name = usb ? requested.serial : requested.interface;
        const int id = requested.node_id;
        if (name.empty() || id < 1 || id > 127 ||
            requested.feedback_divider < 1 || requested.feedback_divider > 255 ||
            (requested.backend != Backend::SocketCan && !usb) ||
            (usb && (requested.channel != 0 || requested.bitrate <= 0 || requested.data_bitrate <= 0))) {
            return fail_error(
                ErrorDomain::Argument,
                ErrorCode::InvalidOptions,
                "invalid connection options (USB requires serial, channel 0, valid bitrates and feedback_divider 1..255)",
                "Verify interface/serial, node_id (1..127), feedback_divider (1..255), and bitrates",
                0, false, false, "connect");
        }
        std::future<bool> result;
        std::uint64_t connect_token = 0;
        {
            std::lock_guard<std::mutex> lifecycle(lifecycle_mutex);
            std::lock_guard<std::mutex> lock(queue_mutex);
            if (worker.joinable()) {
                return fail_error(ErrorDomain::State, ErrorCode::AlreadyConnected,
                                  "already connected/connecting; disconnect before reconnecting",
                                  "Call disconnect() before calling connect() again",
                                  0, false, false, "connect");
            }
            {
                std::lock_guard<std::mutex> owner_lock(owners_mutex);
                owner_key = {std::string(usb ? "usb:" : "socketcan:") + name, usb ? 0 : id};
                if (!owners.insert(owner_key).second) {
                    return fail_error(ErrorDomain::State, ErrorCode::DeviceAlreadyOwned,
                                      "device already owned by this process",
                                      "Disconnect the existing Hand instance owning this adapter/node",
                                      0, false, false, "connect");
                }
                owns_device = true;
            }
            interface = name;
            options = requested;
            node = id;
            closing = false;
            connecting = true;
            worker_exit = false;
            ordinary_busy = true;
            auto job = std::make_shared<Job>();
            job->token = ++generation;
            connect_token = job->token;
            job->urgent = false;
            job->call = [this, ota_only](auto token) { return open_device(token, ota_only); };
            result = job->result.get_future();
            queue.push_back(job);
            try {
                worker = std::thread([this] { run(); });
            } catch (...) {
                queue.clear();
                ordinary_busy = false;
                connecting = false;
                cleanup();
                return fail_error(ErrorDomain::Internal, ErrorCode::InternalError,
                                  "cannot start control worker", {}, 0, false, false, "connect");
            }
        }
        queue_cv.notify_one();
        const bool ok = result.get();
        if (!ok) disconnect(connect_token);
        return ok;
    }
    bool healthy(const Snapshot& value, int id = 0) {
        if (session.receive_failed() || value.quality == StateQuality::LinkLost) {
            (void)record_transport_failure(
                ErrorCode::TransportReceiveFailed,
                "CAN link lost or receive failed",
                "Check cable/USB connection and reconnect");
            return false;
        }
        if (value.quality == StateQuality::Uninitialized) {
            return fail_error(ErrorDomain::StaleFeedback, ErrorCode::FeedbackMissing,
                              "feedback missing (no 0x50/0x5A frames received yet)",
                              "Wait for feedback frames or verify device communication",
                              0, true, false, "stale");
        }
        if (!value.state.feedback_valid) {
            return fail_error(ErrorDomain::StaleFeedback, ErrorCode::FeedbackStale,
                              "feedback missing/stale (100ms) or receive failed",
                              "Check CAN feedback cadence and link health",
                              static_cast<std::int64_t>(value.age_ms), true, false, "stale");
        }
        if (id > 0 && id <= 6) {
            if (value.state.fault_codes[id - 1]) {
                return fail_error(ErrorDomain::DeviceFault, ErrorCode::DeviceFaultActive,
                                  "device fault on axis " + std::to_string(id)
                                      + "; inspect get_state().fault_codes",
                                  "Inspect fault_codes and call clear_faults()",
                                  value.state.fault_codes[id - 1]);
            }
            return true;
        }
        for (int i = 0; i < 6; ++i) {
            if (value.state.fault_codes[i]) {
                return fail_error(ErrorDomain::DeviceFault, ErrorCode::DeviceFaultActive,
                                  "device fault on axis " + std::to_string(i + 1)
                                      + "; inspect get_state().fault_codes",
                                  "Inspect fault_codes and call clear_faults()",
                                  value.state.fault_codes[i]);
            }
        }
        return true;
    }
    static bool match_axes(const std::array<bool, 6>& values, int id, bool expected = true) {
        if (id > 0 && id <= 6) return values[id - 1] == expected;
        return std::all_of(values.begin(), values.end(), [expected](bool v) { return v == expected; });
    }
    static bool any_target_axis(const std::array<bool, 6>& values, int id) {
        if (id > 0 && id <= 6) return values[id - 1];
        return std::any_of(values.begin(), values.end(), [](bool v) { return v; });
    }
    static int first_target_fault(const std::array<int, 6>& faults, int id) {
        if (id > 0 && id <= 6) return faults[id - 1];
        for (int f : faults) {
            if (f != 0) return f;
        }
        return 0;
    }
    // Waits run on the control worker, but priority submissions invalidate token
    // and wake this condition variable immediately, before their own job runs.
    bool confirm(std::uint64_t token, std::uint64_t baseline,
                 const std::function<bool(const Snapshot&)>& predicate,
                 bool initializing = false,
                 std::chrono::milliseconds timeout = 500ms) {
        const auto deadline = Clock::now() + timeout;
        while (!cancelled(token) && Clock::now() < deadline) {
            auto value = snapshot(initializing);
            if (value.state.feedback_valid && value.sequence[1] > baseline && predicate(value)) return true;
            if (session.receive_failed()) return false;
            session.wait_for_status(value.sequence[1], deadline, [&] { return cancelled(token); });
        }
        return false;
    }
    // mode: 0=enable, 1=disable, 2=stop; id: 0=all axes, 1..6=single axis.
    bool action(int mode, int id, std::uint64_t token, int attempts = 30,
                std::chrono::milliseconds confirm_timeout = 500ms) {
        const char* event_name = mode == 0 ? "enable" : mode == 1 ? "disable" : "stop";
        auto matches = [mode, id](const Snapshot& value) {
            if (mode == 2) return match_axes(value.stopped, id, true);
            return match_axes(value.state.enabled, id, mode == 0);
        };
        auto value = snapshot();
        if (session.receive_failed()) {
            (void)record_transport_failure(
                ErrorCode::TransportReceiveFailed,
                "receive transport failed; aborting action",
                "Check cable/USB connection and reconnect",
                false, event_name);
            return false;
        }
        if (mode == 0 && !healthy(value, id)) return false;
        if (value.state.feedback_valid && matches(value)) {
            record_event(event_name, std::string(event_name) + " already satisfied");
            return true;
        }
        // Avoid multi-second retry stalls when the hand is already silent/powered off (>100ms).
        if (!value.state.feedback_valid && mode != 0) {
            attempts = std::min(attempts, 1);
            confirm_timeout = std::min(confirm_timeout, 150ms);
        }
        if (mode == 0) {
            if (!match_axes(value.stopped, id, true)) {
                return fail_error(ErrorDomain::State, ErrorCode::WrongLifecycleState,
                                  "enable requires stationary axes before changing mode",
                                  "Call stop() first and verify axes are stationary",
                                  0, false, false, "enable");
            }
            if (!command("set_control_mode", [&] { return session.set_control_mode(id, Session::Position); }))
                return false;
        }
        for (int attempt = 1; attempt <= attempts && !cancelled(token) && !session.receive_failed(); ++attempt) {
            const auto baseline = snapshot().sequence[1];
            const bool sent = mode == 2
                ? command("stop_motors", [&] { return session.stop_motors(id); })
                : command("set_enable", [&] { return session.set_enable(id, mode == 0 ? 1 : 0); });
            if (session.receive_failed()) break;
            if (sent && confirm(token, baseline, matches, false, confirm_timeout)) {
                record_event(event_name, std::string(event_name) + " confirmed (axis=" + std::to_string(id) + ")");
                return true;
            }
            if (!sent && attempt < attempts && !pause(token, 100ms)) break;
        }
        if (cancelled(token)) {
            return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                              std::string(event_name) + " cancelled",
                              {}, 0, false, false, event_name);
        }
        if (session.receive_failed()) {
            (void)record_transport_failure(
                ErrorCode::TransportReceiveFailed,
                (std::string(event_name) + " aborted by transport receive failure").c_str(),
                "Check cable/USB connection and reconnect",
                false, event_name);
            return false;
        }
        return fail_error(ErrorDomain::Timeout, ErrorCode::TimeoutConfirm,
                          std::string(event_name) + " not confirmed/cancelled",
                          "Check device power, feedback stream, and fault status",
                          0, true, false, event_name);
    }
    bool home(int id, std::uint64_t token) {
        ScopedFlag homing_guard(homing_active);
        session.track_home(true);
        struct TrackingGuard {
            Impl* self;
            ~TrackingGuard() { self->session.track_home(false); }
        } guard{this};
        if (cancelled(token)) {
            return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                              "home cancelled before start", {}, 0, false, false, "home");
        }
        record_event("home", "starting home sequence (axis=" + std::to_string(id) + ")");
        // A send failure can still be partial: keep observing before retrying.
        command("home_motors", [&] { return session.home_motors(id); });
        int attempts = 1;
        const auto deadline = Clock::now() + 60s;
        auto retry_at = Clock::now() + 1s;
        while (!cancelled(token) && Clock::now() < deadline) {
            const auto value = snapshot();
            if (!healthy(value, id)) return false;
            if (!match_axes(value.state.enabled, id, true)) {
                return fail_error(ErrorDomain::State, ErrorCode::WrongLifecycleState,
                                  "home requires enabled axes",
                                  "Call enable() before home()",
                                  0, false, false, "home");
            }
            if (match_axes(value.observed_home, id, true) && match_axes(value.state.homed, id, true)
                && match_axes(value.stopped, id, true)) {
                bool sent_all = true;
                for (int attempt = 0; attempt < 30; ++attempt) {
                    const auto current = snapshot();
                    if (cancelled(token)) {
                        return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                          "home cancelled while restoring position mode",
                                          {}, 0, false, false, "home");
                    }
                    if (!healthy(current, id) || !match_axes(current.state.enabled, id, true)
                        || !match_axes(current.state.homed, id, true)) {
                        return fail_error(ErrorDomain::State, ErrorCode::WrongLifecycleState,
                                          "axis left homed/enabled state while restoring position mode",
                                          "Inspect state and retry home()",
                                          0, false, false, "home");
                    }
                    const bool sent = command("restore position mode", [&] {
                        return session.set_control_mode(id, Session::Position);
                    });
                    sent_all = sent && sent_all;
                    if (attempt < 29 && !pause(token, 20ms)) {
                        return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                          "home cancelled while restoring position mode",
                                          {}, 0, false, false, "home");
                    }
                }
                if (!cancelled(token) && sent_all) {
                    record_event("home", "home completed (axis=" + std::to_string(id) + ")");
                    return true;
                }
                return false;
            }
            if (Clock::now() >= retry_at && !match_axes(value.observed_home, id, true)) {
                if (cancelled(token)) {
                    return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                      "home cancelled", {}, 0, false, false, "home");
                }
                if (match_axes(snapshot().observed_home, id, true)) continue;
                if (attempts >= 30) {
                    return fail_error(ErrorDomain::Timeout, ErrorCode::TimeoutHome,
                                      "home start not observed after 30 attempts",
                                      "Verify motors are enabled and mechanically unobstructed",
                                      0, true, false, "home");
                }
                ++attempts;
                command("home_motors retry", [&] { return session.home_motors(id); });
                retry_at = Clock::now() + 1s;
            }
            pause(token, 10ms);
        }
        if (cancelled(token)) {
            return fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                              "home cancelled; physical stop is not implied",
                              {}, 0, false, false, "home");
        }
        return fail_error(ErrorDomain::Timeout, ErrorCode::TimeoutHome,
                          "home timed out; physical stop is not implied",
                          "Check mechanical travel and issue stop() if needed",
                          0, true, false, "home");
    }
    bool parameter(int kind, int id, int value, std::uint64_t token) {
        const int first = (kind == 2 || id == 0) ? 1 : id;
        const int last = kind == 2 ? 1 : (id == 0 ? 6 : id);
        for (int attempt = 0; attempt < 30 && !cancelled(token); ++attempt) {
            bool ok = command("set parameter", [&] {
                if (kind == 0) return session.set_position_velocity(id, value);
                if (kind == 1) return session.set_max_current(id, value);
                return session.set_safe_current_enable(value);
            });
            if (kind < 2) ok = command("apply_motion_params", [&] { return session.apply_motion_params(); }) && ok;
            for (int axis = first; axis <= last; ++axis) {
                int cached = -1;
                const int rc = kind == 0 ? session.get_position_velocity(axis, &cached)
                    : kind == 1 ? session.get_max_current(axis, &cached) : session.get_safe_current_enable(&cached);
                ok = check(rc, "get parameter cache") && cached == value && ok;
            }
            if (ok && !cancelled(token)) return true;
            if (attempt < 29) pause(token, 20ms);
        }
        return fail_error(ErrorDomain::Timeout, ErrorCode::TimeoutConfirm,
                          "parameter cache confirmation failed/cancelled",
                          "Verify connection and retry setting motion parameters",
                          0, true);
    }

    CommandResult make_rejected_result(std::uint64_t req_id,
                                       std::uint64_t start_ns,
                                       SdkError err) const {
        CommandResult res{};
        res.request_id = req_id;
        res.sent_timestamp_ns = start_ns;
        res.completed_timestamp_ns = detail::steady_now_ns();
        res.elapsed_ms = elapsed_ms_u32(start_ns, res.completed_timestamp_ns);
        res.status = CommandStatus::Rejected;
        res.accepted = false;
        res.acked = false;
        res.reached = false;
        res.max_position_error = 0;
        res.error = std::move(err);
        return res;
    }

    CommandResult execute_motion_and_wait(int axis_id,
                                          const std::array<int, 6>& targets,
                                          bool dispatch_move,
                                          const MotionOptions& mopts) {
        const std::uint64_t req_id = next_request_id.fetch_add(1u, std::memory_order_relaxed);
        const std::uint64_t start_ns = detail::steady_now_ns();

        if (mopts.timeout_ms < 0 || mopts.position_tolerance < 0 || mopts.poll_interval_ms <= 0) {
            return make_rejected_result(
                req_id, start_ns,
                record_error(ErrorDomain::Argument, ErrorCode::InvalidOptions,
                             "invalid MotionOptions (timeout_ms >= 0, position_tolerance >= 0, poll_interval_ms > 0)",
                             "Provide valid MotionOptions values", 0, false, false, "move"));
        }

        const std::uint64_t start_cancel_epoch = cancel_epoch.load(std::memory_order_acquire);

        CommandResult out{};
        out.request_id = req_id;
        out.sent_timestamp_ns = start_ns;
        out.status = CommandStatus::Rejected;
        bool job_executed = false;

        const bool submitted_ok = submit([&](std::uint64_t token) -> bool {
            job_executed = true;
            auto finalize = [&] {
                out.completed_timestamp_ns = detail::steady_now_ns();
                out.elapsed_ms = elapsed_ms_u32(out.sent_timestamp_ns, out.completed_timestamp_ns);
            };
            auto compute_max_err = [&](const Snapshot& s) -> int {
                int max_err = 0;
                for (int i = 0; i < 6; ++i) {
                    if (axis_id == 0 || i == axis_id - 1) {
                        max_err = std::max(max_err, std::abs(s.state.positions[i] - targets[i]));
                    }
                }
                return max_err;
            };
            auto target_pos_reached = [&](const Snapshot& s) -> bool {
                for (int i = 0; i < 6; ++i) {
                    if (axis_id == 0 || i == axis_id - 1) {
                        if (!s.state.position_reached[i]) return false;
                    }
                }
                return true;
            };

            const auto pre = snapshot();
            if (session.receive_failed() || pre.quality == StateQuality::LinkLost) {
                out.status = CommandStatus::Rejected;
                out.error = record_transport_failure(
                    ErrorCode::TransportReceiveFailed,
                    "cannot execute motion: CAN link lost",
                    "Check cable/USB connection and reconnect",
                    false, "move");
                finalize();
                return false;
            }
            if (pre.quality == StateQuality::Uninitialized) {
                out.status = CommandStatus::Rejected;
                out.error = record_error(
                    ErrorDomain::StaleFeedback, ErrorCode::FeedbackMissing,
                    "cannot execute motion: feedback missing",
                    "Wait for valid 0x50/0x5A feedback frames",
                    0, true, false, "stale");
                finalize();
                return false;
            }
            if (pre.quality == StateQuality::Stale || !pre.state.feedback_valid) {
                out.status = CommandStatus::Rejected;
                out.error = record_error(
                    ErrorDomain::StaleFeedback, ErrorCode::FeedbackStale,
                    "cannot execute motion: feedback is stale",
                    "Verify CAN feedback cadence (<100ms)",
                    static_cast<std::int64_t>(pre.age_ms), true, false, "stale");
                finalize();
                return false;
            }
            if (any_target_axis(pre.emergency_stopped, axis_id)) {
                out.status = CommandStatus::Rejected;
                out.error = record_error(
                    ErrorDomain::State, ErrorCode::EstopActive,
                    "cannot execute motion: E-Stop is active on target axis",
                    "Call clear_estop() explicitly before resuming motion",
                    0, false, false, "estop");
                finalize();
                return false;
            }
            if (const int fault = first_target_fault(pre.state.fault_codes, axis_id); fault != 0) {
                out.status = CommandStatus::Rejected;
                out.error = record_error(
                    ErrorDomain::DeviceFault, ErrorCode::DeviceFaultActive,
                    "cannot execute motion: device fault active on target axis",
                    "Inspect fault_codes and call clear_faults()",
                    fault, false, false, "move");
                finalize();
                return false;
            }

            const auto baseline_seq = pre.sequence;

            if (dispatch_move) {
                const auto before_errors = session.send_errors();
                if (axis_id == 0) {
                    for (int j = 0; j < 6; ++j) {
                        const int rc = session.set_target_position(j + 1, targets[j]);
                        if (rc != 0) {
                            out.status = CommandStatus::Rejected;
                            out.error = record_session_rc(rc, "set_target_position");
                            finalize();
                            return false;
                        }
                    }
                } else {
                    const int rc = session.set_target_position(axis_id, targets[axis_id - 1]);
                    if (rc != 0) {
                        out.status = CommandStatus::Rejected;
                        out.error = record_session_rc(rc, "set_target_position");
                        finalize();
                        return false;
                    }
                }
                const int move_rc = session.move_motors(axis_id);
                if (move_rc != 0) {
                    out.status = CommandStatus::Rejected;
                    out.error = record_session_rc(move_rc, "move_motors");
                    finalize();
                    return false;
                }
                if (before_errors != session.send_errors()) {
                    out.status = CommandStatus::Rejected;
                    out.error = record_transport_failure(
                        ErrorCode::TransportSendFailed,
                        "motion dispatch encountered transport send error",
                        "Check CAN bus state and adapter health",
                        true, "move");
                    finalize();
                    return false;
                }
                out.sent_timestamp_ns = detail::steady_now_ns();
                out.accepted = true;
                out.status = CommandStatus::Accepted;
                record_event("move", "dispatched motion request_id=" + std::to_string(req_id));
            } else {
                out.accepted = true;
                out.status = CommandStatus::Running;
            }

            ScopedFlag moving_guard(motion_active);
            const auto deadline = Clock::now() + std::chrono::milliseconds(mopts.timeout_ms);
            const auto poll_step = std::chrono::milliseconds(mopts.poll_interval_ms);
            const auto is_interrupted = [&] {
                return cancelled(token)
                    || cancel_epoch.load(std::memory_order_acquire) != start_cancel_epoch;
            };

            for (;;) {
                if (cancel_epoch.load(std::memory_order_acquire) != start_cancel_epoch) {
                    out.status = CommandStatus::Cancelled;
                    out.error = record_error(
                        ErrorDomain::Internal, ErrorCode::Cancelled,
                        "motion cancelled by cancel_motion()",
                        {}, 0, false, false, "move");
                    finalize();
                    return false;
                }
                if (cancelled(token)) {
                    if (closing.load()) {
                        out.status = CommandStatus::Cancelled;
                        out.error = record_error(
                            ErrorDomain::State, ErrorCode::NotConnected,
                            "motion cancelled by disconnect()",
                            {}, 0, false, false, "move");
                    } else {
                        out.status = CommandStatus::Stopped;
                        out.error = record_error(
                            ErrorDomain::State, ErrorCode::Cancelled,
                            "motion stopped by urgent command",
                            {}, 0, false, true, "stop");
                    }
                    finalize();
                    return false;
                }

                const auto cur = snapshot();
                out.max_position_error = compute_max_err(cur);
                if (cur.sequence[0] > baseline_seq[0] || cur.sequence[1] > baseline_seq[1]) {
                    out.acked = true;
                    if (out.status == CommandStatus::Accepted) {
                        out.status = CommandStatus::Running;
                    }
                }

                if (session.receive_failed() || cur.quality == StateQuality::LinkLost) {
                    out.status = CommandStatus::Fault;
                    out.error = record_transport_failure(
                        ErrorCode::TransportReceiveFailed,
                        "CAN link lost during motion",
                        "Check cable/USB connection and reconnect",
                        false, "move");
                    finalize();
                    return false;
                }
                if (any_target_axis(cur.emergency_stopped, axis_id)) {
                    out.status = CommandStatus::Stopped;
                    out.error = record_error(
                        ErrorDomain::State, ErrorCode::EstopActive,
                        "E-Stop became active during motion",
                        "Call clear_estop() explicitly before resuming motion",
                        0, false, true, "estop");
                    finalize();
                    return false;
                }
                if (const int fault = first_target_fault(cur.state.fault_codes, axis_id); fault != 0) {
                    out.status = CommandStatus::Fault;
                    out.error = record_error(
                        ErrorDomain::DeviceFault, ErrorCode::DeviceFaultActive,
                        "device fault occurred during motion",
                        "Inspect fault_codes and call clear_faults()",
                        fault, false, false, "move");
                    finalize();
                    return false;
                }

                // Never satisfy reach from stale/uninitialized/fault/link-lost snapshots.
                if (cur.quality == StateQuality::Ok && cur.state.feedback_valid) {
                    const bool within_tol = out.max_position_error <= mopts.position_tolerance;
                    const bool bit_ok = !mopts.require_position_reached_bit || target_pos_reached(cur);
                    if (within_tol && bit_ok) {
                        out.acked = true;
                        out.reached = true;
                        out.status = CommandStatus::Reached;
                        out.error = {};
                        finalize();
                        record_event("move",
                                     "motion reached request_id=" + std::to_string(req_id)
                                         + " err=" + std::to_string(out.max_position_error));
                        return true;
                    }
                }

                const auto now = Clock::now();
                if (now >= deadline) {
                    out.status = CommandStatus::Timeout;
                    if (cur.quality == StateQuality::Stale || !cur.state.feedback_valid) {
                        out.error = record_error(
                            ErrorDomain::StaleFeedback, ErrorCode::FeedbackStale,
                            "motion timed out with stale feedback",
                            "Check CAN feedback cadence and link health",
                            static_cast<std::int64_t>(cur.age_ms), true, false, "stale");
                    } else {
                        out.error = record_error(
                            ErrorDomain::Timeout, ErrorCode::TimeoutMotion,
                            "motion did not reach target within timeout",
                            "Increase timeout_ms, check speed/current limits, or inspect obstruction",
                            out.max_position_error, true, false, "move");
                    }
                    finalize();
                    return false;
                }

                const auto step_deadline = std::min(deadline, now + poll_step);
                session.wait_for_feedback_or_timeout(cur.sequence, step_deadline, is_interrupted);
            }
        });

        if (!job_executed) {
            // submit() rejected before running the lambda (NotConnected / Busy / cancelled before execution).
            return make_rejected_result(req_id, start_ns, get_last_error());
        }
        (void)submitted_ok;
        return out;
    }
};

Hand::Hand() : impl_(std::make_unique<Impl>()) {}
Hand::~Hand() = default;

bool Hand::connect(const std::string& name, int id) {
    ConnectionOptions options;
    options.interface = name;
    options.node_id = id;
    return connect(options);
}
bool Hand::connect(const ConnectionOptions& options) { return impl_->connect(options, false); }
bool Hand::connect_ota(const ConnectionOptions& options) { return impl_->connect(options, true); }
void Hand::disconnect() { impl_->disconnect(); }
bool Hand::is_connected() const { return impl_->connected && !impl_->closing; }
HandState Hand::get_state() const { return impl_->snapshot().state; }

StateSnapshot Hand::get_state_snapshot() const {
    const auto internal = impl_->snapshot();
    StateSnapshot out{};
    out.state = internal.state;
    out.quality = internal.quality;
    out.timestamp_ns = internal.timestamp_ns;
    out.frame_seq = internal.sequence[0];
    out.status_frame_seq = internal.sequence[1];
    out.age_ms = internal.age_ms;
    out.stopped = internal.stopped;
    out.emergency_stopped = internal.emergency_stopped;
    out.temperatures_c.fill(0.0f);
    out.temperature_valid = false;
    return out;
}

LifecycleState Hand::get_lifecycle_state() const {
    if (impl_->closing.load()) return LifecycleState::Disconnecting;
    if (impl_->connecting.load()) return LifecycleState::Connecting;
    if (!impl_->connected.load()) return LifecycleState::Disconnected;

    const auto snap = impl_->snapshot();
    if (impl_->session.receive_failed() || snap.quality == StateQuality::LinkLost) {
        return LifecycleState::LinkLost;
    }
    if (std::any_of(snap.emergency_stopped.begin(), snap.emergency_stopped.end(),
                    [](bool v) { return v; })) {
        return LifecycleState::Estop;
    }
    if (std::any_of(snap.state.fault_codes.begin(), snap.state.fault_codes.end(),
                    [](int f) { return f != 0; })) {
        return LifecycleState::Fault;
    }
    if (impl_->homing_active.load()) {
        return LifecycleState::Homing;
    }
    const bool any_enabled = std::any_of(snap.state.enabled.begin(), snap.state.enabled.end(),
                                         [](bool v) { return v; });
    if (!any_enabled) {
        return LifecycleState::ConnectedDisabled;
    }
    const bool any_moving = snap.sequence[1] > 0
        && std::any_of(snap.stopped.begin(), snap.stopped.end(), [](bool v) { return !v; });
    if (impl_->motion_active.load() || any_moving) {
        return LifecycleState::Moving;
    }
    return LifecycleState::EnabledIdle;
}

SdkError Hand::get_last_error() const {
    return impl_->get_last_error();
}

std::vector<HandSample> Hand::drain_feedback_samples() { return impl_->session.drain_feedback_samples(); }

bool Hand::set_feedback_divider(int divider) {
    if (divider < 1 || divider > 255) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                 "feedback divider must be in 1..255");
    }
    return impl_->submit([this, divider](auto token) {
        const auto div = static_cast<std::uint8_t>(divider);
        for (int attempt = 0; attempt < 3; ++attempt) {
            if (impl_->cancelled(token) || impl_->session.receive_failed()) return false;
            if (!impl_->command("set_feedback_divider", [&] { return impl_->session.configure_feedback(div); }))
                return false;
            if (attempt < 2 && !impl_->pause(token, 5ms)) return false;
        }
        impl_->options.feedback_divider = divider;
        return !impl_->cancelled(token);
    });
}
int Hand::get_feedback_divider() const { return impl_->session.feedback_divider(); }
bool Hand::resend_config() {
    return impl_->submit([this](auto token) { return impl_->configure_feedback(token); });
}

bool Hand::enable(int id) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)");
    }
    return impl_->submit([this, id](auto token) { return impl_->action(0, id, token); });
}
bool Hand::disable(int id) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)");
    }
    return impl_->submit([this, id](auto token) { return impl_->action(1, id, token); }, true);
}
bool Hand::clear_faults(int id) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)");
    }
    return impl_->submit([this, id](auto token) {
        return !impl_->cancelled(token) && impl_->command("set_clear_alarm", [&] {
            return impl_->session.set_clear_alarm(id);
        });
    });
}
bool Hand::stop(int id) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)");
    }
    return impl_->submit([this, id](auto token) { return impl_->action(2, id, token); }, true);
}
bool Hand::prepare_disconnect() {
    return impl_->submit([this](auto token) {
        if (impl_->session.receive_failed() || !impl_->snapshot().state.feedback_valid) {
            return impl_->fail_error(ErrorDomain::StaleFeedback, ErrorCode::FeedbackStale,
                                     "hand link lost/unresponsive; skipping disconnect stop/disable wait",
                                     {}, 0, false, false, "disconnect");
        }
        const bool stopped = impl_->action(2, 0, token, 1, 200ms);
        const bool disabled = impl_->action(1, 0, token, 1, 200ms);
        return stopped && disabled;
    }, true);
}

bool Hand::estop(int id) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)", {}, 0, false, false, "estop");
    }
    return impl_->submit([this, id](auto token) {
        if (impl_->cancelled(token)) {
            return impl_->fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                     "estop cancelled before transmission",
                                     {}, 0, false, false, "estop");
        }
        if (impl_->session.receive_failed()) {
            (void)impl_->record_transport_failure(
                ErrorCode::TransportReceiveFailed,
                "CAN transport receive failed before estop",
                "Check cable/USB connection and remove power if needed",
                false, "estop");
            return false;
        }
        const bool ok = impl_->command("estop_motors", [&] {
            return impl_->session.estop_motors(id);
        });
        if (ok) {
            impl_->record_event("estop",
                                "emergency stop dispatched (axis=" + std::to_string(id) + ")",
                                true);
        }
        return ok;
    }, true);
}

bool Hand::clear_estop(int id) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)", {}, 0, false, false, "clear_estop");
    }
    return impl_->submit([this, id](auto token) {
        if (impl_->cancelled(token)) {
            return impl_->fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                     "clear_estop cancelled", {}, 0, false, false, "clear_estop");
        }
        if (impl_->session.receive_failed()) {
            (void)impl_->record_transport_failure(
                ErrorCode::TransportReceiveFailed,
                "CAN transport receive failed before clear_estop",
                "Check cable/USB connection and reconnect",
                false, "clear_estop");
            return false;
        }
        const auto before = impl_->snapshot();
        const bool was_estoppable = before.state.feedback_valid
            && Impl::any_target_axis(before.emergency_stopped, id);
        if (!impl_->command("clear_estop", [&] { return impl_->session.clear_estop(id); })) {
            return false;
        }
        if (was_estoppable) {
            const bool cleared = impl_->confirm(
                token, before.sequence[1],
                [id](const Snapshot& v) { return Impl::match_axes(v.emergency_stopped, id, false); },
                false, 500ms);
            if (!cleared) {
                if (impl_->cancelled(token)) {
                    return impl_->fail_error(ErrorDomain::Internal, ErrorCode::Cancelled,
                                             "clear_estop confirmation cancelled",
                                             {}, 0, false, false, "clear_estop");
                }
                return impl_->fail_error(ErrorDomain::Timeout, ErrorCode::TimeoutConfirm,
                                         "E-Stop clear was not confirmed by device feedback",
                                         "Check hardware E-Stop / fault state and retry clear_estop()",
                                         0, true, false, "clear_estop");
            }
        }
        impl_->record_event("clear_estop",
                            "E-Stop explicitly cleared (axis=" + std::to_string(id) + ")");
        return true;
    });
}

bool Hand::home(int id) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)");
    }
    return impl_->submit([this, id](auto token) { return impl_->home(id, token); });
}

bool Hand::set_positions(const std::array<int, 6>& positions) {
    for (int value : positions) {
        if (value < 0 || value > 10000) {
            return impl_->fail_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                     "position outside 0..10000");
        }
    }
    return impl_->submit([this, positions](auto token) {
        for (int j = 0; j < 6; ++j) {
            if (impl_->cancelled(token) || !impl_->command("set_target_position", [&] {
                return impl_->session.set_target_position(j + 1, positions[j]);
            })) return false;
        }
        return !impl_->cancelled(token) && impl_->command("move_motors", [&] {
            return impl_->session.move_motors(0);
        });
    });
}
bool Hand::set_position(int id, int position) {
    if (id < 1 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 1..6)");
    }
    if (position < 0 || position > 10000) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                 "position outside 0..10000");
    }
    return impl_->submit([this, id, position](auto token) {
        return impl_->command("set_target_position", [&] { return impl_->session.set_target_position(id, position); })
            && !impl_->cancelled(token) && impl_->command("move_motors", [&] {
                return impl_->session.move_motors(id);
            });
    });
}
bool Hand::set_angles(const std::array<float, 6>& angles) {
    for (int j = 0; j < 6; ++j) {
        float min_a = 0.0f, max_a = 0.0f;
        if (impl_->session.get_limit_target_angle(j + 1, &min_a, &max_a) != 0
            || !std::isfinite(angles[j]) || angles[j] < min_a || angles[j] > max_a) {
            return impl_->fail_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                     "angle outside axis limits");
        }
    }
    return impl_->submit([this, angles](auto token) {
        for (int j = 0; j < 6; ++j) {
            if (impl_->cancelled(token) || !impl_->command("set_target_angle", [&] {
                return impl_->session.set_target_angle(j + 1, angles[j]);
            })) return false;
        }
        return !impl_->cancelled(token) && impl_->command("move_motors", [&] {
            return impl_->session.move_motors(0);
        });
    });
}
bool Hand::set_angle(int id, float angle) {
    if (id < 1 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 1..6)");
    }
    float min_a = 0.0f, max_a = 0.0f;
    if (impl_->session.get_limit_target_angle(id, &min_a, &max_a) != 0
        || !std::isfinite(angle) || angle < min_a || angle > max_a) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                 "angle outside axis limits");
    }
    return impl_->submit([this, id, angle](auto token) {
        return impl_->command("set_target_angle", [&] { return impl_->session.set_target_angle(id, angle); })
            && !impl_->cancelled(token) && impl_->command("move_motors", [&] {
                return impl_->session.move_motors(id);
            });
    });
}
bool Hand::set_target_position(int id, int position) {
    if (id < 1 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 1..6)");
    }
    if (position < 0 || position > 10000) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                 "position outside 0..10000");
    }
    return impl_->submit([this, id, position](auto token) {
        return !impl_->cancelled(token) && impl_->command("set_target_position", [&] {
            return impl_->session.set_target_position(id, position);
        });
    });
}
bool Hand::set_target_angle(int id, float angle) {
    if (id < 1 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 1..6)");
    }
    float min_a = 0.0f, max_a = 0.0f;
    if (impl_->session.get_limit_target_angle(id, &min_a, &max_a) != 0
        || !std::isfinite(angle) || angle < min_a || angle > max_a) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                 "angle outside axis limits");
    }
    return impl_->submit([this, id, angle](auto token) {
        return !impl_->cancelled(token) && impl_->command("set_target_angle", [&] {
            return impl_->session.set_target_angle(id, angle);
        });
    });
}
bool Hand::move_motors(int id) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)");
    }
    return impl_->submit([this, id](auto token) {
        return !impl_->cancelled(token) && impl_->command("move_motors", [&] {
            return impl_->session.move_motors(id);
        });
    });
}

CommandResult Hand::move_positions_and_wait(const std::array<int, 6>& positions,
                                            const MotionOptions& options) {
    for (int value : positions) {
        if (value < 0 || value > 10000) {
            const auto req_id = impl_->next_request_id.fetch_add(1u, std::memory_order_relaxed);
            const auto start_ns = detail::steady_now_ns();
            return impl_->make_rejected_result(
                req_id, start_ns,
                impl_->record_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                    "target position outside 0..10000",
                                    "Clamp positions to 0..10000", value, false, false, "move"));
        }
    }
    return impl_->execute_motion_and_wait(0, positions, true, options);
}

CommandResult Hand::move_position_and_wait(int id, int position,
                                           const MotionOptions& options) {
    if (id < 1 || id > 6) {
        const auto req_id = impl_->next_request_id.fetch_add(1u, std::memory_order_relaxed);
        const auto start_ns = detail::steady_now_ns();
        return impl_->make_rejected_result(
            req_id, start_ns,
            impl_->record_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                "invalid axis (expected 1..6)", {}, id, false, false, "move"));
    }
    if (position < 0 || position > 10000) {
        const auto req_id = impl_->next_request_id.fetch_add(1u, std::memory_order_relaxed);
        const auto start_ns = detail::steady_now_ns();
        return impl_->make_rejected_result(
            req_id, start_ns,
            impl_->record_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                "target position outside 0..10000",
                                "Clamp position to 0..10000", position, false, false, "move"));
    }
    std::array<int, 6> targets{};
    targets[id - 1] = position;
    return impl_->execute_motion_and_wait(id, targets, true, options);
}

CommandResult Hand::move_angles_and_wait(const std::array<float, 6>& angles,
                                         const MotionOptions& options) {
    std::array<int, 6> targets{};
    for (int j = 0; j < 6; ++j) {
        float min_a = 0.0f, max_a = 0.0f;
        if (impl_->session.get_limit_target_angle(j + 1, &min_a, &max_a) != 0
            || !std::isfinite(angles[j]) || angles[j] < min_a || angles[j] > max_a
            || impl_->session.position_from_angle(j + 1, angles[j], &targets[j]) != 0) {
            const auto req_id = impl_->next_request_id.fetch_add(1u, std::memory_order_relaxed);
            const auto start_ns = detail::steady_now_ns();
            return impl_->make_rejected_result(
                req_id, start_ns,
                impl_->record_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                    "target angle outside axis limits",
                                    "Query get_joint_specs() or get_angle_limits() for valid range",
                                    j + 1, false, false, "move"));
        }
    }
    return impl_->execute_motion_and_wait(0, targets, true, options);
}

CommandResult Hand::move_angle_and_wait(int id, float angle,
                                        const MotionOptions& options) {
    if (id < 1 || id > 6) {
        const auto req_id = impl_->next_request_id.fetch_add(1u, std::memory_order_relaxed);
        const auto start_ns = detail::steady_now_ns();
        return impl_->make_rejected_result(
            req_id, start_ns,
            impl_->record_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                "invalid axis (expected 1..6)", {}, id, false, false, "move"));
    }
    float min_a = 0.0f, max_a = 0.0f;
    int pos = 0;
    if (impl_->session.get_limit_target_angle(id, &min_a, &max_a) != 0
        || !std::isfinite(angle) || angle < min_a || angle > max_a
        || impl_->session.position_from_angle(id, angle, &pos) != 0) {
        const auto req_id = impl_->next_request_id.fetch_add(1u, std::memory_order_relaxed);
        const auto start_ns = detail::steady_now_ns();
        return impl_->make_rejected_result(
            req_id, start_ns,
            impl_->record_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                "target angle outside axis limits",
                                "Query get_joint_specs() or get_angle_limits() for valid range",
                                id, false, false, "move"));
    }
    std::array<int, 6> targets{};
    targets[id - 1] = pos;
    return impl_->execute_motion_and_wait(id, targets, true, options);
}

CommandResult Hand::wait_reached(const std::array<int, 6>& target_positions,
                                 const MotionOptions& options) {
    for (int value : target_positions) {
        if (value < 0 || value > 10000) {
            const auto req_id = impl_->next_request_id.fetch_add(1u, std::memory_order_relaxed);
            const auto start_ns = detail::steady_now_ns();
            return impl_->make_rejected_result(
                req_id, start_ns,
                impl_->record_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                    "target position outside 0..10000",
                                    "Clamp positions to 0..10000", value, false, false, "move"));
        }
    }
    return impl_->execute_motion_and_wait(0, target_positions, false, options);
}

bool Hand::cancel_motion() {
    if (!is_connected()) {
        return impl_->fail_error(ErrorDomain::State, ErrorCode::NotConnected,
                                 "NotConnected: cannot cancel motion");
    }
    impl_->cancel_epoch.fetch_add(1u, std::memory_order_acq_rel);
    impl_->session.notify_waiters();
    impl_->record_event("move", "motion cancellation requested");
    return true;
}

bool Hand::set_speed(int speed) {
    return set_position_velocity(0, speed);
}
bool Hand::set_current_limit(int current) {
    return set_max_current(0, current);
}
bool Hand::set_position_velocity(int id, int speed) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)");
    }
    if (speed <= 0) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                 "speed must be positive (stroke units/second)");
    }
    return impl_->submit([this, id, speed](auto token) { return impl_->parameter(0, id, speed, token); });
}
bool Hand::set_max_current(int id, int current) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)");
    }
    if (current < 0 || current > 3000) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::OutOfRange,
                                 "current limit outside 0..3000");
    }
    return impl_->submit([this, id, current](auto token) { return impl_->parameter(1, id, current, token); });
}
bool Hand::set_control_mode(int id, int mode) {
    if (id < 0 || id > 6) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidAxis,
                                 "invalid axis (expected 0..6)");
    }
    if (!get_capabilities().supports_control_mode(mode)) {
        return impl_->fail_error(ErrorDomain::Capability, ErrorCode::ControlModeUnsupported,
                                 "control mode unsupported by device capabilities",
                                 "Check get_capabilities().control_mode_mask (valid modes: 0..5)",
                                 mode);
    }
    return impl_->submit([this, id, mode](auto token) {
        return !impl_->cancelled(token) && impl_->command("set_control_mode", [&] {
            return impl_->session.set_control_mode(id, mode);
        });
    });
}
bool Hand::set_torque_reached_mode(bool stop_on_reached) {
    return impl_->submit([this, stop_on_reached](auto token) { return impl_->parameter(2, 0, stop_on_reached, token); });
}
bool Hand::apply_motion_params() {
    return impl_->submit([this](auto token) {
        return !impl_->cancelled(token) && impl_->command("apply_motion_params", [&] {
            return impl_->session.apply_motion_params();
        });
    });
}
bool Hand::set_safe_current_enable(bool enable) {
    return set_torque_reached_mode(enable);
}
std::optional<bool> Hand::get_safe_current_enable() {
    std::optional<bool> out;
    impl_->submit([this, &out](auto token) {
        if (impl_->cancelled(token)) return false;
        const auto res = impl_->session.read_sdo_raw(0x2017, 1, 200, [&] { return impl_->cancelled(token); });
        if (res.code == 0 && res.received && !res.aborted) {
            out = (res.value != 0);
            return true;
        }
        return false;
    });
    return out;
}

DeviceInfo Hand::get_device_info() const {
    std::lock_guard<std::mutex> lock(impl_->info_mutex);
    return impl_->device_info_;
}

Capabilities Hand::get_capabilities() const {
    std::lock_guard<std::mutex> lock(impl_->info_mutex);
    return impl_->device_info_.capabilities;
}

std::array<JointSpec, 6> Hand::get_joint_specs() const {
    return dh116s_joint_specs(get_device_info().direction);
}

std::array<JointSpec, 6> Hand::dh116s_joint_specs(HandDirection direction) {
    const std::string dir_suffix = direction == HandDirection::Left
        ? " (Left hand)"
        : (direction == HandDirection::Right ? " (Right hand)" : "");

    auto make_spec = [&](int axis_id,
                         const char* code,
                         const char* name_en,
                         const char* name_zh,
                         const char* positive_direction,
                         float angle_max_deg,
                         bool uses_quadratic_linkage,
                         int mechanical_dof_coupled,
                         const char* lr_mapping) {
        JointSpec s{};
        s.axis_id = axis_id;
        s.array_index = axis_id - 1;
        s.code = code;
        s.name_en = name_en;
        s.name_zh = name_zh;
        s.positive_direction = positive_direction;
        s.position_min = 0;
        s.position_max = 10000;
        s.position_zero = 0;
        s.position_unit = "stroke_0_10000";
        s.angle_min_deg = 0.0f;
        s.angle_max_deg = angle_max_deg;
        s.angle_zero_deg = 0.0f;
        s.angle_unit = "deg";
        s.default_velocity = 20000;
        s.min_velocity = 1;
        s.max_velocity = 30000;
        s.default_current_ma = 400;
        s.min_current_ma = 0;
        s.max_current_ma = 3000;
        s.uses_quadratic_linkage = uses_quadratic_linkage;
        s.mechanical_dof_coupled = mechanical_dof_coupled;
        s.left_right_mapping = std::string(lr_mapping) + dir_suffix;
        return s;
    };

    return {
        make_spec(1, "J1", "Thumb Abduction", "拇指旋转",
                  "abduction/opposition (0->10000)", 91.0f, false, 1,
                  "Symmetric stroke 0..10000; physical thumb orientation mirrored between Left and Right"),
        make_spec(2, "J2", "Thumb Flexion", "拇指弯曲",
                  "flexion (0->10000)", 59.0f, false, 2,
                  "Symmetric stroke 0..10000; CMC/MCP+IP coupled, physical thumb mirrored between Left and Right"),
        make_spec(3, "J3", "Index Flexion", "食指弯曲",
                  "flexion (0->10000)", 72.0f, true, 2,
                  "Symmetric stroke 0..10000; MCP+PIP coupled via quadratic linkage"),
        make_spec(4, "J4", "Middle Flexion", "中指弯曲",
                  "flexion (0->10000)", 72.0f, true, 2,
                  "Symmetric stroke 0..10000; MCP+PIP coupled via quadratic linkage"),
        make_spec(5, "J5", "Ring Flexion", "无名指弯曲",
                  "flexion (0->10000)", 72.0f, true, 2,
                  "Symmetric stroke 0..10000; MCP+PIP coupled via quadratic linkage"),
        make_spec(6, "J6", "Little Flexion", "小指弯曲",
                  "flexion (0->10000)", 74.0f, true, 2,
                  "Symmetric stroke 0..10000; MCP+PIP coupled via quadratic linkage")
    };
}

std::string Hand::build_support_bundle_json() const {
    const auto info = get_device_info();
    const auto snap = get_state_snapshot();
    const auto lifecycle = get_lifecycle_state();
    const auto err = get_last_error();
    const auto events = impl_->diagnostics_.snapshot();
    const auto support = backend_support_status(info.backend);
    return detail::build_support_bundle_json(
        build_info(), support, info, lifecycle, snap, err, events);
}

bool Hand::export_support_bundle(const std::string& output_path) const {
    if (output_path.empty()) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidArgument,
                                 "support bundle output_path must not be empty");
    }
    const std::string json = build_support_bundle_json();
    std::ofstream ofs(output_path, std::ios::out | std::ios::binary | std::ios::trunc);
    if (!ofs.is_open()) {
        return impl_->fail_error(ErrorDomain::Internal, ErrorCode::InternalError,
                                 "failed to open support bundle output file: " + output_path,
                                 "Verify target directory exists and is writable");
    }
    ofs.write(json.data(), static_cast<std::streamsize>(json.size()));
    ofs.flush();
    if (!ofs.good()) {
        return impl_->fail_error(ErrorDomain::Internal, ErrorCode::InternalError,
                                 "failed to write support bundle output file: " + output_path);
    }
    return true;
}

BuildInfo Hand::build_info() {
    BuildInfo info{};
    info.sdk_version = RPHAND_SDK_VERSION;
    info.git_commit = RPHAND_GIT_COMMIT;
    info.git_dirty = (RPHAND_GIT_DIRTY != 0);
    info.protocol_version = "rev13";
    info.target_os = RPHAND_TARGET_OS;
    info.target_arch = RPHAND_TARGET_ARCH;
    info.license = "GPL-3.0";
    return info;
}

BackendSupportStatus Hand::backend_support_status(Backend backend) {
    switch (backend) {
        case Backend::SocketCan: return BackendSupportStatus::OfficialBaseline;
        case Backend::GsUsbWinUsb: return BackendSupportStatus::ExperimentalVerified;
    }
    return BackendSupportStatus::Unsupported;
}

std::optional<int> Hand::get_hand_type() const {
    if (!is_connected()) return std::nullopt;
    int value = 0;
    if (impl_->session.get_hand_type(&value) != 0) return std::nullopt;
    return value;
}
std::optional<DofInfo> Hand::get_dof() const {
    if (!is_connected()) return std::nullopt;
    DofInfo info{};
    if (impl_->session.get_dof(&info.total, &info.active) != 0) return std::nullopt;
    return info;
}
std::optional<AngleLimits> Hand::get_angle_limits(int id) const {
    AngleLimits lim{};
    if (impl_->session.get_limit_target_angle(id, &lim.min_angle, &lim.max_angle) != 0)
        return std::nullopt;
    return lim;
}
std::optional<int> Hand::get_control_mode(int id) const {
    if (!is_connected()) return std::nullopt;
    int value = 0;
    if (impl_->session.get_control_mode(id, &value) != 0) return std::nullopt;
    return value;
}
std::optional<int> Hand::get_position_velocity(int id) const {
    if (!is_connected()) return std::nullopt;
    int value = 0;
    if (impl_->session.get_position_velocity(id, &value) != 0) return std::nullopt;
    return value;
}
std::optional<int> Hand::get_max_current(int id) const {
    if (!is_connected()) return std::nullopt;
    int value = 0;
    if (impl_->session.get_max_current(id, &value) != 0) return std::nullopt;
    return value;
}
SdoValue Hand::read_sdo(std::uint16_t index, std::uint8_t subindex, int timeout_ms) {
    SdoValue out{};
    if (timeout_ms <= 0) {
        (void)impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidArgument,
                                "read_sdo timeout_ms must be positive", {}, 0, false, false, "sdo");
        return out;
    }
    impl_->submit([this, index, subindex, timeout_ms, &out](auto token) {
        if (impl_->cancelled(token)) return false;
        const auto res = impl_->session.read_sdo_raw(index, subindex, timeout_ms, [&] { return impl_->cancelled(token); });
        if (res.code == 0 && res.received && !res.aborted) {
            out = {true, res.value, 0u};
            return true;
        }
        out = {false, 0u, res.aborted ? res.value : 0u};
        if (res.aborted) {
            (void)impl_->record_error(ErrorDomain::Protocol, ErrorCode::ProtocolSdoAborted,
                                      "SDO read aborted by device", {},
                                      static_cast<std::int64_t>(res.value), false, false, "sdo");
        } else if (res.code == Session::kRcTimeoutOrAbort) {
            (void)impl_->record_error(ErrorDomain::Timeout, ErrorCode::TimeoutSdo,
                                      "SDO read timed out", {}, 0, true, false, "sdo");
        } else if (res.code != 0) {
            (void)impl_->record_session_rc(res.code, "read_sdo");
        }
        return false;
    });
    return out;
}
SdoValue Hand::write_sdo(std::uint16_t index, std::uint8_t subindex, std::uint32_t value,
                         int byte_size, int timeout_ms) {
    SdoValue out{};
    if ((byte_size != 1 && byte_size != 2 && byte_size != 4) || timeout_ms <= 0) {
        (void)impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidArgument,
                                "write_sdo requires byte_size in {1, 2, 4} and positive timeout_ms",
                                {}, 0, false, false, "sdo");
        return out;
    }
    impl_->submit([this, index, subindex, value, byte_size, timeout_ms, &out](auto token) {
        if (impl_->cancelled(token)) return false;
        const auto res = impl_->session.write_sdo_raw(index, subindex, value, byte_size, timeout_ms,
                                                      [&] { return impl_->cancelled(token); });
        if (res.code == 0 && res.received && !res.aborted) {
            out = {true, value, 0u};
            return true;
        }
        out = {false, 0u, res.aborted ? res.value : 0u};
        if (res.aborted) {
            (void)impl_->record_error(ErrorDomain::Protocol, ErrorCode::ProtocolSdoAborted,
                                      "SDO write aborted by device", {},
                                      static_cast<std::int64_t>(res.value), false, false, "sdo");
        } else if (res.code == Session::kRcTimeoutOrAbort) {
            (void)impl_->record_error(ErrorDomain::Timeout, ErrorCode::TimeoutSdo,
                                      "SDO write timed out", {}, 0, true, false, "sdo");
        } else if (res.code != 0) {
            (void)impl_->record_session_rc(res.code, "write_sdo");
        }
        return false;
    });
    return out;
}
bool Hand::save_sdo() {
    return impl_->submit([this](auto token) {
        return !impl_->cancelled(token) && impl_->command("save_sdo", [&] {
            return impl_->session.save_sdo_eeprom();
        });
    });
}
std::optional<std::string> Hand::get_firmware_version() {
    const auto res = read_sdo(0x200e, 0x1e, 300);
    if (!res.ok || res.value == 0) return std::nullopt;
    const std::string fw = format_firmware_version(res.value);
    {
        std::lock_guard<std::mutex> lock(impl_->info_mutex);
        impl_->device_info_.firmware_version = fw;
    }
    return fw;
}
HandDirection Hand::get_hand_direction() {
    const auto res = read_sdo(0x2030, 0x05, 300);
    if (!res.ok) return HandDirection::Unknown;
    HandDirection dir = HandDirection::Unknown;
    if (res.value == 1u) dir = HandDirection::Right;
    else if (res.value == 2u) dir = HandDirection::Left;
    if (dir != HandDirection::Unknown) {
        std::lock_guard<std::mutex> lock(impl_->info_mutex);
        impl_->device_info_.direction = dir;
        if (impl_->device_info_.hardware_hand_type == 3) {
            impl_->device_info_.identity_verified = true;
        }
    }
    return dir;
}
std::optional<std::string> Hand::get_serial_number() {
    constexpr std::array<std::uint16_t, 6> kSnIndices{0x2030, 0x2070, 0x20b0, 0x20f0, 0x2130, 0x2170};
    std::array<std::uint32_t, 6> words{};
    bool any_nonzero = false;
    for (std::size_t i = 0; i < kSnIndices.size(); ++i) {
        const auto res = read_sdo(kSnIndices[i], 0x06, 300);
        if (!res.ok || res.value > 0xffffu) return std::nullopt;
        words[i] = res.value;
        any_nonzero = any_nonzero || (res.value != 0u);
    }
    if (!any_nonzero) return std::nullopt;
    const std::string sn = format_serial_words(words);
    {
        std::lock_guard<std::mutex> lock(impl_->info_mutex);
        impl_->device_info_.serial_number = sn;
    }
    return sn;
}
std::optional<int> Hand::get_can_node_id() {
    const auto res = read_sdo(0x201d, 0x11, 300);
    if (!res.ok || res.value < 1u || res.value > 127u) return std::nullopt;
    return static_cast<int>(res.value);
}
bool Hand::set_monitor_paused(bool paused) {
    if (!is_connected()) return false;
    impl_->session.set_monitor_paused(paused);
    return true;
}
bool Hand::is_monitor_paused() const {
    return impl_->session.is_monitor_paused();
}
bool Hand::is_receive_failed() const {
    return impl_->session.receive_failed();
}
bool Hand::set_ota_send_data(const std::vector<std::uint8_t>& data) {
    if (data.empty() || data.size() > 64) {
        return impl_->fail_error(ErrorDomain::Argument, ErrorCode::InvalidArgument,
                                 "OTA frame length must be 1..64 bytes");
    }
    return impl_->submit([this, data](auto token) {
        return !impl_->cancelled(token) && impl_->command("set_ota_send_data", [&] {
            return impl_->session.send_ota_frame(data);
        });
    });
}
std::optional<std::vector<std::uint8_t>> Hand::get_ota_recv_data(int timeout_ms) {
    if (!is_connected() || timeout_ms < 0) return std::nullopt;
    return impl_->session.recv_ota_frame(timeout_ms, [this] { return impl_->closing.load(); });
}
void Hand::clear_ota_recv_queue() {
    impl_->session.clear_ota_queue();
}
std::vector<BaudrateProfile> Hand::default_scan_baudrates() {
    return {
        {1000000, 5000000, 0.80, 0.75}, // DH116S factory default CAN-FD 1M / 5M
        {1000000, 2000000, 0.80, 0.75}, // LHandPro v1.4.6 CAN-FD 1M / 2M
        {500000,  2000000, 0.80, 0.75}, // CAN-FD 500k / 2M
        {1000000, 1000000, 0.80, 0.75}, // Standard / 1M non-BRS
        {500000,  500000,  0.80, 0.75}, // Standard / 500k non-BRS
        {1000000, 5000000, 0.75, 0.75}, // LHandPro v1.4.6 alternate sample point (1M 75% + 5M 75%)
    };
}
std::vector<ScannedNode> Hand::scan_nodes(const ConnectionOptions& options,
                                          int start_id, int end_id, int timeout_ms) {
    std::vector<ScannedNode> found;
    start_id = std::clamp(start_id, 1, 127);
    end_id = std::clamp(end_id, 1, 127);
    if (start_id > end_id || timeout_ms <= 0) return found;
    const bool usb = options.backend == Backend::GsUsbWinUsb;
    if ((usb && (options.serial.empty() || options.channel != 0 || options.bitrate <= 0 || options.data_bitrate <= 0
                 || !(options.arb_sample_point > 0.5 && options.arb_sample_point < 0.95)
                 || !(options.data_sample_point > 0.5 && options.data_sample_point < 0.95)))
        || (!usb && (options.backend != Backend::SocketCan || options.interface.empty()))) {
        return found;
    }
    auto transport = detail::make_transport(options.backend);
    ConnectionOptions scan_opts = options;
    scan_opts.node_id = 0; // Broadcast SDO RX filter 0x581..0x5FF
    if (!transport || !transport->open(scan_opts)) return found;

    enum class ProbeStatus { Ok, Timeout, TransportError };
    auto probe_sdo = [&](int nid, std::uint16_t idx, std::uint8_t sub, int wait_ms)
        -> std::pair<ProbeStatus, std::uint32_t> {
        const Bytes req = sdo_payload(SdoCommand::Read, idx, sub, 0);
        if (!transport->send(0x600u + static_cast<unsigned>(nid), req.data(),
                             static_cast<unsigned>(req.size()), 0)) {
            return {ProbeStatus::TransportError, 0u};
        }
        const auto deadline = Clock::now() + std::chrono::milliseconds(wait_ms);
        while (Clock::now() < deadline) {
            detail::CanFrame frame{};
            const int rc = transport->receive(frame);
            if (rc < 0) return {ProbeStatus::TransportError, 0u};
            if (rc == 0) continue;
            if (frame.extended || frame.can_id != 0x580u + static_cast<unsigned>(nid)) continue;
            SdoReply reply{};
            if (!decode_sdo_reply(frame.data, frame.len, reply)) continue;
            if (reply.index == idx && reply.subindex == sub
                && (reply.command == 0x43 || reply.command == 0x4b || reply.command == 0x4f)) {
                return {ProbeStatus::Ok, reply.value};
            }
        }
        return {ProbeStatus::Timeout, 0u};
    };

    for (int nid = start_id; nid <= end_id; ++nid) {
        const auto [fw_st, fw_raw] = probe_sdo(nid, 0x200e, 0x1e, timeout_ms);
        if (fw_st == ProbeStatus::TransportError) break; // Fast abort on bus/ACK error (e.g. wrong baudrate)
        if (fw_st != ProbeStatus::Ok || fw_raw == 0u) continue;
        ScannedNode info{};
        info.node_id = nid;
        info.bitrate = usb ? options.bitrate : 0;
        info.data_bitrate = usb ? options.data_bitrate : 0;
        info.arb_sample_point = options.arb_sample_point;
        info.data_sample_point = options.data_sample_point;
        info.firmware_version = format_firmware_version(fw_raw);

        const int meta_wait = std::max(timeout_ms, 80);
        if (const auto [st, ht] = probe_sdo(nid, 0x200e, 0x1d, meta_wait); st == ProbeStatus::Ok) {
            info.hand_type = static_cast<int>(ht);
        } else if (st == ProbeStatus::TransportError) {
            found.push_back(std::move(info));
            break;
        }
        if (const auto [st, dir] = probe_sdo(nid, 0x2030, 0x05, meta_wait); st == ProbeStatus::Ok) {
            if (dir == 1u) info.direction = HandDirection::Right;
            else if (dir == 2u) info.direction = HandDirection::Left;
        } else if (st == ProbeStatus::TransportError) {
            found.push_back(std::move(info));
            break;
        }
        // Read drive-configured CAN arbitration & CAN-FD data baudrates (P50.17 / P50.18, unit: kHz).
        if (const auto [st, arb_khz] = probe_sdo(nid, 0x201d, 0x12, meta_wait);
            st == ProbeStatus::Ok && arb_khz >= 10u && arb_khz <= 1000u) {
            info.device_bitrate = static_cast<int>(arb_khz * 1000u);
        } else if (st == ProbeStatus::TransportError) {
            found.push_back(std::move(info));
            break;
        }
        if (const auto [st, data_khz] = probe_sdo(nid, 0x201d, 0x13, meta_wait);
            st == ProbeStatus::Ok && data_khz >= 10u && data_khz <= 8000u) {
            info.device_data_bitrate = static_cast<int>(data_khz * 1000u);
        } else if (st == ProbeStatus::TransportError) {
            found.push_back(std::move(info));
            break;
        }
        if (info.bitrate == 0 && info.device_bitrate > 0) info.bitrate = info.device_bitrate;
        if (info.data_bitrate == 0 && info.device_data_bitrate > 0) info.data_bitrate = info.device_data_bitrate;
        found.push_back(std::move(info));
    }
    transport->close();
    return found;
}
std::vector<ScannedNode> Hand::scan_bus(const ConnectionOptions& options,
                                        int start_id, int end_id, int timeout_ms,
                                        const std::vector<BaudrateProfile>& baudrates,
                                        bool stop_on_first_baudrate) {
    start_id = std::clamp(start_id, 1, 127);
    end_id = std::clamp(end_id, 1, 127);
    if (start_id > end_id || timeout_ms <= 0) return {};

    // Linux SocketCAN bitrates are managed by the OS (`ip link`); scan once on the active interface.
    if (options.backend == Backend::SocketCan) {
        return scan_nodes(options, start_id, end_id, timeout_ms);
    }
    if (options.backend != Backend::GsUsbWinUsb || options.serial.empty() || options.channel != 0) {
        return {};
    }

    auto valid_profile = [](const BaudrateProfile& p) {
        return p.bitrate > 0 && p.data_bitrate > 0
            && p.arb_sample_point > 0.5 && p.arb_sample_point < 0.95
            && p.data_sample_point > 0.5 && p.data_sample_point < 0.95;
    };
    auto same_profile = [](const BaudrateProfile& a, const BaudrateProfile& b) {
        return a.bitrate == b.bitrate && a.data_bitrate == b.data_bitrate
            && std::fabs(a.arb_sample_point - b.arb_sample_point) < 1e-4
            && std::fabs(a.data_sample_point - b.data_sample_point) < 1e-4;
    };

    std::vector<BaudrateProfile> candidates;
    auto push_unique = [&](const BaudrateProfile& p) {
        if (!valid_profile(p)) return;
        for (const auto& existing : candidates) {
            if (same_profile(existing, p)) return;
        }
        candidates.push_back(p);
    };

    if (!baudrates.empty()) {
        for (const auto& p : baudrates) push_unique(p);
    } else {
        // Test default_scan_baudrates() first (1M/5M BRS before 1M/2M non-BRS to avoid false rate match).
        for (const auto& p : default_scan_baudrates()) push_unique(p);
        push_unique({options.bitrate, options.data_bitrate,
                     options.arb_sample_point, options.data_sample_point});
    }

    std::vector<ScannedNode> all_found;
    for (std::size_t i = 0; i < candidates.size(); ++i) {
        ConnectionOptions attempt = options;
        attempt.bitrate = candidates[i].bitrate;
        attempt.data_bitrate = candidates[i].data_bitrate;
        attempt.arb_sample_point = candidates[i].arb_sample_point;
        attempt.data_sample_point = candidates[i].data_sample_point;
        auto batch = scan_nodes(attempt, start_id, end_id, timeout_ms);
        if (!batch.empty()) {
            all_found.insert(all_found.end(),
                             std::make_move_iterator(batch.begin()),
                             std::make_move_iterator(batch.end()));
            if (stop_on_first_baudrate) break;
        }
        if (i + 1 < candidates.size()) {
            std::this_thread::sleep_for(20ms);
        }
    }
    return all_found;
}
}  // namespace rphand
