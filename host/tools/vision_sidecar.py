"""Zero-Qt Vision Teleop Sidecar for RP Hand Studio (Avalonia).

Runs MediaPipe Tasks HandLandmarker + ``rphand`` vision retargeting + OpenCV HUD rendering
in an isolated child process communicating with the Avalonia host over localhost TCP.

Protocol (127.0.0.1:<port>):
  Startup stdout line 1:
    {"ready": true, "port": <actual_port>}

  Host -> Sidecar (newline-delimited UTF-8 JSON):
    {"cmd": "ping"}
    {"cmd": "enumerate_cameras"}
    {"cmd": "start", "camera_index": 0, "target_direction": "Right", "mirror": true, "preset": "balanced"}
    {"cmd": "update", "target_direction": "Right", "mirror": true, "preset": "fast"}
    {"cmd": "stop"}
    {"cmd": "shutdown"}

  Sidecar -> Host (5-byte binary framing header: [uint8 msg_type][uint32 BE length][payload]):
    msg_type = 0x01: UTF-8 JSON message (cameras, telemetry, retarget, error, started, stopped, pong, bye)
    msg_type = 0x02: JPEG-encoded RGB preview frame with 21-point skeleton + pinch + HUD overlay
"""

from __future__ import annotations

import argparse
import ctypes
import dataclasses
import importlib
import importlib.util
import inspect
import json
import os
import re
import signal
import socket
import struct
import sys
import threading
import time
import types
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable, Dict, List, Optional, Sequence, Tuple

# Auto-load bundled slim vision dependencies (e.g. /opt/rphand-studio/tools/vision_deps)
_BUNDLED_VISION_DEPS = Path(__file__).resolve().parent / "vision_deps"
if _BUNDLED_VISION_DEPS.is_dir():
    _deps_str = str(_BUNDLED_VISION_DEPS)
    if _deps_str not in sys.path:
        sys.path.insert(0, _deps_str)


def _ensure_slim_mediapipe_stubs() -> None:
    """Stub unused optional plotting/audio modules eagerly imported by mediapipe.tasks.python.vision.

    This sidecar uses OpenCV for all skeleton/HUD rendering and never invokes matplotlib or sounddevice.
    """
    if "matplotlib" not in sys.modules and importlib.util.find_spec("matplotlib") is None:
        mp_stub = types.ModuleType("matplotlib")
        plt_stub = types.ModuleType("matplotlib.pyplot")
        mp_stub.pyplot = plt_stub  # type: ignore[attr-defined]
        sys.modules["matplotlib"] = mp_stub
        sys.modules["matplotlib.pyplot"] = plt_stub
    if "sounddevice" not in sys.modules and importlib.util.find_spec("sounddevice") is None:
        sys.modules["sounddevice"] = types.ModuleType("sounddevice")


try:
    import numpy as np  # type: ignore[import-not-found]
except ImportError:
    np = None  # type: ignore[assignment]

# ---------------------------------------------------------------------------
# Framing & rendering constants
# ---------------------------------------------------------------------------
MSG_TYPE_JSON: int = 0x01
MSG_TYPE_JPEG: int = 0x02
JPEG_QUALITY: int = 80

# MediaPipe 21-point hand skeleton connections
_PALM_CONNECTIONS: Tuple[Tuple[int, int], ...] = (
    (0, 1),
    (0, 5),
    (5, 9),
    (9, 13),
    (13, 17),
    (0, 17),
)
_FINGER_CONNECTIONS: Tuple[Tuple[int, int], ...] = (
    # Thumb
    (1, 2),
    (2, 3),
    (3, 4),
    # Index
    (5, 6),
    (6, 7),
    (7, 8),
    # Middle
    (9, 10),
    (10, 11),
    (11, 12),
    # Ring
    (13, 14),
    (14, 15),
    (15, 16),
    # Pinky
    (17, 18),
    (18, 19),
    (19, 20),
)
_FINGERTIP_INDICES: Tuple[int, ...] = (4, 8, 12, 16, 20)
_PINCH_FINGER_TO_TIP: Dict[str, int] = {
    "index": 8,
    "middle": 12,
    "ring": 16,
    "pinky": 20,
}

# Hand-lost safety hold threshold (seconds)
_HAND_LOST_HOLD_S: float = 0.5

# Windows camera device interface GUIDs
_WIN_KSCATEGORY_VIDEO_CAMERA: str = "{e5323777-f976-4f5b-9b55-b94699c46e44}"
_WIN_KSCATEGORY_SENSOR_CAMERA: str = "{24e552d7-6523-47f7-a647-d3465bf1f5ca}"
_WIN_KSCATEGORY_VIDEO: str = "{6994ad05-93ef-11d0-a3cc-00a0c9223196}"

# Linux V4L2 constants
_V4L2_VIDIOC_QUERYCAP: int = 0x80685600
_V4L2_CAP_VIDEO_CAPTURE: int = 0x00000001
_V4L2_CAP_DEVICE_CAPS: int = 0x80000000

TELEOP_SMOOTHING_PRESETS: Dict[str, Dict[str, float | int]] = {
    "smooth": {
        "one_euro_min_cutoff": 1.0,
        "one_euro_beta": 0.04,
        "max_joint_vel_rad_s": 3.0,
        "deadband_counts": 25,
    },
    "balanced": {
        "one_euro_min_cutoff": 1.5,
        "one_euro_beta": 0.08,
        "max_joint_vel_rad_s": 4.5,
        "deadband_counts": 20,
    },
    "fast": {
        "one_euro_min_cutoff": 2.5,
        "one_euro_beta": 0.16,
        "max_joint_vel_rad_s": 6.5,
        "deadband_counts": 12,
    },
}

# Process-wide HandLandmarker cache & camera-index serialization.
# Workaround for mediapipe==1.5.0 on Windows where HandLandmarker.close() / __del__()
# blocks ~42s inside MpHandLandmarkerClose(). Keeping a single cached instance avoids
# runtime close/GC deadlocks, and shutdown calls os._exit(0) so exit is instant (<50ms).
_LANDMARKER_CACHE_LOCK = threading.Lock()
_LANDMARKER_USE_LOCK = threading.Lock()
_LANDMARKER_CACHE: Dict[str, Any] = {}
_LANDMARKER_LAST_TS_MS: int = 0

_CAMERA_LOCKS_GUARD = threading.Lock()
_CAMERA_INDEX_LOCKS: Dict[int, threading.Lock] = {}
_ACTIVE_CAMERA_INDICES: set[int] = set()


# ---------------------------------------------------------------------------
# Camera locks, landmarker cache, and frame normalization
# ---------------------------------------------------------------------------
def _get_camera_lock(camera_index: int) -> threading.Lock:
    with _CAMERA_LOCKS_GUARD:
        lock = _CAMERA_INDEX_LOCKS.get(camera_index)
        if lock is None:
            lock = threading.Lock()
            _CAMERA_INDEX_LOCKS[camera_index] = lock
        return lock


def _get_cached_hand_landmarker(model_path: Path) -> Any:
    """Return a cached MediaPipe HandLandmarker (RunningMode.VIDEO) for ``model_path``."""
    _ensure_slim_mediapipe_stubs()
    from mediapipe.tasks.python import BaseOptions
    from mediapipe.tasks.python.vision import (
        HandLandmarker,
        HandLandmarkerOptions,
        RunningMode,
    )

    key = str(model_path.resolve())
    with _LANDMARKER_CACHE_LOCK:
        cached = _LANDMARKER_CACHE.get(key)
        if cached is not None:
            return cached
        # Load via bytes buffer on Windows to avoid C++/MediaPipe non-ASCII & space path issues.
        model_bytes = model_path.read_bytes()
        options = HandLandmarkerOptions(
            base_options=BaseOptions(model_asset_buffer=model_bytes),
            running_mode=RunningMode.VIDEO,
            num_hands=2,
            min_hand_detection_confidence=0.5,
            min_hand_presence_confidence=0.5,
            min_tracking_confidence=0.5,
        )
        landmarker = HandLandmarker.create_from_options(options)
        _LANDMARKER_CACHE[key] = landmarker
        return landmarker


