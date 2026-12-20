<#
.SYNOPSIS
    Builds dist\PomoshnikSetup.exe from a clean checkout (Windows PowerShell 5.1 or PowerShell 7).

.DESCRIPTION
    1. dotnet publish src\Pomoshnik (Release, win-x64, self-contained, single file) -> dist\app
    2. Packs the NVDA add-on in nvda-addon\ (Pomoshnik Bridge) -> dist\pomoshnikBridge.nvda-addon
    3. Downloads the NVDA controller client of the current NVDA release and extracts the x64
       nvdaControllerClient.dll (+ license.txt) to vendor\nvda\ (skipped if already present)
    4. Finds ISCC.exe (Inno Setup 6) and compiles installer\Pomoshnik.iss -> dist\PomoshnikSetup.exe

    Needs: .NET 9 SDK, Inno Setup 6
    (winget install -e --id JRSoftware.InnoSetup --silent --accept-package-agreements --accept-source-agreements)

.PARAMETER SkipApp
    Do not run dotnet publish. If dist\app\Pomoshnik.exe exists it is packaged as is; otherwise a
    placeholder in a temp folder is used and the output is named PomoshnikSetup-TEST-noapp.exe
    (only to test that the installer compiles; never ship it).

.PARAMETER ForceNvdaDownload
    Download the NVDA controller client again even if vendor\nvda\nvdaControllerClient.dll exists.
#>
[CmdletBinding()]
param(
    [switch]$SkipApp,
    [switch]$ForceNvdaDownload
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]3072 } catch { }

$Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Dist = Join-Path $Root 'dist'
$AppOut = Join-Path $Dist 'app'
$Project = Join-Path $Root 'src\Pomoshnik'
$NvdaDir = Join-Path $Root 'vendor\nvda'
$NvdaDll = Join-Path $NvdaDir 'nvdaControllerClient.dll'
$Iss = Join-Path $PSScriptRoot 'Pomoshnik.iss'
$AddonSrc = Join-Path $Root 'nvda-addon'
$AddonOut = Join-Path $Dist 'pomoshnikBridge.nvda-addon'

function Write-Step([string]$Text) { Write-Host ''; Write-Host "==> $Text" -ForegroundColor Cyan }

# ------------------------------------------------------------------------------------------------
# 1. Publish the app
# ------------------------------------------------------------------------------------------------
if (-not $SkipApp) {
    Write-Step 'Publishing src\Pomoshnik -> dist\app'
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET SDK not found (dotnet). Install the .NET 9 SDK.' }
    if (-not (Test-Path -LiteralPath $Project)) { throw "Project folder not found: $Project (use -SkipApp to build the installer without the app)" }
    if (Test-Path -LiteralPath $AppOut) { Remove-Item -LiteralPath $AppOut -Recurse -Force }
    & dotnet publish $Project -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o $AppOut
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
    if (-not (Test-Path -LiteralPath (Join-Path $AppOut 'Pomoshnik.exe'))) { throw 'dotnet publish did not produce dist\app\Pomoshnik.exe' }
}

