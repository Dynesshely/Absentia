# 构建并以开发档案启动 Absentia（不碰正式配置）
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
(Get-Process -Id $PID).PriorityClass = 'BelowNormal'

dotnet build "$root\Absentia.sln" -c Debug -m:2
if ($LASTEXITCODE -ne 0) { throw "build failed" }

$exe = Join-Path $root 'src\Absentia.App\bin\Debug\net10.0-windows10.0.26100.0\Absentia.exe'
Write-Host "启动 $exe"
& $exe
