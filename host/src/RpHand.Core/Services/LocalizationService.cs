using System.Globalization;
using System.Text.RegularExpressions;

namespace RpHand.Core.Services;

public sealed partial class LocalizationService
{
    public static LocalizationService Instance { get; } = new();

    public static readonly IReadOnlyList<(string Code, string DisplayName)> SupportedLanguages =
    [
        ("zh_CN", "中文"),
        ("en", "English"),
    ];

    private string _currentLanguage = "zh_CN";

    public event EventHandler<string>? LanguageChanged;

    public string CurrentLanguage => _currentLanguage;

    public static string NormalizeLanguage(string? lang)
    {
        string raw = (lang ?? string.Empty).Trim().ToLowerInvariant();
        return raw.StartsWith("en", StringComparison.Ordinal) ? "en" : "zh_CN";
    }

    public string SetLanguage(string? lang)
    {
        string normalized = NormalizeLanguage(lang);
        bool changed = !string.Equals(_currentLanguage, normalized, StringComparison.Ordinal);
        _currentLanguage = normalized;
        if (changed)
            LanguageChanged?.Invoke(this, _currentLanguage);
        return _currentLanguage;
    }

    public IReadOnlyDictionary<string, string> GetTable(string? lang = null)
    {
        string key = NormalizeLanguage(lang ?? _currentLanguage);
        return Translations.TryGetValue(key, out var tbl) ? tbl : Translations["zh_CN"];
    }

    public string Tr(string key, IDictionary<string, object?>? namedArgs = null)
    {
        var table = Translations.TryGetValue(_currentLanguage, out var t) ? t : Translations["zh_CN"];
        if (!table.TryGetValue(key, out var text) && !Translations["zh_CN"].TryGetValue(key, out text))
            text = key;

        if (namedArgs is { Count: > 0 })
            return FormatNamed(text, namedArgs);
        return text;
    }

    public string Tr(string key, params (string Name, object? Value)[] namedArgs)
    {
        if (namedArgs.Length == 0)
            return Tr(key, (IDictionary<string, object?>?)null);

        var dict = new Dictionary<string, object?>(namedArgs.Length, StringComparer.Ordinal);
        foreach (var (name, value) in namedArgs)
            dict[name] = value;
        return Tr(key, dict);
    }

    public string Tr(string key, params object?[] positionalArgs)
    {
        var table = Translations.TryGetValue(_currentLanguage, out var t) ? t : Translations["zh_CN"];
        if (!table.TryGetValue(key, out var text) && !Translations["zh_CN"].TryGetValue(key, out text))
            text = key;

        if (positionalArgs.Length == 0)
            return text;

        // If the template uses {0}/{1}, format positionally; otherwise replace placeholders in order.
        if (text.Contains("{0", StringComparison.Ordinal))
        {
            try
            {
                return string.Format(CultureInfo.InvariantCulture, text, positionalArgs);
            }
            catch
            {
                return text;
            }
        }

        int idx = 0;
        return NamedPlaceholderRegex().Replace(text, m =>
        {
            if (idx >= positionalArgs.Length)
                return m.Value;
            object? val = positionalArgs[idx++];
            return FormatValue(val, m.Groups[2].Value);
        });
    }

    [GeneratedRegex(@"\{([A-Za-z0-9_]+)(?::([^}]+))?\}")]
    private static partial Regex NamedPlaceholderRegex();

    private static string FormatNamed(string template, IDictionary<string, object?> args)
    {
        return NamedPlaceholderRegex().Replace(template, m =>
        {
            string name = m.Groups[1].Value;
            if (!args.TryGetValue(name, out var val))
                return m.Value;
            return FormatValue(val, m.Groups[2].Value);
        });
    }

