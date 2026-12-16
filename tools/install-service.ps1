# 注册 Absentia 状态中枢为 Windows 服务（sc.exe 走 SCM）。
# 安装器的 [Run]/[Code] 阶段在本机反复静默失败，这个脚本是兜底。
$ErrorActionPreference = 'Stop'

$logPath = 'C:\ProgramData\Absentia\install-service.log'
$logDir = Split-Path -Parent $logPath
if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
function Write-Log([string]$msg) {
    try { ('{0}  {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg) | Out-File -FilePath $logPath -Append -Encoding utf8 } catch { }
}

$elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Write-Log "invoked; elevated=$elevated user=$env:USERNAME"
if (-not $elevated) { throw '请以管理员身份运行。' }

$svc = 'AbsentiaSupervisor'
$exe = Join-Path $env:ProgramFiles 'Absentia\cp\SupervisorSvc.exe'
Write-Log "exe=$exe exists=$(Test-Path $exe)"
if (-not (Test-Path $exe)) { throw "找不到 $exe" }

& schtasks /delete /tn $svc /f 2>&1 | Out-Null
& sc.exe stop $svc 2>&1 | Out-Null
& sc.exe delete $svc 2>&1 | Out-Null
Start-Sleep -Seconds 1

Write-Log 'creating service'
$out = & sc.exe create $svc binPath= "$exe" start= auto obj= LocalSystem DisplayName= "Absentia Supervisor" 2>&1
Write-Log ('create: ' + ($out -join ' | '))

Write-Log 'configuring SCM failure actions (restart 5s / 15s / 60s, reset 3600s)'
$out = & sc.exe failure $svc reset= 3600 actions= restart/5000/restart/15000/restart/60000 2>&1
Write-Log ('failure: ' + ($out -join ' | '))
$out = & sc.exe failureflag $svc 1 2>&1
Write-Log ('failureflag: ' + ($out -join ' | '))

Start-Sleep -Seconds 1
$out = & sc.exe start $svc 2>&1
Write-Log ('start: ' + ($out -join ' | '))

Start-Sleep -Seconds 3
$q = & sc.exe query $svc 2>&1
Write-Log ('query: ' + ($q -join ' | '))

$qf = & sc.exe qfailure $svc 2>&1
Write-Log ('qfailure: ' + ($qf -join ' | '))

$proc = Get-Process SupervisorSvc -ErrorAction SilentlyContinue
if ($proc) { Write-Log ('process: pid=' + $proc.Id) } else { Write-Log 'process: none' }

$q | ForEach-Object { Write-Host $_ }
