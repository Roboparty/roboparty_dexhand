// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#include "socketcan.hpp"

#include <cerrno>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <linux/can/error.h>
#include <linux/can/raw.h>
#include <net/if.h>
#include <poll.h>
#include <string>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>

namespace rphand::detail {

SocketCan::~SocketCan() { close(); }

void SocketCan::close() {
    if (fd_ >= 0) ::close(fd_);
    fd_ = -1;
    interface_lock_.close();
    error_log_count_ = 0;
}

bool SocketCan::open(const ConnectionOptions& options) {
    const auto& name = options.interface;
    close();
    clear_error();
    errors_.store(0);
    interface_name_.clear();

    if (name.empty() || name.size() >= IFNAMSIZ) {
        set_error(ErrorCode::InvalidArgument, EINVAL,
                  "Invalid SocketCAN interface name: '" + name + "'",
                  "Provide a valid Linux SocketCAN interface name (e.g. can0, vcan0)",
                  false);
        std::cerr << "[rphand] Invalid CAN interface name: '" << name << "'\n";
        return false;
    }

    if (options.node_id < 0 || options.node_id > 127) {
        set_error(ErrorCode::InvalidArgument, EINVAL,
                  "Invalid CAN node_id: " + std::to_string(options.node_id),
                  "Use node_id 0 for bus scan or 1..127 for a hand node",
                  false);
        std::cerr << "[rphand] Invalid CAN node_id: " << options.node_id << '\n';
        return false;
    }
    const unsigned node = static_cast<unsigned>(options.node_id);

    const unsigned index = ::if_nametoindex(name.c_str());
    if (index == 0u) {
        set_error(ErrorCode::TransportNotFound, ENOENT,
                  "SocketCAN interface not found: " + name,
                  "Run `ip link show` and configure SocketCAN interface",
                  false);
        std::cerr << "[rphand] CAN interface not found: " << name << '\n';
        return false;
    }

    if (!interface_lock_.open(name)) {
        const int err = errno;
        ErrorCode code = ErrorCode::TransportBusyOrLocked;
        bool retryable = false;
        std::string hint;
        if (err == EWOULDBLOCK || err == EAGAIN) {
            code = ErrorCode::TransportBusyOrLocked;
            retryable = true;
            hint = "Another exclusive process (such as rphand-ota / scripts/ota.py) holds /tmp/dh116s-ota-"
                   + name + ".lock; wait for it to finish and retry";
        } else if (err == EACCES || err == EPERM) {
            code = ErrorCode::TransportPermissionDenied;
            hint = "Check permissions on /tmp/dh116s-ota-" + name
                   + ".lock or remove stale lockfile created by another user";
        } else if (err == EINVAL) {
            code = ErrorCode::InvalidArgument;
            hint = "Verify interface name and /tmp/dh116s-ota-" + name + ".lock is a regular file";
        } else {
            hint = "Verify /tmp/dh116s-ota-" + name + ".lock accessibility";
        }
        set_error(code, err,
                  "CAN interface lock unavailable (" + name + "): " + std::strerror(err),
                  std::move(hint), retryable);
        std::cerr << "[rphand] CAN interface lock unavailable (OTA may be active): "
                  << name << ": " << std::strerror(err) << '\n';
        return false;
    }

    fd_ = ::socket(PF_CAN, SOCK_RAW | SOCK_CLOEXEC, CAN_RAW);
    if (fd_ < 0) {
        const int err = errno;
        const ErrorCode code = (err == EPERM || err == EACCES)
            ? ErrorCode::TransportPermissionDenied
            : ErrorCode::InternalError;
        set_error(code, err,
                  "socket(PF_CAN) failed: " + std::string(std::strerror(err)),
                  (err == EPERM || err == EACCES)
                      ? "Check user permissions for SocketCAN access"
                      : "Ensure Linux SocketCAN kernel modules are loaded: sudo modprobe can can_raw",
                  false);
        std::cerr << "[rphand] socket(PF_CAN) failed: " << std::strerror(err) << '\n';
        close();
        return false;
    }

    ifreq flags_req{};
    std::memcpy(flags_req.ifr_name, name.data(), name.size());
    if (::ioctl(fd_, SIOCGIFFLAGS, &flags_req) != 0) {
        const int err = errno;
        set_error(ErrorCode::InternalError, err,
                  "ioctl(SIOCGIFFLAGS) failed on " + name + ": " + std::strerror(err),
                  "Run `ip -details link show " + name + "` to inspect interface state",
                  false);
        std::cerr << "[rphand] SIOCGIFFLAGS failed on " << name << ": "
                  << std::strerror(err) << '\n';
        close();
        return false;
    }
    if ((flags_req.ifr_flags & IFF_UP) == 0) {
        set_error(ErrorCode::TransportDown, ENETDOWN,
                  "SocketCAN interface is DOWN: " + name,
                  "Bring interface up: sudo ip link set " + name
                      + " type can bitrate 1000000 dbitrate 5000000 fd on && sudo ip link set "
                      + name + " up",
                  false);
        std::cerr << "[rphand] CAN interface is DOWN: " << name << '\n';
        close();
        return false;
    }

    ifreq mtu_req{};
    std::memcpy(mtu_req.ifr_name, name.data(), name.size());
    if (::ioctl(fd_, SIOCGIFMTU, &mtu_req) != 0) {
        const int err = errno;
        set_error(ErrorCode::InternalError, err,
                  "ioctl(SIOCGIFMTU) failed on " + name + ": " + std::strerror(err),
                  "Run `ip -details link show " + name + "` to inspect interface MTU",
                  false);
        std::cerr << "[rphand] SIOCGIFMTU failed on " << name << ": "
                  << std::strerror(err) << '\n';
        close();
        return false;
    }
    if (mtu_req.ifr_mtu != static_cast<int>(CANFD_MTU)) {
        set_error(ErrorCode::TransportMtuMismatch, mtu_req.ifr_mtu,
                  "SocketCAN interface " + name + " has MTU=" + std::to_string(mtu_req.ifr_mtu)
                      + " (requires CANFD_MTU=" + std::to_string(CANFD_MTU) + ")",
                  "DH116S rev13 requires CAN-FD MTU=72 (fd on). Classic CAN cannot carry the 0x50/0x5A feedback groups.",
                  false);
        std::cerr << "[rphand] CAN interface MTU mismatch on " << name << ": mtu="
                  << mtu_req.ifr_mtu << " (expected " << CANFD_MTU << ")\n";
        close();
        return false;
    }

    int fd_enabled = 1;
    if (::setsockopt(fd_, SOL_CAN_RAW, CAN_RAW_FD_FRAMES, &fd_enabled, sizeof(fd_enabled)) != 0) {
        const int err = errno;
        set_error(ErrorCode::TransportMtuMismatch, err,
                  "setsockopt(CAN_RAW_FD_FRAMES) failed on " + name + ": " + std::strerror(err),
                  "Ensure Linux kernel and driver support CAN-FD frames",
                  false);
        std::cerr << "[rphand] CAN_RAW_FD_FRAMES failed on " << name << ": "
                  << std::strerror(err) << '\n';
        close();
        return false;
    }

    can_err_mask_t err_mask =
        CAN_ERR_TX_TIMEOUT | CAN_ERR_BUSOFF | CAN_ERR_CRTL | CAN_ERR_BUSERROR | CAN_ERR_RESTARTED;
    if (::setsockopt(fd_, SOL_CAN_RAW, CAN_RAW_ERR_FILTER, &err_mask, sizeof(err_mask)) != 0) {
        const int err = errno;
        set_error(ErrorCode::InternalError, err,
                  "setsockopt(CAN_RAW_ERR_FILTER) failed on " + name + ": " + std::strerror(err),
                  "Check SocketCAN CAN_RAW_ERR_FILTER kernel support",
                  false);
        std::cerr << "[rphand] CAN_RAW_ERR_FILTER failed on " << name << ": "
                  << std::strerror(err) << '\n';
        close();
        return false;
    }

    can_filter filters[3] = {
        {0x480u + node, CAN_SFF_MASK | CAN_EFF_FLAG | CAN_RTR_FLAG},
        {0x580u + node, CAN_SFF_MASK | CAN_EFF_FLAG | CAN_RTR_FLAG},
        {(0x7000u + node) | CAN_EFF_FLAG, CAN_EFF_MASK | CAN_EFF_FLAG | CAN_RTR_FLAG}};
    can_filter scan_filter[1] = {
        {0x580u, 0x780u | CAN_EFF_FLAG | CAN_RTR_FLAG}};
    const can_filter* active_filters = (node == 0u) ? scan_filter : filters;
    const socklen_t active_filter_bytes = (node == 0u)
        ? static_cast<socklen_t>(sizeof(scan_filter))
        : static_cast<socklen_t>(sizeof(filters));
    if (::setsockopt(fd_, SOL_CAN_RAW, CAN_RAW_FILTER, active_filters, active_filter_bytes) != 0) {
        const int err = errno;
        set_error(ErrorCode::InternalError, err,
                  "setsockopt(CAN_RAW_FILTER) failed on " + name + ": " + std::strerror(err),
                  "Verify node_id and SocketCAN filter configuration",
                  false);
        std::cerr << "[rphand] CAN_RAW_FILTER failed on " << name << ": "
                  << std::strerror(err) << '\n';
        close();
        return false;
    }

    timeval timeout{0, 100000};
    if (::setsockopt(fd_, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout)) != 0) {
        const int err = errno;
        set_error(ErrorCode::InternalError, err,
                  "setsockopt(SO_SNDTIMEO) failed on " + name + ": " + std::strerror(err),
                  "Verify SocketCAN socket timeout configuration",
                  false);
        std::cerr << "[rphand] SO_SNDTIMEO failed on " << name << ": "
                  << std::strerror(err) << '\n';
        close();
        return false;
    }