    private static string FormatValue(object? val, string fmt)
    {
        if (val is null)
            return string.Empty;
        if (!string.IsNullOrEmpty(fmt) && val is IFormattable formattable)
        {
            // Translate Python-style ".1f" -> .NET "F1"
            string netFmt = fmt;
            if (fmt.Length >= 3 && fmt[0] == '.' && (fmt[^1] == 'f' || fmt[^1] == 'F'))
                netFmt = "F" + fmt[1..^1];
            try
            {
                return formattable.ToString(netFmt, CultureInfo.InvariantCulture);
            }
            catch
            {
                return val.ToString() ?? string.Empty;
            }
        }
        return Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Translations =
        new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["zh_CN"] = new Dictionary<string, string>
            {
                // Window & Ribbon
                ["app.window_title"] = "RP Hand Studio v{ver} — DH116S 上位机",
                ["tab.main"] = "主要",
                ["tab.other"] = "其他",
                ["tab.expert"] = "专家",
                ["grp.connect"] = "连接",
                ["grp.drive"] = "驱动控制",
                ["grp.quick"] = "快捷动作",
                ["grp.settings_fw"] = "设置与固件",
                ["grp.view"] = "视图",
                ["grp.help"] = "帮助",
                ["grp.params_bus"] = "参数与总线",
                ["grp.diag_tools"] = "诊断与工具",
                ["btn.connect_setup"] = "连接设置",
                ["btn.sim_mode"] = "仿真模式",
                ["btn.enable"] = "使能",
                ["btn.disable"] = "断使能",
                ["btn.home"] = "回零",
                ["btn.stop"] = "停止",
                ["btn.clear_fault"] = "清报警",
                ["btn.open_hand"] = "五指张开",
                ["btn.half_grip"] = "半握 50%",
                ["btn.stop_motion"] = "停止动作",
                ["btn.settings"] = "系统设置",
                ["btn.ota"] = "OTA 升级",
                ["btn.panels"] = "面板显示",
                ["btn.reset_layout"] = "重置布局",
                ["btn.about"] = "关于",
                ["btn.params_sdo"] = "驱动参数 / SDO",
                ["btn.resend_cfg"] = "重发配置",
                ["btn.osc"] = "示波器",
                ["btn.frames"] = "反馈帧查看器",
                ["btn.bus_health"] = "总线健康体检",
                ["btn.export_bundle"] = "导出诊断包",
                ["btn.log"] = "运行日志",
                ["btn.import_urdf"] = "导入 URDF",
                ["btn.connect_dev"] = "连接设备",
                ["btn.disconnect_dev"] = "断开连接",
                ["btn.disconnecting"] = "断开中...",
                ["btn.estop"] = "紧急停止\n(ESC)",
                ["btn.estop_locked"] = "撤销急停\n(已锁定)",
                // Docks
                ["dock.control"] = "关节控制",
                ["dock.gestures"] = "预设手势",
                ["dock.sequence"] = "教导序列",
                ["dock.params"] = "驱动参数与 SDO",
                ["dock.monitor"] = "状态监控",
                ["dock.osc"] = "示波器",
                ["dock.frames"] = "反馈帧查看器",
                ["dock.log"] = "运行日志",
                // Status bar
                ["st.disconnected"] = "● 未连接",
                ["st.sim_online"] = "● 仿真在线",
                ["st.canfd_online"] = "● CAN-FD 在线",
                ["st.link_lost"] = "▲ 设备失联 (无反馈)",
                ["st.disconnecting"] = "● 正在断开...",
                ["st.reconnecting"] = "● 正在重连...",
                ["st.no_alarm"] = "● 无报警",
                ["st.ok"] = "● 正常",
                ["st.estop"] = "▲ 急停锁定中",
                ["st.alarm_n"] = "▲ 报警 ({n} 轴)",
                ["st.alarm_link_lost"] = "▲ 通信中断",
                ["hand.left"] = "左手",
                ["hand.right"] = "右手",
                // Control panel
                ["ctrl.mode"] = "控制模式:",
                ["ctrl.unit_count"] = "计数",
                ["ctrl.unit_angle"] = "角度 (°)",
                ["ctrl.open"] = "全张开",
                ["ctrl.half"] = "半握 50%",
                ["ctrl.sync"] = "同步当前位",
                ["ctrl.speed_cur_box"] = "速度与限流",
                ["ctrl.speed"] = "速度:",
                ["ctrl.current"] = "限流 (mA):",
                ["ctrl.apply"] = "应用参数",
                ["mode.0"] = "位置模式",
                ["mode.1"] = "速度模式",
                ["mode.2"] = "力矩模式",
                ["mode.3"] = "位置 + 速度",
                ["mode.4"] = "位置 + 力矩",
                ["mode.5"] = "速度 + 力矩",
                // Monitor table
                ["mon.col.joint"] = "关节",
                ["mon.col.pos"] = "位置",
                ["mon.col.angle"] = "角度 (°)",
                ["mon.col.vel"] = "速度",
                ["mon.col.cur"] = "电流 (mA)",
                ["mon.col.state"] = "状态",
                ["mon.col.alarm"] = "报警",
                // Oscilloscope
                ["osc.channel"] = "波形通道:",
                ["osc.metric.pos"] = "实际位置 (0~10000)",
                ["osc.metric.ang"] = "实时角度 (°)",
                ["osc.metric.cur"] = "电机电流 (mA)",
                ["osc.metric.vel"] = "关节速度",
                ["osc.pause"] = "暂停",
                ["osc.resume"] = "继续",
                ["osc.clear"] = "清空",
                ["osc.export"] = "导出 CSV",
                ["osc.axis_time"] = "时间",
                // Gesture / Sequence / Log / Frames
                ["gest.title"] = "预设手势",
                ["gest.loop"] = "循环播放",
                ["gest.stop"] = "停止手势",
                ["log.filter"] = "过滤级别:",
                ["log.autoscroll"] = "自动滚动",
                ["log.clear"] = "清空日志",
                ["log.export"] = "导出日志",
                ["fv.start"] = "开始",
                ["fv.stop"] = "停止",
                ["fv.clear"] = "清空",
                ["fv.export"] = "导出...",
                ["fv.copy"] = "复制",
                ["fv.autoscroll"] = "自动滚动",
                ["fv.type"] = "帧类型:",
                ["fv.max_rows"] = "最大行数:",
                ["fv.stopped"] = "已停止",
                // 3D viewport
                ["v3d.front"] = "正面",
                ["v3d.back"] = "背面",
                ["v3d.side"] = "侧面",
                ["v3d.reset"] = "复位",
                ["v3d.grid"] = "网格",
                ["v3d.hint"] = "左键拖动手指/旋转 · 滚轮缩放 · 双击复位",
                // Dialogs
                ["dlg.conn.title"] = "设备连接",
                ["dlg.conn.backend"] = "连接方式:",
                ["dlg.conn.model"] = "灵巧手型号:",
                ["dlg.conn.side"] = "仿真左右手:",
                ["dlg.conn.usb"] = "USB 通道:",
                ["dlg.conn.scan"] = "扫描",
                ["dlg.conn.iface"] = "CAN 接口:",
                ["dlg.conn.node"] = "Node ID:",
                ["dlg.conn.comm_btn"] = "通信设置...",
                ["dlg.conn.ok"] = "连接",
                ["dlg.conn.cancel"] = "取消",
                ["dlg.set.title"] = "系统设置",
                ["dlg.set.grp_local"] = "本机通信与日志",
                ["dlg.set.grp_drive"] = "驱动器通信与回零参数（在线写入）",
                ["dlg.set.grp_safety"] = "运动与安全",
                ["dlg.set.grp_ui"] = "外观与语言",
                ["dlg.set.baud"] = "本机波特率:",
                ["dlg.set.sp"] = "CANFD 采样点:",
                ["dlg.set.frame_log"] = "启用通信帧日志（CAN-FD 报文输出到运行日志）",
                ["dlg.set.drv_node"] = "驱动器 Node ID (P50.16):",
                ["dlg.set.drv_baud"] = "驱动器波特率 (P50.17/18):",
                ["dlg.set.home_cur"] = "回零电流 (P32.17):",
                ["dlg.set.read_drv"] = "读取驱动器",
                ["dlg.set.write_node"] = "写入节点号",
                ["dlg.set.write_baud"] = "写入波特率",
                ["dlg.set.apply_home_cur"] = "应用回零电流",
                ["dlg.set.safe_cur"] = "安全电流保护 (P40.32)",
                ["dlg.set.angle_conv"] = "四指连杆角度换算",
                ["dlg.set.lang"] = "界面语言:",
                ["dlg.set.theme"] = "界面主题:",
                ["dlg.set.ok"] = "确定",
                ["dlg.set.cancel"] = "取消",
                ["dlg.about.title"] = "关于 {app}",
                ["dlg.about.sub"] = "Roboparty 萝博派对 · DH116S 灵巧手上位机",
                ["dlg.about.ok"] = "确定",
                ["theme.modern_blue"] = "现代蓝",
                ["theme.modern_light"] = "浅色 (Light)",
                ["theme.modern_dark"] = "深色 (Dark)",
                // Vision Teleop
                ["grp.teleop"] = "视觉遥操",
                ["btn.vision_teleop"] = "视觉遥操",
                ["teleop.title"] = "视觉遥操模式（单手摄像头追踪）",
                ["teleop.camera"] = "摄像头:",
                ["teleop.refresh_cam"] = "刷新",
                ["teleop.no_camera"] = "未检测到摄像头",
                ["teleop.start"] = "开始追踪",
                ["teleop.stop"] = "停止追踪",
                ["teleop.mirror"] = "镜像画面",
                ["teleop.preset"] = "滤波:",
                ["teleop.preset.smooth"] = "稳健平滑",
                ["teleop.preset.balanced"] = "均衡响应",
                ["teleop.preset.fast"] = "快速跟随",
                ["teleop.exit"] = "退出视觉遥操",
                ["teleop.estop"] = "急停",
                ["teleop.badge.ready"] = "● 真机遥操就绪",
                ["teleop.badge.dryrun"] = "● 仿真预览就绪",
                ["teleop.badge.blocked"] = "▲ 安全门禁未就绪",
                ["teleop.placeholder.idle"] = "点击「开始追踪」开启本地/USB摄像头手部识别\n（v1 单手模式：左侧实时画面，右侧 3D 同步）",
                ["teleop.placeholder.no_backend"] = "视觉引擎未就绪：{reason}",
                ["teleop.status.tracking"] = "追踪中 | {fps:.1f} FPS | {hand}",
                ["teleop.status.no_hand"] = "未检测到手部 — 安全保持当前姿态 | {fps:.1f} FPS",
                ["teleop.status.idle"] = "待机（未开启追踪）",
                ["teleop.precheck.disconnected"] = "尚未连接设备：请连接真机或开启 DryRun 仿真预览后再启动追踪。",
                ["teleop.precheck.link_lost"] = "设备已失联：视觉遥操已锁定，请先恢复通信链路。",
                ["teleop.precheck.estop"] = "急停已激活：请确认安全后解除急停。",
                ["teleop.precheck.fault"] = "存在驱动报警：请先清除报警后再执行遥操。",
                ["teleop.precheck.not_enabled"] = "电机尚未使能：请点击右侧按钮安全使能并回零。",
                ["teleop.precheck.not_homed"] = "手部尚未完成回零：请先执行安全回零，防止视觉映射越界。",
                ["teleop.precheck.ota_active"] = "OTA 刷写进行中：已禁止视觉遥操控制。",
                ["teleop.act.connect_real"] = "连接真机...",
                ["teleop.act.connect_dryrun"] = "DryRun 仿真预览",
                ["teleop.act.recover_link"] = "一键重连",
                ["teleop.act.release_estop"] = "解除急停",
                ["teleop.act.clear_faults"] = "一键清报警",
                ["teleop.act.enable_home"] = "安全使能并回零",
            },
            ["en"] = new Dictionary<string, string>
            {
                // Window & Ribbon
                ["app.window_title"] = "RP Hand Studio v{ver} — DH116S Host",
                ["tab.main"] = "Main",
                ["tab.other"] = "Other",
                ["tab.expert"] = "Expert",
                ["grp.connect"] = "Connection",
                ["grp.drive"] = "Drive Control",
                ["grp.quick"] = "Quick Actions",
                ["grp.settings_fw"] = "Settings & OTA",
                ["grp.view"] = "View",
                ["grp.help"] = "Help",
                ["grp.params_bus"] = "Params & Bus",
                ["grp.diag_tools"] = "Diagnostics & Tools",
                ["btn.connect_setup"] = "Connect...",
                ["btn.sim_mode"] = "DryRun Sim",
                ["btn.enable"] = "Enable",
                ["btn.disable"] = "Disable",
                ["btn.home"] = "Home",
                ["btn.stop"] = "Stop",
                ["btn.clear_fault"] = "Clear Faults",
                ["btn.open_hand"] = "Open Hand",
                ["btn.half_grip"] = "Half Grip",
                ["btn.stop_motion"] = "Stop Motion",
                ["btn.settings"] = "Settings",
                ["btn.ota"] = "OTA Update",
                ["btn.panels"] = "Panels",
                ["btn.reset_layout"] = "Reset Layout",
                ["btn.about"] = "About",
                ["btn.params_sdo"] = "Drive Params / SDO",
                ["btn.resend_cfg"] = "Resend Config",
                ["btn.osc"] = "Oscilloscope",
                ["btn.frames"] = "Frame Viewer",
                ["btn.bus_health"] = "Bus Health",
                ["btn.export_bundle"] = "Export Support Bundle",
                ["btn.log"] = "Runtime Log",
                ["btn.import_urdf"] = "Import URDF",
                ["btn.connect_dev"] = "Connect",
                ["btn.disconnect_dev"] = "Disconnect",
                ["btn.disconnecting"] = "Disconnecting...",
                ["btn.estop"] = "E-STOP\n(ESC)",
                ["btn.estop_locked"] = "Release E-Stop\n(Locked)",
                // Docks
                ["dock.control"] = "Joint Control",
                ["dock.gestures"] = "Preset Gestures",
                ["dock.sequence"] = "Teach Sequence",
                ["dock.params"] = "Drive Params & SDO",
                ["dock.monitor"] = "Joint Monitor",
                ["dock.osc"] = "Oscilloscope",
                ["dock.frames"] = "Feedback Frame Viewer",
                ["dock.log"] = "Runtime Log",
                // Status bar
                ["st.disconnected"] = "● Disconnected",
                ["st.sim_online"] = "● DryRun Online",
                ["st.canfd_online"] = "● CAN-FD Online",
                ["st.link_lost"] = "▲ Link Lost (No Feedback)",
                ["st.disconnecting"] = "● Disconnecting...",
                ["st.reconnecting"] = "● Reconnecting...",
                ["st.no_alarm"] = "● No Fault",
                ["st.ok"] = "● OK",
                ["st.estop"] = "▲ E-STOP LOCKED",
                ["st.alarm_n"] = "▲ Fault ({n} axes)",
                ["st.alarm_link_lost"] = "▲ Link Lost",
                ["hand.left"] = "Left",
                ["hand.right"] = "Right",
                // Control panel
                ["ctrl.mode"] = "Mode:",
                ["ctrl.unit_count"] = "Counts",
                ["ctrl.unit_angle"] = "Angle (°)",
                ["ctrl.open"] = "Open",
                ["ctrl.half"] = "Half 50%",
                ["ctrl.sync"] = "Sync Actual",
                ["ctrl.speed_cur_box"] = "Speed & Current Limit",
                ["ctrl.speed"] = "Speed:",
                ["ctrl.current"] = "Current (mA):",
                ["ctrl.apply"] = "Apply",
                ["mode.0"] = "Position",
                ["mode.1"] = "Velocity",
                ["mode.2"] = "Torque",
                ["mode.3"] = "Pos + Vel",
                ["mode.4"] = "Pos + Torque",
                ["mode.5"] = "Vel + Torque",
                // Monitor table
                ["mon.col.joint"] = "Joint",
                ["mon.col.pos"] = "Position",
                ["mon.col.angle"] = "Angle (°)",
                ["mon.col.vel"] = "Velocity",
                ["mon.col.cur"] = "Current (mA)",
                ["mon.col.state"] = "State",
                ["mon.col.alarm"] = "Alarm",
                // Oscilloscope
                ["osc.channel"] = "Channel:",
                ["osc.metric.pos"] = "Position (0~10000)",
                ["osc.metric.ang"] = "Angle (°)",
                ["osc.metric.cur"] = "Current (mA)",
                ["osc.metric.vel"] = "Velocity",
                ["osc.pause"] = "Pause",
                ["osc.resume"] = "Resume",
                ["osc.clear"] = "Clear",
                ["osc.export"] = "Export CSV",
                ["osc.axis_time"] = "Time",
                // Gesture / Sequence / Log / Frames
                ["gest.title"] = "Preset Gestures",
                ["gest.loop"] = "Loop",
                ["gest.stop"] = "Stop Gesture",
                ["log.filter"] = "Level:",
                ["log.autoscroll"] = "Auto-scroll",
                ["log.clear"] = "Clear",
                ["log.export"] = "Export",
                ["fv.start"] = "Start",
                ["fv.stop"] = "Stop",
                ["fv.clear"] = "Clear",
                ["fv.export"] = "Export...",
                ["fv.copy"] = "Copy",
                ["fv.autoscroll"] = "Auto-scroll",
                ["fv.type"] = "Type:",
                ["fv.max_rows"] = "Max Rows:",
                ["fv.stopped"] = "Stopped",
                // 3D viewport
                ["v3d.front"] = "Front",
                ["v3d.back"] = "Back",
                ["v3d.side"] = "Side",
                ["v3d.reset"] = "Reset",
                ["v3d.grid"] = "Grid",
                ["v3d.hint"] = "Left drag finger/orbit · Wheel zoom · Double-click reset",
                // Dialogs
                ["dlg.conn.title"] = "Connect Device",
                ["dlg.conn.backend"] = "Backend:",
                ["dlg.conn.model"] = "Hand Model:",
                ["dlg.conn.side"] = "Sim Hand Side:",
                ["dlg.conn.usb"] = "USB Channel:",
                ["dlg.conn.scan"] = "Scan",
                ["dlg.conn.iface"] = "CAN Interface:",
                ["dlg.conn.node"] = "Node ID:",
                ["dlg.conn.comm_btn"] = "Comm Settings...",
                ["dlg.conn.ok"] = "Connect",
                ["dlg.conn.cancel"] = "Cancel",
                ["dlg.set.title"] = "System Settings",
                ["dlg.set.grp_local"] = "Local CAN-FD & Logging",
                ["dlg.set.grp_drive"] = "Drive Bus & Homing Params (Online Write)",
                ["dlg.set.grp_safety"] = "Motion & Safety",
                ["dlg.set.grp_ui"] = "Appearance & Language",
                ["dlg.set.baud"] = "Local Bitrate:",
                ["dlg.set.sp"] = "Sample Point:",
                ["dlg.set.frame_log"] = "Enable CAN-FD frame logging in Runtime Log",
                ["dlg.set.drv_node"] = "Drive Node ID (P50.16):",
                ["dlg.set.drv_baud"] = "Drive Bitrate (P50.17/18):",
                ["dlg.set.home_cur"] = "Homing Current (P32.17):",
                ["dlg.set.read_drv"] = "Read Drive",
                ["dlg.set.write_node"] = "Write Node ID",
                ["dlg.set.write_baud"] = "Write Bitrate",
                ["dlg.set.apply_home_cur"] = "Apply Homing Current",
                ["dlg.set.safe_cur"] = "Safe Current Protection (P40.32)",
                ["dlg.set.angle_conv"] = "4-Finger Linkage Angle Conversion",
                ["dlg.set.lang"] = "Language:",
                ["dlg.set.theme"] = "Theme:",
                ["dlg.set.ok"] = "OK",
                ["dlg.set.cancel"] = "Cancel",
                ["dlg.about.title"] = "About {app}",
                ["dlg.about.sub"] = "Roboparty · DH116S Dexterous Hand Host",
                ["dlg.about.ok"] = "OK",
                ["theme.modern_blue"] = "Modern Blue",
                ["theme.modern_light"] = "Modern Light",
                ["theme.modern_dark"] = "Modern Dark",
                // Vision Teleop
                ["grp.teleop"] = "Vision Teleop",
                ["btn.vision_teleop"] = "Vision Teleop",
                ["teleop.title"] = "Vision Teleop (Single-Hand Camera)",
                ["teleop.camera"] = "Camera:",
                ["teleop.refresh_cam"] = "Refresh",
                ["teleop.no_camera"] = "No camera found",
                ["teleop.start"] = "Start Tracking",
                ["teleop.stop"] = "Stop Tracking",
                ["teleop.mirror"] = "Mirror",
                ["teleop.preset"] = "Filter:",
                ["teleop.preset.smooth"] = "Smooth",
                ["teleop.preset.balanced"] = "Balanced",
                ["teleop.preset.fast"] = "Fast",
                ["teleop.exit"] = "Exit Teleop",
                ["teleop.estop"] = "E-Stop",
                ["teleop.badge.ready"] = "● Hardware Ready",
                ["teleop.badge.dryrun"] = "● DryRun Ready",
                ["teleop.badge.blocked"] = "▲ Safety Gate Blocked",
                ["teleop.placeholder.idle"] = "Click 'Start Tracking' to open local/USB camera\n(v1 Single-Hand: Camera left, live 3D right)",
                ["teleop.placeholder.no_backend"] = "Vision backend unavailable: {reason}",
                ["teleop.status.tracking"] = "Tracking | {fps:.1f} FPS | {hand}",
                ["teleop.status.no_hand"] = "No hand detected — holding pose safely | {fps:.1f} FPS",
                ["teleop.status.idle"] = "Idle (tracking stopped)",
                ["teleop.precheck.disconnected"] = "Not connected: connect real hardware or start DryRun preview first.",
                ["teleop.precheck.link_lost"] = "Device link lost: teleop locked until link recovers.",
                ["teleop.precheck.estop"] = "E-Stop active: verify safety and release E-Stop first.",
                ["teleop.precheck.fault"] = "Active drive fault detected: clear faults first.",
                ["teleop.precheck.not_enabled"] = "Motors not enabled: click to safely enable & home.",
                ["teleop.precheck.not_homed"] = "Hand not homed: home all axes before vision teleop.",
                ["teleop.precheck.ota_active"] = "OTA in progress: teleop blocked.",
                ["teleop.act.connect_real"] = "Connect Device...",
                ["teleop.act.connect_dryrun"] = "DryRun Preview",
                ["teleop.act.recover_link"] = "Reconnect",
                ["teleop.act.release_estop"] = "Release E-Stop",
                ["teleop.act.clear_faults"] = "Clear Faults",
                ["teleop.act.enable_home"] = "Safe Enable & Home",
            },
        };
}
