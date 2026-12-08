#Requires -RunAsAdministrator
# Removes Aircurve. Fans go back to BIOS control when the service stops.
$ErrorActionPreference = "Continue"
$svc = "Aircurve"
if (Get-Service -Name $svc -ErrorAction SilentlyContinue) {
    Stop-Service $svc -Force
    sc.exe delete $svc | Out-Null
}
Get-Process -Name Aircurve -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "Aircurve" -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force (Join-Path $env:ProgramFiles "Aircurve") -ErrorAction SilentlyContinue
Write-Host "Aircurve removed. Your settings are kept in $env:ProgramData\Aircurve (delete that folder to remove them too)."
