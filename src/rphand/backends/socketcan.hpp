// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#pragma once

#include "../transport.hpp"
#include "interface_lock.hpp"
#include <atomic>
#include <string>
#include <string_view>

namespace rphand::detail {
// The USBMini A8FA:8598 accepts FD responses with BRS but needs non-BRS TX.
constexpr bool socketcan_tx_brs(std::string_view driver, std::string_view vendor,
                                std::string_view product) {
    return !(driver == "gs_usb" && vendor == "a8fa" && product == "8598");
}

class SocketCan : public CanTransport {
public:
    ~SocketCan() override;
    bool open(const ConnectionOptions& options) override;
    void close() override;
    bool send(unsigned id, const unsigned char* data, unsigned size, int extended) override;
    // 1 = frame, 0 = poll timeout/interruption/non-fatal error frame, -1 = transport failure.
    int receive(CanFrame& frame) override;
    void set_ota_mode(bool enabled) override {
        ota_mode_.store(enabled, std::memory_order_relaxed);
    }

private:
    int fd_ = -1;
    InterfaceLock interface_lock_;
    std::string interface_name_;
    bool tx_brs_ = true;
    std::atomic<bool> ota_mode_{false};
    unsigned error_log_count_ = 0;
};
}  // namespace rphand::detail
