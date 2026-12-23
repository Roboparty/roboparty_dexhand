# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 IcedVodka
# Copyright (C) 2026 wentywenty
# Copyright (C) 2026 cwl
# Copyright (C) 2026 Guangxin YANG
# Copyright (C) 2026 Duanle

"""Bindings: unittest discovery. Examples: --examples PATH_TO_CPP_DRIVER (no SDK required)."""
import contextlib
import importlib.util
import io
import shutil
from pathlib import Path
import subprocess
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch


class BindingTests(unittest.TestCase):
    def setUp(self):
        from rphand import Hand
        self.hand = Hand()

    def tearDown(self):
        self.hand.disconnect()

    def test_offline(self):
        self.assertFalse(self.hand.is_connected())
        for name in ("enable", "disable", "stop", "home"):
            self.assertFalse(getattr(self.hand, name)())
        for args in (("", 1), ("can0", 0)):
            self.assertFalse(self.hand.connect(*args))
        self.assertFalse(self.hand.set_positions([0] * 6))
        self.assertFalse(self.hand.set_positions((0,) * 6))
        self.assertFalse(self.hand.set_position(1, 0))
        self.assertFalse(self.hand.set_speed(20000))
        self.assertFalse(self.hand.set_current_limit(400))
        self.assertFalse(self.hand.set_torque_reached_mode(True))
        self.hand.disconnect()
        self.hand.disconnect()

    def test_connection_options(self):
        from rphand import Backend, ConnectionOptions
        options = ConnectionOptions()
        self.assertEqual((options.bitrate, options.data_bitrate), (1000000, 5000000))
        self.assertEqual((options.interface, options.node_id, options.channel), ('can0', 1, 0))
        options.backend = Backend.GsUsbWinUsb
        self.assertFalse(self.hand.connect(options))  # Empty serial: no hardware access.
        self.assertFalse(self.hand.connect_ota(options))  # Empty serial: no hardware access.
        for field in ("node_id", "channel", "bitrate", "data_bitrate"):
            for value in (True, 1.0, "1"):
                with self.assertRaises(TypeError):
                    setattr(options, field, value)
            with self.assertRaises(ValueError):
                setattr(options, field, 2**31)

    def test_conversion(self):
        calls = [lambda v: self.hand.connect("can0", v),
                 lambda v: self.hand.set_position(v, 0),
                 lambda v: self.hand.set_position(1, v),
                 self.hand.set_speed, self.hand.set_current_limit,
                 lambda v: self.hand.set_positions([0, 0, v, 0, 0, 0])]
        for call in calls:
            for value in (True, False, 1.0, "1", None):
                with self.subTest(value=value), self.assertRaises(TypeError):
                    call(value)
            for value in (2**31, -(2**31) - 1, 2**100, -(2**100)):
                with self.subTest(value=value), self.assertRaises(ValueError):
                    call(value)
        for value in ([], [0] * 5, [0] * 7):
            with self.assertRaises(ValueError):
                self.hand.set_positions(value)
        for value in ("000000", range(6), None):
            with self.assertRaises(TypeError):
                self.hand.set_positions(value)
        for value in (0, 1, "true", None):
            with self.assertRaises(TypeError):
                self.hand.set_torque_reached_mode(value)
        with self.assertRaises(TypeError):
            self.hand.connect(b"can0", 1)
        self.assertFalse(self.hand.set_positions([10001] * 6))
        self.assertFalse(self.hand.set_speed(-(2**31)))
        self.assertFalse(self.hand.set_speed(2**31 - 1))

    def test_snapshot(self):
        from rphand import Hand
        state = self.hand.get_state()
        self.assertFalse(state.feedback_valid)
        for name in (
            "positions", "angles", "velocities", "currents",
            "enabled", "homed", "position_reached", "torque_reached",
            "status_raw", "fault_codes",
        ):
            self.assertIsInstance(getattr(state, name), tuple)
            self.assertEqual(len(getattr(state, name)), 6)
            with self.assertRaises(AttributeError):
                setattr(state, name, (1,) * 6)
        with self.assertRaises(AttributeError):
            state.feedback_valid = True
        self.hand.disconnect()
        del self.hand
        self.assertEqual(state.positions, (0,) * 6)
        self.hand = Hand()

    def test_extended_bindings(self):
        from rphand import HandDirection
        self.assertIsNone(self.hand.get_hand_type())
        self.assertIsNone(self.hand.get_dof())
        self.assertIsNone(self.hand.get_firmware_version())
        self.assertEqual(self.hand.get_hand_direction(), HandDirection.Unknown)
        self.assertIsNone(self.hand.get_serial_number())
        self.assertIsNone(self.hand.get_control_mode(1))
        self.assertIsNone(self.hand.get_position_velocity(1))
        self.assertIsNone(self.hand.get_max_current(1))
        self.assertIsNone(self.hand.get_safe_current_enable())
        self.assertFalse(self.hand.set_safe_current_enable(True))
        self.assertFalse(self.hand.apply_motion_params())
        self.assertFalse(self.hand.set_angle(1, 10.0))
        self.assertFalse(self.hand.set_angles([0.0] * 6))
        self.assertFalse(self.hand.save_sdo())
        self.assertFalse(self.hand.prepare_disconnect())
        sdo_r = self.hand.read_sdo(0x200E, 0x1E)
        self.assertFalse(sdo_r.ok)
        self.assertEqual(sdo_r.abort_code, 0)
        sdo_w = self.hand.write_sdo(0x2017, 1, 1, 2)
        self.assertFalse(sdo_w.ok)
        # Angle limits work deterministically offline
        expected_max = (91.0, 59.0, 72.0, 72.0, 72.0, 74.0)
        for axis, emax in enumerate(expected_max, start=1):
            lim = self.hand.get_angle_limits(axis)
            self.assertIsNotNone(lim)
            self.assertEqual(lim.min_angle, 0.0)
            self.assertAlmostEqual(lim.max_angle, emax, places=4)
        self.assertIsNone(self.hand.get_angle_limits(0))
        self.assertIsNone(self.hand.get_angle_limits(7))
        # Strict Python type guards
        with self.assertRaises(TypeError):
            self.hand.set_angle(1, True)
        with self.assertRaises(TypeError):
            self.hand.set_safe_current_enable(1)
        with self.assertRaises(ValueError):
            self.hand.read_sdo(0x10000, 0)
        with self.assertRaises(ValueError):
            self.hand.read_sdo(0x200E, 0x100)
        with self.assertRaises(TypeError):
            self.hand.write_sdo(0x2017, 1, True)

    def test_bus_and_ota_bindings(self):
        import rphand

        self.assertTrue(hasattr(rphand, "ScannedNode"))
        self.assertTrue(hasattr(rphand, "BaudrateProfile"))
        self.assertTrue(isinstance(rphand.__version__, str) and len(rphand.__version__) > 0)
        defaults = rphand.Hand.default_scan_baudrates()
        self.assertGreaterEqual(len(defaults), 5)
        self.assertEqual((defaults[0].bitrate, defaults[0].data_bitrate), (1000000, 5000000))
        self.assertEqual((defaults[1].bitrate, defaults[1].data_bitrate), (1000000, 2000000))
        bp = rphand.BaudrateProfile(500000, 2000000, 0.80, 0.75)
        self.assertEqual((bp.bitrate, bp.data_bitrate), (500000, 2000000))
        self.assertFalse(self.hand.enable(1))
        self.assertFalse(self.hand.disable(1))
        self.assertFalse(self.hand.stop(1))
        self.assertFalse(self.hand.home(1))
        self.assertFalse(self.hand.enable(7))
        self.assertFalse(self.hand.set_control_mode(0, 4))
        self.assertFalse(self.hand.set_control_mode(1, 6))
        self.assertFalse(self.hand.set_position_velocity(1, 10000))
        self.assertFalse(self.hand.set_max_current(1, 500))
        self.assertFalse(self.hand.set_target_position(1, 1000))
        self.assertFalse(self.hand.set_target_angle(1, 30.0))
        self.assertFalse(self.hand.move_motors(0))
        self.assertIsNone(self.hand.get_can_node_id())
        self.assertFalse(self.hand.resend_config())
        self.assertFalse(self.hand.set_monitor_paused(True))
        self.assertFalse(self.hand.is_monitor_paused())
        self.assertFalse(self.hand.set_ota_send_data(b"\xff\x03\x00\x51\x00"))
        self.assertIsNone(self.hand.get_ota_recv_data(10))
        self.hand.clear_ota_recv_queue()
        opts = rphand.ConnectionOptions()
        opts.backend = rphand.Backend.GsUsbWinUsb
        opts.serial = ""
        self.assertAlmostEqual(opts.arb_sample_point, 0.80, places=4)
        self.assertAlmostEqual(opts.data_sample_point, 0.75, places=4)
        opts.arb_sample_point = 0.75
        opts.data_sample_point = 0.75
        self.assertAlmostEqual(opts.arb_sample_point, 0.75, places=4)
        self.assertEqual(rphand.Hand.scan_nodes(opts, 1, 2, 10), [])
        self.assertEqual(rphand.Hand.scan_bus(opts, 1, 2, 10), [])
        self.assertEqual(
            rphand.Hand.scan_bus(opts, 1, 2, 10, [rphand.BaudrateProfile(1000000, 5000000)], True),
            [],
        )
        with self.assertRaises(TypeError):
            self.hand.set_monitor_paused(1)
        with self.assertRaises(TypeError):
            rphand.Hand.scan_bus(opts, 1, 2, 10, [], 1)

    def test_contract_types(self):
        import rphand

        for symbol in (
            "BuildInfo",
            "JointSpec",
            "StateQuality",
            "CommandStatus",
            "ErrorDomain",
            "ErrorCode",
            "LifecycleState",
            "BackendSupportStatus",
        ):
            self.assertTrue(hasattr(rphand, symbol), f"missing export: {symbol}")

        # Enum sanity checks
        for member in ("Uninitialized", "Ok", "Stale", "LinkLost", "Fault"):
            self.assertTrue(hasattr(rphand.StateQuality, member))
        for member in ("Rejected", "Accepted", "Reached", "Stopped", "Cancelled", "Timeout", "Fault"):
            self.assertTrue(hasattr(rphand.CommandStatus, member))
        for member in ("Argument", "State", "Transport", "Protocol", "Timeout",
                       "DeviceFault", "StaleFeedback", "Capability", "Identity", "Internal"):
            self.assertTrue(hasattr(rphand.ErrorDomain, member))
        for member in ("Ok", "InvalidAxis", "OutOfRange", "EstopActive",
                       "TimeoutMotion", "FeedbackStale", "IdentityMismatch"):
            self.assertTrue(hasattr(rphand.ErrorCode, member))
        for member in ("Disconnected", "ConnectedDisabled", "EnabledIdle",
                       "Moving", "Homing", "Fault", "Estop", "LinkLost"):
            self.assertTrue(hasattr(rphand.LifecycleState, member))
        for member in ("OfficialBaseline", "ExperimentalVerified", "PlannedUnverified", "Unsupported"):
            self.assertTrue(hasattr(rphand.BackendSupportStatus, member))

        # BuildInfo & BackendSupportStatus
        binfo = rphand.Hand.build_info()
        self.assertIsInstance(binfo, rphand.BuildInfo)
        self.assertTrue(isinstance(binfo.sdk_version, str) and len(binfo.sdk_version) > 0)
        self.assertEqual(binfo.protocol_version, "rev13")
        self.assertEqual(binfo.license, "GPL-3.0")

        self.assertEqual(
            rphand.Hand.backend_support_status(rphand.Backend.SocketCan),
            rphand.BackendSupportStatus.OfficialBaseline,
        )
        self.assertEqual(
            rphand.Hand.backend_support_status(rphand.Backend.GsUsbWinUsb),
            rphand.BackendSupportStatus.ExperimentalVerified,
        )

        # DH116S JointSpec table
        specs = rphand.Hand.dh116s_joint_specs()
        self.assertEqual(len(specs), 6)
        expected_limits = (91.0, 59.0, 72.0, 72.0, 72.0, 74.0)
        expected_quad = (False, False, True, True, True, True)
        total_dof = 0
        for idx, spec in enumerate(specs):
            self.assertIsInstance(spec, rphand.JointSpec)
            self.assertEqual(spec.axis_id, idx + 1)
            self.assertEqual(spec.array_index, idx)
            self.assertEqual(spec.code, f"J{idx + 1}")
            self.assertAlmostEqual(spec.angle_max_deg, expected_limits[idx], places=4)
            self.assertEqual(spec.uses_quadratic_linkage, expected_quad[idx])
            total_dof += spec.mechanical_dof_coupled
        self.assertEqual(total_dof, 11)

        # Adapter enumeration
        adapters = rphand.Hand.enumerate_adapters()
        self.assertIsInstance(adapters, (list, tuple))
        for adapter in adapters:
            self.assertIn(adapter.backend, (rphand.Backend.SocketCan, rphand.Backend.GsUsbWinUsb))
            self.assertTrue(isinstance(adapter.id, str) and len(adapter.id) > 0)



