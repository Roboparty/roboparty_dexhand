// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 IcedVodka
// Copyright (C) 2026 wentywenty
// Copyright (C) 2026 cwl
// Copyright (C) 2026 Guangxin YANG
// Copyright (C) 2026 Duanle

#pragma once

#include <cerrno>
#include <fcntl.h>
#include <net/if.h>
#include <string>
#include <sys/file.h>
#include <sys/stat.h>
#include <unistd.h>

namespace rphand::detail {
// SDK sessions share the interface; external OTA tools hold the same lock.
// Keep the legacy name for compatibility with scripts/ota.py and the standalone DH116S updater.
class InterfaceLock {
public:
    InterfaceLock() = default;
    ~InterfaceLock() { close(); }
    InterfaceLock(const InterfaceLock&) = delete;
    InterfaceLock& operator=(const InterfaceLock&) = delete;

    bool open(const std::string& name) {
        close();
        if (name.empty() || name.size() >= IFNAMSIZ || name.find('/') != std::string::npos) {
            errno = EINVAL;
            return false;
        }
        const auto path = "/tmp/dh116s-ota-" + name + ".lock";
        const int flags = O_RDONLY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK;
        fd_ = ::open(path.c_str(), flags);
        if (fd_ < 0 && errno == ENOENT) {
            // Use 0666 + best-effort fchmod(0666) so multi-user Ubuntu 24 setups
            // and restrictive umasks do not lock out other non-root users.
            fd_ = ::open(path.c_str(), flags | O_CREAT | O_EXCL, 0666);
            if (fd_ >= 0) {
                const int saved_errno = errno;
                (void)::fchmod(fd_, 0666);
                errno = saved_errno;
            } else if (errno == EEXIST) {
                fd_ = ::open(path.c_str(), flags);
            }
        }
        if (fd_ < 0) return false;
        struct stat info{};
        if (::fstat(fd_, &info) != 0) return fail();
        if (!S_ISREG(info.st_mode)) {
            errno = EINVAL;
            return fail();
        }
        int rc = -1;
        do {
            rc = ::flock(fd_, LOCK_SH | LOCK_NB);
        } while (rc != 0 && errno == EINTR);
        if (rc != 0) return fail();
        return true;
    }

    void close() {
        if (fd_ >= 0) ::close(fd_);
        fd_ = -1;
    }

private:
    bool fail() {
        const int error = errno;
        close();
        errno = error;
        return false;
    }
    int fd_ = -1;
};
}  // namespace rphand::detail
