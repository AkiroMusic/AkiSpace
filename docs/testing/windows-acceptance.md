# Windows Acceptance Matrix / Windows 验收矩阵

Status values: **Not executed**, **Pass**, **Fail**, **Blocked**. This file records the
required evidence; an empty evidence column means the row has not been run. CI does not
execute any row in this document.

| ID | Scenario / 场景 | Expected / 预期 | Status | Evidence |
|---|---|---|---|---|
| FW-1 | Fresh machine, no app rule | Lookup classifies Missing; TCP+UDP rules created and verified | Not executed | commit/OS/profile |
| FW-2 | Existing Allow rule with app name | Classified Incorrect, replaced; no success reported before read-back | Not executed | before/after policy |
| FW-3 | Attribute read fails (ACL/RPC) | Unknown; no delete/create | Not executed | error + policy unchanged |
| FW-4 | Firewall profile disabled | Repair refuses and does not enable/restart RDP | Not executed | profile state + reg |
| FW-5 | Custom port, scoped rules | Exact port matched; extra-port/range rejected | Not executed | rule dump |
| FW-6 | Two repair runs | Second run is idempotent (no churn) | Not executed | creation times |
| FW-7 | Remote peer IPv4/IPv6 TCP+UDP | Peer cannot connect; loopback RDP works | Not executed | two-VM log |
| FW-8 | Built-in localized rule present | App does not delete it; block still wins | Not executed | EN + ZH VMs |
| RD-1 | Connect / cancel during each async phase | No successor host is dialed/torn down; late events ignored | Not executed | app log + UI |
| RD-2 | Disconnect then reconnect within 5 s; new dial fails | New failure surfaced exactly once | Not executed | UI/log |
| RD-3 | Control parked in phase 2 | UI stays connecting; 30 s timeout fires and tears down | Not executed | OCX state/log |
| RD-4 | Wrong port / wrong credentials / slow broker | Actionable failure, no orphan retry | Not executed | app log |
| RD-5 | Standard RDP and ChildSession | Intended mode connects; Wrapper conflict is actionable | Not executed | OS/build |
| AG-1 | Relogin with old agent connected | Old agent revoked; new agent connects | Not executed | pipe log |
| AG-2 | Clone username/SID changed while listening | New listener ACL grants new SID, old access gone | Not executed | ACL dump |
| AG-3 | Delayed replay across reconnect | No stale injection, no old result on successor | Not executed | hook counters |
| AG-4 | SendInput blocked (UIPI) | Handled=false; forwarding stops; cursor released | Not executed | result/log |
| AG-5 | Primary crash with LogoffOnExit=false | Agent stops within grace; no orphan | Not executed | process list |
| AG-6 | Duplicate agent launch | Second agent exits | Not executed | exit code/log |
| IN-1 | ON/OFF/ON with raw handler blocked | Replacement thread receives input; cursor not stuck | Not executed | input counters |
| IN-2 | Alt/focus loss/restore | Cursor release/recapture correct, no stuck hide | Not executed | visual + log |
| LA-1 | Task Scheduler delayed start >2 s | Pending kept, then observed; no deleted launch | Not executed | task history |
| LA-2 | Fast-exit program | Started reported via LastTaskResult; no false failure | Not executed | task history |
| LA-3 | Intended user/session/integrity | Process runs as clone account in target session | Not executed | Process Explorer/WMI |
| IN-3 | Installer tampered between check and UAC | Launch refuses; hash unchanged | Not executed | hash/log |
| IN-4 | Upstream 2.15 asset unavailable | Clear failure; no repin/execution | Not executed | network log |
| UI-1 | EN/ZH × four themes | Text/layout/title bar correct; no clipped rows | Pass (partial, host machine 2026-11-28, build v0.9.0 dirty worktree, EN+ZH live toggle, Pearl Mist light preview + cancel; UIA text dump + screenshots) | session log + this row |
| UI-2 | Save failure + Cancel/X preview | Visible error; draft retained; previews reverted | Pass (partial, host machine 2026-11-28: Cancel/X restored dark theme + EN; Save-failure path not triggered) | session log |
| UI-3 | OS shutdown vs user close | LogoffOnExit only for user close; cancelled shutdown restores | Pass (partial, host machine 2026-11-28: user close exited cleanly, log shows controller → tray → shell shutdown, `AkiSpace exited cleanly`) | %LOCALAPPDATA%/AkiSpace/logs |
| UI-4 | First Standard-RDP connect prompts for password | Empty stored credential prompts before probing; entered value persists DPAPI-encrypted | Pass (host machine 2026-11-28: password window on Connect with empty settings; isolated settings file stored `DPAPI:`-prefixed value, plaintext absent) | isolated settings dir (removed) |
| UI-5 | Connect without listener | Listener probe failure surfaces localized warning, state resets to "RDP not ready", buttons recover, no crash | Pass (host machine 2026-11-28) | UIA dump + screenshot |
| UI-6 | Env Check window | 11 checks render; firewall row shows `rules=…, profiles enabled=…`; verdict card correct for Home without unlock layer | Pass (host machine 2026-11-28) | UIA dump + screenshot |
| UI-7 | Password prompt layout | Prompt window height fits its content | Pass (fixed 2026-11-28: root cause `SizeToContent="Height"` interacting with `WindowChrome`; fixed height applied, re-verified in GUI — window now 322 px with compact content) | screenshot in session record |
| PK-1 | Both ZIPs on clean VM | Start, screenshot clipboard Bitmap+PNG, clean exit | Not executed | hashes + log |
| PK-2 | Non-ASCII/space path | Packages start and operate | Not executed | path + screenshot |

Record the commit SHA, Windows build, clone mode, account type and evidence path for every
row. A release note must not claim a row that remains **Not executed** or **Blocked**.

### Host-machine acceptance session (2026-11-28)

- Build: v0.9.0 candidate ZIP (single-file), dirty worktree on `fix/project-hardening-20261120`.
- Isolation: `AKISPACE_SETTINGS_DIR` pointed at a temp directory (the user's real settings
  were not touched); the app was launched from an unpacked release ZIP.
- Covered: main-window render, EN↔ZH live toggle, Env Check (11 checks incl. the new
  firewall row format), Settings first-open Home warning, light-theme preview + cancel,
  first-connect password prompt, listener-down failure path, DPAPI-at-rest check, clean
  exit with ordered shutdown log.
- Found: password prompt window is drastically taller than its content (UI-7) — **fixed
  during the session** (fixed height; re-verified in GUI). Everything else passed.
- Not covered here (needs VM): FW-1…FW-8, RD-1…RD-5, AG-1…AG-6, IN-1/IN-2, LA-1…LA-3,
  IN-3/IN-4, PK-1/PK-2 interactive portions.