def _next_landmarker_timestamp_ms(now_s: float) -> int:
    """Return a strictly increasing millisecond timestamp for shared RunningMode.VIDEO sessions.

    Caller must hold ``_LANDMARKER_USE_LOCK``.
    """
    global _LANDMARKER_LAST_TS_MS
    ts_ms = int(now_s * 1000.0)
    if ts_ms <= _LANDMARKER_LAST_TS_MS:
        ts_ms = _LANDMARKER_LAST_TS_MS + 1
    _LANDMARKER_LAST_TS_MS = ts_ms
    return ts_ms


def _normalize_frame_to_rgb_uint8(frame: Any, cv2_mod: Any) -> Optional[np.ndarray]:
    """Convert a camera frame (1/3/4 channels, uint8/uint16/float) into an (H, W, 3) uint8 RGB image."""
    if frame is None or not isinstance(frame, np.ndarray) or frame.size == 0:
        return None
    if frame.ndim not in (2, 3):
        return None

    if frame.dtype != np.uint8:
        if frame.dtype == np.uint16:
            frame = (frame >> 8).astype(np.uint8)
        else:
            frame = cv2_mod.convertScaleAbs(frame)

    if frame.ndim == 2:
        return cv2_mod.cvtColor(frame, cv2_mod.COLOR_GRAY2RGB)

    ch = frame.shape[2]
    if ch == 3:
        return cv2_mod.cvtColor(frame, cv2_mod.COLOR_BGR2RGB)
    if ch == 4:
        return cv2_mod.cvtColor(frame, cv2_mod.COLOR_BGRA2RGB)
    if ch == 1:
        return cv2_mod.cvtColor(frame[:, :, 0], cv2_mod.COLOR_GRAY2RGB)
    return None


def default_hand_landmarker_model_path() -> Path:
    """Locate ``hand_landmarker.task`` across Avalonia assets and sibling ``rphand_host`` tree."""
    here = Path(__file__).resolve()
    candidates: List[Path] = []
    for parent in here.parents:
        candidates.append(parent / "assets" / "models" / "hand_landmarker.task")
        candidates.append(parent / "Assets" / "models" / "hand_landmarker.task")
        candidates.append(parent / "host" / "assets" / "models" / "hand_landmarker.task")
        candidates.append(parent / "rphand_host_avalonia" / "assets" / "models" / "hand_landmarker.task")
        candidates.append(parent / "rphand_host" / "assets" / "models" / "hand_landmarker.task")

    for cand in candidates:
        if cand.is_file():
            return cand
    return here.parent.parent / "assets" / "models" / "hand_landmarker.task"


# ---------------------------------------------------------------------------
# Zero-Qt Cross-Platform Camera Enumeration
# ---------------------------------------------------------------------------
@dataclass(frozen=True)
class CameraDeviceInfo:
    """Metadata for a detected local or USB RGB camera device."""

    index: int
    name: str
    device_id: str = ""


def _probe_opencv_camera_indices(max_indices: int = 4) -> Optional[List[int]]:
    """Probe OpenCV camera indices ``0..max_indices-1`` and return openable indices.

    Any camera index currently held open by an active worker is treated as openable
    without double-opening it.
    """
    try:
        import cv2
    except Exception:
        return None

    with _CAMERA_LOCKS_GUARD:
        active_indices = set(_ACTIVE_CAMERA_INDICES)

    prev_log_level: Optional[int] = None
    cv_logging = getattr(getattr(cv2, "utils", None), "logging", None)
    if cv_logging is not None and hasattr(cv_logging, "getLogLevel") and hasattr(cv_logging, "setLogLevel"):
        try:
            prev_log_level = cv_logging.getLogLevel()
            cv_logging.setLogLevel(getattr(cv_logging, "LOG_LEVEL_SILENT", 0))
        except Exception:
            prev_log_level = None

    openable: List[int] = []
    try:
        for idx in range(max_indices):
            if idx in active_indices:
                openable.append(idx)
                continue
            cap = None
            try:
                if sys.platform == "win32":
                    cap = cv2.VideoCapture(idx, cv2.CAP_DSHOW)
                else:
                    cap = cv2.VideoCapture(idx)
                if cap is not None and cap.isOpened():
                    openable.append(idx)
            except Exception:
                continue
            finally:
                if cap is not None:
                    try:
                        cap.release()
                    except Exception:
                        pass
    finally:
        if prev_log_level is not None and cv_logging is not None:
            try:
                cv_logging.setLogLevel(prev_log_level)
            except Exception:
                pass

    return openable


