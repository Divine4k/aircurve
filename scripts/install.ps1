#Requires -RunAsAdministrator
# Installs Aircurve from this unzipped folder: the fan-control service plus the tray app.
$ErrorActionPreference = "Stop"
$src = $PSScriptRoot
$dest = Join-Path $env:ProgramFiles "Aircurve"
$svc = "Aircurve"

$pawn = (Get-Service -Name PawnIO -ErrorAction SilentlyContinue) -or (Test-Path (Join-Path $env:ProgramFiles "PawnIO"))
if (-not $pawn) {
    Write-Warning "The PawnIO driver doesn't seem to be installed. Without it Aircurve can't reach the motherboard fan chip."
    Write-Warning "Install it from https://pawnio.eu, then restart the Aircurve service (or run this script again)."
}

foreach ($app in "NZXT CAM", "L-Connect 3", "LConnect3") {
    if (Get-Process -Name $app -ErrorAction SilentlyContinue) {
        Write-Warning "$app is running. Close it and turn off its autostart, or it will fight Aircurve over the fans."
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
        -Description "Controls fan speeds and RGB lighting. Dashboard: http://127.0.0.1:47600" -StartupType Automatic | Out-Null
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