# ------------------------------------------------------------------------------------------------
# 2. NVDA add-on (Pomoshnik Bridge): a zip with manifest.ini at its root. Entry names are written with forward
#    slashes by hand (Windows PowerShell's ZipFile.CreateFromDirectory may write backslashes).
# ------------------------------------------------------------------------------------------------
Write-Step 'Packing the NVDA add-on nvda-addon -> dist\pomoshnikBridge.nvda-addon'
if (-not (Test-Path -LiteralPath (Join-Path $AddonSrc 'manifest.ini'))) { throw "NVDA add-on source not found: $AddonSrc" }
$addonVersion = ([regex]::Match([IO.File]::ReadAllText((Join-Path $AddonSrc 'manifest.ini')), '(?m)^version\s*=\s*(\S+)')).Groups[1].Value
New-Item -ItemType Directory -Force -Path $Dist | Out-Null
if (Test-Path -LiteralPath $AddonOut) { Remove-Item -LiteralPath $AddonOut -Force }
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipStream = [IO.File]::Open($AddonOut, [IO.FileMode]::CreateNew)
$zip = New-Object IO.Compression.ZipArchive($zipStream, [IO.Compression.ZipArchiveMode]::Create)
try {
    $srcFull = (Resolve-Path -LiteralPath $AddonSrc).Path.TrimEnd('\')
    Get-ChildItem -LiteralPath $AddonSrc -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\__pycache__\\' -and $_.Extension -notin @('.pyc', '.pyo') } |
        ForEach-Object {
            $name = $_.FullName.Substring($srcFull.Length + 1).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, $name)
            Write-Host "  $name"
        }
} finally { $zip.Dispose(); $zipStream.Dispose() }
Write-Host "OK: $AddonOut (version $addonVersion)" -ForegroundColor Green

# ------------------------------------------------------------------------------------------------
# 3. NVDA controller client
# ------------------------------------------------------------------------------------------------
function Get-NvdaControllerClientUrl {
    $base = 'https://www.nvaccess.org/files/nvda/releases/'
    # a) The "stable" folder lists the current release's files.
    try {
        $html = (Invoke-WebRequest -UseBasicParsing -Uri ($base + 'stable/')).Content
        $m = [regex]::Match($html, 'href="(nvda_([0-9][0-9.]*)_controllerClient\.zip)"')
        if ($m.Success) { return @{ Url = $base + 'stable/' + $m.Groups[1].Value; Version = $m.Groups[2].Value } }
    } catch { Write-Warning "nvaccess.org stable listing failed: $_" }
    # b) Latest GitHub release tag (release-2026.3.2) -> nvaccess.org/files/nvda/releases/<version>/
    $rel = Invoke-RestMethod -UseBasicParsing -Uri 'https://api.github.com/repos/nvaccess/nvda/releases/latest' -Headers @{ 'User-Agent' = 'pomoshnik-build' }
    $ver = ($rel.tag_name -replace '^release-', '')
    $asset = $rel.assets | Where-Object { $_.name -match '_controllerClient\.zip$' } | Select-Object -First 1
    if ($asset) { return @{ Url = $asset.browser_download_url; Version = $ver } }
    return @{ Url = "$base$ver/nvda_${ver}_controllerClient.zip"; Version = $ver }
}

if ($ForceNvdaDownload -or -not (Test-Path -LiteralPath $NvdaDll)) {
    Write-Step 'Downloading the NVDA controller client'
    $info = Get-NvdaControllerClientUrl
    Write-Host "NVDA $($info.Version): $($info.Url)"
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('pomoshnik-nvda-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    try {
        $zip = Join-Path $tmp 'controllerClient.zip'
        Invoke-WebRequest -UseBasicParsing -Uri $info.Url -OutFile $zip
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            $dllEntry = $archive.Entries | Where-Object { $_.FullName -match '^(.*/)?x64/nvdaControllerClient\.dll$' } | Select-Object -First 1
            if (-not $dllEntry) { throw 'x64/nvdaControllerClient.dll not found in the controller client zip' }
            New-Item -ItemType Directory -Force -Path $NvdaDir | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($dllEntry, $NvdaDll, $true)
            $licEntry = $archive.Entries | Where-Object { $_.FullName -match '^(.*/)?license\.txt$' } | Select-Object -First 1
            if ($licEntry) { [IO.Compression.ZipFileExtensions]::ExtractToFile($licEntry, (Join-Path $NvdaDir 'license.txt'), $true) }
        } finally { $archive.Dispose() }
        Set-Content -LiteralPath (Join-Path $NvdaDir 'SOURCE.txt') -Encoding ASCII -Value @(
            "NVDA controller client $($info.Version) (x64)", $info.Url, "Downloaded $(Get-Date -Format 'yyyy-MM-dd HH:mm')")
    } finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }

    # Sanity check: must be a 64-bit (AMD64) PE file.
    $bytes = [IO.File]::ReadAllBytes($NvdaDll)
    $pe = [BitConverter]::ToInt32($bytes, 0x3C)
    $machine = [BitConverter]::ToUInt16($bytes, $pe + 4)
    if ($machine -ne 0x8664) { throw ('nvdaControllerClient.dll is not x64 (machine 0x{0:X4})' -f $machine) }
    Write-Host "OK: $NvdaDll ($($bytes.Length) bytes, x64)" -ForegroundColor Green
} else {
    Write-Step "NVDA controller client already present: $NvdaDll"
}

