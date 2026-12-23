# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 Duanle

"""Pure-Python DH116S forward kinematics, analytic fingertip Jacobian, and SDK unit conversions.

All geometry constants are embedded verbatim from the 2026-12-19 DH116S URDF/MJCF
reference models (DH116S-R000-A1 / DH116S-L000-A1) and ``src/rphand/protocol.cpp``.
Zero third-party runtime dependencies (stdlib ``math`` only).
"""

from __future__ import annotations

from dataclasses import dataclass
import math
from typing import Dict, Mapping, Optional, Sequence, Tuple, Union

try:
    from ._core import HandDirection  # type: ignore[import-not-found]
except ImportError:  # pragma: no cover - pure-Python fallback when _core is not built
    from enum import Enum

    class HandDirection(Enum):  # type: ignore[no-redef]
        Unknown = 0
        Right = 1
        Left = 2


Vec3 = Tuple[float, float, float]
Mat3 = Tuple[Vec3, Vec3, Vec3]
Axes6Float = Tuple[float, float, float, float, float, float]
Axes6Int = Tuple[int, int, int, int, int, int]
Axes5Float = Tuple[float, float, float, float, float]
PolyCoef5 = Tuple[float, float, float, float, float]
HandDirectionLike = Union[HandDirection, str]

POSITION_MIN: int = 0
POSITION_MAX: int = 10000

ACTIVE_JOINTS: Tuple[str, ...] = (
    "finger11",
    "finger12",
    "finger21",
    "finger31",
    "finger41",
    "finger51",
)

MIMIC_JOINTS: Tuple[str, ...] = (
    "finger13",
    "finger22",
    "finger32",
    "finger42",
    "finger52",
)

FINGER_NAMES: Tuple[str, ...] = (
    "thumb",
    "index",
    "middle",
    "ring",
    "pinky",
)

_FINGER_TO_TIP_LINK: Dict[str, str] = {
    "thumb": "finger14_link",
    "index": "finger23_link",
    "middle": "finger33_link",
    "ring": "finger43_link",
    "pinky": "finger53_link",
}

# SDK physical angle limits (degrees) for DH116S (type == 2 in src/rphand/protocol.cpp).
SDK_MIN_ANGLE_DEG: Axes6Float = (0.0, 0.0, 0.0, 0.0, 0.0, 0.0)
SDK_MAX_ANGLE_DEG: Axes6Float = (91.0, 59.0, 72.0, 72.0, 72.0, 74.0)

# Finger-linkage calibration coefficients (a, b, c) for axes 2..5 verbatim from protocol.cpp.
_FOUR_FINGER_LINKAGE_FORMULA: Tuple[Vec3, Vec3, Vec3, Vec3] = (
    (-0.0051, 1.4017, 0.4650),  # axis 2: index
    (-0.0043, 1.3244, 0.2225),  # axis 3: middle
    (-0.0048, 1.3605, 0.3793),  # axis 4: ring
    (-0.0056, 1.4499, 0.4579),  # axis 5: pinky
)

# Active joint limits (rad) - identical for Right and Left 2026-12-19 URDF/MJCF.
ACTIVE_LIMITS_RAD: Tuple[Tuple[float, float], ...] = (
    (0.0, 1.527163),  # finger11
    (0.0, 1.134464),  # finger12
    (0.0, 1.256637),  # finger21
    (0.0, 1.256637),  # finger31
    (0.0, 1.256637),  # finger41
    (0.0, 1.256637),  # finger51
)

# Passive mimic joint limits (rad) - identical for Right and Left 2026-12-19 URDF/MJCF.
MIMIC_LIMITS_RAD: Tuple[Tuple[float, float], ...] = (
    (0.0, 1.13),  # finger13
    (0.0, 1.75),  # finger22
    (0.0, 1.75),  # finger32
    (0.0, 1.75),  # finger42
    (0.0, 1.75),  # finger52
)

# Passive mimic driver index in ACTIVE_JOINTS.
_MIMIC_DRIVER_INDEX: Tuple[int, ...] = (1, 2, 3, 4, 5)

# URDF linear mimic coefficients (multiplier, offset) verbatim from 2026-12-19 hand.urdf.
_URDF_MIMIC_LINEAR: Tuple[Tuple[float, float], ...] = (
    (0.8626, -0.003015929),  # finger13 <- finger12
    (1.4238, -0.064994316),  # finger22 <- finger21
    (1.451, -0.075338882),   # finger32 <- finger31
    (1.4752, -0.080705770),  # finger42 <- finger41
    (1.3517, -0.085489717),  # finger52 <- finger51
)

# MJCF quadratic equality polycoef (rad) verbatim from 2026-12-19 DH116S-{R,L}000-A1.xml.
_MJCF_MIMIC_POLYCOEF: Tuple[PolyCoef5, ...] = (
    (-0.015082, 0.929, -0.045837, 0.0, 0.0),  # finger13 <- finger12
    (0.038265, 0.8847, 0.383882, 0.0, 0.0),   # finger22 <- finger21
    (0.035946, 0.8485, 0.435448, 0.0, 0.0),   # finger32 <- finger31
    (0.043170, 0.8321, 0.452637, 0.0, 0.0),   # finger42 <- finger41
    (0.035218, 0.7349, 0.429718, 0.0, 0.0),   # finger52 <- finger51
)

_IDENTITY_MAT3: Mat3 = (
    (1.0, 0.0, 0.0),
    (0.0, 1.0, 0.0),
    (0.0, 0.0, 1.0),
)


