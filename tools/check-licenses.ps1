#requires -Version 7.0
<#
.SYNOPSIS
    校验 licenses/ 必备文件、LICENSE-AGREEMENT.txt 的完整性，以及 installer/absentia.iss 的许可配置。
.DESCRIPTION
    轻量只读检查：
      * licenses/ 的必备文件存在且非空；
      * installer/absentia.iss 有 LicenseFile 与 licenses 的 [Files] 行，且 8 个语言条目仍在；
      * LICENSE-AGREEMENT.txt 以双语接受声明开头，并包含 licenses/ 下每个文件的正文开头
        （即生成物不是过期的）；
      * 关键许可正文带有可识别的原文片段。
    退出码 0 = 全部通过；1 = 有失败项。
.EXAMPLE
    pwsh -File tools/check-licenses.ps1
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$licenses = Join-Path $root 'licenses'
$issPath = Join-Path $root 'installer' 'absentia.iss'
$failures = [System.Collections.Generic.List[string]]::new()

$required = @(
    'README.md',
    'SOURCE-OFFER.md',
    'UNCONFIRMED.md',
    'LICENSE-AGREEMENT.txt',
    'Apache-2.0.txt',
    'LGPL-2.1.txt',
    'MIT.txt',
    'BSD-2-Clause.txt',
    'BSD-3-Clause.txt',
    'nlohmann-json-LICENSE.txt',
    'ProtectedData-LICENSE.TXT',
    'Inno-Setup-License.txt',
    'dotnet/README.md',
    'dotnet/LICENSE-NETCore.TXT',
    'dotnet/THIRD-PARTY-NOTICES-NETCore.TXT',
    'dotnet/LICENSE-WindowsDesktop.TXT',
    'dotnet/THIRD-PARTY-NOTICES-WPF.TXT',
    'dotnet/THIRD-PARTY-NOTICES-WinForms.TXT',
    'dotnet/NET-Library-License.txt',
    'dotnet/Windows-SDK-License.txt',
    'dotnet/license-information-windows.md',
    'opencv/README.md',
    'opencv/OpenCvSharp-LICENSE.txt',
    'opencv/OpenCV-LICENSE.txt',
    'opencv/OpenCV-contrib-LICENSE.txt',
    'opencv/FFmpeg-license.txt',
    'opencv/3rdparty/README.txt',
    'opencv/3rdparty/libjpeg-turbo-LICENSE.md',
    'opencv/3rdparty/libpng-LICENSE.txt',
    'opencv/3rdparty/zlib-README.txt',
    'opencv/3rdparty/libtiff-LICENSE.md',
    'opencv/3rdparty/libwebp-COPYING.txt',
    'opencv/3rdparty/protobuf-LICENSE.txt',
    'models/README.md',
    'models/YuNet-LICENSE.txt',
    'models/SFace-LICENSE.txt',
    'hidmaestro/LICENSE',
    'hidmaestro/THIRD-PARTY-NOTICES.txt'
)

foreach ($rel in $required) {
    $path = Join-Path $licenses ($rel -replace '/', [IO.Path]::DirectorySeparatorChar)
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { $failures.Add("缺少文件：licenses/$rel"); continue }
    if ((Get-Item -LiteralPath $path).Length -eq 0) { $failures.Add("文件为空：licenses/$rel") }
}

# ---- installer/absentia.iss ----
if (-not (Test-Path -LiteralPath $issPath -PathType Leaf)) {
    $failures.Add('缺少 installer/absentia.iss')
} else {
    $iss = Get-Content -Raw -LiteralPath $issPath
    if ($iss -notmatch '(?m)^\s*LicenseFile\s*=\s*\.\.\\licenses\\LICENSE-AGREEMENT\.txt\s*$') {
        $failures.Add('installer/absentia.iss 缺少 [Setup] LicenseFile=..\licenses\LICENSE-AGREEMENT.txt')
    }
    if ($iss -notmatch '(?m)^\s*Source:\s*"\.\.\\licenses\\\*";\s*DestDir:\s*"\{app\}\\licenses";[^\r\n]*recursesubdirs[^\r\n]*createallsubdirs') {
        $failures.Add('installer/absentia.iss 缺少 licenses 的 [Files] 行（Source: "..\licenses\*"; DestDir: "{app}\licenses"; Flags: ... recursesubdirs ... createallsubdirs）')
    }
    $langCount = ([regex]::Matches($iss, '(?m)^\s*Name:\s*"[^"]+";\s*MessagesFile:')).Count
    if ($langCount -ne 8) { $failures.Add("installer/absentia.iss 的 [Languages] 条目数为 $langCount（预期 8，勿破坏多语言）") }
}

