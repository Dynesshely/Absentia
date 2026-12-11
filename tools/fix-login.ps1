# 紧急恢复：注销 Absentia Credential Provider，让系统锁屏恢复密码/PIN 登录。
# 用法：右键「使用 PowerShell 运行」或 管理员 PowerShell 里执行本脚本。
$ErrorActionPreference = 'Stop'

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '请以管理员身份运行（右键 → 以管理员身份运行）。'
}

$clsid = '{8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}'
$provKey = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\$clsid"
$clsKey  = "HKLM:\SOFTWARE\Classes\CLSID\$clsid"

Remove-Item -Path $provKey -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path $clsKey  -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "已注销 Credential Provider：$(-not (Test-Path $provKey))"

Get-Process LogonUI -ErrorAction SilentlyContinue | ForEach-Object {
    Write-Host "重启 LogonUI pid=$($_.Id)"
    Stop-Process -Id $_.Id -Force
}

Write-Host '完成。下次锁屏应恢复系统密码 / PIN 登录。'
