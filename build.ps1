param(
    [switch]$InstallStartup,
    [switch]$Run
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src  = Join-Path $root 'Program.cs'
$ico  = Join-Path $root 'app.ico'
$exe  = Join-Path $root 'KeyboardBatteryTray.exe'
$csc  = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) {
    throw "Could not find .NET Framework 4 C# compiler at: $csc"
}

$argsList = @(
    '/nologo',
    '/codepage:65001',
    '/optimize+',
    '/target:winexe',
    "/out:$exe",
    '/reference:System.Windows.Forms.dll',
    '/reference:System.Drawing.dll'
)
if (Test-Path $ico) {
    $argsList += "/win32icon:$ico"
}
$argsList += $src

& $csc @argsList
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE"
}

Write-Host "Built: $exe ($((Get-Item $exe).Length) bytes)" -ForegroundColor Green

if ($InstallStartup) {
    Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' `
        -Name 'MeetionKeyboardBattery' -Value "`"$exe`""
    Write-Host 'Registered auto-start in HKCU Run.' -ForegroundColor Cyan
}

if ($Run) {
    Start-Process -FilePath $exe
}
