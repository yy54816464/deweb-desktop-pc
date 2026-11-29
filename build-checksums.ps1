param(
    [string]$Version = "0.1.0"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root "dist"
$zip = Join-Path $dist ("DeWEB-PC-{0}-win-x64.zip" -f $Version)
$msi = Join-Path $dist ("DeWEB-PC-{0}-win-x64.msi" -f $Version)
$policy = Join-Path $dist "pc-main-policy.json"
$manifest = Join-Path $dist "pc-latest.json"

foreach ($path in @($zip, $msi, $policy, $manifest)) {
    if (-not (Test-Path $path)) { throw "Missing release file: $path" }
}

$zipHash = (Get-FileHash -Algorithm SHA256 $zip).Hash
$msiHash = (Get-FileHash -Algorithm SHA256 $msi).Hash
$policyHash = (Get-FileHash -Algorithm SHA256 $policy).Hash
$latest = Get-Content $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
if ($latest.sha256 -ne $zipHash.ToLowerInvariant()) {
    throw "pc-latest.json sha256 does not match ZIP"
}
if ($latest.downloadUrl -notmatch [regex]::Escape("DeWEB-PC-$Version-win-x64.zip")) {
    throw "pc-latest.json downloadUrl does not point at $Version ZIP"
}

$sums = @"
ZIP  DeWEB-PC-$Version-win-x64.zip
     $zipHash  DeWEB-PC-$Version-win-x64.zip

MSI  DeWEB-PC-$Version-win-x64.msi
     $msiHash  DeWEB-PC-$Version-win-x64.msi

POLICY  pc-main-policy.json
     $policyHash  pc-main-policy.json
"@
$out = Join-Path $dist "SHA256SUMS-$Version.txt"
Set-Content $out $sums -Encoding ASCII

# Read back and fail closed if the published checksum file disagrees.
$read = Get-Content $out -Raw
foreach ($pair in @(
    @($zipHash, $zip),
    @($msiHash, $msi),
    @($policyHash, $policy)
)) {
    if ($read -notmatch [regex]::Escape($pair[0])) {
        throw "Checksum file missing $($pair[0])"
    }
    if ((Get-FileHash -Algorithm SHA256 $pair[1]).Hash -ne $pair[0]) {
        throw "Checksum mismatch: $($pair[1])"
    }
}
Write-Host "checksums: $out"
Write-Host "ZIP:  $zipHash"
Write-Host "MSI:  $msiHash"
Write-Host "POLICY: $policyHash"
