param(
    [string]$ReleaseDirectory = "release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root $ReleaseDirectory
$sums = Join-Path $out "SHA256SUMS.txt"
if (-not (Test-Path $sums)) { throw "SHA256SUMS.txt missing in $out" }

# Verify every recorded hash before extracting anything.
foreach ($line in Get-Content $sums) {
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $parts = $line -split "\s+", 2
    $expected = $parts[0].ToLowerInvariant()
    $name = $parts[1].Trim()
    $path = Join-Path $out $name
    if (-not (Test-Path $path)) { throw "missing package: $name" }
    $actual = (Get-FileHash -Algorithm SHA256 $path).Hash.ToLowerInvariant()
    if ($actual -ne $expected) { throw "hash mismatch for $name" }
    Write-Host "hash OK: $name"
}

$temp = Join-Path ([System.IO.Path]::GetTempPath()) ("akispace-smoke-" + [Guid]::NewGuid().ToString("N"))
try {
    New-Item -ItemType Directory -Force -Path $temp | Out-Null
    Get-ChildItem $out -Filter "*.zip" | ForEach-Object {
        $dest = Join-Path $temp $_.BaseName
        Expand-Archive -Path $_.FullName -DestinationPath $dest
        $exe = Join-Path $dest "AkiSpace.exe"
        if (-not (Test-Path $exe)) { throw "AkiSpace.exe missing from $($_.Name)" }

        # Non-interactive startup probe: --agent without a launch file must print
        # an error and exit 2. This proves the packaged runtime loads.
        $info = New-Object System.Diagnostics.ProcessStartInfo
        $info.FileName = $exe
        $info.Arguments = "--agent"
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $process = [System.Diagnostics.Process]::Start($info)
        if (-not $process.WaitForExit(15000)) {
            $process.Kill($true)
            throw "packaged app did not exit on --agent probe: $($_.Name)"
        }
        if ($process.ExitCode -ne 2) {
            throw "packaged app exited $($process.ExitCode), expected 2 (missing launch file): $($_.Name)"
        }
        Write-Host "startup probe OK: $($_.Name)"
    }
}
finally {
    Remove-Item -Recurse -Force $temp -ErrorAction SilentlyContinue
}
