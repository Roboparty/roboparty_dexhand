#!/usr/bin/env python3

# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 Duanle

"""Convert rphand_ros/msg/DexHandState into sensor_msgs/msg/JointState."""

from __future__ import annotations

import time
from typing import Sequence, Tuple

try:
    import rclpy
    from rclpy.executors import ExternalShutdownException
    from rclpy.node import Node
    from rclpy.qos import (
        DurabilityPolicy,
        HistoryPolicy,
        QoSProfile,
        ReliabilityPolicy,
    )
    from rphand_ros.msg import DexHandState
    from sensor_msgs.msg import JointState
    _ROS_IMPORT_ERROR = None
except ImportError as _exc:  # pragma: no cover - allows offline unit testing without ROS 2
    rclpy = None
    ExternalShutdownException = Exception
    Node = object
    DurabilityPolicy = None
    HistoryPolicy = None
    QoSProfile = None
    ReliabilityPolicy = None
    DexHandState = None
    JointState = None
    _ROS_IMPORT_ERROR = _exc

POSITION_MIN: int = 0
POSITION_MAX: int = 10000

# Matches rphand::StateQuality and msg/DexHandState.msg.
STATE_QUALITY_UNINITIALIZED: int = 0
STATE_QUALITY_OK: int = 1
STATE_QUALITY_STALE: int = 2
STATE_QUALITY_LINK_LOST: int = 3
STATE_QUALITY_FAULT: int = 4

# Exact 2026-12-19 DH116S URDF active joint names and limits (rad),
# identical for DH116S-R000-A1 (right) and DH116S-L000-A1 (left) and
# synchronized with python/rphand/kinematics.py.
ACTIVE_JOINTS: Tuple[str, ...] = (
    "finger11",
    "finger12",
    "finger21",
    "finger31",
    "finger41",
    "finger51",
)

ACTIVE_LIMITS_RAD: Tuple[Tuple[float, float], ...] = (
    (0.0, 1.527163),  # finger11
    (0.0, 1.134464),  # finger12
    (0.0, 1.256637),  # finger21
    (0.0, 1.256637),  # finger31
    (0.0, 1.256637),  # finger41
    (0.0, 1.256637),  # finger51
)

# Exact 2026-12-19 DH116S URDF passive mimic joint names, driver indices,
# linear coupling (multiplier, offset), and limits (rad).
MIMIC_JOINTS: Tuple[str, ...] = (
    "finger13",
    "finger22",
    "finger32",
    "finger42",
    "finger52",
)

MIMIC_DRIVER_INDEX: Tuple[int, ...] = (1, 2, 3, 4, 5)

MIMIC_LIMITS_RAD: Tuple[Tuple[float, float], ...] = (
    (0.0, 1.13),  # finger13
    (0.0, 1.75),  # finger22
    (0.0, 1.75),  # finger32
    (0.0, 1.75),  # finger42
    (0.0, 1.75),  # finger52
)

URDF_MIMIC_LINEAR: Tuple[Tuple[float, float], ...] = (
    (0.8626, -0.003015929),  # finger13 <- finger12
    (1.4238, -0.064994316),  # finger22 <- finger21
    (1.451, -0.075338882),   # finger32 <- finger31
    (1.4752, -0.080705770),  # finger42 <- finger41
    (1.3517, -0.085489717),  # finger52 <- finger51
)

JOINT_NAMES: Tuple[str, ...] = ACTIVE_JOINTS + MIMIC_JOINTS


def _clamp(value: float, lo: float, hi: float) -> float:
    if value < lo:
        return lo
    if value > hi:
        return hi
    return value


def normalize_direction(direction: str) -> str:
    """Validate and normalize hand direction ('right' or 'left')."""
    if not isinstance(direction, str):
        raise ValueError(f"Unsupported direction: {direction!r} (expected 'right' or 'left')")
    normalized = direction.strip().lower()
    if normalized not in ("right", "left"):
        raise ValueError(f"Unsupported direction: {direction!r} (expected 'right' or 'left')")
    return normalized


def positions_to_active_rad(positions: Sequence[float]) -> Tuple[float, ...]:
    """Map 6 stroke counts [0..10000] linearly to URDF active joint limits (rad)."""
    if len(positions) != 6:
        raise ValueError(f"positions must have length 6, got {len(positions)}")
    span = float(POSITION_MAX - POSITION_MIN)
    out = []
    for idx in range(6):
        u = _clamp((float(positions[idx]) - POSITION_MIN) / span, 0.0, 1.0)
        lo, hi = ACTIVE_LIMITS_RAD[idx]
        out.append(lo + u * (hi - lo))
    return tuple(out)


