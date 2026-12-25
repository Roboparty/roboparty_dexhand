// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 Duanle

#include <rphand/hand.hpp>
#include "rphand/transport.hpp"

#include <cerrno>
#include <cstring>
#include <iostream>
#include <stdexcept>
#include <string>

#ifdef __linux__
#include "rphand/backends/socketcan.hpp"
#include <linux/can.h>
#include <linux/can/raw.h>
#include <net/if.h>
#include <poll.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <unistd.h>
#endif

namespace {

void check(bool cond, const std::string& msg) {
    if (!cond) {
        throw std::runtime_error(msg);
    }
}

#ifdef __linux__

void test_tx_brs_policy() {
    using rphand::detail::socketcan_tx_brs;
    check(!socketcan_tx_brs("gs_usb", "a8fa", "8598"),
          "A8FA:8598 with gs_usb requires FD without BRS on transmit");
    check(socketcan_tx_brs("gs_usb", "1d50", "606f"), "other gs_usb adapters must retain BRS");
    check(socketcan_tx_brs("gs_usb", "a8fa", "0008"), "match exact product");
    check(socketcan_tx_brs("gs_usb", "1234", "8598"), "match exact vendor");
    check(socketcan_tx_brs("other", "a8fa", "8598"), "match exact driver");
    check(socketcan_tx_brs("", "", ""), "vcan and missing sysfs must retain BRS");
}

bool is_vcan0_fd_up() {
    const unsigned idx = if_nametoindex("vcan0");
    if (idx == 0) return false;
    const int fd = socket(AF_INET, SOCK_DGRAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return false;
    ifreq ifr{};
    std::memcpy(ifr.ifr_name, "vcan0", 6);
    const bool flags_ok = (ioctl(fd, SIOCGIFFLAGS, &ifr) == 0) && ((ifr.ifr_flags & IFF_UP) != 0);
    const bool mtu_ok = (ioctl(fd, SIOCGIFMTU, &ifr) == 0) && (ifr.ifr_mtu == CANFD_MTU);
    ::close(fd);
    return flags_ok && mtu_ok;
}

void test_nonexistent_interface() {
    // 1. Direct SocketCAN transport open on guaranteed nonexistent interface (<= IFNAMSIZ-1)
    auto transport = rphand::detail::make_transport(rphand::Backend::SocketCan);
    check(transport != nullptr, "make_transport(SocketCan) returned null on Linux");

    rphand::ConnectionOptions opts;
    opts.backend = rphand::Backend::SocketCan;
    opts.interface = "rp_nocan99";
    opts.node_id = 1;

    check(!transport->open(opts), "opening nonexistent SocketCAN interface must fail");
    const auto terr = transport->last_error();
    check(terr.code == rphand::ErrorCode::TransportNotFound,
          "nonexistent SocketCAN interface must set TransportError::code == TransportNotFound");
    transport->close();

    // 1b. Overlong interface name (>= IFNAMSIZ=16) must reject with InvalidArgument
    rphand::ConnectionOptions long_opts = opts;
    long_opts.interface = "rphand_no_such_can99";
    check(!transport->open(long_opts), "overlong SocketCAN interface name must fail");
    check(transport->last_error().code == rphand::ErrorCode::InvalidArgument,
          "overlong SocketCAN interface name must set TransportError::code == InvalidArgument");
    transport->close();

    // 2. Public Hand::connect() on nonexistent interface
    rphand::Hand hand;
    check(!hand.connect("rp_nocan99", 1),
          "Hand::connect on nonexistent interface must fail");
    check(!hand.is_connected(), "failed Hand::connect must leave disconnected");
    check(hand.get_lifecycle_state() == rphand::LifecycleState::Disconnected,
          "failed Hand::connect must leave LifecycleState::Disconnected");
    const auto herr = hand.get_last_error();
    check(herr.code == rphand::ErrorCode::TransportNotFound,
          "Hand::get_last_error() must report ErrorCode::TransportNotFound");
    hand.disconnect();
}

void test_enumerate_adapters() {
    const auto adapters = rphand::Hand::enumerate_adapters();
    for (const auto& adapter : adapters) {
        check(adapter.backend == rphand::Backend::SocketCan,
              "Linux adapter must use Backend::SocketCan");
        check(adapter.support_status == rphand::BackendSupportStatus::OfficialBaseline,
              "Linux SocketCAN adapter must be tagged OfficialBaseline");
        check(!adapter.id.empty(), "adapter id must be non-empty");
        check(!adapter.label.empty(), "adapter label must be non-empty");
    }
}

void test_live_vcan0_if_available() {
    if (!is_vcan0_fd_up()) {
        std::cout << "[SKIP] vcan0 is not UP with CANFD_MTU (72); skipping live vcan0 frame test\n";
        return;
    }

    auto transport = rphand::detail::make_transport(rphand::Backend::SocketCan);
    check(transport != nullptr, "make_transport(SocketCan) returned null");

    rphand::ConnectionOptions opts;
    opts.backend = rphand::Backend::SocketCan;
    opts.interface = "vcan0";
    opts.node_id = 1;

    check(transport->open(opts), "SocketCan::open(vcan0) failed despite vcan0 UP with MTU 72");

    // Open a peer raw CAN-FD socket on vcan0 to verify real TX and RX loopback
    const int peer = socket(PF_CAN, SOCK_RAW | SOCK_CLOEXEC, CAN_RAW);
    if (peer >= 0) {
        int fd_en = 1;
        sockaddr_can addr{};
        addr.can_family = AF_CAN;
        addr.can_ifindex = static_cast<int>(if_nametoindex("vcan0"));
        const bool peer_ok =
            setsockopt(peer, SOL_CAN_RAW, CAN_RAW_FD_FRAMES, &fd_en, sizeof(fd_en)) == 0
            && bind(peer, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) == 0;
        check(peer_ok, "failed to configure peer CAN-FD raw socket on vcan0");

        // TX from SDK SocketCan -> peer receives CAN-FD 64-byte frame
        unsigned char tx_payload[64]{};
        tx_payload[0] = 0x02;
        tx_payload[1] = 0x06;
        for (unsigned i = 2; i < 64; ++i) {
            tx_payload[i] = static_cast<unsigned char>(i);
        }
        check(transport->send(0x501u, tx_payload, 64u, 0), "SocketCan::send(64B CAN-FD) failed");

        pollfd pfd{peer, POLLIN, 0};
        check(poll(&pfd, 1, 200) > 0, "peer socket did not receive transmitted CAN-FD frame on vcan0");
        canfd_frame peer_rx{};
        const ssize_t nread = read(peer, &peer_rx, sizeof(peer_rx));
        check(nread == static_cast<ssize_t>(CANFD_MTU), "peer received non-CANFD frame size");
        check((peer_rx.flags & CANFD_BRS) != 0, "vcan TX must still use BRS");
        check((peer_rx.can_id & CAN_SFF_MASK) == 0x501u && peer_rx.len == 64u,
              "peer received unexpected CAN ID or length");
        check(std::memcmp(peer_rx.data, tx_payload, 64u) == 0, "peer received mismatched CAN-FD payload");

        // TX from peer (matching RX filter 0x481) -> SDK SocketCan receives it
        canfd_frame inject{};
        inject.can_id = 0x481u;
        inject.len = 64u;
        inject.flags = CANFD_BRS;
        inject.data[0] = 0x50u;
        inject.data[1] = 0x08u;
        inject.data[63] = 0xA5u;
        check(write(peer, &inject, CANFD_MTU) == static_cast<ssize_t>(CANFD_MTU),
              "peer failed to write CAN-FD frame to vcan0");

        rphand::detail::CanFrame sdk_rx{};
        const int rrc = transport->receive(sdk_rx);
        check(rrc == 1, "SocketCan::receive failed to read injected CAN-FD frame");
        check(sdk_rx.brs, "RX must report the incoming frame's BRS flag");
        check(sdk_rx.can_id == 0x481u && sdk_rx.len == 64u && sdk_rx.fd && sdk_rx.data[63] == 0xA5u,
              "SocketCan::receive returned mismatched CAN-FD frame");

        // Quiet bus timeout returns 0 cleanly (not -1)
        const int timeout_rc = transport->receive(sdk_rx);
        check(timeout_rc == 0, "SocketCan::receive on idle vcan0 must return 0 (timeout)");

        ::close(peer);
    } else {
        // Fallback when raw peer socket cannot be opened: still verify send + clean timeout
        unsigned char tx_payload[16]{0x01, 0x06};
        check(transport->send(0x501u, tx_payload, 16u, 0), "SocketCan::send(16B CAN-FD) failed");
        rphand::detail::CanFrame rx{};
        check(transport->receive(rx) >= 0, "SocketCan::receive returned error on vcan0");
    }

    transport->close();

    // Reopen & close once more to verify interface lock and socket cleanup without leaks
    check(transport->open(opts), "SocketCan::open(vcan0) failed on second open after close()");
    transport->close();
    std::cout << "[PASS] live vcan0 CAN-FD loopback and lifecycle checks passed\n";
}

#endif  // __linux__

}  // namespace

int main() {
    try {
#ifdef __linux__
        test_tx_brs_policy();
        test_nonexistent_interface();
        test_enumerate_adapters();
        test_live_vcan0_if_available();
        std::cout << "rphand_socketcan PASSED\n";
#else
        std::cout << "[SKIP] rphand_socketcan is Linux-only\n";
#endif
        return 0;
    } catch (const std::exception& e) {
        std::cerr << "FAIL: " << e.what() << '\n';
        return 1;
    }
}
