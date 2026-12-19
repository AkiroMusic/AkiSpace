param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    dotnet --info
    dotnet build AkiSpace.slnx -c $Configuration --nologo
    dotnet test tests/AkiSpace.Tests/AkiSpace.Tests.csproj -c $Configuration --no-build --nologo `
        --logger "trx;LogFileName=test-results.trx" --results-directory TestResults
    dotnet run --project tools/AkiSpace.SelfTest -c $Configuration --no-build -- --pure
    if ($LASTEXITCODE -ne 0) { throw "SelfTest pure mode failed" }
}
finally {
    Pop-Location
}
