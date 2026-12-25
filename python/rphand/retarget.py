# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 Duanle

"""Pure-Python vision IK and retargeting pipeline for the DH116S dexterous hand.

Converts 21-landmark hand observations (MediaPipe topology) into smooth,
pinch-aware, velocity-limited DH116S joint targets and motor stroke counts
without any mandatory third-party runtime dependencies.
"""

from __future__ import annotations

from dataclasses import dataclass
import math
from typing import Any, Dict, FrozenSet, List, Optional, Sequence, Tuple, Union

from .kinematics import (
    ACTIVE_LIMITS_RAD,
    Axes5Float,
    Axes6Float,
    Axes6Int,
    FINGER_NAMES,
    HandDirection,
    HandDirectionLike,
    HandKinematics,
    Mat3,
    POSITION_MAX,
    POSITION_MIN,
    Vec3,
    normalize_hand_direction,
)

# MediaPipe 21-landmark indices
LM_WRIST = 0
LM_THUMB_CMC = 1
LM_THUMB_MCP = 2
LM_THUMB_IP = 3
LM_THUMB_TIP = 4
LM_INDEX_MCP = 5
LM_INDEX_PIP = 6
LM_INDEX_DIP = 7
LM_INDEX_TIP = 8
LM_MIDDLE_MCP = 9
LM_MIDDLE_PIP = 10
LM_MIDDLE_DIP = 11
LM_MIDDLE_TIP = 12
LM_RING_MCP = 13
LM_RING_PIP = 14
LM_RING_DIP = 15
LM_RING_TIP = 16
LM_PINKY_MCP = 17
LM_PINKY_PIP = 18
LM_PINKY_DIP = 19
LM_PINKY_TIP = 20

# DH116S reference palm dimensions in meters (base_link frame).
ROBOT_PALM_LENGTH_M: float = 0.08884  # |middle_mcp - wrist|
ROBOT_PALM_WIDTH_M: float = 0.05268   # |index_mcp - pinky_mcp|

_FOUR_FINGERS: Tuple[str, ...] = ("index", "middle", "ring", "pinky")
_FOUR_FINGER_LM_INDICES: Dict[str, Tuple[int, int, int, int]] = {
    "index": (LM_INDEX_MCP, LM_INDEX_PIP, LM_INDEX_DIP, LM_INDEX_TIP),
    "middle": (LM_MIDDLE_MCP, LM_MIDDLE_PIP, LM_MIDDLE_DIP, LM_MIDDLE_TIP),
    "ring": (LM_RING_MCP, LM_RING_PIP, LM_RING_DIP, LM_RING_TIP),
    "pinky": (LM_PINKY_MCP, LM_PINKY_PIP, LM_PINKY_DIP, LM_PINKY_TIP),
}
_FOUR_FINGER_MCP_LINK: Dict[str, str] = {
    "index": "finger21_link",
    "middle": "finger31_link",
    "ring": "finger41_link",
    "pinky": "finger51_link",
}
_FOUR_FINGER_ACTIVE_COL: Dict[str, int] = {
    "index": 2,
    "middle": 3,
    "ring": 4,
    "pinky": 5,
}
_FINGER_TIP_LM_INDEX: Dict[str, int] = {
    "thumb": LM_THUMB_TIP,
    "index": LM_INDEX_TIP,
    "middle": LM_MIDDLE_TIP,
    "ring": LM_RING_TIP,
    "pinky": LM_PINKY_TIP,
}


def _clamp(val: float, lo: float, hi: float) -> float:
    if val < lo:
        return lo
    if val > hi:
        return hi
    return val


def _vadd(a: Vec3, b: Vec3) -> Vec3:
    return (a[0] + b[0], a[1] + b[1], a[2] + b[2])


def _vsub(a: Vec3, b: Vec3) -> Vec3:
    return (a[0] - b[0], a[1] - b[1], a[2] - b[2])


def _vscale(a: Vec3, s: float) -> Vec3:
    return (a[0] * s, a[1] * s, a[2] * s)


def _vdot(a: Vec3, b: Vec3) -> float:
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def _vcross(a: Vec3, b: Vec3) -> Vec3:
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


def _vnorm(a: Vec3) -> float:
    return math.sqrt(a[0] * a[0] + a[1] * a[1] + a[2] * a[2])


def _vdist(a: Vec3, b: Vec3) -> float:
    dx = a[0] - b[0]
    dy = a[1] - b[1]
    dz = a[2] - b[2]
    return math.sqrt(dx * dx + dy * dy + dz * dz)


def _extract_landmarks21(landmarks: Any) -> Tuple[Vec3, ...]:
    """Convert any 21x3 sequence, numpy array-like, or MediaPipe landmark list into Tuple[Vec3, ...]."""
    try:
        n = len(landmarks)
    except TypeError as exc:
        raise ValueError("landmarks must be a 21-element sequence of 3D points") from exc
    if n != 21:
        raise ValueError(f"Expected 21 hand landmarks, got {n}")
    pts: List[Vec3] = []
    for idx in range(21):
        pt = landmarks[idx]
        if hasattr(pt, "x") and hasattr(pt, "y") and hasattr(pt, "z"):
            x, y, z = float(pt.x), float(pt.y), float(pt.z)
        else:
            x, y, z = float(pt[0]), float(pt[1]), float(pt[2])
        if not (math.isfinite(x) and math.isfinite(y) and math.isfinite(z)):
            raise ValueError(f"Non-finite coordinate at landmark {idx}: ({x}, {y}, {z})")
        pts.append((x, y, z))
    return tuple(pts)


