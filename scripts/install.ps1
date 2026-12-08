#Requires -RunAsAdministrator
# Installs Aircurve from this unzipped folder: the fan-control service plus the tray app.
$ErrorActionPreference = "Stop"
$src = $PSScriptRoot
$dest = Join-Path $env:ProgramFiles "Aircurve"
$svc = "Aircurve"

# PawnIO is the small signed driver that lets Aircurve reach the motherboard's fan chip.
# Its installer ships in this folder, so nothing has to be downloaded by hand.
$pawn = (Get-Service -Name PawnIO -ErrorAction SilentlyContinue) -or (Test-Path (Join-Path $env:ProgramFiles "PawnIO"))
if (-not $pawn) {
    $setup = Join-Path $src "PawnIO_setup.exe"
    if (Test-Path $setup) {
        Write-Host "Installing the PawnIO driver..."
        Start-Process -FilePath $setup -ArgumentList "-install", "-silent" -Wait
    } else {
        Write-Warning "PawnIO_setup.exe is missing from this folder. Motherboard fans won't show up until PawnIO is installed (https://pawnio.eu)."
    }
}

foreach ($app in "NZXT CAM", "L-Connect 3", "LConnect3") {
    if (Get-Process -Name $app -ErrorAction SilentlyContinue) {
        Write-Warning "$app is running. Close it and turn off its autostart (or uninstall it), or it will fight Aircurve over the fans and lights."
    }
}

if (Get-Service -Name $svc -ErrorAction SilentlyContinue) {
    Write-Host "Stopping the existing service..."
    Stop-Service $svc -Force
    Start-Sleep -Seconds 2
}
Get-Process -Name Aircurve -ErrorAction SilentlyContinue | Stop-Process -Force

Write-Host "Copying files to $dest"
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item -Recurse -Force (Join-Path $src "service") $dest
Copy-Item -Recurse -Force (Join-Path $src "desktop") $dest
Copy-Item -Force (Join-Path $src "uninstall.ps1") $dest

$exe = Join-Path $dest "service\Aircurve.Service.exe"
if (-not (Get-Service -Name $svc -ErrorAction SilentlyContinue)) {
    New-Service -Name $svc -BinaryPathName "`"$exe`"" -DisplayName "Aircurve fan control" `
        -Description "Controls fan speeds and lighting, and monitors temperatures. Dashboard: http://127.0.0.1:47600" -StartupType Automatic | Out-Null
}
# If the service ever crashes, Windows restarts it after 5 seconds.
sc.exe failure $svc reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null
Start-Service $svc
Write-Host "Service started."

# Tray app starts with Windows for the current user.
$tray = Join-Path $dest "desktop\Aircurve.exe"
Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "Aircurve" -Value "`"$tray`" --tray"
Start-Process $tray

Write-Host ""
Write-Host "Done. The dashboard is open, and the tray icon lives next to the clock."
Write-Host "Config file: $env:ProgramData\Aircurve\config.json"
