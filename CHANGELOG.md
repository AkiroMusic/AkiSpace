# Changelog

## 0.9.0 — 2026-12-19

### English

**Runtime**
- Moved all projects to .NET 10 LTS (`net10.0-windows`), pinned SDK via `global.json`; CI builds/tests on .NET 10.
- Fixed .NET 10 WinForms analyzer/interop issues (designer serialization metadata, `QueryInterface` in-parameter).

**Connection lifecycle**
- Parse MSTSC's documented `Connected` phases: 0 disconnected, 1 connected, 2 establishing. Phase 2 no longer reports "connected" or disables the 30 s watchdog.
- Added attempt ownership: a revoked attempt's queued connect body and late login/failure events cannot mutate a successor, launch the agent, or auto-launch a program.
- Unified the listener-probe port with the actual dial port.
- Retry exhaustion now emits a terminal failure; the 5-second timestamp suppression was replaced by attempt identity.

**Firewall / environment repair**
- Fixed the inverted firewall action check (`NET_FW_ACTION_BLOCK` is 0, Allow is 1).
- Missing-rule classification uses the documented `ERROR_FILE_NOT_FOUND` (including .NET's `FileNotFoundException`); other failures fail closed.
- Full attribute validation (exact port, addresses, profiles, protocol, program/service/interface narrowing).
- App-owned TCP + UDP block rules; Windows' localized built-in rules are no longer inspected/deleted.
- Dependency-ordered repair: firewall boundary first; on failure, RDP enable/restart are skipped and this run's registry changes are restored.
- Registry writes are verified by read-back; security hardening no longer reports unconditional success.

**Agent / input pipeline**
- Grant rotation now revokes an already-authenticated agent and starts a new listener generation; live SID changes use the same path.
- Per-connection replay: batches/results bind to the delivering `PipeConnection`; stale work is canceled on drop and results never ride a successor.
- Bounded (256) ordered outbound queue on the primary; oldest unsent movement is dropped, transmission order is preserved.
- Corrupt connection disposal awaits the same completion; EOF/IO/cancel release the pipe handle exactly once.
- Agent launch uses a protected single-use descriptor (nonce/pipe/owner/session/heartbeat), a per-launch mutex and a cross-account heartbeat; orphans stop promptly.
- Monotonic timestamps and a 50 ms replay window cap; peer-controlled timestamps cannot park replay.
- Raw-input stop no longer joins while holding the forwarder lock; stale threads cannot unregister a replacement's registration. Cursor operations use lifetime-safe completion and stale capture commands are skipped.

**Settings / UI / delivery**
- DPAPI failure yields an unavailable credential (empty value, re-prompt) instead of using ciphertext as a password; the blob is preserved until explicit replacement/clear. Added a Clear saved password control.
- Settings save is one transaction including theme/language, with visible errors and the draft retained; cancel/X restores previews.
- SelfTest defaults to isolated `--pure`; system probes/UI/E2E are explicit.
- WM_QUERYENDSESSION handling fixed; light-theme title bar; initial Home/Standard warning; localized connection diagnostics.
- CI uploads TRX evidence, runs pure SelfTest; manual package workflow plus checksummed package/smoke scripts.
- Documentation corrected: .NET 10, 11 checks, TCP+UDP firewall posture, 166 tests, removed unsupported Channel lost-wakeup/replay-boundary claims.

**Validation**
- Local: Release build 0 warnings/errors; 166/166 tests; SelfTest `--pure` passes.
- Not performed in this change: real RDP, COM firewall mutation, cross-account pipe ACL, cross-session SendInput. These require the VM matrix in `docs/testing/windows-acceptance.md`.

### 中文

- 全项目迁移至 .NET 10 LTS，固定 SDK；CI 使用 .NET 10。
- 修正 MSTSC 三态（建立中不再显示已连接/关闭超时），引入连接尝试所有权，统一探测与拨号端口。
- 修正防火墙 Block/Allow 枚举与缺失规则错误码，完整属性校验，TCP+UDP 双规则；修复顺序改为先安全边界，失败即跳过启用/重启并回滚本次注册表更改。
- Agent 授权轮换会撤销旧连接；回放与结果绑定来源连接；主进程发送有界有序；Agent 启动使用受保护描述符、owner 心跳与重复启动互斥。
- DPAPI 失败不再把密文当密码；设置单事务保存并显示错误；SelfTest 默认隔离；修复关机消息、浅色标题栏与首次警告。
- 新增 CI 证据归档、手动打包/冒烟脚本；文档同步为 .NET 10、11 项检查、TCP+UDP 与 166 项测试。
- 未在本轮执行：真实 RDP、COM 防火墙写入、跨账户 ACL、跨会话 SendInput；见 VM 验收文档。