def _clamp(value: float, lo: float, hi: float) -> float:
    if value < lo:
        return lo
    if value > hi:
        return hi
    return value


def _vec_add(a: Vec3, b: Vec3) -> Vec3:
    return (a[0] + b[0], a[1] + b[1], a[2] + b[2])


def _vec_sub(a: Vec3, b: Vec3) -> Vec3:
    return (a[0] - b[0], a[1] - b[1], a[2] - b[2])


def _vec_cross(a: Vec3, b: Vec3) -> Vec3:
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


def _mat3_mul(a: Mat3, b: Mat3) -> Mat3:
    return (
        (
            a[0][0] * b[0][0] + a[0][1] * b[1][0] + a[0][2] * b[2][0],
            a[0][0] * b[0][1] + a[0][1] * b[1][1] + a[0][2] * b[2][1],
            a[0][0] * b[0][2] + a[0][1] * b[1][2] + a[0][2] * b[2][2],
        ),
        (
            a[1][0] * b[0][0] + a[1][1] * b[1][0] + a[1][2] * b[2][0],
            a[1][0] * b[0][1] + a[1][1] * b[1][1] + a[1][2] * b[2][1],
            a[1][0] * b[0][2] + a[1][1] * b[1][2] + a[1][2] * b[2][2],
        ),
        (
            a[2][0] * b[0][0] + a[2][1] * b[1][0] + a[2][2] * b[2][0],
            a[2][0] * b[0][1] + a[2][1] * b[1][1] + a[2][2] * b[2][1],
            a[2][0] * b[0][2] + a[2][1] * b[1][2] + a[2][2] * b[2][2],
        ),
    )


def _mat3_vec(m: Mat3, v: Vec3) -> Vec3:
    return (
        m[0][0] * v[0] + m[0][1] * v[1] + m[0][2] * v[2],
        m[1][0] * v[0] + m[1][1] * v[1] + m[1][2] * v[2],
        m[2][0] * v[0] + m[2][1] * v[1] + m[2][2] * v[2],
    )


def _rot_rpy(roll: float, pitch: float, yaw: float) -> Mat3:
    """URDF RPY rotation matrix: Rz(yaw) @ Ry(pitch) @ Rx(roll)."""
    cr, sr = math.cos(roll), math.sin(roll)
    cp, sp = math.cos(pitch), math.sin(pitch)
    cy, sy = math.cos(yaw), math.sin(yaw)
    return (
        (cy * cp, cy * sp * sr - sy * cr, cy * sp * cr + sy * sr),
        (sy * cp, sy * sp * sr + cy * cr, sy * sp * cr - cy * sr),
        (-sp, cp * sr, cp * cr),
    )


def _rot_axis(axis: Vec3, rad: float) -> Mat3:
    """Rodrigues rotation matrix about ``axis`` by ``rad`` radians."""
    norm = math.sqrt(axis[0] * axis[0] + axis[1] * axis[1] + axis[2] * axis[2])
    if norm < 1e-12 or abs(rad) < 1e-15:
        return _IDENTITY_MAT3
    x, y, z = axis[0] / norm, axis[1] / norm, axis[2] / norm
    c, s = math.cos(rad), math.sin(rad)
    oc = 1.0 - c
    return (
        (c + x * x * oc, x * y * oc - z * s, x * z * oc + y * s),
        (y * x * oc + z * s, c + y * y * oc, y * z * oc - x * s),
        (z * x * oc - y * s, z * y * oc + x * s, c + z * z * oc),
    )


def normalize_hand_direction(direction: HandDirectionLike) -> HandDirection:
    """Normalize HandDirection enum or string ('Right'/'Left'/'right'/'left')."""
    if isinstance(direction, str):
        key = direction.strip().lower()
        if key == "right":
            return HandDirection.Right
        if key == "left":
            return HandDirection.Left
        raise ValueError(f"Unsupported hand direction: {direction!r} (expected 'Right' or 'Left')")
    name = getattr(direction, "name", None)
    if name == "Right" or direction == HandDirection.Right:
        return HandDirection.Right
    if name == "Left" or direction == HandDirection.Left:
        return HandDirection.Left
    raise ValueError(f"Unsupported hand direction: {direction!r} (expected HandDirection.Right or HandDirection.Left)")


@dataclass(frozen=True)
class Transform3D:
    """Rigid 3D transform (rotation matrix + translation in meters)."""

    rotation: Mat3
    translation: Vec3

    @classmethod
    def identity(cls) -> "Transform3D":
        return cls(_IDENTITY_MAT3, (0.0, 0.0, 0.0))

    def transform_point(self, point: Vec3) -> Vec3:
        r = _mat3_vec(self.rotation, point)
        return (
            r[0] + self.translation[0],
            r[1] + self.translation[1],
            r[2] + self.translation[2],
        )

    def rotate_vector(self, vector: Vec3) -> Vec3:
        return _mat3_vec(self.rotation, vector)

    def compose(self, other: "Transform3D") -> "Transform3D":
        rot = _mat3_mul(self.rotation, other.rotation)
        trans = self.transform_point(other.translation)
        return Transform3D(rot, trans)

    def as_matrix4x4(
        self,
    ) -> Tuple[
        Tuple[float, float, float, float],
        Tuple[float, float, float, float],
        Tuple[float, float, float, float],
        Tuple[float, float, float, float],
    ]:
        r = self.rotation
        t = self.translation
        return (
            (r[0][0], r[0][1], r[0][2], t[0]),
            (r[1][0], r[1][1], r[1][2], t[1]),
            (r[2][0], r[2][1], r[2][2], t[2]),
            (0.0, 0.0, 0.0, 1.0),
        )