def check_examples(driver):
    root = Path(__file__).resolve().parents[1]
    sys.path.insert(0, str(root / "examples/python"))
    spec = importlib.util.spec_from_file_location("wave_demo", root / "examples/python/wave_demo.py")
    demo = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(demo)
    spec = importlib.util.spec_from_file_location("wave_motion", root / "ros2/rphand_ros/scripts/wave_motion.py")
    ros_wave = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(ros_wave)
    for amplitude in (1, 6000, 10000):
        for tick in range(501):
            assert ros_wave.target(tick / 50, amplitude) == demo.target(tick / 50, amplitude)
    for duration in (0.5, 6, 8):
        assert ros_wave.target(1, 6000, duration) == [10000, 0, 0, 0, 0, 0]
        assert ros_wave.target(3, 6000, duration) == [0, 10000, 0, 0, 0, 0]
        assert ros_wave.target(4 + duration, 6000, duration) == [0] * 6
        assert ros_wave.target(5 + duration, 6000, duration) == [0] * 6

    for seconds, expected in [(0, [0] * 6), (1, [10000, 0, 0, 0, 0, 0]),
                              (2, [0] * 6), (3, [0, 10000, 0, 0, 0, 0]),
                              (4, [0] * 6), (10, [0] * 6)]:
        assert demo.target(seconds, 6000) == expected
    for boundary in (2, 4, 10):
        assert max(demo.target(boundary - 0.0001, 6000)) <= 1
        assert max(demo.target(boundary + 0.0001, 6000)) <= 1
    for tick in range(500):
        values = demo.target(tick / 50, 6000)
        assert values == demo.target(10 + tick / 50, 6000), "round must repeat"
        if tick < 100:
            assert values[1:] == [0] * 5
        elif tick < 200:
            assert values[0] == 0 and values[2:] == [0] * 4
        else:
            assert values[:2] == [0, 0]

    for finger in range(4):
        assert demo.target(6.5 - finger / 4, 10000)[finger + 2] == 10000
        assert demo.target(7 - finger / 4, 10000)[finger + 2] == 0
    print("Python/ROS trajectories, boundaries and duration checks passed")

    # The diagnostic mode must never reach enable/home/motion, and cleanup failure
    # must still change the process result. No native SDK or USB backend is loaded.

    for feedback_ok, cleanup_ok in ((True, True), (False, True), (True, False)):
        calls = []

        class FakeHand:
            def connect(self, options):
                calls.append('connect')
                return True

            def is_connected(self):
                return True

            def get_state(self):
                calls.append('state')
                return SimpleNamespace(feedback_valid=feedback_ok, fault_codes=(0,) * 6)

            def disable(self):
                calls.append('disable')
                return cleanup_ok

            def disconnect(self):
                calls.append('disconnect')

            def __getattr__(self, name):
                calls.append(name)
                raise AssertionError('diagnostic attempted unexpected operation: ' + name)

        fake_sdk = SimpleNamespace(Hand=FakeHand, ConnectionOptions=SimpleNamespace,
                                   Backend=SimpleNamespace(GsUsbWinUsb=1))
        ticks = iter((0, 1, 6, 7))
        argv = ['wave_demo.py', '--serial', 'F000', '--connect-only']
        with patch.dict(sys.modules, {'rphand': fake_sdk}), patch.object(sys, 'argv', argv), \
                patch.object(sys, 'platform', 'win32'), \
                patch.object(demo, 'time', SimpleNamespace(monotonic=lambda: next(ticks))):
            assert demo.main() == (0 if feedback_ok and cleanup_ok else 1)
        assert calls == ['connect', 'state', 'disable', 'disconnect'], calls
    print('Connection-only mode: no enable/home/motion; feedback and cleanup failures propagate')

    # Run the compiled C++ trajectory, parser and diagnostics against a fake Hand.
    # No real transport is linked into this helper, even for valid arguments.
    rows = subprocess.check_output([driver, 'targets'], text=True).splitlines()
    assert len(rows) == 3 * 501
    for row in rows:
        amplitude, tick, *values = map(int, row.split())
        # libm implementations can land on opposite sides of an exact half unit.
        # One stroke unit (1/10000 full scale) is the rounding tolerance, not a phase tolerance.
        assert max(abs(a - b) for a, b in zip(values, demo.target(tick / 50, amplitude))) <= 1, row
    subprocess.run([driver, 'diagnostic'], check=True, timeout=20)

    from connection import parse_options, connection_options
    prefix = ['--serial', 'F000'] if sys.platform == 'win32' else ['--interface', 'can0']
    valid = [prefix, prefix + ['--node-id', '7', '--amplitude', '1', '--connect-only']]
    if sys.platform == 'win32':
        valid += [prefix + ['--bitrate', '500000', '--data-bitrate', '2000000']]
    else:
        valid += [[], ['--side', 'right'], ['--interface', 'can3']]
    invalid = [prefix + args for args in (
        ['--node-id', '0'], ['--node-id', '128'], ['--amplitude', '0'],
        ['--amplitude', '10001'], ['--node-id', 'bad'], ['--node-id'], ['--unknown'],
        ['--side', 'right'], ['--bitrate', '0'], ['--data-bitrate', '-1'])]
    invalid += [['--serial', 'ZZZ'], ['--interface', ''], ['--serial', '']]
    invalid += [[]] if sys.platform == 'win32' else [['--bitrate', '1000000']]
    for args in valid + invalid:
        expected = 0 if args in valid else 2
        result = subprocess.run([driver, 'parse', *args], capture_output=True, text=True, timeout=5)
        assert result.returncode == expected, (args, result.stdout, result.stderr)
        with contextlib.redirect_stderr(io.StringIO()):
            try:
                options = parse_options(args)
                assert expected == 0, args
            except SystemExit as error:
                assert expected == error.code == 2, args
                continue
        # Compare effective fields, including the C++ product defaults.
        fake_options = lambda: SimpleNamespace(bitrate=1000000, data_bitrate=5000000)
        fake_sdk = SimpleNamespace(ConnectionOptions=fake_options,
                                   Backend=SimpleNamespace(GsUsbWinUsb=1, SocketCan=0))
        with patch.dict(sys.modules, {'rphand': fake_sdk}):
            connection = connection_options(options)
        assert result.stdout.split() == [options.interface, str(options.node_id),
            str(connection.bitrate), str(connection.data_bitrate), str(options.amplitude),
            str(int(options.connect_only))], args
    print('C++/Python trajectories, CLI defaults/validation and diagnostics passed')


