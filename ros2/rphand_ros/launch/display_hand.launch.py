# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 Duanle

"""Launch robot_state_publisher, state_to_joint_state, and optionally rphand_node."""

from pathlib import Path

from ament_index_python.packages import get_package_share_directory
from launch import LaunchDescription
from launch.actions import DeclareLaunchArgument, OpaqueFunction
from launch.conditions import IfCondition
from launch.substitutions import LaunchConfiguration
from launch_ros.actions import Node
from launch_ros.parameter_descriptions import ParameterValue


def _launch_setup(context, *_args, **_kwargs):
    pkg_share = Path(get_package_share_directory('rphand_ros'))
    direction = LaunchConfiguration('direction').perform(context).strip().lower()
    if direction not in ('right', 'left'):
        raise ValueError(f"Unsupported direction: {direction!r} (expected 'right' or 'left')")

    urdf_path = pkg_share / 'urdf' / f'dh116s_{direction}.urdf'
    robot_description = urdf_path.read_text(encoding='utf-8')

    nodes = [
        Node(
            package='robot_state_publisher',
            executable='robot_state_publisher',
            name='robot_state_publisher',
            output='screen',
            parameters=[{
                'robot_description': ParameterValue(robot_description, value_type=str),
            }],
        ),
        Node(
            package='rphand_ros',
            executable='state_to_joint_state.py',
            name='state_to_joint_state',
            output='screen',
            parameters=[{
                'direction': direction,
            }],
        ),
        Node(
            package='rphand_ros',
            executable='rphand_node',
            name='rphand_node',
            condition=IfCondition(LaunchConfiguration('start_driver')),
            output='screen',
            parameters=[LaunchConfiguration('config'), {
                'interface': LaunchConfiguration('interface'),
                'node_id': ParameterValue(LaunchConfiguration('node_id'), value_type=int),
            }],
        ),
    ]
    return nodes


def generate_launch_description():
    defaults = str(Path(get_package_share_directory('rphand_ros')) / 'config' / 'defaults.yaml')
    return LaunchDescription([
        DeclareLaunchArgument(
            'direction',
            default_value='right',
            choices=['right', 'left'],
            description='DH116S hand direction (right or left)',
        ),
        DeclareLaunchArgument(
            'interface',
            default_value='can0',
            description='SocketCAN interface name for rphand_node',
        ),
        DeclareLaunchArgument(
            'node_id',
            default_value='1',
            description='Hand node ID (1..127) for rphand_node',
        ),
        DeclareLaunchArgument(
            'start_driver',
            default_value='true',
            choices=['true', 'false'],
            description='Set false for headless/model-only visualization without CAN hardware',
        ),
        DeclareLaunchArgument(
            'config',
            default_value=defaults,
            description='Path to rphand_node YAML configuration file',
        ),
        OpaqueFunction(function=_launch_setup),
    ])