def _enumerate_windows_setupapi_cameras() -> List[Tuple[str, str]]:
    """Enumerate Windows RGB cameras via SetupAPI ``KSCATEGORY_VIDEO_CAMERA``.

    Explicitly excludes any device registered under ``KSCATEGORY_SENSOR_CAMERA``
    (e.g. Windows Hello IR cameras / ``AvStream Media Device`` depth/IR sensors).
    Returns ``[(friendly_name, device_interface_path), ...]`` in <20 ms.
    """
    from ctypes import wintypes

    class _GUID(ctypes.Structure):
        _fields_ = [
            ("Data1", wintypes.DWORD),
            ("Data2", wintypes.WORD),
            ("Data3", wintypes.WORD),
            ("Data4", ctypes.c_ubyte * 8),
        ]

    class _SP_DEVICE_INTERFACE_DATA(ctypes.Structure):
        _fields_ = [
            ("cbSize", wintypes.DWORD),
            ("InterfaceClassGuid", _GUID),
            ("Flags", wintypes.DWORD),
            ("Reserved", ctypes.c_void_p),
        ]

    class _SP_DEVINFO_DATA(ctypes.Structure):
        _fields_ = [
            ("cbSize", wintypes.DWORD),
            ("ClassGuid", _GUID),
            ("DevInst", wintypes.DWORD),
            ("Reserved", ctypes.c_void_p),
        ]

    def _make_guid(guid_str: str) -> _GUID:
        return _GUID.from_buffer_copy(uuid.UUID(guid_str).bytes_le)

    setupapi = ctypes.WinDLL("setupapi", use_last_error=True)

    setupapi.SetupDiGetClassDevsW.argtypes = [
        ctypes.POINTER(_GUID),
        wintypes.LPCWSTR,
        wintypes.HWND,
        wintypes.DWORD,
    ]
    setupapi.SetupDiGetClassDevsW.restype = wintypes.HANDLE

    setupapi.SetupDiEnumDeviceInterfaces.argtypes = [
        wintypes.HANDLE,
        ctypes.c_void_p,
        ctypes.POINTER(_GUID),
        wintypes.DWORD,
        ctypes.POINTER(_SP_DEVICE_INTERFACE_DATA),
    ]
    setupapi.SetupDiEnumDeviceInterfaces.restype = wintypes.BOOL

    setupapi.SetupDiGetDeviceInterfaceDetailW.argtypes = [
        wintypes.HANDLE,
        ctypes.POINTER(_SP_DEVICE_INTERFACE_DATA),
        ctypes.c_void_p,
        wintypes.DWORD,
        ctypes.POINTER(wintypes.DWORD),
        ctypes.POINTER(_SP_DEVINFO_DATA),
    ]
    setupapi.SetupDiGetDeviceInterfaceDetailW.restype = wintypes.BOOL

    setupapi.SetupDiGetDeviceInstanceIdW.argtypes = [
        wintypes.HANDLE,
        ctypes.POINTER(_SP_DEVINFO_DATA),
        wintypes.LPWSTR,
        wintypes.DWORD,
        ctypes.POINTER(wintypes.DWORD),
    ]
    setupapi.SetupDiGetDeviceInstanceIdW.restype = wintypes.BOOL

    setupapi.SetupDiGetDeviceRegistryPropertyW.argtypes = [
        wintypes.HANDLE,
        ctypes.POINTER(_SP_DEVINFO_DATA),
        wintypes.DWORD,
        ctypes.POINTER(wintypes.DWORD),
        ctypes.c_void_p,
        wintypes.DWORD,
        ctypes.POINTER(wintypes.DWORD),
    ]
    setupapi.SetupDiGetDeviceRegistryPropertyW.restype = wintypes.BOOL

    setupapi.SetupDiDestroyDeviceInfoList.argtypes = [wintypes.HANDLE]
    setupapi.SetupDiDestroyDeviceInfoList.restype = wintypes.BOOL

    DIGCF_PRESENT = 0x00000002
    DIGCF_DEVICEINTERFACE = 0x00000010
    SPDRP_DEVICEDESC = 0x00000000
    SPDRP_FRIENDLYNAME = 0x0000000C
    INVALID_HANDLE_VALUE = wintypes.HANDLE(-1).value
    DETAIL_CB_SIZE = 8 if ctypes.sizeof(ctypes.c_void_p) == 8 else 6

    def _query_interface_class(guid_str: str) -> List[Tuple[str, str, str]]:
        """Return ``[(friendly_name, device_interface_path, device_instance_id), ...]``."""
        guid = _make_guid(guid_str)
        hdev = setupapi.SetupDiGetClassDevsW(
            ctypes.byref(guid), None, None, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
        )
        if not hdev or hdev == INVALID_HANDLE_VALUE:
            return []

        results: List[Tuple[str, str, str]] = []
        try:
            idx = 0
            while True:
                ifdata = _SP_DEVICE_INTERFACE_DATA()
                ifdata.cbSize = ctypes.sizeof(_SP_DEVICE_INTERFACE_DATA)
                if not setupapi.SetupDiEnumDeviceInterfaces(
                    hdev, None, ctypes.byref(guid), idx, ctypes.byref(ifdata)
                ):
                    break
                idx += 1

                req_size = wintypes.DWORD(0)
                devinfo = _SP_DEVINFO_DATA()
                devinfo.cbSize = ctypes.sizeof(_SP_DEVINFO_DATA)
                setupapi.SetupDiGetDeviceInterfaceDetailW(
                    hdev, ctypes.byref(ifdata), None, 0, ctypes.byref(req_size), ctypes.byref(devinfo)
                )
                if req_size.value <= 4:
                    continue

                buf = ctypes.create_string_buffer(req_size.value)
                ctypes.memmove(buf, ctypes.byref(wintypes.DWORD(DETAIL_CB_SIZE)), 4)
                ok = setupapi.SetupDiGetDeviceInterfaceDetailW(
                    hdev,
                    ctypes.byref(ifdata),
                    buf,
                    req_size.value,
                    None,
                    ctypes.byref(devinfo),
                )
                dev_path = ctypes.wstring_at(ctypes.addressof(buf) + 4) if ok else ""

                inst_buf = ctypes.create_unicode_buffer(512)
                inst_id = ""
                if setupapi.SetupDiGetDeviceInstanceIdW(
                    hdev, ctypes.byref(devinfo), inst_buf, len(inst_buf), None
                ):
                    inst_id = inst_buf.value

                def _get_reg_prop(prop: int) -> str:
                    pbuf = ctypes.create_unicode_buffer(512)
                    if setupapi.SetupDiGetDeviceRegistryPropertyW(
                        hdev,
                        ctypes.byref(devinfo),
                        prop,
                        None,
                        pbuf,
                        ctypes.sizeof(pbuf),
                        None,
                    ):
                        return pbuf.value.strip()
                    return ""

                friendly = _get_reg_prop(SPDRP_FRIENDLYNAME) or _get_reg_prop(SPDRP_DEVICEDESC)
                results.append((friendly, dev_path, inst_id))
        finally:
            setupapi.SetupDiDestroyDeviceInfoList(hdev)
        return results

    # Collect Windows Hello IR / depth sensor devices first so we can exclude them strictly
    sensor_entries = _query_interface_class(_WIN_KSCATEGORY_SENSOR_CAMERA)
    sensor_inst_ids = {inst.lower() for _n, _p, inst in sensor_entries if inst}

    rgb_entries = _query_interface_class(_WIN_KSCATEGORY_VIDEO_CAMERA)
    if not rgb_entries:
        # Fallback for older WDM/UVC drivers that only register KSCATEGORY_VIDEO
        rgb_entries = _query_interface_class(_WIN_KSCATEGORY_VIDEO)

    seen_inst: set[str] = set()
    filtered: List[Tuple[str, str]] = []
    sensor_guid_lower = _WIN_KSCATEGORY_SENSOR_CAMERA.lower()

    for pos, (friendly, dev_path, inst_id) in enumerate(rgb_entries):
        inst_key = inst_id.lower() if inst_id else dev_path.lower()
        if inst_key and inst_key in sensor_inst_ids:
            continue
        if sensor_guid_lower in dev_path.lower():
            continue
        if inst_key and inst_key in seen_inst:
            continue
        if inst_key:
            seen_inst.add(inst_key)
        name = friendly or f"Camera {pos}"
        filtered.append((name, dev_path))

    return filtered


def _enumerate_linux_v4l2_cameras() -> List[CameraDeviceInfo]:
    """Enumerate Linux V4L2 video capture devices, filtering out metadata-only nodes."""
    try:
        import fcntl
    except ImportError:
        return []

    dev_dir = Path("/dev")
    nodes: List[Tuple[int, Path]] = []
    for path in dev_dir.glob("video*"):
        m = re.fullmatch(r"video(\d+)", path.name)
        if m:
            nodes.append((int(m.group(1)), path))
    nodes.sort(key=lambda pair: pair[0])

    devices: List[CameraDeviceInfo] = []
    for dev_idx, path in nodes:
        fd: Optional[int] = None
        try:
            fd = os.open(str(path), os.O_RDONLY | os.O_NONBLOCK)
            buf = bytearray(104)
            fcntl.ioctl(fd, _V4L2_VIDIOC_QUERYCAP, buf, True)
            _driver, card_raw, _bus, _ver, capabilities, device_caps, _res = struct.unpack(
                "<16s32s32sIII12s", buf
            )
            eff_caps = device_caps if (capabilities & _V4L2_CAP_DEVICE_CAPS) else capabilities
            if not (eff_caps & _V4L2_CAP_VIDEO_CAPTURE):
                continue
            card_name = card_raw.split(b"\x00", 1)[0].decode("utf-8", errors="ignore").strip()
            devices.append(
                CameraDeviceInfo(
                    index=dev_idx,
                    name=card_name or f"Camera {dev_idx}",
                    device_id=str(path),
                )
            )
        except OSError:
            continue
        finally:
            if fd is not None:
                try:
                    os.close(fd)
                except OSError:
                    pass
    return devices


def enumerate_cameras() -> List[CameraDeviceInfo]:
    """Enumerate openable RGB cameras without Qt/PySide6."""
    if sys.platform == "win32":
        try:
            win_candidates = _enumerate_windows_setupapi_cameras()
        except Exception:
            win_candidates = []

        max_probe = max(4, len(win_candidates) + 1)
        openable_indices = _probe_opencv_camera_indices(max_indices=max_probe)

        devices: List[CameraDeviceInfo] = []
        if openable_indices is not None:
            for pos, cv_idx in enumerate(openable_indices):
                if pos < len(win_candidates):
                    name, dev_id = win_candidates[pos]
                else:
                    name, dev_id = f"Camera {cv_idx}", ""
                devices.append(CameraDeviceInfo(index=cv_idx, name=name, device_id=dev_id))
        elif win_candidates:
            for i, (name, dev_id) in enumerate(win_candidates):
                devices.append(CameraDeviceInfo(index=i, name=name, device_id=dev_id))
        return devices

    if sys.platform.startswith("linux"):
        v4l2_devices = _enumerate_linux_v4l2_cameras()
        if v4l2_devices:
            return v4l2_devices

    openable = _probe_opencv_camera_indices(max_indices=4) or []
    return [CameraDeviceInfo(index=idx, name=f"Camera {idx}", device_id="") for idx in openable]


