#requires -Version 7.0
<#
.SYNOPSIS
    下载 Absentia 需要的 ONNX 模型到 models/，并用 SHA256 校验。

.DESCRIPTION
    模型是二进制大文件，不进 Git（见 .gitignore）。CI 与本地构建在 publish 之前调用本脚本。
    固定源为 OpenCV Zoo 的 main 分支；SHA256 固定后，上游被替换会直接失败，而不是静默打包错模型。

    如果模型已经存在且校验通过，则跳过下载。可以用 -Force 强制重新下载。

.PARAMETER Destination
    模型目录，默认是仓库根目录下的 models/。

.PARAMETER Force
    即使文件已存在也重新下载。

.EXAMPLE
    pwsh -File tools/fetch-models.ps1
#>
[CmdletBinding()]
param(
    [string]$Destination = (Join-Path (Split-Path -Parent $PSScriptRoot) 'models'),
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$models = @(
    @{
        Name   = 'face_detection_yunet_2023mar.onnx'
        Url    = 'https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx'
        Sha256 = '8F2383E4DD3CFBB4553EA8718107FC0423210DC964F9F4280604804ED2552FA4'
        Bytes  = 232589
    },
    @{
        Name   = 'face_recognition_sface_2021dec.onnx'
        Url    = 'https://github.com/opencv/opencv_zoo/raw/main/models/face_recognition_sface/face_recognition_sface_2021dec.onnx'
        Sha256 = '0BA9FBFA01B5270C96627C4EF784DA859931E02F04419C829E83484087C34E79'
        Bytes  = 38696353
    }
)

$Destination = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Path $Destination -Force | Out-Null

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToUpperInvariant()
}

$results = [System.Collections.Generic.List[object]]::new()

foreach ($model in $models) {
    $target = Join-Path $Destination $model.Name

    if (-not $Force -and (Test-Path -LiteralPath $target)) {
        $actual = Get-Sha256 $target
        if ($actual -eq $model.Sha256) {
            Write-Host "  [已存在] $($model.Name)  $((Get-Item -LiteralPath $target).Length) bytes"
            $results.Add([pscustomobject]@{ Name = $model.Name; Status = 'cached'; Path = $target })
            continue
        }
        Write-Warning "已有文件的 SHA256 不匹配，将重新下载：$($model.Name)"
    }

    $tmp = "$target.download"
    $ok = $false
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            Write-Host "  [下载 $attempt/3] $($model.Name)"
            if (Test-Path -LiteralPath $tmp) {
                Remove-Item -LiteralPath $tmp -Force
            }
            Invoke-WebRequest -Uri $model.Url -OutFile $tmp -MaximumRedirection 5 -TimeoutSec 600
            $actual = Get-Sha256 $tmp
            if ($actual -ne $model.Sha256) {
                throw "SHA256 不匹配：期望 $($model.Sha256)，实际 $actual"
            }
            $size = (Get-Item -LiteralPath $tmp).Length
            if ($size -ne $model.Bytes) {
                throw "大小不匹配：期望 $($model.Bytes)，实际 $size"
            }
            Move-Item -LiteralPath $tmp -Destination $target -Force
            $ok = $true
            break
        }
        catch {
            if (Test-Path -LiteralPath $tmp) {
                Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
            }
            if ($attempt -ge 3) {
                throw "下载 $($model.Name) 失败（已重试 3 次）：$($_.Exception.Message)"
            }
            Write-Warning "第 $attempt 次失败：$($_.Exception.Message)；5 秒后重试。"
            Start-Sleep -Seconds 5
        }
    }

    if (-not $ok) {
        throw "下载 $($model.Name) 失败。"
    }

    $results.Add([pscustomobject]@{ Name = $model.Name; Status = 'downloaded'; Path = $target })
}

$results | Format-Table -AutoSize
