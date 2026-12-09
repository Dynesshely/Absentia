# 分析 Absentia 日志：锁定次数、每次缺席时长、疑似误锁
# 用法：pwsh -File tools/analyze-log.ps1 [-Days 1]
param([int]$Days = 1)

$ErrorActionPreference = 'Stop'
$logDir = Join-Path $env:LOCALAPPDATA 'Absentia\logs'
$cutoff = (Get-Date).AddDays(-$Days)

$lines = Get-ChildItem $logDir -Filter '*.log' |
    Where-Object { $_.LastWriteTime -ge $cutoff } |
    Sort-Object Name |
    ForEach-Object { Get-Content $_.FullName }

$enter = @()
$leave = @()

foreach ($line in $lines) {
    if ($line -match '^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\.\d+ \[INFO\] 状态 .* -> Absent') {
        $enter += [datetime]::ParseExact($Matches[1], 'yyyy-MM-dd HH:mm:ss', $null)
    }
    elseif ($line -match '^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\.\d+ \[INFO\] 状态 Absent -> Present') {
        $leave += [datetime]::ParseExact($Matches[1], 'yyyy-MM-dd HH:mm:ss', $null)
    }
}

Write-Host "锁定次数: $($enter.Count)"

$durations = @()
for ($i = 0; $i -lt $enter.Count; $i++) {
    $start = $enter[$i]
    $end = $leave | Where-Object { $_ -gt $start } | Select-Object -First 1
    if (-not $end) {
        $durations += [pscustomobject]@{ 进入 = $start; 恢复 = '(未恢复)'; 秒 = $null }
        continue
    }
    $durations += [pscustomobject]@{
        进入 = $start
        恢复 = $end
        秒   = [int]($end - $start).TotalSeconds
    }
}

if ($durations.Count -gt 0) {
    $durations | Format-Table -AutoSize
    $known = $durations | Where-Object { $_.秒 -ne $null }
    if ($known.Count -gt 0) {
        $min = ($known.秒 | Measure-Object -Minimum).Minimum
        $max = ($known.秒 | Measure-Object -Maximum).Maximum
        $median = ($known.秒 | Sort-Object | Select-Object -Index ([int]($known.Count/2)))
        Write-Host ("缺席时长：最短 {0}s / 中位 {1}s / 最长 {2}s" -f $min, $median, $max)
        $suspect = $known | Where-Object { $_.秒 -le 5 }
        Write-Host "疑似误锁（5 秒内就恢复）: $($suspect.Count) 次"
    }
}