def check_sdist(output):
    """Check the real archive, then rebuild without Git and with injected junk."""
    import os
    import tarfile
    import tempfile
    from scikit_build_core.build import build_sdist

    def contents(path):
        with tarfile.open(path) as archive:
            result = {}
            for member in archive.getmembers():
                relative = Path(*Path(member.name).parts[1:])
                assert member.isfile() and not relative.is_absolute() and '..' not in relative.parts, member.name
                result[relative.as_posix()] = archive.extractfile(member).read()
            return result

    root = Path(__file__).resolve().parents[1]
    output = Path(output).resolve()
    output.mkdir(parents=True, exist_ok=True)
    previous = Path.cwd()
    try:
        os.chdir(root)
        name = build_sdist(str(output))
        files = contents(output / name)
        allowed_roots = {'cmake', 'include', 'src', 'python', 'examples', 'tests', 'docs', 'ros2', 'firmware', 'scripts', 'tools'}
        for relative in files:
            parts = Path(relative).parts
            assert len(parts) == 1 or parts[0] in allowed_roots, relative
            assert not set(parts) & {'build', 'dist', 'install', '.venv', '__pycache__', 'CMakeFiles'}, relative
        required = {'pyproject.toml', 'CMakeLists.txt', 'VERSION', 'README.md', 'CHANGELOG.md',
                    'THIRD_PARTY_NOTICES.txt', 'PKG-INFO',
                    'include/rphand/types.hpp', 'include/rphand/hand.hpp', 'include/rphand/rphand_c.h',
                    'src/hand.cpp', 'src/c_api.cpp', 'src/rphand/diagnostics.hpp',
                    'python/bindings.cpp', 'python/rphand/py.typed', 'tools/rphand_cli.cpp',
                    'src/rphand/backends/gs_usb_winusb.cpp', 'src/rphand/backends/socketcan.cpp',
                    'src/rphand/backends/interface_lock.hpp',
                    'cmake/rphandConfig.cmake.in',
                    'ros2/rphand_ros/package.xml',
                    'scripts/ota.py',
                    'firmware/DH116SL-CANFD-APP-H6E001-V1.22.upd',
                    'firmware/DH116SR-CANFD-APP-H6E001-V1.22.upd'}
        assert required <= files.keys(), required - files.keys()
        junk = ('-', 'scratch.txt', 'local_script.py', '.env', '.python-version',
                'build/generated.cpp', 'dist/old.whl', 'install/include/rphand/local.hpp',
                '.venv/secret.txt', 'src/hand.obj', 'src/rphand/cache.log',
                'python/rphand/_core.pyd', 'python/rphand/__pycache__/cache.pyc',
                'docs/draft.txt', 'examples/python/output.log', 'logs/ota/run.jsonl',
                'firmware/unverified.upd', 'build/CMakeLists.txt',
                'build/pyproject.toml', '.venv/LICENSE', 'scratch/README.md')
        assert not set(junk) & files.keys(), set(junk) & files.keys()
        with tempfile.TemporaryDirectory(prefix='rphand-sdist-') as temp:
            source, rebuilt = Path(temp) / 'source', Path(temp) / 'dist'
            for relative, data in files.items():
                destination = source / relative
                destination.parent.mkdir(parents=True, exist_ok=True)
                destination.write_bytes(data)
            for relative in junk:
                destination = source / relative
                destination.parent.mkdir(parents=True, exist_ok=True)
                destination.write_text('local build artifact', encoding='utf-8')
            rebuilt.mkdir()
            try:
                os.chdir(source)
                roundtrip = contents(rebuilt / build_sdist(str(rebuilt)))
                assert files == roundtrip, 'Source archive changes after extraction or includes local artifacts'
            finally:
                os.chdir(root)  # Windows cannot remove a directory while it is cwd.
        print(f'Source archive checked: {output / name} ({len(files)} files); junk excluded without Git')
    finally:
        os.chdir(previous)


if __name__ == '__main__':
    if len(sys.argv) == 3 and sys.argv[1] == '--examples':
        check_examples(sys.argv[2])
    elif len(sys.argv) == 3 and sys.argv[1] == '--sdist':
        check_sdist(sys.argv[2])
    else:
        unittest.main()
