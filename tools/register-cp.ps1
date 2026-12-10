# 注册 Absentia Credential Provider（必须以管理员运行）
# 用法：右键"以管理员身份运行" PowerShell，执行
#   Set-Location <repo-root>
#   pwsh -File tools\register-cp.ps1
param(
    [string]$DllPath = (Join-Path $PSScriptRoot '..\artifacts\cp\AbsentiaCredentialProvider.dll'),
    [string]$InstallDir = (Join-Path $env:ProgramData 'Absentia\cp')
)

$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '必须以管理员身份运行（注册 Winlogon 组件需要写 HKLM）'
}

$clsid = '{8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}'
$dll = (Resolve-Path $DllPath).Path
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
$target = Join-Path $InstallDir 'AbsentiaCredentialProvider.dll'
Copy-Item -Force $dll $target

# 备份现有状态（如果没有就记录为空）
$cpKey = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\$clsid"
$clsKey = "HKLM:\SOFTWARE\Classes\CLSID\$clsid"
$backupDir = Join-Path $PSScriptRoot '..\artifacts\cp-backup'
New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
if (Test-Path $cpKey) {
    reg export "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\$clsid" (Join-Path $backupDir 'cp.reg') /y | Out-Null
}
if (Test-Path $clsKey) {
    reg export "HKLM\SOFTWARE\Classes\CLSID\$clsid" (Join-Path $backupDir 'clsid.reg') /y | Out-Null
}

New-Item -Path $cpKey -Force | Out-Null
Set-ItemProperty -Path $cpKey -Name '(Default)' -Value 'Absentia Credential Provider' -Force

New-Item -Path $clsKey -Force | Out-Null
New-Item -Path "$clsKey\InprocServer32" -Force | Out-Null
Set-ItemProperty -Path "$clsKey\InprocServer32" -Name '(Default)' -Value $target -Force
Set-ItemProperty -Path "$clsKey\InprocServer32" -Name 'ThreadingModel' -Value 'Apartment' -Force

Write-Host ''
Write-Host '已注册：' -ForegroundColor Green
Write-Host "  DLL : $target"
Write-Host "  CLSID: $clsid"
Write-Host ''
Write-Host '验证方式：按 Win+L 锁屏，锁屏界面应多出一个 Absentia 磁贴。' -ForegroundColor Yellow
Write-Host '如果锁屏异常，进安全模式执行 tools\unregister-cp.ps1，或手动删除：' -ForegroundColor Yellow
Write-Host "  HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\$clsid"
Write-Host "  HKLM\SOFTWARE\Classes\CLSID\$clsid"
