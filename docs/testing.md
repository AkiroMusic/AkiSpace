# Testing / 测试

## Automated suite / 自动化测试

```powershell
dotnet build AkiSpace.slnx -c Release
dotnet test tests/AkiSpace.Tests/AkiSpace.Tests.csproj -c Release --no-build
```

The suite uses only temporary settings directories and mocked transport/input boundaries.
It never writes the real registry, firewall or services, and never injects real desktop
input.

## SelfTest modes / SelfTest 模式

```powershell
# Default-equivalent: pure logic only, isolated temporary settings
dotnet run --project tools/AkiSpace.SelfTest -c Release -- --pure

# Read-only machine probes (WTS/registry/service/firewall reads, TCP listener probe)
dotnet run --project tools/AkiSpace.SelfTest -c Release -- --probe-system

# Interactive UI smoke (separate opt-in)
dotnet run --project tools/AkiSpace.SelfTest -c Release -- --ui-smoke

# Real RDP E2E (requires all gates below)
$env:AKISPACE_SELFTEST_ALLOW_E2E = "1"
$env:AKISPACE_E2E_USER = "<clone-account>"
$env:AKISPACE_E2E_PASSWORD = "<generated-test-password>"
dotnet run --project tools/AkiSpace.SelfTest -c Release -- --e2e
```

`AKISPACE_SELFTEST_ALLOW_FIXES=1` is required for the host-mutating `ApplyAllFixes` path and
must only be used on a disposable VM snapshot. The E2E requirement needs
`AKISPACE_SELFTEST_ALLOW_E2E=1`, credentials from environment variables, an interactive
session and an active listener.

## Packaging / 打包

```powershell
./scripts/Package.ps1 -Version 0.9.0 -OutputDirectory release
./scripts/Smoke.ps1 -ReleaseDirectory release
```

Both ZIPs are produced from the same commit; `manifest.json` and `SHA256SUMS.txt` record the
SHA/SDK/TFM/hashes. Smoke verifies hashes and runs a non-interactive `--agent` startup probe
on each package.

## Integration boundary / 集成边界

The cases in `docs/testing/windows-acceptance.md` require disposable Windows VMs and are not
executed by CI. Do not describe a release as fully validated until those rows have recorded
evidence for the released commit.
