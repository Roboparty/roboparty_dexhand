#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 Duanle
# Run only shell functions, never the host's ip, sudo or modprobe.
set -euo pipefail
setup="$(dirname "$0")/../scripts/setup_socketcan.sh"
simulate() (
    sudo() { "$@"; }
    modprobe() { :; }
    ip() {
        case "$*" in
            'link set dev mock0 type can '*)
                printf '%s\n' "$*"
                if [[ "$*" == *' restart-ms '* ]]; then
                    printf 'Device does not support restart from Bus Off\n' >&2
                    return 2
                fi
                ;;
            'link set dev mock0 txqueuelen '*' up') exit 0 ;;
            'link show dev mock0'|'link set dev mock0 down') : ;;
            *) exit 90 ;;
        esac
    }
    # Stop at the successful up request, before accessing the real sysfs.
    source "$setup" "$@" mock0
)

result=$(simulate)
[[ "$result" == 'link set dev mock0 type can bitrate 1000000 sample-point 0.80 dbitrate 5000000 dsample-point 0.75 fd on' ]]
if error=$(simulate --restart-ms 100 2>&1); then
    printf 'Unsupported explicit restart-ms was silently accepted\n' >&2
    exit 1
fi
[[ "$error" == *'Device does not support restart'* && "$error" != *'rejected explicit sample-point'* ]]
