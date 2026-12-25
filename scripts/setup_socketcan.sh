#!/usr/bin/env bash

# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 Duanle

# Configure a Linux SocketCAN CAN-FD interface (default: can0 at 1M/5M BRS FD ON)
# or create a virtual CAN-FD interface (vcan0, MTU 72) for hardware-free testing.

set -euo pipefail

IFACE="can0"
VIRTUAL=0
DOWN_ONLY=0
BITRATE=1000000
DBITRATE=5000000
SAMPLE_POINT="0.80"
DSAMPLE_POINT="0.75"
TXQUEUELEN=1000
RESTART_MS=""

usage() {
    cat <<'EOF'
Usage: setup_socketcan.sh [options] [interface]

Configure a Linux SocketCAN interface for DH116S rev13 (CAN-FD 1M/5M BRS, MTU 72)
or create a virtual CAN-FD interface (vcan0, MTU 72) for hardware-free testing.

Options:
  -i, --interface <name>     SocketCAN interface name (default: can0; vcan* implies --vcan)
      --vcan                 Create/configure a virtual CAN-FD interface (e.g. vcan0, MTU 72)
      --bitrate <bps>        Arbitration bitrate in bps (default: 1000000)
      --dbitrate <bps>       Data phase bitrate in bps (default: 5000000)
      --sample-point <val>   Arbitration sample point (default: 0.80)
      --dsample-point <val>  Data phase sample point (default: 0.75)
      --txqueuelen <len>     Interface TX queue length (default: 1000)
      --restart-ms <ms>      Set bus-off restart delay if supported (default: leave unchanged)
      --down                 Bring the interface down and exit
  -h, --help                 Show this help message

Examples:
  ./scripts/setup_socketcan.sh                         # Configure can0 at 1M/5M BRS FD ON
  ./scripts/setup_socketcan.sh can1                    # Configure can1 at 1M/5M BRS FD ON
  ./scripts/setup_socketcan.sh --vcan vcan0            # Create virtual CAN-FD vcan0 (MTU 72)
  ./scripts/setup_socketcan.sh --down can0             # Bring can0 down
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        -i|--interface)
            [[ $# -ge 2 ]] || { printf 'Missing value for %s\n' "$1" >&2; exit 2; }
            IFACE="$2"
            shift 2
            ;;
        --vcan)
            VIRTUAL=1
            shift
            ;;
        --bitrate)
            [[ $# -ge 2 ]] || { printf 'Missing value for %s\n' "$1" >&2; exit 2; }
            BITRATE="$2"
            shift 2
            ;;
        --dbitrate)
            [[ $# -ge 2 ]] || { printf 'Missing value for %s\n' "$1" >&2; exit 2; }
            DBITRATE="$2"
            shift 2
            ;;
        --sample-point)
            [[ $# -ge 2 ]] || { printf 'Missing value for %s\n' "$1" >&2; exit 2; }
            SAMPLE_POINT="$2"
            shift 2
            ;;
        --dsample-point)
            [[ $# -ge 2 ]] || { printf 'Missing value for %s\n' "$1" >&2; exit 2; }
            DSAMPLE_POINT="$2"
            shift 2
            ;;
        --txqueuelen)
            [[ $# -ge 2 ]] || { printf 'Missing value for %s\n' "$1" >&2; exit 2; }
            TXQUEUELEN="$2"
            shift 2
            ;;
        --restart-ms)
            [[ $# -ge 2 ]] || { printf 'Missing value for %s\n' "$1" >&2; exit 2; }
            [[ "$2" =~ ^[0-9]+$ ]] || { printf 'Invalid restart delay\n' >&2; exit 2; }
            RESTART_MS="$2"
            shift 2
            ;;
        --down)
            DOWN_ONLY=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        -*)
            printf 'Unknown option: %s\n' "$1" >&2
            usage >&2
            exit 2
            ;;
        *)
            IFACE="$1"
            shift
            ;;
    esac
done

if [[ "$IFACE" == vcan* ]]; then
    VIRTUAL=1
fi

if [[ "$(uname -s)" != "Linux" ]]; then
    printf 'Error: setup_socketcan.sh requires Linux SocketCAN (current OS: %s)\n' "$(uname -s)" >&2
    exit 1
fi

if ! command -v ip >/dev/null 2>&1; then
    printf 'Error: iproute2 (`ip`) not found. Install with: sudo apt-get install iproute2\n' >&2
    exit 1
fi

SUDO=""
if [[ "${EUID:-$(id -u)}" -ne 0 ]]; then
    if command -v sudo >/dev/null 2>&1; then
        SUDO="sudo"
    else
        printf 'Error: root privileges or sudo required to configure SocketCAN interfaces\n' >&2
        exit 1
    fi
fi

if [[ "$DOWN_ONLY" -eq 1 ]]; then
    $SUDO ip link set dev "$IFACE" down
    ip -details link show dev "$IFACE"
    exit 0
fi

# Best-effort load of core SocketCAN kernel modules.
if command -v modprobe >/dev/null 2>&1; then
    $SUDO modprobe can >/dev/null 2>&1 || true
    $SUDO modprobe can_raw >/dev/null 2>&1 || true
fi

if [[ "$VIRTUAL" -eq 1 ]]; then
    if command -v modprobe >/dev/null 2>&1; then
        $SUDO modprobe vcan
    fi
    if ! ip link show dev "$IFACE" >/dev/null 2>&1; then
        $SUDO ip link add dev "$IFACE" type vcan
    fi
    $SUDO ip link set dev "$IFACE" mtu 72
    $SUDO ip link set dev "$IFACE" up
else
    if ! ip link show dev "$IFACE" >/dev/null 2>&1; then
        printf 'Error: SocketCAN interface "%s" not found.\n' "$IFACE" >&2
        printf 'Available network interfaces:\n' >&2
        ip -brief link show >&2
        exit 1
    fi
    $SUDO ip link set dev "$IFACE" down
    if ! $SUDO ip link set dev "$IFACE" type can \
        bitrate "$BITRATE" sample-point "$SAMPLE_POINT" \
        dbitrate "$DBITRATE" dsample-point "$DSAMPLE_POINT" \
        fd on; then
        printf '[setup_socketcan] Timing setup failed (%s/%s); retrying with driver defaults\n' \
            "$SAMPLE_POINT" "$DSAMPLE_POINT" >&2
        $SUDO ip link set dev "$IFACE" type can \
            bitrate "$BITRATE" dbitrate "$DBITRATE" fd on
    fi
    # Some gs_usb adapters do not implement automatic bus-off recovery.
    if [[ -n "$RESTART_MS" ]]; then
        $SUDO ip link set dev "$IFACE" type can restart-ms "$RESTART_MS" || exit $?
    fi
    $SUDO ip link set dev "$IFACE" txqueuelen "$TXQUEUELEN" up
fi

printf '[setup_socketcan] Configured %s:\n' "$IFACE"
ip -details link show dev "$IFACE"

mtu="$(cat "/sys/class/net/$IFACE/mtu" 2>/dev/null || echo 0)"
if [[ "$mtu" != "72" ]]; then
    printf '[setup_socketcan] Error: expected CAN-FD MTU=72 on %s, observed MTU=%s\n' "$IFACE" "$mtu" >&2
    exit 1
fi
