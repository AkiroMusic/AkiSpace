<div align="center">

# AkiSpace — Technical Notes

**技术文档**

Version 0.9.0

</div>

---

## 1　System Overview

AkiSpace runs as **one GUI process plus two optional satellite processes**:

```
┌─ Primary session (your desktop) ──────────────┐   ┌─ Child/clone session ─────────┐
│ AkiSpace.exe (WPF + WinForms interop, STA)    │   │ AkiSpace.exe --agent          │
│  ├─ MainWindow ─ WindowsFormsHost ─ AxHost    │   │  ├─ PipeClient (named pipe)   │
│  │    (MSTSC MsRdpClient11 ActiveX)           │◄──┤  ├─ AgentRunner (SendInput)   │
│  ├─ ConnectionController (state machine)      │RDP│  └─ reads nonce from file     │
│  ├─ MouseForwarder ─ RawInputMonitor (WM_INPUT)│  └───────────────────────────────┘
│  ├─ PipeServer (nonce handshake, DACL)        │        ▲
│  └─ Tray / Hotkeys / EnvCheck / Installer     │        │ launched via Task
└───────────────────────────────────────────────┘        │ Scheduler COM (session id)
AkiSpace.exe --fix-env (elevated, console) ──────────────┘ one UAC prompt on demand
```

- **Connection modes** — *Standard RDP*: a separate local account over `127.0.0.1`, requires the RDP listener (on Home editions, the RDP unlock layer). *Child session*: the same user's second session via the termsrv child-session broker — works on Home editions with no listener, no unlock layer.
- The viewer is the **MSTSC ActiveX** wrapped in a WinForms `AxHost` inside a WPF `WindowsFormsHost`; all COM property access is late-bound via reflection, so there is no compile-time dependency on `MSTSCLib`.
- Everything user-facing is **bilingual** (English default / 中文) through a static catalog + XAML markup extension; every theme color flows through the Aurora Glass token system (four color packs).

## 2　RDP Viewer Host (`Controls/RdpActiveXHost.cs`)

