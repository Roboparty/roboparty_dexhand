# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 IcedVodka
# Copyright (C) 2026 wentywenty
# Copyright (C) 2026 cwl
# Copyright (C) 2026 Guangxin YANG
# Copyright (C) 2026 Duanle

"""rphand synchronous SDK. Explicitly stop and disable before disconnecting."""

from importlib.metadata import PackageNotFoundError, version as _pkg_version
from pkgutil import extend_path as _extend_path

__path__ = _extend_path(__path__, __name__)

from ._core import (
    AdapterInfo,
    AngleLimits,
    Backend,
    BackendSupportStatus,
    BaudrateProfile,
    BuildInfo,
    Capabilities,
    CommandResult,
    CommandStatus,
    ConnectionOptions,
    ControlMode,
    DeviceInfo,
    DofInfo,
    ErrorCode,
    ErrorDomain,
    Hand,
    HandDirection,
    HandSample,
    HandState,
    JointSpec,
    LifecycleState,
    MotionOptions,
    ScannedNode,
    SdkError,
    SdoValue,
    StateQuality,
    StateSnapshot,
)
from .kinematics import (
    ACTIVE_JOINTS,
    FINGER_NAMES,
    FKResult,
    HandKinematics,
    JointSpec as KinematicsJointSpec,
    MIMIC_JOINTS,
    Transform3D,
)
from .retarget import (
    AlignedPalm,
    HandIKSolver,
    HandObservation,
    OneEuroFilter,
    RetargetConfig,
    RetargetResult,
    VisionRetargeter,
)

try:
    __version__ = _pkg_version("rphand")
except PackageNotFoundError:  # pragma: no cover
    __version__ = "0.8.0"

__all__ = [
    "__version__",
    "ACTIVE_JOINTS",
    "AdapterInfo",
    "AlignedPalm",
    "AngleLimits",
    "Backend",
    "BackendSupportStatus",
    "BaudrateProfile",
    "BuildInfo",
    "Capabilities",
    "CommandResult",
    "CommandStatus",
    "ConnectionOptions",
    "ControlMode",
    "DeviceInfo",
    "DofInfo",
    "ErrorCode",
    "ErrorDomain",
    "FINGER_NAMES",
    "FKResult",
    "Hand",
    "HandDirection",
    "HandIKSolver",
    "HandKinematics",
    "HandObservation",
    "HandSample",
    "HandState",
    "JointSpec",
    "KinematicsJointSpec",
    "LifecycleState",
    "MIMIC_JOINTS",
    "MotionOptions",
    "OneEuroFilter",
    "RetargetConfig",
    "RetargetResult",
    "ScannedNode",
    "SdkError",
    "SdoValue",
    "StateQuality",
    "StateSnapshot",
    "Transform3D",
    "VisionRetargeter",
]