def resolve_mimic_rad(
    active_rad: Sequence[float],
    *,
    clamp_mimic: bool = True,
) -> Tuple[float, ...]:
    """Compute the 5 passive URDF mimic joint angles (rad) from 6 active angles (rad)."""
    if len(active_rad) != 6:
        raise ValueError(f"active_rad must have length 6, got {len(active_rad)}")
    out = []
    for idx in range(5):
        driver_angle = float(active_rad[MIMIC_DRIVER_INDEX[idx]])
        mult, offset = URDF_MIMIC_LINEAR[idx]
        val = mult * driver_angle + offset
        if clamp_mimic:
            lo, hi = MIMIC_LIMITS_RAD[idx]
            val = _clamp(val, lo, hi)
        out.append(val)
    return tuple(out)


def positions_to_joint_positions(
    positions: Sequence[float],
    *,
    clamp_mimic: bool = True,
) -> Tuple[Tuple[str, ...], Tuple[float, ...]]:
    """Convert 6 motor stroke counts [0..10000] to all 11 URDF revolute joint angles (rad)."""
    active = positions_to_active_rad(positions)
    mimic = resolve_mimic_rad(active, clamp_mimic=clamp_mimic)
    return JOINT_NAMES, active + mimic


def should_publish_state(
    feedback_valid: bool,
    state_quality: int,
    *,
    publish_stale: bool = False,
    publish_uninitialized: bool = False,
) -> bool:
    """Return True if a DexHandState message should be published to joint_states."""
    if feedback_valid and state_quality == STATE_QUALITY_OK:
        return True
    if state_quality == STATE_QUALITY_UNINITIALIZED:
        return publish_uninitialized
    return publish_stale


class StateToJointStateNode(Node):
    """Bridge rphand_ros/msg/DexHandState to sensor_msgs/msg/JointState."""

    def __init__(self) -> None:
        if _ROS_IMPORT_ERROR is not None:
            raise RuntimeError("ROS 2 Python packages are required to run StateToJointStateNode") from _ROS_IMPORT_ERROR
        super().__init__("state_to_joint_state")
        self.declare_parameter("direction", "right")
        self.declare_parameter("publish_stale", False)
        self.declare_parameter("publish_uninitialized", False)
        self.declare_parameter("clamp_mimic", True)

        self._direction = normalize_direction(str(self.get_parameter("direction").value))
        self._publish_stale = bool(self.get_parameter("publish_stale").value)
        self._publish_uninitialized = bool(self.get_parameter("publish_uninitialized").value)
        self._clamp_mimic = bool(self.get_parameter("clamp_mimic").value)
        self._last_skip_log_time = 0.0

        state_qos = QoSProfile(
            history=HistoryPolicy.KEEP_LAST,
            depth=1,
            reliability=ReliabilityPolicy.RELIABLE,
            durability=DurabilityPolicy.VOLATILE,
        )
        joint_state_qos = QoSProfile(
            history=HistoryPolicy.KEEP_LAST,
            depth=10,
            reliability=ReliabilityPolicy.RELIABLE,
            durability=DurabilityPolicy.VOLATILE,
        )

        self._publisher = self.create_publisher(JointState, "joint_states", joint_state_qos)
        self._subscription = self.create_subscription(
            DexHandState,
            "state",
            self._on_state,
            state_qos,
        )
        self.get_logger().info(
            f"state_to_joint_state ready: direction={self._direction}, "
            f"publish_stale={self._publish_stale}, "
            f"publish_uninitialized={self._publish_uninitialized}, "
            f"clamp_mimic={self._clamp_mimic}"
        )

    def _on_state(self, msg: DexHandState) -> None:
        if not should_publish_state(
            bool(msg.feedback_valid),
            int(msg.state_quality),
            publish_stale=self._publish_stale,
            publish_uninitialized=self._publish_uninitialized,
        ):
            now_mono = time.monotonic()
            if now_mono - self._last_skip_log_time >= 5.0:
                self._last_skip_log_time = now_mono
                self.get_logger().debug(
                    f"Skipping state: feedback_valid={msg.feedback_valid}, "
                    f"state_quality={msg.state_quality}, age_ms={msg.feedback_age_ms}"
                )
            return

        if len(msg.positions) != 6:
            self.get_logger().warning(
                f"Ignoring DexHandState with unexpected positions length {len(msg.positions)}"
            )
            return

        names, rad_values = positions_to_joint_positions(
            msg.positions,
            clamp_mimic=self._clamp_mimic,
        )
        joint_msg = JointState()
        if msg.header.stamp.sec != 0 or msg.header.stamp.nanosec != 0:
            joint_msg.header.stamp = msg.header.stamp
        else:
            joint_msg.header.stamp = self.get_clock().now().to_msg()
        joint_msg.header.frame_id = msg.header.frame_id
        joint_msg.name = list(names)
        joint_msg.position = list(rad_values)
        self._publisher.publish(joint_msg)


def main() -> None:
    if _ROS_IMPORT_ERROR is not None:
        raise _ROS_IMPORT_ERROR
    rclpy.init()
    node = StateToJointStateNode()
    try:
        rclpy.spin(node)
    except (KeyboardInterrupt, ExternalShutdownException):
        pass
    finally:
        node.destroy_node()
        rclpy.try_shutdown()


if __name__ == "__main__":
    main()
