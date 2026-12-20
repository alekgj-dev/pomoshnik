<#
.SYNOPSIS
    Помошник: checks and installs everything the assistant needs (Windows PowerShell 5.1).

.DESCRIPTION
    For each dependency in ARCHITECTURE.md (Node.js >= 20, uv, Brave or Google Chrome fallback, Claude Code, NVDA):
    check it, install it only if it is missing, then refresh PATH from the registry.
    After the browser, Brave's extras (Rewards, Wallet, VPN, Leo, News, Talk, Playlist, Tor) are switched off by HKCU
    policies (optional; -CheckOnly only reports them).
    Then (optional, a failure is only a warning) the Macedonian Windows voice RHVoice Suze for SAPI,
    which the app uses only when NVDA is off. Then pre-warm the pinned MCP packages from agent\mcp.template.json and make sure
    Claude Code is logged in (runs `claude auth login` if not).

    Called by the Inno Setup installer (Pomoshnik.iss) in a visible console window.
    Everything is logged to %LOCALAPPDATA%\Pomoshnik\logs\install.log.

    This file must stay UTF-8 *with BOM*, otherwise Windows PowerShell 5.1 garbles the Cyrillic text.

.PARAMETER CheckOnly
    Report only. Installs nothing, changes nothing (no PATH changes, no pre-warm, no login).

.PARAMETER NoPause
    Do not wait for Enter at the end (for automation / tests).

.PARAMETER PauseOnError
    Wait for Enter only when something failed (used by the installer); on success the window
    closes by itself after a few seconds.

.PARAMETER SetNvdaMacedonian
    After the NVDA step, switch NVDA to Macedonian: interface language `mk`, and a Macedonian voice
    (RHVoice Suze if RHVoice is compatible with the installed NVDA, else eSpeak NG `mk`), changing only
    what is not Macedonian already. Backs up nvda.ini first. With -CheckOnly the NVDA language state
    is always reported (what would change), and nothing is changed.

.PARAMETER OnlyNvdaLanguage
    Run only the NVDA language step (skip all dependency checks, pre-warm and Claude login).

.PARAMETER OnlyWindowsVoice
    Run only the Macedonian Windows voice step (RHVoice Suze for SAPI, used when NVDA is off).
    With -CheckOnly it only reports. Installing it asks for administrator rights (UAC).

.PARAMETER OnlyNvdaBridge
    Run only the NVDA add-on step ("Pomoshnik Bridge", pomoshnikBridge.nvda-addon next to this script):
    install it if missing, upgrade it if older. With -CheckOnly it only reports.

.PARAMETER NvdaConfigPath
    Override the NVDA user configuration folder (the folder containing nvda.ini). For tests.

.PARAMETER NvdaVersion
    Override the detected NVDA version (e.g. 2026.3.2), used for the RHVoice compatibility decision. For tests.

.NOTES
    Exit codes:
      0  everything is installed and Claude is logged in
      1  at least one program is missing (with -CheckOnly) or could not be installed
      2  all programs are present, but Claude Code is not logged in
    The NVDA language step and the NVDA add-on step are optional and never change the exit code (problems are
    shown as warnings).
#>
[CmdletBinding()]
param(
    [switch]$CheckOnly,
    [switch]$NoPause,
    [switch]$PauseOnError,
    [switch]$SetNvdaMacedonian,
    [switch]$OnlyNvdaLanguage,
    [switch]$OnlyWindowsVoice,
    [switch]$OnlyNvdaBridge,
    [string]$NvdaConfigPath = '',
    [string]$NvdaVersion = ''
)

$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is many times faster without the progress bar in 5.1

$Utf8NoBom = New-Object System.Text.UTF8Encoding $false
try { [Console]::OutputEncoding = $Utf8NoBom } catch { }
$OutputEncoding = $Utf8NoBom
try { $Host.UI.RawUI.WindowTitle = 'Помошник – потребни програми' } catch { }

# TLS 1.2 (and 1.3 where the OS has it); PowerShell 5.1 on older Windows 10 may default to TLS 1.0.
try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]3072 } catch { }
try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]12288 } catch { }

# ---------------------------------------------------------------------------------------------
# Logging and console output
# ---------------------------------------------------------------------------------------------

$LogDir = Join-Path $env:LOCALAPPDATA 'Pomoshnik\logs'
try { New-Item -ItemType Directory -Force -Path $LogDir | Out-Null } catch { }
$LogFile = Join-Path $LogDir 'install.log'