@dataclass(frozen=True)
class HandObservation:
    """Single-hand 3D landmark observation from a vision tracker."""

    handedness: HandDirectionLike
    landmarks: Any
    timestamp_s: float
    confidence: float = 1.0
    hand_id: Optional[Union[int, str]] = None
    coordinate_space: str = "world"
    mirrored: bool = False


@dataclass(frozen=True)
class RetargetConfig:
    """Tunable parameters for DH116S IK retargeting and temporal conditioning."""

    coupling: str = "urdf_linear"
    finger_weights: Tuple[float, float, float] = (1.0, 0.85, 0.35)
    finger_max_curl_rad: Tuple[float, float, float, float] = (2.95, 2.95, 2.95, 2.95)
    thumb_ik_iters: int = 8
    thumb_lm_damping: float = 1e-3
    pinch_enter_ratio: float = 0.45
    pinch_full_ratio: float = 0.12
    pinch_weight: float = 6.0
    pinch_min_clearance_m: float = 0.008
    non_pinch_clearance_m: float = 0.012
    one_euro_min_cutoff: float = 1.5
    one_euro_beta: float = 0.08
    one_euro_d_cutoff: float = 1.0
    max_joint_vel_rad_s: float = 4.0
    deadband_counts: int = 20
    max_gap_reset_s: float = 0.25
    min_confidence: float = 0.5


@dataclass(frozen=True)
class RetargetResult:
    """Retargeted DH116S joint targets, motor stroke counts, and pinch diagnostics."""

    handedness: HandDirection
    hand_id: Optional[Union[int, str]]
    timestamp_s: float
    joint_angles_rad: Axes6Float
    mimic_angles_rad: Axes5Float
    positions: Axes6Int
    sdk_angles_deg: Axes6Float
    fingertips_m: Dict[str, Vec3]
    pinch_finger: Optional[str]
    pinch_strength: float
    ik_residual_m: float
    valid: bool = True


@dataclass(frozen=True)
class AlignedPalm:
    """21 landmarks transformed and scaled into DH116S ``base_link`` coordinates (meters)."""

    landmarks: Tuple[Vec3, ...]
    basis: Mat3  # Columns are (x_axis, y_axis, z_axis) in input space
    x_axis: Vec3
    y_axis: Vec3
    z_axis: Vec3
    scale: float
    palm_length_m: float
    palm_width_m: float
    offset_m: Vec3


class OneEuroFilter:
    """Adaptive One-Euro low-pass filter (Casiez et al., CHI 2012)."""

    def __init__(
        self,
        min_cutoff: float = 1.5,
        beta: float = 0.08,
        d_cutoff: float = 1.0,
    ) -> None:
        self.min_cutoff: float = float(min_cutoff)
        self.beta: float = float(beta)
        self.d_cutoff: float = float(d_cutoff)
        self._x_prev: Optional[float] = None
        self._dx_prev: float = 0.0

    def reset(self) -> None:
        """Clear filter memory so the next sample initializes directly."""
        self._x_prev = None
        self._dx_prev = 0.0

    @staticmethod
    def _alpha(cutoff: float, dt: float) -> float:
        if cutoff <= 0.0 or dt <= 0.0:
            return 1.0
        r = 2.0 * math.pi * cutoff * dt
        return r / (r + 1.0)

    def filter(self, value: float, dt: float) -> float:
        """Filter a scalar sample given time step ``dt`` in seconds."""
        x = float(value)
        if self._x_prev is None or dt <= 0.0:
            self._x_prev = x
            self._dx_prev = 0.0
            return x
        dx = (x - self._x_prev) / dt
        a_d = self._alpha(self.d_cutoff, dt)
        dx_hat = a_d * dx + (1.0 - a_d) * self._dx_prev
        cutoff = self.min_cutoff + self.beta * abs(dx_hat)
        a_x = self._alpha(cutoff, dt)
        x_hat = a_x * x + (1.0 - a_x) * self._x_prev
        self._x_prev = x_hat
        self._dx_prev = dx_hat
        return x_hat

    def __call__(self, value: float, dt: float) -> float:
        return self.filter(value, dt)


def _signed_sagittal_angle(u: Vec3, v: Vec3, palmar_sign: float) -> float:
    """Signed flexion angle from ``u`` to ``v`` in the sagittal (Z, palmar) plane."""
    u_z = u[2]
    u_p = palmar_sign * u[1]
    v_z = v[2]
    v_p = palmar_sign * v[1]
    if (u_z * u_z + u_p * u_p) < 1e-12 or (v_z * v_z + v_p * v_p) < 1e-12:
        return 0.0
    cross2 = u_z * v_p - u_p * v_z
    dot2 = u_z * v_z + u_p * v_p
    return math.atan2(cross2, dot2)


