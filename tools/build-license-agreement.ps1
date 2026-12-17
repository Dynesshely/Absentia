#requires -Version 7.0
<#
.SYNOPSIS
    生成 licenses/LICENSE-AGREEMENT.txt（Inno Setup 的 LicenseFile，安装时显示在协议页）。
.DESCRIPTION
    文件开头是中英双语接受声明，之后按固定顺序拼入 licenses/ 下的全部许可正文与说明。
    输出为 UTF-8（无 BOM），Inno Setup 6 的 LicenseFile 支持这种 .txt。
    修改 licenses/ 里的任何许可文本后重新运行本脚本。
.EXAMPLE
    pwsh -File tools/build-license-agreement.ps1
#>
[CmdletBinding()]
param(
    [string]$LicensesDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'licenses'),
    [string]$OutputPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$LicensesDir = (Resolve-Path -LiteralPath $LicensesDir).Path
if (-not $OutputPath) { $OutputPath = Join-Path $LicensesDir 'LICENSE-AGREEMENT.txt' }

$header = @'
ABSENTIA — LICENSE AGREEMENT / 许可协议
=======================================

[中文]
本安装包/产品包含 Absentia 自身的软件以及第三方组件。Absentia 自身软件适用其随附的许可条款；各第三方组件分别适用下列相应许可与声明（第三方许可见下方全文与索引）。在安装向导的协议页选择「我接受协议（I accept the agreement）」并继续安装，即表示你已阅读、理解并同意受这些许可条款的约束。如果你不接受，请不要安装本软件。

关于第三方许可的提示：
- libvlc、LibVLCSharp 与 LibVLCSharp.WPF 以 LGPL-2.1-or-later 授权；你可按该许可替换这些库，并为调试你的修改而对它们进行反向工程。许可全文见 LGPL-2.1.txt，源码获取见 SOURCE-OFFER.md。
- Microsoft .NET Runtime / Windows Desktop Runtime / Windows SDK 的组件分别按 MIT、Microsoft .NET Library License、Windows SDK License 授权；全文见 dotnet/ 目录。
- OpenCV / OpenCvSharp 与 SFace 模型按 Apache-2.0 授权；另见 opencv/ 与 models/ 目录。
- 若本协议（或 Absentia 自身的许可）与某第三方许可冲突，就该第三方组件而言以第三方许可为准。
- 完整索引、每项来源与未确认事项见 README.md 与 UNCONFIRMED.md（也包含在下方）。

[English]
This installer/product includes Absentia and third-party components. Absentia's own software is governed by its accompanying license terms; each third-party component is governed by its respective license and notices reproduced below. By selecting "I accept the agreement" on the license page and continuing the installation, you acknowledge that you have read, understood and agree to be bound by these license terms. If you do not accept them, do not install this software.

Notes on third-party licenses:
- libvlc, LibVLCSharp and LibVLCSharp.WPF are licensed under LGPL-2.1-or-later; you may replace those libraries as permitted by that license and reverse engineer them for the purpose of debugging your modifications. See LGPL-2.1.txt for the license text and SOURCE-OFFER.md for the source offer.
- Microsoft .NET Runtime / Windows Desktop Runtime / Windows SDK components are licensed under the MIT License, the .NET Library License, or the Windows SDK License respectively; see the dotnet/ directory.
- OpenCV / OpenCvSharp and the SFace model are licensed under Apache-2.0; see the opencv/ and models/ directories.
- If these terms (or Absentia's own license) conflict with a third-party license, the third-party license governs for that component.
- For the full index, provenance, and unconfirmed items, see README.md and UNCONFIRMED.md (also included below).

======================================================================
以下为许可正文、声明与说明全文 / Full license texts, notices and notes follow
======================================================================
'@

# 固定顺序：先总索引/源码要约/未确认，再许可正文（Absentia、LGPL、MIT/BSD、微软、OpenCV、模型、HIDMaestro、Inno）。
$files = @(
    'README.md',
    'SOURCE-OFFER.md',
    'UNCONFIRMED.md',
    'Apache-2.0.txt',
    'LGPL-2.1.txt',
    'MIT.txt',
    'BSD-2-Clause.txt',
    'BSD-3-Clause.txt',
    'nlohmann-json-LICENSE.txt',
    'ProtectedData-LICENSE.TXT',
    'Inno-Setup-License.txt',
    'dotnet/README.md',
    'dotnet/NET-Library-License.txt',
    'dotnet/Windows-SDK-License.txt',
    'dotnet/license-information-windows.md',
    'dotnet/LICENSE-NETCore.TXT',
    'dotnet/THIRD-PARTY-NOTICES-NETCore.TXT',
    'dotnet/LICENSE-WindowsDesktop.TXT',
    'dotnet/THIRD-PARTY-NOTICES-WPF.TXT',
    'dotnet/THIRD-PARTY-NOTICES-WinForms.TXT',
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

$sb = [System.Text.StringBuilder]::new()
[void]$sb.AppendLine($header.TrimEnd())

foreach ($rel in $files) {
    $path = Join-Path $LicensesDir ($rel -replace '/', [IO.Path]::DirectorySeparatorChar)
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "缺少许可文件：$path" }
    $text = [IO.File]::ReadAllText($path)
    $text = ($text -replace "`r`n", "`n" -replace "`r", "`n").TrimEnd()
    if (-not $text) { throw "许可文件为空：$path" }
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('#' * 78)
    [void]$sb.AppendLine("# FILE: licenses/$rel")
    [void]$sb.AppendLine('#' * 78)
    [void]$sb.AppendLine()
    [void]$sb.AppendLine($text)
}

$content = ($sb.ToString() -replace "`r`n", "`n")
[IO.File]::WriteAllText($OutputPath, $content, [System.Text.UTF8Encoding]::new($false))
Write-Host ("已生成 {0}（{1:N0} 字符，{2} 个来源文件）" -f $OutputPath, $content.Length, $files.Count)