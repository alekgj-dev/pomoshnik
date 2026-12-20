<#
    «Помошник – проверка» (Start menu shortcut). Windows PowerShell 5.1, UTF-8 with BOM.

    Runs `Pomoshnik.exe --check` and shows its output in this window, then (if something is wrong)
    offers to repair: re-run install-deps.ps1 (installs what is missing, Claude login) and/or
    enter a new ElevenLabs key. The window stays open until Enter is pressed.
#>
$ErrorActionPreference = 'Continue'
$Utf8NoBom = New-Object System.Text.UTF8Encoding $false
try { [Console]::OutputEncoding = $Utf8NoBom } catch { }
$OutputEncoding = $Utf8NoBom
try { $Host.UI.RawUI.WindowTitle = 'Помошник – проверка' } catch { }

$AppDir = Split-Path -Parent $PSScriptRoot
$AppExe = Join-Path $AppDir 'Pomoshnik.exe'
$DepsScript = Join-Path $PSScriptRoot 'install-deps.ps1'
$PowerShellExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'

# Same PATH as a freshly started program would get (Machine + User from the registry).
$env:Path = ((@([Environment]::GetEnvironmentVariable('Path', 'Machine'), [Environment]::GetEnvironmentVariable('Path', 'User')) | Where-Object { $_ }) -join ';')

function Wait-Enter {
    Write-Host ''
    try { [void](Read-Host 'Притиснете Enter за да го затворите прозорецот') } catch { }
}

function Ask-YesNo([string]$Question) {
    try { $a = Read-Host "$Question (Д = да, Н = не)" } catch { return $false }
    return ($a -match '^\s*(д|d|y|да|yes)')
}

# Runs Pomoshnik.exe with arguments, shows its output (UTF-8) live, returns the exit code.
function Invoke-App([string[]]$Arguments, [switch]$Quiet) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $AppExe
    $psi.Arguments = ($Arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
    $psi.WorkingDirectory = $AppDir
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = $Utf8NoBom
    $psi.StandardErrorEncoding = $Utf8NoBom
    $p = [System.Diagnostics.Process]::Start($psi)
    while (-not $p.StandardOutput.EndOfStream) {
        $line = $p.StandardOutput.ReadLine()
        if (-not $Quiet) { Write-Host "  $line" }
    }
    $err = $p.StandardError.ReadToEnd()
    $p.WaitForExit()
    if ($err.Trim() -and -not $Quiet) { Write-Host $err.Trim() -ForegroundColor DarkYellow }
    return $p.ExitCode
}

Write-Host ''
Write-Host 'Помошник – проверка' -ForegroundColor Cyan
Write-Host ''

if (-not (Test-Path -LiteralPath $AppExe)) {
    Write-Host 'Помошник не е пронајден. Инсталирајте го повторно (PomoshnikSetup.exe).' -ForegroundColor Red
    Wait-Enter
    exit 1
}

$code = Invoke-App @('--check')
Write-Host ''
if ($code -eq 0) {
    Write-Host 'Сè е во ред. Помошник е подготвен.' -ForegroundColor Green
    Wait-Enter
    exit 0
}

Write-Host 'Нешто не е во ред (погледнете погоре).' -ForegroundColor Yellow
Write-Host 'Ако NVDA е исклучен, вклучете го (Ctrl+Alt+N) и стартувајте ја проверката повторно.' -ForegroundColor Yellow
Write-Host ''

$repaired = $false
if ((Test-Path -LiteralPath $DepsScript) -and (Ask-YesNo 'Да се обидам да го поправам тоа што недостасува (програми, најава во Claude)?')) {
    & $PowerShellExe -NoProfile -ExecutionPolicy Bypass -File $DepsScript -NoPause
    $repaired = $true
    Write-Host ''
}

if (Ask-YesNo 'Дали сакате да внесете нов ElevenLabs клуч?') {
    while ($true) {
        $secure = Read-Host 'Залепете го клучот (десен клик) и притиснете Enter' -AsSecureString
        $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
        try { $key = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
        $key = ($key -replace '[\s"'']', '')
        if (-not $key) { break }
        $r = Invoke-App @('--set-elevenlabs-key', $key) -Quiet
        if ($r -eq 0) { Write-Host 'Клучот е зачуван.' -ForegroundColor Green; $repaired = $true; break }
        elseif ($r -eq 2) { Write-Host 'ElevenLabs не го прифати клучот. Проверете дали е копиран целиот клуч.' -ForegroundColor Red }
        elseif ($r -eq 3) { Write-Host 'Нема врска со ElevenLabs. Проверете ја интернет врската.' -ForegroundColor Red }
        else { Write-Host "Клучот не можеше да се зачува (код $r)." -ForegroundColor Red }
        if (-not (Ask-YesNo 'Да се обидеме повторно?')) { break }
    }
}

if (-not $repaired) { Wait-Enter; exit $code }

Write-Host ''
Write-Host 'Проверка повторно:' -ForegroundColor Cyan
$code = Invoke-App @('--check')
Write-Host ''
if ($code -eq 0) { Write-Host 'Сè е во ред. Помошник е подготвен.' -ForegroundColor Green }
else { Write-Host "Сè уште нешто не е во ред. Испратете ги датотеките од $env:LOCALAPPDATA\Pomoshnik\logs на тој што ви помага." -ForegroundColor Yellow }
Wait-Enter
exit $code