# ---- LICENSE-AGREEMENT.txt ----
$agreementPath = Join-Path $licenses 'LICENSE-AGREEMENT.txt'
if (Test-Path -LiteralPath $agreementPath -PathType Leaf) {
    $agreement = [IO.File]::ReadAllText($agreementPath)
    foreach ($needle in @('我接受协议', 'I accept the agreement', 'LGPL-2.1-or-later', 'Microsoft .NET Library License', 'Windows SDK License', 'Apache-2.0')) {
        if (-not $agreement.Contains($needle)) { $failures.Add("LICENSE-AGREEMENT.txt 缺少开头声明/关键标记：$needle") }
    }
    $normAgreement = ($agreement -replace '\s+', ' ')
    $licenseFiles = @(Get-ChildItem -LiteralPath $licenses -Recurse -Force -File | Where-Object { $_.FullName -ne $agreementPath })
    foreach ($f in $licenseFiles) {
        $text = [IO.File]::ReadAllText($f.FullName)
        $norm = ($text -replace '\s+', ' ').Trim()
        if ($norm.Length -eq 0) { continue }
        $probe = $norm.Substring(0, [Math]::Min(160, $norm.Length))
        if (-not $normAgreement.Contains($probe)) {
            $rel = [IO.Path]::GetRelativePath($licenses, $f.FullName)
            $failures.Add("LICENSE-AGREEMENT.txt 未包含 licenses/$rel 的正文开头（请运行 tools/build-license-agreement.ps1 重新生成）")
        }
    }
}

# ---- 关键正文快检 ----
$markers = @(
    @('Apache-2.0.txt', @('Apache License', 'Version 2.0, January 2004')),
    @('LGPL-2.1.txt', @('GNU LESSER GENERAL PUBLIC LICENSE', 'Version 2.1, February 1999')),
    @('MIT.txt', @('Permission is hereby granted, free of charge')),
    @('BSD-2-Clause.txt', @('Redistributions of source code must retain the above copyright notice')),
    @('BSD-3-Clause.txt', @('promote products derived from')),
    @('dotnet/NET-Library-License.txt', @('MICROSOFT .NET', 'Distribution Requirements')),
    @('dotnet/Windows-SDK-License.txt', @('MICROSOFT WINDOWS SOFTWARE DEVELOPMENT KIT')),
    @('dotnet/LICENSE-NETCore.TXT', @('.NET Foundation and Contributors')),
    @('models/YuNet-LICENSE.txt', @('Copyright (c) 2020 Shiqi Yu')),
    @('models/SFace-LICENSE.txt', @('Apache License')),
    @('hidmaestro/THIRD-PARTY-NOTICES.txt', @('usbip-win2', 'DsHidMini')),
    @('opencv/OpenCvSharp-LICENSE.txt', @('Apache License')),
    @('SOURCE-OFFER.md', @('dynesshely@gmail.com', '3082c09ca955131c705fc4767fde03e9c4a14999'))
)
foreach ($m in $markers) {
    $path = Join-Path $licenses ($m[0] -replace '/', [IO.Path]::DirectorySeparatorChar)
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
    $text = Get-Content -Raw -LiteralPath $path
    foreach ($needle in $m[1]) {
        if (-not $text.Contains($needle)) { $failures.Add("$($m[0]) 缺少预期原文片段：$needle") }
    }
}

if ($failures.Count -gt 0) {
    Write-Host "许可校验失败（$($failures.Count) 项）：" -ForegroundColor Red
    foreach ($f in $failures) { Write-Host "  - $f" -ForegroundColor Red }
    exit 1
}

$agreementSize = (Get-Item -LiteralPath $agreementPath).Length
$fileCount = @(Get-ChildItem -LiteralPath $licenses -Recurse -Force -File).Count
Write-Host "OK：licenses/ 共 $fileCount 个文件；LICENSE-AGREEMENT.txt $agreementSize 字节；iss LicenseFile 与 licenses [Files] 行存在；8 个语言条目完好。"