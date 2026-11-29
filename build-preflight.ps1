param(
    [string]$Root = $PSScriptRoot
)

$ErrorActionPreference = "Stop"
$lockPath = Join-Path $Root "tools\build-tools.lock.json"
if (-not (Test-Path $lockPath)) { throw "Build tool lock missing: $lockPath" }
$lock = Get-Content $lockPath -Raw | ConvertFrom-Json

function Assert-NoBroadProjectWrite([string]$path) {
    $acl = (icacls $path 2>&1) -join "`n"
    if ($acl -match '(?im)(Authenticated Users|BUILTIN\\Users).*\((M|F|W)\)') {
        Write-Warning "Broad write ACL: $path"
    }
}

function Assert-Tool([string]$name, $entry) {
    $envName = if ($name -eq "dotnet") { "DOTNET_EXE" } else { "WIX_EXE" }
    $configured = [Environment]::GetEnvironmentVariable($envName)
    $path = if ($configured) { $configured } elseif (Test-Path ([string]$entry.path)) {
        [string]$entry.path
    } else {
        (Get-Command ([string]$entry.path) -ErrorAction SilentlyContinue).Source
    }
    if (-not $path -or -not (Test-Path $path)) { throw "Build tool missing: $name" }
    $hash = (Get-FileHash -Algorithm SHA256 $path).Hash
    if ($hash -ne [string]$entry.sha256) {
        throw "Build tool hash mismatch: $name`n  expected $($entry.sha256)`n  actual   $hash"
    }
    $sig = Get-AuthenticodeSignature $path
    if ($name -eq "dotnet" -and $sig.Status -ne "Valid") {
        throw "dotnet.exe Authenticode signature is not valid: $($sig.Status)"
    }
    Write-Host "preflight: $name hash OK ($hash)"
}

Assert-NoBroadProjectWrite $Root
$projectSecrets = Join-Path $Root ".secrets"
if (Test-Path $projectSecrets) {
    throw "Signing material must not live inside the project tree: $projectSecrets"
}
$keyPath = $env:DEWEB_SIGNING_KEY
if (-not $keyPath) {
    throw "Set DEWEB_SIGNING_KEY to the external update signing private key"
}
$fullRoot = (Resolve-Path $Root).Path.TrimEnd('\')
$fullKey = [System.IO.Path]::GetFullPath($keyPath)
if ($fullKey.StartsWith($fullRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Signing key must live outside the project tree: $fullKey"
}
if (-not (Test-Path $keyPath)) { throw "Signing key missing: $keyPath" }
Assert-NoBroadProjectWrite (Split-Path $keyPath -Parent)
Assert-Tool "dotnet" $lock.dotnet
Assert-Tool "wix" $lock.wix

$toolchain = $env:DEWEB_TOOLCHAIN
if ($toolchain -and (Test-Path $toolchain)) {
    $acl = (icacls $toolchain 2>&1) -join "`n"
    if ($acl -match '(?im)(Authenticated Users|BUILTIN\\Users).*\((M|F|W)\)') {
        Write-Warning "toolchain still has broad write ACL; build in a clean CI/VM for release."
    }
}
Write-Host "preflight: OK"
