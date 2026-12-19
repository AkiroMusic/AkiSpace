# AkiSpace Project Remediation Implementation Plan / 全项目整改实施计划

> **For agentic workers:** Use `subagent-driven-development` or `executing-plans` to implement this plan task by task after Akiro approves it. Steps use checkboxes. The current session is review/planning only. / 获 Akiro 批准后，按任务执行并逐项验收；本轮仅审查与规划。

**Goal / 目标:** Make the existing desktop-clone application safe to configure, reliable across connection/input lifetimes, recoverable after failures, and reproducible to test and ship. / 完善现有应用的系统配置安全、连接与输入生命周期、错误恢复和可复现交付。

**Architecture / 架构:** Preserve WPF + WinForms/AxHost + local RDP. Introduce small test seams around OCX, system operations, task launch and cursor/raw input; give each asynchronous connection and Agent launch an explicit owner. Keep protocol changes minimal: bind replay to the actual pipe object rather than adding a new transport or replacing Channels. / 保留现有技术路线，仅为外部副作用建立小型测试边界，显式管理连接和 Agent 的所有权，避免无关重构。

**Tech Stack / 技术栈:** C#, WPF/WinForms, MSTSC ActiveX, Windows named pipes, xUnit, GitHub Actions; migrate all projects from .NET 8 to .NET 10 LTS in a separately verified task. / 独立任务统一迁移至 .NET 10 LTS。

**Spec / 依据:** [Review scope, findings and evidence / 审查报告](../../audits/2026-11-20-project-review.md). Baseline `53529758160fcd91482f65632409648873b5a92c`, reviewed on 2026-11-20.

## Global Constraints / 全局约束

- Implementation starts only after approval; work on `fix/project-hardening-20261120` or an isolated worktree, not directly on `main`. Do not auto-commit, push, dispatch CI, publish, rewrite history, or change cloud policies without scope authorization. / 批准后在独立分支或 worktree 实施；提交、推送、CI、发布、历史及云端策略须处于授权范围。
- All system-mutating tests use Mock or disposable Windows VMs with snapshots. Ordinary tests never edit real registry/firewall/services or restart TermService. / 所有系统级变更用 Mock 或隔离 Windows VM，普通测试不修改宿主系统。
- Never log/output credentials or nonce bytes. Tests use generated synthetic values. Rotation and historical cleanup are separate from code fixes; no force push. / 不输出凭据和 nonce，fixture 使用生成值，轮换和历史清理单独处理，禁止擅自 force push。
- Preserve both connection modes, x64 OCX hosting, EN-default/ZH UI, four themes, clipboard Bitmap+PNG, tray/hotkeys and Game Mouse in Standard RDP. / 保留双模式、x64、双语、主题、截图、托盘热键和标准 RDP 的 Game Mouse。
- Production source follows surrounding naming and comment density. Add interfaces only where tests must control external behavior. No blanket service-layer rewrite or UI redesign. / 遵循现有风格，仅为可控外部行为增加必要接口，不重写服务层或 UI。
- Documentation and commits are English first, then Chinese. Evidence must distinguish automated tests, read-only probes, dated manual results and unperformed VM scenarios. / 文档和提交英前中后，区分不同层级证据。
- Existing per-attempt CTS capture, old-host event unsubscription, fail-closed nonce checks, transactional disk-before-memory settings and natural-EOF stream cleanup must remain covered. / 保留并覆盖已有正确实现。
- Do not disable security tooling to obtain a commit. Investigate findings using documented configuration; do not alter global plugin state. / 不为提交关闭安全工具，不修改全局插件状态。
- Do not overwrite/delete divergent historical tags as part of ordinary sync. Preserve tag inventory; never push all local tags. / 普通同步不覆盖历史 tag，保留清单，禁止全量推送本地 tag。

## Review Focus / 容易遗漏的验收点

1. Cancel while listener probe/password modal/deferred dial is pending; old continuations must not create or dial a successor host. / 探测、密码框或延迟拨号期间取消，旧 continuation 不得操作新 host。
2. Drop the delivering pipe while replay is delayed, reconnect before unblocking replay, then prove the successor sees no old input or result. / 延时回放期间断线并先完成重连，新连接不得收到旧输入/结果。
3. A fresh firewall rule, a disabled firewall profile, a scoped Allow and an attribute-read failure must produce different correct decisions. / 缺失规则、禁用防火墙、限定 Allow、属性读取失败须正确区分。
4. Close/cancel settings after live preview or simulate a disk/DPAPI failure; persisted settings, active appearance and draft must remain consistent. / 实时预览后取消或保存失败，磁盘、界面和草稿应一致。
5. Exit/crash the primary with clone logoff disabled; input stops and Agent exits promptly without connecting to a reused PID or another launch. / 不注销分身时主程序退出/崩溃，Agent 及时停止且不绑定复用 PID 或其他启动。

## Recommended execution order / 推荐顺序

| Stage / 阶段 | Tasks / 任务 | Exit criterion / 阶段出口 |
|---|---|---|
| A — Immediate boundaries / 立即修复边界 | 1–3, 4 | Firewall verdict/repair safe; cancelled connections cannot revive; default tests isolated. / 防火墙安全、取消不复活、测试隔离。 |
| B — Input/Agent lifetime / 输入生命周期 | 5–8 | Agent replacement, per-connection replay, bounded sends and cursor/raw input races covered. / Agent 替换、回放隔离、有界发送与光标/线程竞态覆盖。 |
| C — Recovery and privileged paths / 恢复及提权 | 9–11 | Settings recovery, session targeting/launch and installer handoff verified. / 设置恢复、会话定位/启动和安装交接验证。 |
| D — Platform and reproducibility / 平台与工程化 | 12–14 | Supported runtime, deterministic CI/release scripts and corrected EN/ZH documentation. / 受支持运行时、可复现 CI/打包和准确双语文档。 |
| E — Acceptance and delivery / 集成与交付 | 15–16 | VM matrix passes, release candidate tied to SHA; publication separately authorized. / VM 矩阵通过，候选包绑定 SHA，发布按授权执行。 |

