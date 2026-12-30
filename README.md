# PPPoEGuard

A lightweight Windows tray app that restores dropped PPPoE connections or takes over after a third-party dialer exits. It uses credentials saved by Windows and never initiates your first connection.

## 定位与解决的问题

第三方拨号客户端意外退出后，原来的宽带连接可能随之断开。即使只用 Windows 自带的宽带连接，也可能遇到链路中断（829）或远端关闭（629）。PPPoEGuard 在托盘里监听这些断线事件，等网络条件合适后，调用 Windows 原生 PPPoE 连接恢复上网。

**首次拨号由你完成。** 守护程序必须先观察到受监控的连接在线，才会处理后续断线。登录时自动启动程序不会直接拨号。仅网页打不开、代理故障或 DNS 异常，但 PPPoE 仍在线时，也不会触发重拨。

## 核心特性与安全边界

- **不读取明文密码，不记录账号或密码**。PPPoEGuard 通过 Windows RAS API 获取系统已保存的凭据句柄，交给 `RasDialW` 拨号。程序不会要求你输入密码，也不解析明文密码，不在日志或界面中记录账号或密码。程序不修改第三方客户端。
- **按断线原因决定是否接管**。默认给你 15 秒取消，自动拨号之间至少间隔 120 秒。主动断开 Windows 目标连接后保持离线。
- **唤醒后再恢复**。待机或锁屏期间符合条件的断线可保留最多 12 小时，等解锁且网卡就绪后再倒计时。
- **保护其他网络连接**。检查拨号进程、有线网卡和其他网络路由，自动识别时忽略无默认网关的常见虚拟网卡。多网卡、VPN 或代理环境下，请核对实际出口。允许 Wi-Fi 共存只放宽 Wi-Fi 检查。
- **单文件运行**。约 60 KB，使用 Windows 自带的 .NET Framework 和系统 API，无第三方运行依赖。普通用户即可编译、运行和设置登录自启。关窗口默认收至托盘，右键选择「退出守护」才会停止。
- **本地脱敏日志**。默认写入程序旁的 `logs\pppoeguard.log`，超过 256 KiB 后轮转，保留一份 `pppoeguard.log.1`。仅记录状态事件，不记录账号、密码、IP 或 MAC 地址。可用 `--no-log` 关闭。

## 快速上手

1. 在 Windows 中为**当前用户**创建宽带（PPPoE）连接，勾选记住密码。先手动拨通一次，确认 Windows 能独立连接。
2. 下载已编译的 `PPPoEGuard.exe` 或从源码编译。将程序放在当前用户可写的固定目录，方便保存配置和日志。
3. 从 [通用模板](config/pppoeguard.example.ini) 或 [Dr.COM 模板](config/pppoeguard.drcom.example.ini) 复制一份到程序旁，改名为 `pppoeguard.ini`。核对连接名和网卡名。
4. 启动程序。确认它观察到在线连接后，即可收至托盘。若当前离线，请先手动连接。

在源码根目录打开 Windows PowerShell，可用以下命令编译、首次复制通用模板并启动。已有配置时请保留原文件。

```powershell
.\scripts\build.ps1
if (-not (Test-Path -LiteralPath .\dist\pppoeguard.ini)) {
    Copy-Item .\config\pppoeguard.example.ini .\dist\pppoeguard.ini
}
.\dist\PPPoEGuard.exe
```

### 登录自启

运行以下命令可在当前用户的「启动」目录创建 `PPPoEGuard.lnk`。默认指向仓库下的 `dist\PPPoEGuard.exe`，启动参数为 `--tray`。移动程序后请重新运行安装命令。

```powershell
.\scripts\install-startup.ps1
```

程序放在其他位置时，可指定路径和参数。例如，以下命令使用当前用户本地应用目录中的程序。

```powershell
.\scripts\install-startup.ps1 -ExePath "$env:LOCALAPPDATA\PPPoEGuard\PPPoEGuard.exe" -Args "--tray --no-log"
```

取消自启只删除快捷方式，不会退出当前实例或删除配置。

```powershell
.\scripts\install-startup.ps1 -Uninstall
```

## 配置与命令行参数

默认读取可执行文件同目录的 `pppoeguard.ini`。使用 UTF-8 编码，每行一个 `key=value`，注释行以 `#` 或 `;` 开头。命令行参数优先于配置文件。

