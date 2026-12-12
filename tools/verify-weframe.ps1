# 验证「Wallpaper Engine 跨会话帧通道」：
#   Absentia（session 1，用户）-> \\.\pipe\AbsentiaWeFrame -> SupervisorSvc（SYSTEM）
#   -> Global\AbsentiaWeFrame（4KB 头 + BGRA32 像素）-> Overlay.exe（WinSta0\Winlogon）
#
# 三档，按需要选：
#   -SelfTest      不需要管理员。用 Local\ 命名空间在同一台机器的两个进程里跑通整条链路：
#                  独立 SupervisorSvc + WeFrameFeed 喂合成帧 + Overlay --probe-weframe 读帧出图，
#                  再验证「3 秒没有新帧 -> 退回纯色」。不碰系统状态（只写临时目录）。
#   -Install       需要管理员。备份并替换 C:\Program Files\Absentia\cp 下的
#                  SupervisorSvc.exe / Overlay.exe，然后重启 AbsentiaSupervisor 服务。
#   -CrossSession  需要管理员 + 已装新版服务。喂帧，并用 Supervisor.exe 把探针以 winlogon
#                  token 拉进 WinSta0\Winlogon 桌面（SYSTEM 身份）读帧 —— 这才是
#                  「用户会话写、系统安全桌面读」的真实验证。
#
# 例：
#   .\tools\verify-weframe.ps1 -SelfTest
#   # 管理员：
#   .\tools\verify-weframe.ps1 -Install
#   .\tools\verify-weframe.ps1 -CrossSession -Seconds 8
param(
    [switch]$SelfTest,
    [switch]$Install,
    [switch]$CrossSession,
    [int]$Seconds = 6
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$cpTest = Join-Path $root 'artifacts\cp-test'
$svcExe = Join-Path $cpTest 'SupervisorSvc.exe'
$overlayExe = Join-Path $cpTest 'Overlay.exe'
$supervisorExe = Join-Path $cpTest 'Supervisor.exe'
$feedDir = Join-Path $cpTest 'weframe'
$feedExe = Join-Path $feedDir 'WeFrameFeed.exe'
$installDir = Join-Path $env:ProgramFiles 'Absentia\cp'

function Write-Section([string]$text) {
    Write-Host ''
    Write-Host ('=== ' + $text + ' ===') -ForegroundColor Cyan
}

function Test-Admin {
    return ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-SessionId([int]$processId) {
    return (Get-Process -Id $processId -ErrorAction SilentlyContinue).SessionId
}

function Query-State([string]$pipeName, [string]$command) {
    $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, [System.IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect(1000)
        $w = [System.IO.StreamWriter]::new($pipe)
        $w.AutoFlush = $true
        $r = [System.IO.StreamReader]::new($pipe)
        $w.WriteLine($command)
        return $r.ReadLine()
    }
    finally { $pipe.Dispose() }
}

function Stop-VerifiedProcess([int]$processId, [string]$expectedPath) {
    $proc = Get-CimInstance Win32_Process -Filter "ProcessId=$processId" -ErrorAction SilentlyContinue
    if (-not $proc) { return }
    if ($proc.ExecutablePath -ne $expectedPath) {
        throw "拒绝终止 pid=$processId：实际路径 $($proc.ExecutablePath) 与预期 $expectedPath 不符"
    }
    Stop-Process -Id $processId -Force
}


function Set-BelowNormal([int]$processId) {
    try { (Get-Process -Id $processId -ErrorAction Stop).PriorityClass = 'BelowNormal' } catch { }
}

function Ensure-Feeder {
    if (Test-Path -LiteralPath $feedExe) { return }
    Write-Host 'WeFrameFeed 未编译，先 dotnet build…'
    $buildArgs = @{
        FilePath = 'dotnet'
        ArgumentList = @('build', (Join-Path $root 'cp\cp-test\WeFrameFeed\WeFrameFeed.csproj'), '-c', 'Release', '-m:2', '--nologo', '-v:q', '-o', $feedDir)
        NoNewWindow = $true
        Wait = $true
    }
    Start-Process @buildArgs | Out-Host
    if (-not (Test-Path -LiteralPath $feedExe)) { throw "WeFrameFeed 编译失败：$feedExe" }
}

function New-WeFrameSettings([string]$path, [double]$opacity = 1.0) {
    $json = @"
{
  "lockScreen": {
    "canvasWidth": 3413,
    "canvasHeight": 1440,
    "components": [
      { "kind": "background", "backgroundMode": "wallpaperEngine", "backgroundColor": "#0B0D10", "backgroundOpacity": $opacity, "visible": true, "x": 0, "y": 0, "width": 100, "height": 100 },
      { "kind": "clock", "format": "HH:mm", "x": 240, "y": 600, "width": 700, "height": 110, "fontSize": 64, "fontFamily": "Segoe UI", "color": "#E7E9EC", "visible": true },
      { "kind": "status", "x": 240, "y": 730, "width": 900, "height": 60, "fontSize": 32, "fontFamily": "Microsoft YaHei UI", "visible": true }
    ]
  }
}
"@
    Set-Content -LiteralPath $path -Value $json -Encoding utf8
}

# --------------------------------------------------------------------------
#  -SelfTest：不需要管理员
# --------------------------------------------------------------------------
function Invoke-SelfTest {
    Ensure-Feeder

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $work = Join-Path $env:TEMP "absentia-weframe\$stamp"
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    $settings = Join-Path $work 'settings-weproof.json'
    New-WeFrameSettings -path $settings

    $env:ABSENTIA_WEFRAME_PIPE = 'AbsentiaWeFrameTest'
    $env:ABSENTIA_WEFRAME_MAPPING = 'Local\AbsentiaWeFrameTest'
    $env:ABSENTIA_STATE_PIPE = 'AbsentiaStateTest'
    $env:ABSENTIA_OVERLAY_LOG = Join-Path $work 'overlay-probe.log'
    $env:ABSENTIA_SUPERVISOR_LOG = Join-Path $work 'supervisor-standalone.log'
    $env:ABSENTIA_SETTINGS = $settings

    Write-Host "工作目录：$work"
    $failed = @()

    Write-Section '1) 起独立 SupervisorSvc（当前用户，会建 Local 共享内存 + 帧管道）'
    $svcArgs = @{ FilePath = $svcExe; PassThru = $true; WindowStyle = 'Hidden' }
    $svc = Start-Process @svcArgs
    Set-BelowNormal $svc.Id
    Start-Sleep -Milliseconds 1200
    Write-Host ("SupervisorSvc pid={0} session={1}" -f $svc.Id, (Get-SessionId $svc.Id))
    $empty = Query-State 'AbsentiaStateTest' 'WEFRAME'
    Write-Host ("WEFRAME（还没有帧）：" + $empty)
    if ($empty -notlike 'ok|*') { $failed += 'WEFRAME 初始查询失败' }

    try {
        Write-Section '2) 探针读帧（Overlay.exe --probe-weframe）+ WeFrameFeed 喂帧'
        $probeBmp = Join-Path $work 'probe-frame.bmp'
        $probeArgs = @{
            FilePath = $overlayExe
            ArgumentList = @('--probe-weframe', "$Seconds", $probeBmp, '1600', '675')
            PassThru = $true
            NoNewWindow = $true
        }
        $probe = Start-Process @probeArgs
        Set-BelowNormal $probe.Id
        Start-Sleep -Milliseconds 400

        $feedOut = Join-Path $work 'feed.out.txt'
        $feedErr = Join-Path $work 'feed.err.txt'
        $feedSeconds = [Math]::Max(2, $Seconds - 2)
        $feedArgs = @{
            FilePath = $feedExe
            ArgumentList = @("$feedSeconds", '2560', '1080', '10')
            PassThru = $true
            NoNewWindow = $true
            Wait = $true
            RedirectStandardOutput = $feedOut
            RedirectStandardError = $feedErr
        }
        $feed = Start-Process @feedArgs
        Set-BelowNormal $feed.Id
        Write-Host ("WeFrameFeed exit={0}" -f $feed.ExitCode)
        if ($feed.ExitCode -ne 0) { $failed += "WeFrameFeed 退出码 $($feed.ExitCode)" }

        $probe.WaitForExit(($Seconds + 20) * 1000) | Out-Null
        $probe.Refresh()
        Write-Host ("探针 exit={0}" -f $probe.ExitCode)
        if ($probe.ExitCode -ne 0) { $failed += "探针退出码 $($probe.ExitCode)" }
        if (-not (Test-Path -LiteralPath $probeBmp)) { $failed += '探针没有输出 BMP' }

        $status = Query-State 'AbsentiaStateTest' 'WEFRAME'
        Write-Host ("WEFRAME（喂帧后）：" + $status)
        if ($status -notmatch 'frames=[1-9]') { $failed += '服务侧没有收到帧' }
        if ($status -notmatch 'writer=\d+/1') { $failed += '服务侧 writer 会话不是 1' }

        $log = @()
        if (Test-Path -LiteralPath $env:ABSENTIA_OVERLAY_LOG) {
            $log = Get-Content -LiteralPath $env:ABSENTIA_OVERLAY_LOG
        }
        $frames = $log | Select-String -Pattern 'weframe-probe: 帧#'
        if (-not $frames) { $failed += '探针没有读到任何帧' }
        else {
            Write-Host '探针读到的前两帧：'
            $frames | Select-Object -First 2 | ForEach-Object { Write-Host ('  ' + $_.Line) }
            $firstFrame = $frames[0].Line
            $feederFirst = (Get-Content -LiteralPath $feedOut -TotalCount 3)[2]
            Write-Host ''
            Write-Host '喂帧侧第一帧：'
            Write-Host ('  ' + $feederFirst)
            if ($feederFirst -match 'fnv=([0-9A-F]{8})') {
                $expected = $Matches[1]
                if ($firstFrame -notmatch "fnv=$expected") {
                    $failed += "像素校验不一致：喂帧 fnv=$expected 未出现在探针日志里"
                } else {
                    Write-Host ("像素校验：两端 fnv=$expected 一致") -ForegroundColor Green
                }
            }
        }

        Write-Section '3) 停喂帧后 3 秒应退回纯色'
        $staleBmp = Join-Path $work 'probe-stale.bmp'
        $probe2Args = @{
            FilePath = $overlayExe
            ArgumentList = @('--probe-weframe', "$Seconds", $staleBmp, '1600', '675')
            PassThru = $true
            NoNewWindow = $true
        }
        $probe2 = Start-Process @probe2Args
        Set-BelowNormal $probe2.Id
        $probe2.WaitForExit(($Seconds + 20) * 1000) | Out-Null
        $probe2.Refresh()
        $staleLines = @()
        if (Test-Path -LiteralPath $env:ABSENTIA_OVERLAY_LOG) {
            $staleLines = Get-Content -LiteralPath $env:ABSENTIA_OVERLAY_LOG | Select-String -Pattern '没有新帧，背景退回纯色'
        }
        if (-not $staleLines) { $failed += '没有观察到退回纯色的日志' }
        else { Write-Host ('  ' + $staleLines[-1].Line) }
    }
    finally {
        Write-Section '4) 收尾（按 PID + 路径校验后终止独立服务）'
        if (-not $svc.HasExited) { Stop-VerifiedProcess -processId $svc.Id -expectedPath $svcExe }
    }

    Write-Section '结果'
    if ($failed.Count -eq 0) {
        Write-Host 'SELFTEST PASS' -ForegroundColor Green
        Write-Host "证据目录：$work"
        return 0
    }

    Write-Host 'SELFTEST FAIL' -ForegroundColor Red
    $failed | ForEach-Object { Write-Host ('  - ' + $_) }
    Write-Host "日志目录：$work"
    return 1
}

# --------------------------------------------------------------------------
#  -Install：需要管理员
# --------------------------------------------------------------------------
function Invoke-Install {
    if (-not (Test-Admin)) { throw '-Install 需要管理员权限（会替换 C:\Program Files 下的服务与 overlay）' }
    foreach ($p in @($svcExe, $overlayExe)) {
        if (-not (Test-Path -LiteralPath $p)) { throw "找不到 $p，先编译 cp-test" }
    }

    Write-Section '备份并替换服务二进制'
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    foreach ($name in @('SupervisorSvc.exe', 'Overlay.exe', 'Supervisor.exe')) {
        $src = Join-Path $cpTest $name
        $dst = Join-Path $installDir $name
        if (Test-Path -LiteralPath $dst) {
            Copy-Item -LiteralPath $dst -Destination "$dst.bak-$stamp" -Force
            Write-Host "备份 $dst -> $dst.bak-$stamp"
        }
        if (Test-Path -LiteralPath $src) {
            Copy-Item -LiteralPath $src -Destination $dst -Force
            Write-Host "安装 $name"
        }
    }

    Write-Section '重启 AbsentiaSupervisor'
    & sc.exe stop AbsentiaSupervisor | Out-Null
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 500
        if ((& sc.exe query AbsentiaSupervisor | Select-String 'STOPPED')) { break }
    }
    & sc.exe start AbsentiaSupervisor | Out-Null
    Start-Sleep -Seconds 2
    & sc.exe query AbsentiaSupervisor | Out-Host

    Write-Section '服务侧帧通道状态（WEFRAME）'
    $status = Query-State 'AbsentiaState' 'WEFRAME'
    Write-Host $status
    if ($status -notlike 'ok|*') { throw '服务没有建出共享内存，见 C:\ProgramData\Absentia\supervisor.log' }
    if ($status -notmatch 'owner=\d+/0') { Write-Warning 'owner 会话不是 0（服务应当跑在 session 0）' }
    Write-Host 'INSTALL OK' -ForegroundColor Green
    return 0
}

# --------------------------------------------------------------------------
#  -CrossSession：需要管理员 + 已安装新版服务
# --------------------------------------------------------------------------
function Invoke-CrossSession {
    if (-not (Test-Admin)) { throw '-CrossSession 需要管理员权限（要复制 winlogon token 把探针放进安全桌面）' }
    Ensure-Feeder

    $status = Query-State 'AbsentiaState' 'WEFRAME'
    Write-Host ("服务侧 WEFRAME：" + $status)
    if ($status -notlike 'ok|*') { throw '服务侧没有共享内存：先跑 -Install' }
    $ownerSession = '?'
    if ($status -match 'owner=\d+/(\d+)') { $ownerSession = $Matches[1] }
    Write-Host ("共享内存属主会话 = $ownerSession（服务应当 = 0）")

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $work = Join-Path $env:TEMP "absentia-weframe\cross-$stamp"
    New-Item -ItemType Directory -Force -Path $work | Out-Null

    $logBefore = @()
    if (Test-Path 'C:\ProgramData\Absentia\overlay.log') {
        $logBefore = Get-Content 'C:\ProgramData\Absentia\overlay.log' -Tail 200
    }

    Write-Section '喂帧（当前会话，普通用户身份）'
    $feedOut = Join-Path $work 'feed.out.txt'
    $feedArgs = @{
        FilePath = $feedExe
        ArgumentList = @(($Seconds + 4), '2560', '1080', '10')
        PassThru = $true
        NoNewWindow = $true
        RedirectStandardOutput = $feedOut
        RedirectStandardError = (Join-Path $work 'feed.err.txt')
    }
    $feed = Start-Process @feedArgs
    Set-BelowNormal $feed.Id
    Start-Sleep -Milliseconds 600

    Write-Section '用 winlogon token 把探针拉进 WinSta0\Winlogon（SYSTEM 身份）'
    $probeBmp = Join-Path $installDir 'weframe-probe.bmp'
    $superArgs = @{
        FilePath = $supervisorExe
        ArgumentList = @((Join-Path $installDir 'Overlay.exe'), '--probe-weframe', "$Seconds", $probeBmp, '1600', '675')
        PassThru = $true
        NoNewWindow = $true
    }
    $probe = Start-Process @superArgs
    Set-BelowNormal $probe.Id
    $probe.WaitForExit(($Seconds + 20) * 1000) | Out-Null
    $feed.WaitForExit(30000) | Out-Null

    Write-Section '探针日志（overlay.log 新增部分）'
    $logAfter = Get-Content 'C:\ProgramData\Absentia\overlay.log' -Tail 400
    $newLines = $logAfter | Where-Object { $logBefore -notcontains $_ }
    $newLines | Select-String -Pattern 'weframe' | ForEach-Object { Write-Host ('  ' + $_.Line) }

    $frames = $newLines | Select-String -Pattern 'weframe-probe: 帧#'
    if (-not $frames) {
        Write-Host 'CROSSSESSION FAIL：安全桌面上的探针没有读到帧' -ForegroundColor Red
        return 1
    }

    Write-Host ''
    Write-Host 'CROSSSESSION PASS：安全桌面（winlogon token）读到了用户会话喂的帧' -ForegroundColor Green
    Write-Host ("探针输出图：$probeBmp")
    return 0
}

# --------------------------------------------------------------------------
if (-not ($SelfTest -or $Install -or $CrossSession)) {
    Write-Host '至少指定一个开关：-SelfTest / -Install / -CrossSession' -ForegroundColor Yellow
    exit 2
}

$exitCode = 0
if ($SelfTest) { $exitCode = Invoke-SelfTest }
if ($Install) { $exitCode = Invoke-Install }
if ($CrossSession) { $exitCode = Invoke-CrossSession }
exit $exitCode