class HandIKSolver:
    """Stateless DH116S vision IK solver for a single hand side (Right or Left)."""

    def __init__(
        self,
        direction: HandDirectionLike = HandDirection.Right,
        config: Optional[RetargetConfig] = None,
        *,
        kinematics: Optional[HandKinematics] = None,
    ) -> None:
        self._config: RetargetConfig = config if config is not None else RetargetConfig()
        norm_dir = normalize_hand_direction(direction)
        if kinematics is not None:
            if kinematics.direction != norm_dir:
                raise ValueError(
                    f"Kinematics direction {kinematics.direction} does not match solver direction {norm_dir}"
                )
            self._kin: HandKinematics = kinematics
        else:
            self._kin = HandKinematics(norm_dir, coupling=self._config.coupling)

        # Precompute reference geometry in base_link frame.
        fk_open = self._kin.forward((0.0, 0.0, 0.0, 0.0, 0.0, 0.0))
        fk_thumb_closed = self._kin.forward((0.0, ACTIVE_LIMITS_RAD[1][1], 0.0, 0.0, 0.0, 0.0))
        self._p11_origin: Vec3 = fk_open.link_transforms["finger11_link"].translation
        self._open_fingertips: Dict[str, Vec3] = dict(fk_open.fingertips)
        self._mcp_origins: Dict[str, Vec3] = {
            f: fk_open.link_transforms[_FOUR_FINGER_MCP_LINK[f]].translation for f in _FOUR_FINGERS
        }
        self._robot_mcp_mid: Vec3 = _vscale(
            _vadd(self._mcp_origins["index"], self._mcp_origins["pinky"]),
            0.5,
        )
        self._robot_finger_reach: Dict[str, float] = {
            f: _vdist(self._open_fingertips[f], self._mcp_origins[f]) for f in _FOUR_FINGERS
        }
        d_thumb_open = _vsub(self._open_fingertips["thumb"], self._p11_origin)
        d_thumb_closed = _vsub(fk_thumb_closed.fingertips["thumb"], self._p11_origin)
        self._thumb_reach_open: float = _vnorm(d_thumb_open)
        self._thumb_az_open: float = math.atan2(self._kin.palmar_sign * d_thumb_open[1], d_thumb_open[0])
        self._thumb_rxy_open: float = math.hypot(d_thumb_open[0], d_thumb_open[1])
        self._thumb_rxy_closed: float = math.hypot(d_thumb_closed[0], d_thumb_closed[1])

    @property
    def direction(self) -> HandDirection:
        return self._kin.direction

    @property
    def kinematics(self) -> HandKinematics:
        return self._kin

    @property
    def config(self) -> RetargetConfig:
        return self._config

    def align_palm(self, landmarks: Any, *, mirrored: bool = False) -> AlignedPalm:
        """Align 21 landmarks to the DH116S ``base_link`` palm frame and scale to robot size.

        Frame convention (right-handed for both hands):
        - ``+Z``: wrist (0) -> middle MCP (9)
        - ``+X``: pinky MCP (17) -> index MCP (5), orthogonalized against ``+Z``
        - ``+Y``: ``e_z x e_x`` (dorsal on Right hand, palmar on Left hand)
        """
        raw = _extract_landmarks21(landmarks)
        if mirrored:
            raw = tuple((-p[0], p[1], p[2]) for p in raw)

        p_wrist = raw[LM_WRIST]
        p_idx = raw[LM_INDEX_MCP]
        p_mid = raw[LM_MIDDLE_MCP]
        p_pnk = raw[LM_PINKY_MCP]

        v_z = _vsub(p_mid, p_wrist)
        palm_len = _vnorm(v_z)
        if palm_len < 1e-6:
            raise ValueError("Degenerate palm landmarks: wrist and middle MCP coincide")
        e_z = _vscale(v_z, 1.0 / palm_len)

        v_x_raw = _vsub(p_idx, p_pnk)
        palm_wid = _vnorm(v_x_raw)
        if palm_wid < 1e-6:
            raise ValueError("Degenerate palm landmarks: index MCP and pinky MCP coincide")
        v_x = _vsub(v_x_raw, _vscale(e_z, _vdot(v_x_raw, e_z)))
        vx_norm = _vnorm(v_x)
        if vx_norm < 1e-6:
            raise ValueError("Degenerate palm landmarks: palm width vector collinear with palm length")
        e_x = _vscale(v_x, 1.0 / vx_norm)

        # Right-handed completion: e_x x e_y = e_z  <=>  e_y = e_z x e_x
        e_y = _vcross(e_z, e_x)
        ey_norm = _vnorm(e_y)
        if ey_norm < 1e-6:
            raise ValueError("Degenerate palm basis")
        e_y = _vscale(e_y, 1.0 / ey_norm)

        scale_len = ROBOT_PALM_LENGTH_M / palm_len
        scale_wid = ROBOT_PALM_WIDTH_M / palm_wid
        scale = 0.5 * (scale_len + scale_wid)

        scaled: List[Vec3] = []
        for p in raw:
            d = _vsub(p, p_wrist)
            scaled.append(
                (
                    _vdot(d, e_x) * scale,
                    _vdot(d, e_y) * scale,
                    _vdot(d, e_z) * scale,
                )
            )

        human_mcp_mid = _vscale(_vadd(scaled[LM_INDEX_MCP], scaled[LM_PINKY_MCP]), 0.5)
        offset = _vsub(self._robot_mcp_mid, human_mcp_mid)
        aligned = tuple(_vadd(p, offset) for p in scaled)

        basis: Mat3 = (
            (e_x[0], e_y[0], e_z[0]),
            (e_x[1], e_y[1], e_z[1]),
            (e_x[2], e_y[2], e_z[2]),
        )
        return AlignedPalm(
            landmarks=aligned,
            basis=basis,
            x_axis=e_x,
            y_axis=e_y,
            z_axis=e_z,
            scale=scale,
            palm_length_m=palm_len,
            palm_width_m=palm_wid,
            offset_m=offset,
        )

    def _solve_four_fingers(
        self,
        aligned_lm: Tuple[Vec3, ...],
        *,
        tip_refine_blend: float = 0.25,
    ) -> Tuple[float, float, float, float]:
        """Solve active flexion angles (rad) for index, middle, ring, pinky."""
        cfg = self._config
        w0, w1, w2 = cfg.finger_weights
        palmar_sign = self._kin.palmar_sign
        p_wrist = aligned_lm[LM_WRIST]
        solved: List[float] = []

        for f_idx, fname in enumerate(_FOUR_FINGERS):
            mcp_i, pip_i, dip_i, tip_i = _FOUR_FINGER_LM_INDICES[fname]
            p_mcp = aligned_lm[mcp_i]
            p_pip = aligned_lm[pip_i]
            p_dip = aligned_lm[dip_i]
            p_tip = aligned_lm[tip_i]

            v_palm = _vsub(p_mcp, p_wrist)
            v_prox = _vsub(p_pip, p_mcp)
            v_mid = _vsub(p_dip, p_pip)
            v_dist = _vsub(p_tip, p_dip)

            th_mcp = max(0.0, _signed_sagittal_angle(v_palm, v_prox, palmar_sign))
            th_pip = max(0.0, _signed_sagittal_angle(v_prox, v_mid, palmar_sign))
            th_dip = max(0.0, _signed_sagittal_angle(v_mid, v_dist, palmar_sign))

            curl = w0 * th_mcp + w1 * th_pip + w2 * th_dip
            max_curl = max(1e-6, float(cfg.finger_max_curl_rad[f_idx]))
            u_curl = _clamp(curl / max_curl, 0.0, 1.0)

            col = _FOUR_FINGER_ACTIVE_COL[fname]
            lo, hi = ACTIVE_LIMITS_RAD[col]
            q_curl = lo + u_curl * (hi - lo)

            if tip_refine_blend <= 0.0:
                solved.append(q_curl)
                continue

            # Optional 1D sagittal fingertip refinement using length-normalized tip target.
            l_human = _vnorm(v_prox) + _vnorm(v_mid) + _vnorm(v_dist)
            if l_human < 1e-6:
                solved.append(q_curl)
                continue
            scale_f = self._robot_finger_reach[fname] / l_human
            tip_target = _vadd(self._mcp_origins[fname], _vscale(_vsub(p_tip, p_mcp), scale_f))

            q_tip = q_curl
            q_vec = [0.0, 0.0, 0.0, 0.0, 0.0, 0.0]
            for _ in range(3):
                q_vec[col] = q_tip
                p_fk = self._kin.fingertip_positions(q_vec)[fname]
                jac = self._kin.fingertip_jacobian(q_vec, fname)
                ey = tip_target[1] - p_fk[1]
                ez = tip_target[2] - p_fk[2]
                jy = jac[1][col]
                jz = jac[2][col]
                denom = jy * jy + jz * jz + 1e-4
                dq = (jy * ey + jz * ez) / denom
                q_tip = _clamp(q_tip + _clamp(dq, -0.35, 0.35), lo, hi)

            q_final = _clamp((1.0 - tip_refine_blend) * q_curl + tip_refine_blend * q_tip, lo, hi)
            solved.append(q_final)

        return (solved[0], solved[1], solved[2], solved[3])

    def _detect_pinch(self, aligned_lm: Tuple[Vec3, ...]) -> Tuple[Optional[str], float]:
        """Detect closest thumb-to-finger pinch and compute smooth pinch strength in [0, 1]."""
        cfg = self._config
        p_thumb = aligned_lm[LM_THUMB_TIP]
        best_finger: Optional[str] = None
        best_ratio = float("inf")
        for fname in _FOUR_FINGERS:
            dist = _vdist(p_thumb, aligned_lm[_FINGER_TIP_LM_INDEX[fname]])
            ratio = dist / ROBOT_PALM_LENGTH_M
            if ratio < best_ratio:
                best_ratio = ratio
                best_finger = fname

        if best_finger is None or best_ratio >= cfg.pinch_enter_ratio:
            return (None, 0.0)
        denom = max(1e-6, cfg.pinch_enter_ratio - cfg.pinch_full_ratio)
        t = _clamp((cfg.pinch_enter_ratio - best_ratio) / denom, 0.0, 1.0)
        strength = t * t * (3.0 - 2.0 * t)
        if strength <= 0.0:
            return (None, 0.0)
        return (best_finger, strength)

    def _solve_thumb_free_space(
        self,
        aligned_lm: Tuple[Vec3, ...],
    ) -> Tuple[float, float]:
        """Compute anatomically calibrated free-space thumb targets (q11, q12) in radians.

        Decouples free thumb motion from DH116S's ~35 deg rest-pose elevation offset relative
        to a relaxed human thumb:
          - ``q11`` (thumb opposition/rotation) tracks palmar swing & ulnar sweep across the palm.
          - ``q12`` (thumb flexion) tracks intrinsic human thumb joint bend (CMC/MCP/IP) so a
            natural straight open thumb stays near 0 and flexing increases q12 monotonically.
        """
        lo11, hi11 = ACTIVE_LIMITS_RAD[0]
        lo12, hi12 = ACTIVE_LIMITS_RAD[1]
        palmar_sign = self._kin.palmar_sign

        p_wrist = aligned_lm[LM_WRIST]
        p_cmc = aligned_lm[LM_THUMB_CMC]
        p_tmcp = aligned_lm[LM_THUMB_MCP]
        p_tip_ip = aligned_lm[LM_THUMB_IP]
        p_tip = aligned_lm[LM_THUMB_TIP]
        p_idx_mcp = aligned_lm[LM_INDEX_MCP]
        p_pnk_mcp = aligned_lm[LM_PINKY_MCP]

        def _angle_between(u: Vec3, v: Vec3) -> float:
            nu = _vnorm(u)
            nv = _vnorm(v)
            if nu < 1e-6 or nv < 1e-6:
                return 0.0
            cos_a = _clamp(_vdot(u, v) / (nu * nv), -1.0, 1.0)
            return math.acos(cos_a)

        # 1) q11: Thumb opposition/rotation (0 = thumb beside index in palm plane; hi11 = opposed across palm)
        d_tip = _vsub(p_tip, p_cmc)
        d_meta = _vsub(p_tmcp, p_cmc)
        # Palmar projection relative to palm plane (positive when swinging in front of palm)
        py_tip = palmar_sign * d_tip[1]
        px_tip = d_tip[0]
        pz_tip = max(0.0, d_tip[2])
        # Out-of-plane palmar elevation angle using radial+distal denominator so an upright
        # relaxed thumb with small radial x does not falsely saturate opposition.
        in_plane_ref = math.hypot(max(0.0, px_tip), 0.55 * pz_tip) + 1e-6
        palmar_angle = math.atan2(max(0.0, py_tip), in_plane_ref)

        # Ulnar sweep across the palm width (index_mcp -> pinky_mcp is -X):
        # 0 when thumb tip is radial of index MCP, ~1 when swept across palm center toward pinky.
        palm_w = max(1e-4, p_idx_mcp[0] - p_pnk_mcp[0])
        ulnar_sweep = _clamp((p_idx_mcp[0] - p_tip[0]) / palm_w, 0.0, 1.2)

        # Metacarpal palmar opposition contribution
        py_meta = palmar_sign * d_meta[1]
        meta_opp = math.atan2(max(0.0, py_meta), max(1e-4, math.hypot(max(0.0, d_meta[0]), 0.5 * max(0.0, d_meta[2]))))

        # Combine with a small neutral baseline (relaxed open human thumb sits ~0.35 rad palmar)
        opp_raw = 0.55 * palmar_angle + 0.25 * meta_opp + 0.65 * ulnar_sweep
        u_opp = _clamp((opp_raw - 0.30) / 0.95, 0.0, 1.0)
        q11_free = _clamp(lo11 + u_opp * (hi11 - lo11), lo11, hi11)

        # 2) q12: Intrinsic thumb flexion (MCP + IP bend + inward distal folding toward palm)
        v_palm_thumb = _vsub(p_cmc, p_wrist)
        v_meta = _vsub(p_tmcp, p_cmc)
        v_prox = _vsub(p_tip_ip, p_tmcp)
        v_dist = _vsub(p_tip, p_tip_ip)

        th_tmcp = _angle_between(v_meta, v_prox)
        th_tip = _angle_between(v_prox, v_dist)
        # Mild CMC flexion component when thumb folds inward toward index/palm
        th_cmc_in = max(0.0, _angle_between(v_palm_thumb, v_meta) - 0.55)

        # Weighted intrinsic bend: relaxed straight thumb has ~0.10-0.25 rad; full fist/flex has ~1.35-2.0 rad
        bend_raw = 1.0 * th_tmcp + 0.85 * th_tip + 0.25 * th_cmc_in
        u_flex = _clamp((bend_raw - 0.22) / 1.15, 0.0, 1.0)
        q12_free = _clamp(lo12 + u_flex * (hi12 - lo12), lo12, hi12)

        return (q11_free, q12_free)

    def _solve_thumb_ik(
        self,
        aligned_lm: Tuple[Vec3, ...],
        four_finger_q: Tuple[float, float, float, float],
        pinch_finger: Optional[str],
        pinch_strength: float,
    ) -> Tuple[float, float, float]:
        """2-DOF pinch-aware damped Levenberg-Marquardt thumb IK (finger11, finger12).

        Blends smoothly between anatomically calibrated free-space thumb angles (when not
        pinching) and 3D fingertip-to-fingertip pinch IK (when ``pinch_strength > 0``).
        """
        cfg = self._config
        lo11, hi11 = ACTIVE_LIMITS_RAD[0]
        lo12, hi12 = ACTIVE_LIMITS_RAD[1]
        palmar_sign = self._kin.palmar_sign

        q21, q31, q41, q51 = four_finger_q
        fk_fingers = self._kin.fingertip_positions((0.0, 0.0, q21, q31, q41, q51))

        # Anatomically calibrated free-space target (avoids rest-pose elevation bias on J2)
        q11_free, q12_free = self._solve_thumb_free_space(aligned_lm)

        # Pinch relative-vector target with minimum pad clearance.
        p_thumb_h = aligned_lm[LM_THUMB_TIP]
        p_pinch_target: Optional[Vec3] = None
        if pinch_finger is not None and pinch_strength > 0.0:
            d_rel = _vsub(p_thumb_h, aligned_lm[_FINGER_TIP_LM_INDEX[pinch_finger]])
            d_rel_norm = _vnorm(d_rel)
            d_min = cfg.pinch_min_clearance_m
            if d_rel_norm < d_min:
                if d_rel_norm > 1e-6:
                    u_dir = _vscale(d_rel, 1.0 / d_rel_norm)
                else:
                    to_base = _vsub(self._p11_origin, fk_fingers[pinch_finger])
                    tb_norm = _vnorm(to_base)
                    u_dir = _vscale(to_base, 1.0 / tb_norm) if tb_norm > 1e-6 else (0.0, palmar_sign, 0.0)
                d_desired = _vscale(u_dir, d_min)
            else:
                d_desired = d_rel
            p_pinch_target = _vadd(fk_fingers[pinch_finger], d_desired)

        # Free-space prior in joint space (scaled to comparable meter-equivalent units via ~0.055m lever arm)
        w_free = 0.055 * (1.0 - 0.85 * pinch_strength)
        w_pinch = cfg.pinch_weight * pinch_strength if p_pinch_target is not None else 0.0
        w_barrier = 8.0
        non_pinch_clr = cfg.non_pinch_clearance_m

        def eval_cost(q11: float, q12: float) -> Tuple[float, Vec3]:
            p_th = self._kin.fingertip_positions((q11, q12, q21, q31, q41, q51))["thumb"]
            cost = 0.5 * (w_free * w_free) * ((q11 - q11_free) ** 2 + (q12 - q12_free) ** 2)
            if p_pinch_target is not None and w_pinch > 0.0:
                r_p = _vsub(p_th, p_pinch_target)
                cost += 0.5 * (w_pinch * w_pinch) * _vdot(r_p, r_p)
            if non_pinch_clr > 0.0:
                for fname in _FOUR_FINGERS:
                    if fname == pinch_finger and pinch_strength > 0.0:
                        continue
                    dist = _vdist(p_th, fk_fingers[fname])
                    if dist < non_pinch_clr:
                        pen = non_pinch_clr - dist
                        cost += 0.5 * (w_barrier * w_barrier) * pen * pen
            return (cost, p_th)

        best_q11, best_q12 = q11_free, q12_free
        cur_cost, cur_p_th = eval_cost(best_q11, best_q12)

        # If pinching, also test a pinch-aimed warm-start and pick the lower-cost start.
        if p_pinch_target is not None and pinch_strength > 0.25:
            r_span = max(1e-6, self._thumb_rxy_open - self._thumb_rxy_closed)
            d_p = _vsub(p_pinch_target, self._p11_origin)
            az_p = math.atan2(palmar_sign * d_p[1], d_p[0])
            cand11 = _clamp(az_p - self._thumb_az_open, lo11, hi11)
            r_p_xy = math.hypot(d_p[0], d_p[1])
            u_p_flex = _clamp((self._thumb_rxy_open - r_p_xy) / r_span, 0.0, 1.0)
            cand12 = _clamp(lo12 + u_p_flex * (hi12 - lo12), lo12, hi12)
            cand_cost, cand_p = eval_cost(cand11, cand12)
            if cand_cost < cur_cost:
                best_q11, best_q12, cur_cost, cur_p_th = cand11, cand12, cand_cost, cand_p

        q11, q12 = best_q11, best_q12
        lam = max(1e-7, float(cfg.thumb_lm_damping))
        n_iters = max(1, int(cfg.thumb_ik_iters))

        for _ in range(n_iters):
            q_full = (q11, q12, q21, q31, q41, q51)
            jac = self._kin.fingertip_jacobian(q_full, "thumb")
            # Analytic 3x2 Jacobian columns for (finger11, finger12).
            j0: Vec3 = (jac[0][0], jac[1][0], jac[2][0])
            j1: Vec3 = (jac[0][1], jac[1][1], jac[2][1])

            # Term 1: Free-space anatomical prior
            wf2 = w_free * w_free
            h00 = wf2
            h01 = 0.0
            h11 = wf2
            g0 = wf2 * (q11 - q11_free)
            g1 = wf2 * (q12 - q12_free)

            # Term 2: Pinch relative-vector objective
            if p_pinch_target is not None and w_pinch > 0.0:
                w2 = w_pinch * w_pinch
                r = _vsub(cur_p_th, p_pinch_target)
                h00 += w2 * _vdot(j0, j0)
                h01 += w2 * _vdot(j0, j1)
                h11 += w2 * _vdot(j1, j1)
                g0 += w2 * _vdot(j0, r)
                g1 += w2 * _vdot(j1, r)

            # Term 3: Non-pinch clearance barrier
            if non_pinch_clr > 0.0:
                w2 = w_barrier * w_barrier
                for fname in _FOUR_FINGERS:
                    if fname == pinch_finger and pinch_strength > 0.0:
                        continue
                    diff = _vsub(cur_p_th, fk_fingers[fname])
                    dist = _vnorm(diff)
                    if dist < non_pinch_clr:
                        u_out = _vscale(diff, 1.0 / dist) if dist > 1e-6 else (0.0, palmar_sign, 0.0)
                        rb = dist - non_pinch_clr  # negative when violating clearance
                        jb0 = _vdot(u_out, j0)
                        jb1 = _vdot(u_out, j1)
                        h00 += w2 * jb0 * jb0
                        h01 += w2 * jb0 * jb1
                        h11 += w2 * jb1 * jb1
                        g0 += w2 * jb0 * rb
                        g1 += w2 * jb1 * rb

            # Solve damped 2x2 normal equations: (H + lam * I) * dq = -g
            a00 = h00 + lam
            a11 = h11 + lam
            det = a00 * a11 - h01 * h01
            if abs(det) < 1e-18:
                lam = min(1e2, lam * 4.0)
                continue
            dq0 = -(a11 * g0 - h01 * g1) / det
            dq1 = -(-h01 * g0 + a00 * g1) / det

            # Cap per-iteration step for stability
            dq0 = _clamp(dq0, -0.5, 0.5)
            dq1 = _clamp(dq1, -0.5, 0.5)

            cand11 = _clamp(q11 + dq0, lo11, hi11)
            cand12 = _clamp(q12 + dq1, lo12, hi12)
            cand_cost, cand_p = eval_cost(cand11, cand12)

            if cand_cost < cur_cost:
                step_sz = math.hypot(cand11 - q11, cand12 - q12)
                q11, q12 = cand11, cand12
                cur_cost, cur_p_th = cand_cost, cand_p
                lam = max(1e-6, lam * 0.5)
                if step_sz < 1e-5:
                    break
            else:
                lam = min(1e2, lam * 4.0)

        if p_pinch_target is not None and pinch_strength > 0.5:
            residual_m = _vdist(cur_p_th, p_pinch_target)
        else:
            p_free_fk = self._kin.fingertip_positions((q11_free, q12_free, q21, q31, q41, q51))["thumb"]
            residual_m = _vdist(cur_p_th, p_free_fk)
        return (q11, q12, residual_m)

    def solve_landmarks(
        self,
        landmarks: Any,
        *,
        mirrored: bool = False,
    ) -> Tuple[Axes6Float, Optional[str], float, float]:
        """Solve raw 6 active joint angles (rad) from 21 landmarks.

        Returns ``(joint_angles_rad, pinch_finger, pinch_strength, ik_residual_m)``.
        """
        aligned = self.align_palm(landmarks, mirrored=mirrored)
        four_q = self._solve_four_fingers(aligned.landmarks)
        pinch_finger, pinch_strength = self._detect_pinch(aligned.landmarks)
        q11, q12, residual_m = self._solve_thumb_ik(
            aligned.landmarks,
            four_q,
            pinch_finger,
            pinch_strength,
        )
        q_all: Axes6Float = (q11, q12, four_q[0], four_q[1], four_q[2], four_q[3])
        return (q_all, pinch_finger, pinch_strength, residual_m)

    def solve(self, observation: HandObservation) -> RetargetResult:
        """Solve a single ``HandObservation`` statelessly (no temporal filtering)."""
        q_rad, pinch_finger, pinch_strength, residual_m = self.solve_landmarks(
            observation.landmarks,
            mirrored=observation.mirrored,
        )
        fk = self._kin.forward(q_rad)
        positions = self._kin.rad_to_positions(q_rad)
        sdk_deg = self._kin.positions_to_sdk_angles_deg(positions)
        return RetargetResult(
            handedness=self._kin.direction,
            hand_id=observation.hand_id,
            timestamp_s=float(observation.timestamp_s),
            joint_angles_rad=q_rad,
            mimic_angles_rad=fk.mimic_angles_rad,
            positions=positions,
            sdk_angles_deg=sdk_deg,
            fingertips_m=fk.fingertips,
            pinch_finger=pinch_finger,
            pinch_strength=pinch_strength,
            ik_residual_m=residual_m,
            valid=True,
        )