Tasks 1–4 are a cohesive first milestone. Tasks in B share pipe/Agent contracts and should land in sequence. C can be reviewed independently after the ownership contracts are fixed. Runtime migration stays separate so interop regressions can be attributed. / 1–4 构成首个里程碑，B 按序落地，C 可独立审阅，运行时迁移单独定位问题。

## File and responsibility map / 文件职责

| Existing area / 现有范围 | Focused additions / 必要新增 | Purpose / 职责 |
|---|---|---|
| `Services/EnvironmentVerifier.cs` | `Services/FirewallPolicy.cs`, `Services/SystemFixPlan.cs` | Typed rule snapshot/decision and ordered side-effect plan. / 类型化规则与有序变更。 |
| `Controls/RdpActiveXHost.cs`, `App/ConnectionController.cs` | `App/IRdpSessionHost.cs`, `App/ConnectionAttempt.cs` | Testable OCX boundary and owned connection attempt. / OCX 测试边界与尝试所有权。 |
| `Ipc/Pipes.cs`, `Services/AgentRunner.cs` | `Ipc/AgentLaunchDescriptor.cs`, `Services/AgentLifetime.cs` | Atomic grants, source-bound replay, owner identity and lease. / 原子授权、来源回放、owner 与 lease。 |
| `Input/MouseForwarder.cs`, `RawInputMonitor.cs`, `CursorCapture.cs` | Small internal input/cursor adapters in `Input/` | Deterministic side-effect tests, ordered bounded send. / 可控副作用和有序有界发送。 |
| `Services/Settings*.cs`, `Ui/SettingsWindow*` | Typed password decode result and save failure tests | Safe credential recovery and one settings commit. / 凭据恢复与一次事务保存。 |
| `Services/ProcessLauncher.cs` | Typed launch outcome and session resolver | Correct session/identity and delayed launch handling. / 正确会话/身份及慢启动处理。 |
| `tools/AkiSpace.SelfTest/` | Explicit pure/probe/UI modes | CI-safe defaults and opt-in integration. / CI 安全默认与集成入口。 |
| `.github/workflows/`, project files | `global.json`, `scripts/`, `CHANGELOG.md`, `SECURITY.md` | Supported SDK, reproducible packages and truthful project docs. / SDK、双包与项目文档。 |

A named addition may be folded into its owning file if it stays small; external interfaces and responsibilities below must remain the same. / 小型实现可放在原文件，但职责和外部接口须一致。

---

### Task 1: Isolate the default SelfTest and capture a reproducible baseline / 隔离默认测试

**Findings / 对应:** ST-03, delivery evidence gaps.  
**Files:** Modify `tools/AkiSpace.SelfTest/Program.cs`, `tests/AkiSpace.Tests/SettingsServiceTests.cs`; add `tests/AkiSpace.Tests/SelfTestIsolationTests.cs` and `docs/testing.md`.

**Interfaces:** SelfTest options `--pure`, `--probe-system`, `--ui-smoke`; default equals `--pure`. All settings instances consume an explicit per-run temporary directory. Existing mutation/E2E environment gates remain required inside the integration mode. / 默认纯测试，所有设置显式使用临时目录；原有修复/E2E 门控保留。

- [ ] Add an integration test launching the test runner in a child process with a sentinel production settings path. Assert no read/write of that path, unchanged bytes/mtime, no UI and exit 0 in pure mode. Introduce a test-only production-path provider rather than inspecting the developer profile.
- [ ] Extract pure assertions from machine probes/UI/E2E; isolate all settings directories and clean them in finally. A missing termsrv or listener is a probe result, not a pure-test failure.
- [ ] Reject unknown options; UI/probe execution is explicit. Never print decrypted values or JSON fragments containing credentials, even synthetic ones.
- [ ] Run `dotnet build AkiSpace.slnx -c Release`, the full xUnit suite, and `dotnet run --project tools/AkiSpace.SelfTest -c Release --no-build -- --pure`. Record SDK/SHA/TRX in a temporary evidence directory.

**Done / 完成:** Default invocation is isolated, deterministic, noninteractive and suitable for CI. / 默认入口隔离、确定、非交互且可在 CI 运行。

### Task 2: Correct firewall classification and validate the full rule / 修正防火墙判定

**Findings:** FW-01, FW-02; firewall scope verification.  
**Files:** Modify `Services/EnvironmentVerifier.cs`, `tests/AkiSpace.Tests/FirewallRuleValidationTests.cs`; create `Services/FirewallPolicy.cs`, `tests/AkiSpace.Tests/FirewallPolicyTests.cs`.

**Interfaces:** `FirewallRuleSnapshot` contains enabled/action/direction/protocol/ports/addresses/profiles plus application, service, interface types and interfaces; `FirewallPolicy.Evaluate(snapshot, port)` returns existing `FirewallRuleState`. `IFirewallStore` reads all app-owned rule snapshots, creates/updates/removes only app-owned rules and reports effective profile enablement. COM adapter stays internal. `ClassifyLookupFailure(Exception)` accepts mapped .NET exceptions as well as COMException. / 使用完整规则快照和纯函数，COM 留在 adapter。