    sockaddr_can address{};
    address.can_family = AF_CAN;
    address.can_ifindex = static_cast<int>(index);
    if (::bind(fd_, reinterpret_cast<sockaddr*>(&address), sizeof(address)) != 0) {
        const int err = errno;
        ErrorCode code = ErrorCode::InternalError;
        if (err == EPERM || err == EACCES) code = ErrorCode::TransportPermissionDenied;
        else if (err == ENETDOWN) code = ErrorCode::TransportDown;
        else if (err == ENODEV) code = ErrorCode::TransportNotFound;
        set_error(code, err,
                  "bind(AF_CAN) failed on " + name + ": " + std::strerror(err),
                  "Verify SocketCAN interface " + name + " is UP and accessible",
                  false);
        std::cerr << "[rphand] bind(AF_CAN) failed on " << name << ": "
                  << std::strerror(err) << '\n';
        close();
        return false;
    }

    // Inspect sysfs once per open, including scan sessions. A missing USB parent
    // (e.g. vcan or PCI) must not change the standard CAN-FD transmit policy.
    const auto device = std::filesystem::path("/sys/class/net") / name / "device";
    std::error_code ec;
    const auto driver = std::filesystem::read_symlink(device / "driver", ec).filename();
    std::string vendor, product;
    if (!ec && driver == "gs_usb") {
        std::ifstream(device / ".." / "idVendor") >> vendor;
        std::ifstream(device / ".." / "idProduct") >> product;
    }
    tx_brs_ = socketcan_tx_brs(driver.native(), vendor, product);
    interface_name_ = name;
    error_log_count_ = 0;
    return true;
}

