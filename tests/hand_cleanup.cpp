// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#include <rphand/hand.hpp>
#include "rphand/transport.hpp"

#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <deque>
#include <iostream>
#include <mutex>
#include <stdexcept>
#include <thread>

using namespace std::chrono_literals;
namespace {
using Clock = std::chrono::steady_clock;
struct Device {
    std::mutex mutex;
    std::condition_variable changed;
    std::deque<rphand::detail::CanFrame> replies;
    Clock::time_point next_feedback;
    unsigned node = 1, stops = 0, disables = 0;
    unsigned char status = 0x15;
    bool open = false, respond = true, fail_stop = false, emit_feedback = true;
    std::chrono::milliseconds feedback_interval = 20ms;

    void scenario(unsigned char next_status, bool acknowledge, bool fail = false,
                  bool feedback_on = true, std::chrono::milliseconds interval = 20ms) {
        std::lock_guard<std::mutex> lock(mutex);
        status = next_status;
        respond = acknowledge;
        fail_stop = fail;
        emit_feedback = feedback_on;
        feedback_interval = interval;
        stops = disables = 0;
        replies.clear();
        next_feedback = Clock::now();
        changed.notify_all();
    }
    void feedback() {
        rphand::detail::CanFrame position{}, state{};
        position.can_id = state.can_id = 0x480 + node;
        position.len = 64;
        position.data[0] = 0x50;
        position.data[1] = 8;
        state.len = 16;
        state.data[0] = 0x5a;
        state.data[1] = 6;
        for (int axis = 0; axis < 6; ++axis) {
            position.data[50 + axis] = status;
            state.data[2 + 2 * axis] = status;
        }
        replies.push_back(position);
        replies.push_back(state);
    }
} device;

void check(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}
void counts(unsigned stops, unsigned disables) {
    std::lock_guard<std::mutex> lock(device.mutex);
    check(device.stops == stops, "unexpected number of stop attempts");
    check(device.disables == disables, "unexpected number of disable attempts");
}
void settle() {
    // Allow the receiver to consume the new scenario's two feedback groups.
    std::this_thread::sleep_for(60ms);
}
}

// This target supplies a simulated transport factory; no physical I/O is linked.
namespace rphand::detail {
class MockTransport final : public CanTransport {
public:
    ~MockTransport() override { close(); }
    bool open(const ConnectionOptions&) override;
    void close() override;
    bool send(unsigned, const unsigned char*, unsigned, int) override;
    int receive(CanFrame&) override;
};
std::unique_ptr<CanTransport> make_transport(Backend) { return std::make_unique<MockTransport>(); }
bool MockTransport::open(const ConnectionOptions& options) {
    const unsigned node = options.node_id;
    std::lock_guard<std::mutex> lock(device.mutex);
    device.node = node;
    device.open = true;
    device.next_feedback = Clock::now();
    errors_ = 0;
    return true;
}
void MockTransport::close() {
    std::lock_guard<std::mutex> lock(device.mutex);
    device.open = false;
    device.replies.clear();
    device.changed.notify_all();
}
bool MockTransport::send(unsigned id, const unsigned char* data, unsigned size, int) {
    std::lock_guard<std::mutex> lock(device.mutex);
    if (!device.open) return false;
    if (id == 0x600 + device.node && size == 8) {
        rphand::detail::CanFrame reply{};
        reply.can_id = 0x580 + device.node;
        reply.len = 8;
        std::copy(data, data + 4, reply.data);
        reply.data[0] = data[0] == 0x40 ? 0x4b : 0x60;
        const unsigned index = data[1] | (unsigned(data[2]) << 8);
        reply.data[4] = index == 0x200e ? 3 : data[3] == 0x14 ? 200 : 1;
        device.replies.push_back(reply);
    } else if (id == 0x500 + device.node && size >= 14 && data[0] == 1) {
        if (data[3] == 7) {
            ++device.stops;
            if (device.fail_stop) { ++errors_; return false; }
            if (device.respond) device.status = 0x15;
        } else if (data[3] == 2) {
            ++device.disables;
            if (device.respond) device.status = 0x14;
        }
    }
    device.changed.notify_all();
    return true;
}
int MockTransport::receive(rphand::detail::CanFrame& frame) {
    std::unique_lock<std::mutex> lock(device.mutex);
    const auto deadline = Clock::now() + 25ms;
    while (device.open) {
        if (Clock::now() >= device.next_feedback) {
            if (device.emit_feedback) device.feedback();
            // Emulate the hardware clock, not the host scheduler's wake-up time.
            device.next_feedback += device.feedback_interval;
        }
        if (!device.replies.empty()) {
            frame = device.replies.front();
            device.replies.pop_front();
            return 1;
        }
        if (Clock::now() >= deadline) return 0;
        device.changed.wait_until(lock, std::min(deadline, device.next_feedback));
    }
    return 0;
}
}