- [ ] Write tests `BlockRule_Accepts`, `AllowRule_Rejects`, `MissingItem_FileNotFoundHResult_IsMissing`, `MissingCodeDuringActivation_IsUnknown`, `PropertyFailure_IsUnknown`, `AccessDenied_IsUnknown`. Pin Block=0, Allow=1, Inbound=1, TCP=6 to official SDK references.
- [ ] Only `Rules.Item` failure with documented not-found HRESULT `0x80070002` means Missing. Do not accept an unrelated FWP HRESULT without evidence from this API. Activation/enumeration/property errors remain Unknown.
- [ ] Validate exact target port, unrestricted remote/local addresses, no unexpected program/service/interface restrictions and all intended profiles. Normalize a profile bitmask containing Domain/Private/Public instead of requiring one presentation value. Reject ambiguous duplicates as repair-needed, never choose an arbitrary same-name rule.
- [ ] Separate configured-rule correctness from effective firewall profile enablement; a disabled firewall cannot yield a protected verdict. Define and document TCP/UDP coverage; provision app-owned TCP and UDP block rules for the configured listener port and verify both without deleting unrelated rules.
- [ ] Run the focused tests and full suite. Schedule real COM missing-rule, profile normalization and transport checks in Task 15; mocks do not close those integration items.

**Done:** Typed full-rule tests detect the original wrong enum and missing-rule defects; Unknown never authorizes mutation. / 测试能发现原错误，Unknown 不允许写系统。

### Task 3: Make system repair ordered, idempotent and honest / 安全编排系统修复

**Findings:** FW-03, SY-02, SY-03.  
**Files:** Modify `Services/EnvironmentVerifier.cs`, `Program.cs` fix mode, `Ui/SetupWindow.xaml.cs`; add `Services/SystemFixPlan.cs`, `tests/AkiSpace.Tests/SystemFixPlanTests.cs`.

**Interfaces:** `SystemFixPlan` consumes desired mode/effective port and a captured `SystemConfigurationSnapshot`; `ExecuteAsync(ISystemConfiguration, ct)` returns per-step `Applied/Unchanged/Failed/Skipped` outcomes with previous values for reversible changes. `ISystemConfiguration` owns registry/service/firewall operations, implemented by Windows adapters. / 先快照，再按依赖执行，结果类型化。

- [ ] Add failing tests: `FirewallFailure_DoesNotEnableRdpOrRestartService`, `UnknownState_PerformsNoMutation`, `SecondRun_PerformsNoChange`, `SecurityWriteDenied_ReportsFailure`, `StandardMode_PreservesWrapper`, `Cancel_SkipsRemainingSteps`.
- [ ] Preflight availability/permissions, establish and verify the app-owned firewall boundary, then apply listener/registry changes. Stop dependent steps on failure; never keep enabling/restarting after the protection step fails.
- [ ] Re-read TLS/NLA/encryption registry values before reporting success. Keep mode-specific Wrapper decisions explicit. Do not always enable ChildSession or disable its prerequisites in Standard mode.
- [ ] Remove English-display-name built-in rule deletion and its success prerequisite; manage only app-owned rules. Use structured process arguments and absolute System32 tools where external CLI remains necessary.
- [ ] Keep an old valid boundary until its replacement is verified. If a step partially fails, restore only values changed by this execution using the captured snapshot; report rollback failures. Never silently restore an old insecure posture or modify unrelated policy.
- [ ] Surface a concise localized step result and nonzero exit on incomplete repair. Full writes/service restart occur only in Task 15 VMs.

**Done:** Safe failure blocks subsequent exposure; repeated successful repair produces no firewall churn or unnecessary service restart. / 失败不继续暴露，重复执行无规则抖动或无谓重启。

### Task 4: Own the full connection attempt from request to terminal event / 完整连接所有权

**Findings:** RD-01 through RD-07. Fix the documented OCX state mapping first, then full controller ownership in the same milestone. / 先修正 OCX 三态映射，再在同一里程碑完成所有权。  
**Files:** Modify `App/ConnectionController.cs`, `Controls/RdpActiveXHost.cs`, `Services/ChildSessionManager.cs`, `Ui/UiShell.cs`; create `App/IRdpSessionHost.cs`, `App/ConnectionAttempt.cs`, `tests/AkiSpace.Tests/ConnectionControllerTests.cs`, `tests/AkiSpace.Tests/RdpConnectionStateTests.cs`; extend gate tests.

**Interfaces:** `ConnectionAttempt(long Id, ConnectionRequest Request, CancellationToken Token)` captures immutable settings, effective port and its host. `IRdpSessionHost` exposes typed `RdpConnectionPhase` (`Disconnected/Connecting/Connected`), terminal events, connect/disconnect and STA teardown. A host factory and `IRdpListenerProbe.IsActiveAsync(int port, CancellationToken)` are injectable. All controller state transitions run on the UI dispatcher. / 尝试捕获设置、端口和 host，使用明确连接阶段及可注入探测。

