Status: final stable release v0.9.0 — the project is concluded; downloads and forks remain welcome.
状态：最终稳定版 v0.9.0 —— 项目已收官；欢迎继续下载与 fork。

# AkiSpace — Desktop Clone

[![Website](https://img.shields.io/badge/site-akiromusic.github.io-6D82FF)](https://akiromusic.github.io/AkiSpace/)
Create a second independent desktop session ("Desktop Clone") on a single Windows machine. Run full-screen apps/games/automation in the clone while your main desktop keeps working normally.

**Architecture**: Windows **Multi-session RDP** (unlocked via RDP Wrapper/TermWrap) + embedded MSTSC ActiveX viewer + cross-session input forwarding. Supports two connection modes:
- **Standard RDP**: Uses a separate local account (e.g., AkiSpaceUser) over 127.0.0.1 to establish a second RDP interactive session
- **Child Session**: Uses the current account to create a Windows child session, identical to BetterGI's desktop clone technique

![AkiSpace main window — Aurora Glass dark theme](docs/screenshot-main.png)

📖 **Technical Notes / 技术文档**: [TECHNICAL.md](TECHNICAL.md) — architecture, IPC protocol, input pipeline, security model / 架构、IPC 协议、输入管线、安全模型

---

## Features

- **One-click Clone**: Click "Connect" or press `Ctrl+Shift+D` to instantly connect; embedded window shows the clone desktop live
- **One-click Clone Screenshot**: Toolbar button, tray item or `Ctrl+Shift+S` captures the clone desktop straight to the host clipboard (Bitmap + PNG formats; paste into Paint, Office or chat apps)
- **Aurora Glass UI**: WPF frontend with four switchable color packs — Aurora Dusk & Amber Afterglow (dark), Mint Fresh & Pearl Blush (light) — live preview in Settings; animated aurora backdrop, liquid-glass cards, smooth scrolling, status dots and toast feedback
- **Bilingual UI (EN / 中文)**: The entire interface — windows, dialogs, tray menu, status line, messages, even the elevated fix console — switches between English (default) and Chinese with **one click on the toolbar's globe button** (top-right; applies and remembers immediately) or via Settings → Appearance; the choice persists
- **Dual Connection Modes**: Switch between "Standard RDP" (separate account) and "Child Session" (BetterGI-style, same user) in Settings
- **System Tray**: Minimize to tray; double-click tray icon to restore; right-click menu for connect/screenshot/show/quit
- **Global Hotkeys**:
  - `Ctrl+Shift+D`: Toggle connect/disconnect
  - `Ctrl+Alt+Space`: Show/restore main window
  - `Ctrl+Shift+S`: Capture clone screen to clipboard
- **Game Mouse Mode** *(standard-RDP mode only)*: Capture host relative mouse motion → forward to clone session; auto clip & hide cursor. Driven by the paired replay agent (`--agent`), which AkiSpace auto-launches inside the clone session on connect. **Hidden in child-session mode.**
- **Alt Release**: Hold Alt to temporarily release cursor back to host desktop
- **Launch in Clone**: Launch programs inside the clone session via Task Scheduler with admin rights
- **Environment Check/Repair**: One-click detection & repair for RDP status, multi-session, RDP Wrapper, StartRCM, firewall, TermService, etc. A **mode-aware verdict** states plainly which clone modes work on your machine (Home editions: child sessions out of the box, standard RDP needs the unlock layer), and standard RDP can be unlocked with **one click — AkiSpace downloads the pinned `sergiye/rdpWrapper` build from its official GitHub release, verifies the SHA-256 recorded at pin time, and runs the installer elevated (one UAC prompt; it also handles TermService restart and the Defender exclusion)**
- **Performance Monitor**: Status bar shows real-time **system-wide** CPU & memory usage (Task-Manager comparable: GetSystemTimes delta + GlobalMemoryStatusEx)
- **Settings Persistence**: `%APPDATA%\AkiSpace\settings.json` (resolution, port, clone account, color pack, language, smart scaling, hotkeys, etc.)

---

## Requirements

- Windows 10/11 (**Home edition requires RDP Wrapper** — see below)
- .NET 10 Desktop Runtime (or .NET 10 SDK installed)
- Admin rights only for "One-click Fix" (manifest is `asInvoker`; UAC elevation on demand for registry/firewall/service ops)
- **One local account with password** for clone session (RDP forbids password-less remote logon)

---

## Quick Start

1. **Build**:
   ```
   dotnet build src/AkiSpace/AkiSpace.csproj
   ```
   Output: `src/AkiSpace/bin/Debug/net10.0-windows/AkiSpace.exe`

2. **Unlock Multi-Session (Home edition required)**: See below.

3. **Create Clone Account** (Standard RDP mode needs a password-protected local account; Child Session doesn't):
   ```powershell
   net user AkiSpaceUser <your-password> /add
   net localgroup Administrators AkiSpaceUser /add
   ```
   Then enter this username/password in AkiSpace Settings.

   > ⚠️ The clone session is **not a security sandbox**: programs in it run elevated (Task Scheduler `RunLevel=Highest`) and the account is an administrator. Only run software you trust in the clone.

4. **Connect**: Click "Connect" or press `Ctrl+Shift+D` → embedded window shows clone desktop → click "Launch Program" to run apps in the clone. (Game Mouse button is hidden in child-session mode.)

5. **Quick Actions**:
   - Minimize → auto-hides to tray
   - Double-click tray icon → restore window
   - Right-click tray → Connect/Disconnect/Quit
   - `Ctrl+Shift+D` → toggle connect/disconnect anywhere

---

## Unlock Multi-Session (Home Edition / RDP Disabled)

Windows Home lacks RDP host & multi-session support. AkiSpace's "One-Click Fix" handles registry/service/firewall, and Env Check's **One-Click Install** downloads and installs the RDP unlock layer for you (SHA-256-verified official build, one UAC prompt). The manual steps below are the fallback if you prefer to control the source yourself:

### 1. Download RDP Wrapper

Original `stascorp/rdpwrap` is unmaintained. Use active community forks:

- **sergiye/rdpWrapper** (C#, recommended, doesn't patch termsrv.dll): https://github.com/sergiye/rdpWrapper
- or **sebaxakerhtc/rdpwrap** (Delphi fork + latest rdpwrap.ini): https://github.com/sebaxakerhtc/rdpwrap

> **Critical**: **rdpwrap.ini MUST match your termsrv.dll version**. AkiSpace's env check shows current version (e.g., `10.0.26100.8875` — note OS reports 26200 but termsrv.dll is 26100.x family). Find matching `[10.0.26100.xxxx]` section in the repo's `rdpwrap.ini`.

### 2. Install

Run as Admin: `rdpWrapper.exe -install` (sergiye version, uses TermWrap, Windows Update immune). Verify `TermService` `ServiceDll` points to `C:\Program Files\RDP Wrapper\TermWrap.dll`.

### 3. Apply Registry Settings

In AkiSpace: "Environment Check/Repair" → "One-Click Fix", or manually:

```powershell
# Enable RDP
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name 'fDenyTSConnections' -Value 0 -Type DWord
# Allow Multi-Session
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name 'fSingleSessionPerUser' -Value 0 -Type DWord
# Home Edition Fix: Enable RCM (else RDP listener won't create)
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' -Name 'StartRCM' -Value 1 -Type DWord
# Restart Service
Restart-Service TermService -Force
```

### 4. Verify

Back in AkiSpace → "Environment Check/Repair" → "Recheck". All should show ✓:
- RDP Enabled
- Multi-Session Allowed
- Multi-Session Unlock (TermWrap/rdpwrap)
- StartRCM
- RDP Listener Port

---

## Security Notes

AkiSpace's "One-Click Fix" manages **two app-owned inbound block rules** (TCP and UDP) on the RDP port. Windows Firewall never inspects loopback (`127.0.0.1`/`::1`) traffic — it is permitted at a higher WFP sub-layer — so an "allow 127.0.0.1" rule would be a no-op. Instead the fix adds block rules with `remoteip=any`, which stop every genuine remote client while loopback RDP keeps working via the firewall's loopback bypass. Block rules take precedence over allow rules, so Windows' built-in RDP rules do not need to be deleted (their localized display names are also unreliable to match). Before enabling/restarting the listener, the repair verifies the exact rule attributes and that the firewall is enabled for every profile; if that boundary cannot be established, later steps are skipped. Both Standard RDP and Child Session use this port.

Other security defaults:
- **Clone password at rest** is DPAPI-encrypted (`DataProtectionScope.CurrentUser`). If the blob cannot be decrypted (different user/machine, corruption), the app keeps the ciphertext on disk but treats the credential as unavailable and re-prompts on the next Standard-RDP connect — it never sends the blob as a password. There is no built-in default password.
- **`AuthenticationLevel=2`** (AttemptAuthentication) on the local RDP connection: localhost cert mismatch is logged/warned instead of silently skipped. A one-time cert warning may appear on first connect.
- **One-Click Fix** now only disables the RDP Wrapper TermWrap hook when the user is in **child-session mode** (or ticks the explicit override). Standard-RDP-on-Home users no longer have their multi-session unlock silently stripped.

```powershell
# Optional belt-and-suspenders: confirm the app-owned TCP/UDP block rules exist
Get-NetFirewallRule | Where-Object {$_.DisplayName -like "AkiSpace*"} | Format-Table Name, DisplayName, Direction, Action
```

> ⚠️ **Windows Update Risk**: Though TermWrap doesn't patch termsrv.dll directly, major updates may still affect compatibility. Re-run Environment Check after updates.

---

## Architecture

```
Main Desktop (Session 1, Your Account)         Clone Session (Session 2, AkiSpaceUser)
  ┌───────────────────────────────┐                 ┌───────────────────────────┐
  │ AkiSpace Main Window          │                 │  Target App  Fullscreen/  │
  │  ├─ RdpActiveXHost            │                 │                           │
  │  │   (MsRdpClient11 Embed)    │◄─RDP 127.0.0.1 ►│  Independent Desktop      │
  │  ├─ RawInputMonitor (STA)     │                 │                           │
  │  │   └─ WM_INPUT Relative     │                 │  Mouse Replay (SendInput) │
  │  └─ MouseForwarder            │                 │  (--agent)                │
  │      └─ Accumulate+10ms Batch │ ──Named Pipe──► │                           │
  │      └─ ClipCursor+Hide       │                 │                           │
  │      └─ Alt Release           │                 │                           │
  └───────────────────────────────┘                 └───────────────────────────┘
```

| Component | File | Responsibility |
|-----------|------|----------------|
| Session Mgmt | `Native/WtsApi.cs` | WTS session query/listen status |
| Input Interop | `Native/User32.cs` | Raw Input, SendInput, ClipCursor, GUI thread info |
| RDP Viewer | `Controls/RdpActiveXHost.cs` | AxHost wraps MsRdpClient11, dual-mode connect (StdRDP/ChildSession), retry logic |
| IPC | `Ipc/Pipes.cs`, `Ipc/IpcProtocol.cs` | Named Pipes + Binary Frame Protocol |
| Mouse Capture | `Input/RawInputMonitor.cs` | Dedicated STA thread, RIDEV_INPUTSINK |
| Mouse Forward | `Input/MouseForwarder.cs` | Accumulate/direction-reverse flush/10ms batch/Alt release |
| Cursor Mgmt | `Input/CursorCapture.cs` | ClipCursor + ShowCursor(false) paired restore |
| Elevated Launch | `Services/ProcessLauncher.cs` | Task Scheduler COM (TASK_RUN_USE_SESSION_ID) |
| Env Check | `Services/EnvironmentVerifier.cs` | 11 prerequisite checks/fixes |

---

## Known Limitations

- **GPU Rendering**: 3D apps in RDP use WARP software rasterization (RDP doesn't support GPU passthrough). High-end 3D games unsuitable; "force-fullscreen ordinary apps/automation" works fine.
- **First Login**: Standard RDP mode: new account first connect shows Windows OOBE — complete in clone session (keystrokes forwarded). Child Session: no such issue.
- **Relative Mouse**: Only when clone window focused & Alt not held; RDP lacks relative mouse, forwarding is custom pipe.
- **Anti-Cheat**: Some games detect multi-session or RDP environments.
- **Child Session Compatibility**: Depends on Windows version & RDP Wrapper state; some configs unsupported. Fall back to Standard RDP mode if issues.

---

## Development

```
AkiSpace.slnx
src/AkiSpace/          Main App (WPF + WinForms interop, net10.0-windows)
  Native/              P/Invoke + COM Interfaces
  Services/            Session Mgmt/Settings/Env Check/Process Launch
  Ipc/                 Named Pipes + Binary Frame Protocol
  Input/               Mouse/Keyboard/Cursor
  App/                 Connect Orchestration/Tray/Hotkeys
  Controls/            RDP ActiveX Host
  Ui/                  WPF Windows + Theme
tools/AkiSpace.SelfTest/   Self-Test (Protocol/Settings/Env Check/UI Smoke/E2E Connect)
```

Run Self-Test: `dotnet run --project tools/AkiSpace.SelfTest`

---

## 中文版

---

# AkiSpace — 桌面分身

在同一台 Windows 电脑上创建第二个独立会话（桌面），在其中运行全屏程序与自动化脚本，主桌面继续正常工作。

**架构**：Windows **多会话 RDP**（经 RDP Wrapper/TermWrap 解锁家庭版限制）+ 内嵌 MSTSC ActiveX 查看器 + 跨会话输入转发。支持两种连接模式：
- **标准 RDP**：用独立本地账户（如 AkiSpaceUser）通过 127.0.0.1 建立第二个 RDP 交互会话
- **子会话（ChildSession）**：用当前账户创建 Windows 子会话，与 BetterGI 桌面分身效果相同

![AkiSpace 主窗口 — Aurora Glass 深色主题](docs/screenshot-main.png)

📖 **技术文档 / Technical Notes**: [TECHNICAL.md](TECHNICAL.md)——架构、IPC 协议、输入管线、安全模型

---

## 功能

- **一键连接分身**：点击「连接」或按 `Ctrl+Shift+D` 立即连接，内嵌窗口实时显示分身桌面
- **一键截屏分身**：工具栏按钮、托盘菜单或 `Ctrl+Shift+S` 把分身桌面直接截取到主系统剪贴板（同时含 Bitmap 与 PNG 两种格式，可粘贴到画图、Office 或聊天工具）
- **Aurora Glass 界面**：WPF 前端，四套可切换配色包——极光暮色 / 琥珀霞光（深色）、薄荷清新 / 珍珠雾粉（浅色），设置内即时预览；极光动效背景、液态玻璃卡片、平滑滚动、状态指示点与 Toast 反馈
- **中英双语界面**：整个界面——窗口、对话框、托盘菜单、状态栏、提示信息乃至管理员修复控制台——**主窗口工具栏右上角地球按钮一键切换**（点击即生效并记住），也可在「设置 → 外观」中切换；选择持久化
- **双连接模式**：支持「标准 RDP」（独立账户）和「子会话」（BetterGI 同款，当前账户）两种模式，在设置中切换
- **系统托盘**：最小化到系统托盘，双击托盘图标快速恢复，右键菜单支持连接/截屏/显示/退出
- **全局热键**：
  - `Ctrl+Shift+D`：切换连接/断开分身
  - `Ctrl+Alt+Space`：显示/恢复主窗口
  - `Ctrl+Shift+S`：截取分身画面到剪贴板
- **游戏鼠标模式**（仅标准 RDP 模式）：捕获主桌面相对鼠标移动 → 转发到分身会话，光标自动裁剪/隐藏。由配对的回放 Agent（`--agent`）驱动，AkiSpace 在连接时会自动在分身会话中启动该 Agent。**子会话模式下隐藏该按钮。**
- **Alt 键释放**：按住 Alt 临时释放光标，回到主桌面操作
- **在分身中启动**：通过 Task Scheduler 以管理员权限在分身会话中启动程序
- **环境检查/修复**：一键检测 RDP 状态、多会话、RDP Wrapper、StartRCM、防火墙、TermService 等前置条件；**模式感知结论**直接告诉你本机哪些分身模式可用（家庭版：子会话开箱即用，标准 RDP 需解锁层），并支持标准 RDP **一键解锁——自动从 sergiye/rdpWrapper 官方 GitHub 发布下载钉定版本、按发布时记录的 SHA-256 校验后提权安装（一次 UAC 授权；TermService 重启与 Defender 排除由安装器自动处理）**
- **性能监控**：状态栏实时显示**系统级** CPU 占用与内存使用（与任务管理器同口径：GetSystemTimes 增量 + GlobalMemoryStatusEx）
- **设置持久化**：`%APPDATA%\AkiSpace\settings.json`（分辨率、端口、分身账户、配色包、界面语言、智能缩放、热键等）

---

## 系统要求

- Windows 10/11（**家庭版需要 RDP Wrapper 解锁**，见下文）
- .NET 10 Desktop Runtime（或已安装 .NET 10 SDK）
- 管理员权限仅在「一键修复」时需要（应用清单为 `asInvoker`，点击修复时通过 UAC 动态提权执行注册表/防火墙/服务操作）
- **一个带密码的本地账户**用于分身会话（RDP 不允许无密码账户远程登录）

---

## 快速开始

1. **构建**：
   ```
   dotnet build src/AkiSpace/AkiSpace.csproj
   ```
   产物：`src/AkiSpace/bin/Debug/net10.0-windows/AkiSpace.exe`

2. **解锁多会话（家庭版必需）**：见下节。

3. **创建分身账户**（标准 RDP 模式需要带密码的本地账户，子会话模式不需要）：
   ```powershell
   net user AkiSpaceUser <你的密码> /add
   net localgroup Administrators AkiSpaceUser /add
   ```
   然后在 AkiSpace「设置」里填入该账户的用户名/密码。

   > ⚠️ 分身会话**不是安全沙箱**：其中的程序以提权方式运行（计划任务 `RunLevel=Highest`），且该账户属于管理员组。请只在分身中运行你信任的软件。

4. **连接**：点击「连接」或按 `Ctrl+Shift+D` → 内嵌窗口显示分身桌面 → 点击「启动程序」选择要运行的程序。（子会话模式下「游戏鼠标」按钮被隐藏。）

5. **快捷操作**：
   - 最小化窗口会自动隐藏到系统托盘
   - 双击托盘图标可快速恢复窗口
   - 右键托盘图标可连接/断开/退出
   - 按 `Ctrl+Shift+D` 可在任何地方快速切换连接状态

---

## 解锁多会话（家庭版 / RDP 未启用时）

Windows 家庭版不提供 RDP 主机与多会话支持。AkiSpace 的「一键修复」会处理注册表/服务/防火墙；「环境检查」中的**一键安装**会自动下载并安装 RDP 解锁层（官方发布源 + SHA-256 校验 + 一次 UAC 授权）。以下手动步骤供希望自行控制来源的场景使用：

### 1. 下载 RDP Wrapper

原版 `stascorp/rdpwrap` 已停止维护，不支持新构建。使用活跃维护的社区方案：

- **sergiye/rdpWrapper**（C# 实现，推荐，不修改 termsrv.dll）：https://github.com/sergiye/rdpWrapper
- 或 **sebaxakerhtc/rdpwrap**（Delphi fork + 最新 rdpwrap.ini）：https://github.com/sebaxakerhtc/rdpwrap

> 关键：**rdpwrap.ini 必须匹配你的 termsrv.dll 版本**。AkiSpace 的环境检查会显示当前版本（例如 `10.0.26100.8875`——注意系统报告 26200 但 termsrv.dll 版本是 26100.x 家族）。从上述仓库的 `rdpwrap.ini` 中找到对应 `[10.0.26100.xxxx]` 段落即为支持。

### 2. 安装

以管理员运行 `rdpWrapper.exe -install`（sergiye 版，使用 TermWrap，对 Windows 更新免疫），确认 `TermService` 的 `ServiceDll` 指向 `C:\Program Files\RDP Wrapper\TermWrap.dll`。

### 3. 应用注册表设置

在 AkiSpace 中点击「环境检查/修复」→「一键修复」，或手动执行：

```powershell
# 启用 RDP
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name 'fDenyTSConnections' -Value 0 -Type DWord
# 允许多会话
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name 'fSingleSessionPerUser' -Value 0 -Type DWord
# 家庭版修复：启用 RCM（否则 RDP 监听器不创建）
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' -Name 'StartRCM' -Value 1 -Type DWord
# 重启服务
Restart-Service TermService -Force
```

### 4. 验证

回到 AkiSpace →「环境检查/修复」→「重新检查」。以下应为 ✓ 通过：
- RDP 已启用
- 允许多会话
- 多会话解锁 (TermWrap/rdpwrap)
- StartRCM
- RDP 监听端口

---

## 安全建议

AkiSpace 的「一键修复」管理**两条应用自有入站阻断规则**（TCP 与 UDP）于 RDP 端口。Windows 防火墙从不检查回环（`127.0.0.1`/`::1`）流量——它在更高的 WFP 子层被放行——所以「允许 127.0.0.1」这类规则其实是空操作。取而代之，修复会在 RDP 端口上添加 `remoteip=any` 的阻断规则：它拦下所有真正来自远端的连接，而回环 RDP 凭借防火墙的回环旁路照常工作。阻断规则优先级高于允许规则，因此无需删除 Windows 自带 RDP 规则（其本地化显示名也不可靠）。在启用/重启监听之前，修复会校验规则的完整属性以及所有网络配置文件上的防火墙均已启用；若无法建立该边界，后续步骤会被跳过。标准 RDP 模式和子会话模式都通过此端口连接。

其他安全默认：
- **分身账户密码静态加密**：使用 DPAPI（`DataProtectionScope.CurrentUser`）加密后落盘 `%APPDATA%\AkiSpace\settings.json`。若密文无法解密（用户/机器变化或损坏），应用会保留磁盘密文，但将凭据视为不可用并在下次标准 RDP 连接时重新询问——绝不会把密文当作密码提交。不再内置默认密码。
- **本地 RDP `AuthenticationLevel=2`**（AttemptAuthentication）：回环证书不匹配时记录告警而非静默跳过。首次连接可能出现一次性的证书提示。
- **「一键修复」现在仅在子会话模式下禁用 TermWrap**（或勾选「同时禁用 TermWrap」覆选框），不再静默拆解家庭版标准 RDP 用户的多会话解锁层。

```powershell
# 可选：双保险，确认应用自有的 TCP/UDP 阻断规则已存在
Get-NetFirewallRule | Where-Object {$_.DisplayName -like "AkiSpace*"} | Format-Table Name, DisplayName, Direction, Action
```

> ⚠️ **Windows 更新风险**：虽然 TermWrap 不直接修改 termsrv.dll，但重大更新仍可能影响兼容性。更新后重新运行环境检查即可发现并修复。

---

## 技术架构

```
主桌面 (Session 1, 你的账户)                  分身会话 (Session 2, AkiSpaceUser)
┌────────────────────────────┐                ┌──────────────────────────┐
│ AkiSpace 主窗口            │                │  目标程序 (全屏/自动化)   │
│  ├─ RdpActiveXHost         │                │                          │
│  │   (MsRdpClient11 内嵌)  │◄─RDP 127.0.0.1►│  独立桌面                 │
│  ├─ RawInputMonitor (STA)  │                │                          │
│  │   └─ WM_INPUT 相对增量  │                │                          │
│  └─ MouseForwarder         │                │  Mouse Replay (SendInput) │
│      └─ 累积+10ms 批处理    │──Named Pipe──►│  (--agent)               │
│      └─ ClipCursor+隐藏    │                │                          │
│      └─ Alt 释放           │                │                          │
└────────────────────────────┘                └──────────────────────────┘
```

| 组件 | 文件 | 职责 |
|------|------|------|
| 会话管理 | `Native/WtsApi.cs` | WTS 会话查询/监听状态 |
| 输入互操作 | `Native/User32.cs` | Raw Input, SendInput, ClipCursor, GUI 线程信息 |
| RDP 查看器 | `Controls/RdpActiveXHost.cs` | AxHost 封装 MsRdpClient11, 双模式连接（标准RDP/子会话）, 重试连接 |
| IPC | `Ipc/Pipes.cs`, `Ipc/IpcProtocol.cs` | 命名管道 + 二进制帧协议 |
| 鼠标捕获 | `Input/RawInputMonitor.cs` | 独立 STA 线程, RIDEV_INPUTSINK |
| 鼠标转发 | `Input/MouseForwarder.cs` | 累积/方向反转即刷/10ms 批处理/Alt 释放 |
| 光标管理 | `Input/CursorCapture.cs` | ClipCursor + ShowCursor(false) 配对恢复 |
| 提权启动 | `Services/ProcessLauncher.cs` | Task Scheduler COM (TASK_RUN_USE_SESSION_ID) |
| 环境检查 | `Services/EnvironmentVerifier.cs` | 11 项前置条件检测/修复 |

---

## 已知限制

- **GPU 渲染**：RDP 会话内的 3D 应用使用 WARP 软件渲染（RDP 协议不支持 GPU 透传）。对画面流畅度要求极高的 3D 游戏不适用；对"需要强制全屏的普通程序/自动化"完全可用。
- **首次登录**：标准 RDP 模式下新账户首次连接会显示 Windows 设置向导，需在分身会话中完成（键盘操作会转发过去）。子会话模式无此问题。
- **相对鼠标**：仅当分身窗口持有焦点且未按 Alt 时转发；RDP 本身不支持相对鼠标，转发链路为自定义管道。
- **反作弊检测**：部分游戏会检测多开或 RDP 环境。
- **子会话兼容性**：子会话模式（ConnectToChildSession）依赖 Windows 版本和 RDP Wrapper 状态，某些系统配置下可能不可用。遇到问题可切换到标准 RDP 模式。

---

## 开发

```
AkiSpace.slnx
src/AkiSpace/          主程序 (WPF + WinForms interop, net10.0-windows)
  Native/              P/Invoke + COM 接口
  Services/            会话管理/设置/环境检查/进程启动
  Ipc/                 命名管道协议
  Input/               鼠标/键盘/光标
  App/                 连接编排/托盘/热键
  Controls/            RDP ActiveX 宿主
  Ui/                  WPF 窗口 + 主题
tools/AkiSpace.SelfTest/   自检程序（协议/设置/环境检测/UI 冒烟/E2E 连接）
```

运行自检：`dotnet run --project tools/AkiSpace.SelfTest`
