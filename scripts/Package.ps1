param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [string]$OutputDirectory = "release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $versionText = $Version.TrimStart("v")
    $out = Join-Path $root $OutputDirectory
    $stage = Join-Path ([System.IO.Path]::GetTempPath()) ("akispace-package-" + [Guid]::NewGuid().ToString("N"))
    $singleDir = Join-Path $stage "single-file"
    $depsDir = Join-Path $stage "with-deps"
    New-Item -ItemType Directory -Force -Path $out, $singleDir, $depsDir | Out-Null

    $project = "src/AkiSpace/AkiSpace.csproj"
    $common = @("-c", "Release", "-r", "win-x64", "--nologo",
                "-p:Version=$versionText", "-p:DebugType=None", "-p:DebugSymbols=false")

    dotnet publish $project @common --self-contained false `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $singleDir
    if ($LASTEXITCODE -ne 0) { throw "framework-dependent publish failed" }

    dotnet publish $project @common --self-contained true `
        -p:IncludeNativeLibrariesForSelfExtract=true -o $depsDir
    if ($LASTEXITCODE -ne 0) { throw "self-contained publish failed" }

    $singleZip = Join-Path $out "AkiSpace-v$versionText-win-x64-single-file.zip"
    $depsZip = Join-Path $out "AkiSpace-v$versionText-win-x64-with-deps.zip"
    Remove-Item $singleZip, $depsZip -ErrorAction SilentlyContinue
    Compress-Archive -Path (Join-Path $singleDir "*") -DestinationPath $singleZip -CompressionLevel Optimal
    Compress-Archive -Path (Join-Path $depsDir "*") -DestinationPath $depsZip -CompressionLevel Optimal

    $commit = (git rev-parse HEAD).Trim()
    $dirty = -not [string]::IsNullOrWhiteSpace((git status --porcelain))
    $sdk = (dotnet --version).Trim()
    $hashes = @()
    foreach ($file in @($singleZip, $depsZip)) {
        $hash = (Get-FileHash -Algorithm SHA256 $file).Hash.ToLowerInvariant()
        $hashes += "$hash  $([System.IO.Path]::GetFileName($file))"
    }
    Set-Content -Path (Join-Path $out "SHA256SUMS.txt") -Value $hashes -Encoding ascii

    $manifest = [ordered]@{
        product = "AkiSpace"
        version = $versionText
        commit = $commit
        dirty = $dirty
        sdk = $sdk
        targetFramework = "net10.0-windows"
        rid = "win-x64"
        generatedAtUtc = [DateTime]::UtcNow.ToString("o")
        assets = @(
            [ordered]@{ file = [System.IO.Path]::GetFileName($singleZip); sha256 = (Get-FileHash -Algorithm SHA256 $singleZip).Hash.ToLowerInvariant(); runtime = "framework-dependent-single-file" },
            [ordered]@{ file = [System.IO.Path]::GetFileName($depsZip); sha256 = (Get-FileHash -Algorithm SHA256 $depsZip).Hash.ToLowerInvariant(); runtime = "self-contained" }
        )
    }
    # UTF-8 without BOM: Set-Content -Encoding utf8 writes a BOM on Windows
    # PowerShell, which breaks strict JSON consumers parsing the manifest.
    [System.IO.File]::WriteAllText((Join-Path $out "manifest.json"), ($manifest | ConvertTo-Json -Depth 5))

    Write-Host "Packages written to $out"
}
finally {
    if (Test-Path $stage) { Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue }
    Pop-Location
}