- [ ] Add controlled fake-host/probe tests: cancel during pending probe; disconnect before both deferred callbacks; A cancelled then B created; late A login/failure; B fails within five seconds; terminal notification exactly once; close/terminate cancels pending work. Assert no old continuation creates/dials B, no late Agent/auto-launch and no stale state update.
- [ ] Allocate attempt CTS/generation before any prompt/await. Recheck ownership after every modal/await/defer and immediately before side effects. Pass the captured host/request into delegates; never dial via mutable `_rdpHost` from an older delegate. Revoke ownership before COM disconnect or teardown.
- [ ] Compute effective port once: ChildSession uses OS port; Standard uses explicit override when configured, otherwise OS port. Probe the exact dial port with the attempt token.
- [ ] Map the documented OCX `Connected` short values explicitly, with tests for 0/1/2; a negotiation state must not be treated as login or disable its timeout. Keep phase active until a terminal event, not merely COM Connect returning.
- [ ] Replace timestamp failure suppression with host+attempt identity. Individual retry errors remain diagnostics; final exhaustion emits one failure. Reject late login and cancel/defer background launch work on owner revocation.
- [ ] Use one atomic gate/state or one STA-owned state machine; comparison and mutation cannot be separate unsynchronized operations. Keep existing attempt CTS binding and unsubscribe-before-dispose.
- [ ] Use the same bounded STA teardown policy for disconnect, timeout, reconnect and app close. Cancellation first, detach events/handles, then COM cleanup; a blocked COM call must yield an explicit bounded termination policy rather than an indefinite UI freeze. Never move STA COM disposal to arbitrary Task.Run.
- [ ] Run focused controller/state tests and full suite. Real COM disconnect/timeout behavior remains Task 15.

**Done:** Cancellation prevents all further attempt side effects; state/timeout reflects documented OCX phases; fake-host tests are deterministic. / 取消撤销全部后续副作用，状态和超时正确，测试可控。

### Task 5: Replace Agent grants atomically and refresh live pipe ACLs / 原子替换 Agent 授权

**Findings:** IP-01, IP-04.  
**Files:** Modify `Ipc/Pipes.cs`, `App/ConnectionController.cs`, `Input/MouseForwarder.cs`; add `tests/AkiSpace.Tests/PipeGrantRotationTests.cs`; extend nonce/handshake/lifecycle tests.

**Interfaces:** `PipeServer.ReconfigureAsync(AgentGrant grant, CancellationToken)` atomically owns expected nonce, allowed SID and launch identity; it cancels the pending listener/current connection and awaits release before restarting. `PipeConnection.LifetimeToken` cancels at EOF, revoke or dispose. Ordinary Game Mouse OFF keeps the same grant alive; new login/account change/owner close revokes it. / 新登录或改账户撤销授权；普通开关保留 Agent。

- [ ] Tests: rotate nonce with A connected → A ends, A retry rejected, B accepted; change SID with a pending listener → new ACL contains B and excludes A; change SID with an active connection → old connection revoked; repeated equivalent reconfigure is a no-op.
- [ ] Stop using unsynchronized field setters as live reconfiguration. Snapshot the full grant once per handshake/listener generation. SID and nonce must never come from different launches.
- [ ] Share actual stream-disposal completion between concurrent disposal callers; release once and await the same completion. Preserve natural-EOF regression and ensure the single-instance successor is not created early.
- [ ] Expose immutable authenticated connection identity in typed events; remove test-only global connection access from production orchestration. Reject remote network clients explicitly in the pipe security policy; do not assume a restricted user DACL alone proves local-only access. Verify first-instance/name collision behavior.
- [ ] Keep fail-closed nonce/ACL fallback and protected nonce creation. No logging of grant secrets. Run real same-user pipe tests; cross-user/remote tests in VM only.

**Done:** One launch owns one live Agent connection, and a changed grant cannot inherit an old listener's permissions. / 每个启动仅有一个授权连接，旧 DACL 不残留。

### Task 6: Bind replay and results to the delivering connection / 回放与结果绑定原连接

**Findings:** IP-02, IN-03.  
**Files:** Modify `Ipc/Pipes.cs`, `Services/AgentRunner.cs`, `Ipc/IpcProtocol.cs`, `Input/RawInputMonitor.cs`; extend `PipeLifecycleTests.cs`, `IpcProtocolTests.cs`; create `AgentReplayLifetimeTests.cs`.

**Interfaces:** Event `BatchReceived(PipeConnection source, RelativeMouseBatch batch)` preserves source. Queue entries `ReplayWork(source, batch)` link runner cancellation with `source.LifetimeToken`. Send results through `source.SendResultAsync(...)`, never the mutable client's current connection. Existing frame shape remains unless a separately justified version negotiation is needed. / 连接对象就是本地 epoch，不为隔离无故增加 wire 字段。

- [ ] Regression: A delivers a delayed batch, block before injection, drop A, connect B, then release the delay. Assert no A input after cancellation, no A result on B, B's first batch works, and sequence tracking resets. Repeat with nine queued old batches and a failed old replay.
- [ ] Use per-connection consumer/queue ownership or tagged work with a lifetime token; cancel in-flight pacing on EOF/revoke. Serialize revocation with admission of each SendInput group and send results only on its source. Input already admitted to an executing OS call cannot be recalled; no queued/delayed group may be admitted after revocation. Discard old work even if a successor is connected.
- [ ] Use asynchronous Channel reads with the actual scope token. Remove unsupported lost-wakeup and '~8 ms maximum replay' claims. Do not add a polling loop to compensate for a test counter or timeout issue.
- [ ] Specify monotonic Stopwatch units for sample deltas, independent of wall clock. Validate monotonicity, integer overflow and batch size; cap accepted total replay age at 50 ms and drop expired movement rather than blocking behind seconds-old input.
- [ ] Test timestamp conversion with a fake clock, huge/negative/out-of-order offsets and sequence reset. All injection tests use hooks; never send real desktop input in xUnit.

**Done:** Old input/results cannot migrate to a replacement pipe; pacing cannot hold the queue indefinitely. / 旧输入和结果不跨连接，异常 pacing 不阻塞。

### Task 7: Bound outgoing movement and fix cursor/raw-input races / 有界发送与输入线程

