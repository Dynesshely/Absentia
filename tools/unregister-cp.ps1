# 注销 Absentia Credential Provider（必须以管理员运行）
param([string]$InstallDir = (Join-Path $env:ProgramData 'Absentia\cp'))

$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '必须以管理员身份运行'
}

$clsid = '{8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}'
Remove-Item -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\$clsid" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "HKLM:\SOFTWARE\Classes\CLSID\$clsid" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path (Join-Path $InstallDir 'AbsentiaCredentialProvider.dll') -Force -ErrorAction SilentlyContinue

Write-Host '已注销 Credential Provider。' -ForegroundColor Green