_TrackKey = Tuple[HandDirection, Optional[Union[int, str]]]


class _HandTrackState:
    __slots__ = ("solver", "filters", "last_timestamp_s", "last_q_rad", "last_positions")

    def __init__(self, direction: HandDirection, config: RetargetConfig) -> None:
        self.solver = HandIKSolver(direction, config)
        self.filters: Tuple[OneEuroFilter, ...] = tuple(
            OneEuroFilter(
                min_cutoff=config.one_euro_min_cutoff,
                beta=config.one_euro_beta,
                d_cutoff=config.one_euro_d_cutoff,
            )
            for _ in range(6)
        )
        self.last_timestamp_s: Optional[float] = None
        self.last_q_rad: Optional[Axes6Float] = None
        self.last_positions: Optional[Axes6Int] = None

    def reset(self) -> None:
        for flt in self.filters:
            flt.reset()
        self.last_timestamp_s = None
        self.last_q_rad = None
        self.last_positions = None

    def apply_config(self, config: RetargetConfig) -> None:
        self.solver = HandIKSolver(self.solver.direction, config)
        for flt in self.filters:
            flt.min_cutoff = float(config.one_euro_min_cutoff)
            flt.beta = float(config.one_euro_beta)
            flt.d_cutoff = float(config.one_euro_d_cutoff)


