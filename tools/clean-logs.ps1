#requires -Version 7.0
<#
.SYNOPSIS
    手动清理 Absentia 超过保留天数的旧日志（默认只预览；-Apply 才删除）。

.DESCRIPTION
    程序正常启动时会自己按 Settings.Logging.KeepDays 清理日期日志、C++ 日志在启动时轮转；
    这个脚本只用于手工打扫（例如想立刻收紧保留天数、或清理旧的 .log.1 / 调试截图）。

    1) %LOCALAPPDATA%\Absentia\logs\yyyy-MM-dd.log：按文件名日期，早于保留窗口的删除；
       保留窗口含今天（KeepDays=7 → 保留今天和此前 6 天）。不碰非日期命名的文件。
    2) %ProgramData%\Absentia\{overlay,supervisor,cp}.log.N：按 LastWriteTime 超过 KeepDays 天的删除；
       正在写的当前 .log 不动（由程序启动时自己轮转）。
    3) 加 -IncludeShots 才会清理超过 KeepDays 天的 live-N.bmp 调试截图。

.EXAMPLE
    pwsh -NoProfile -File tools/clean-logs.ps1
    pwsh -NoProfile -File tools/clean-logs.ps1 -KeepDays 3 -Apply
    pwsh -NoProfile -File tools/clean-logs.ps1 -KeepDays 7 -IncludeShots -Apply
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 36500)]
    [int]$KeepDays = 7,

    [switch]$Apply,

    [string]$LogDirectory = (Join-Path $env:LOCALAPPDATA 'Absentia\logs'),

    [string]$ProgramDataDirectory = (Join-Path $env:ProgramData 'Absentia'),

    [switch]$IncludeShots
)

Set-StrictMode -Version Latest
$ProgressPreference = 'SilentlyContinue'

$today = [DateTime]::Today
$dateCutoff = $today.AddDays(-($KeepDays - 1))
$fileCutoff = (Get-Date).AddDays(-$KeepDays)
$targets = [System.Collections.Generic.List[object]]::new()

function Add-Target {
    param([string]$Kind, [string]$Path, [string]$Reason)
    $targets.Add([pscustomobject]@{ Kind = $Kind; Path = $Path; Reason = $Reason })
}

# 1) .NET 日期日志：日期取自文件名，不依赖 LastWriteTime（补写旧日期文件时也按日期算）。
if (Test-Path -LiteralPath $LogDirectory -PathType Container) {
    try {
        foreach ($file in Get-ChildItem -LiteralPath $LogDirectory -File -Force -Filter '*.log' -ErrorAction Stop) {
            if ($file.Name -notmatch '^[0-9]{4}-[0-9]{2}-[0-9]{2}\.log$') { continue }
            $day = [DateTime]::MinValue
            $ok = [DateTime]::TryParseExact(
                $file.Name.Substring(0, 10), 'yyyy-MM-dd',
                [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$day)
            if ($ok -and $day.Date -lt $dateCutoff) {
                Add-Target 'date-log' $file.FullName "日期 $($day.ToString('yyyy-MM-dd')) 早于保留窗口 $($dateCutoff.ToString('yyyy-MM-dd'))"
            }
        }
    }
    catch { Write-Warning "读取 $LogDirectory 失败：$($_.Exception.Message)" }
}
else { Write-Host "跳过（目录不存在）：$LogDirectory" }

# 2) 已轮转的旧 C++ 日志 / 可选调试截图：按最后写入时间。
if (Test-Path -LiteralPath $ProgramDataDirectory -PathType Container) {
    try {
        foreach ($file in Get-ChildItem -LiteralPath $ProgramDataDirectory -File -Force -ErrorAction Stop) {
            if ($file.Name -match '^(overlay|supervisor|cp)\.log\.[0-9]+$') {
                if ($file.LastWriteTime -lt $fileCutoff) {
                    Add-Target 'rotated-log' $file.FullName "最后写入 $($file.LastWriteTime.ToString('yyyy-MM-dd HH:mm')) 早于 $($fileCutoff.ToString('yyyy-MM-dd HH:mm'))"
                }
            }
            elseif ($IncludeShots -and $file.Name -match '^live-[0-9]+\.bmp$') {
                if ($file.LastWriteTime -lt $fileCutoff) {
                    Add-Target 'debug-shot' $file.FullName "最后写入 $($file.LastWriteTime.ToString('yyyy-MM-dd HH:mm')) 早于 $($fileCutoff.ToString('yyyy-MM-dd HH:mm'))"
                }
            }
        }
    }
    catch { Write-Warning "读取 $ProgramDataDirectory 失败（普通用户可尝试管理员 PowerShell）：$($_.Exception.Message)" }
}
else { Write-Host "跳过（目录不存在）：$ProgramDataDirectory" }

if ($targets.Count -eq 0) {
    Write-Host "没有超过保留条件（KeepDays=$KeepDays）的候选日志。"
    exit 0
}

$verb = if ($Apply) { '删除' } else { '将删除（预览）' }
foreach ($target in $targets) {
    Write-Host "[$verb][$($target.Kind)] $($target.Path)  -- $($target.Reason)"
}

if (-not $Apply) {
    Write-Host "预览完成：共 $($targets.Count) 个候选。加 -Apply 才会真正删除。"
    exit 0
}

$deleted = 0
$failed = 0
foreach ($target in $targets) {
    try {
        Remove-Item -LiteralPath $target.Path -Force -ErrorAction Stop
        $deleted++
    }
    catch {
        $failed++
        Write-Warning "删除失败（可能被占用或无权限）：$($target.Path) - $($_.Exception.Message)"
    }
}
Write-Host "完成：删除 $deleted 个，失败 $failed 个。"
if ($failed -gt 0) { exit 1 } else { exit 0 }
