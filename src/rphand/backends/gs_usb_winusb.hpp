// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#pragma once
#include "../transport.hpp"

namespace rphand::detail {
class GsUsbWinUsb final : public CanTransport {
public:
    GsUsbWinUsb();
    ~GsUsbWinUsb() override;
    bool open(const ConnectionOptions&) override;
    void close() override;
    bool send(unsigned, const unsigned char*, unsigned, int) override;
    int receive(CanFrame&) override;
    void set_ota_mode(bool enabled) override;
private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};
}
