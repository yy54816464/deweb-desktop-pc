param(
    [string]$Version = "0.1.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$wix = if ($env:WIX_EXE) { $env:WIX_EXE } else { "wix" }
$stage = Join-Path $root "dist\stage"
$installerDir = Join-Path $root "installer"
$wxs = Join-Path $installerDir "DeWEB.wxs"
$msi = Join-Path $root ("dist\DeWEB-PC-{0}-win-x64.msi" -f $Version)
$upgradeCode = "D8B87C1E-3E4B-4B7E-9C2A-7B8F5B1D2C60"

& (Join-Path $root "build-preflight.ps1") -Root $root
if ($LASTEXITCODE -ne 0) { throw "Build preflight failed" }

$stageInfo = Join-Path $stage "BUILD-INFO.txt"
$stageReady = (Test-Path (Join-Path $stage "DeWebPcShellPoc.exe")) -and
    (Test-Path $stageInfo) -and
    ((Get-Content $stageInfo -Raw) -match ("Version:\s*" + [regex]::Escape($Version)))
if (-not $stageReady) {
    & (Join-Path $root "build-release.ps1") -Version $Version
}
if (-not (Get-Command $wix -ErrorAction SilentlyContinue) -and -not (Test-Path $wix)) { throw "WiX 5 not found; set WIX_EXE" }
$badStage = @(Get-ChildItem $stage -Recurse -File | Where-Object {
    $_.FullName -match '(?i)(^|/|\\)(\.secrets|webview2-|poc\.log|site-sessions|site-window-state|wallet-reset|profile-settings|chain-cache|legal-consent)|\.pdb$|\.tmp$'
})
if ($badStage.Count -gt 0) {
    throw "Installer stage contains forbidden entries: " + (($badStage | ForEach-Object FullName) -join ', ')
}
New-Item -ItemType Directory -Path $installerDir -Force | Out-Null

function XmlEsc([string]$s) {
    return [System.Security.SecurityElement]::Escape($s)
}

$files = Get-ChildItem $stage -Recurse -File | Sort-Object FullName
$dirs = @{}
$dirs[""] = "INSTALLFOLDER"

function DirId([string]$rel) {
    if ($rel -eq "") { return "INSTALLFOLDER" }
    if ($dirs.ContainsKey($rel)) { return $dirs[$rel] }
    $parent = Split-Path $rel -Parent
    if ($parent -eq $null) { $parent = "" }
    $parentId = DirId($parent)
    # Sanitizing maps "a-b" and "a_b" to the same string, and a long path can
    # collide after truncation. Append a short path hash so Directory Ids stay
    # unique; WiX otherwise fails with a duplicate-ID error.
    $san = ($rel -replace '[^A-Za-z0-9]', '_')
    if ($san.Length -gt 50) { $san = $san.Substring(0, 50) }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hex = ([System.BitConverter]::ToString(
            $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($rel))) -replace '-', '')
        $hash = $hex.Substring(0, 8).ToLowerInvariant()
    } finally { $sha.Dispose() }
    $id = "D_" + $san + "_" + $hash
    $dirs[$rel] = $id
    return $id
}

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
[void]$sb.AppendLine('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
$packageLine = (
    '  <Package Name="DeWEB PC Shell" Manufacturer="DeWEB" Version="{0}" ' +
    'UpgradeCode="{1}" Scope="perUser" Compressed="yes">'
) -f $Version, $upgradeCode
[void]$sb.AppendLine($packageLine)
[void]$sb.AppendLine('    <MajorUpgrade DowngradeErrorMessage="A newer DeWEB PC Shell is already installed." />')
[void]$sb.AppendLine('    <MediaTemplate EmbedCab="yes" CompressionLevel="high" />')
[void]$sb.AppendLine('    <StandardDirectory Id="LocalAppDataFolder">')
[void]$sb.AppendLine('      <Directory Id="ProgramsFolder" Name="Programs">')
[void]$sb.AppendLine('        <Directory Id="INSTALLFOLDER" Name="DeWEB PC Shell">')

$componentIds = New-Object System.Collections.Generic.List[string]
$fileIndex = 0
$componentByDir = @{}
foreach ($f in $files) {
    $rel = $f.FullName.Substring($stage.Length).TrimStart('\')
    $dirRel = Split-Path $rel -Parent
    if ($dirRel -eq $null) { $dirRel = "" }
    if (-not $componentByDir.ContainsKey($dirRel)) {
        $componentByDir[$dirRel] = New-Object System.Collections.Generic.List[string]
    }
    $fileIndex++
    if ($f.Name -eq 'DeWebPcShellPoc.exe') {
        $cid = 'C_Exe'
        $fid = 'F_Exe'
    } else {
        $cid = "C_$fileIndex"
        $fid = "F_$fileIndex"
    }
    $componentByDir[$dirRel].Add($cid)
    $componentIds.Add($cid)
    $fileXml = ('<Component Id="{0}" Guid="*"><File Id="{1}" Source="{2}" KeyPath="yes" /></Component>' -f
        $cid, $fid, (XmlEsc $f.FullName))
    $componentByDir[$dirRel].Add($fileXml)
}

# Rebuild the directory tree, placing each directory's components inside it.
function EmitDirectory([string]$rel, [int]$indent) {
    $id = DirId($rel)
    $name = if ($rel -eq "") { $null } else { Split-Path $rel -Leaf }
    $pad = " " * $indent
    if ($rel -ne "") {
        [void]$sb.AppendLine(('{0}<Directory Id="{1}" Name="{2}">' -f $pad, $id, (XmlEsc $name)))
    }
    if ($componentByDir.ContainsKey($rel)) {
        foreach ($part in $componentByDir[$rel]) {
            if ($part.StartsWith("<Component")) {
                [void]$sb.AppendLine(('{0}  {1}' -f $pad, $part))
            }
        }
    }
    $children = $dirs.Keys | Where-Object {
        $_ -ne "" -and $_ -ne $rel -and
        ((Split-Path $_ -Parent) -eq $rel -or ($rel -eq "" -and (Split-Path $_ -Parent) -eq $null))
    } | Sort-Object
    foreach ($child in $children) { EmitDirectory $child ($indent + 2) }
    if ($rel -ne "") { [void]$sb.AppendLine(('{0}</Directory>' -f $pad)) }
}

# Populate directory IDs first.
foreach ($f in $files) {
    $rel = $f.FullName.Substring($stage.Length).TrimStart('\')
    $dirRel = Split-Path $rel -Parent
    if ($dirRel -eq $null) { $dirRel = "" }
    DirId($dirRel) | Out-Null
}
EmitDirectory "" 10

[void]$sb.AppendLine('        </Directory>')
[void]$sb.AppendLine('      </Directory>')
[void]$sb.AppendLine('    </StandardDirectory>')
[void]$sb.AppendLine('    <StandardDirectory Id="ProgramMenuFolder">')
[void]$sb.AppendLine('      <Directory Id="ProgramMenuDir" Name="DeWEB PC Shell" />')
[void]$sb.AppendLine('    </StandardDirectory>')
[void]$sb.AppendLine('    <StandardDirectory Id="DesktopFolder" />')
[void]$sb.AppendLine('    <Feature Id="MainFeature" Title="DeWEB PC Shell" Level="1">')
[void]$sb.AppendLine('      <Component Id="Shortcuts" Directory="ProgramMenuDir" Guid="*">')
[void]$sb.AppendLine('        <Shortcut Id="StartMenuShortcut" Name="DeWEB PC Shell" Target="[INSTALLFOLDER]DeWebPcShellPoc.exe" WorkingDirectory="INSTALLFOLDER" />')
[void]$sb.AppendLine('        <Shortcut Id="DesktopShortcut" Directory="DesktopFolder" Name="DeWEB PC Shell" Target="[INSTALLFOLDER]DeWebPcShellPoc.exe" WorkingDirectory="INSTALLFOLDER" />')
[void]$sb.AppendLine('        <RemoveFolder Id="RemoveProgramMenuDir" On="uninstall" />')
[void]$sb.AppendLine('        <RegistryValue Root="HKCU" Key="Software\DeWEB\PCShell" Name="installed" Type="integer" Value="1" KeyPath="yes" />')
[void]$sb.AppendLine('      </Component>')
foreach ($cid in $componentIds) {
    [void]$sb.AppendLine(('      <ComponentRef Id="{0}" />' -f $cid))
}
[void]$sb.AppendLine('    </Feature>')
[void]$sb.AppendLine('    <CustomAction Id="CleanupUserData" FileRef="F_Exe" ExeCommand="--cleanup --quiet" Execute="deferred" Impersonate="yes" Return="ignore" />')
[void]$sb.AppendLine('    <InstallExecuteSequence>')
[void]$sb.AppendLine('      <Custom Action="CleanupUserData" Before="RemoveFiles" Condition="REMOVE=&quot;ALL&quot; AND NOT UPGRADINGPRODUCTCODE" />')
[void]$sb.AppendLine('    </InstallExecuteSequence>')
[void]$sb.AppendLine('  </Package>')
[void]$sb.AppendLine('</Wix>')

Set-Content -Path $wxs -Value $sb.ToString() -Encoding UTF8

& $wix build -arch x64 -pdbtype none -out $msi $wxs
if ($LASTEXITCODE -ne 0) { throw "WiX build failed" }
Get-ChildItem $dist -Filter "*.wixpdb" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
& (Join-Path $root "build-checksums.ps1") -Version $Version
if ($LASTEXITCODE -ne 0) { throw "Release checksum generation failed" }
$hash = (Get-FileHash -Algorithm SHA256 $msi).Hash
$size = (Get-Item $msi).Length
Get-ChildItem $dist -Filter "*.wixpdb" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
Write-Host ""
Write-Host "MSI:    $msi"
Write-Host "Size:   $size bytes"
Write-Host "SHA256: $hash"