# ---------------------------------------------------------------------------
# Handedness, chirality XOR, and rphand SDK adapters
# ---------------------------------------------------------------------------
def _normalize_side(direction: str) -> str:
    return "Left" if str(direction).strip().lower() == "left" else "Right"


def _invert_side(side: str) -> str:
    return "Right" if side == "Left" else "Left"


def _extract_physical_handedness(mp_handedness_entry: Sequence[Any], mirror: bool) -> Tuple[str, float]:
    """Resolve user's physical hand side from MediaPipe Tasks ``HandLandmarker`` handedness output.

    MediaPipe Tasks ``HandLandmarker`` classifies the subject's geometric hand directly in the
    input image without selfie-flipping:
      - When ``mirror=False`` (unmirrored raw camera frame), MediaPipe's reported ``"Right"``
        matches the user's real physical Right hand.
      - When ``mirror=True`` (``cv2.flip(frame, 1)`` horizontally reflects the image before
        inference), a physical Right hand appears geometrically Left in the flipped frame, so
        MediaPipe outputs ``"Left"``; inverting ``raw_label`` recovers the user's true physical hand.
    """
    raw_label = "Right"
    score = 1.0
    if mp_handedness_entry:
        top = mp_handedness_entry[0]
        raw_name = getattr(top, "category_name", None) or getattr(top, "display_name", None) or "Right"
        raw_label = _normalize_side(str(raw_name))
        score = float(getattr(top, "score", 1.0) or 1.0)
    physical = _invert_side(raw_label) if mirror else raw_label
    return physical, score


def _should_mirror_landmarks(frame_mirrored: bool, physical_side: str, target_side: str) -> bool:
    """Return True iff 3D landmarks need one X-reflection to match ``target_side`` robot chirality.

    - ``frame_mirrored=True`` (``cv2.flip(frame, 1)`` before MediaPipe) already reflects the 3D
      landmark chirality once (physical Right looks geometrically Left, and vice versa).
    - Cross-hand fallback (``physical_side != target_side``) requires one net reflection so the
      sole visible hand drives the opposite-side robot hand naturally.
    - Combining both via XOR guarantees even reflections for matching chirality and odd for
      opposite chirality.
    """
    return bool(frame_mirrored) ^ (_normalize_side(physical_side) != _normalize_side(target_side))


def _landmarks_to_array(landmarks: Sequence[Any]) -> np.ndarray:
    """Convert MediaPipe 21-point landmark list to a (21, 3) float64 numpy array."""
    pts = np.empty((len(landmarks), 3), dtype=np.float64)
    for i, lm in enumerate(landmarks):
        pts[i, 0] = float(lm.x)
        pts[i, 1] = float(lm.y)
        pts[i, 2] = float(lm.z)
    return pts


def _find_repo_python_dir() -> Optional[Path]:
    """Locate monorepo ``python/`` or legacy ``repository/roboparty_dexhand/python`` relative to this script."""
    here = Path(__file__).resolve()
    for parent in here.parents:
        for cand in (
            parent / "python",
            parent / "repository" / "roboparty_dexhand" / "python",
        ):
            if (cand / "rphand").is_dir():
                return cand
    return None


def _import_retarget_symbols() -> Tuple[Any, Any, Any, Any]:
    """Lazily import HandDirection, HandObservation, RetargetConfig, VisionRetargeter from ``rphand``."""
    try:
        from rphand import HandDirection, HandObservation, RetargetConfig, VisionRetargeter

        return HandDirection, HandObservation, RetargetConfig, VisionRetargeter
    except ImportError:
        pass

    repo_py = _find_repo_python_dir()
    if repo_py is not None:
        repo_str = str(repo_py)
        if repo_str not in sys.path:
            sys.path.insert(0, repo_str)

        existing_pkg = sys.modules.get("rphand")
        repo_pkg_dir = str(repo_py / "rphand")
        if existing_pkg is not None and hasattr(existing_pkg, "__path__"):
            if repo_pkg_dir not in existing_pkg.__path__:
                existing_pkg.__path__.insert(0, repo_pkg_dir)

    try:
        from rphand import HandDirection, HandObservation, RetargetConfig, VisionRetargeter

        return HandDirection, HandObservation, RetargetConfig, VisionRetargeter
    except ImportError:
        pass

    # Fallback: bundled pure-Python kinematics/retarget shipped beside vision_sidecar.py
    bundled_pkg_parent = Path(__file__).resolve().parent
    if (bundled_pkg_parent / "rphand_vision" / "retarget.py").is_file():
        parent_str = str(bundled_pkg_parent)
        if parent_str not in sys.path:
            sys.path.insert(0, parent_str)
        try:
            from rphand_vision.kinematics import HandDirection
            from rphand_vision.retarget import HandObservation, RetargetConfig, VisionRetargeter

            return HandDirection, HandObservation, RetargetConfig, VisionRetargeter
        except ImportError:
            pass

    rphand_mod = importlib.import_module("rphand")
    hand_direction = getattr(rphand_mod, "HandDirection")
    for submod_name in ("rphand.retarget", "rphand.vision_retarget"):
        try:
            submod = importlib.import_module(submod_name)
        except ImportError:
            continue
        if all(hasattr(submod, attr) for attr in ("HandObservation", "RetargetConfig", "VisionRetargeter")):
            return (
                hand_direction,
                getattr(submod, "HandObservation"),
                getattr(submod, "RetargetConfig"),
                getattr(submod, "VisionRetargeter"),
            )

    raise ImportError(
        "Failed to import HandObservation, RetargetConfig, VisionRetargeter from `rphand` "
        "(checked installed package and repository/roboparty_dexhand/python)."
    )


def _accepted_param_names(callable_obj: Any) -> Optional[set[str]]:
    """Return accepted keyword parameter names, or None if **kwargs is accepted."""
    try:
        sig = inspect.signature(callable_obj)
    except (TypeError, ValueError):
        return None
    names: set[str] = set()
    for param in sig.parameters.values():
        if param.kind == inspect.Parameter.VAR_KEYWORD:
            return None
        if param.kind in (
            inspect.Parameter.POSITIONAL_OR_KEYWORD,
            inspect.Parameter.KEYWORD_ONLY,
        ):
            names.add(param.name)
    return names


def _build_retarget_config(config_cls: Any, preset: str) -> Any:
    preset_key = preset if preset in TELEOP_SMOOTHING_PRESETS else "balanced"
    raw_kwargs = dict(TELEOP_SMOOTHING_PRESETS[preset_key])
    accepted = _accepted_param_names(config_cls)
    if accepted is not None:
        raw_kwargs = {k: v for k, v in raw_kwargs.items() if k in accepted}
    return config_cls(**raw_kwargs)


def _build_retargeter(retargeter_cls: Any, direction_enum: Any, config_obj: Any) -> Any:
    accepted = _accepted_param_names(retargeter_cls)
    if accepted is None:
        return retargeter_cls(config=config_obj)
    kwargs: Dict[str, Any] = {}
    if "config" in accepted:
        kwargs["config"] = config_obj
    for dir_key in ("direction", "hand_direction", "target_direction"):
        if dir_key in accepted:
            kwargs[dir_key] = direction_enum
            break
    return retargeter_cls(**kwargs)