**Findings:** IP-03, IN-01, IN-02.  
**Files:** Modify `Input/MouseForwarder.cs`, `RawInputMonitor.cs`, `CursorCapture.cs`; create focused tests `MouseForwarderTests.cs`, `RawInputLifecycleTests.cs`, `CursorCaptureTests.cs`.

**Interfaces:** A single writer per pipe drains a bounded 256-entry queue with DropOldest for unsent movement. Small injectable input/cursor adapters expose registration, key/focus snapshot, clip/show and completion. Queue identity is the Task 5 connection; state transitions recheck epoch/block under the lock. / 每连接独立单 writer，外部 Win32 行为可注入。

- [ ] Test a stalled writer while producing more than 256 batches: bounded memory/pending work, ascending transmitted sequence, reported drops and no old send after revoke. Replace fire-and-forget send tasks with the owned writer.
- [ ] On Handled=false, immediately stop forwarding, clear pending deltas, and release cursor. A poll that sampled pre-failure state must recheck under the transition lock and cannot recapture. Old disconnect callbacks may clear only their own connection state.
- [ ] Extract subscription/timer references under lock, dispose/stop/join outside it. Serialize raw-device registration and removal by thread generation; no stale unregister can remove a replacement's INPUTSINK. A timed-out worker is not treated as fully stopped.
- [ ] Test stop while a handler is blocked on the forwarder gate, immediate re-enable, delayed worker exit, and exactly one live registration. Use synchronization barriers rather than sleeps.
- [ ] Replace ManualResetEventSlim timeout/dispose closures with completion Tasks whose lifetime outlives queued operations. Capture commands carry a cancellation/version; a timed-out capture cannot execute after Release. Test dispose racing enqueue and delayed completion; show/hide counts must pair on the owner thread.
- [ ] Run focused tests and full suite; real clip/focus/Alt/ShowCursor behavior needs Task 15 UI validation.

**Done:** Stalled IPC stays bounded, stopping input cannot break its successor, failure/cancel leaves the cursor released. / 积压有界，旧线程不破坏新线程，失败取消释放光标。

### Task 8: Tie Agent lifetime to its owner / Agent owner 与重复启动

**Findings:** IP-05; identity/namespace integration.  
**Files:** Add `Ipc/AgentLaunchDescriptor.cs`, `Services/AgentLifetime.cs`; modify `Program.cs`, `ConnectionController.cs`, `Pipes.cs`, `AgentRunner.cs`; add descriptor/lifetime tests.

**Interfaces:** Versioned protected launch descriptor contains nonce, pipe name, owner PID/start time/SID, target session ID and launch ID. CLI `--agent --launch-file <path>`; secrets remain off argv. `AgentLifetime` obtains a validated owner process handle where permitted; fallback is an authenticated heartbeat every 1 s with a 5 s lease. Per-owner launch lease prevents duplicate Agents. / 描述符受 DACL 保护，owner handle 优先，跨账户不可访问时用认证 heartbeat lease。

- [ ] Test descriptor parsing/maximum size/version, wrong owner/start time, PID reuse, owner exit, heartbeat expiry, and duplicate launch. Assert Agent ends within 5 s of owner loss, cancels replay and disposes its connection.
- [ ] Pass only approved launch/session data to background tasks. A late launch after attempt cancellation must be rejected or immediately revoked.
- [ ] Coordinate mutex and pipe identity: one GUI per Windows user across sessions, with a SID-scoped mutex/pipe name and a launch-specific owner ID. Do not change only Global to Local. Scope nonce directory/cleanup to the owner; never sweep another live owner's file.
- [ ] Ensure crash cleanup/lease expiry is bounded and stale descriptors cannot authenticate to a later primary. Preserve explicit nonce-rejection terminal behavior.
- [ ] Use process abstraction tests; actual cross-account handle rights, abnormal primary exit and two-user namespace tests are Task 15.

**Done:** Orphan/duplicate Agents stop promptly without retrying for ten minutes or taking another owner's pipe. / 孤儿和重复 Agent 及时结束，不占用其他 owner。

### Task 9: Recover credentials and save settings as one transaction / 凭据恢复与设置事务

**Findings:** ST-01, ST-02; mutable snapshot and theme-preview risks.  
**Files:** Modify `Services/SettingsProtection.cs`, `SettingsService.cs`, `Ui/SettingsWindow.xaml.cs`, `Common/ThemeManager.cs`, `Common/Loc.cs`; extend settings/protection tests; add settings-dialog state tests.

**Interfaces:** Password decode returns explicit `Empty/PlaintextLegacy/Decoded/Unavailable` with a value only on success. `SettingsService.Current` becomes an immutable/read-only snapshot or a defensive copy appropriate to this small object; `Update` remains the only mutation path. Save writes general settings/theme/language together; appearance applies after commit on the UI thread. / 密码状态类型化，设置统一入口，外观与普通设置一次提交。

- [ ] Test corrupt/foreign DPAPI → unavailable credential, next Standard connect prompts, no ciphertext submitted as a password, no credential values logged. Preserve the unreadable on-disk file/blob until the user explicitly replaces it or an intentional settings save occurs.
- [ ] Distinguish malformed JSON, access failure and crypto failure. Preserve a corrupt original in a scoped `.corrupt-*` backup before healing; do not overwrite an unreadable file merely because it was temporarily locked.
- [ ] Test disk write/replace/DPAPI failure leaves current settings and disk unchanged, dialog open with draft intact and localized error. Theme/language/general settings may not half-commit across three writes.
- [ ] Implement an explicit password clear/re-enter control; empty PasswordBox continues to mean keep, not an implicit clear. Validate username and enum/color-depth choices; reject unknown modes and invalid semantic values rather than only numeric clamp.
- [ ] Avoid full theme rebuild/settings writes for unchanged values. Preview cancel/X restores original theme/language without persisting; saving a preview commits once.
- [ ] Marshal subscribers that touch WPF/WinForms onto the dispatcher and unsubscribe controller listeners during shutdown. Subscriber failures must not turn a successful disk commit into a misleading save failure.
- [ ] Run focused tests/full suite; EN/ZH UIA tests use temporary settings.

