# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 IcedVodka
# Copyright (C) 2026 wentywenty
# Copyright (C) 2026 cwl
# Copyright (C) 2026 Guangxin YANG
# Copyright (C) 2026 Duanle

"""Check an installed ROS node on a missing or explicitly selected virtual bus."""
import argparse
import json
from pathlib import Path
import signal
import subprocess
import tempfile
import time


def main():
    import rclpy
    from rphand_ros.msg import DexHandState
    from std_srvs.srv import Trigger

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", help="installed rphand_node executable")
    parser.add_argument("--vcan", action="store_true", help="also check Busy on an idle virtual vcan0")
    args = parser.parse_args()
    interface = "rphand_nonexistent_interface"
    if args.vcan:
        # A real reset can enable and home a hand. Never use a physical device.
        links = json.loads(subprocess.check_output(["ip", "-j", "-d", "link", "show", "dev", "vcan0"]))
        if (len(links) != 1 or links[0].get("linkinfo", {}).get("info_kind") != "vcan"
                or links[0].get("mtu") != 72 or "UP" not in links[0].get("flags", [])):
            parser.error("--vcan requires a virtual vcan0, UP with MTU 72")
        interface = "vcan0"
    rclpy.init()
    node = rclpy.create_node("rphand_lifecycle_check")
    states = []
    node.create_subscription(DexHandState, "/rphand_check/state", states.append, 1)
    client = node.create_client(Trigger, "/rphand_check/reset")

    def wait_for(predicate, timeout=10):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if predicate():
                return
            rclpy.spin_once(node, timeout_sec=0.02)
        raise AssertionError("timed out waiting for lifecycle transition")

    def reset():
        future = client.call_async(Trigger.Request())
        wait_for(future.done, 2)
        return future.result()

    with tempfile.TemporaryDirectory(prefix="rphand-ros-check-") as directory:
        log_path = Path(directory) / "node.log"
        with log_path.open("w") as output:
            process = subprocess.Popen([
                args.executable, "--ros-args", "-r", "__ns:=/rphand_check",
                "-p", f"interface:={interface}",
            ], stdout=output, stderr=subprocess.STDOUT)
            try:
                assert client.wait_for_service(timeout_sec=10)
                wait_for(lambda: len(states) >= 3)
                assert not any(state.feedback_valid for state in states)
                assert all(state.state_quality == 0 and state.frame_seq == 0
                           and not state.temperature_valid for state in states)
                assert "phase" not in DexHandState.get_fields_and_field_types()
                assert "/rphand_check/stop" not in dict(node.get_service_names_and_types())

                assert reset().success
                # A missing interface fails immediately, before a second RPC can arrive.
                # An idle vcan instead keeps connect pending until the SDO timeout.
                if args.vcan:
                    busy = reset()
                    assert not busy.success and busy.message == "Busy"
                    print("Concurrent reset rejected as Busy on vcan0")
                wait_for(lambda: "Reset failed at connect" in log_path.read_text())

                assert reset().success
                process.send_signal(signal.SIGINT)
                assert process.wait(timeout=10) == 0
                log = log_path.read_text()
                assert "SDK session released" in log
                print(f"ROS idle state, reset acceptance, connect failure and shutdown passed ({interface})")
            except BaseException:
                print(log_path.read_text())
                raise
            finally:
                if process.poll() is None:
                    process.send_signal(signal.SIGINT)
                    try:
                        process.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait()
                node.destroy_node()
                rclpy.shutdown()


if __name__ == "__main__":
    main()
