# RP Hand SDK

六轴灵巧手 SDK，提供 C++17、C ABI（`rphand_c`）、Python 3.9+ 和 Linux ROS 2 接口，共用 C++ 协议与状态管理核心。

[RP1](https://github.com/Roboparty/RP1) · [RP Hand 产品资料](https://github.com/Roboparty/rp_dexhand) · [更新日志](CHANGELOG.md)

## v0.8.0 更新说明

- 新增稳定 C ABI（`librphand_c` / `include/rphand/rphand_c.h`）及诊断命令行工具 `rphand-cli`。
- 扩展单轴/角度控制、急停锁存与显式恢复（`estop`/`clear_estop`）、到位等待、只读总线扫描（`scan_bus`）、状态快照与 JSON 诊断包导出。
- 新增纯 Python 运动学/重定向模块（`rphand.kinematics`、`rphand.retarget`）及 ROS 2 DH116S 左右手 URDF/STL 模型。
- Linux `.deb` 改为独立打包（零 ROS 2 运行时依赖，附带 CAN-FD udev 规则），ROS 2 包通过 `colcon` 独立构建。

## 快速开始

产品固定速率为 **CAN FD + BRS，1 Mbps / 5 Mbps**，默认节点 ID 为 `1`。
Windows 使用 WinUSB/gs_usb（当前支持 A8FA:8598 单通道适配器），Linux 使用 SocketCAN。

先准备 CAN FD 驱动与编译环境（Windows 需 WinUSB/gs_usb，Linux 需 SocketCAN），再在仓库根目录安装：

```bash
python -m pip install .
```

需要标准的发布产物（sdist/wheel）时：

```bash
python -m build                     # 生成 dist/rphand-*.whl 与 dist/rphand-*.tar.gz
python -m pip install dist/rphand-*.whl
```

CI 的 `wheels` job 用 cibuildwheel 生成 Linux manylinux（x86_64 原生、aarch64 用
`ubuntu-24.04-arm` 原生）与 Windows wheel（Python 3.9–3.12）；推送 `vX.Y.Z` tag 后，
`pypi` job 通过 Trusted Publishing 发布到 PyPI。

RISC-V 目前没有 manylinux 正式标准，cibuildwheel 也不支持；需在 riscv64 目标机上从 sdist
构建（`pip install rphand` 或 `python -m build --wheel`，产物为 `linux_riscv64`）。

Windows（替换实际序列号）：

```powershell
python examples/python/read_state.py --serial YOUR_SERIAL
python examples/python/wave_demo.py --serial YOUR_SERIAL
```

Linux（先退出使用 can0 的程序，再配置 CAN FD 为 1 Mbps / 5 Mbps；重新配置会暂时中断该接口通信）：

```bash
sudo ip link set can0 down
sudo ip link set can0 type can bitrate 1000000 dbitrate 5000000 fd on
sudo ip link set can0 up
ip -details link show can0

python examples/python/read_state.py --interface can0
python examples/python/wave_demo.py --interface can0
```

也可直接运行 `sudo bash scripts/setup_socketcan.sh can0` 配置接口。将 `can0` 替换为实际接口名，
确认接口已 UP、启用 FD，且 `bitrate` 为 `1000000`、`dbitrate` 为 `5000000`。重启或重新插拔后可能需要再次配置。

C++ 示例为 `rphand_read_state`、`rphand_wave_demo`，诊断工具为 `rphand-cli`（`discover`/`info`/`state`/`stop`/`estop`/`bundle`）；构建：`cmake -S . -B build -DRPHAND_BUILD_DEMO=ON && cmake --build build`。
wave 会使能、回零并连续运动，拇指走全行程，按 Ctrl+C 退出并尝试失能。
状态读取不使能、回零或解除急停，但连接会写入反馈配置，不能当作只读 USB 查询；只读探测请使用 `scan_bus` 或 `rphand-cli discover --scan`。

## 平台支持

| 接口 | Linux | Windows | 验证方式 |
| --- | --- | --- | --- |
| C++ / C ABI（CMake） | SocketCAN | WinUSB/gs_usb | `.github/workflows/sdk-ci.yml`（ubuntu-22.04/24.04 + windows-2022） |
| Python 3.9+ | SocketCAN | WinUSB/gs_usb | 同上，Python 3.9–3.12 矩阵 |
| ROS 2 Jazzy | 支持（独立 `colcon` 构建） | 不支持 | `sdk-ci.yml` 的 `ros2-jazzy` job（colcon） |

传输后端由 `ConnectionOptions.backend` 选择：Linux 用 `Backend.SocketCan` + `interface`，
Windows 用 `Backend.GsUsbWinUsb` + `serial`；CAN FD 固定 1 Mbps / 5 Mbps。

## OTA 维护

固件随仓库提供（`firmware/`，DH116S CANFD 左右手 V1.22）。OTA 工具 `scripts/ota.py`
只用 Python 标准库，不依赖 SDK/ROS；运行前先停止手部控制程序，并确认 Linux SocketCAN 已配置好。
非必要不建议自行 OTA，固件版本必须 **> 1.20**，不允许降级，固件文件名不可修改。

```bash
python3 scripts/ota.py check --interface can0 --node-id 1
python3 scripts/ota.py upgrade --interface can0 --node-id 1
```

`check` 只读并做通信测试；`upgrade` 会刷写，需按提示输入确认文字。默认按设备左右手选择
`firmware/` 下对应镜像，其他镜像用 `--firmware` 指定。升级中断停在 bootloader 时用
`--recover --firmware <原始.upd>` 重刷。

deb 安装后固件位于 `/opt/roboparty/share/rphand/firmware/`，命令为
`/opt/roboparty/bin/rphand-ota`。

## 代码结构

公共头文件在 `include/rphand/`，核心实现在 `src/`，诊断 CLI 在 `tools/`，语言和框架接入在 `python/`、`ros2/`，
可运行示例在 `examples/cpp/`、`examples/python/`，模块单元测试在 `tests/`。

版本号以 `VERSION` 为唯一来源；改版后执行 `python scripts/version.py --sync` 同步
`pyproject.toml`、`ros2/rphand_ros/package.xml`、`uv.lock` 和 `debian/changelog`，CI 用
`python scripts/version.py --check` 校验是否漂移。

## 许可

GPL-3.0。完整文本见 [LICENSE](LICENSE)，第三方声明见 [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt)。
