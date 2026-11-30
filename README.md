# USB Serial Tray

> 0.5.0：移除全部 WMI（Win32_PnPEntity 全量枚举 ~3.3s/次、WITHIN 1 事件订阅长期占用 WmiPrvSE）。改为 USB Hub 设备事件（RegisterDeviceNotification）+ 三态状态机（Active/Probing/Idle），静默期零轮询。实测 20s 空闲 CPU ≈ 109ms。

> 0.3.2：串口存在检测改为 usbipd list（bind 后设备不再出现在 Windows PnP，之前的判断必然误报“消失”）；修复 PowerShell 辅助命令换行错误；恢复时依次尝试链上所有 Hub。`n> 0.3.1：修复串口消失时无法恢复（缓存父 Hub 链）、冷却结束后不再重试、WMI 查询失败被误判为掉线。

Windows 托盘小工具，替代 `Zed-DSH.bat` 中与串口相关的部分：

- 列出 `usbipd-win` 设备并一键 **share / unshare**（bind/unbind）；
- 监控 CH342 串口（`/dev/ttyACM*` 对应的 Windows 侧 `VID_1A86:55D2`），板子重启后 Hub 未重新枚举时，自动 **重置父级 USB Hub** 强制重新识别；
- 关闭窗口折叠到系统托盘，右键菜单可退出；
- 检测间隔、去抖、重试次数、冷却时间均可配置；\n- WMI 事件驱动（设备消失/出现立即唤醒检查）+ 定时轮询兜底；\n- 串口恢复后可选通过 SSH 在远端执行 serial.sh ensure 重新挂载；\n- 可选开机启动（HKCU Run）。

## 运行

需要 **管理员权限**（usbipd bind/unbind 与 PnP 重置都需要）。双击 `UsbSerialTray.exe` 会弹 UAC。

开发运行：

```powershell
dotnet run
```

发布单文件：

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

## 配置

`%APPDATA%\UsbSerialTray\config.json`

| 字段 | 默认 | 含义 |
|---|---|---|
| `IntervalSeconds` | 2 | 串口检测间隔 |
| `DebounceSeconds` | 5 | 串口消失后等待多久再尝试恢复 |
| `MaxRetries` | 3 | 一次掉线最多重置次数 |
| `SettleSeconds` | 8 | 重置后等待重新枚举的时间 |
| `CooldownSeconds` | 300 | 多次失败后的冷却 |
| `AutoRecover` | true | 是否自动恢复 |
| `HubOverride` | [] | 自动探测失败时手工指定的 Hub 实例 ID |

日志：`%APPDATA%\UsbSerialTray\app.log`

## 工作原理

1. 启动后每 `IntervalSeconds` 查询 `Win32_PnPEntity` 中是否存在 `USB\VID_1A86&PID_55D2*`；
2. 缺失超过 `DebounceSeconds` 后，沿 `DEVPKEY_Device_Parent` 找到第一个仍存在的父级 Hub；
3. `Disable-PnpDevice` → 2s → `Enable-PnpDevice`，强制下游重新枚举；
4. 等待 `SettleSeconds` 后复查，成功则继续监控，失败按 `MaxRetries` 重试，随后进入冷却。

## 已知限制

- 若整条 USB Hub 链随板子一起掉电（Hub 被板子供电），软件无法恢复，需要带电 Hub 或可控电源；
- 重置 Hub 会短暂影响挂在该 Hub 上的其它设备；
- 远端（Ubuntu）侧的 `usbip attach` 仍由 `serial-console` skill 的 `serial.sh ensure` 负责，本工具只处理 Windows 侧。
