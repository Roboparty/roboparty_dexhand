// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#include "transport.hpp"
#include <rphand/hand.hpp>

#ifdef _WIN32
#include "backends/gs_usb_winusb.hpp"
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <setupapi.h>
#include <cctype>
#include <cwctype>
#include <map>
#elif defined(__linux__)
#include "backends/socketcan.hpp"
#include <algorithm>
#include <cerrno>
#include <cstring>
#include <dirent.h>
#include <fcntl.h>
#include <fstream>
#include <linux/can.h>
#include <net/if.h>
#include <sys/file.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <unistd.h>
#endif

namespace rphand::detail {

std::unique_ptr<CanTransport> make_transport(Backend backend) {
#ifdef _WIN32
    if (backend == Backend::GsUsbWinUsb) return std::make_unique<GsUsbWinUsb>();
#elif defined(__linux__)
    if (backend == Backend::SocketCan) return std::make_unique<SocketCan>();
#else
    (void)backend;
#endif
    return {};
}

#if defined(_WIN32)
namespace {

bool extract_a8fa_serial(const std::wstring& dev_path, std::string& serial_out) {
    std::wstring lower = dev_path;
    for (auto& ch : lower) {
        ch = static_cast<wchar_t>(std::towlower(static_cast<std::wint_t>(ch)));
    }
    static const std::wstring kPrefix = L"vid_a8fa&pid_8598#";
    const std::size_t pos = lower.find(kPrefix);
    if (pos == std::wstring::npos) return false;
    const std::size_t start = pos + kPrefix.size();
    const std::size_t end = lower.find(L'#', start);
    if (end == std::wstring::npos || end <= start) return false;

    std::string serial;
    serial.reserve(end - start);
    for (std::size_t i = start; i < end; ++i) {
        const wchar_t wc = dev_path[i];
        if (wc > 127) return false;
        const unsigned char c = static_cast<unsigned char>(wc);
        if (!std::isxdigit(c)) return false;
        serial.push_back(static_cast<char>(std::toupper(c)));
    }
    if (serial.empty()) return false;
    serial_out = std::move(serial);
    return true;
}

}  // namespace

std::vector<AdapterInfo> enumerate_platform_adapters() {
    // Exact same two GUIDs checked by src/rphand/backends/gs_usb_winusb.cpp (zero libusb dependency).
    const GUID guids[] = {
        {0x13eb360b, 0xbc1e, 0x46cb, {0xac, 0x8b, 0xef, 0x3d, 0xa4, 0x7b, 0x40, 0x62}},
        {0xdee824ef, 0x729b, 0x4a0e, {0x9c, 0x14, 0xb7, 0x11, 0x7d, 0x33, 0xa8, 0x17}}
    };

    std::map<std::string, AdapterInfo> found;
    for (const auto& guid : guids) {
        HDEVINFO hset = SetupDiGetClassDevsW(
            &guid, nullptr, nullptr, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (hset == INVALID_HANDLE_VALUE || hset == nullptr) continue;

        for (DWORD idx = 0;; ++idx) {
            SP_DEVICE_INTERFACE_DATA item{};
            item.cbSize = sizeof(item);
            if (!SetupDiEnumDeviceInterfaces(hset, nullptr, &guid, idx, &item)) break;

            DWORD req = 0;
            SetupDiGetDeviceInterfaceDetailW(hset, &item, nullptr, 0, &req, nullptr);
            if (req < sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W)) continue;

            std::vector<unsigned char> buf(req);
            auto* detail = reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W*>(buf.data());
            detail->cbSize = sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W);
            if (!SetupDiGetDeviceInterfaceDetailW(hset, &item, detail, req, nullptr, nullptr)) {
                continue;
            }

            std::string serial;
            if (!extract_a8fa_serial(detail->DevicePath, serial)) continue;
            if (found.find(serial) != found.end()) continue;

            bool busy = false;
            DWORD err = 0;
            HANDLE hfile = CreateFileW(
                detail->DevicePath,
                GENERIC_READ | GENERIC_WRITE,
                0,
                nullptr,
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED,
                nullptr);
            if (hfile == INVALID_HANDLE_VALUE || hfile == nullptr) {
                err = GetLastError();
                busy = true;
            } else {
                CloseHandle(hfile);
            }

            AdapterInfo info{};
            info.backend = Backend::GsUsbWinUsb;
            info.support_status = BackendSupportStatus::ExperimentalVerified;
            info.busy = busy;
            info.is_fd_ready = true;
            info.is_up = true;
            info.busy_error_code = busy ? static_cast<int>(err) : 0;
            info.mtu = 72;
            info.id = serial;
            info.label = "CANFD Analyser (A8FA:8598) - SN: " + serial;
            if (busy) {
                info.label += " [busy err=" + std::to_string(err) + "]";
            }
            info.status_note =
                "WinUSB/gs_usb (A8FA:8598) - verified separately; not blanket Windows support (slcan/gfcan planned)";

            found.emplace(serial, std::move(info));
        }
        SetupDiDestroyDeviceInfoList(hset);
    }