**Done:** Credentials fail recoverably, save failures are visible, and snapshots/previews cannot silently mutate persisted state. / 凭据可恢复，错误可见，快照预览不污染持久化。

### Task 10: Make session resolution and Task Scheduler launch explicit / 会话识别与任务启动

**Findings:** SY-01; Standard RDP session-ID/identity uncertainty.  
**Files:** Modify `Services/ProcessLauncher.cs`, `ChildSessionManager.cs`, `Native/WtsApi.cs`, `ConnectionController.cs`; add `SessionResolverTests.cs`, `ProcessLauncherTests.cs`.

**Interfaces:** `ISessionResolver.ResolveAsync(ConnectionRequest, ct)` returns a session with verified ID/user SID/connection context. ChildSession uses the child-session API; Standard RDP uses OCX-reported session identity when available or verified WTS enumeration and rejects ambiguity. `LaunchResult` is `Started/Failed/Pending` plus task-instance ID/error; `LaunchRequest` carries executable, structured argv, expected SID/session/integrity and lifetime. / 不把 Standard 会话默认当 WTS child，也不只凭用户名猜测。

- [ ] Write mock tests for ChildSession, Standard with no WTS child, multiple candidate sessions, wrong SID, fast exit, queued start >2 s, failure and cancellation.
- [ ] Verify Task Scheduler principal and target session refer to the intended identity. `RunLevel=Highest` is not proof the right account/session ran. Make the supported privilege matrix explicit; fail with actionable UI if unavailable.
- [ ] Observe the instance returned by RunEx or an authenticated Agent startup ACK. Do not delete a queued task/nonce on an Unknown result. Bound pending lifetime to 30 s, then reconcile and clean by exact task identity; retain crash-expiry cleanup of only AkiSpace-owned tasks.
- [ ] Format argv through one tested Windows quoting routine. Record only safe launch diagnostics (task ID, SID/session, exit/error), never password/nonce.
- [ ] Recheck attempt ownership immediately before launch and after ACK; revoke/cancel any startup belonging to a superseded attempt. Manual and auto launch share the same semantics.
- [ ] Run mocked tests; verify actual identity, integrity and session under standard/admin accounts in Task 15.

**Done:** Started means observed execution in the intended identity/session; Pending is recoverable and cleanup does not race startup. / Started 有实际证据，Pending 可恢复且不会被过早清理。

### Task 11: Protect verified installer bytes through elevation / 安装包校验与提权交接

**Findings:** SY-04, SY-05.  
**Files:** Modify `Services/RdpWrapperInstaller.cs`, `Ui/SetupWindow.xaml.cs`, `Program.cs`; extend installer tests; add download/verified-launch tests.

**Interfaces:** Replace a bare path return with an owned `VerifiedInstaller` operation holding verification/launch lifetime. A trusted elevated helper verifies the fixed URL/version/hash policy again against its input and executes only the verified file; no arbitrary executable/hash pair from UI arguments. / 不再把校验过的裸路径当安全能力传递，提权端按固定策略重新验证。

- [ ] First verify authoritative upstream release/tag/asset existence and `-install/-offline` semantics. The review's 404 is not permission to repin. If the pin is unavailable, show a localized unavailable result and preserve the manual fallback.
- [ ] Download to a new empty staging directory and `.partial` file with size/time/cancellation limits; promote atomically only after hash verification. Cancellation must propagate, not become a hash mismatch/retry.
- [ ] Protect verified bytes against write/delete/rename until process handoff; rehash in the elevated trusted helper immediately before execution while retaining an appropriate non-write-shared handle. Verify Windows loader compatibility in VM. An owner-only DACL alone does not exclude another process of the same user.
- [ ] Test cached valid/mismatch, interrupted download, concurrent request, tamper after initial verification and tamper during UAC delay. No failed verification may call the launcher.
- [ ] Display upstream side effects (service restart/Defender exclusion), UAC cancellation and installation exit status; a successful process start is not installation success. Recheck environment after completion, on the UI dispatcher, with cancellation on window close.
- [ ] No actual installer runs on the developer host; VM acceptance and provenance evidence required before enabling the path.

**Done:** A valid hash cannot authorize different bytes through the elevation gap; unavailable upstream assets fail clearly. / 校验不能被替换字节绕过，上游不可用有明确结果。

### Task 12: Fix UI shutdown, diagnostics and localization gaps / UI 生命周期与双语

**Findings:** UI-01, UI-02, SY cancellation/reentrancy; remaining user-facing hardcoded diagnostics.  
**Files:** Modify `Ui/MainWindow.xaml.cs`, `SettingsWindow.xaml.cs`, `SetupWindow.xaml.cs`, `UiShell.cs`, `Common/Loc.cs`, `App/HotkeyManager.cs`; create window-lifetime tests/UIA scripts.