@dataclass(frozen=True)
class JointSpec:
    """Kinematic specification for a single URDF joint."""

    name: str
    joint_type: str
    parent: str
    child: str
    origin_xyz: Vec3
    origin_rpy: Vec3
    axis: Vec3 = (0.0, 0.0, 0.0)
    lower: float = 0.0
    upper: float = 0.0
    mimic_driver: Optional[str] = None
    mimic_multiplier: float = 1.0
    mimic_offset: float = 0.0
    mjcf_polycoef: Optional[PolyCoef5] = None


@dataclass(frozen=True)
class _HandModelData:
    robot_name: str
    direction: HandDirection
    palmar_sign: float  # -1.0 for Right (-Y palmar), +1.0 for Left (+Y palmar)
    joints: Tuple[JointSpec, ...]
    urdf_pad_centroids: Mapping[str, Vec3]
    stl_pad_centroids: Mapping[str, Vec3]


# Exact 2026-12-19 DH116S-R000-A1 (Right) specification.
_RIGHT_JOINTS: Tuple[JointSpec, ...] = (
    JointSpec(
        name="finger11",
        joint_type="revolute",
        parent="base_link",
        child="finger11_link",
        origin_xyz=(0.019011443942029, -0.00780399999999971, 0.0343199999999998),
        origin_rpy=(0.0, 0.0, 1.4189526818714),
        axis=(0.0, 0.0, -1.0),
        lower=0.0,
        upper=1.527163,
    ),
    JointSpec(
        name="finger12",
        joint_type="revolute",
        parent="finger11_link",
        child="finger12_link",
        origin_xyz=(-0.00241716818193387, -0.0149999999957004, 0.00671430739411609),
        origin_rpy=(0.914460600969039, -0.26179938779915, 0.0),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.134464,
    ),
    JointSpec(
        name="finger13",
        joint_type="revolute",
        parent="finger12_link",
        child="finger13_link",
        origin_xyz=(0.00598654106733671, -0.0125165261747051, 0.0381626484720598),
        origin_rpy=(0.382919042912385, 0.147573481949468, 0.0154304498115495),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.13,
        mimic_driver="finger12",
        mimic_multiplier=0.8626,
        mimic_offset=-0.003015929,
        mjcf_polycoef=(-0.015082, 0.929, -0.045837, 0.0, 0.0),
    ),
    JointSpec(
        name="finger14",
        joint_type="fixed",
        parent="finger13_link",
        child="finger14_link",
        origin_xyz=(0.0, 0.0, 0.0),
        origin_rpy=(0.0, 0.0, 0.0),
    ),
    JointSpec(
        name="finger21",
        joint_type="revolute",
        parent="base_link",
        child="finger21_link",
        origin_xyz=(0.0262687686016299, 0.00528244145664834, 0.0838772330726273),
        origin_rpy=(0.184030828348921, 0.0900710961718212, 0.0),
        axis=(1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.256637,
    ),
    JointSpec(
        name="finger22",
        joint_type="revolute",
        parent="finger21_link",
        child="finger22_link",
        origin_xyz=(0.0, 0.0, 0.028026675184573),
        origin_rpy=(0.0, 0.0, 0.0),
        axis=(1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.75,
        mimic_driver="finger21",
        mimic_multiplier=1.4238,
        mimic_offset=-0.064994316,
        mjcf_polycoef=(0.038265, 0.8847, 0.383882, 0.0, 0.0),
    ),
    JointSpec(
        name="finger23",
        joint_type="fixed",
        parent="finger22_link",
        child="finger23_link",
        origin_xyz=(0.0, 0.0, 0.0),
        origin_rpy=(0.0, 0.0, 0.0),
    ),
    JointSpec(
        name="finger31",
        joint_type="revolute",
        parent="base_link",
        child="finger31_link",
        origin_xyz=(0.00874401205559361, 0.00650966935499851, 0.0881661201014335),
        origin_rpy=(0.175821944347936, 0.05205044550937, -0.0495268334341439),
        axis=(1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.256637,
    ),
    JointSpec(
        name="finger32",
        joint_type="revolute",
        parent="finger31_link",
        child="finger32_link",
        origin_xyz=(0.0, -0.000265259842373017, 0.0325298807757662),
        origin_rpy=(0.0, 0.0, 0.0),
        axis=(1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.75,
        mimic_driver="finger31",
        mimic_multiplier=1.451,
        mimic_offset=-0.075338882,
        mjcf_polycoef=(0.035946, 0.8485, 0.435448, 0.0, 0.0),
    ),
    JointSpec(
        name="finger33",
        joint_type="fixed",
        parent="finger32_link",
        child="finger33_link",
        origin_xyz=(0.0, 0.0, 0.0),
        origin_rpy=(0.0, 0.0, 0.0),
    ),
    JointSpec(
        name="finger41",
        joint_type="revolute",
        parent="base_link",
        child="finger41_link",
        origin_xyz=(-0.00884629646917347, 0.007306751562741, 0.0874130612220856),
        origin_rpy=(0.185216698200614, -0.0252760066009568, 0.0),
        axis=(1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.256637,
    ),
    JointSpec(
        name="finger42",
        joint_type="revolute",
        parent="finger41_link",
        child="finger42_link",
        origin_xyz=(0.0, 0.0, 0.0295285227667386),
        origin_rpy=(0.0, 0.0, 0.0),
        axis=(1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.75,
        mimic_driver="finger41",
        mimic_multiplier=1.4752,
        mimic_offset=-0.080705770,
        mjcf_polycoef=(0.043170, 0.8321, 0.452637, 0.0, 0.0),
    ),
    JointSpec(
        name="finger43",
        joint_type="fixed",
        parent="finger42_link",
        child="finger43_link",
        origin_xyz=(0.0, 0.0, 0.0),
        origin_rpy=(0.0, 0.0, 0.0),
    ),
    JointSpec(
        name="finger51",
        joint_type="revolute",
        parent="base_link",
        child="finger51_link",
        origin_xyz=(-0.0263133099109462, 0.00562794981638235, 0.0830420444966198),
        origin_rpy=(0.153405557961376, -0.116668550344774, 0.149285285649185),
        axis=(1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.256637,
    ),
    JointSpec(
        name="finger52",
        joint_type="revolute",
        parent="finger51_link",
        child="finger52_link",
        origin_xyz=(0.0, 0.0, 0.0250241718362191),
        origin_rpy=(0.0, 0.0, 0.0),
        axis=(1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.75,
        mimic_driver="finger51",
        mimic_multiplier=1.3517,
        mimic_offset=-0.085489717,
        mjcf_polycoef=(0.035218, 0.7349, 0.429718, 0.0, 0.0),
    ),
    JointSpec(
        name="finger53",
        joint_type="fixed",
        parent="finger52_link",
        child="finger53_link",
        origin_xyz=(0.0, 0.0, 0.0),
        origin_rpy=(0.0, 0.0, 0.0),
    ),
)

# Exact 2026-12-19 DH116S-L000-A1 (Left) specification.
_LEFT_JOINTS: Tuple[JointSpec, ...] = (
    JointSpec(
        name="finger11",
        joint_type="revolute",
        parent="base_link",
        child="finger11_link",
        origin_xyz=(0.0193521365394396, 0.00780520239676655, 0.0343200230340877),
        origin_rpy=(0.0, 5.66182786981891e-05, 0.0),
        axis=(0.0, 0.0, 1.0),
        lower=0.0,
        upper=1.527163,
    ),
    JointSpec(
        name="finger12",
        joint_type="revolute",
        parent="finger11_link",
        child="finger12_link",
        origin_xyz=(0.0149999999999999, 0.00241716818236522, 0.00671430739572605),
        origin_rpy=(0.914542570706424, 0.26179938779915, 1.5707963267949),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.134464,
    ),
    JointSpec(
        name="finger13",
        joint_type="revolute",
        parent="finger12_link",
        child="finger13_link",
        origin_xyz=(0.000907073874635978, -0.012631430230703, 0.0382111085733653),
        origin_rpy=(0.320192464474519, 0.0133797340704482, 0.0102567262059099),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.13,
        mimic_driver="finger12",
        mimic_multiplier=0.8626,
        mimic_offset=-0.003015929,
        mjcf_polycoef=(-0.015082, 0.929, -0.045837, 0.0, 0.0),
    ),
    JointSpec(
        name="finger14",
        joint_type="fixed",
        parent="finger13_link",
        child="finger14_link",
        origin_xyz=(0.0, 0.0, 0.0),
        origin_rpy=(0.0, 0.0, 0.0),
    ),
    JointSpec(
        name="finger21",
        joint_type="revolute",
        parent="base_link",
        child="finger21_link",
        origin_xyz=(0.0263221667373393, -0.00532638133131497, 0.0839088174238425),
        origin_rpy=(0.0157127180588976, 0.0976603903613511, 0.159786795598776),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.256637,
    ),
    JointSpec(
        name="finger22",
        joint_type="revolute",
        parent="finger21_link",
        child="finger22_link",
        origin_xyz=(0.0, 0.00510326179486572, 0.027558142915563),
        origin_rpy=(-0.183107378899691, 0.0, 0.0),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.75,
        mimic_driver="finger21",
        mimic_multiplier=1.4238,
        mimic_offset=-0.064994316,
        mjcf_polycoef=(0.038265, 0.8847, 0.383882, 0.0, 0.0),
    ),
    JointSpec(
        name="finger23",
        joint_type="fixed",
        parent="finger22_link",
        child="finger23_link",
        origin_xyz=(0.0, 0.0, 0.0),
        origin_rpy=(0.0, 0.0, 0.0),
    ),
    JointSpec(
        name="finger31",
        joint_type="revolute",
        parent="base_link",
        child="finger31_link",
        origin_xyz=(0.00853056012195752, -0.00653399721710813, 0.08818546795159),
        origin_rpy=(0.000712944465730327, 0.0134076578043506, 0.0531259881623533),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.256637,
    ),
    JointSpec(
        name="finger32",
        joint_type="revolute",
        parent="finger31_link",
        child="finger32_link",
        origin_xyz=(0.0, 0.00597179476535116, 0.031978135864213),
        origin_rpy=(0.0, 0.0, 0.0),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.75,
        mimic_driver="finger31",
        mimic_multiplier=1.451,
        mimic_offset=-0.075338882,
        mjcf_polycoef=(0.035946, 0.8485, 0.435448, 0.0, 0.0),
    ),
    JointSpec(
        name="finger33",
        joint_type="fixed",
        parent="finger32_link",
        child="finger33_link",
        origin_xyz=(0.0, 0.0, 0.0),
        origin_rpy=(0.0, 0.0, 0.0),
    ),
    JointSpec(
        name="finger41",
        joint_type="revolute",
        parent="base_link",
        child="finger41_link",
        origin_xyz=(-0.00888762654492145, -0.00728133879903732, 0.087396405615583),
        origin_rpy=(0.00302662499820262, -0.0615538222955632, -0.0491619519178472),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.256637,
    ),
    JointSpec(
        name="finger42",
        joint_type="revolute",
        parent="finger41_link",
        child="finger42_link",
        origin_xyz=(0.0, 0.0054849861571379, 0.0290146270636347),
        origin_rpy=(0.0, 0.0, 0.0),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.75,
        mimic_driver="finger41",
        mimic_multiplier=1.4752,
        mimic_offset=-0.080705770,
        mjcf_polycoef=(0.043170, 0.8321, 0.452637, 0.0, 0.0),
    ),
    JointSpec(
        name="finger43",
        joint_type="fixed",
        parent="finger42_link",
        child="finger43_link",
        origin_xyz=(0.0, 0.0, 0.0),
        origin_rpy=(0.0, 0.0, 0.0),
    ),
    JointSpec(
        name="finger51",
        joint_type="revolute",
        parent="base_link",
        child="finger51_link",
        origin_xyz=(-0.0264481824708094, -0.0055488670962835, 0.0829799586736383),
        origin_rpy=(-0.153756050317575, -0.150571871776981, -0.147041448694914),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.256637,
    ),
    JointSpec(
        name="finger52",
        joint_type="revolute",
        parent="finger51_link",
        child="finger52_link",
        origin_xyz=(0.0, 0.0, 0.0250241718362191),
        origin_rpy=(0.175969487717828, 0.0, 0.0),
        axis=(-1.0, 0.0, 0.0),
        lower=0.0,
        upper=1.75,
        mimic_driver="finger51",
        mimic_multiplier=1.3517,
        mimic_offset=-0.085489717,
        mjcf_polycoef=(0.035218, 0.7349, 0.429718, 0.0, 0.0),
    ),
    JointSpec(
        name="finger53",
        joint_type="fixed",
        parent="finger52_link",
        child="finger53_link",
        origin_xyz=(0.0, 0.0, 0.0),
        origin_rpy=(0.0, 0.0, 0.0),
    ),
)

# Fingertip pad inertial COM centroids verbatim from 2026-12-19 URDF.
_RIGHT_URDF_PAD_CENTROIDS: Dict[str, Vec3] = {
    "thumb": (-2.49122638248944e-06, 0.00516007252704193, 0.0119238243161881),
    "index": (-0.000908093609852806, -0.00445426261594123, 0.0193067186518687),
    "middle": (1.12424859625981e-06, -0.00554672977767839, 0.0207983454174664),
    "ring": (7.28829283135474e-05, -0.00510707620951075, 0.019996898412413),
    "pinky": (-0.000101597159415455, -0.00420240434544964, 0.0167623091483962),
}

_LEFT_URDF_PAD_CENTROIDS: Dict[str, Vec3] = {
    "thumb": (-5.94327746089585e-06, 0.00566202123581548, 0.011695339087482),
    "index": (0.000185359331209778, 0.00454212649236773, 0.0193066651909074),
    "middle": (-8.11005948897492e-07, 0.00911213581935861, 0.019501394954353),
    "ring": (0.000191712328873245, 0.00872959536109178, 0.0187007988474485),
    "pinky": (0.000103786223552921, 0.00707344092851754, 0.0157672382088495),
}

# Fingertip pad triangle-area-weighted STL centroids computed from 2026-12-19 meshes.
_RIGHT_STL_PAD_CENTROIDS: Dict[str, Vec3] = {
    "thumb": (0.002554836967, 0.001400072988, 0.012600754407),
    "index": (-0.000645651377, -0.003800105079, 0.019180957383),
    "middle": (-0.000001321200, -0.005688320054, 0.021120944913),
    "ring": (0.000193426577, -0.004409938096, 0.019886248357),
    "pinky": (-0.000032191635, -0.004181419045, 0.016763207516),
}

_LEFT_STL_PAD_CENTROIDS: Dict[str, Vec3] = {
    "thumb": (0.000051345053, 0.004390882490, 0.012349313369),
    "index": (0.000030877572, 0.003854440419, 0.019180957419),
    "middle": (0.000001321255, 0.009307786107, 0.019794353135),
    "ring": (0.000035140123, 0.008031132095, 0.018720243572),
    "pinky": (0.000032191696, 0.007051459545, 0.015772327370),
}

_RIGHT_MODEL = _HandModelData(
    robot_name="DH116S-R000-A1",
    direction=HandDirection.Right,
    palmar_sign=-1.0,
    joints=_RIGHT_JOINTS,
    urdf_pad_centroids=_RIGHT_URDF_PAD_CENTROIDS,
    stl_pad_centroids=_RIGHT_STL_PAD_CENTROIDS,
)

_LEFT_MODEL = _HandModelData(
    robot_name="DH116S-L000-A1",
    direction=HandDirection.Left,
    palmar_sign=1.0,
    joints=_LEFT_JOINTS,
    urdf_pad_centroids=_LEFT_URDF_PAD_CENTROIDS,
    stl_pad_centroids=_LEFT_STL_PAD_CENTROIDS,
)


def _finger_to_linkage(axis: int, angle_deg: float) -> float:
    if not (2 <= axis <= 5):
        return angle_deg
    a, b, c = _FOUR_FINGER_LINKAGE_FORMULA[axis - 2]
    if abs(a) < 1e-6:
        return 0.0 if abs(b) <= 1e-6 else (angle_deg - c) / b
    disc = b * b - (c - angle_deg) * a * 4.0
    if disc < 0.0:
        return 0.0
    root = math.sqrt(disc)
    denom = a + a
    return min((root - b) / denom, (-b - root) / denom)


def _linkage_to_finger(axis: int, angle_deg: float) -> float:
    if not (2 <= axis <= 5):
        return angle_deg
    a, b, c = _FOUR_FINGER_LINKAGE_FORMULA[axis - 2]
    return c + a * angle_deg * angle_deg + b * angle_deg


@dataclass(frozen=True)
class FKResult:
    """Result of DH116S forward kinematics in ``base_link`` coordinates (meters)."""

    direction: HandDirection
    active_angles_rad: Axes6Float
    mimic_angles_rad: Axes5Float
    joint_angles_rad: Dict[str, float]
    link_transforms: Dict[str, Transform3D]
    fingertips: Dict[str, Vec3]


def _as_axes6_float(values: Sequence[float], label: str) -> Axes6Float:
    if len(values) != 6:
        raise ValueError(f"{label} must have length 6, got {len(values)}")
    return (
        float(values[0]),
        float(values[1]),
        float(values[2]),
        float(values[3]),
        float(values[4]),
        float(values[5]),
    )


class HandKinematics:
    """Pure-Python DH116S forward kinematics, analytic Jacobian, and unit conversion."""

    def __init__(
        self,
        direction: HandDirectionLike = HandDirection.Right,
        *,
        coupling: str = "urdf_linear",
        clamp_mimic: bool = True,
        use_stl_pad_centroids: bool = False,
    ) -> None:
        norm_dir = normalize_hand_direction(direction)
        if coupling not in ("urdf_linear", "mjcf_poly"):
            raise ValueError(f"Unsupported coupling mode: {coupling!r} (expected 'urdf_linear' or 'mjcf_poly')")
        self._model: _HandModelData = _RIGHT_MODEL if norm_dir == HandDirection.Right else _LEFT_MODEL
        self._coupling: str = coupling
        self._clamp_mimic: bool = bool(clamp_mimic)
        self._use_stl_pad_centroids: bool = bool(use_stl_pad_centroids)
        self._joints_by_name: Dict[str, JointSpec] = {j.name: j for j in self._model.joints}
        self._pad_centroids: Mapping[str, Vec3] = (
            self._model.stl_pad_centroids if self._use_stl_pad_centroids else self._model.urdf_pad_centroids
        )
        # Precompute fixed origin transforms (origin_xyz, origin_rpy) for every joint.
        self._origin_tf: Dict[str, Transform3D] = {
            j.name: Transform3D(_rot_rpy(*j.origin_rpy), j.origin_xyz) for j in self._model.joints
        }
        # Precompute finger chains: list of joint names from base_link to tip link.
        self._finger_chains: Dict[str, Tuple[str, ...]] = {
            "thumb": ("finger11", "finger12", "finger13", "finger14"),
            "index": ("finger21", "finger22", "finger23"),
            "middle": ("finger31", "finger32", "finger33"),
            "ring": ("finger41", "finger42", "finger43"),
            "pinky": ("finger51", "finger52", "finger53"),
        }

    @property
    def direction(self) -> HandDirection:
        return self._model.direction

    @property
    def robot_name(self) -> str:
        return self._model.robot_name

    @property
    def coupling(self) -> str:
        return self._coupling

    @property
    def clamp_mimic(self) -> bool:
        return self._clamp_mimic

    @property
    def use_stl_pad_centroids(self) -> bool:
        return self._use_stl_pad_centroids

    @property
    def palmar_sign(self) -> float:
        """Sign of the palmar normal along ``base_link`` Y (-1.0 Right, +1.0 Left)."""
        return self._model.palmar_sign

    @property
    def active_joints(self) -> Tuple[str, ...]:
        return ACTIVE_JOINTS

    @property
    def mimic_joints(self) -> Tuple[str, ...]:
        return MIMIC_JOINTS

    @property
    def active_limits(self) -> Tuple[Tuple[float, float], ...]:
        return ACTIVE_LIMITS_RAD

    @property
    def mimic_limits(self) -> Tuple[Tuple[float, float], ...]:
        return MIMIC_LIMITS_RAD

    @property
    def joints(self) -> Mapping[str, JointSpec]:
        return self._joints_by_name

    @property
    def fingertip_offsets(self) -> Mapping[str, Vec3]:
        return self._pad_centroids

    def resolve_mimic(self, active_q_rad: Sequence[float]) -> Axes5Float:
        """Compute the 5 passive mimic joint angles (rad) from 6 active joint angles (rad)."""
        mimic_q, _ = self._resolve_mimic_with_derivatives(active_q_rad)
        return mimic_q

    def _resolve_mimic_with_derivatives(self, active_q_rad: Sequence[float]) -> Tuple[Axes5Float, Axes5Float]:
        q = _as_axes6_float(active_q_rad, "active_q_rad")
        vals = []
        derivs = []
        for idx in range(5):
            q_d = q[_MIMIC_DRIVER_INDEX[idx]]
            lo, hi = MIMIC_LIMITS_RAD[idx]
            if self._coupling == "urdf_linear":
                mult, off = _URDF_MIMIC_LINEAR[idx]
                raw = mult * q_d + off
                dq = mult
            else:
                c0, c1, c2, c3, c4 = _MJCF_MIMIC_POLYCOEF[idx]
                raw = c0 + q_d * (c1 + q_d * (c2 + q_d * (c3 + q_d * c4)))
                dq = c1 + q_d * (2.0 * c2 + q_d * (3.0 * c3 + q_d * 4.0 * c4))
            if self._clamp_mimic:
                if raw < lo:
                    vals.append(lo)
                    derivs.append(0.0)
                elif raw > hi:
                    vals.append(hi)
                    derivs.append(0.0)
                else:
                    vals.append(raw)
                    derivs.append(dq)
            else:
                vals.append(raw)
                derivs.append(dq)
        return (
            (vals[0], vals[1], vals[2], vals[3], vals[4]),
            (derivs[0], derivs[1], derivs[2], derivs[3], derivs[4]),
        )

    def forward(self, active_q_rad: Sequence[float]) -> FKResult:
        """Compute full forward kinematics for all links and fingertips in ``base_link`` frame."""
        q_act = _as_axes6_float(active_q_rad, "active_q_rad")
        q_mim = self.resolve_mimic(q_act)
        joint_q: Dict[str, float] = {
            ACTIVE_JOINTS[i]: q_act[i] for i in range(6)
        }
        for i in range(5):
            joint_q[MIMIC_JOINTS[i]] = q_mim[i]

        link_tfs: Dict[str, Transform3D] = {"base_link": Transform3D.identity()}
        # Joints in _model.joints are ordered topologically from parent to child.
        for j in self._model.joints:
            parent_tf = link_tfs[j.parent]
            tf = parent_tf.compose(self._origin_tf[j.name])
            if j.joint_type == "revolute":
                q_val = joint_q[j.name]
                if abs(q_val) > 1e-15:
                    tf = Transform3D(_mat3_mul(tf.rotation, _rot_axis(j.axis, q_val)), tf.translation)
            link_tfs[j.child] = tf

        fingertips: Dict[str, Vec3] = {
            finger: link_tfs[_FINGER_TO_TIP_LINK[finger]].transform_point(self._pad_centroids[finger])
            for finger in FINGER_NAMES
        }
        return FKResult(
            direction=self._model.direction,
            active_angles_rad=q_act,
            mimic_angles_rad=q_mim,
            joint_angles_rad=joint_q,
            link_transforms=link_tfs,
            fingertips=fingertips,
        )

    def forward_positions(self, positions: Sequence[int]) -> FKResult:
        """Compute full forward kinematics from 6 motor stroke counts [0..10000]."""
        return self.forward(self.positions_to_rad(positions))

    def fingertip_positions(self, active_q_rad: Sequence[float]) -> Dict[str, Vec3]:
        """Compute fingertip pad centroids in ``base_link`` coordinates (meters)."""
        return self.forward(active_q_rad).fingertips

    def fingertip_jacobian(
        self,
        active_q_rad: Sequence[float],
        finger: str,
    ) -> Tuple[Axes6Float, Axes6Float, Axes6Float]:
        """Compute exact analytic 3x6 fingertip position Jacobian w.r.t. active joints.

        Returns 3 rows ``(row_x, row_y, row_z)``, each a 6-tuple corresponding to
        ``(finger11, finger12, finger21, finger31, finger41, finger51)``.
        """
        fname = finger.strip().lower()
        if fname not in self._finger_chains:
            raise ValueError(f"Unknown finger: {finger!r} (expected one of {FINGER_NAMES})")
        q_act = _as_axes6_float(active_q_rad, "active_q_rad")
        q_mim, dq_mim = self._resolve_mimic_with_derivatives(q_act)
        joint_q: Dict[str, float] = {ACTIVE_JOINTS[i]: q_act[i] for i in range(6)}
        for i in range(5):
            joint_q[MIMIC_JOINTS[i]] = q_mim[i]

        chain = self._finger_chains[fname]
        tf = Transform3D.identity()
        joint_origins: Dict[str, Vec3] = {}
        joint_axes_world: Dict[str, Vec3] = {}
        for jname in chain:
            j = self._joints_by_name[jname]
            tf = tf.compose(self._origin_tf[jname])
            if j.joint_type == "revolute":
                joint_origins[jname] = tf.translation
                joint_axes_world[jname] = tf.rotate_vector(j.axis)
                q_val = joint_q[jname]
                if abs(q_val) > 1e-15:
                    tf = Transform3D(_mat3_mul(tf.rotation, _rot_axis(j.axis, q_val)), tf.translation)

        p_tip = tf.transform_point(self._pad_centroids[fname])

        cols: list[Vec3] = [(0.0, 0.0, 0.0)] * 6
        if fname == "thumb":
            # Active finger11 (col 0)
            cols[0] = _vec_cross(joint_axes_world["finger11"], _vec_sub(p_tip, joint_origins["finger11"]))
            # Active finger12 (col 1) + mimic finger13 (mimic index 0)
            j12 = _vec_cross(joint_axes_world["finger12"], _vec_sub(p_tip, joint_origins["finger12"]))
            j13 = _vec_cross(joint_axes_world["finger13"], _vec_sub(p_tip, joint_origins["finger13"]))
            dm = dq_mim[0]
            cols[1] = (j12[0] + dm * j13[0], j12[1] + dm * j13[1], j12[2] + dm * j13[2])
        else:
            finger_idx = FINGER_NAMES.index(fname)  # 1..4 -> active col 2..5, mimic idx 1..4
            active_col = finger_idx + 1
            active_name = ACTIVE_JOINTS[active_col]
            mimic_name = MIMIC_JOINTS[finger_idx]
            j_act = _vec_cross(joint_axes_world[active_name], _vec_sub(p_tip, joint_origins[active_name]))
            j_mim = _vec_cross(joint_axes_world[mimic_name], _vec_sub(p_tip, joint_origins[mimic_name]))
            dm = dq_mim[finger_idx]
            cols[active_col] = (
                j_act[0] + dm * j_mim[0],
                j_act[1] + dm * j_mim[1],
                j_act[2] + dm * j_mim[2],
            )

        return (
            (cols[0][0], cols[1][0], cols[2][0], cols[3][0], cols[4][0], cols[5][0]),
            (cols[0][1], cols[1][1], cols[2][1], cols[3][1], cols[4][1], cols[5][1]),
            (cols[0][2], cols[1][2], cols[2][2], cols[3][2], cols[4][2], cols[5][2]),
        )

    def positions_to_rad(self, positions: Sequence[float]) -> Axes6Float:
        """Map 6 stroke counts [0..10000] linearly to URDF active joint limits (rad)."""
        if len(positions) != 6:
            raise ValueError(f"positions must have length 6, got {len(positions)}")
        out = []
        span_pos = float(POSITION_MAX - POSITION_MIN)
        for i in range(6):
            u = _clamp((float(positions[i]) - POSITION_MIN) / span_pos, 0.0, 1.0)
            lo, hi = ACTIVE_LIMITS_RAD[i]
            out.append(lo + u * (hi - lo))
        return (out[0], out[1], out[2], out[3], out[4], out[5])

    def rad_to_positions(self, active_q_rad: Sequence[float]) -> Axes6Int:
        """Map 6 URDF active joint angles (rad) to native Python ``int`` counts [0..10000]."""
        q = _as_axes6_float(active_q_rad, "active_q_rad")
        out = []
        for i in range(6):
            lo, hi = ACTIVE_LIMITS_RAD[i]
            span = hi - lo
            u = 0.0 if span <= 1e-12 else _clamp((q[i] - lo) / span, 0.0, 1.0)
            cnt = int(math.floor(u * POSITION_MAX + 0.5))
            if cnt < POSITION_MIN:
                cnt = POSITION_MIN
            elif cnt > POSITION_MAX:
                cnt = POSITION_MAX
            out.append(int(cnt))
        return (out[0], out[1], out[2], out[3], out[4], out[5])

    def positions_to_sdk_angles_deg(self, positions: Sequence[float]) -> Axes6Float:
        """Convert 6 stroke counts [0..10000] to calibrated SDK physical angles (deg).

        Matches ``rphand::Kinematics::angle_from_position`` (type=2, conversion=true).
        """
        if len(positions) != 6:
            raise ValueError(f"positions must have length 6, got {len(positions)}")
        out = []
        span_pos = float(POSITION_MAX - POSITION_MIN)
        for i in range(6):
            pos = _clamp(float(positions[i]), float(POSITION_MIN), float(POSITION_MAX))
            min_deg = SDK_MIN_ANGLE_DEG[i]
            max_deg = SDK_MAX_ANGLE_DEG[i]
            low = _finger_to_linkage(i, min_deg)
            rng = _finger_to_linkage(i, max_deg) - low
            raw = ((pos - POSITION_MIN) / span_pos) * rng + low
            ang = _clamp(_linkage_to_finger(i, raw), min_deg, max_deg)
            out.append(float(ang))
        return (out[0], out[1], out[2], out[3], out[4], out[5])

    def sdk_angles_deg_to_positions(self, angles_deg: Sequence[float]) -> Axes6Int:
        """Convert 6 calibrated SDK physical angles (deg) to native Python ``int`` counts [0..10000].

        Matches ``rphand::Kinematics::position_from_angle`` (type=2, conversion=true).
        """
        if len(angles_deg) != 6:
            raise ValueError(f"angles_deg must have length 6, got {len(angles_deg)}")
        out = []
        for i in range(6):
            min_deg = SDK_MIN_ANGLE_DEG[i]
            max_deg = SDK_MAX_ANGLE_DEG[i]
            clamped = _clamp(float(angles_deg[i]), min_deg, max_deg)
            low = _finger_to_linkage(i, min_deg)
            rng = _finger_to_linkage(i, max_deg) - low
            if abs(rng) <= 1e-6:
                out.append(int(POSITION_MIN))
                continue
            ratio = (_finger_to_linkage(i, clamped) - low) / rng
            cnt = int(math.floor(ratio * POSITION_MAX + 0.5))
            if cnt < POSITION_MIN:
                cnt = POSITION_MIN
            elif cnt > POSITION_MAX:
                cnt = POSITION_MAX
            out.append(int(cnt))
        return (out[0], out[1], out[2], out[3], out[4], out[5])


__all__ = [
    "ACTIVE_JOINTS",
    "ACTIVE_LIMITS_RAD",
    "Axes5Float",
    "Axes6Float",
    "Axes6Int",
    "FINGER_NAMES",
    "FKResult",
    "HandDirection",
    "HandKinematics",
    "JointSpec",
    "MIMIC_JOINTS",
    "MIMIC_LIMITS_RAD",
    "Mat3",
    "POSITION_MAX",
    "POSITION_MIN",
    "SDK_MAX_ANGLE_DEG",
    "SDK_MIN_ANGLE_DEG",
    "Transform3D",
    "Vec3",
    "normalize_hand_direction",
]