- The control is created per connect and disposed per teardown; the MSTSC OCX is created by forcing `Handle` (BetterGI's `GetRequiredOcx` pattern) so the underlying window exists before any property write.
- **The documented `Connected` phases (0 disconnected / 1 connected / 2 establishing) are parsed explicitly**: only phase 1 is "connected"; phase 2 keeps the connect timeout armed. Attempts carry an owner generation; queued connect bodies and terminal events from a revoked attempt are ignored so a late login cannot launch the agent after Disconnect.
- **Connection is a retry loop on a worker thread** (3 attempts, exponential backoff 1 s / 2 s / 4 s), with each attempt marshalled to the UI (STA) thread through `BeginInvoke`. Every attempt carries **its own CTS as a parameter** into the connect core — a queued delegate never reads the shared `_connectCts` field, so a Disconnect-then-reconnect landing between enqueue and execution cannot bind a stale attempt to the new connection's token and let two connect flows drive the same ActiveX.
- `ConnectToChildSession` is set through the **extended-properties interface** (`IMsRdpExtendedSettings`), with a read-back log line confirming the control accepted it. A plain-TCP fallback that ignores the property produces the (516) error class of failures; the read-back exists to expose exactly that.
- Events are consumed from a single sink: `OnLoginComplete` (dispId 3) → connected; `OnDisconnected` (4) → surfaced as failure **unless the attempt has been revoked** (user-initiated Disconnect, teardown, or a newer connect — judged by attempt identity, not a time window); `OnLogonError` (22) — codes −5/−4/−2/3 are non-terminal prompts and leave state untouched; `OnAutoReconnected` (33) → treated as login.
- `AuthenticationLevel = 2`: localhost certificate mismatches are logged, never silently skipped.

## 3　Connection Orchestration (`App/ConnectionController.cs`)

The controller owns the connect state machine and emits immutable `ConnectUiState` snapshots; the window only renders them.

- Status lines are stored as **localization keys + format args + a semantic level** (`Idle / InFlight / Good`), so a language switch re-renders the current state and the status dots never depend on display text.
- The 1 Hz status poll re-asserts machine truth (WTS session id, unlock-layer state, the viewer's connection phase) but is **suppressed while connecting** — MSTSC reports `Connected`/`OnDisconnected` asynchronously and the poll would otherwise overwrite the in-flight status — and **only the host owned by the current attempt contributes state**: a host retained across Disconnect carries the old attempt id and must not flicker the UI back to "connected".
- A **3 s exit watchdog is armed before any teardown work**; the ActiveX can block window destruction during a connect unwind, and the watchdog guarantees process exit on that path. The window also self-heals from the ActiveX owner-disable (it re-enables itself only when no other window of the thread is open, so modal dialogs keep their modality).
- Agent launch and manual "launch program" both run through Task Scheduler COM (`TASK_RUN_USE_SESSION_ID`); the temp task is deleted in a `finally` with a failure-path sweep, and the launch happens off the UI thread.
- **Game Mouse has no agent prerequisite to enable**: the toggle starts the pipe listener immediately (the DACL clone-account grant is re-applied first, mirroring startup ordering), and the agent — which launches only after RDP login — completes its handshake when it comes up. Requiring an already-connected agent here was a circular dependency (the agent retries forever against a silent pipe). While the agent is absent the status row reads "game mouse waiting for the replay agent". Settings saves apply game-mouse state **live** through `SettingsService.Changed`, not on the next restart, and the setting is honored only in standard-RDP mode (child-session mode never launches an agent).

## 4　Input Pipeline (Game Mouse)

```
WM_INPUT (RawInputMonitor, dedicated STA thread, RIDEV_INPUTSINK)
  → relative deltas → MouseForwarder (accumulate 10 ms, flush on direction reversal)
    → Named pipe (≤1 MB frames) → AgentRunner (child session, bounded channel 1024, DropOldest)
      → SendInput replay
Cursor: ClipCursor(viewer bounds) + ShowCursor(hidden), Alt = temporary release
```

- The raw-input window lives on its own thread; the class registration is Unicode-exact (`RegisterClassW` ↔ `CreateWindowExW`) — an ANSI/W mismatch here silently kills the whole pipeline.
- The forwarder's 5 ms poll probes Alt state and viewer focus; probing happens outside the lock, the state transition **and** the cursor capture happen inside it, so a mode-disable cannot race an in-flight capture into a stuck clip+hide.
- `CursorCapture` runs **all** Win32 cursor work on one dedicated owner thread: `ShowCursor`'s display counter is per-thread, and Capture/Release arrive from arbitrary threadpool timer threads — cross-thread hide/show would leave the cursor permanently invisible.
- **Injection failure latches a block state**: when the agent reports a batch it could not inject (`Handled=false`, e.g. UIPI blocking SendInput), the forwarder stops forwarding and releases the cursor — and stays stopped. The 5 ms poll would otherwise re-capture a cursor whose input goes nowhere, cycling release/re-capture around a dead pipe. The block clears on a fresh agent connection or an explicit re-enable, and result frames are honored only from the **current** agent connection so a dying connection's last queued result cannot corrupt the new session's state.

## 5　IPC Protocol & Security

- **Framing**: 4-byte little-endian length + 1-byte payload type + payload; payloads capped at 1 MB; batches are an 18-byte header (sequence, base ticks, count) plus 16-byte samples (`dx`, `dy`, timestamp). Malformed payloads are logged and dropped — a bad frame never kills the read loop.
- **Handshake**: the agent presents a 32-byte nonce; the server compares in constant time and answers a 1-byte ACK. No nonce configured, wrong nonce, or **no verdict at all** → rejected/retried (a dropped connection is a retry, never a "success"). Handshake reads are bounded by a 5 s timeout so a silent client cannot wedge the single pipe instance.
- **Nonce + launch delivery** is out-of-band: a DACL-protected `launch_*.json` descriptor carries the pipe name, nonce, owner PID/start time, target session and heartbeat path; the agent reads and deletes it. The nonce never appears on the command line (argv leaks into Task Scheduler task XML and the PEB).
- **Pipe DACL**: primary user + SYSTEM; standard-RDP mode adds the clone account's SID so the cross-user agent can connect. ACL build failure falls back to `PipeOptions.CurrentUserOnly` (fail-closed), never to an open DACL. Live account changes use `ReconfigureAsync`, which revokes the current connection and starts a new listener generation with the new grant.
- **Agent lifetime and reconnection**: a launch rotates the grant and revokes any already-authenticated agent — otherwise the old agent would keep the single pipe instance forever. An explicit handshake rejection is terminal. The protected descriptor carries owner identity; the agent also watches a cross-account heartbeat file, so an orphan (primary exited/crashed) stops within seconds instead of waiting for the 10-minute connect horizon. A per-launch mutex rejects duplicate agents.
- **Connection-bound replay**: each queued batch carries the `PipeConnection` that delivered it. Replay and the result write are linked to that connection's lifetime token; a reconnect never inherits queued work, an in-flight replay is cancelled, and results go back on the SAME connection. Sequence tracking resets per connection. Pacing uses monotonic `Stopwatch` ticks, clamps stale/absurd timestamps to a 50 ms replay window and caps any single delay at 50 ms, so peer data cannot park the FIFO. The primary's send side is a bounded (256) single-writer queue that drops the oldest unsent movement and preserves transmitted order. Every connection exit path releases the OS pipe handle exactly once; concurrent disposers await the same completion.

## 6　Environment Check & One-Click Unlock (`Services/`)

- Eleven checks (edition, fDenyTSConnections, fSingleSessionPerUser, unlock layer, StartRCM, TermService, firewall, child sessions, listener probe, termsrv version, wrapper hook) run **on a worker thread**; each result carries a stable machine-readable `Id` (never localized) plus localized name/detail.
- A **verdict card** translates the raw checks into the user's real question — which clone modes work on this machine. On a Home edition without the unlock layer it states that standard RDP is unavailable (child sessions unaffected) and offers the one-click install.
- **One-click install**: downloads the pinned `sergiye/rdpWrapper` build (v2.15 x64) from its official GitHub release, verifies the SHA-256 recorded at pin time (mismatch aborts before anything executes), then launches it elevated with `-install -offline` — upstream stops/starts TermService and adds the Defender folder exclusion itself. The unlock layer is mutually exclusive with child sessions, and the UI says so before installing.
- The firewall posture is **two app-owned inbound block rules** (TCP + UDP) on the RDP port with `remoteip=any`: Windows Firewall never inspects loopback traffic, so loopback RDP keeps working while every real remote client is blocked. Windows' localized built-in rules are neither inspected nor deleted; block rules already take precedence.
- Verification is **attribute-level over the COM API** (`NetFwPolicy2`): Enabled, Inbound, Block (0), the protocol, the configured port with an **exact single-port scope**, unrestricted remote/local addresses, all profiles, and no program/service/interface narrowing. Only the documented not-found failure (`ERROR_FILE_NOT_FOUND`, usually surfaced as `FileNotFoundException`) reads as Missing; every other failure — including an attribute read on an existing rule — is Unknown and fails **closed**. Repair runs only after the firewall boundary is established: if it fails, enabling RDP and the TermService restart are skipped, and registry values changed by the run are restored.

## 7　Settings, Themes, Language

- `%APPDATA%\AkiSpace\settings.json` — atomic write (temp + move), loaded with defaults on corruption **and healed back to disk immediately**. The clone password is DPAPI-protected (`CurrentUser`) with a versioned prefix; plaintext from older formats migrates on the next save; the in-memory snapshot never holds the wrapped blob.
- **Aurora Glass**: four self-contained color packs (two dark, two light) defined as token tables — base/text/accent trios, one three-color gradient ramp, per-pack aurora intensities, glass/liquid material tokens. The backdrop is four breathing glow layers + an orbiting sweep + star-dust + noise, all honoring the system "client area animation" setting.
- **Localization** is a static two-catalog table (200+ keys, EN default); XAML binds through `{loc:Loc Key}` to an indexer view, and a language switch raises one `Item[]` change that re-renders every open window live. Both catalogs are asserted key-identical (and placeholder-identical) by tests.
- WPF and WinForms interop coexist under one STA thread; the airspace rule is respected by design — hwnd-hosted content (the RDP viewer) always draws over WPF, so status messages intentionally live in the status bar while a session is up.

## 8　Process Lifecycle

- **Single instance** via a named `Global\` mutex (double-open would race settings.json and the pipe name).
- Modes: GUI (default), `--fix-env [--disable-wrapper]` (elevated console, one UAC prompt, localized output), `--agent --nonce-file <path>` (headless replay).
- File logging to `%LOCALAPPDATA%\AkiSpace\logs\akspace-YYYYMMDD.log`: one persistent stream writer flushed per line, stale daily logs pruned past a 14-day retention window, dispose-race safe.
- Shutdown ordering: status timer → controller teardown (game mouse off, host dispose, user-initiated logoff of the child session, nonce sweep) → hotkeys → tray → dispatcher shutdown, all under the 3 s watchdog.

## 9　Testing

- **166 automated tests** (`tests/AkiSpace.Tests`): IPC frame edge cases and real-pipe lifecycle (natural EOF release, grant rotation revokes a live agent, explicit nonce rejection is terminal, per-connection replay rejects stale results, bounded send order); firewall full-attribute decisions (Block=0, exact port, profiles, documented not-found classification, ordered fix abort/rollback); connection phase and attempt ownership; agent descriptor/heartbeat/owner-loss; settings isolation, DPAPI failure recovery and explicit clear; session selection; verified-installer handoff; localization parity and referenced keys; log rotation and theme completeness.
- **SelfTest** (`tools/AkiSpace.SelfTest`): default `--pure` is isolated (temporary settings only); `--probe-system` runs read-only machine probes; `--ui-smoke` and `--e2e` are explicit opt-ins, with mutation/E2E still behind their environment gates.
- **Windows integration** is documented in `docs/testing/windows-acceptance.md`. Real RDP/COM/cross-account behavior is verified only on the listed VM matrix; the repository does not claim those rows have been executed on a developer machine.

---

<div align="center">

# AkiSpace — 技术文档

版本 0.8.0

</div>

---

## 1　系统总览

AkiSpace 由**一个 GUI 进程加两个可选卫星进程**组成：

```
┌─ 主会话（你的桌面）───────────────────────────┐   ┌─ 子会话/分身 ──────────────────┐
│ AkiSpace.exe（WPF + WinForms interop, STA）   │   │ AkiSpace.exe --agent          │
│  ├─ MainWindow ─ WindowsFormsHost ─ AxHost    │   │  ├─ PipeClient（命名管道）    │
│  │    （MSTSC MsRdpClient11 ActiveX）          │◄──┤  ├─ AgentRunner（SendInput）  │
│  ├─ ConnectionController（连接状态机）         │RDP│  └─ 从文件读取 nonce          │
│  ├─ MouseForwarder ─ RawInputMonitor(WM_INPUT) │   └───────────────────────────────┘
│  ├─ PipeServer（nonce 握手、DACL）             │        ▲
│  └─ 托盘 / 热键 / 环境检查 / 解锁层安装器       │        │ Task Scheduler COM 按
└───────────────────────────────────────────────┘        │ 会话 ID 启动
AkiSpace.exe --fix-env（提权控制台）──────────────────────┘ 按需一次 UAC
```

- **两种连接模式**——*标准 RDP*：独立本地账户走 `127.0.0.1`，依赖 RDP 监听（家庭版需解锁层）；*子会话*：同一用户的第二个会话，走 termsrv 子会话 broker——家庭版无需监听、无需解锁层即可用。
- 查看器是 **MSTSC ActiveX**：WinForms `AxHost` 内嵌于 WPF `WindowsFormsHost`；全部 COM 属性走反射晚期绑定，编译期不依赖 `MSTSCLib`。
- 所有用户可见文字均为**双语**（默认英文 / 中文）：静态目录表 + XAML 标记扩展；全部主题颜色走 Aurora Glass 令牌系统（四套配色包）。

## 2　RDP 查看器宿主（`Controls/RdpActiveXHost.cs`）

- 每次连接创建、每次拆除销毁；通过强制读取 `Handle` 创建 OCX（BetterGI 的 `GetRequiredOcx` 模式），保证任何属性写入前底层窗口已存在。
- **显式解析文档化的 `Connected` 三态（0 未连接 / 1 已连接 / 2 建立中）**：只有状态 1 视为已连接；状态 2 仍保持连接超时。每次尝试携带所有权代际；被撤销尝试的排队连接体与终态事件会被忽略，因此迟到登录不会在断开后启动 Agent。
- **连接是工作线程上的重试循环**（3 次，指数退避 1/2/4 秒），每次尝试经 `BeginInvoke` 封送回 UI（STA）线程；每次尝试把**自己的 CTS 以参数**传入连接核心——排队中的委托绝不读取共享的 `_connectCts` 字段，「断开→立刻重连」落在排队与执行之间时，旧尝试不会别名到新连接的令牌，也就不会出现两条连接流同时驱动同一个 ActiveX。
- `ConnectToChildSession` 经**扩展属性接口**（`IMsRdpExtendedSettings`）设置，并回读打日志确认控件接受。若控件静默回退成普通 TCP 连接，会产生 (516) 一类错误——回读日志就是为暴露这种情况而存在。
- 事件经单一接收器消费：`OnLoginComplete`(dispId 3) → 已连接；`OnDisconnected`(4) → 上报为失败，**但该尝试已被撤销时忽略**（用户主动断开/拆除/新连接——按尝试所有权判定，而非时间窗口）；`OnLogonError`(22) 中 −5/−4/−2/3 为非终止提示，不动状态；`OnAutoReconnected`(33) → 视为登录完成。
- `AuthenticationLevel = 2`：本地回环证书不匹配会记录告警，绝不静默跳过。

## 3　连接编排（`App/ConnectionController.cs`）

控制器拥有连接状态机，只向窗口发出不可变的 `ConnectUiState` 快照；窗口只负责渲染。

- 状态行以**本地化键 + 格式化参数 + 语义级别**（`Idle / InFlight / Good`）存储：切换语言可即时重绘当前状态，状态指示点颜色永远不依赖显示文本。
- 1Hz 状态轮询负责对齐机器真值（WTS 会话、解锁层、查看器连接相位），但**连接期间被抑制**——MSTSC 的 `Connected`/`OnDisconnected` 是异步的，轮询否则会把进行中状态覆盖掉——且**仅当前尝试所属宿主可贡献状态**：断开时保留的宿主携带旧尝试 id，不得把界面闪回「已连接」。
- **3 秒退出看门狗在一切清理之前武装**：ActiveX 可能在连接未决时阻塞窗口销毁，看门狗保证该路径下进程必然退出。窗口还会自愈 ActiveX 的 owner-disable（仅当本线程没有其他窗口时才恢复启用，模态对话框的模态性因此保持）。
- Agent 启动与手动「启动程序」都走 Task Scheduler COM（`TASK_RUN_USE_SESSION_ID`）；临时任务在 `finally` 中删除并有失败兜底清扫，且启动过程不在 UI 线程。
- **游戏鼠标启用无需 Agent 在线**：开关立即启动管道监听（先重放 DACL 分身账户授权，与启动顺序一致），Agent 在 RDP 登录后启动并完成握手。原先要求「Agent 已连接才能开启」是循环依赖——Agent 对着沉默的管道无限重试。Agent 未接入时状态行显示「游戏鼠标等待回放 Agent 接入」。设置保存经 `SettingsService.Changed` **实时生效**（不用重启），且该设置仅在标准 RDP 模式下生效（子会话模式永不启动 Agent）。

## 4　输入管线（游戏鼠标）

```
WM_INPUT（RawInputMonitor，独立 STA 线程，RIDEV_INPUTSINK）
  → 相对增量 → MouseForwarder（累积 10ms，方向反转立即刷出）
    → 命名管道（帧 ≤1MB）→ AgentRunner（子会话，有界通道 1024，DropOldest）
      → SendInput 重放
光标：ClipCursor(查看器边界) + ShowCursor(隐藏)，按 Alt = 临时释放
```

- 原始输入窗口在独立线程上；类注册是精确的 Unicode 配对（`RegisterClassW` ↔ `CreateWindowExW`）——此处一旦出现 ANSI/W 错配，整条管线会静默失效。
- 转发器的 5ms 轮询探测 Alt 与查看器焦点：探测在锁外，**状态迁移与光标捕获在锁内**，关闭模式不可能与进行中的捕获竞态出「裁剪+隐藏卡死」。
- `CursorCapture` 把**所有** Win32 光标操作放在专用 owner 线程上串行执行：`ShowCursor` 的显示计数按线程维护，而捕获/释放来自任意线程池定时器线程——跨线程一隐一显会让光标永久不可见。
- **注入失败锁存阻断态**：Agent 上报某批无法注入（`Handled=false`，典型如 UIPI 拦截 SendInput）时，转发器停止转发并释放光标——**并保持停止**。否则 5ms 轮询会立刻重新捕获一个输入无处可去的光标，围着死管道循环释放/重捕。阻断在新 Agent 连接或显式重新开启时清除，且结果帧只认**当前** Agent 连接——垂死连接的最后一个排队结果不会污染新会话的状态。

## 5　IPC 协议与安全

- **帧格式**：4 字节小端长度 + 1 字节载荷类型 + 载荷；载荷上限 1MB；批帧为 18 字节头（序号、基准刻度、数量）加 16 字节样本（`dx`、`dy`、时间戳）。坏载荷记日志后丢弃——一个坏帧不会杀死读循环。
- **握手**：Agent 出示 32 字节 nonce；服务端常数时间比较并以 1 字节 ACK 应答。未配置 nonce、nonce 错误、**以及完全无应答** → 拒绝/重试（对端断线是重试，绝不是"成功"）。握手读取有 5 秒超时，静默客户端不可能卡死单实例管道。
- **nonce + 启动投递走带外**：DACL 保护的 `launch_*.json` 描述符携带管道名、nonce、owner PID/启动时间、目标会话与心跳路径，Agent 读取后删除。nonce 绝不出现在命令行（argv 会泄漏进计划任务 XML 与进程 PEB）。
- **管道 DACL**：主用户 + SYSTEM；标准 RDP 模式追加分身账户 SID。ACL 构建失败回退 `PipeOptions.CurrentUserOnly`（fail-closed），绝不回退开放 DACL。运行中账户变化经 `ReconfigureAsync` 撤销当前连接并以新授权启动新的监听代际。
- **Agent 生命周期与重连**：每次启动轮换授权并撤销已认证 Agent——否则旧 Agent 会永远占住唯一管道实例。显式握手拒绝为终态。受保护描述符携带 owner 身份；Agent 同时监视跨账户心跳文件，孤儿（主进程退出/崩溃）在数秒内停止，而不是等 10 分钟超时。每 launch id 的互斥体拒绝重复 Agent。
- **回放绑定连接**：每个排队批次携带投递它的 `PipeConnection`。回放与结果写入链接该连接的 lifetime token；重连不会继承队列、进行中的回放会被取消，结果只回到**同一**连接。序号跟踪按连接重置。节奏使用单调 `Stopwatch`，把过期/异常时间戳限制在 50ms 回放窗口、单次延时上限 50ms，对端数据无法拖住 FIFO。主进程发送端为有界（256）单写者队列，丢弃最旧未发送移动并保持发送顺序。连接每条退出路径只释放一次 OS 句柄；并发释放者等待同一完成。

## 6　环境检查与一键解锁（`Services/`）

- 11 项检查（系统版本、fDenyTSConnections、fSingleSessionPerUser、解锁层、StartRCM、TermService、防火墙、子会话、监听探测、termsrv 版本、Wrapper hook）**在工作线程执行**；每项结果带稳定的机器可读 `Id`（不参与本地化）与本地化的名称/详情。
- **结论卡片**把原始检查翻译成用户真正关心的问题——本机哪些分身模式可用。家庭版未装解锁层时，明确告知标准 RDP 不可用（子会话不受影响）并提供一键安装。
- **一键安装**：从 sergiye/rdpWrapper 官方 GitHub 发布下载钉定版本（v2.15 x64），按发布时记录的 SHA-256 逐字节校验（不符即中止，不执行任何内容），随后提权运行 `-install -offline`——上游安装器自行完成 TermWrap 安装与 TermService 重启及 Defender 目录排除。解锁层与子会话互斥，安装前界面会明确提示。
- 防火墙策略是 RDP 端口上的**两条应用自有入站阻断规则**（TCP + UDP），`remoteip=any`：Windows 防火墙不检查回环流量，因此回环 RDP 照常工作而真实远端被拦。Windows 自带规则的本地化名称既不读取也不删除；阻断规则本就优先。
- 校验是**基于 COM API 的完整属性校验**（`NetFwPolicy2`）：Enabled、入站、Block(0)、协议、RDP 端口**精确单端口作用域**、本地/远端地址不受限、全部配置文件，且无程序/服务/接口收窄。只有文档化的缺失失败（`ERROR_FILE_NOT_FOUND`，通常映射为 `FileNotFoundException`）判 Missing；其余任何失败（含已有规则的属性读取失败）一律 Unknown 并 **fail-closed**。只有防火墙边界建立成功后才继续：失败时跳过启用 RDP 与 TermService 重启，并恢复本次运行修改过的注册表值。

## 7　设置、主题与语言

- `%APPDATA%\AkiSpace\settings.json`——原子写入（临时文件 + 改名），损坏时以默认值加载**并立即自愈重写**。分身账户密码用 DPAPI（`CurrentUser`）加密并带版本前缀；旧格式的明文密码在下次保存时迁移；内存快照永远不会持有加密后的团块。
- **Aurora Glass**：四套自包含配色包（两深两浅），定义为令牌表——底色/文字/强调三色组、一条三色渐变坡、每包独立的极光强度、玻璃/液态材质令牌。背景为四层呼吸光晕 + 公转扫光 + 星尘 + 噪点，全部尊重系统「动画控件」设置。
- **本地化**是静态双目录表（200+ 键，默认英文）；XAML 通过 `{loc:Loc Key}` 绑定到索引器视图，切换语言只触发一次 `Item[]` 变更即可实时重绘所有已打开窗口。两份目录的键位一致性与占位符一致性均有测试断言。
- WPF 与 WinForms interop 共存于同一 STA 线程；空域规则（airspace）按设计规避——hwnd 承载的内容（RDP 查看器）永远盖在 WPF 之上，因此会话建立期间的状态提示有意放在状态栏。

## 8　进程生命周期

- **单实例**：命名 `Global\` 互斥体（双开会竞争 settings.json 与管道名）。
- 运行模式：GUI（默认）、`--fix-env [--disable-wrapper]`（提权控制台，一次 UAC，输出本地化）、`--agent --nonce-file <path>`（无界面回放）。
- 文件日志写入 `%LOCALAPPDATA%\AkiSpace\logs\akspace-YYYYMMDD.log`：单一流式写入器逐行落盘、过期日志按 14 天保留期清理、释放竞争安全。
- 关闭顺序：状态计时器 → 控制器拆除（游戏鼠标关闭、宿主释放、用户主动关闭时注销子会话、nonce 清扫）→ 热键 → 托盘 → Dispatcher 关闭，全程在 3 秒看门狗之下。

## 9　测试

- **166 项自动化测试**（`tests/AkiSpace.Tests`）：IPC 帧边界与真实管道生命周期（自然 EOF 释放、授权轮换撤销在线 Agent、显式 nonce 拒绝为终态、每连接回放拒绝旧结果、有界发送顺序）；防火墙完整属性判定（Block=0、精确端口、配置文件、文档化缺失分类、有序修复中止/回滚）；连接三态与尝试所有权；Agent 描述符/心跳/owner 丢失；设置隔离、DPAPI 失败恢复与显式清除；会话选择；安装包校验交接；双语对齐与被引用键；日志滚动与主题完整性。
- **SelfTest**（`tools/AkiSpace.SelfTest`）：默认 `--pure` 完全隔离（仅临时设置）；`--probe-system` 执行只读机器探测；`--ui-smoke` 与 `--e2e` 需显式开启，系统修改/E2E 仍保留各自环境门控。
- **Windows 集成验收**记录于 `docs/testing/windows-acceptance.md`。真实 RDP/COM/跨账户行为只在列出的 VM 矩阵中验证；仓库不声称这些项目已在开发机执行。