- [ ] Handle WM_QUERYENDSESSION as session-ending unconditionally; WM_ENDSESSION FALSE cancels that state. Test query/confirm/cancel/later manual close and LogoffOnExit=false. VM validates actual Windows shutdown order.
- [ ] Give SetupWindow one CTS and one current operation; prevent duplicate checks/install/fix actions, cancel on close and ignore old results. Environment probes accept cancellation between checks and subprocesses.
- [ ] Refresh Home/Standard warning after loading settings even when radio state does not change. Apply titlebar colors on every theme change and unsubscribe on close.
- [ ] Localize connection diagnostic strings and error/status outputs currently assembled in Chinese in `ConnectionController.cs:937`. Keep machine IDs/error codes stable and text EN/ZH.
- [ ] Guard hotkey/show callbacks after shutdown, surface hotkey registration conflicts, and test enable/disable/re-enable. Preserve modal ownership and tray disposal.
- [ ] UIA acceptance: EN/ZH × four themes, saved Standard on Home without wrapper, failed save, busy diagnostics close, settings cancel/X and launch error. Inspect text/rectangles locally; no screenshot upload.

**Done:** Window closure cancels work; errors and initial warnings are visible in both languages; OS ending is not user intent. / 关闭撤销工作，双语错误与警告可见，系统结束不误判。

### Task 13: Move to supported .NET and pin the build toolchain / 升级受支持运行时

**Findings:** .NET 8 EOL and implicit SDK.  
**Files:** Modify all three `.csproj`, `.github/workflows/ci.yml`, README/TECHNICAL requirements; create `global.json`, centralized shared build properties only if needed.

- [ ] Preserve green pre-migration evidence, then retarget all projects to `net10.0-windows` with x64 and existing WPF/WinForms interop. Pin an available .NET 10 SDK feature band and documented patch roll-forward; record exact effective SDK in CI.
- [ ] Review each package for supported .NET 10 versions and advisory status. Update only what the migration requires; record direct/transitive inventory and lock restores if adopted.
- [ ] Compile with warnings-as-errors; run all tests, isolated pure SelfTest and both publish modes. Treat WPF/WinForms/COM/DPAPI differences as migration failures, not waived warnings.
- [ ] Publish supported OS matrix: supported Windows 11 x64 plus specifically supported Windows 10 LTSC/ESU configurations; do not claim all Windows 10 releases. Keep compatibility and Microsoft support status distinct.
- [ ] Migration acceptance includes DPAPI reload from an existing test fixture, AxHost creation, clipboard output, UIA and packaged start on clean VM. Never copy a real user's settings into CI.

**Done:** Supported runtime and explicit SDK build from clean checkout; old encrypted test settings still decode under the same Windows user. / 干净环境可构建，受支持，既有加密测试设置兼容。

### Task 14: Establish CI, package and repository safeguards / CI 与交付

**Findings:** Delivery gaps 2–7.  
**Files:** Modify `.github/workflows/ci.yml`, `.gitignore`, README, TECHNICAL, `docs/index.html`; add `scripts/Test.ps1`, `scripts/Package.ps1`, `scripts/Smoke.ps1`, release workflow, `CHANGELOG.md`, `SECURITY.md`, Dependabot/CodeQL configs.

- [ ] CI: explicit SDK info; locked/controlled restore; Release build; xUnit; isolated pure SelfTest; focused coverage reports for state/IPC/system predicates. Upload TRX/coverage on failure as well as success, with retention and redaction. Use job timeout, concurrency cancellation and minimum read permissions.
- [ ] Upgrade action versions to supported Node versions and pin reviewed full commit SHAs. Keep pull-request jobs unable to publish. Run dependency advisory and redacted secret scans (fixtures classified as test data; historical real credentials remain findings).
- [ ] `Package.ps1 -Version <semver> -Commit <sha> -OutputDirectory release` produces win-x64 framework-dependent single-file and self-contained ZIPs from the same clean commit. Include license/EN-ZH instructions, manifest with SHA/SDK/TFM/publish flags and SHA256SUMS. Exclude logs/settings/nonce/dumps/keys/PDBs unless explicitly requested.
- [ ] `Smoke.ps1` extracts each ZIP in a new empty directory and starts an explicit noninteractive diagnostic entry with temporary settings; separately run UIA start/close on interactive VM. Validate archive entry list and hashes. Never run interpreters from an untrusted extracted working directory.
- [ ] Add `release/` ignore conventions while retaining a tracked README/manifest template if useful. Keep only current accepted packages locally; inspect and delete only known generated artifacts after success. No release rebuild from a dirty tree.
- [ ] Remove unsupported Channel/replay claims; update app/version/check count/runtime/security scope. Track repeatable UIA harness, and label historical manual tests by build/OS instead of implying they run in CI. Consolidate duplicate screenshot references where it removes a duplicated binary without changing visuals.
- [ ] After policy authorization, enable Dependabot alerts/updates, C# CodeQL and required CI for main. First verify jobs work; then enforce protection without blocking the sole maintainer. Preserve provider secret scanning/push protection.
- [ ] Inventory historical refs and retain the review's tag exceptions. Any tag reconciliation/history cleanup is a separate procedure; never include `push --tags` in package scripts.

**Done:** One documented clean-checkout pipeline produces reviewable evidence and both packages; cloud policies are configured only when authorized. / 单一可复现流程产出证据与双包，云端策略按授权应用。

### Task 15: Execute isolated Windows acceptance matrix / Windows VM 验收

**Files:** Add `docs/testing/windows-acceptance.md`, versioned local-only evidence manifest template; reuse scripts from Tasks 1/12/14.