bool SocketCan::send(unsigned id, const unsigned char* data, unsigned size, int extended) {
    if (fd_ < 0) {
        ++errors_;
        set_error(ErrorCode::NotConnected, EBADF,
                  "SocketCAN send attempted while transport is closed",
                  "Connect the hand before sending CAN-FD frames",
                  false);
        return false;
    }
    const unsigned max_id = extended
        ? static_cast<unsigned>(CAN_EFF_MASK)
        : static_cast<unsigned>(CAN_SFF_MASK);
    if (size > 64u || (!data && size > 0u) || id > max_id) {
        ++errors_;
        set_error(ErrorCode::InvalidArgument, EINVAL,
                  "Invalid CAN-FD frame arguments (id=" + std::to_string(id)
                      + ", size=" + std::to_string(size) + ")",
                  "Ensure CAN ID fits SFF/EFF mask and payload size is <= 64 bytes",
                  false);
        return false;
    }

    canfd_frame frame{};
    frame.can_id = id | (extended ? CAN_EFF_FLAG : 0u);
    unsigned length = size;
    for (unsigned legal : {12u, 16u, 20u, 24u, 32u, 48u, 64u}) {
        if (size > 8u && legal >= size) {
            length = legal;
            break;
        }
    }
    frame.len = static_cast<__u8>(length);
    frame.flags = tx_brs_ ? CANFD_BRS : 0;
    if (size > 0u) std::memcpy(frame.data, data, size);

    const ssize_t written = ::write(fd_, &frame, CANFD_MTU);
    if (written != static_cast<ssize_t>(CANFD_MTU)) {
        const int err = (written < 0) ? errno : EIO;
        ++errors_;
        const bool retryable = (err == EAGAIN || err == EWOULDBLOCK || err == ENOBUFS);
        std::string hint;
        if (err == ENOBUFS) {
            hint = "TX queue full (ENOBUFS). Check CAN bus termination/ACK or increase txqueuelen: sudo ip link set "
                   + interface_name_ + " txqueuelen 1000";
        } else if (err == ENETDOWN) {
            hint = "SocketCAN interface " + interface_name_ + " went DOWN; bring it back up and reconnect";
        } else {
            hint = "Check CAN-FD wiring, termination, bitrate 1M/5M BRS, and interface state";
        }
        set_error(ErrorCode::TransportSendFailed, err,
                  "SocketCAN write failed on " + interface_name_ + ": " + std::strerror(err),
                  std::move(hint), retryable);
        std::cerr << "[rphand] CAN write failed (" << interface_name_ << "): "
                  << std::strerror(err) << '\n';
        return false;
    }
    return true;
}