class VisionRetargeter:
    """Stateful multi-hand vision retargeting pipeline with temporal conditioning.

    Routes each observation by ``(handedness, hand_id)`` to an independent
    ``HandIKSolver`` and per-axis One-Euro filter, velocity limiter, and
    deadband state so single-hand and dual-hand pipelines share one interface.
    """

    def __init__(
        self,
        config: Optional[RetargetConfig] = None,
        *,
        allowed_hands: Optional[Sequence[HandDirectionLike]] = None,
    ) -> None:
        self._config: RetargetConfig = config if config is not None else RetargetConfig()
        if allowed_hands is None:
            self._allowed_hands: Optional[FrozenSet[HandDirection]] = None
        else:
            self._allowed_hands = frozenset(normalize_hand_direction(h) for h in allowed_hands)
        self._tracks: Dict[_TrackKey, _HandTrackState] = {}

    @property
    def config(self) -> RetargetConfig:
        return self._config

    @property
    def allowed_hands(self) -> Optional[FrozenSet[HandDirection]]:
        return self._allowed_hands

    def update_config(self, config: RetargetConfig) -> None:
        """Hot-update retargeting and filtering parameters across all active hand tracks."""
        self._config = config
        for track in self._tracks.values():
            track.apply_config(config)

    def reset(
        self,
        handedness: Optional[HandDirectionLike] = None,
        hand_id: Optional[Union[int, str]] = None,
    ) -> None:
        """Reset temporal filter state for all hands, one handedness, or a specific hand track."""
        if handedness is None and hand_id is None:
            for track in self._tracks.values():
                track.reset()
            self._tracks.clear()
            return

        norm_dir = normalize_hand_direction(handedness) if handedness is not None else None
        keys_to_remove: List[_TrackKey] = []
        for key, track in self._tracks.items():
            k_dir, k_id = key
            dir_match = norm_dir is None or k_dir == norm_dir
            id_match = hand_id is None or k_id == hand_id
            if dir_match and id_match:
                track.reset()
                keys_to_remove.append(key)
        for key in keys_to_remove:
            del self._tracks[key]

    def _try_normalize_handedness(self, handedness: HandDirectionLike) -> Optional[HandDirection]:
        try:
            return normalize_hand_direction(handedness)
        except ValueError:
            return None

    def _is_allowed(self, handedness: HandDirectionLike) -> bool:
        norm = self._try_normalize_handedness(handedness)
        if norm is None:
            return False
        if self._allowed_hands is not None and norm not in self._allowed_hands:
            return False
        return True

    def _get_track(self, direction: HandDirection, hand_id: Optional[Union[int, str]]) -> _HandTrackState:
        key: _TrackKey = (direction, hand_id)
        track = self._tracks.get(key)
        if track is None:
            track = _HandTrackState(direction, self._config)
            self._tracks[key] = track
        return track

    def _invalid_result(
        self,
        direction: HandDirection,
        observation: HandObservation,
        track: Optional[_HandTrackState],
    ) -> RetargetResult:
        kin = track.solver.kinematics if track is not None else HandKinematics(
            HandDirection.Right if direction == HandDirection.Unknown else direction,
            coupling=self._config.coupling,
        )
        q_rad: Axes6Float = track.last_q_rad if (track is not None and track.last_q_rad is not None) else (
            0.0,
            0.0,
            0.0,
            0.0,
            0.0,
            0.0,
        )
        fk = kin.forward(q_rad)
        positions: Axes6Int = (
            track.last_positions
            if (track is not None and track.last_positions is not None)
            else (0, 0, 0, 0, 0, 0)
        )
        sdk_deg = kin.positions_to_sdk_angles_deg(positions)
        return RetargetResult(
            handedness=direction,
            hand_id=observation.hand_id,
            timestamp_s=float(observation.timestamp_s),
            joint_angles_rad=q_rad,
            mimic_angles_rad=fk.mimic_angles_rad,
            positions=positions,
            sdk_angles_deg=sdk_deg,
            fingertips_m=fk.fingertips,
            pinch_finger=None,
            pinch_strength=0.0,
            ik_residual_m=0.0,
            valid=False,
        )

    def retarget_hand(self, observation: HandObservation) -> RetargetResult:
        """Retarget a single ``HandObservation`` with per-hand temporal conditioning."""
        cfg = self._config
        norm_dir = self._try_normalize_handedness(observation.handedness)
        if norm_dir is None:
            return self._invalid_result(HandDirection.Unknown, observation, None)
        if self._allowed_hands is not None and norm_dir not in self._allowed_hands:
            return self._invalid_result(norm_dir, observation, self._tracks.get((norm_dir, observation.hand_id)))

        track = self._get_track(norm_dir, observation.hand_id)
        if float(observation.confidence) < cfg.min_confidence or not math.isfinite(float(observation.timestamp_s)):
            return self._invalid_result(norm_dir, observation, track)

        try:
            raw_q, pinch_finger, pinch_strength, residual_m = track.solver.solve_landmarks(
                observation.landmarks,
                mirrored=observation.mirrored,
            )
        except (ValueError, TypeError, IndexError):
            return self._invalid_result(norm_dir, observation, track)

        ts = float(observation.timestamp_s)
        first_frame = False
        if track.last_timestamp_s is None:
            first_frame = True
            dt = 0.0
        else:
            dt = ts - track.last_timestamp_s
            if dt <= 0.0 or dt > cfg.max_gap_reset_s:
                track.reset()
                first_frame = True
                dt = 0.0

        # 1. One-Euro adaptive low-pass smoothing (per active joint in radians).
        smooth_q = [track.filters[i].filter(raw_q[i], dt) for i in range(6)]

        # 2. Velocity limiter (rad/s) + URDF limit clamping.
        limited_list: List[float] = []
        for i in range(6):
            lo, hi = ACTIVE_LIMITS_RAD[i]
            q_val = smooth_q[i]
            if (
                not first_frame
                and track.last_q_rad is not None
                and dt > 0.0
                and cfg.max_joint_vel_rad_s > 0.0
            ):
                max_step = cfg.max_joint_vel_rad_s * dt
                prev = track.last_q_rad[i]
                q_val = prev + _clamp(q_val - prev, -max_step, max_step)
            limited_list.append(_clamp(q_val, lo, hi))
        limited_q: Axes6Float = (
            limited_list[0],
            limited_list[1],
            limited_list[2],
            limited_list[3],
            limited_list[4],
            limited_list[5],
        )

        # 3. Convert to strict native int stroke counts [0..10000] + deadband with endpoint preservation.
        kin = track.solver.kinematics
        raw_pos = kin.rad_to_positions(limited_q)
        deadband = max(0, int(cfg.deadband_counts))
        pos_list: List[int] = []
        for i in range(6):
            p_new = int(raw_pos[i])
            if p_new <= POSITION_MIN:
                pos_list.append(int(POSITION_MIN))
            elif p_new >= POSITION_MAX:
                pos_list.append(int(POSITION_MAX))
            elif track.last_positions is not None and abs(p_new - track.last_positions[i]) < deadband:
                pos_list.append(int(track.last_positions[i]))
            else:
                pos_list.append(int(p_new))
        positions: Axes6Int = (
            pos_list[0],
            pos_list[1],
            pos_list[2],
            pos_list[3],
            pos_list[4],
            pos_list[5],
        )

        track.last_timestamp_s = ts
        track.last_q_rad = limited_q
        track.last_positions = positions

        fk = kin.forward(limited_q)
        sdk_deg = kin.positions_to_sdk_angles_deg(positions)
        return RetargetResult(
            handedness=norm_dir,
            hand_id=observation.hand_id,
            timestamp_s=ts,
            joint_angles_rad=limited_q,
            mimic_angles_rad=fk.mimic_angles_rad,
            positions=positions,
            sdk_angles_deg=sdk_deg,
            fingertips_m=fk.fingertips,
            pinch_finger=pinch_finger,
            pinch_strength=pinch_strength,
            ik_residual_m=residual_m,
            valid=True,
        )

    def retarget_hands(self, observations: Sequence[HandObservation]) -> List[RetargetResult]:
        """Batch-retarget a list of hand observations, skipping disallowed hands."""
        results: List[RetargetResult] = []
        for obs in observations:
            if not self._is_allowed(obs.handedness):
                continue
            results.append(self.retarget_hand(obs))
        return results


__all__ = [
    "AlignedPalm",
    "HandIKSolver",
    "HandObservation",
    "OneEuroFilter",
    "ROBOT_PALM_LENGTH_M",
    "ROBOT_PALM_WIDTH_M",
    "RetargetConfig",
    "RetargetResult",
    "VisionRetargeter",
]
