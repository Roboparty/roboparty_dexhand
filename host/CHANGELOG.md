# Changelog — `rphand_host_avalonia` (`RP Hand Studio`)

本文件记录 RP Hand 跨平台上位机（`RP Hand Studio`，`.NET 10 LTS` + `Avalonia UI 11.x Core` + `Silk.NET.OpenGL/ES` + `ScottPlot 5`）的版本发布历史、独立版本治理规则与兼容矩阵。

## 版本管理与合规规则

- **独立版本与 Tag 约定**：上位机采用独立语义化版本号 `X.Y.Z`，Git Tag 格式为 **`host-vX.Y.Z`**（与底层 C++ SDK `roboparty_dexhand` Tag `vX.Y.Z` 独立演进）。
- **单一数据源**：仅维护 [`VERSION`](VERSION)，`Directory.Build.props` 在编译期自动读取 `VERSION` 注入 `Version`/`AssemblyVersion`/`FileVersion`，`HandConstants.HostVersion` 在运行时基于 `AppContext.BaseDirectory` 解析 `VERSION`。
- **关于页溯源**：软件「关于」对话框实时展示 `上位机版本 (host-vX.Y.Z)`、`SDK 版本与 BuildInfo (rphand_sdk_build_info: commit / OS / arch / license)`、`通信协议基线 (CAN-FD rev13 / rphand_c ABI v1)` 及 `当前在线设备固件/序列号`。
- **许可证红线**：上位机宿主及所有 NuGet 传递依赖严格遵循允许白名单 `{ MIT, Apache-2.0, BSD-2-Clause, BSD-3-Clause, ISC, 0BSD, Unlicense, CC0-1.0, OFL-1.1, MS-PL }`，零 Qt / PySide6 / LGPL / GPL GUI 包，零 `Avalonia.Accelerate.*` / `Dock.Avalonia`，随包自动生成并附带 `THIRD_PARTY_NOTICES.txt`；底层 `roboparty_dexhand`（当前 `GPL-3.0`）对外闭源商用发布前须完成内部双许可签收门禁。

## 兼容矩阵（上位机 × SDK × C ABI × 固件 × 协议）

| 上位机版本 (`host-vX.Y.Z`) | 兼容 SDK 版本 (`roboparty_dexhand`) | C ABI 版本 | 推荐设备固件 | 协议基线 | 平台与传输后端 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`host-v0.3.0`**（当前） | `v0.8.0`（`>=0.8.0, <1.0.0`，P0 冻结） | `rphand_c ABI v1`（`P0_CONTRACTS = 1`） | `DH116S V1.22`（L/R，OTA 门禁 `> V1.20`） | `CAN-FD rev13` | Linux `SocketCAN`（P0 官方基线）/ Windows `GsUsbWinUsb`（实验验证项）/ `DryRun` |
| `host-v0.2.x` | `v0.7.0+` | `rphand_c ABI v1`（基础） | `DH116S V1.22` | `CAN-FD rev13` | Windows `GsUsbWinUsb` / Linux `SocketCAN` / `DryRun` |

---

## [host-v0.3.0] - 2026-12-22

### Added
- **P0 冻结 C ABI v1 完整绑定（`RpHand.Native`）**：
  - 新增 9 个定宽 blittable P0 结构体（零 `bool`、全 `uint8_t` 标志与显式字节填充）：`RphandSdkErrorC`（608B）、`RphandCapabilitiesC`（24B）、`RphandDeviceInfoC`（344B）、`RphandJointSpecC`（384B）、`RphandStateSnapshotC`（224B）、`RphandMotionOptionsC`（16B）、`RphandCommandResultC`（648B）、`RphandConnectFilterC`（12B）、`RphandBuildInfoC`（212B）及对应 P0 枚举。
  - 全面采用 `.NET` 源生成 `[LibraryImport]`（零 `[DllImport]`）绑定全部 21 项 P0 冻结导出函数：`rphand_sdk_build_info`、`rphand_get_last_sdk_error`、`rphand_connect_checked`、`rphand_get_lifecycle_state`、`rphand_is_receive_failed`、`rphand_estop`、`rphand_clear_estop`、`rphand_get_device_info`、`rphand_get_capabilities`、`rphand_get_joint_specs`、`rphand_dh116s_joint_specs`、`rphand_get_state_snapshot`、`rphand_move_positions_and_wait`、`rphand_move_position_and_wait`、`rphand_move_angles_and_wait`、`rphand_move_angle_and_wait`、`rphand_wait_reached`、`rphand_cancel_motion`、`rphand_export_support_bundle`、`rphand_build_support_bundle_json`、`rphand_backend_support_status`。
  - 在 `IHandTransport`、`NativeHandClient`、`DryRunHand` 与测试 Mock 中实现 P0 接口全量对等。
- **双端结构体字节布局与 P0 自动化单测（`RpHand.Tests`）**：
  - 在 `NativeStructLayoutTests` 中补充全部 9 个 P0 结构体的精确 `Marshal.SizeOf` 与全字段 `Marshal.OffsetOf` 断言，与 `roboparty_dexhand/tests/test_c_api.cpp` 逐字节对齐，并加入零 `bool` 跨 ABI 反射校验。
  - 在 `ControllerAndDryRunTests` 中补充 P0 急停非自动清除、`StateQuality`/`age_ms`/`frame_seq` 新鲜度透传、结构化 `SdkError`（`code` + `recovery_hint`）与 `ExportSupportBundleAsync` 回归测试。
- **上位机 P0 核心能力接入（`RpHand.Core` / `RpHand.Studio`）**：
  - 急停通道统一调用 `rphand_estop` / `rphand_clear_estop`，运动指令严禁自动解除急停，解除后须人工重新使能。
  - 底部状态栏实时呈现 `StateQuality`（`OK`/`STALE`/`LINK_LOST`/`FAULT`）、帧龄 `age_ms` 与帧序号 `#frame_seq`，悬停提示包含 `StatusFrameSeq` 与最近结构化 `SdkError`（错误码与恢复建议）。
  - 工具栏新增「导出诊断包」（`ExportSupportBundleAsync`），一键导出 JSON 结构化诊断支持包。
  - 「关于」弹窗新增 `SDK BuildInfo`（commit / 目标平台 / 许可证）与基于 `VERSION` 的上位机版本溯源展示。
- **独立版本治理、Linux 零 ROS 2 `.deb` 打包与 CI 门禁**：
  - 新增 `VERSION`（`0.3.0`）、`CHANGELOG.md` 与 `packaging/udev/99-rphand-canfd.rules`。
  - 新增 `scripts/package_linux.sh`，构建 `--self-contained true`（禁用 `PublishSingleFile`）`linux-x64` 目录发行包并生成零 ROS 2 依赖 `.deb` 安装包（内置 `librphand_c.so`、`99-rphand-canfd.rules` 与 `THIRD_PARTY_NOTICES.txt`）。
  - 新增 `.github/workflows/host-ci.yml`，自动化执行 `dotnet test`、`python3 scripts/check_licenses.py` 及 `win-x64`/`linux-x64` 自包含目录发布门禁校验。
