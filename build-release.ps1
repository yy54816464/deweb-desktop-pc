param(
    [string]$Version = "0.1.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dotnet = if ($env:DOTNET_EXE) { $env:DOTNET_EXE } else { "dotnet" }

$dist = Join-Path $root "dist"
$stage = Join-Path $dist "stage"
$zip = Join-Path $dist ("DeWEB-PC-{0}-win-x64.zip" -f $Version)

& (Join-Path $root "build-preflight.ps1") -Root $root
if ($LASTEXITCODE -ne 0) { throw "Build preflight failed" }

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null

& $dotnet publish (Join-Path $root "DeWebPcShellPoc.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:Version=$Version -o $stage
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# Never ship browser profiles, logs, or local window state.
Get-ChildItem $stage -Filter *.pdb -Recurse -ErrorAction SilentlyContinue |
    Remove-Item -Force
foreach ($name in @(
    "webview2-data", "webview2-sites", "webview2-sites-profiles",
    "webview2-wallet",
    "poc.log", "poc.log.1", "site-window-state.json", "site-window-state.json.tmp",
    "site-sessions.json", "site-sessions.json.tmp", "wallet-reset-pending",
    "profile-settings.json", "profile-settings.json.tmp", "chain-cache",
    "legal-consent.json", ".secrets"
)) {
    $path = Join-Path $stage $name
    if (Test-Path $path) { Remove-Item $path -Recurse -Force }
}

$node = Get-Command node -ErrorAction SilentlyContinue
$signer = Join-Path $root "tools\sign-assets.cjs"
$privateKey = $env:DEWEB_SIGNING_KEY
if (-not $privateKey) {
    throw "Set DEWEB_SIGNING_KEY to the external update signing private key"
}
$fullProject = (Resolve-Path $root).Path.TrimEnd('\')
$fullKey = [System.IO.Path]::GetFullPath($privateKey)
if ($fullKey.StartsWith($fullProject + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Signing key must live outside the project tree: $fullKey"
}
if (-not $node) { throw "Node.js is required to sign Assets integrity manifest" }
if (-not (Test-Path $signer) -or -not (Test-Path $privateKey)) {
    throw "Assets signer or private key missing"
}
& $node.Source $signer $stage $privateKey
if ($LASTEXITCODE -ne 0) { throw "Assets signing failed" }

$info = @(
    "DeWEB PC Shell (PoC)",
    "Version: $Version",
    "Runtime: win-x64, self-contained (.NET 8)",
    "Requires: Microsoft Edge WebView2 Runtime (Evergreen)",
    "Start: DeWebPcShellPoc.exe",
    "Self-test: DeWebPcShellPoc.exe --selftest",
    "Cloud login: DeWebPcShellPoc.exe --cloud-login",
    "Built: $(Get-Date -Format o)"
)
Set-Content -Path (Join-Path $stage "BUILD-INFO.txt") -Value $info -Encoding UTF8
Copy-Item (Join-Path $root "README-PUBLIC.md") (Join-Path $stage "README.md")
if (Test-Path (Join-Path $root "LICENSE")) {
    Copy-Item (Join-Path $root "LICENSE") (Join-Path $stage "LICENSE")
}
if (Test-Path (Join-Path $root "THIRD_PARTY_NOTICES.md")) {
    Copy-Item (Join-Path $root "THIRD_PARTY_NOTICES.md") (Join-Path $stage "THIRD_PARTY_NOTICES.md")
}
if (Test-Path (Join-Path $root "licenses")) {
    Copy-Item (Join-Path $root "licenses") (Join-Path $stage "licenses") -Recurse -Force
}

Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
try {
    $bad = @($archive.Entries | Where-Object {
        $_.FullName -match '(?i)(^|/|\\)(\.secrets|webview2-|poc\.log|site-sessions|site-window-state|wallet-reset|profile-settings|chain-cache|legal-consent)|\.pdb$|\.tmp$'
    })
    if ($bad.Count -gt 0) {
        throw "Release zip contains forbidden entries: " + (($bad | ForEach-Object FullName) -join ', ')
    }
    if (-not ($archive.Entries | Where-Object { $_.FullName -eq 'DeWebPcShellPoc.exe' })) {
        throw "Release zip is missing DeWebPcShellPoc.exe"
    }
} finally {
    $archive.Dispose()
}
$hash = (Get-FileHash -Algorithm SHA256 $zip).Hash
$size = (Get-Item $zip).Length

Write-Host ""
Write-Host "ZIP:  $zip"
Write-Host "Size: $size bytes"
Write-Host "SHA256: $hash"