    std::vector<AdapterInfo> result;
    result.reserve(found.size());
    for (auto& kv : found) {
        result.push_back(std::move(kv.second));
    }
    return result;
}

#elif defined(__linux__)
namespace {

bool starts_with(const std::string& s, const char* prefix) {
    const std::size_t n = std::strlen(prefix);
    return s.size() >= n && std::memcmp(s.data(), prefix, n) == 0;
}

bool read_sysfs_ulong(const std::string& path, unsigned long& out, int base) {
    std::ifstream ifs(path);
    if (!ifs) return false;
    std::string token;
    if (!(ifs >> token)) return false;
    try {
        out = std::stoul(token, nullptr, base);
        return true;
    } catch (...) {
        return false;
    }
}

std::string read_sysfs_token(const std::string& path) {
    std::ifstream ifs(path);
    if (!ifs) return {};
    std::string token;
    if (!(ifs >> token)) return {};
    return token;
}

bool probe_ota_lock_busy(const std::string& name, int& busy_err_out) {
    busy_err_out = 0;
    if (name.empty() || name.size() >= IFNAMSIZ || name.find('/') != std::string::npos) {
        return false;
    }
    const std::string lock_path = "/tmp/dh116s-ota-" + name + ".lock";
    const int fd = ::open(lock_path.c_str(), O_RDONLY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK);
    if (fd < 0) {
        if (errno == EACCES || errno == EPERM) {
            busy_err_out = errno;
            return true;
        }
        return false;
    }
    int rc = -1;
    do {
        rc = ::flock(fd, LOCK_SH | LOCK_NB);
    } while (rc != 0 && errno == EINTR);
    const int err = (rc != 0) ? errno : 0;
    ::close(fd);
    if (rc != 0) {
        busy_err_out = err;
        return true;
    }
    return false;
}

}  // namespace

std::vector<AdapterInfo> enumerate_platform_adapters() {
    std::vector<std::string> names;
    DIR* dir = ::opendir("/sys/class/net");
    if (!dir) return {};
    while (struct dirent* ent = ::readdir(dir)) {
        std::string name(ent->d_name);
        if (starts_with(name, "can") || starts_with(name, "vcan") || starts_with(name, "slcan")) {
            names.push_back(std::move(name));
        }
    }
    ::closedir(dir);
    std::sort(names.begin(), names.end());

    const int sock = ::socket(AF_INET, SOCK_DGRAM | SOCK_CLOEXEC, 0);
    std::vector<AdapterInfo> result;
    result.reserve(names.size());

    for (const auto& name : names) {
        bool have_flags = false;
        bool is_up = false;
        int mtu = 0;

        if (sock >= 0 && name.size() < IFNAMSIZ) {
            struct ifreq ifr{};
            std::memcpy(ifr.ifr_name, name.data(), name.size());
            ifr.ifr_name[name.size()] = '\0';
            if (::ioctl(sock, SIOCGIFFLAGS, &ifr) == 0) {
                is_up = (ifr.ifr_flags & IFF_UP) != 0;
                have_flags = true;
            }
            if (::ioctl(sock, SIOCGIFMTU, &ifr) == 0) {
                mtu = ifr.ifr_mtu;
            }
        }
        if (!have_flags) {
            unsigned long flags = 0;
            if (read_sysfs_ulong("/sys/class/net/" + name + "/flags", flags, 0)) {
                is_up = (flags & IFF_UP) != 0u;
                have_flags = true;
            }
        }
        if (mtu <= 0) {
            unsigned long mtu_val = 0;
            if (read_sysfs_ulong("/sys/class/net/" + name + "/mtu", mtu_val, 10)) {
                mtu = static_cast<int>(mtu_val);
            }
        }

        const std::string operstate = read_sysfs_token("/sys/class/net/" + name + "/operstate");
        if (!have_flags && operstate == "up") {
            is_up = true;
        }

        int busy_err = 0;
        const bool busy = probe_ota_lock_busy(name, busy_err);
        const bool is_fd_ready = (mtu == static_cast<int>(CANFD_MTU));

        AdapterInfo info{};
        info.backend = Backend::SocketCan;
        info.support_status = BackendSupportStatus::OfficialBaseline;
        info.busy = busy;
        info.is_fd_ready = is_fd_ready;
        info.is_up = is_up;
        info.busy_error_code = busy ? busy_err : 0;
        info.mtu = mtu;
        info.id = name;
        info.label = operstate.empty()
            ? ("Linux SocketCAN (" + name + ")")
            : ("Linux SocketCAN (" + name + ", " + operstate + ")");
        info.status_note = (is_up && is_fd_ready)
            ? "Ready (CAN-FD UP)"
            : (!is_up ? "Interface DOWN" : "Non-FD MTU (requires fd on / MTU 72)");
        result.push_back(std::move(info));
    }

    if (sock >= 0) ::close(sock);
    return result;
}

#else

std::vector<AdapterInfo> enumerate_platform_adapters() {
    return {};
}

#endif

}  // namespace rphand::detail

namespace rphand {

std::vector<AdapterInfo> Hand::enumerate_adapters() {
    return detail::enumerate_platform_adapters();
}

}  // namespace rphand