int SocketCan::receive(CanFrame& output) {
    if (fd_ < 0) {
        set_error(ErrorCode::NotConnected, EBADF,
                  "SocketCAN receive attempted while transport is closed",
                  "Connect the hand before receiving CAN-FD frames",
                  false);
        return -1;
    }

    canfd_frame frame{};
    pollfd pfd{fd_, POLLIN, 0};
    const int rc = ::poll(&pfd, 1, 20);
    if (rc < 0 && errno == EINTR) return 0;
    if (rc < 0) {
        const int err = errno;
        set_error(ErrorCode::TransportReceiveFailed, err,
                  "SocketCAN poll failed on " + interface_name_ + ": " + std::strerror(err),
                  "Check SocketCAN interface state (`ip -details link show`)",
                  false);
        std::cerr << "[rphand] CAN poll failed (" << interface_name_ << "): "
                  << std::strerror(err) << '\n';
        return -1;
    }
    if ((pfd.revents & (POLLERR | POLLHUP | POLLNVAL)) != 0) {
        int so_err = 0;
        socklen_t so_len = sizeof(so_err);
        if (::getsockopt(fd_, SOL_SOCKET, SO_ERROR, &so_err, &so_len) != 0 || so_err == 0) {
            so_err = (pfd.revents & POLLNVAL) ? EBADF : ENETDOWN;
        }
        set_error(ErrorCode::TransportReceiveFailed, so_err,
                  "SocketCAN poll error on " + interface_name_
                      + " (revents=" + std::to_string(pfd.revents) + ")",
                  "Check USB-CAN adapter connection and `ip -details link show " + interface_name_ + "`",
                  false);
        std::cerr << "[rphand] CAN poll error (" << interface_name_ << "): revents=0x"
                  << std::hex << pfd.revents << std::dec << '\n';
        return -1;
    }
    if (rc == 0) return 0;

    const ssize_t count = ::read(fd_, &frame, sizeof(frame));
    if (count < 0 && (errno == EINTR || errno == EAGAIN || errno == EWOULDBLOCK)) return 0;
    if (count < 0) {
        const int err = errno;
        set_error(ErrorCode::TransportReceiveFailed, err,
                  "SocketCAN read failed on " + interface_name_ + ": " + std::strerror(err),
                  "Check USB-CAN adapter connection and SocketCAN interface state",
                  false);
        std::cerr << "[rphand] CAN read failed (" << interface_name_ << "): "
                  << std::strerror(err) << '\n';
        return -1;
    }
    if (count != static_cast<ssize_t>(CAN_MTU) && count != static_cast<ssize_t>(CANFD_MTU)) {
        set_error(ErrorCode::TransportReceiveFailed, EIO,
                  "SocketCAN unexpected read length " + std::to_string(count)
                      + " on " + interface_name_,
                  "Check SocketCAN driver and socket state",
                  false);
        return -1;
    }

    if (frame.can_id & CAN_ERR_FLAG) {
        const bool ota = ota_mode_.load(std::memory_order_relaxed);
        if (frame.can_id & CAN_ERR_BUSOFF) {
            ++errors_;
            if (ota) {
                if (error_log_count_++ < 8u) {
                    std::cerr << "[rphand] SocketCAN BUS-OFF tolerated during OTA bootloader reset on "
                              << interface_name_ << '\n';
                }
                return 0;
            }
            set_error(ErrorCode::TransportBusOff,
                      static_cast<std::int64_t>(frame.can_id),
                      "SocketCAN controller entered BUS-OFF",
                      "Check CAN-H/CAN-L wiring, 120-ohm termination, bitrate 1M/5M BRS, then restart interface",
                      false);
            std::cerr << "[rphand] SocketCAN controller entered BUS-OFF on "
                      << interface_name_ << '\n';
            return -1;
        }
        if (frame.can_id & CAN_ERR_CRTL) {
            const unsigned ctrl = (frame.len >= 2u) ? static_cast<unsigned>(frame.data[1]) : 0u;
            const bool passive = (ctrl & (CAN_ERR_CRTL_RX_PASSIVE | CAN_ERR_CRTL_TX_PASSIVE)) != 0u;
            const bool tx_overflow = (ctrl & CAN_ERR_CRTL_TX_OVERFLOW) != 0u;
            const bool rx_overflow = (ctrl & CAN_ERR_CRTL_RX_OVERFLOW) != 0u;
            if (passive) {
                ++errors_;
                if (error_log_count_++ < 8u) {
                    std::cerr << "[rphand] SocketCAN controller error-passive on " << interface_name_
                              << " (ctrl=0x" << std::hex << ctrl << std::dec << ")"
                              << (ota ? " [tolerated in OTA mode]" : "") << '\n';
                }
                if (!ota) {
                    set_error(ErrorCode::TransportBusOff,
                              static_cast<std::int64_t>(frame.can_id),
                              "SocketCAN controller entered error-passive state",
                              "Check CAN-H/CAN-L wiring, 120-ohm termination, bitrate 1M/5M BRS, then restart interface",
                              false);
                    return -1;
                }
                return 0;
            }
            if (tx_overflow || rx_overflow) {
                ++errors_;
                if (error_log_count_++ < 8u) {
                    std::cerr << "[rphand] SocketCAN controller buffer overflow on " << interface_name_
                              << " (ctrl=0x" << std::hex << ctrl << std::dec << ")\n";
                }
                set_error(ErrorCode::TransportReceiveFailed,
                          static_cast<std::int64_t>(frame.can_id),
                          tx_overflow ? "SocketCAN controller TX buffer overflow"
                                      : "SocketCAN controller RX buffer overflow",
                          "Check CAN bus load, termination, and interface txqueuelen",
                          true);
            }
            return 0;
        }
        if (frame.can_id & (CAN_ERR_TX_TIMEOUT | CAN_ERR_BUSERROR)) {
            ++errors_;
            if (error_log_count_++ < 8u) {
                std::cerr << "[rphand] SocketCAN bus/tx error on " << interface_name_
                          << " (can_id=0x" << std::hex << frame.can_id << std::dec << ")\n";
            }
            set_error(ErrorCode::TransportReceiveFailed,
                      static_cast<std::int64_t>(frame.can_id),
                      (frame.can_id & CAN_ERR_TX_TIMEOUT)
                          ? "SocketCAN TX timeout error frame"
                          : "SocketCAN bus error frame",
                      "Check CAN-H/CAN-L wiring, 120-ohm termination, and bitrate 1M/5M BRS",
                      true);
            return 0;
        }
        if (frame.can_id & CAN_ERR_RESTARTED) {
            if (error_log_count_++ < 8u) {
                std::cerr << "[rphand] SocketCAN controller restarted on " << interface_name_ << '\n';
            }
        }
        return 0;
    }

    if (frame.can_id & CAN_RTR_FLAG) return 0;

    const bool extended = (frame.can_id & CAN_EFF_FLAG) != 0u;
    const unsigned max_len = (count == static_cast<ssize_t>(CAN_MTU)) ? 8u : 64u;
    if (frame.len > max_len) return 0;

    output = {};
    output.can_id = extended ? (frame.can_id & CAN_EFF_MASK) : (frame.can_id & CAN_SFF_MASK);
    output.extended = extended;
    output.len = frame.len;
    output.fd = (count == static_cast<ssize_t>(CANFD_MTU));
    output.brs = output.fd && ((frame.flags & CANFD_BRS) != 0u);
    std::memcpy(output.data, frame.data, frame.len);
    return 1;
}

}  // namespace rphand::detail