# ------------------------------------------------------------------------------------------------
# 4. Compile the installer
# ------------------------------------------------------------------------------------------------
function Find-Iscc {
    $candidates = New-Object System.Collections.ArrayList
    foreach ($hive in @('HKCU', 'HKLM')) {
        foreach ($sub in @('SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
                           'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1')) {
            try {
                $loc = (Get-ItemProperty -LiteralPath "${hive}:\$sub" -ErrorAction Stop).InstallLocation
                if ($loc) { [void]$candidates.Add((Join-Path $loc 'ISCC.exe')) }
            } catch { }
        }
    }
    [void]$candidates.Add((Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'))   # per-user install (winget default)
    if (${env:ProgramFiles(x86)}) { [void]$candidates.Add((Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')) }
    [void]$candidates.Add((Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'))
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { [void]$candidates.Add($cmd.Path) }
    foreach ($c in $candidates) { if ($c -and (Test-Path -LiteralPath $c)) { return $c } }
    return $null
}

Write-Step 'Compiling the installer'
$iscc = Find-Iscc
if (-not $iscc) {
    throw 'Inno Setup 6 (ISCC.exe) not found. Install it: winget install -e --id JRSoftware.InnoSetup --silent --accept-package-agreements --accept-source-agreements'
}
Write-Host "ISCC: $iscc"

$appDir = $AppOut
$outputName = 'PomoshnikSetup'
$placeholder = $null
if (-not (Test-Path -LiteralPath (Join-Path $AppOut 'Pomoshnik.exe'))) {
    if (-not $SkipApp) { throw 'dist\app\Pomoshnik.exe is missing' }
    $placeholder = Join-Path ([IO.Path]::GetTempPath()) ('pomoshnik-placeholder-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $placeholder | Out-Null
    Set-Content -LiteralPath (Join-Path $placeholder 'Pomoshnik.exe') -Encoding ASCII -Value 'PLACEHOLDER - not a real program. Installer compile test only.'
    $appDir = $placeholder
    $outputName = 'PomoshnikSetup-TEST-noapp'
    Write-Warning "dist\app\Pomoshnik.exe not found: compiling with a PLACEHOLDER app -> dist\$outputName.exe (do not ship)"
}

$version = '0.0.0'
try {
    $vi = (Get-Item -LiteralPath (Join-Path $appDir 'Pomoshnik.exe')).VersionInfo
    $v = "$($vi.ProductVersion)"
    if (-not $v) { $v = "$($vi.FileVersion)" }
    $v = ($v -split '[+ ]')[0]
    if ($v -match '^\d+(\.\d+){0,3}$') { $version = $v }
} catch { }
Write-Host "Version: $version"

try {
    & $iscc /Qp "/DAppVersion=$version" "/DAppDir=$appDir" "/DOutputName=$outputName" $Iss
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }
} finally {
    if ($placeholder) { Remove-Item -LiteralPath $placeholder -Recurse -Force -ErrorAction SilentlyContinue }
}

$setup = Join-Path $Dist "$outputName.exe"
$size = [math]::Round((Get-Item -LiteralPath $setup).Length / 1MB, 1)
Write-Host ''
Write-Host "Done: $setup ($size MB)" -ForegroundColor Green