function Write-Log([string]$Text) {
    try {
        [IO.File]::AppendAllText($LogFile, ('{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $Text) + "`r`n", $Utf8NoBom)
    } catch { }
}

# Prints a line (or the start of a line with -NoNewline) and logs it.
$script:PendingLine = ''
function Say([string]$Text = '', [ConsoleColor]$Color = [ConsoleColor]::Gray, [switch]$NoNewline) {
    if ($NoNewline) {
        Write-Host $Text -ForegroundColor $Color -NoNewline
        $script:PendingLine += $Text   # logged together with the rest of the line
    } else {
        Write-Host $Text -ForegroundColor $Color
        Write-Log ($script:PendingLine + $Text)
        $script:PendingLine = ''
    }
}
function Say-Ok([string]$Text)   { Say $Text Green }
function Say-Warn([string]$Text) { Say $Text Yellow }
function Say-Bad([string]$Text)  { Say $Text Red }

$Problems = New-Object System.Collections.ArrayList   # Macedonian "what went wrong + what to do" lines
$LoginProblem = $false

function Add-Problem([string]$Text) { [void]$Problems.Add($Text); Write-Log "PROBLEM: $Text" }

function Exit-Script([int]$Code) {
    Write-Log "=== end, exit code $Code ==="
    $pause = -not $NoPause
    if ($PauseOnError -and $Code -eq 0) { $pause = $false; if (-not $NoPause) { Start-Sleep -Seconds 3 } }
    if ($pause) {
        Write-Host ''
        try { [void](Read-Host 'Притиснете Enter за да продолжите') } catch { }
    }
    exit $Code
}

$UacNotice = 'Windows може да праша за дозвола (прозорец „Дали сакате да дозволите оваа апликација да прави промени?“). Кликнете „Да“.'

# ---------------------------------------------------------------------------------------------
# Environment helpers
# ---------------------------------------------------------------------------------------------

$LocalBin = Join-Path $env:USERPROFILE '.local\bin'

# Rebuild this session's PATH from the registry (Machine + User), so programs installed a moment
# ago are found without opening a new window.
function Update-SessionPath {
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $user = [Environment]::GetEnvironmentVariable('Path', 'User')
    $parts = New-Object System.Collections.ArrayList
    foreach ($p in ((@($machine, $user) | Where-Object { $_ }) -join ';') -split ';') {
        $t = $p.Trim()
        if ($t -and -not ($parts -contains $t)) { [void]$parts.Add($t) }
    }
    $env:Path = ($parts -join ';')
}

# Tell Explorer (and so every program started later from the desktop or Start menu) that the
# environment changed. Without this, an app started right after setup might not see the new PATH.
function Send-EnvironmentChanged {
    try {
        if (-not ('PomoshnikSetup.NativeEnv' -as [type])) {
            Add-Type -Namespace PomoshnikSetup -Name NativeEnv -MemberDefinition @'
[DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);
'@
        }
        $result = [UIntPtr]::Zero
        [void][PomoshnikSetup.NativeEnv]::SendMessageTimeout([IntPtr]0xffff, 0x001A, [UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$result)
        Write-Log 'Broadcast WM_SETTINGCHANGE(Environment).'
    } catch { Write-Log "WM_SETTINGCHANGE broadcast failed: $_" }
}

# Append a folder to the *user* PATH (registry, keeps REG_EXPAND_SZ) if it is not there yet.
function Add-ToUserPath([string]$Dir) {
    if ($CheckOnly -or -not $Dir) { return }
    try {
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
        $raw = [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $items = @($raw -split ';' | Where-Object { $_ })
        foreach ($i in $items) {
            if ([Environment]::ExpandEnvironmentVariables($i).TrimEnd('\') -ieq $Dir.TrimEnd('\')) { $key.Close(); return }
        }
        $key.SetValue('Path', (($items + $Dir) -join ';'), [Microsoft.Win32.RegistryValueKind]::ExpandString)
        $key.Close()
        Write-Log "Added to user PATH: $Dir"
        Send-EnvironmentChanged
        Update-SessionPath
    } catch { Write-Log "Could not add $Dir to user PATH: $_" }
}

function Test-InSessionPath([string]$Dir) {
    foreach ($p in ($env:Path -split ';')) { if ($p -and $p.Trim().TrimEnd('\') -ieq $Dir.TrimEnd('\')) { return $true } }
    return $false
}

# Path of an executable found on PATH, or the first fallback path that exists.
function Find-Exe([string]$Name, [string[]]$Fallback = @()) {
    $c = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($c) { return $c.Path }
    foreach ($f in $Fallback) { if ($f -and (Test-Path -LiteralPath $f)) { return $f } }
    return $null
}

function Get-FirstLine([string]$Exe, [string[]]$Arguments) {
    try {
        $out = & $Exe @Arguments 2>$null
        $line = @($out | Where-Object { "$_".Trim() }) | Select-Object -First 1
        return "$line".Trim()
    } catch { return '' }
}

$script:WingetOk = $null
function Test-Winget {
    if ($null -ne $script:WingetOk) { return $script:WingetOk }
    $script:WingetOk = $false
    if (Get-Command winget -ErrorAction SilentlyContinue) {
        try {
            $v = & winget --version 2>$null
            if ($LASTEXITCODE -eq 0) { $script:WingetOk = $true; Write-Log "winget $v" }
            else { Write-Log "winget --version failed with $LASTEXITCODE" }
        } catch { Write-Log "winget failed: $_" }
    } else { Write-Log 'winget not found' }
    return $script:WingetOk
}

# winget install; returns $true if winget reported success. The caller re-checks anyway.
function Install-WithWinget([string]$Id, [switch]$Machine) {
    if (-not (Test-Winget)) { Say-Warn 'winget не е достапен, користам директно преземање.'; return $false }
    if ($Machine) { Say-Warn $UacNotice }
    $winget = (Get-Command winget -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    $code = Invoke-Console $winget "install -e --id $Id --source winget --silent --accept-package-agreements --accept-source-agreements"
    # 0 = ok; 0x8A15002B / 0x8A150061 = already installed / no newer version (we re-check anyway)
    return ($code -eq 0 -or $code -eq -1978335189 -or $code -eq -1978335135)
}

function New-TempDir {
    $d = Join-Path $env:TEMP ('Pomoshnik-setup-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $d | Out-Null
    return $d
}

function Get-Download([string]$Url, [string]$OutFile) {
    Write-Log "Downloading $Url -> $OutFile"
    Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $OutFile -ErrorAction Stop
    $size = (Get-Item -LiteralPath $OutFile).Length
    Write-Log "Downloaded $size bytes"
}

function Test-Signature([string]$File, [string]$SubjectPattern) {
    try {
        $sig = Get-AuthenticodeSignature -LiteralPath $File
        $subject = ''
        if ($sig.SignerCertificate) { $subject = $sig.SignerCertificate.Subject }
        Write-Log "Signature of ${File}: $($sig.Status) / $subject"
        return ($sig.Status -eq 'Valid' -and $subject -match $SubjectPattern)
    } catch { Write-Log "Signature check failed: $_"; return $false }
}

# Runs an installer elevated (UAC prompt) and waits. Returns the exit code, or $null if the user said No.
function Start-Elevated([string]$File, [string]$Arguments) {
    Say-Warn $UacNotice
    Write-Log "Elevated: $File $Arguments"
    try {
        $p = Start-Process -FilePath $File -ArgumentList $Arguments -Verb RunAs -PassThru -ErrorAction Stop
        $null = $p.Handle
        $p.WaitForExit()
        Write-Log "Exit code: $($p.ExitCode)"
        return $p.ExitCode
    } catch {
        Write-Log "Elevation failed or was refused: $_"
        Say-Bad 'Не беше дадена дозвола (или инсталацијата не можеше да започне).'
        return $null
    }
}

# Runs a PowerShell one-liner installer in a child process (so its `exit` cannot end this script).
function Invoke-ChildPowerShell([string]$Command) {
    $ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    return (Invoke-Console $ps "-NoProfile -ExecutionPolicy Bypass -Command `"$Command`"")
}

# Runs a program in this console window (output shown directly, keyboard input available) and
# waits for that process only (not for programs it leaves running). Returns the exit code.
function Invoke-Console([string]$File, [string]$Arguments) {
    Write-Log "Run: $File $Arguments"
    $code = -1
    try {
        $p = Start-Process -FilePath $File -ArgumentList $Arguments -NoNewWindow -PassThru -ErrorAction Stop
        $null = $p.Handle
        $p.WaitForExit()
        $code = $p.ExitCode
    } catch { Write-Log "Could not run ${File}: $_" }
    Write-Log "Exit code: $code"
    return $code
}

# ---------------------------------------------------------------------------------------------
# Dependency checks (each returns a hashtable)
# ---------------------------------------------------------------------------------------------

function Get-NodeState {
    $exe = Find-Exe 'node' @((Join-Path $env:ProgramFiles 'nodejs\node.exe'))
    if (-not $exe) { return @{ Found = $false; Ok = $false } }
    $v = Get-FirstLine $exe @('--version')
    $major = 0
    if ($v -match '^v?(\d+)\.') { $major = [int]$Matches[1] }
    $dir = Split-Path -Parent $exe
    $npx = Find-Exe 'npx' @((Join-Path $dir 'npx.cmd'))
    return @{ Found = $true; Version = $v; Major = $major; Path = $exe; Dir = $dir; Npx = $npx
              InPath = (Test-InSessionPath $dir); Ok = ($major -ge 20 -and [bool]$npx) }
}

function Get-UvState {
    $exe = Find-Exe 'uv' @((Join-Path $LocalBin 'uv.exe'), (Join-Path $env:USERPROFILE '.cargo\bin\uv.exe'))
    if (-not $exe) { return @{ Found = $false; Ok = $false } }
    $dir = Split-Path -Parent $exe
    $uvx = Find-Exe 'uvx' @((Join-Path $dir 'uvx.exe'))
    $v = Get-FirstLine $exe @('--version')
    if ($v -match '^uv\s+(\S+)') { $v = $Matches[1] }
    return @{ Found = $true; Version = $v; Path = $exe; Dir = $dir; Uvx = $uvx; InPath = (Test-InSessionPath $dir); Ok = [bool]$uvx }
}

function Get-BraveState {
    $candidates = New-Object System.Collections.ArrayList
    foreach ($root in @('HKCU:', 'HKLM:')) {
        foreach ($sub in @('SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\brave.exe',
                           'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\brave.exe')) {
            try {
                $val = (Get-ItemProperty -LiteralPath "$root\$sub" -ErrorAction Stop).'(default)'
                if ($val) { [void]$candidates.Add($val.Trim('"')) }
            } catch { }
        }
    }
    [void]$candidates.Add((Join-Path $env:ProgramFiles 'BraveSoftware\Brave-Browser\Application\brave.exe'))
    if (${env:ProgramFiles(x86)}) { [void]$candidates.Add((Join-Path ${env:ProgramFiles(x86)} 'BraveSoftware\Brave-Browser\Application\brave.exe')) }
    [void]$candidates.Add((Join-Path $env:LOCALAPPDATA 'BraveSoftware\Brave-Browser\Application\brave.exe'))
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c)) {
            $v = ''
            try { $v = (Get-Item -LiteralPath $c).VersionInfo.ProductVersion } catch { }
            return @{ Found = $true; Ok = $true; Path = $c; Version = $v }
        }
    }
    return @{ Found = $false; Ok = $false }
}

function Get-ChromeState {
    $candidates = New-Object System.Collections.ArrayList
    foreach ($root in @('HKCU:', 'HKLM:')) {
        foreach ($sub in @('SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe',
                           'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe')) {
            try {
                $val = (Get-ItemProperty -LiteralPath "$root\$sub" -ErrorAction Stop).'(default)'
                if ($val) { [void]$candidates.Add($val.Trim('"')) }
            } catch { }
        }
    }
    [void]$candidates.Add((Join-Path $env:ProgramFiles 'Google\Chrome\Application\chrome.exe'))
    if (${env:ProgramFiles(x86)}) { [void]$candidates.Add((Join-Path ${env:ProgramFiles(x86)} 'Google\Chrome\Application\chrome.exe')) }
    [void]$candidates.Add((Join-Path $env:LOCALAPPDATA 'Google\Chrome\Application\chrome.exe'))
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c)) {
            $v = ''
            try { $v = (Get-Item -LiteralPath $c).VersionInfo.ProductVersion } catch { }
            return @{ Found = $true; Ok = $true; Path = $c; Version = $v }
        }
    }
    return @{ Found = $false; Ok = $false }
}

function Get-ClaudeState {
    $exe = Find-Exe 'claude' @((Join-Path $LocalBin 'claude.exe'))
    if (-not $exe) { return @{ Found = $false; Ok = $false } }
    $v = Get-FirstLine $exe @('--version')
    if ($v -match '^(\S+)') { $v = $Matches[1] }
    $dir = Split-Path -Parent $exe
    return @{ Found = $true; Ok = $true; Version = $v; Path = $exe; Dir = $dir; InPath = (Test-InSessionPath $dir) }
}

function Get-NvdaState {
    $candidates = New-Object System.Collections.ArrayList
    foreach ($sub in @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\nvda.exe',
                       'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\nvda.exe')) {
        try {
            $val = (Get-ItemProperty -LiteralPath $sub -ErrorAction Stop).'(default)'
            if ($val) { [void]$candidates.Add($val.Trim('"')) }
        } catch { }
    }
    if (${env:ProgramFiles(x86)}) { [void]$candidates.Add((Join-Path ${env:ProgramFiles(x86)} 'NVDA\nvda.exe')) }
    [void]$candidates.Add((Join-Path $env:ProgramFiles 'NVDA\nvda.exe'))

    $version = ''
    foreach ($sub in @('HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\NVDA',
                       'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NVDA')) {
        try { $version = (Get-ItemProperty -LiteralPath $sub -ErrorAction Stop).DisplayVersion; if ($version) { break } } catch { }
    }

    $running = @(Get-Process -Name 'nvda' -ErrorAction SilentlyContinue)
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c)) {
            if (-not $version) { try { $version = (Get-Item -LiteralPath $c).VersionInfo.ProductVersion } catch { } }
            return @{ Found = $true; Ok = $true; Path = $c; Version = $version; Running = ($running.Count -gt 0); Portable = $false }
        }
    }
    if ($running.Count -gt 0) {
        # A portable copy of NVDA is running: good enough, the app talks to whatever NVDA is running.
        $path = ''
        try { $path = $running[0].Path } catch { }
        return @{ Found = $true; Ok = $true; Path = $path; Version = ''; Running = $true; Portable = $true }
    }
    return @{ Found = $false; Ok = $false; Running = $false }
}

# ---------------------------------------------------------------------------------------------
# Installers (fallbacks when winget is missing or fails)
# ---------------------------------------------------------------------------------------------

function Install-NodeMsi {
    $tmp = New-TempDir
    try {
        Say 'Ја барам најновата LTS верзија на Node.js…'
        $index = Invoke-RestMethod -UseBasicParsing -Uri 'https://nodejs.org/dist/index.json' -ErrorAction Stop
        $lts = $index | Where-Object { $_.lts -and ($_.files -contains 'win-x64-msi') } | Select-Object -First 1
        if (-not $lts) { throw 'No LTS release with a win-x64 MSI found in index.json' }
        $ver = $lts.version
        $name = "node-$ver-x64.msi"
        $msi = Join-Path $tmp $name
        Say "Преземам Node.js $ver…"
        Get-Download "https://nodejs.org/dist/$ver/$name" $msi
        try {
            $sums = (Invoke-WebRequest -UseBasicParsing -Uri "https://nodejs.org/dist/$ver/SHASUMS256.txt" -ErrorAction Stop).Content
            $line = ($sums -split "`n") | Where-Object { $_ -match ("\s" + [regex]::Escape($name) + "\s*$") } | Select-Object -First 1
            if ($line) {
                $expected = ($line -split '\s+')[0].Trim().ToLowerInvariant()
                $actual = (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash.ToLowerInvariant()
                if ($expected -ne $actual) { throw "SHA256 mismatch for ${name}: expected $expected, got $actual" }
                Write-Log "SHA256 OK for $name"
            }
        } catch { if ("$_" -match 'mismatch') { throw } else { Write-Log "Could not verify SHA256: $_" } }
        $code = Start-Elevated 'msiexec.exe' ('/i "{0}" /passive /norestart /l*v "{1}"' -f $msi, (Join-Path $LogDir 'node-msi.log'))
        return ($code -eq 0 -or $code -eq 3010)
    } catch {
        Write-Log "Node MSI install failed: $_"
        return $false
    } finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

function Install-BraveDirect {
    $tmp = New-TempDir
    try {
        $exe = Join-Path $tmp 'BraveBrowserSetup.exe'
        Say 'Преземам Brave…'
        Get-Download 'https://laptop-updates.brave.com/latest/winx64' $exe
        if (-not (Test-Signature $exe 'Brave Software')) { throw 'Brave installer signature is not valid' }
        $code = Start-Elevated $exe '--silent --install'
        return ($code -eq 0)
    } catch {
        Write-Log "Brave direct install failed: $_"
        return $false
    } finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

function Install-ChromeMsi {
    $tmp = New-TempDir
    try {
        $msi = Join-Path $tmp 'googlechromestandaloneenterprise64.msi'
        Say 'Преземам Google Chrome…'
        Get-Download 'https://dl.google.com/dl/chrome/install/googlechromestandaloneenterprise64.msi' $msi
        if (-not (Test-Signature $msi 'Google')) { throw 'Chrome MSI signature is not valid' }
        $code = Start-Elevated 'msiexec.exe' ('/i "{0}" /passive /norestart /l*v "{1}"' -f $msi, (Join-Path $LogDir 'chrome-msi.log'))
        return ($code -eq 0 -or $code -eq 3010)
    } catch {
        Write-Log "Chrome MSI install failed: $_"
        return $false
    } finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

function Get-NvdaDownloadUrl {
    # The "stable" folder always lists the current release: nvda_<version>.exe
    try {
        $html = (Invoke-WebRequest -UseBasicParsing -Uri 'https://www.nvaccess.org/files/nvda/releases/stable/' -ErrorAction Stop).Content
        $m = [regex]::Match($html, 'href="(nvda_[0-9][0-9.]*\.exe)"')
        if ($m.Success) { return 'https://www.nvaccess.org/files/nvda/releases/stable/' + $m.Groups[1].Value }
    } catch { Write-Log "NVDA stable listing failed: $_" }
    return 'https://www.nvaccess.org/download/nvda/releases/stable/nvda_stable.exe'
}

function Install-NvdaDirect {
    $tmp = New-TempDir
    try {
        $url = Get-NvdaDownloadUrl
        $exe = Join-Path $tmp 'nvda_setup.exe'
        Say 'Преземам NVDA…'
        Get-Download $url $exe
        if (-not (Test-Signature $exe 'NV Access')) { throw 'NVDA installer signature is not valid' }
        $code = Start-Elevated $exe '--install-silent --enable-start-on-logon=True'
        return ($code -eq 0)
    } catch {
        Write-Log "NVDA direct install failed: $_"
        return $false
    } finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

# ---------------------------------------------------------------------------------------------
# Steps
# ---------------------------------------------------------------------------------------------

$NetHint = 'Проверете дали компјутерот е поврзан на интернет и стартувајте ја инсталацијата повторно.'

function Step-Node {
    Say 'Проверувам Node.js… ' -NoNewline
    $s = Get-NodeState
    if ($s.Ok) {
        Say-Ok "веќе е инсталиран ($($s.Version))"
        if (-not $s.InPath) { Add-ToUserPath $s.Dir }
        return
    }
    if ($s.Found -and $s.Major -lt 20) { Say-Warn "старата верзија $($s.Version) не е доволна (потребна е 20 или понова)" }
    elseif ($s.Found) { Say-Warn 'пронајден, но без npx' }
    else { Say-Warn 'не е инсталиран' }
    if ($CheckOnly) { Add-Problem 'Node.js недостасува или е застарен.'; return }

    Say 'Инсталирам Node.js…'
    [void](Install-WithWinget 'OpenJS.NodeJS.LTS' -Machine)
    Update-SessionPath
    $s = Get-NodeState
    if (-not $s.Ok) {
        Say-Warn 'Пробувам на друг начин (директно од nodejs.org)…'
        [void](Install-NodeMsi)
        Update-SessionPath
        $s = Get-NodeState
    }
    if ($s.Ok) {
        if (-not $s.InPath) { Add-ToUserPath $s.Dir }
        Say-Ok "Готово. ($($s.Version))"
    } else {
        Say-Bad 'Node.js не можеше да се инсталира.'
        Add-Problem ("Node.js не се инсталираше. $NetHint " + 'Ако Windows праша за дозвола, кликнете „Да“.')
    }
}

function Step-Uv {
    Say 'Проверувам uv… ' -NoNewline
    $s = Get-UvState
    if ($s.Ok) {
        Say-Ok "веќе е инсталиран ($($s.Version))"
        if (-not $s.InPath) { Add-ToUserPath $s.Dir }
        return
    }
    Say-Warn 'не е инсталиран'
    if ($CheckOnly) { Add-Problem 'uv недостасува.'; return }

    Say 'Инсталирам uv…'
    [void](Invoke-ChildPowerShell 'irm https://astral.sh/uv/install.ps1 | iex')
    Update-SessionPath
    $s = Get-UvState
    if (-not $s.Ok) {
        Say-Warn 'Пробувам на друг начин (winget)…'
        [void](Install-WithWinget 'astral-sh.uv')
        Update-SessionPath
        $s = Get-UvState
    }
    if ($s.Ok) {
        if (-not $s.InPath) { Add-ToUserPath $s.Dir }
        Say-Ok "Готово. ($($s.Version))"
    } else {
        Say-Bad 'uv не можеше да се инсталира.'
        Add-Problem "uv не се инсталираше. $NetHint"
    }
}

function Step-Browser {
    Say 'Проверувам прелистувач (Brave)… ' -NoNewline
    $s = Get-BraveState
    if ($s.Ok) { Say-Ok "Brave веќе е инсталиран ($($s.Version))"; return }
    if ($CheckOnly) {
        $c = Get-ChromeState
        if ($c.Ok) {
            Say-Warn "Brave не е инсталиран (ќе се користи Chrome како резерва, $($c.Version))"
            return
        }
        Say-Warn 'не е инсталиран'
        Add-Problem 'Brave (или Google Chrome) недостасува.'
        return
    }
    Say-Warn 'не е инсталиран'

    Say 'Инсталирам Brave…'
    [void](Install-WithWinget 'Brave.Brave' -Machine)
    $s = Get-BraveState
    if (-not $s.Ok) {
        Say-Warn 'Пробувам на друг начин (директно од brave.com)…'
        [void](Install-BraveDirect)
        $s = Get-BraveState
    }
    if ($s.Ok) { Say-Ok "Готово. ($($s.Version))"; return }

    $c = Get-ChromeState
    if ($c.Ok) {
        Say-Warn 'Brave не се инсталираше; Помошник ќе го користи веќе инсталираниот Google Chrome.'
        return
    }

    Say-Warn 'Brave не можеше да се инсталира. Пробувам со Google Chrome како резерва…'
    [void](Install-WithWinget 'Google.Chrome' -Machine)
    $c = Get-ChromeState
    if (-not $c.Ok) {
        Say-Warn 'Пробувам на друг начин (директно од Google)…'
        [void](Install-ChromeMsi)
        $c = Get-ChromeState
    }
    if ($c.Ok) { Say-Ok "Готово (Google Chrome $($c.Version) како резерва)." }
    else {
        Say-Bad 'Ниту Brave ниту Google Chrome не можеа да се инсталираат.'
        Add-Problem "Ниту Brave ниту Google Chrome не се инсталираа. $NetHint Ако не помогне, инсталирајте го Brave рачно од brave.com (или Chrome од google.com/chrome)."
    }
}

# Brave without its own extras (a blind user hears every button and promo): Rewards, Wallet, VPN, Leo AI, News on the
# new-tab page, Talk, Playlist and Tor are switched off by Brave's documented policies (brave-core
# components/policy/resources/templates/policy_definitions/BraveSoftware/*.yaml; support.brave.app "Group Policy").
# HKCU, no administrator rights; they apply from the next Brave start. Chosen over writing the profile's Preferences
# file: policies are documented and stable, Brave cannot overwrite them, and they work before the profile exists.
# They also apply to his own Brave profile, if he has one (they only remove those features); the uninstaller removes
# the values it finds unchanged. Optional step: a failure is only a warning. The welcome tab and the "make Brave your
# default browser" prompt are off by launch flags (--no-first-run, --no-default-browser-check in BrowserHost).
$BravePolicyKey = 'HKCU:\Software\Policies\BraveSoftware\Brave'
$BravePolicies = [ordered]@{
    BraveRewardsDisabled = 1
    BraveWalletDisabled  = 1
    BraveVPNDisabled     = 1
    BraveAIChatEnabled   = 0
    BraveNewsDisabled    = 1
    BraveTalkDisabled    = 1
    BravePlaylistEnabled = 0
    TorDisabled          = 1
}

function Get-BravePolicyMissing {
    $props = Get-ItemProperty -Path $BravePolicyKey -ErrorAction SilentlyContinue
    @(foreach ($name in $BravePolicies.Keys) {
        $value = if ($props) { $props.$name } else { $null }
        if ($null -eq $value -or [int]$value -ne $BravePolicies[$name]) { $name }
    })
}

function Step-BravePolicies {
    Say 'Проверувам поставки на Brave (без Rewards, Wallet, VPN, Leo, News)… ' -NoNewline
    $missing = Get-BravePolicyMissing
    if ($missing.Count -eq 0) { Say-Ok 'веќе се поставени'; return }
    if ($CheckOnly) {
        Say-Warn "не се поставени: $($missing -join ', ')"
        Write-Log "Brave policies missing: $($missing -join ', ')"
        return
    }
    try {
        if (-not (Test-Path $BravePolicyKey)) { [void](New-Item -Path $BravePolicyKey -Force) }
        foreach ($name in $missing) {
            [void](New-ItemProperty -Path $BravePolicyKey -Name $name -PropertyType DWord -Value $BravePolicies[$name] -Force)
        }
        $left = Get-BravePolicyMissing
        if ($left.Count -eq 0) {
            Say-Ok "Готово ($($missing.Count) поставки)."
            Write-Log "Brave policies set: $($missing -join ', ')"
        } else {
            Say-Warn "не се поставија: $($left -join ', ')"
            Write-Log "Brave policies still missing: $($left -join ', ')"
        }
    } catch {
        Say-Warn 'не можеа да се постават (Brave ќе работи, но со своите додатоци).'
        Write-Log "Brave policies failed: $_"
    }
}

function Step-Claude {
    Say 'Проверувам Claude Code… ' -NoNewline
    $s = Get-ClaudeState
    if ($s.Ok) {
        Say-Ok "веќе е инсталиран ($($s.Version))"
        if (-not $s.InPath) { Add-ToUserPath $s.Dir }
        return
    }
    Say-Warn 'не е инсталиран'
    if ($CheckOnly) { Add-Problem 'Claude Code недостасува.'; return }

    Say 'Инсталирам Claude Code…'
    [void](Invoke-ChildPowerShell 'irm https://claude.ai/install.ps1 | iex')
    if (Test-Path -LiteralPath (Join-Path $LocalBin 'claude.exe')) { Add-ToUserPath $LocalBin }
    Update-SessionPath
    $s = Get-ClaudeState
    if (-not $s.Ok) {
        Say-Warn 'Пробувам на друг начин (winget)…'
        [void](Install-WithWinget 'Anthropic.ClaudeCode')
        Update-SessionPath
        $s = Get-ClaudeState
    }
    if ($s.Ok) {
        if (-not $s.InPath) { Add-ToUserPath $s.Dir }
        Say-Ok "Готово. ($($s.Version))"
    } else {
        Say-Bad 'Claude Code не можеше да се инсталира.'
        Add-Problem "Claude Code не се инсталираше. $NetHint"
    }
}

function Step-Nvda {
    Say 'Проверувам NVDA… ' -NoNewline
    $s = Get-NvdaState
    if ($s.Ok) {
        $what = 'веќе е инсталиран'
        if ($s.Portable) { $what = 'работи (преносна верзија)' }
        $extra = @()
        if ($s.Version) { $extra += $s.Version }
        if (-not $s.Portable) { if ($s.Running) { $extra += 'вклучен' } else { $extra += 'моментално исклучен' } }
        if ($extra.Count -gt 0) { $what += ' (' + ($extra -join ', ') + ')' }
        Say-Ok $what
        return
    }
    Say-Warn 'не е инсталиран'
    if ($CheckOnly) { Add-Problem 'NVDA недостасува.'; return }

    Say 'Инсталирам NVDA…'
    [void](Install-WithWinget 'NVAccess.NVDA' -Machine)
    $s = Get-NvdaState
    if (-not $s.Ok) {
        Say-Warn 'Пробувам на друг начин (директно од nvaccess.org)…'
        [void](Install-NvdaDirect)
        $s = Get-NvdaState
    }
    if ($s.Ok) {
        Say-Ok "Готово. ($($s.Version))"
        if (-not $s.Running -and $s.Path) {
            # Started after the bridge add-on and the Macedonian settings are in place (Start-PendingNvda).
            $script:NvdaStartPending = $s.Path
        }
    } else {
        Say-Bad 'NVDA не можеше да се инсталира.'
        Add-Problem "NVDA не се инсталираше. $NetHint Може да го инсталирате и рачно од nvaccess.org."
    }
}

# ---------------------------------------------------------------------------------------------
# NVDA in Macedonian (interface language + voice)
#
# Facts this relies on (verified against NVDA release-2026.3.2 source, see installer notes):
#   nvda.ini [general] language = mk          (source/locale/mk exists; default is "Windows")
#   nvda.ini [speech] synth = espeak, [[espeak]] voice = mk
#        (eSpeak voice id = lowercase basename of the eSpeak NG identifier "zls/mk")
#   nvda.ini [speech] synth = RHVoice, [[RHVoice]] voice = Suze   (RHVoice voice ids = profile names)
#   An add-on folder %APPDATA%\nvda\addons\<manifest name> is loaded at NVDA start without any
#   state entry (addonHandler._getAvailableAddonsFromPath); only onInstall tasks are not run, so the
#   RHVoice onInstall task (move synthDrivers\RHVoice\config to <config>\RHVoice-config) is done here.
#   NVDA saves its config on exit, so NVDA must be stopped (nvda.exe -q) before nvda.ini is edited.
# ---------------------------------------------------------------------------------------------

$NvdaSchemaVersion = 25   # config.configSpec.latestSchemaVersion in NVDA 2026.3.2 (only used when nvda.ini is missing)
$RhvoicePinned = @{
    Name = 'RHVoice'; Version = '1.18.201'
    Url = 'https://github.com/RHVoice/RHVoice/releases/download/1.18.2/RHVoice-1.18.201.nvda-addon'
    Sha256 = 'f15a127a15b0bdd531d0cb95072ce8750b1399652917f8d192bed05eaf3ca7b9'
    LastTested = [version]'2026.1.0'; MinNvda = [version]'2021.1.0'
}
$SuzePinned = @{
    Name = 'RHVoice-voice-Macedonian-Suze'; Voice = 'Suze'; Version = '4.2.1028.12'
    Url = 'https://github.com/RHVoice/suze-mkd/releases/download/v4.2/RHVoice-voice-Macedonian-Suze-4.2.1028.12.nvda-addon'
    Sha256 = '1ddaae12a4ae20494927e4a10262796e7fe8813a14f027a036853366583c587c'
}
$script:NvdaStartPending = $null

# ---- minimal configobj (nvda.ini) line editor: keeps every other line exactly as it is ----

function Read-NvdaIni([string]$Path) {
    $ini = @{ Path = $Path; Exists = $false; Bom = $false; NewLine = "`r`n"; Lines = (New-Object 'System.Collections.Generic.List[string]') }
    if (-not (Test-Path -LiteralPath $Path)) { return $ini }
    $bytes = [IO.File]::ReadAllBytes($Path)
    $offset = 0
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { $ini.Bom = $true; $offset = 3 }
    $text = [Text.Encoding]::UTF8.GetString($bytes, $offset, $bytes.Length - $offset)
    if ($text.Contains("`r`n")) { $ini.NewLine = "`r`n" } elseif ($text.Contains("`n")) { $ini.NewLine = "`n" }
    $parts = $text -split "`r?`n"
    if ($parts.Count -gt 0 -and $parts[$parts.Count - 1] -eq '') { $parts = $parts[0..($parts.Count - 2)] }
    foreach ($p in $parts) { $ini.Lines.Add($p) }
    $ini.Exists = $true
    return $ini
}

function Write-NvdaIni($Ini) {
    $text = ($Ini.Lines -join $Ini.NewLine) + $Ini.NewLine
    $enc = New-Object System.Text.UTF8Encoding ([bool]$Ini.Bom)
    $dir = Split-Path -Parent $Ini.Path
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    [IO.File]::WriteAllText($Ini.Path, $text, $enc)
}

function Get-IniHeader([string]$Line) {
    if ($Line -match '^\s*(\[+)\s*([^\[\]]+?)\s*(\]+)\s*(#.*)?$' -and $Matches[1].Length -eq $Matches[3].Length) {
        return @{ Depth = $Matches[1].Length; Name = $Matches[2] }
    }
    return $null
}

# Locates a section by path (e.g. 'speech','espeak'). Returns Start (header line, -1 = root),
# KeysEnd (first subsection header or section end) and End (first line after the section incl. subsections).
function Find-IniSection($Lines, [string[]]$Path) {
    $want = $Path.Count
    $start = -1
    if ($want -gt 0) {
        $stack = New-Object System.Collections.ArrayList
        for ($i = 0; $i -lt $Lines.Count; $i++) {
            $h = Get-IniHeader $Lines[$i]
            if (-not $h) { continue }
            while ($stack.Count -ge $h.Depth) { $stack.RemoveAt($stack.Count - 1) }
            while ($stack.Count -lt $h.Depth - 1) { [void]$stack.Add('') }
            [void]$stack.Add($h.Name)
            if ($h.Depth -eq $want) {
                $match = $true
                for ($k = 0; $k -lt $want; $k++) { if ($stack[$k] -ne $Path[$k]) { $match = $false; break } }
                if ($match) { $start = $i; break }
            }
        }
        if ($start -lt 0) { return $null }
    }
    $keysEnd = -1
    $end = $Lines.Count
    for ($j = $start + 1; $j -lt $Lines.Count; $j++) {
        $h = Get-IniHeader $Lines[$j]
        if (-not $h) { continue }
        if ($h.Depth -le $want) { $end = $j; break }
        if ($keysEnd -lt 0) { $keysEnd = $j }
    }
    if ($keysEnd -lt 0) { $keysEnd = $end }
    return @{ Start = $start; KeysEnd = $keysEnd; End = $end }
}

function ConvertFrom-IniValue([string]$Raw) {
    $v = $Raw.Trim()
    if ($v -match '^"(.*)"\s*(#.*)?$') { return $Matches[1] }
    if ($v -match "^'(.*)'\s*(#.*)?$") { return $Matches[1] }
    if ($v -match '^(.*?)\s+#') { return $Matches[1].Trim() }
    return $v
}

function Get-IniValue($Lines, [string[]]$Path, [string]$Key) {
    $s = Find-IniSection $Lines $Path
    if (-not $s) { return $null }
    $re = '^\s*' + [regex]::Escape($Key) + '\s*=(.*)$'
    for ($i = $s.Start + 1; $i -lt $s.KeysEnd; $i++) {
        if ($Lines[$i] -match $re) { return (ConvertFrom-IniValue $Matches[1]) }
    }
    return $null
}

function Add-IniSection($Lines, [string[]]$Path) {
    for ($d = 1; $d -le $Path.Count; $d++) {
        $sub = [string[]]$Path[0..($d - 1)]
        if (Find-IniSection $Lines $sub) { continue }
        $parentPath = [string[]]@()
        if ($d -gt 1) { $parentPath = [string[]]$Path[0..($d - 2)] }
        $parent = Find-IniSection $Lines $parentPath
        $header = ("`t" * ($d - 1)) + ('[' * $d) + $Path[$d - 1] + (']' * $d)
        $Lines.Insert($parent.End, $header)
    }
}

function Set-IniValue($Lines, [string[]]$Path, [string]$Key, [string]$Value) {
    Add-IniSection $Lines $Path
    $s = Find-IniSection $Lines $Path
    $re = '^(\s*)' + [regex]::Escape($Key) + '\s*='
    $lastKey = $s.Start
    for ($i = $s.Start + 1; $i -lt $s.KeysEnd; $i++) {
        if ($Lines[$i] -match $re) { $Lines[$i] = $Matches[1] + "$Key = $Value"; return }
        if ($Lines[$i] -match '^\s*[^#\s\[][^=]*=') { $lastKey = $i }
    }
    $Lines.Insert($lastKey + 1, ("`t" * $Path.Count) + "$Key = $Value")
}

# ---- NVDA facts ----

function Get-NvdaConfigDir {
    if ($NvdaConfigPath) { return $NvdaConfigPath }
    foreach ($k in @('HKLM:\SOFTWARE\NVDA', 'HKLM:\SOFTWARE\WOW6432Node\NVDA')) {
        try {
            $v = (Get-ItemProperty -LiteralPath $k -ErrorAction Stop).configInLocalAppData
            if ($v) { return (Join-Path $env:LOCALAPPDATA 'nvda') }
        } catch { }
    }
    return (Join-Path $env:APPDATA 'nvda')
}

function Test-MacedonianVoice([string]$Synth, [string]$Voice) {
    if (-not $Voice) { return $false }
    switch -Regex ($Synth) {
        '^espeak$' { return ((($Voice -split '[\\/]')[-1] -split '\+')[0].ToLowerInvariant() -eq 'mk') }
        '^rhvoice$' { if (($Voice -split '\+')[0] -match '^(?i)(suze|kiko)$') { return $true } }
    }
    return ($Voice -match '(?i)macedon|македон|(^|[^a-z])mk[-_]mk([^a-z]|$)|^mk$|(^|[^a-z])(suze|kiko)([^a-z]|$)')
}

function Get-DisabledAddons([string]$ConfigDir) {
    $f = Join-Path $ConfigDir 'addonsState.json'
    $names = @()
    if (Test-Path -LiteralPath $f) {
        try {
            $j = [IO.File]::ReadAllText($f) | ConvertFrom-Json
            foreach ($cat in @('disabledAddons', 'pendingDisableSet', 'pendingRemovesSet')) {
                if ($j.PSObject.Properties.Name -contains $cat) { $names += @($j.$cat) }
            }
        } catch { Write-Log "Could not read ${f}: $_" }
    }
    return $names
}

function Get-RhvoiceMacedonianVoices([string]$AddonsDir) {
    $voices = @()
    if (Test-Path -LiteralPath $AddonsDir) {
        foreach ($d in Get-ChildItem -LiteralPath $AddonsDir -Directory -ErrorAction SilentlyContinue) {
            if ($d.Name -match '^RHVoice-voice-Macedonian-([A-Za-z]+)$') { $voices += $Matches[1] }
        }
    }
    return $voices
}

# Where to get a compatible RHVoice synth add-on for this NVDA version, or $null (= use eSpeak).
function Get-RhvoiceSource([string]$Version) {
    if ($Version -notmatch '^(\d{4})\.(\d+)(?:\.(\d+))?') { Write-Log "RHVoice: unknown NVDA version '$Version' -> eSpeak"; return $null }
    $apiVer = '{0}.{1}.{2}' -f $Matches[1], $Matches[2], $(if ($Matches[3]) { $Matches[3] } else { '0' })
    $v = [version]$apiVer
    try {
        # The NVDA Add-on Store lists only add-ons compatible with the given NVDA API version.
        $url = "https://addonStore.nvaccess.org/en/stable/$apiVer.json"
        $text = (Invoke-WebRequest -UseBasicParsing -Uri $url -ErrorAction Stop).Content
        $m = [regex]::Match($text, '"addonId"\s*:\s*"RHVoice"')
        if (-not $m.Success) { Write-Log "RHVoice: not listed in $url (not compatible) -> eSpeak"; return $null }
        $next = $text.IndexOf('"addonId"', $m.Index + 10)
        if ($next -lt 0) { $next = $text.Length }
        $obj = $text.Substring($m.Index, $next - $m.Index)
        $u = [regex]::Match($obj, '"URL"\s*:\s*"(https://[^"]+\.nvda-addon)"')
        $h = [regex]::Match($obj, '"sha256"\s*:\s*"([0-9a-fA-F]{64})"')
        $n = [regex]::Match($obj, '"addonVersionName"\s*:\s*"([^"]+)"')
        if ($u.Success -and $h.Success) {
            Write-Log "RHVoice: store lists $($n.Groups[1].Value) for NVDA $apiVer"
            return @{ Name = 'RHVoice'; Version = $n.Groups[1].Value; Url = $u.Groups[1].Value; Sha256 = $h.Groups[1].Value.ToLowerInvariant() }
        }
        Write-Log 'RHVoice: store entry incomplete, using the pinned version check'
    } catch { Write-Log "RHVoice: add-on store query failed ($_), using the pinned version check" }
    # Offline fallback: NVDA accepts an add-on if minimumNVDAVersion <= NVDA and lastTestedNVDAVersion >=
    # NVDA's BACK_COMPAT_TO. BACK_COMPAT_TO is 2026.1.0 for all 2026.x releases; assume it moves with the year.
    if ($v -ge $RhvoicePinned.MinNvda -and $v -lt [version]('{0}.1.0' -f ($RhvoicePinned.LastTested.Major + 1))) {
        Write-Log "RHVoice: pinned $($RhvoicePinned.Version) assumed compatible with NVDA $apiVer"
        return $RhvoicePinned
    }
    Write-Log "RHVoice: pinned $($RhvoicePinned.Version) not compatible with NVDA $apiVer -> eSpeak"
    return $null
}

# Decides what to change. Pure: looks at nvda.ini lines and the add-ons folder only.
function Get-NvdaLanguagePlan($Ini, [string]$ConfigDir, $RhvoiceSource) {
    $L = $Ini.Lines
    $addonsDir = Join-Path $ConfigDir 'addons'
    $plan = @{ SetLanguage = $false; Voice = 'keep'; VoiceText = ''; LangText = '' }

    $lang = Get-IniValue $L @('general') 'language'
    if (-not $lang) { $lang = 'Windows' }
    $uiCulture = ''
    try { $uiCulture = (Get-UICulture).Name } catch { }
    if ($lang -match '^(?i)mk([-_]mk)?$') { $plan.LangText = "интерфејсот е веќе на македонски ($lang)" }
    elseif ($lang -eq 'Windows' -and $uiCulture -match '^(?i)mk') { $plan.LangText = "интерфејсот е веќе на македонски (според Windows, $uiCulture)" }
    else {
        $plan.SetLanguage = $true
        $shown = $lang
        if ($lang -eq 'Windows') { $shown = "според Windows, $uiCulture" }
        $plan.LangText = "интерфејсот е на друг јазик ($shown)"
    }

    $synth = Get-IniValue $L @('speech') 'synth'
    if (-not $synth) { $synth = 'auto' }
    $voice = ''
    if ($synth -ne 'auto') { $voice = [string](Get-IniValue $L @('speech', $synth) 'voice') }
    $plan.CurrentSynth = $synth; $plan.CurrentVoice = $voice
    $disabled = Get-DisabledAddons $ConfigDir
    $mkRhVoices = @(Get-RhvoiceMacedonianVoices $addonsDir | Where-Object { $disabled -notcontains "RHVoice-voice-Macedonian-$_" })
    $haveRhvoice = (Test-Path -LiteralPath (Join-Path $addonsDir 'RHVoice\manifest.ini')) -and ($disabled -notcontains 'RHVoice')

    if (Test-MacedonianVoice $synth $voice) {
        $plan.VoiceText = "гласот е веќе македонски ($synth, $voice)"
        return $plan
    }
    if ($synth -ieq 'RHVoice' -and -not $voice -and $haveRhvoice -and $mkRhVoices.Count -gt 0) {
        # RHVoice without an explicit voice picks the voice matching NVDA's language; make it explicit.
        $plan.Voice = 'rhvoice-existing'; $plan.VoiceName = $mkRhVoices[0]
        $plan.VoiceText = "RHVoice без избран глас – ќе го изберам македонскиот глас $($mkRhVoices[0])"
        return $plan
    }
    $what = $synth
    if ($voice) { $what = "$synth, $voice" }
    if ($haveRhvoice -and $mkRhVoices.Count -gt 0) {
        $plan.Voice = 'rhvoice-existing'; $plan.VoiceName = $mkRhVoices[0]
        $plan.VoiceText = "гласот не е македонски ($what) – ќе го изберам веќе инсталираниот RHVoice $($mkRhVoices[0])"
    } elseif ($RhvoiceSource -and ($disabled -notcontains 'RHVoice')) {
        $plan.Voice = 'rhvoice-install'; $plan.VoiceName = $SuzePinned.Voice
        if ($mkRhVoices.Count -gt 0) { $plan.VoiceName = $mkRhVoices[0] }
        $plan.InstallRhvoice = -not $haveRhvoice
        $plan.InstallSuze = ($mkRhVoices.Count -eq 0)
        $plan.VoiceText = "гласот не е македонски ($what) – ќе инсталирам и изберам македонски глас RHVoice $($plan.VoiceName)"
    } else {
        $plan.Voice = 'espeak'
        $plan.VoiceText = "гласот не е македонски ($what) – ќе го изберам македонскиот глас на eSpeak NG (mk)"
    }
    return $plan
}

function Save-AddonDownload($Source, [string]$Dir) {
    $file = Join-Path $Dir ($Source.Name + '.nvda-addon')
    Get-Download $Source.Url $file
    $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $Source.Sha256.ToLowerInvariant()) { throw "SHA256 mismatch for $($Source.Url): $hash" }
    Write-Log "SHA256 OK: $($Source.Name) $($Source.Version)"
    return $file
}

# Extracts a .nvda-addon into <addons>\<manifest name> (what NVDA's own install completes to).
function Install-NvdaAddonFile([string]$File, [string]$ExpectedName, [string]$AddonsDir, [string]$ConfigDir) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($File)
    try {
        $entry = $zip.GetEntry('manifest.ini')
        if (-not $entry) { throw "$File has no manifest.ini" }
        $reader = New-Object IO.StreamReader($entry.Open())
        $manifest = $reader.ReadToEnd(); $reader.Close()
    } finally { $zip.Dispose() }
    if ($manifest -notmatch '(?m)^name\s*=\s*(\S+)') { throw "$File manifest has no name" }
    $name = $Matches[1]
    if ($name -ne $ExpectedName) { throw "Unexpected add-on name $name (expected $ExpectedName)" }
    $dest = Join-Path $AddonsDir $name
    if (Test-Path -LiteralPath $dest) { Write-Log "Add-on $name already present, not touched"; return }
    New-Item -ItemType Directory -Force -Path $AddonsDir | Out-Null
    $tmp = "$dest.pomoshnik-tmp"
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
    [IO.Compression.ZipFile]::ExtractToDirectory($File, $tmp)
    Rename-Item -LiteralPath $tmp -NewName $name
    Write-Log "Installed NVDA add-on $name -> $dest"
    if ($name -eq 'RHVoice') {
        # Same as RHVoice's installTasks.onInstall (not run when NVDA itself does not install the bundle).
        $cfgSrc = Join-Path $dest 'synthDrivers\RHVoice\config'
        $userCfg = Join-Path $ConfigDir 'RHVoice-config'
        if (Test-Path -LiteralPath $cfgSrc) {
            if (-not (Test-Path -LiteralPath $userCfg)) { Move-Item -LiteralPath $cfgSrc -Destination $userCfg; Write-Log "Moved RHVoice config to $userCfg" }
            else { Remove-Item -LiteralPath $cfgSrc -Recurse -Force }
        }
    }
}

function Stop-Nvda([string]$NvdaExe) {
    Write-Log "Stopping NVDA: $NvdaExe -q"
    try {
        $p = Start-Process -FilePath $NvdaExe -ArgumentList '-q' -PassThru -ErrorAction Stop
        [void]$p.WaitForExit(20000)
    } catch { Write-Log "nvda -q failed: $_" }
    for ($i = 0; $i -lt 60; $i++) {
        if (-not (Get-Process -Name 'nvda' -ErrorAction SilentlyContinue)) { Write-Log 'NVDA stopped'; return $true }
        Start-Sleep -Milliseconds 500
    }
    Write-Log 'NVDA did not stop within 30 s'
    return $false
}

function Step-NvdaLanguage {
    if (-not $SetNvdaMacedonian -and -not $CheckOnly) { Write-Log 'NVDA language step not requested'; return }
    Say 'Проверувам јазик на NVDA… ' -NoNewline
    $nv = Get-NvdaState
    if (-not $NvdaConfigPath) {
        if (-not $nv.Found) { Say-Warn 'прескокнато (NVDA не е инсталиран)'; return }
        if ($nv.Portable) { Say-Warn 'прескокнато (работи преносна верзија на NVDA)'; return }
    }
    $configDir = Get-NvdaConfigDir
    $iniPath = Join-Path $configDir 'nvda.ini'
    $version = $NvdaVersion
    if (-not $version -and $nv.Found) { $version = [string]$nv.Version }
    $ini = Read-NvdaIni $iniPath
    Write-Log "NVDA config: $iniPath (exists=$($ini.Exists)); NVDA version '$version'; running=$([bool]$nv.Running)"

    $rhSource = $null
    $pre = Get-NvdaLanguagePlan $ini $configDir $null
    if ($pre.Voice -ne 'keep' -and $pre.Voice -ne 'rhvoice-existing') {
        $rhSource = Get-RhvoiceSource $version
    }
    $plan = Get-NvdaLanguagePlan $ini $configDir $rhSource
    Write-Log "Plan: language: $($plan.LangText) | voice: $($plan.VoiceText) | synth=$($plan.CurrentSynth) voice=$($plan.CurrentVoice)"

    if (-not $plan.SetLanguage -and $plan.Voice -eq 'keep') {
        Say-Ok 'NVDA веќе зборува македонски — не менувам ништо.'
        Say "  ($($plan.LangText); $($plan.VoiceText))" DarkGray
        return
    }
    if (-not $ini.Exists) { Say-Warn 'NVDA уште не е стартуван (нема поставки)' } else { Say-Warn 'треба да се промени' }
    Say "  – $($plan.LangText)$(if ($plan.SetLanguage) { ' – ќе го поставам на македонски (mk)' })"
    Say "  – $($plan.VoiceText)"
    if ($CheckOnly) {
        if (-not $SetNvdaMacedonian) { Say '  (само проверка; инсталацијата го прави ова ако е штиклирано „Постави го NVDA на македонски јазик“)' DarkGray }
        else { Say '  (само проверка – ништо не е сменето)' DarkGray }
        return
    }

    # Download before NVDA is stopped, so it is silent for as short a time as possible.
    $tmp = New-TempDir
    $files = @{}
    try {
        if ($plan.Voice -eq 'rhvoice-install') {
            try {
                Say 'Преземам македонски глас RHVoice…'
                if ($plan.InstallRhvoice) { $files['RHVoice'] = Save-AddonDownload $rhSource $tmp }
                if ($plan.InstallSuze) { $files['Suze'] = Save-AddonDownload $SuzePinned $tmp }
            } catch {
                Write-Log "RHVoice download failed: $_"
                Say-Warn 'Гласот RHVoice не можеше да се преземе – ќе го користам македонскиот глас на eSpeak NG.'
                $rhSource = $null
                $files = @{}
            }
        }

        $wasRunning = [bool](Get-Process -Name 'nvda' -ErrorAction SilentlyContinue)
        if ($wasRunning -and -not $NvdaConfigPath) {
            Say-Warn 'NVDA ќе се исклучи за неколку секунди и потоа повторно ќе се вклучи.'
            if (-not (Stop-Nvda $nv.Path)) {
                Say-Bad 'NVDA не можеше да се исклучи, па јазикот не е сменет. Исклучете го NVDA (NVDA+Q) и стартувајте ја инсталацијата повторно.'
                return
            }
            # NVDA saved its settings while exiting: decide again on what is in the file now.
            $ini = Read-NvdaIni $iniPath
        }
        $plan = Get-NvdaLanguagePlan $ini $configDir $rhSource
        if ($plan.Voice -eq 'rhvoice-install' -and (($plan.InstallRhvoice -and -not $files['RHVoice']) -or ($plan.InstallSuze -and -not $files['Suze']))) {
            $plan.Voice = 'espeak'; $plan.VoiceText = 'македонски глас на eSpeak NG (mk)'
        }

        try {
            if ($ini.Exists) {
                $backup = "$iniPath.pomoshnik-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
                Copy-Item -LiteralPath $iniPath -Destination $backup
                Write-Log "Backup: $backup"
                Say "  Резервна копија од старите поставки: $backup" DarkGray
            } else {
                $ini.Lines.Add("schemaVersion = $NvdaSchemaVersion")
                Write-Log "nvda.ini did not exist; creating it with schemaVersion = $NvdaSchemaVersion"
            }
            $addonsDir = Join-Path $configDir 'addons'
            if ($plan.Voice -eq 'rhvoice-install') {
                if ($plan.InstallRhvoice) { Install-NvdaAddonFile $files['RHVoice'] 'RHVoice' $addonsDir $configDir }
                if ($plan.InstallSuze) { Install-NvdaAddonFile $files['Suze'] $SuzePinned.Name $addonsDir $configDir }
            }
            if ($plan.SetLanguage) { Set-IniValue $ini.Lines @('general') 'language' 'mk'; Write-Log 'Set [general] language = mk' }
            switch ($plan.Voice) {
                'espeak' {
                    Set-IniValue $ini.Lines @('speech') 'synth' 'espeak'
                    Set-IniValue $ini.Lines @('speech', 'espeak') 'voice' 'mk'
                    Write-Log 'Set [speech] synth = espeak, [[espeak]] voice = mk'
                }
                { $_ -eq 'rhvoice-install' -or $_ -eq 'rhvoice-existing' } {
                    Set-IniValue $ini.Lines @('speech') 'synth' 'RHVoice'
                    Set-IniValue $ini.Lines @('speech', 'RHVoice') 'voice' $plan.VoiceName
                    Write-Log "Set [speech] synth = RHVoice, [[RHVoice]] voice = $($plan.VoiceName)"
                }
            }
            Write-NvdaIni $ini
            $done = @()
            if ($plan.SetLanguage) { $done += 'интерфејс на македонски' }
            if ($plan.Voice -eq 'espeak') { $done += 'глас eSpeak NG македонски' }
            elseif ($plan.Voice -ne 'keep') { $done += "глас RHVoice $($plan.VoiceName)" }
            if ($done.Count -eq 0) { $done += 'ништо не требаше да се менува' }
            Say-Ok ("Готово: NVDA е поставен на македонски (" + ($done -join ', ') + ').')
        } catch {
            Write-Log "Changing NVDA settings failed: $($_ | Out-String)"
            Say-Bad 'Поставките на NVDA не можеа да се сменат. NVDA ќе работи како досега.'
        }

        $profiles = Join-Path $configDir 'profiles'
        if (Test-Path -LiteralPath $profiles) {
            $withSpeech = @(Get-ChildItem -LiteralPath $profiles -Filter '*.ini' -ErrorAction SilentlyContinue | Where-Object { Select-String -LiteralPath $_.FullName -Pattern '^\s*\[speech\]' -Quiet })
            if ($withSpeech.Count -gt 0) {
                Write-Log "NVDA profiles with their own speech settings (not changed): $(($withSpeech | ForEach-Object { $_.Name }) -join ', ')"
                Say-Warn '  Внимание: некои NVDA профили имаат свои поставки за говор; тие не се менувани.'
            }
        }
        if ($wasRunning -and -not $NvdaConfigPath) {
            Say 'Повторно го вклучувам NVDA…'
            try { Start-Process -FilePath $nv.Path | Out-Null } catch { Write-Log "Could not restart NVDA: $_" }
        }
    } finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

# NVDA installed by this script is started only after its Macedonian settings are written.
function Start-PendingNvda {
    if ($script:NvdaStartPending -and -not (Get-Process -Name 'nvda' -ErrorAction SilentlyContinue)) {
        Say 'Го вклучувам NVDA…'
        try { Start-Process -FilePath $script:NvdaStartPending | Out-Null } catch { Write-Log "Could not start NVDA: $_" }
    }
    $script:NvdaStartPending = $null
}

# ---------------------------------------------------------------------------------------------
# NVDA add-on "Pomoshnik Bridge" (pomoshnikBridge.nvda-addon, shipped next to this script by Pomoshnik.iss;
# built by build.ps1 from nvda-addon\). The app speaks through it: replies in a lower voice, and NVDA does not
# talk over them while the agent works (ARCHITECTURE.md "NVDA bridge"). Optional: without it the app speaks
# through nvdaControllerClient.dll as before, so a failure is only a warning.
# Installed like the RHVoice add-on (see Install-NvdaAddonFile): extracted into <NVDA config>\addons\pomoshnikBridge,
# which NVDA loads at its next start without an addonsState entry. Installed if missing, replaced only if the
# installed version is older, left alone if he disabled it. Nothing else in NVDA's folder is touched.
# A running NVDA must restart to load it: it is stopped (nvda.exe -q) and started again afterwards by
# Start-PendingNvda (after the language step, so NVDA restarts once even if both steps change something).
# ---------------------------------------------------------------------------------------------

$BridgeAddonName = 'pomoshnikBridge'

function Find-BridgePackage {
    foreach ($p in @((Join-Path $PSScriptRoot 'pomoshnikBridge.nvda-addon'), (Join-Path $PSScriptRoot '..\dist\pomoshnikBridge.nvda-addon'))) {
        if (Test-Path -LiteralPath $p) { return (Resolve-Path -LiteralPath $p).Path }
    }
    return $null
}

function Get-ManifestField([string]$Text, [string]$Key) {
    if ($Text -match ('(?m)^\s*' + [regex]::Escape($Key) + '\s*=\s*"?([^"\r\n]*?)"?\s*$')) { return $Matches[1].Trim() }
    return $null
}

function Get-ZipManifestText([string]$File) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($File)
    try {
        $entry = $zip.GetEntry('manifest.ini')
        if (-not $entry) { throw "$File has no manifest.ini" }
        $reader = New-Object IO.StreamReader($entry.Open(), [Text.Encoding]::UTF8)
        try { return $reader.ReadToEnd() } finally { $reader.Close() }
    } finally { $zip.Dispose() }
}

# '1.0' / '2026.3.2' -> [version]; anything unparseable -> 0.0
function ConvertTo-AddonVersion([string]$Text) {
    $m = [regex]::Match([string]$Text, '^\s*(\d+)(?:\.(\d+))?(?:\.(\d+))?')
    if (-not $m.Success) { return [version]'0.0' }
    $parts = @($m.Groups[1].Value, $(if ($m.Groups[2].Success) { $m.Groups[2].Value } else { '0' }), $(if ($m.Groups[3].Success) { $m.Groups[3].Value } else { '0' }))
    return [version]($parts -join '.')
}

function Install-BridgeFolder([string]$File, [string]$AddonsDir) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $dest = Join-Path $AddonsDir $BridgeAddonName
    $tmp = "$dest.pomoshnik-tmp"
    New-Item -ItemType Directory -Force -Path $AddonsDir | Out-Null
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
    [IO.Compression.ZipFile]::ExtractToDirectory($File, $tmp)
    if (-not (Test-Path -LiteralPath (Join-Path $tmp 'manifest.ini'))) { throw 'extracted add-on has no manifest.ini' }
    if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }   # only our own folder
    Rename-Item -LiteralPath $tmp -NewName $BridgeAddonName
    Write-Log "Installed NVDA add-on $BridgeAddonName -> $dest"
}

function Step-NvdaBridge {
    Say 'Проверувам NVDA додаток „Помошник – мост“… ' -NoNewline
    $nv = Get-NvdaState
    if (-not $NvdaConfigPath) {
        if (-not $nv.Found) { Say-Warn 'прескокнато (NVDA не е инсталиран)'; return }
        if ($nv.Portable) { Say-Warn 'прескокнато (работи преносна верзија на NVDA)'; return }
    }
    $pkg = Find-BridgePackage
    if (-not $pkg) { Say-Warn 'прескокнато (ја нема датотеката pomoshnikBridge.nvda-addon)'; Write-Log "No pomoshnikBridge.nvda-addon next to $PSScriptRoot"; return }
    $manifest = Get-ZipManifestText $pkg
    if ((Get-ManifestField $manifest 'name') -ne $BridgeAddonName) { throw "$pkg is not the $BridgeAddonName add-on" }
    $newVersion = Get-ManifestField $manifest 'version'
    $minNvda = Get-ManifestField $manifest 'minimumNVDAVersion'

    $version = $NvdaVersion
    if (-not $version -and $nv.Found) { $version = [string]$nv.Version }
    if ($version -and $minNvda -and ((ConvertTo-AddonVersion $version) -lt (ConvertTo-AddonVersion $minNvda))) {
        Say-Warn "прескокнато (NVDA $version е постар од $minNvda; Помошник ќе зборува преку NVDA како досега)"
        return
    }

    $configDir = Get-NvdaConfigDir
    $addonsDir = Join-Path $configDir 'addons'
    $installedManifest = Join-Path (Join-Path $addonsDir $BridgeAddonName) 'manifest.ini'
    $haveVersion = $null
    if (Test-Path -LiteralPath $installedManifest) { $haveVersion = Get-ManifestField ([IO.File]::ReadAllText($installedManifest)) 'version' }
    Write-Log "NVDA bridge add-on: package $newVersion ($pkg), installed '$haveVersion' in $addonsDir, NVDA '$version'"
    if ((Get-DisabledAddons $configDir) -contains $BridgeAddonName) {
        Say-Warn "исклучен во NVDA ($haveVersion) – не го менувам"
        Say '  (Помошник тогаш зборува преку NVDA како порано; додатокот се вклучува во NVDA → Алатки → Продавница за додатоци)' DarkGray
        return
    }
    if ($haveVersion -and (ConvertTo-AddonVersion $haveVersion) -ge (ConvertTo-AddonVersion $newVersion)) {
        Say-Ok "веќе е инсталиран ($haveVersion)"
        return
    }
    if ($haveVersion) { Say-Warn "постара верзија ($haveVersion) – ќе ја заменам со $newVersion" }
    else { Say-Warn "не е инсталиран – ќе го инсталирам ($newVersion)" }
    Say '  (со него одговорите на Помошник се читаат со подлабок глас и NVDA не зборува преку нив)' DarkGray
    if ($CheckOnly) { Say '  (само проверка – ништо не е сменето)' DarkGray; return }

    $running = [bool](Get-Process -Name 'nvda' -ErrorAction SilentlyContinue)
    if ($running -and -not $NvdaConfigPath) {
        Say-Warn 'NVDA ќе се исклучи за неколку секунди за да го вчита додатокот, и потоа повторно ќе се вклучи.'
        if (-not (Stop-Nvda $nv.Path)) {
            Say-Bad 'NVDA не можеше да се исклучи, па додатокот не е инсталиран. Исклучете го NVDA (NVDA+Q) и стартувајте ја инсталацијата повторно.'
            return
        }
        $script:NvdaStartPending = $nv.Path   # started again by Start-PendingNvda (also if the install fails)
    }
    try {
        Install-BridgeFolder $pkg $addonsDir
        Say-Ok ('Готово: додатокот „Помошник – мост“ ' + $newVersion + ' е инсталиран.')
        if (-not $running) { Say '  (ќе се вчита следниот пат кога NVDA ќе се вклучи)' DarkGray }
    } catch {
        Write-Log "NVDA bridge add-on install failed: $($_ | Out-String)"
        Say-Warn 'Додатокот „Помошник – мост“ не можеше да се инсталира. Помошник ќе зборува преку NVDA како досега.'
    }
}

# ---------------------------------------------------------------------------------------------
# Macedonian Windows (SAPI) voice: RHVoice Suze, used by the app only when NVDA is off.
#
# Facts this relies on (checked on RHVoice-voice-Macedonian-Suze-v4.2.1028.22-setup.exe):
#   NSIS 3 wrapper (silent switch /S), manifest requireAdministrator (UAC), not Authenticode-signed
#   (so it is verified by SHA256, the GitHub release digest). It chains 4 per-machine MSIs: RHVoice
#   x64 + x86 1.18.1, the Macedonian language pack 1.28.2 and the Suze voice 4.2.2. None of them has
#   a ScheduleReboot/ForceReboot action.
#   RHVoice registers NO static voice token: it registers a SAPI token enumerator,
#   HKLM\SOFTWARE\Microsoft\Speech\Voices\TokenEnums\RHVoice (in-proc COM server rhvoicesvr.dll), and
#   the voice data goes to %ProgramData%\rhvoice.org\RHVoice\data\voices\suze. So the check below looks
#   at static tokens (Language 42F = mk-MK), at that enumerator + the Suze data, and asks SAPI itself.
#   Licence: Suze voice CC BY-NC-ND 4.0 (UNICEF), language data AGPL; downloaded, not bundled.
# ---------------------------------------------------------------------------------------------

$SuzeSapiPinned = @{
    Name = 'RHVoice-voice-Macedonian-Suze-SAPI'; Version = '4.2.1028.22'
    Url = 'https://github.com/RHVoice/suze-mkd/releases/download/v4.2/RHVoice-voice-Macedonian-Suze-v4.2.1028.22-setup.exe'
    Sha256 = '33952554fa964750a05236ac8b77e9cbd229047c570fcf051b20090aa63bdd9c'
}

# Returns @{ Found; Name; How } for a Windows voice that reads Macedonian.
function Get-MacedonianSapiVoice {
    # 1. Static voice tokens (SAPI 5 desktop and OneCore, 64-bit, 32-bit and per-user); Language is LCID hex, 42F = mk-MK.
    $tokenPaths = @(
        'HKLM:\SOFTWARE\Microsoft\Speech\Voices\Tokens', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Speech\Voices\Tokens',
        'HKCU:\SOFTWARE\Microsoft\Speech\Voices\Tokens',
        'HKLM:\SOFTWARE\Microsoft\Speech_OneCore\Voices\Tokens', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Speech_OneCore\Voices\Tokens',
        'HKCU:\SOFTWARE\Microsoft\Speech_OneCore\Voices\Tokens')
    foreach ($p in $tokenPaths) {
        if (-not (Test-Path -LiteralPath $p)) { continue }
        foreach ($t in Get-ChildItem -LiteralPath $p -ErrorAction SilentlyContinue) {
            try {
                $a = Get-ItemProperty -LiteralPath (Join-Path $t.PSPath 'Attributes') -ErrorAction Stop
                $langs = @(([string]$a.Language) -split '[;\s]+' | Where-Object { $_ } | ForEach-Object { $_.TrimStart('0').ToLowerInvariant() })
                if ($langs -contains '42f') { return @{ Found = $true; Name = [string]$a.Name; How = "token $p\$($t.PSChildName)" } }
            } catch { }
        }
    }
    # 2. RHVoice's token enumerator + the Suze voice data (RHVoice has no static tokens).
    $enum = $false
    foreach ($k in @('HKLM:\SOFTWARE\Microsoft\Speech\Voices\TokenEnums\RHVoice', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Speech\Voices\TokenEnums\RHVoice')) {
        if (Test-Path -LiteralPath $k) { $enum = $true }
    }
    $suzeData = Join-Path $env:ProgramData 'rhvoice.org\RHVoice\data\voices\suze\voice.info'
    if ($enum -and (Test-Path -LiteralPath $suzeData)) { return @{ Found = $true; Name = 'Suze (RHVoice)'; How = 'RHVoice token enumerator + Suze data' } }
    # 3. Ask SAPI itself (System.Speech enumerates token enumerators too).
    try {
        Add-Type -AssemblyName System.Speech -ErrorAction Stop
        $synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
        try {
            foreach ($v in $synth.GetInstalledVoices()) {
                if ($v.Enabled -and $v.VoiceInfo.Culture.TwoLetterISOLanguageName -eq 'mk') {
                    return @{ Found = $true; Name = $v.VoiceInfo.Name; How = 'System.Speech' }
                }
            }
        } finally { $synth.Dispose() }
    } catch { Write-Log "System.Speech voice list failed: $_" }
    return @{ Found = $false; RhvoiceEnum = $enum }
}

function Install-SuzeSapi {
    $tmp = New-TempDir
    try {
        $exe = Join-Path $tmp 'RHVoice-Suze-setup.exe'
        Say 'Преземам македонски глас за Windows (RHVoice Suze)…'
        Get-Download $SuzeSapiPinned.Url $exe
        $hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($hash -ne $SuzeSapiPinned.Sha256) { throw "SHA256 mismatch for $($SuzeSapiPinned.Url): $hash" }
        Write-Log "SHA256 OK: $($SuzeSapiPinned.Name) $($SuzeSapiPinned.Version)"
        Say 'Го инсталирам гласот (тивко, без прашања)…'
        $code = Start-Elevated $exe '/S'
        return ($code -eq 0)
    } catch {
        Write-Log "Suze SAPI voice install failed: $_"
        return $false
    } finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

# Optional: a failure is only a warning (NVDA remains the normal way the app speaks).
function Step-WindowsVoice {
    Say 'Проверувам македонски глас на Windows… ' -NoNewline
    $v = Get-MacedonianSapiVoice
    if ($v.Found) { Say-Ok "веќе е инсталиран ($($v.Name))"; Write-Log "Macedonian SAPI voice: $($v.Name) via $($v.How)"; return }
    Say-Warn 'не е инсталиран'
    Say '  (се користи само кога NVDA е исклучен; без него Помошник тогаш не може да зборува македонски)' DarkGray
    if ($CheckOnly) { Say "  (само проверка; инсталацијата го инсталира гласот RHVoice Suze $($SuzeSapiPinned.Version))" DarkGray; return }

    $ok = Install-SuzeSapi
    $v = Get-MacedonianSapiVoice
    if ($v.Found) { Say-Ok "Готово. ($($v.Name))"; Write-Log "Macedonian SAPI voice installed: $($v.Name) via $($v.How)" }
    else {
        Write-Log "Macedonian SAPI voice still missing after install (installer ok=$ok)"
        Say-Warn 'Македонскиот глас за Windows не се инсталираше. Помошник ќе зборува преку NVDA како досега.'
    }
}

# Pinned MCP packages, read from agent\mcp.template.json so they always match what the app runs.
function Get-McpPackages {
    $found = New-Object System.Collections.ArrayList
    $candidates = @((Join-Path $PSScriptRoot '..\agent\mcp.template.json'), (Join-Path $PSScriptRoot 'agent\mcp.template.json'))
    foreach ($file in $candidates) {
        if (-not (Test-Path -LiteralPath $file)) { continue }
        try {
            $json = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $file).Path) | ConvertFrom-Json
            foreach ($srv in $json.mcpServers.PSObject.Properties) {
                $tokens = @($srv.Value.command) + @($srv.Value.args)
                for ($i = 0; $i -lt $tokens.Count; $i++) {
                    $t = ([string]$tokens[$i]).ToLowerInvariant() -replace '\.(cmd|exe)$', ''
                    if ($t -eq 'npx' -or $t -eq 'uvx') {
                        for ($j = $i + 1; $j -lt $tokens.Count; $j++) {
                            $pkg = [string]$tokens[$j]
                            if (-not $pkg.StartsWith('-')) { [void]$found.Add(@{ Tool = $t; Package = $pkg; Server = $srv.Name }); break }
                        }
                        break
                    }
                }
            }
            Write-Log "MCP packages from ${file}: $(($found | ForEach-Object { $_.Package }) -join ', ')"
            if ($found.Count -gt 0) { return $found }
        } catch { Write-Log "Could not read ${file}: $_" }
    }
    Write-Log 'mcp.template.json not found, using built-in pins'
    [void]$found.Add(@{ Tool = 'npx'; Package = '@playwright/mcp@0.0.88'; Server = 'browser' })
    [void]$found.Add(@{ Tool = 'uvx'; Package = 'windows-mcp==0.9.1'; Server = 'desktop' })
    return $found
}

function Invoke-Prewarm($Item) {
    $tmp = New-TempDir
    try {
        $stdin = Join-Path $tmp 'stdin.txt'; [IO.File]::WriteAllText($stdin, '')
        $out = Join-Path $tmp 'out.txt'; $err = Join-Path $tmp 'err.txt'
        if ($Item.Tool -eq 'npx') { $cmdLine = "/d /c npx -y $($Item.Package) --help" }
        else { $cmdLine = "/d /c uvx $($Item.Package) --help" }
        Write-Log "Pre-warm: cmd $cmdLine"
        $p = Start-Process -FilePath $env:ComSpec -ArgumentList $cmdLine -NoNewWindow -PassThru `
                -RedirectStandardInput $stdin -RedirectStandardOutput $out -RedirectStandardError $err
        $null = $p.Handle
        if (-not $p.WaitForExit(900000)) {
            & taskkill.exe /T /F /PID $p.Id 2>$null | Out-Null
            Write-Log 'Pre-warm timed out'
            return $false
        }
        foreach ($f in @($out, $err)) {
            if (Test-Path -LiteralPath $f) {
                $lines = @(Get-Content -LiteralPath $f -Encoding UTF8 -ErrorAction SilentlyContinue)
                foreach ($l in ($lines | Select-Object -First 15)) { Write-Log "  | $l" }
            }
        }
        Write-Log "Pre-warm exit code: $($p.ExitCode)"
        return ($p.ExitCode -eq 0)
    } catch {
        Write-Log "Pre-warm failed: $_"
        return $false
    } finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

function Step-Prewarm {
    $items = Get-McpPackages
    foreach ($item in $items) {
        $label = $item.Package
        if ($CheckOnly) { Say "Подготвувам $label… прескокнато (само проверка)" DarkGray; continue }
        $haveTool = $false
        if ($item.Tool -eq 'npx') { $haveTool = (Get-NodeState).Ok } else { $haveTool = (Get-UvState).Ok }
        if (-not $haveTool) { Say-Warn "Подготвувам $label… прескокнато ($($item.Tool) не е достапен)"; continue }
        Say "Подготвувам $label (првиот пат трае до неколку минути)… " -NoNewline
        if (Invoke-Prewarm $item) { Say-Ok 'Готово.' }
        else {
            Say-Bad 'не успеа'
            Add-Problem "Додатокот $label не можеше да се преземе. $NetHint"
        }
    }
}

function Get-ClaudeAuth([string]$Exe) {
    $text = ''
    $code = -1
    try {
        $text = (& $Exe auth status --json 2>$null | Out-String)
        $code = $LASTEXITCODE
    } catch { Write-Log "claude auth status threw: $_" }
    $obj = $null
    try { $obj = $text | ConvertFrom-Json } catch { }
    $state = @{ LoggedIn = ($code -eq 0); Method = ''; Plan = ''; Email = '' }
    if ($obj -and ($obj.PSObject.Properties.Name -contains 'loggedIn')) {
        $state.LoggedIn = [bool]$obj.loggedIn
        if ($obj.PSObject.Properties.Name -contains 'authMethod') { $state.Method = [string]$obj.authMethod }
        if ($obj.PSObject.Properties.Name -contains 'subscriptionType') { $state.Plan = [string]$obj.subscriptionType }
        if ($obj.PSObject.Properties.Name -contains 'email') { $state.Email = [string]$obj.email }
    }
    Write-Log ("claude auth status: exit {0}, loggedIn={1}, method={2}, plan={3}" -f $code, $state.LoggedIn, $state.Method, $state.Plan)
    return $state
}

function Show-ClaudeAccount($a) {
    $who = ''
    if ($a.Email) { $who = " како $($a.Email)" }
    $plan = ''
    if ($a.Plan) { $plan = " (претплата: $($a.Plan))" }
    Say-Ok "најавен$who$plan"
    if ($a.Method -and $a.Method -ne 'claude.ai') {
        Say-Warn 'Внимание: најавата не е со Claude претплата (Pro или повисока). Се препорачува најава со неговата Claude сметка.'
    } elseif ($a.Plan -and ($a.Plan -notmatch 'pro|max|team|enterprise')) {
        Say-Warn 'Внимание: за Помошник е потребна Claude претплата Pro или повисока.'
    }
}

function Step-ClaudeLogin {
    Say 'Проверувам најава во Claude… ' -NoNewline
    $c = Get-ClaudeState
    if (-not $c.Ok) {
        Say-Warn 'прескокнато (Claude Code не е инсталиран)'
        return
    }
    $a = Get-ClaudeAuth $c.Path
    if ($a.LoggedIn) { Show-ClaudeAccount $a; return }
    Say-Warn 'не е најавен'
    if ($CheckOnly) { $script:LoginProblem = $true; return }

    for ($attempt = 1; $attempt -le 3; $attempt++) {
        Say ''
        Say 'Сега треба да се најавите во Claude.' Cyan
        Say 'Ќе се отвори прелистувач. Најавете се со НЕГОВАТА Claude сметка (неговиот е-mail и претплата Pro или повисока),' Cyan
        Say 'а не со вашата. Потоа кликнете „Authorize“ (Дозволи) и вратете се во овој прозорец.' Cyan
        Say 'Ако прозорецот побара код, копирајте го кодот од прелистувачот и залепете го тука (десен клик), па притиснете Enter.' Cyan
        Say ''
        [void](Invoke-Console $c.Path 'auth login --claudeai')
        Say ''
        Say 'Проверувам најава во Claude… ' -NoNewline
        $a = Get-ClaudeAuth $c.Path
        if ($a.LoggedIn) { Show-ClaudeAccount $a; return }
        Say-Bad 'сè уште не е најавен'
        if ($attempt -lt 3) {
            $answer = ''
            try { $answer = Read-Host 'Да се обидеме повторно? Притиснете Enter за ДА, или напишете Н и Enter за НЕ' } catch { }
            if ($answer -match '^\s*(н|n)') { break }
        }
    }
    $script:LoginProblem = $true
}

# ---------------------------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------------------------

try {
    Write-Log ("=== install-deps.ps1 start; CheckOnly={0}; PowerShell {1}; Windows {2}; user {3} ===" -f `
        [bool]$CheckOnly, $PSVersionTable.PSVersion, [Environment]::OSVersion.Version, $env:USERNAME)

    Say ''
    Say 'Помошник – проверка и инсталирање на потребните програми' Cyan
    if ($CheckOnly) { Say '(само проверка – ништо не се инсталира и ништо не се менува)' DarkGray }
    else { Say 'Ова може да трае од неколку минути до половина час. Не го затворајте овој прозорец.' DarkGray }
    Say ''

    Update-SessionPath
    if ($OnlyNvdaLanguage) {
        Step-NvdaLanguage
        Exit-Script 0
    }
    if ($OnlyWindowsVoice) {
        Step-WindowsVoice
        Exit-Script 0
    }
    if ($OnlyNvdaBridge) {
        try { Step-NvdaBridge } catch { Write-Log "NVDA bridge step failed: $($_ | Out-String)"; Say-Warn 'Додатокот „Помошник – мост“ не можеше да се провери.' }
        Start-PendingNvda
        Exit-Script 0
    }
    if ($CheckOnly) {
        Say 'Проверувам winget… ' -NoNewline
        if (Test-Winget) { Say-Ok 'достапен' } else { Say-Warn 'не е достапен (ќе се користи директно преземање)' }
    }

    Step-Node
    Step-Uv
    Step-Browser
    Step-BravePolicies
    Step-Claude
    Step-Nvda
    # Before the language step: if it stops NVDA, the language step finds NVDA stopped and Start-PendingNvda
    # starts it once, with both changes.
    try { Step-NvdaBridge } catch { Write-Log "NVDA bridge step failed: $($_ | Out-String)"; Say-Warn 'Додатокот „Помошник – мост“ не можеше да се провери.' }
    try { Step-NvdaLanguage } catch { Write-Log "NVDA language step failed: $($_ | Out-String)"; Say-Warn 'Јазикот на NVDA не можеше да се постави (NVDA работи како досега).' }
    Start-PendingNvda
    try { Step-WindowsVoice } catch { Write-Log "Windows voice step failed: $($_ | Out-String)"; Say-Warn 'Македонскиот глас за Windows не можеше да се провери.' }
    Step-Prewarm
    Step-ClaudeLogin

    Say ''
    if ($Problems.Count -eq 0 -and -not $LoginProblem) {
        if ($CheckOnly) { Say-Ok 'Сè што е потребно е веќе инсталирано.' } else { Say-Ok 'Готово. Сè што е потребно е инсталирано.' }
        Exit-Script 0
    }

    if ($Problems.Count -gt 0) {
        if ($CheckOnly) { Say-Warn 'Недостасува:' } else { Say-Bad 'Не успеав да завршам сè:' }
        foreach ($p in $Problems) { Say "  • $p" Yellow }
    }
    if ($LoginProblem) {
        Say-Warn '  • Claude Code не е најавен. Без најава Помошник не може да работи.'
    }
    Say ''
    if ($CheckOnly) {
        Say 'Што да направите: стартувајте ја инсталацијата на Помошник (PomoshnikSetup.exe) и таа ќе го инсталира она што недостасува.' Cyan
    } else {
        Say 'Што да направите:' Cyan
        if ($LoginProblem) {
            Say '  – За најава во Claude: стартувајте ја инсталацијата повторно, или во Старт менито отворете „Помошник – проверка“.' Cyan
        }
        Say '  – Проверете ја интернет врската и стартувајте ја инсталацијата (PomoshnikSetup.exe) повторно.' Cyan
        Say "  – Ако проблемот остане, испратете ја оваа датотека на тој што ви помага: $LogFile" Cyan
    }
    if ($Problems.Count -gt 0) { Exit-Script 1 } else { Exit-Script 2 }
} catch {
    Write-Log "UNEXPECTED ERROR: $($_ | Out-String)"
    Say ''
    Say-Bad 'Се појави неочекувана грешка.'
    Say "Што да направите: стартувајте ја инсталацијата повторно. Ако не помогне, испратете ја датотеката $LogFile на тој што ви помага." Cyan
    Exit-Script 1
}