- [ ] Prepare snapshot VMs: supported Windows 11 Home/Pro, EN/ZH coverage, native ChildSession without Wrapper and Standard RDP with verified unlock layer. Use temporary accounts; include normal-user/admin cases and optionally supported Windows 10 LTSC.
- [ ] Firewall: missing/allow/block/disabled/extra-port/scoped/duplicate rules, access denied/RPC failure, effective profile off, custom port, TCP+UDP, IPv4+IPv6, two repair runs. Confirm loopback works and a second VM cannot reach RDP. Save redacted before/after app-owned policy and rollback evidence.
- [ ] RDP: connect/cancel during every async phase, fast reconnect, wrong port/credentials, slow negotiation/timeout, late events, Wrapper conflict, terminate/close and owner shutdown. Assert OCX phase, UI state and active session identity match.
- [ ] Agent/input: old Agent on relogin, SID change while listening, delayed replay across reconnect, blocked SendInput, Alt/focus, ON/OFF/ON, raw thread restart, primary crash with LogoffOnExit=false and duplicate launch. All injected movement stays inside the test VM.
- [ ] Session/launch: verify actual SID/session/integrity, scheduler delayed queue and fast exit, Agent ACK, pending cleanup and no orphaned task/nonce.
- [ ] Installer: pin/provenance, UAC cancel, tamper rejection, intended install/uninstall/rollback only in snapshot VM; verify service/firewall/Defender changes are disclosed and recorded.
- [ ] UI/packages: EN/ZH/four themes, light titlebars, save/cancel/failure, hotkey conflicts, screenshot clipboard Bitmap+PNG, DPI125%/150%, maximize/minimize/tray, both package variants and clean exit.
- [ ] Each row records commit, OS/build, configuration, expected/actual, pass/fail/skip and evidence path. A skipped critical RDP/COM/input row blocks a claim of complete validation; fix or report it explicitly.

**Done:** All safety/lifetime critical rows pass on specified VM builds, and snapshots restore without affecting the host. / 指定 VM 全部关键项通过且可还原。

### Task 16: Review, controlled delivery and optional history response / 审阅交付及历史处置

- [ ] Review changed diffs against every finding ID and regression test. Re-run final Release/full tests/pure SelfTest/package smoke once after the final change. Capture clean commit provenance and outstanding limitations.
- [ ] Akiro tests ready-made files in `release/`. After explicit publication authorization: commit in the feature branch, push normally, verify required CI, integrate by approved workflow, tag only the accepted SHA and publish both ZIPs+hashes with EN-first/ZH notes. Do not reuse the old unsupported 0.8.3 release claims.
- [ ] Choose release semver only after final scope is known; supported-runtime requirement and protocol/launch-descriptor changes must be stated. Do not publish an intermediate old package just to align version labels.
- [ ] Credential owner rotates the affected password and verifies old access is revoked. Provide a redacted `git-filter-repo`/BFG plan with mirror backup, affected refs/forks/caches, verification and coordination. Execute history rewrite/force push only under a separate explicit approval; deletion alone cannot revoke copied secrets.
- [ ] Retain only required local artifacts/evidence; inspect each target before cleanup. Never upload memory dumps, credentials, user settings or private test screenshots.

**Done:** Actual released SHA, CI URL, package hashes and validation limitations are reported truthfully; history cleanup remains separate unless approved. / 如实交付发布 SHA、CI、校验和及限制，历史清理单独授权。

## Validation commands / 验证命令

Before migration / 迁移前:

```powershell
dotnet build AkiSpace.slnx -c Release
dotnet test tests/AkiSpace.Tests/AkiSpace.Tests.csproj -c Release --no-build --logger trx
dotnet run --project tools/AkiSpace.SelfTest -c Release --no-build -- --pure
dotnet list AkiSpace.slnx package --vulnerable --include-transitive
```

The `--pure` command is valid only after Task 1 implements it. Before that, compile SelfTest without running it. After Task 13 use the pinned SDK and new TFM; scripts must derive output paths rather than hard-code `net8.0-windows`. / `--pure` 须 Task 1 实现后运行，此前仅编译；迁移后从项目推导路径。

## Rollback / 回滚

- Each task is an independently reviewable change. Revert its source commit(s) normally; do not rewrite shared history. Runtime migration remains one separate review unit. / 任务独立可审阅，正常 revert，运行时迁移独立。
- No host system mutation during implementation. VM system state rolls back by snapshot; repair code also records/restores only owned changes. A system rollback is not `git revert`. / 实施不改宿主，VM 用快照，代码只还原自有变更，Git 回滚不等于系统回滚。
- Keep the last accepted release artifact and hash until the new VM/package gate passes. A previous release built on an EOL runtime is a compatibility fallback, not a newly recommended secure version. / 新版验收前保留旧验收包；EOL 旧包只能作兼容回退。
- Keep old settings original/backup until migration/recovery tests succeed. Do not log their contents. / 设置迁移前保留原件，禁止内容日志。
- Cloud policy changes have a saved before/after inventory and explicit revert instructions. Historical tags/credentials never change through the ordinary rollback path. / 云端策略记录前后及还原，历史 tag/凭据不走普通回滚。

## Approval scope / 待批准范围

Recommended approval: Tasks 1–14 code/tests/docs on an isolated branch, followed by Task 15 only in available disposable VMs. Release/CI dispatch/cloud policy enforcement, real installer execution, credential rotation and history rewrite retain their explicit authorization boundaries. If VM infrastructure is unavailable, finish the mocked implementation and release candidates, mark integration rows unverified, and do not claim the entire project has been validated. / 建议批准 1–14 的代码测试文档，15 仅在可用隔离 VM 执行；发布、云端策略、真实安装、凭据轮换及历史重写保留各自授权边界。无 VM 则交付候选包与未验证清单，不宣称全项目验收完成。