| 配置键 | 默认值 | 命令行覆盖 | 含义 |
| --- | --- | --- | --- |
| `PrimaryEntry` | 空 | `--primary <name>` | 第三方主连接名。留空仅守护目标宽带 |
| `FallbackEntry` | 空 | `--fallback <name>` | Windows 目标宽带名。留空时仅在有唯一有效 PPPoE 连接时自动选择 |
| `Adapter` | 空 | `--adapter <name>` | 有线网卡名称或描述的子串。留空时自动选择唯一活动的物理有线网卡 |
| `ClientProcesses` | 空 | `--clients <csv>` | 等待退出的进程名，以英文逗号分隔，省略 `.exe`。始终检查 `rasdial` 和 `rasphone` |
| `CountdownSeconds` | `15` | `--countdown <sec>` | 可取消倒计时，3–120 秒 |
| `CooldownSeconds` | `120` | `--cooldown <sec>` | 两次自动重拨的最短间隔，30–3600 秒 |
| `AllowWifi` | `false` | `--with-wifi` / `--no-wifi` | 同时连接 Wi-Fi 时是否允许恢复有线 PPPoE |
| `RecoverOnUnlock` | `true` | `--recover-on-unlock` / `--no-recover-on-unlock` | 是否在唤醒解锁且网卡就绪后恢复 |
| `MinimizeToTrayOnClose` | `true` | `--close-exits` | 默认关闭窗口时收至托盘，使用此参数则直接退出 |
| `LogEnabled` | `true` | `--no-log` | 默认记录日志，使用此参数则关闭 |

| 其他命令行参数 | 用途 |
| --- | --- |
| `--config <path>` | 指定 INI 文件路径。路径含空格时请加双引号 |
| `--tray` | 启动时直接收至系统托盘 |
| `--help` / `-h` | 显示帮助 |

目标连接必须存在于当前用户的 `%APPDATA%\Microsoft\Network\Connections\Pbk\rasphone.pbk` 中。程序按 `Type=5` 和 `DEVICE=PPPoE` 校验连接类型，不从电话簿读取密码。若存在多个有效条目，请显式填写 `FallbackEntry`。

## 常见场景预设

### Dr.COM 掉线后由 Windows 宽带接管

使用 [Dr.COM 模板](config/pppoeguard.drcom.example.ini)。示例中 `Dr.COM` 是客户端建立的主连接，`drcom` 是另行创建的 Windows 宽带。请按实际名称调整，并确认需要等待退出的进程。此模板允许 Wi-Fi 共存。

```ini
PrimaryEntry=Dr.COM
FallbackEntry=drcom
ClientProcesses=DrMain,DrClient,DrUpdateClient
AllowWifi=true
```

主连接断开码 631 也会进入接管流程。Windows 无法仅凭该码区分意外退出与主动关闭第三方客户端。若准备下线，请先退出守护，或在倒计时期间取消。

### 纯 Windows 原生 PPPoE 掉线守护

使用 [通用模板](config/pppoeguard.example.ini)，将 `MyPPPoE` 替换成自己的宽带连接名。只有一个有效连接时也可以留空。手动断开目标连接（631）后不会自动重拨。

```ini
PrimaryEntry=
FallbackEntry=MyPPPoE
ClientProcesses=
AllowWifi=false
```

## 工作原理与状态机

程序监听 Windows 应用程序日志中的 `RasClient` 事件 20226，结合连接名称和断开原因作出判断。

| 连接 | 原因码 | 处理 |
| --- | --- | --- |
| 主连接 | 631（客户端断开）、829（链路故障）、629（远端关闭） | 检查能否用目标宽带接管 |
| 目标宽带 | 829、629 | 检查能否恢复该连接 |
| 目标宽带 | 631（主动断开） | 保持离线 |
| 两者 | 830（注销）、831（用户切换）、832 / 833（休眠或挂起）、834（连接管理服务停止）及其他未列出的原因 | 跳过 |

```text
等待观察到在线连接
  └─ 收到对应连接的断开事件
       ├─ 原因不符合 → 不拨号
       └─ 原因符合 → 检查会话、网卡、路由、拨号进程和冷却时间
                       ├─ 锁屏或待机 → 按配置等待解锁和网络就绪
                       └─ 条件满足 → 开始倒计时
                                      ├─ 用户取消 → 不拨号
                                      └─ 到期且条件仍满足 → RasDialW 拨目标宽带
```

唤醒恢复只适用于符合触发条件的断线。单独唤醒电脑或收到 832、833 事件不会启动拨号。

## 源码编译与测试

在 Windows PowerShell 5.1 下，从仓库根目录运行以下命令。

```powershell
.\scripts\build.ps1
```

脚本优先使用 .NET Framework 4.x 的 64 位 `csc.exe`，找不到时尝试 32 位编译器。若存在 `tests\Verify.cs`，先编译并运行测试，失败时停止。无论成功或失败，脚本都会清理本次生成的临时测试程序。测试通过后生成 `dist\PPPoEGuard.exe` 并输出文件大小与 SHA256。无需安装 Visual Studio。

`-OutDir` 可指定输出目录，相对路径以仓库根目录为基准。`-SkipTests` 可显式跳过测试。

```powershell
.\scripts\build.ps1 -OutDir dist\local -SkipTests
```

## 开源协议

采用 [MIT License](LICENSE)。
