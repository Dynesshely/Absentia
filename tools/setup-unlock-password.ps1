# 首次配置：把本机账户密码用 TPM 封装，供 Credential Provider 在识别到主人时自动解锁。
# 在目标机器上以管理员权限运行一次；密码只以 TPM 密文落盘，密钥 AbsentiaPwd 不可导出。
param(
    [string]$KeyName = 'AbsentiaPwd',
    [string]$TpmSeal = "$PSScriptRoot\..\artifacts\cp-test\TpmSeal.exe",
    [string]$OutFile = "$env:ProgramData\Absentia\pwd.bin"
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $TpmSeal)) { throw "TpmSeal.exe 不存在：$TpmSeal" }

$dataDir = Split-Path -Parent $OutFile
if (-not (Test-Path $dataDir)) { New-Item -ItemType Directory -Path $dataDir -Force | Out-Null }

Write-Host "将把本机账户密码封装到 TPM（key=$KeyName）。"
$secure = Read-Host '输入本机账户密码' -AsSecureString
$bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
try { $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }

if ([string]::IsNullOrEmpty($plain)) { throw '密码不能为空' }

$temp = Join-Path $env:TEMP ("absentia-pwd-" + [guid]::NewGuid().ToString('N') + '.txt')
try {
    [IO.File]::WriteAllText($temp, $plain, [Text.Encoding]::Unicode)
    Write-Host '调用 TpmSeal（需要管理员）...'
    $proc = Start-Process -FilePath $TpmSeal -ArgumentList @('seal', $KeyName, $temp, $OutFile) -Verb RunAs -Wait -PassThru
    if ($proc.ExitCode -ne 0) { throw "TpmSeal 失败，退出码 $($proc.ExitCode)" }
}
finally {
    Remove-Item $temp -Force -ErrorAction SilentlyContinue
}

if (Test-Path $OutFile) {
    $len = (Get-Item $OutFile).Length
    Write-Host "完成：密文已写入 $OutFile（$len 字节）"
}
else { throw "未生成 $OutFile" }