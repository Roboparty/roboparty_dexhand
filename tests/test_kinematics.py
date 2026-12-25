# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 Duanle

"""Minimal offline unit tests for rphand.kinematics and rphand.retarget."""

import importlib.util
from pathlib import Path
import sys
import types
import unittest

PKG_DIR = Path(__file__).resolve().parents[1] / "python" / "rphand"


def _load_submodule(subname: str):
    if "rphand" not in sys.modules:
        pkg = types.ModuleType("rphand")
        pkg.__path__ = [str(PKG_DIR)]
        sys.modules["rphand"] = pkg
    fqn = f"rphand.{subname}"
    spec = importlib.util.spec_from_file_location(fqn, PKG_DIR / f"{subname}.py")
    mod = importlib.util.module_from_spec(spec)
    sys.modules[fqn] = mod
    spec.loader.exec_module(mod)
    return mod


kinematics = _load_submodule("kinematics")
retarget = _load_submodule("retarget")


class KinematicsUnitTests(unittest.TestCase):
    def test_fk_and_unit_roundtrip(self):
        for side in ("left", "right"):
            fk = kinematics.HandKinematics(side)
            res = fk.forward_positions([0, 0, 0, 0, 0, 0])
            self.assertEqual(len(res.fingertips), 5)
            self.assertEqual(len(res.joint_angles_rad), 11)

            pos = (2000, 3000, 4000, 5000, 6000, 7000)
            angles_deg = fk.positions_to_sdk_angles_deg(pos)
            back = fk.sdk_angles_deg_to_positions(angles_deg)
            for a, b in zip(pos, back):
                self.assertLessEqual(abs(a - b), 2)

    def test_retarget_open_hand_smoke(self):
        lm = [(0.0, 0.0, 0.0)] * 21
        lm[1] = (0.02, 0.01, 0.03)
        lm[2] = (0.04, 0.01, 0.06)
        lm[3] = (0.05, 0.01, 0.09)
        lm[4] = (0.06, 0.01, 0.12)
        for fi, x in enumerate((0.03, 0.01, -0.01, -0.03)):
            base = 5 + fi * 4
            for k in range(4):
                lm[base + k] = (x, 0.0, 0.08 + 0.03 * k)
        obs = retarget.HandObservation(handedness="right", landmarks=lm, timestamp_s=0.0)
        solver = retarget.HandIKSolver("right")
        out = solver.solve(obs)
        self.assertEqual(len(out.positions), 6)
        for p in out.positions:
            self.assertGreaterEqual(p, 0)
            self.assertLessEqual(p, 10000)


if __name__ == "__main__":
    unittest.main()