def _build_hand_observation(
    obs_cls: Any,
    *,
    landmarks: np.ndarray,
    direction_enum: Any,
    direction_str: str,
    timestamp_s: float,
    confidence: float,
    coordinate_space: str,
    mirrored: bool,
) -> Any:
    field_map: Dict[str, Any] = {}
    if dataclasses.is_dataclass(obs_cls):
        field_names = {f.name for f in dataclasses.fields(obs_cls)}
        field_types = {f.name: str(f.type) for f in dataclasses.fields(obs_cls)}
    else:
        accepted = _accepted_param_names(obs_cls)
        field_names = (
            accepted
            if accepted is not None
            else {
                "landmarks",
                "handedness",
                "timestamp_s",
                "confidence",
                "coordinate_space",
                "mirrored",
            }
        )
        field_types = {}

    for lm_key in ("landmarks", "landmarks_3d", "points"):
        if lm_key in field_names:
            field_map[lm_key] = landmarks
            break

    for dir_key in ("direction", "handedness", "hand_direction", "side"):
        if dir_key in field_names:
            ann = field_types.get(dir_key, "")
            if "str" in ann and "HandDirection" not in ann:
                field_map[dir_key] = direction_str
            else:
                field_map[dir_key] = direction_enum
            break

    for ts_key in ("timestamp_s", "timestamp"):
        if ts_key in field_names:
            field_map[ts_key] = timestamp_s
            break

    for conf_key in ("confidence", "score"):
        if conf_key in field_names:
            field_map[conf_key] = confidence
            break

    if "coordinate_space" in field_names:
        field_map["coordinate_space"] = coordinate_space
    if "mirrored" in field_names:
        field_map["mirrored"] = mirrored

    return obs_cls(**field_map)


def _invoke_retargeter(retargeter: Any, obs: Any) -> Any:
    for method_name in ("retarget_hand", "retarget", "update", "step", "process"):
        fn = getattr(retargeter, method_name, None)
        if callable(fn):
            return fn(obs)
    batch_fn = getattr(retargeter, "retarget_hands", None)
    if callable(batch_fn):
        res_list = batch_fn([obs])
        if res_list:
            return res_list[0]
    if callable(retargeter):
        return retargeter(obs)
    raise TypeError(f"Unsupported VisionRetargeter interface: {type(retargeter)!r}")


# ---------------------------------------------------------------------------
# 21-point Skeleton + Pinch Highlight + HUD Overlay (RGB in-place)
# ---------------------------------------------------------------------------
def draw_hand_overlay(
    rgb_frame: np.ndarray,
    landmarks_2d: Optional[Sequence[Any]],
    handedness_str: str = "",
    pinch_finger: Optional[str] = None,
    fps: float = 0.0,
    *,
    target_direction: str = "",
    pinch_strength: float = 0.0,
    num_hands_seen: int = 0,
    secondary_hands: Sequence[Sequence[Any]] = (),
    detected: bool = True,
) -> np.ndarray:
    """Draw 21-point hand skeleton, pinch vector highlight, and crisp HUD onto an RGB image in-place."""
    import cv2

    h, w = rgb_frame.shape[:2]

    def _to_px(lm_list: Sequence[Any]) -> List[Tuple[int, int]]:
        pts: List[Tuple[int, int]] = []
        for lm in lm_list:
            px = int(round(max(0.0, min(1.0, float(lm.x))) * (w - 1)))
            py = int(round(max(0.0, min(1.0, float(lm.y))) * (h - 1)))
            pts.append((px, py))
        return pts

    # Draw secondary untracked hands in muted slate so operator sees detection clearly
    for sec_lms in secondary_hands:
        if len(sec_lms) < 21:
            continue
        sec_pts = _to_px(sec_lms)
        for a, b in _PALM_CONNECTIONS + _FINGER_CONNECTIONS:
            cv2.line(rgb_frame, sec_pts[a], sec_pts[b], (148, 163, 184), 1, cv2.LINE_AA)
        for pt in sec_pts:
            cv2.circle(rgb_frame, pt, 2, (203, 213, 225), -1, cv2.LINE_AA)

    # Draw primary tracked hand skeleton (cyan fingers + emerald palm)
    if landmarks_2d is not None and len(landmarks_2d) >= 21:
        pts = _to_px(landmarks_2d)
        for a, b in _PALM_CONNECTIONS:
            cv2.line(rgb_frame, pts[a], pts[b], (16, 185, 129), 2, cv2.LINE_AA)
        for a, b in _FINGER_CONNECTIONS:
            cv2.line(rgb_frame, pts[a], pts[b], (34, 211, 238), 2, cv2.LINE_AA)

        # Highlight active pinch vector in orange between thumb tip (4) and target fingertip
        pinch_tip_idx: Optional[int] = None
        if pinch_finger:
            pinch_tip_idx = _PINCH_FINGER_TO_TIP.get(str(pinch_finger).strip().lower())
            if pinch_tip_idx is not None:
                cv2.line(rgb_frame, pts[4], pts[pinch_tip_idx], (249, 115, 22), 3, cv2.LINE_AA)

        for idx, pt in enumerate(pts):
            is_tip = idx in _FINGERTIP_INDICES
            is_pinch_pt = pinch_tip_idx is not None and idx in (4, pinch_tip_idx)
            radius = 6 if is_pinch_pt else (4 if is_tip else 3)
            fill = (249, 115, 22) if is_pinch_pt else ((16, 185, 129) if is_tip else (240, 253, 250))
            cv2.circle(rgb_frame, pt, radius + 1, (15, 23, 42), -1, cv2.LINE_AA)
            cv2.circle(rgb_frame, pt, radius, fill, -1, cv2.LINE_AA)

    # Top-left semi-transparent HUD banner (ASCII only for clean OpenCV font rendering)
    hud_lines: List[Tuple[str, Tuple[int, int, int]]] = []
    if detected and handedness_str:
        if target_direction and handedness_str != target_direction:
            hand_txt = f"{handedness_str} -> {target_direction}"
        elif target_direction:
            hand_txt = f"{handedness_str} (Target: {target_direction})"
        else:
            hand_txt = handedness_str
        hud_lines.append((f"FPS: {fps:4.1f}  |  Hand: {hand_txt}", (241, 245, 249)))
    else:
        hud_lines.append((f"FPS: {fps:4.1f}  |  No hand (Hold)", (251, 191, 36)))

    if detected and pinch_finger:
        pct = int(round(max(0.0, min(1.0, pinch_strength)) * 100.0))
        hud_lines.append((f"PINCH: {str(pinch_finger).upper()} ({pct}%)", (251, 146, 60)))

    if num_hands_seen >= 2:
        t_lbl = target_direction or "Primary"
        hud_lines.append((f"2 hands seen (v1 tracks 1: {t_lbl})", (250, 204, 21)))

    font = cv2.FONT_HERSHEY_SIMPLEX
    font_scale = 0.50
    thickness = 1
    line_h = 20
    pad_x = 10
    pad_y = 8

    max_w = 0
    for text, _color in hud_lines:
        (tw, _th), _ = cv2.getTextSize(text, font, font_scale, thickness)
        max_w = max(max_w, tw)

    box_x1, box_y1 = 10, 10
    box_x2 = min(w - 10, box_x1 + max_w + pad_x * 2)
    box_y2 = min(h - 10, box_y1 + len(hud_lines) * line_h + pad_y * 2 - 4)
    if box_x2 > box_x1 and box_y2 > box_y1:
        roi = rgb_frame[box_y1:box_y2, box_x1:box_x2]
        bg = np.full_like(roi, (15, 23, 42))
        cv2.addWeighted(bg, 0.72, roi, 0.28, 0.0, dst=roi)
        cv2.rectangle(rgb_frame, (box_x1, box_y1), (box_x2, box_y2), (51, 65, 85), 1, cv2.LINE_AA)

        for idx, (text, color) in enumerate(hud_lines):
            ty = box_y1 + pad_y + 12 + idx * line_h
            cv2.putText(
                rgb_frame,
                text,
                (box_x1 + pad_x, ty),
                font,
                font_scale,
                color,
                thickness,
                cv2.LINE_AA,
            )

    return rgb_frame