int main() {
    try {
        rphand::Hand hand;
        check(hand.connect("simulated", 1), "simulated connection failed");
        check(hand.stop(), "stationary feedback should satisfy stop");
        counts(0, 0);

        device.scenario(0x31, false);
        settle();
        check(!hand.prepare_disconnect(), "unconfirmed cleanup must fail");
        counts(1, 1);
        check(hand.is_connected(), "cleanup preparation must not disconnect");

        device.scenario(0x31, true, true);
        settle();
        check(!hand.prepare_disconnect(), "failed stop must fail combined cleanup");
        counts(1, 1);
        check(!hand.get_state().enabled[0], "disable must still execute after stop failure");

        device.scenario(0x31, true, true);
        settle();
        check(!hand.stop(), "failed ordinary stop must report failure");
        counts(30, 0);

        device.scenario(0x31, true);
        settle();
        check(hand.prepare_disconnect(), "acknowledged cleanup should succeed");
        counts(1, 1);
        check(hand.is_connected(), "successful cleanup must leave disconnect to caller");

        device.scenario(0x14, true);
        settle();
        check(hand.prepare_disconnect(), "already stopped and disabled should succeed");
        counts(0, 0);

        // Simulated power-off (feedback stops >120ms): prepare_disconnect and stop must fail fast (<400ms),
        // never blocking for multi-second retry loops.
        device.scenario(0x31, false, false, false);
        std::this_thread::sleep_for(140ms);
        check(!hand.get_state().feedback_valid, "feedback must become invalid after 100ms silence");
        const auto t0 = Clock::now();
        check(!hand.prepare_disconnect(), "power-off prepare_disconnect must fail fast");
        counts(0, 0);
        check(!hand.stop(), "power-off stop must fail fast");
        counts(1, 0);
        const auto elapsed_ms = std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - t0).count();
        check(elapsed_ms < 500, "power-off prepare_disconnect + stop took too long");

        // Simulated post-reboot low-rate feedback (220ms ~ 4.5Hz, >100ms stale threshold):
        // drained samples must NOT falsely report feedback_valid=true while cadence is stale.
        hand.drain_feedback_samples();
        device.scenario(0x14, true, false, true, 220ms);
        std::this_thread::sleep_for(520ms);
        const auto slow_samples = hand.drain_feedback_samples();
        check(slow_samples.size() >= 2, "expected at least 2 slow post-reboot samples");
        for (const auto& s : slow_samples) {
            check(!s.state.feedback_valid, "slow post-reboot sample (>100ms cadence) must not report feedback_valid=true");
        }

        // Restoring normal 20ms (50Hz) feedback cadence makes drained samples valid again.
        device.scenario(0x14, true, false, true, 20ms);
        std::this_thread::sleep_for(120ms);
        const auto fast_samples = hand.drain_feedback_samples();
        check(!fast_samples.empty(), "expected fast samples after cadence restoration");
        check(fast_samples.back().state.feedback_valid, "restored 50Hz sample must report feedback_valid=true");

        hand.disconnect();
        check(!hand.prepare_disconnect(), "offline cleanup cannot confirm state");

        // Simulated Bootloader OTA transport-only connect_ota(): succeeds even with feedback silenced
        // (no App SDO 0x201d or 0x50/0x5A traffic), monitor is paused, and OTA frames can be sent.
        device.scenario(0x14, false, false, false);
        rphand::ConnectionOptions ota_opts;
        ota_opts.interface = "simulated";
        ota_opts.node_id = 1;
        check(hand.connect_ota(ota_opts), "connect_ota must succeed without App SDO/feedback");
        check(hand.is_connected(), "connect_ota must mark hand connected for OTA frames");
        check(hand.is_monitor_paused(), "connect_ota must pause normal feedback monitor");
        check(hand.set_ota_send_data({0xff, 0x03, 0x00, 0x53, 0x02}), "set_ota_send_data must work after connect_ota");
        hand.disconnect();

        std::cout << "Hand cleanup and retry checks passed\n";
    } catch (const std::exception& e) {
        std::cerr << e.what() << '\n';
        return 1;
    }
}
