# 修复 Absentia 的常驻状态服务计划任务（安装器创建失败时用）。
# 用法：右键 → 以管理员身份运行。
$ErrorActionPreference = 'Stop'

$logPath = 'C:\ProgramData\Absentia\fix-supervisor-task.log'
$logDir = Split-Path -Parent $logPath
if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
function Write-Log([string]$msg) {
    try { ("{0}  {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg) | Out-File -FilePath $logPath -Append -Encoding utf8 } catch { }
}
Write-Log ("invoked; user=$env:USERNAME elevated=" + ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '请以管理员身份运行（右键 → 以管理员身份运行）。'
}

$task = 'AbsentiaSupervisor'
$exe = Join-Path $env:ProgramFiles 'Absentia\cp\SupervisorSvc.exe'

if (-not (Test-Path $exe)) { throw "找不到 $exe，请先安装 Absentia。" }

& schtasks /delete /tn $task /f 2>&1 | Out-Null

Write-Host "创建计划任务：$task"
& schtasks /create /tn $task /tr ('"' + $exe + '"') /sc onstart /ru SYSTEM /rl HIGHEST /f 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "schtasks create 失败（exit $LASTEXITCODE）" }

Write-Host '立即启动'
& schtasks /run /tn $task 2>&1 | Out-Null
Start-Sleep -Seconds 3

$proc = Get-Process SupervisorSvc -ErrorAction SilentlyContinue
if ($proc) { Write-Host "SupervisorSvc 已运行：pid=$($proc.Id)" }
else { Write-Warning 'SupervisorSvc 未启动，请查看 C:\ProgramData\Absentia\supervisor.log' }

Write-Log ("task exists: " + [bool](Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue))
& schtasks /query /tn $task /fo LIST 2>&1 | Select-Object -First 4