# ---------------------------------------------------------------------------
# Background Vision Tracking Thread (Zero Qt)
# ---------------------------------------------------------------------------
class VisionTrackingWorker(threading.Thread):
    """Pure-Python threading worker for camera capture, MediaPipe tracking, retargeting & JPEG streaming."""

    def __init__(
        self,
        *,
        camera_index: int = 0,
        target_direction: str = "Right",
        mirror: bool = True,
        smoothing_preset: str = "balanced",
        model_path: Optional[Path] = None,
        on_json: Callable[[Dict[str, Any]], bool],
        on_jpeg: Callable[[bytes], bool],
    ) -> None:
        super().__init__(name=f"VisionTracker-cam{camera_index}", daemon=True)
        self._camera_index = int(camera_index)
        self._model_path = Path(model_path) if model_path is not None else default_hand_landmarker_model_path()
        self._on_json = on_json
        self._on_jpeg = on_jpeg

        self._lock = threading.Lock()
        self._target_direction: str = _normalize_side(target_direction)
        self._mirror: bool = bool(mirror)
        self._smoothing_preset: str = (
            smoothing_preset if smoothing_preset in TELEOP_SMOOTHING_PRESETS else "balanced"
        )
        self._retarget_dirty: bool = False
        self._stop_event = threading.Event()

    def update_settings(
        self,
        *,
        target_direction: Optional[str] = None,
        mirror: Optional[bool] = None,
        preset: Optional[str] = None,
    ) -> None:
        with self._lock:
            if target_direction is not None:
                normalized = _normalize_side(target_direction)
                if self._target_direction != normalized:
                    self._target_direction = normalized
                    self._retarget_dirty = True
            if mirror is not None:
                self._mirror = bool(mirror)
            if preset is not None:
                key = preset if preset in TELEOP_SMOOTHING_PRESETS else "balanced"
                if self._smoothing_preset != key:
                    self._smoothing_preset = key
                    self._retarget_dirty = True

    def request_stop(self) -> None:
        self._stop_event.set()

    def stop_tracking(self, timeout_s: float = 2.5) -> bool:
        self._stop_event.set()
        if self.is_alive() and threading.current_thread() is not self:
            self.join(timeout=timeout_s)
        return not self.is_alive()

    def _snapshot_settings(self) -> Tuple[str, bool, str, bool]:
        with self._lock:
            dirty = self._retarget_dirty
            self._retarget_dirty = False
            return self._target_direction, self._mirror, self._smoothing_preset, dirty

    def _emit_error(self, message: str) -> None:
        self._on_json({"type": "error", "message": str(message)})

    def _open_camera(self, cv2_mod: Any) -> Any:
        if sys.platform == "win32":
            cap = cv2_mod.VideoCapture(self._camera_index, cv2_mod.CAP_DSHOW)
            if not cap.isOpened():
                cap.release()
                cap = cv2_mod.VideoCapture(self._camera_index)
        else:
            cap = cv2_mod.VideoCapture(self._camera_index)

        if cap.isOpened():
            cap.set(cv2_mod.CAP_PROP_FRAME_WIDTH, 640)
            cap.set(cv2_mod.CAP_PROP_FRAME_HEIGHT, 480)
            cap.set(cv2_mod.CAP_PROP_FPS, 30)
            cap.set(cv2_mod.CAP_PROP_BUFFERSIZE, 1)
        return cap

    def run(self) -> None:  # noqa: C901
        if self._stop_event.is_set():
            return

        cap = None
        cam_lock: Optional[threading.Lock] = None
        cam_lock_acquired = False
        camera_marked_active = False

        try:
            _ensure_slim_mediapipe_stubs()
            global np
            if np is None:
                import numpy as _np
                np = _np
            import cv2
            import mediapipe as mp
        except Exception as exc:
            self._emit_error(f"Vision backend import failed: {exc}")
            return

        try:
            HandDirection, HandObservation, RetargetConfig, VisionRetargeter = _import_retarget_symbols()
        except Exception as exc:
            self._emit_error(f"Failed to load rphand retargeter: {exc}")
            return

        if not self._model_path.is_file():
            self._emit_error(f"Hand landmarker model not found: {self._model_path}")
            return

        try:
            # Serialize DirectShow open/release per camera index so rapid stop->start never collides.
            cam_lock = _get_camera_lock(self._camera_index)
            while not cam_lock.acquire(timeout=0.05):
                if self._stop_event.is_set():
                    return
            cam_lock_acquired = True

            if self._stop_event.is_set():
                return

            # Open camera BEFORE creating/fetching HandLandmarker so unopenable cameras fail fast.
            cap = self._open_camera(cv2)
            if cap is None or not cap.isOpened():
                self._emit_error(f"Unable to open camera index {self._camera_index}.")
                return

            with _CAMERA_LOCKS_GUARD:
                _ACTIVE_CAMERA_INDICES.add(self._camera_index)
            camera_marked_active = True

            if self._stop_event.is_set():
                return

            landmarker = _get_cached_hand_landmarker(self._model_path)

            if self._stop_event.is_set():
                return

            target_dir_str, mirror, preset, _ = self._snapshot_settings()
            target_dir_enum = HandDirection.Left if target_dir_str == "Left" else HandDirection.Right
            retarget_cfg = _build_retarget_config(RetargetConfig, preset)
            retargeter = _build_retargeter(VisionRetargeter, target_dir_enum, retarget_cfg)

            prev_target_dir = target_dir_str
            ema_fps = 0.0
            prev_frame_t = time.monotonic()
            last_hand_seen_t: Optional[float] = None
            last_positions: Tuple[int, ...] = (0, 0, 0, 0, 0, 0)
            hand_was_lost = False
            consecutive_read_failures = 0
            jpeg_params = [int(cv2.IMWRITE_JPEG_QUALITY), JPEG_QUALITY]

            while not self._stop_event.is_set():
                target_dir_str, mirror, preset, dirty = self._snapshot_settings()
                if dirty:
                    target_dir_enum = HandDirection.Left if target_dir_str == "Left" else HandDirection.Right
                    retarget_cfg = _build_retarget_config(RetargetConfig, preset)
                    update_cfg_fn = getattr(retargeter, "update_config", None)
                    if target_dir_str == prev_target_dir and callable(update_cfg_fn):
                        update_cfg_fn(retarget_cfg)
                    else:
                        retargeter = _build_retargeter(VisionRetargeter, target_dir_enum, retarget_cfg)
                        prev_target_dir = target_dir_str

                ok, bgr_frame = cap.read()
                if not ok or bgr_frame is None:
                    consecutive_read_failures += 1
                    if consecutive_read_failures >= 60:
                        self._emit_error(f"Camera {self._camera_index} stopped delivering frames.")
                        break
                    time.sleep(0.015)
                    continue

                rgb_frame = _normalize_frame_to_rgb_uint8(bgr_frame, cv2)
                if rgb_frame is None:
                    consecutive_read_failures += 1
                    if consecutive_read_failures >= 60:
                        self._emit_error(f"Camera {self._camera_index} delivered unsupported frame format.")
                        break
                    time.sleep(0.015)
                    continue
                consecutive_read_failures = 0

                if mirror:
                    rgb_frame = cv2.flip(rgb_frame, 1)

                now = time.monotonic()
                dt = max(1e-4, now - prev_frame_t)
                prev_frame_t = now
                inst_fps = 1.0 / dt
                ema_fps = inst_fps if ema_fps <= 0.0 else (0.85 * ema_fps + 0.15 * inst_fps)

                mp_image = mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb_frame)
                with _LANDMARKER_USE_LOCK:
                    ts_ms = _next_landmarker_timestamp_ms(now)
                    mp_result = landmarker.detect_for_video(mp_image, ts_ms)

                all_landmarks_2d = mp_result.hand_landmarks or []
                all_world_lms = mp_result.hand_world_landmarks or []
                all_handedness = mp_result.handedness or []
                num_hands = len(all_landmarks_2d)

                selected_idx: Optional[int] = None
                selected_physical_label = ""
                selected_conf = 1.0

                if num_hands == 1:
                    # Single-hand ergonomic fallback: track the sole visible hand onto target robot hand
                    selected_idx = 0
                    hd_entry = all_handedness[0] if all_handedness else ()
                    selected_physical_label, selected_conf = _extract_physical_handedness(hd_entry, mirror)
                elif num_hands >= 2:
                    # Prefer the hand whose physical side matches the active robot hand
                    candidates: List[Tuple[int, str, float]] = []
                    for i in range(num_hands):
                        hd_entry = all_handedness[i] if i < len(all_handedness) else ()
                        phys, conf = _extract_physical_handedness(hd_entry, mirror)
                        candidates.append((i, phys, conf))
                    matched = [c for c in candidates if c[1] == target_dir_str]
                    chosen = (
                        max(matched, key=lambda c: c[2]) if matched else max(candidates, key=lambda c: c[2])
                    )
                    selected_idx, selected_physical_label, selected_conf = chosen

                if selected_idx is not None:
                    last_hand_seen_t = now
                    hand_was_lost = False

                    use_world = selected_idx < len(all_world_lms) and len(all_world_lms[selected_idx]) >= 21
                    raw_lms = all_world_lms[selected_idx] if use_world else all_landmarks_2d[selected_idx]
                    pts = _landmarks_to_array(raw_lms)
                    coord_space = "world" if use_world else "image"

                    need_mirror = _should_mirror_landmarks(mirror, selected_physical_label, target_dir_str)
                    obs = _build_hand_observation(
                        HandObservation,
                        landmarks=pts,
                        direction_enum=target_dir_enum,
                        direction_str=target_dir_str,
                        timestamp_s=now,
                        confidence=max(0.5, float(selected_conf)),
                        coordinate_space=coord_space,
                        mirrored=need_mirror,
                    )
                    retarget_res = _invoke_retargeter(retargeter, obs)
                    res_valid = bool(getattr(retarget_res, "valid", True))

                    if res_valid:
                        res_positions = tuple(int(v) for v in getattr(retarget_res, "positions", last_positions))
                        if len(res_positions) == 6:
                            last_positions = res_positions

                    raw_pinch = getattr(retarget_res, "pinch_finger", None) if res_valid else None
                    pinch_finger: Optional[str] = (
                        None
                        if raw_pinch is None
                        else (raw_pinch.value if hasattr(raw_pinch, "value") else str(raw_pinch))
                    )
                    if pinch_finger == "":
                        pinch_finger = None
                    pinch_strength = (
                        float(getattr(retarget_res, "pinch_strength", 0.0) or 0.0) if res_valid else 0.0
                    )

                    secondary = [all_landmarks_2d[i] for i in range(num_hands) if i != selected_idx]
                    draw_hand_overlay(
                        rgb_frame,
                        all_landmarks_2d[selected_idx],
                        selected_physical_label,
                        pinch_finger,
                        ema_fps,
                        target_direction=target_dir_str,
                        pinch_strength=pinch_strength,
                        num_hands_seen=num_hands,
                        secondary_hands=secondary,
                        detected=True,
                    )

                    if res_valid:
                        self._on_json(
                            {
                                "type": "retarget",
                                "valid": True,
                                "positions": list(last_positions),
                                "pinch_finger": pinch_finger,
                                "pinch_strength": round(pinch_strength, 4),
                                "handedness": selected_physical_label,
                                "fps": round(float(ema_fps), 2),
                                "detected": True,
                                "num_hands_seen": num_hands,
                            }
                        )
                    self._on_json(
                        {
                            "type": "telemetry",
                            "fps": round(float(ema_fps), 2),
                            "detected": True,
                            "handedness": selected_physical_label,
                            "pinch_finger": pinch_finger,
                            "pinch_strength": round(pinch_strength, 4),
                            "positions": list(last_positions),
                            "status": "tracking",
                            "num_hands_seen": num_hands,
                        }
                    )
                else:
                    # Hand absent: NEVER emit `retarget` so the robot holds current pose safely.
                    elapsed_lost = (
                        (now - last_hand_seen_t)
                        if last_hand_seen_t is not None
                        else (_HAND_LOST_HOLD_S + 1.0)
                    )
                    is_lost = elapsed_lost > _HAND_LOST_HOLD_S

                    if is_lost and not hand_was_lost:
                        hand_was_lost = True
                        reset_fn = getattr(retargeter, "reset", None)
                        if callable(reset_fn):
                            try:
                                reset_fn()
                            except Exception:
                                pass

                    draw_hand_overlay(
                        rgb_frame,
                        None,
                        "",
                        None,
                        ema_fps,
                        target_direction=target_dir_str,
                        pinch_strength=0.0,
                        num_hands_seen=0,
                        detected=False,
                    )

                    if is_lost:
                        self._on_json(
                            {
                                "type": "telemetry",
                                "fps": round(float(ema_fps), 2),
                                "detected": False,
                                "handedness": "",
                                "pinch_finger": None,
                                "pinch_strength": 0.0,
                                "positions": list(last_positions),
                                "status": "no_hand",
                                "num_hands_seen": 0,
                            }
                        )

                if self._stop_event.is_set():
                    break

                # Convert RGB overlay image back to BGR for standard OpenCV JPEG encoding
                bgr_out = cv2.cvtColor(rgb_frame, cv2.COLOR_RGB2BGR)
                ok_jpg, encoded = cv2.imencode(".jpg", bgr_out, jpeg_params)
                if ok_jpg:
                    if not self._on_jpeg(encoded.tobytes()):
                        # Client socket closed; exit capture loop cleanly.
                        break

        except Exception as exc:
            self._emit_error(f"Vision teleop worker error: {exc}")
        finally:
            if cap is not None:
                try:
                    cap.release()
                except Exception:
                    pass
            if camera_marked_active:
                with _CAMERA_LOCKS_GUARD:
                    _ACTIVE_CAMERA_INDICES.discard(self._camera_index)
            if cam_lock is not None and cam_lock_acquired:
                try:
                    cam_lock.release()
                except Exception:
                    pass


