// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#pragma once
#include <rphand/types.hpp>
#include <atomic>
#include <cstdint>
#include <memory>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

namespace rphand::detail {
struct CanFrame {
    std::uint32_t can_id = 0;
    unsigned char len = 0;
    unsigned char data[64]{};
    bool fd = true, brs = true, extended = false;
};

struct TransportError {
    ErrorCode code = ErrorCode::Ok;
    std::int64_t raw_code = 0;
    std::string message;
    std::string recovery_hint;
    bool retryable = false;
};

// One sender and one receiver may run concurrently. close() follows their exit.
// receive() must return within a bounded interval, including after USB removal.
class CanTransport {
public:
    virtual ~CanTransport() = default;
    virtual bool open(const ConnectionOptions&) = 0;
    virtual void close() = 0;
    virtual bool send(unsigned id, const unsigned char*, unsigned size, int extended) = 0;
    // 1: frame, 0: timeout/ignored frame, -1: transport failure.
    virtual int receive(CanFrame&) = 0;
    // OTA mode relaxes transient CAN controller warning/passive status during Bootloader reset.
    virtual void set_ota_mode(bool) {}
    unsigned long errors() const { return errors_.load(); }
    TransportError last_error() const {
        std::lock_guard<std::mutex> lock(error_mutex_);
        return last_error_;
    }
protected:
    void clear_error() {
        std::lock_guard<std::mutex> lock(error_mutex_);
        last_error_ = {};
    }
    void set_error(ErrorCode code, std::int64_t raw_code, std::string message,
                   std::string recovery_hint = {}, bool retryable = false) {
        std::lock_guard<std::mutex> lock(error_mutex_);
        last_error_ = {code, raw_code, std::move(message), std::move(recovery_hint), retryable};
    }
    std::atomic<unsigned long> errors_{0};
    mutable std::mutex error_mutex_;
    TransportError last_error_{};
};
std::unique_ptr<CanTransport> make_transport(Backend backend);
std::vector<AdapterInfo> enumerate_platform_adapters();
}
