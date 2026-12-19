# Implementation Report — 2026-11-20

**Branch:** `fix/project-hardening-20261120`  
**Base commit:** `53529758160fcd91482f65632409648873b5a92c`  
**State:** uncommitted working tree (no commit/push/release was performed). Packages were built from this dirty tree; `release/manifest.json` records `dirty: true`.  
**Scope:** Tasks 1–14 implemented and locally verified; Task 15 (Windows VM matrix) not executed; Task 16 publication/history actions not performed.

## Verification evidence / 验证证据

| Check | Result |
|---|---|
| `dotnet build AkiSpace.slnx -c Release` | 0 warnings, 0 errors (`.NET 10.0.403`) |
| `dotnet test … -c Release` | 166 passed, 0 failed, 0 skipped |
| SelfTest `--pure` | `ALL SELF-TESTS PASSED` (no production settings touched) |
| SelfTest `--probe-system` (read-only) | 11 checks ran; new COM path classified the existing app rule as `Incorrect`, UDP as `Missing`, and reported all firewall profiles disabled — **no rule/service/registry writes** |
| `scripts/Package.ps1` | both ZIPs produced from this commit+working tree |
| `scripts/Smoke.ps1` | hashes OK; both packages start and exit 2 on `--agent` probe |
| Package SHA-256 | single-file `2c0897279f95b162cdd2727f83d4f5dc6d00252136b55da2bdd5d29fb5870c82`; with-deps `97a423ee65b1c482c918137bdbb9bea76055c70b03ff1e90908af2d91be5b17a` |
| Not performed | real RDP, COM firewall mutation, cross-account ACL, cross-session SendInput, installer execution, UAC, CI run, cloud setting changes |

## Task status / 任务状态

| Task | Status | Implemented | Evidence / limitations |
|---|---|---|---|
| 1 SelfTest isolation | Done | `--pure` default, `--probe-system`, `--ui-smoke`, `--e2e`; temp settings; isolated child-process regression | `SelfTestIsolationTests`, `docs/testing.md` |
| 2 Firewall policy | Done (unit + read-only COM) | Full snapshot (action=0, direction, protocol, local/remote ports, addresses, profiles, program/service/interfaces), documented missing rule (`0x80070002`/`FileNotFoundException`), TCP+UDP | 44 firewall tests; read-only probe on this host returned `Incorrect/Missing` with profiles disabled; real create/repair in VM |
| 3 Ordered repair | Done (unit) | Firewall first; failure skips enable/restart; registry read-back and rollback; no built-in rule deletion; no unconditional security success | `SystemFixPlanTests`; real writes/restart in VM |
| 4 Connection ownership | Done (unit) | MSTSC 0/1/2 phases, attempt registry, late-event rejection, probe/dial port unification, one terminal failure, generation-aware agent/auto-launch | `ConnectionLifecycleTests`; full fake-AxHost controller test not built; COM hang preemption still bounded only by process exit |
| 5 Grant rotation | Done (unit) | `ReconfigureAsync` stops listener, revokes live connection, applies new nonce/SID; shared disposal completion; lifetime token | `PipeGrantRotationTests`; cross-user ACL requires VM |
| 6 Connection-bound replay | Done | Batch carries source connection; replay/result linked to source token; sequence reset; 50 ms stale cap; 50 ms delay cap; monotonic timestamps | `PipeLifecycleTests`, `AgentHandoffTests`; no wire session id (local epoch design) |
| 7 Bounded sends / input races | Done (partial test) | 256-entry ordered sender; drop-oldest; failure latch recheck; raw-input registration generation; lock-free stop; cursor operation versions | `OutboundBatchQueueTests`; Win32 clip/show behavior requires VM |
| 8 Agent lifetime | Done (partial) | Protected single-use descriptor (nonce/pipe/owner/session/heartbeat), per-launch mutex, heartbeat monitor, PID/start check | `AgentHandoffTests`; cross-account heartbeat ACL not VM-tested; heartbeat file uses inherited PROGRAMDATA ACL |
| 9 Credential/settings | Done (partial) | Typed DPAPI decode; unavailable credential re-prompts; blob preserved until explicit clear/replace; clear button; one settings transaction incl. theme/language; visible save error | 14 settings tests; `Current` remains a mutable reference (not changed); save-failure UI not automated |
| 10 Session/launch | Done (partial) | WTS inventory + resolver (child first, then exactly one active clone-account session); LaunchStatus Started/Pending/Failed; pending cleanup; no delete on unknown | `SessionResolverTests`; real WTS/identity/session matrix not run |
| 11 Installer handoff | Done (partial) | `.partial` download, held read handle denying write/delete, re-hash before elevation, cache validation | 15 installer tests; no separate elevated trusted helper; upstream 2.15 asset returned 404 during review and was not repinned |
| 12 UI lifecycle | Done (partial) | WM_QUERYENDSESSION fix, theme-aware titlebar, initial Home warning, SetupWindow CTS/re-entrancy, localized connection diagnostics | Code review/UIA not run in this session |
| 13 .NET 10 | Done | All projects `net10.0-windows`, packages 10.0.0, `global.json`, CI SDK 10 | Release build/tests pass; DPAPI compatibility with an existing user profile not exercised |
| 14 CI/package/docs | Done (local) | CI TRX + pure SelfTest, manual package workflow, package/smoke scripts, CHANGELOG/SECURITY/testing docs, corrected README/TECHNICAL/Pages | CI actions upgraded to v7/v6 (not run remotely); release/ ignored; docs limited to verified claims |
| 15 Windows VM matrix | Not executed | Matrix written in `docs/testing/windows-acceptance.md` | No disposable VMs available |
| 16 Review/delivery | Partially done | Diff/report prepared; packages ready in `release/` | No commit/push/tag/release; credential rotation and history rewrite remain separate approvals |