# ---------------------------------------------------------------------------
# Localhost TCP Server & Anti-Orphan Watchdog
# ---------------------------------------------------------------------------
class VisionSidecarServer:
    """Single-client localhost TCP server with 5-byte binary framing outbound & JSONL inbound."""

    def __init__(self, *, port: int = 0, model_path: Optional[Path] = None) -> None:
        self._requested_port = int(port)
        self._model_path = Path(model_path) if model_path is not None else default_hand_landmarker_model_path()

        self._server_sock: Optional[socket.socket] = None
        self._client_sock: Optional[socket.socket] = None
        self._send_lock = threading.Lock()
        self._worker_lock = threading.Lock()
        self._worker: Optional[VisionTrackingWorker] = None
        self._shutdown_event = threading.Event()

    def bind(self) -> int:
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        if sys.platform != "win32":
            srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind(("127.0.0.1", self._requested_port))
        srv.listen(2)
        srv.settimeout(0.5)
        self._server_sock = srv
        return int(srv.getsockname()[1])

    def send_frame(self, msg_type: int, payload: bytes) -> bool:
        header = struct.pack(">BI", msg_type, len(payload))
        with self._send_lock:
            sock = self._client_sock
            if sock is None:
                return False
            try:
                sock.sendall(header + payload)
                return True
            except OSError:
                return False

    def send_json(self, obj: Dict[str, Any]) -> bool:
        raw = json.dumps(obj, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        return self.send_frame(MSG_TYPE_JSON, raw)

    def send_jpeg(self, jpeg_bytes: bytes) -> bool:
        return self.send_frame(MSG_TYPE_JPEG, jpeg_bytes)

    def stop_worker(self, timeout_s: float = 2.5) -> None:
        with self._worker_lock:
            worker = self._worker
            self._worker = None
        if worker is not None:
            worker.stop_tracking(timeout_s=timeout_s)

    def emergency_exit(self, code: int = 0) -> None:
        """Release camera cleanly and terminate immediately via os._exit() (avoids 42s MediaPipe hang)."""
        self._shutdown_event.set()
        try:
            self.stop_worker(timeout_s=0.5)
        except Exception:
            pass
        with self._send_lock:
            if self._client_sock is not None:
                try:
                    self._client_sock.close()
                except OSError:
                    pass
                self._client_sock = None
        if self._server_sock is not None:
            try:
                self._server_sock.close()
            except OSError:
                pass
            self._server_sock = None
        try:
            sys.stdout.flush()
            sys.stderr.flush()
        except Exception:
            pass
        os._exit(code)

    def _handle_command(self, msg: Dict[str, Any]) -> bool:
        """Process one JSON command. Returns False if server should shut down."""
        cmd = str(msg.get("cmd", "")).strip().lower()

        if cmd == "ping":
            self.send_json({"type": "pong"})
            return True

        if cmd == "enumerate_cameras":
            cams = enumerate_cameras()
            self.send_json(
                {
                    "type": "cameras",
                    "cameras": [
                        {"index": c.index, "name": c.name, "device_id": c.device_id}
                        for c in cams
                    ],
                }
            )
            return True

        if cmd == "start":
            camera_index = int(msg.get("camera_index", 0))
            target_direction = str(msg.get("target_direction", "Right"))
            mirror = bool(msg.get("mirror", True))
            preset = str(msg.get("preset", msg.get("smoothing_preset", "balanced")))
            override_model = msg.get("model")
            model_path = Path(override_model) if override_model else self._model_path

            self.stop_worker(timeout_s=2.5)
            worker = VisionTrackingWorker(
                camera_index=camera_index,
                target_direction=target_direction,
                mirror=mirror,
                smoothing_preset=preset,
                model_path=model_path,
                on_json=self.send_json,
                on_jpeg=self.send_jpeg,
            )
            with self._worker_lock:
                self._worker = worker
            worker.start()
            self.send_json({"type": "started"})
            return True

        if cmd == "update":
            target_direction = msg.get("target_direction")
            mirror = msg.get("mirror")
            preset = msg.get("preset", msg.get("smoothing_preset"))
            with self._worker_lock:
                worker = self._worker
            if worker is not None:
                worker.update_settings(
                    target_direction=str(target_direction) if target_direction is not None else None,
                    mirror=bool(mirror) if mirror is not None else None,
                    preset=str(preset) if preset is not None else None,
                )
            return True

        if cmd == "stop":
            self.stop_worker(timeout_s=2.5)
            self.send_json({"type": "stopped"})
            return True

        if cmd == "shutdown":
            self.stop_worker(timeout_s=1.0)
            self.send_json({"type": "bye"})
            with self._send_lock:
                if self._client_sock is not None:
                    try:
                        self._client_sock.shutdown(socket.SHUT_WR)
                    except OSError:
                        pass
            self.emergency_exit(0)
            return False

        self.send_json({"type": "error", "message": f"Unknown command: {cmd!r}"})
        return True

    def _serve_client(self, conn: socket.socket) -> None:
        try:
            conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError:
            pass
        conn.settimeout(0.5)

        with self._send_lock:
            self._client_sock = conn

        buf = bytearray()
        try:
            while not self._shutdown_event.is_set():
                try:
                    chunk = conn.recv(4096)
                except socket.timeout:
                    continue
                except OSError:
                    break

                if not chunk:
                    break
                buf.extend(chunk)

                while True:
                    nl = buf.find(b"\n")
                    if nl < 0:
                        break
                    line_bytes = bytes(buf[:nl]).strip()
                    del buf[: nl + 1]
                    if not line_bytes:
                        continue
                    try:
                        payload = json.loads(line_bytes.decode("utf-8"))
                    except Exception as exc:
                        self.send_json({"type": "error", "message": f"Invalid JSON: {exc}"})
                        continue
                    if not isinstance(payload, dict):
                        self.send_json({"type": "error", "message": "Command must be a JSON object."})
                        continue
                    if not self._handle_command(payload):
                        return
        finally:
            self.stop_worker(timeout_s=1.5)
            with self._send_lock:
                if self._client_sock is conn:
                    self._client_sock = None
            try:
                conn.close()
            except OSError:
                pass

    def serve_forever(self) -> None:
        if self._server_sock is None:
            raise RuntimeError("Server socket is not bound.")
        while not self._shutdown_event.is_set():
            try:
                conn, _addr = self._server_sock.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            self._serve_client(conn)


def _enable_linux_pdeathsig() -> None:
    """Ask the Linux kernel to send SIGKILL to this sidecar if its parent process dies."""
    if not sys.platform.startswith("linux"):
        return
    try:
        libc = ctypes.CDLL("libc.so.6", use_errno=True)
        PR_SET_PDEATHSIG = 1
        libc.prctl(PR_SET_PDEATHSIG, signal.SIGKILL)
    except Exception:
        pass


def _start_parent_pid_watchdog(parent_pid: int, on_parent_dead: Callable[[], None]) -> None:
    """Monitor ``parent_pid`` every 1.0s and call ``on_parent_dead()`` if the parent exits."""
    if parent_pid <= 0:
        return

    def _watch_windows() -> None:
        from ctypes import wintypes

        SYNCHRONIZE = 0x00100000
        WAIT_OBJECT_0 = 0x00000000
        ERROR_INVALID_PARAMETER = 87

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
        kernel32.OpenProcess.restype = wintypes.HANDLE
        kernel32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
        kernel32.WaitForSingleObject.restype = wintypes.DWORD
        kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
        kernel32.CloseHandle.restype = wintypes.BOOL

        handle = kernel32.OpenProcess(SYNCHRONIZE, False, int(parent_pid))
        if not handle:
            err = ctypes.get_last_error()
            if err == ERROR_INVALID_PARAMETER:
                on_parent_dead()
                return
            # Fallback polling if handle couldn't be opened transiently
            while True:
                time.sleep(1.0)
                h = kernel32.OpenProcess(SYNCHRONIZE, False, int(parent_pid))
                if not h:
                    if ctypes.get_last_error() == ERROR_INVALID_PARAMETER:
                        on_parent_dead()
                        return
                else:
                    res = kernel32.WaitForSingleObject(h, 0)
                    kernel32.CloseHandle(h)
                    if res == WAIT_OBJECT_0:
                        on_parent_dead()
                        return
        try:
            while True:
                res = kernel32.WaitForSingleObject(handle, 1000)
                if res == WAIT_OBJECT_0:
                    on_parent_dead()
                    return
        finally:
            kernel32.CloseHandle(handle)

    def _watch_posix() -> None:
        while True:
            try:
                os.kill(parent_pid, 0)
            except ProcessLookupError:
                on_parent_dead()
                return
            except PermissionError:
                pass
            time.sleep(1.0)

    target = _watch_windows if sys.platform == "win32" else _watch_posix
    t = threading.Thread(target=target, name="ParentPidWatchdog", daemon=True)
    t.start()


def main(argv: Optional[Sequence[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Zero-Qt Vision Teleop TCP Sidecar for RP Hand Studio")
    parser.add_argument("--port", type=int, default=0, help="TCP port to bind on 127.0.0.1 (0 = ephemeral)")
    parser.add_argument("--parent-pid", type=int, default=None, help="Parent PID for anti-orphan watchdog")
    parser.add_argument("--model", type=str, default=None, help="Optional path to hand_landmarker.task")
    args = parser.parse_args(argv)

    _enable_linux_pdeathsig()

    model_path = Path(args.model) if args.model else default_hand_landmarker_model_path()
    server = VisionSidecarServer(port=args.port, model_path=model_path)
    actual_port = server.bind()

    def _on_signal(_signum: int, _frame: Any) -> None:
        server.emergency_exit(0)

    for sig_name in ("SIGINT", "SIGTERM"):
        sig = getattr(signal, sig_name, None)
        if sig is not None:
            try:
                signal.signal(sig, _on_signal)
            except Exception:
                pass

    if args.parent_pid is not None:
        _start_parent_pid_watchdog(args.parent_pid, lambda: server.emergency_exit(0))

    # Print readiness handshake as the very first line on stdout and flush immediately.
    ready_line = json.dumps({"ready": True, "port": actual_port}, separators=(",", ":"))
    sys.stdout.write(ready_line + "\n")
    sys.stdout.flush()

    server.serve_forever()
    server.emergency_exit(0)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
