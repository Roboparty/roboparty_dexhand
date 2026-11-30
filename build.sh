#!/usr/bin/env bash

# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 IcedVodka
# Copyright (C) 2026 wentywenty
# Copyright (C) 2026 cwl
# Copyright (C) 2026 Guangxin YANG

# Build independent C++, Python and ROS artifacts from the same SDK sources.
set -euo pipefail
rphand_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
rphand_mode="${1:-all}"
if [[ $# -gt 1 ]]; then
    printf 'Usage: bash build.sh [cpp|python|ros|all]\n' >&2
    exit 2
fi
case "$rphand_mode" in
    cpp|python|ros|all) ;;
    -h|--help) printf 'Usage: bash build.sh [cpp|python|ros|all]\n'; exit 0 ;;
    *) printf 'Unknown build mode: %s\n' "$rphand_mode" >&2; exit 2 ;;
esac
rphand_jobs="${RPHAND_BUILD_JOBS:-2}"
if [[ "$rphand_mode" == cpp || "$rphand_mode" == all ]]; then
    cmake -S "$rphand_root" -B "$rphand_root/build/cpp" \
        -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF \
        -DRPHAND_BUILD_PYTHON=OFF -DRPHAND_BUILD_DEMO=ON \
        -DCMAKE_INSTALL_PREFIX="$rphand_root/install/cpp"
    cmake --build "$rphand_root/build/cpp" --parallel "$rphand_jobs"
    cmake --install "$rphand_root/build/cpp"
fi
if [[ "$rphand_mode" == python || "$rphand_mode" == all ]]; then
    rphand_python="${RPHAND_PYTHON:-/usr/bin/python3}"
    if ! "$rphand_python" -m build --version >/dev/null 2>&1; then
        printf 'python -m build not available: %s -m pip install build\n' "$rphand_python" >&2
        exit 1
    fi
    "$rphand_python" -m build --outdir "$rphand_root/dist" "$rphand_root"
    printf 'Wheel and sdist written to %s/dist\n' "$rphand_root"
fi
if [[ "$rphand_mode" == ros || "$rphand_mode" == all ]]; then
    rphand_ros_setup="${ROS_SETUP:-/opt/ros/${ROS_DISTRO:-jazzy}/setup.bash}"
    if [[ ! -f "$rphand_ros_setup" ]]; then
        printf 'ROS 2 environment not found: %s (set ROS_SETUP or ROS_DISTRO). Use cpp or python for standalone builds.\n' "$rphand_ros_setup" >&2
        exit 1
    fi
    set +u
    source "$rphand_ros_setup"
    set -u
    cd "$rphand_root"
    CMAKE_BUILD_PARALLEL_LEVEL="$rphand_jobs" colcon --log-base build/ros-log build \
        --base-paths ros2 --build-base build/ros --install-base install/ros \
        --cmake-args -DCMAKE_BUILD_TYPE=Release -DBUILD_TESTING=OFF
fi
