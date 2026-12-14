#requires -Version 7.0
<#
.SYNOPSIS
    把发布版本号同步到 Absentia 的 .NET 工程与 Inno Setup 脚本。

.DESCRIPTION
    - src/Absentia.App/Absentia.App.csproj: <Version> / <FileVersion> / <AssemblyVersion>
    - installer/absentia.iss:                #define MyAppVersion

    AssemblyVersion / FileVersion 只接受数字段，因此 1.2.3-rc.1 会写成 1.2.3.0；
    <Version> 与安装器版本保留完整 SemVer。

.PARAMETER Version
    不带 v 前缀的版本号，例如 1.2.3 或 1.2.3-rc.1。也接受 v1.2.3。

.PARAMETER RepoRoot
    仓库根目录，默认是本脚本上一级。CI 与本地构建都使用默认值。

.PARAMETER DryRun
    只打印将要做的修改，不写文件。

.EXAMPLE
    pwsh -File tools/set-version.ps1 -Version 1.2.3
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Version,

    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),

    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Version = $Version.Trim()
if ($Version.StartsWith('v') -or $Version.StartsWith('V')) {
    $Version = $Version.Substring(1)
}

# SemVer：MAJOR.MINOR.PATCH，可选 -pre-release；不允许前导零和 +build 元数据。
$pattern = '^(?<major>0|[1-9]\d*)\.(?<minor>0|[1-9]\d*)\.(?<patch>0|[1-9]\d*)(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$'
$m = [regex]::Match($Version, $pattern)
if (-not $m.Success) {
    throw "版本号 '$Version' 不符合 SemVer（示例：1.2.3 / 1.2.3-rc.1；不接受前导零与 +build）。"
}

$numeric = '{0}.{1}.{2}' -f $m.Groups['major'].Value, $m.Groups['minor'].Value, $m.Groups['patch'].Value
$assemblyVersion = "$numeric.0"

$RepoRoot = [IO.Path]::GetFullPath($RepoRoot)
if (-not (Test-Path -LiteralPath $RepoRoot)) {
    throw "仓库根目录不存在：$RepoRoot"
}

$edits = @(
    @{
        Path         = 'src/Absentia.App/Absentia.App.csproj'
        Replacements = @(
            @{ Label = '<Version>'; Pattern = '<Version>[^<]*</Version>'; Value = "<Version>$Version</Version>" },
            @{ Label = '<FileVersion>'; Pattern = '<FileVersion>[^<]*</FileVersion>'; Value = "<FileVersion>$assemblyVersion</FileVersion>" },
            @{ Label = '<AssemblyVersion>'; Pattern = '<AssemblyVersion>[^<]*</AssemblyVersion>'; Value = "<AssemblyVersion>$assemblyVersion</AssemblyVersion>" }
        )
    },
    @{
        Path         = 'installer/absentia.iss'
        Replacements = @(
            @{ Label = 'MyAppVersion'; Pattern = '(?m)^([ \t]*#define[ \t]+MyAppVersion[ \t]+")[^"]*(")'; Value = ('${1}' + $Version + '${2}') }
        )
    }
)

$changed = [System.Collections.Generic.List[object]]::new()

foreach ($edit in $edits) {
    $path = Join-Path $RepoRoot $edit.Path
    if (-not (Test-Path -LiteralPath $path)) {
        throw "找不到要改版本的文件：$($edit.Path)"
    }

    $bytes = [IO.File]::ReadAllBytes($path)
    $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    $utf8 = [Text.UTF8Encoding]::new($hasBom)

    $text = [IO.File]::ReadAllText($path)
    $original = $text

    foreach ($r in $edit.Replacements) {
        $regex = [regex]::new($r.Pattern)
        $found = $regex.Matches($text)
        if ($found.Count -eq 0) {
            throw "在 $($edit.Path) 中找不到 $($r.Label)，文件结构可能已变化。"
        }
        if ($found.Count -gt 1) {
            throw "在 $($edit.Path) 中找到多个 $($r.Label)，拒绝猜测要改哪一个。"
        }
        $text = $regex.Replace($text, $r.Value, 1)
    }

    if ($text -ne $original) {
        $changed.Add([pscustomobject]@{ Path = $edit.Path; Before = $original; After = $text })
        if (-not $DryRun) {
            [IO.File]::WriteAllText($path, $text, $utf8)
        }
        Write-Host "  [更新] $($edit.Path)"
    }
    else {
        Write-Host "  [不变] $($edit.Path)"
    }
}

if ($DryRun) {
    Write-Host "DryRun：未写入任何文件。"
}

Write-Host ""
Write-Host "版本：$Version"
Write-Host "AssemblyVersion / FileVersion：$assemblyVersion"
Write-Host "修改文件数：$($changed.Count)"

[pscustomobject]@{
    Version         = $Version
    NumericVersion  = $numeric
    AssemblyVersion = $assemblyVersion
    ChangedFiles    = @($changed | ForEach-Object { $_.Path })
}