## Deliberate deviations / 明确偏差

1. **No full `IRdpSessionHost` fake controller suite.** AxHost/ActiveX cannot be constructed in unit tests without heavy interop; attempt ownership and phase mapping were extracted and tested, while remaining controller wiring is covered by static review. A VM/rig test is still required for real COM event ordering.
2. **COM teardown cannot be preempted safely on another thread.** STA COM disposal must stay on the UI thread; a wedged COM call can still block until the process exit watchdog. The timeout path cancels/normalizes state first, but no in-process hard kill was invented.
3. **Local connection epoch instead of a wire session id.** The delivering `PipeConnection` is the epoch; results are sent on the same object. This avoids a protocol change while satisfying the stale-result requirement.
4. **Heartbeat ACL inherits `%PROGRAMDATA%\AkiSpace` permissions.** Only a timestamp is stored, not the nonce; cross-account access must be confirmed on the VM matrix.
5. **Installer upstream 404 was not "fixed" by repinning.** The pinned release/asset could not be confirmed in this network; changing the pin without authoritative verification would be worse. The elevated launch also lacks a separate trusted re-verification helper; the held-handle/rehash reduces but does not eliminate the handoff window.
6. **`SettingsService.Current` remains a mutable reference.** High-frequency readers made a per-read deep clone unattractive; transactional writes and tests cover the persistence path, but the immutable-snapshot item is not complete.
7. **Cloud safeguards not changed.** `main` protection, Dependabot/CodeQL enabling require explicit repository-policy authorization. CI files are prepared but unexecuted.
8. **Historical credential exposure remains.** Current source no longer contains the literal; rotation and any history rewrite remain the owner's separate decisions. No force push was performed.

## Ready for acceptance / 待验收

- Review the working-tree diff; run `scripts/Test.ps1 -Configuration Release`.
- Run `scripts/Smoke.ps1 -ReleaseDirectory release` for the packaged candidates.
- Complete `docs/testing/windows-acceptance.md` in disposable VMs before any release claim.
- If approved, the next step is a normal commit/push/CI on this branch, then tag/release only the accepted SHA.

## GUI acceptance session (2026-11-28) / GUI 验收轮

Akiro authorized self-acceptance via computer-use on the idle host machine. The packaged
single-file candidate ran with `AKISPACE_SETTINGS_DIR` pointed at a temp directory (the
real user settings were never touched); both acceptance directories were removed afterwards.

**Passed:** main-window render (Aurora Dusk, full toolbar/status bar, v0.9.0), EN↔ZH live
toggle, Env Check 11 checks incl. the new `rules=…, profiles enabled=…` firewall row,
Settings first-open Home warning (UI-02 verified in GUI), Pearl Mist light preview + cancel
restore, first-connect password prompt (no default credential), listener-down failure path
with clean state recovery, DPAPI-at-rest (`DPAPI:`-prefixed on disk, plaintext absent),
clean exit with ordered shutdown log.

**Found and fixed in-session:** the password prompt window stretched to ~1450 px with
content in the top ~230 px — root cause is `SizeToContent="Height"` interacting with the
`WindowChrome` in `ChromeWindow` (a known WPF interaction); fixed with an explicit height
and re-verified in the GUI (window now 322 px, compact). Repackaged; the acceptance-matrix
row UI-7 records the fix.

Final package SHA-256 (v0.9.0, dirty-worktree candidates):
- single-file `dc881427a44d095ca5100e4a6c7795c2af3265a793bbd76509a5c359798c7933`
- with-deps `d2e72984a5dfe65c693d1390c81724cb4b8a5007834bdf94696263052ddf189e`
