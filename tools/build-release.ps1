#requires -Version 7.0
<#
.SYNOPSIS
    本地跑一遍与 .github/workflows/release.yml 等价的 Release 构建与打包。

.DESCRIPTION
    这是 CI 的本地替身，不推送任何东西：
      1. 同步版本号（tools/set-version.ps1）
      2. 还原 NuGet
      3. 构建 C# 解决方案
      4. 用 MSBuild + v143 构建 C++ Credential Provider / cp-test 组件
      5. dotnet publish 主程序（目录模式，libvlc 原生库不嵌入单文件）
      6. NativeAOT publish HidPoke，并放回 artifacts/cp-test/
      7. 下载/校验 ONNX 模型（除非 -SkipModels）
      8. 校验 artifacts 目录，调用 Inno Setup 生成安装包

    本脚本默认把自身优先级降到 BelowNormal，并给所有 MSBuild 传 -m:2，避免占满本机。

.PARAMETER Version
    版本号，例如 0.6.0 或 1.2.3-rc.1；也可以写成 v0.6.0。

.PARAMETER SkipModels
    跳过模型下载/校验。注意：如果 models/ 里已经有 onnx，App.csproj 的通配符仍会把它们打进发布目录。
    要彻底不带模型，请使用干净的 checkout，或先删除 models/*.onnx。
    安装器使用递归通配符，缺 models/ 不会报错；程序启动后会提示“模型文件缺失”。

.PARAMETER SkipInstaller
    只构建、不调用 ISCC（用于快速验证编译链）。

.PARAMETER SkipClean
    保留 artifacts/publish-final4、artifacts/cp、artifacts/cp-test 的旧内容。

.EXAMPLE
    pwsh -File tools/build-release.ps1 -Version 0.6.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Version,

    [switch]$SkipModels,
    [switch]$SkipInstaller,
    [switch]$SkipClean
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$RepoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$ArtifactsRoot = Join-Path $RepoRoot 'artifacts'
$LogPath = Join-Path $ArtifactsRoot 'build-release.log'

New-Item -ItemType Directory -Path $ArtifactsRoot -Force | Out-Null

# 本机是用户日常使用的机器：整棵树都降到 BelowNormal，子进程会继承。
if (-not $env:CI) {
    try {
        (Get-Process -Id $PID).PriorityClass = [System.Diagnostics.ProcessPriorityClass]::BelowNormal
    }
    catch {
        Write-Warning "无法设置进程优先级：$($_.Exception.Message)"
    }
}

$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Invoke-Native {
    param(
        [Parameter(Mandatory = $true)][string]$Label,
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )

    Write-Host ""
    Write-Host "==> $Label" -ForegroundColor Cyan
    Write-Host "    $FilePath $($Arguments -join ' ')" -ForegroundColor DarkGray

    & $FilePath @Arguments
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        throw "$Label 失败（exit $code）"
    }
}

function Reset-ArtifactDir {
    param([Parameter(Mandatory = $true)][string]$RelativePath)

    $full = [IO.Path]::GetFullPath((Join-Path $RepoRoot $RelativePath))
    $root = [IO.Path]::GetFullPath($ArtifactsRoot)
    $prefix = $root.TrimEnd([char[]]@('\', '/')) + [IO.Path]::DirectorySeparatorChar

    if (-not $full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "拒绝清理 artifacts 之外的目录：$full"
    }

    if (Test-Path -LiteralPath $full) {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
    New-Item -ItemType Directory -Path $full -Force | Out-Null
}

function Get-ProgramFilesX86 {
    return [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
}

function Get-VsInstallPath {
    $vswhere = Join-Path (Get-ProgramFilesX86) 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere)) {
        throw "找不到 vswhere：$vswhere"
    }

    $path = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($path)) {
        throw "vswhere 没有找到带 v143 C++ 工具的 Visual Studio。"
    }
    return $path.Trim()
}

function Import-VsDevEnvironment {
    param([Parameter(Mandatory = $true)][string]$VsPath)

    $devCmd = Join-Path $VsPath 'Common7\Tools\VsDevCmd.bat'
    if (-not (Test-Path -LiteralPath $devCmd)) {
        throw "找不到 VsDevCmd.bat：$devCmd"
    }

    Write-Host "==> 导入 VS 开发者环境（CL.exe / Windows SDK）"
    $cmdLine = '"' + $devCmd + '" -arch=x64 -host_arch=x64 -no_logo >nul 2>&1 && set'
    $lines = & cmd.exe /d /c $cmdLine
    if ($LASTEXITCODE -ne 0) {
        throw "VsDevCmd.bat 执行失败（exit $LASTEXITCODE）"
    }

    foreach ($line in $lines) {
        $idx = $line.IndexOf('=')
        if ($idx -lt 1) { continue }
        $name = $line.Substring(0, $idx)
        $value = $line.Substring($idx + 1)
        [Environment]::SetEnvironmentVariable($name, $value, 'Process')
    }

    if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        throw "导入 VsDevCmd 后仍然找不到 CL.exe。"
    }
}

function Get-WindowsSdkVersion {
    $sdkRoot = Join-Path (Get-ProgramFilesX86) 'Windows Kits\10\Include'
    if (-not (Test-Path -LiteralPath $sdkRoot)) {
        throw "找不到 Windows SDK Include 目录：$sdkRoot"
    }

    $sdk = Get-ChildItem -LiteralPath $sdkRoot -Directory |
        Where-Object { $_.Name -match '^10\.0\.\d+\.\d+$' } |
        Sort-Object { [version]$_.Name } -Descending |
        Select-Object -First 1

    if (-not $sdk) {
        throw "没有找到可用的 Windows 10/11 SDK。"
    }
    return $sdk.Name
}

function Clear-DuplicateProxyVariables {
    # 本机踩过的坑：Windows 环境块里同时存在 HTTP_PROXY 与 http_proxy 时，
    # MSBuild 的 CL 任务会抛 MSB6001（字典重复键）。只清本进程，不改系统/用户环境变量。
    $raw = & cmd.exe /d /c set
    $entries = @($raw | Where-Object { $_ -match '^(?i)(http_proxy|https_proxy|all_proxy|no_proxy)=' })
    if ($entries.Count -eq 0) {
        Write-Host "==> 未发现代理变量"
        return
    }

    $names = $entries | ForEach-Object { ($_ -split '=', 2)[0] }
    $dupes = $names | Group-Object { $_.ToUpperInvariant() } | Where-Object Count -gt 1

    Write-Host "==> 代理变量：$($names -join ', ')"
    if (-not $dupes) {
        Write-Host "    没有大小写重名，保留原样"
        return
    }

    Write-Warning "检测到大小写重名的代理变量（MSB6001 诱因），仅对本次构建进程清除。"
    foreach ($name in $names) {
        Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
    }
}

function Find-Iscc {
    $candidates = @()
    $pf86 = Get-ProgramFilesX86
    if ($pf86) {
        $candidates += Join-Path $pf86 'Inno Setup 6\ISCC.exe'
    }
    if ($env:ProgramFiles) {
        $candidates += Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'
    }
    if ($env:LOCALAPPDATA) {
        $candidates += Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
    }

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }

    $cmd = Get-Command iscc.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    throw "找不到 ISCC.exe。请先安装 Inno Setup 6：choco install innosetup -y"
}

$exitCode = 0
Start-Transcript -Path $LogPath -Force | Out-Null

try {
    Write-Host "Absentia 本地 Release 构建"
    Write-Host "仓库：$RepoRoot"
    Write-Host "版本：$Version"
    Write-Host "日志：$LogPath"

    Invoke-Native -Label '同步版本号' -FilePath 'pwsh' -Arguments @(
        '-NoProfile', '-File', (Join-Path $PSScriptRoot 'set-version.ps1'), '-Version', $Version, '-RepoRoot', $RepoRoot
    )

    $dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
    Write-Host ""
    Write-Host "==> dotnet --version"
    & $dotnet --version

    if (-not $SkipClean) {
        Write-Host ""
        Write-Host "==> 清理旧的发布产物"
        Reset-ArtifactDir 'artifacts/publish-final4'
        Reset-ArtifactDir 'artifacts/cp'
        Reset-ArtifactDir 'artifacts/cp-test'
    }
    else {
        New-Item -ItemType Directory -Path (Join-Path $ArtifactsRoot 'publish-final4') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $ArtifactsRoot 'cp') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $ArtifactsRoot 'cp-test') -Force | Out-Null
    }
    $msbuildLogDir = Join-Path $ArtifactsRoot 'msbuild-logs'
    New-Item -ItemType Directory -Path $msbuildLogDir -Force | Out-Null

    # 先还原：本机还原可能需要代理，所以代理清理放在还原之后。
    Invoke-Native -Label '还原 NuGet（解决方案）' -FilePath $dotnet -Arguments @(
        'restore', 'Absentia.slnx', '--disable-parallel'
    )
    Invoke-Native -Label '还原主程序 win-x64 运行时包' -FilePath $dotnet -Arguments @(
        'restore', 'src/Absentia.App/Absentia.App.csproj', '-r', 'win-x64', '--disable-parallel'
    )
    Invoke-Native -Label '还原 HidPoke win-x64 / NativeAOT 包' -FilePath $dotnet -Arguments @(
        'restore', 'cp/cp-test/HidPoke/HidPoke.csproj', '-r', 'win-x64', '--disable-parallel'
    )

    $vsPath = Get-VsInstallPath
    Import-VsDevEnvironment -VsPath $vsPath
    $msbuild = Join-Path $vsPath 'MSBuild\Current\Bin\MSBuild.exe'
    if (-not (Test-Path -LiteralPath $msbuild)) {
        throw "找不到 MSBuild.exe：$msbuild"
    }
    $winsdk = Get-WindowsSdkVersion
    Write-Host "==> Visual Studio：$vsPath"
    Write-Host "==> MSBuild：$msbuild"
    Write-Host "==> Windows SDK：$winsdk"

    Clear-DuplicateProxyVariables

    # C#：解决方案里的 Core / Interop / Tests 一起构建；-m:2 限制并行。
    Invoke-Native -Label '构建 C# 解决方案' -FilePath $dotnet -Arguments @(
        'build', 'Absentia.slnx', '-c', 'Release', '--no-restore', '-m:2',
        "-p:Version=$Version", "-bl:$(Join-Path $ArtifactsRoot 'csharp-build.binlog')"
    )

    # C++：v143 + 动态选择本机已安装的最高 Windows SDK。
    $cppProjects = @(
        'cp/AbsentiaCredentialProvider/AbsentiaCredentialProvider.vcxproj',
        'cp/cp-test/Overlay.vcxproj',
        'cp/cp-test/Supervisor.vcxproj',
        'cp/cp-test/SupervisorSvc.vcxproj',
        'cp/cp-test/TpmSeal.vcxproj'
    )
    foreach ($project in $cppProjects) {
        if (-not (Test-Path -LiteralPath (Join-Path $RepoRoot $project))) {
            throw "缺少 C++ 工程：$project"
        }
        $log = Join-Path $msbuildLogDir ("{0}.log" -f (Split-Path $project -Leaf))
        Invoke-Native -Label "构建 C++：$(Split-Path $project -Leaf)" -FilePath $msbuild -Arguments @(
            (Join-Path $RepoRoot $project), '/nologo', '/m:2', '/v:minimal',
            '/p:Configuration=Release', '/p:Platform=x64',
            "/p:WindowsTargetPlatformVersion=$winsdk",
            '/p:PreferredToolArchitecture=x64',
            "/flp:LogFile=$log;Verbosity=normal"
        )
    }

    # 模型要在 publish 之前到位，csproj 的 ..\..\models\*.onnx 通配符才会把模型复制进发布目录。
    if (-not $SkipModels) {
        Invoke-Native -Label '下载 / 校验 ONNX 模型' -FilePath 'pwsh' -Arguments @(
            '-NoProfile', '-File', (Join-Path $PSScriptRoot 'fetch-models.ps1')
        )
    }
    else {
        Write-Warning "SkipModels：已跳过模型下载；若 models/ 中已有 onnx，仍会被打包。"
    }

    # 主程序：目录发布（PublishSingleFile=false）。libvlc 原生库必须保持独立文件。
    Invoke-Native -Label '发布主程序到 artifacts/publish-final4' -FilePath $dotnet -Arguments @(
        'publish', 'src/Absentia.App/Absentia.App.csproj',
        '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:PublishSingleFile=false', "-p:Version=$Version",
        '--no-restore', '-m:2', '-o', (Join-Path $ArtifactsRoot 'publish-final4'),
        "-bl:$(Join-Path $ArtifactsRoot 'publish.binlog')"
    )

    # HidPoke：NativeAOT 单文件。发布后把 native/HidPoke.exe 覆盖到 artifacts/cp-test/。
    Invoke-Native -Label '发布 HidPoke（NativeAOT）' -FilePath $dotnet -Arguments @(
        'publish', 'cp/cp-test/HidPoke/HidPoke.csproj',
        '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:PublishAot=true', '-p:SkipArtifactsCopy=true', "-p:Version=$Version",
        '--no-restore', '-m:2',
        "-bl:$(Join-Path $ArtifactsRoot 'hidpoke-publish.binlog')"
    )

    # HidPoke.csproj 自带的 CopyToArtifacts 目标在 publish 阶段会去找 TargetDir\HidPoke.exe，
    # 但 NativeAOT publish 不生成这个 apphost，会报 MSB3030。因此发布时 SkipArtifactsCopy=true，
    # 由这里显式从 publish 输出取 native 单文件，并补齐安装器需要的 4 个伴随文件。
    $native = Get-ChildItem -LiteralPath (Join-Path $ArtifactsRoot 'cp-test/hidpoke') -Recurse -File -Filter 'HidPoke.exe' -ErrorAction SilentlyContinue |
        Where-Object { $_.Length -gt 5MB } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    if (-not $native) {
        throw "没有找到 NativeAOT 的 HidPoke.exe（预期在 artifacts/cp-test/hidpoke 下）。"
    }
    Copy-Item -LiteralPath $native.FullName -Destination (Join-Path $ArtifactsRoot 'cp-test/HidPoke.exe') -Force
    Write-Host "==> NativeAOT HidPoke：$($native.FullName) ($($native.Length) bytes)"

    # 不要只按时间挑 runtimeconfig：publish/ 下也可能有一份，但那里没有 HidPoke.dll。
    # 选一个同时具备四个伴随文件的目录。
    $companionDir = Get-ChildItem -LiteralPath (Join-Path $ArtifactsRoot 'cp-test/hidpoke') -Recurse -File -Filter 'HidPoke.runtimeconfig.json' -ErrorAction SilentlyContinue |
        Where-Object {
            $dir = $_.DirectoryName
            (Test-Path -LiteralPath (Join-Path $dir 'HidPoke.dll')) -and
            (Test-Path -LiteralPath (Join-Path $dir 'HidPoke.deps.json')) -and
            (Test-Path -LiteralPath (Join-Path $dir 'HIDMaestro.Core.dll'))
        } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    if (-not $companionDir) {
        throw "没有找到包含 HidPoke.dll / deps.json / runtimeconfig.json / HIDMaestro.Core.dll 的构建输出目录。"
    }
    $buildDir = $companionDir.DirectoryName
    foreach ($name in @('HidPoke.dll', 'HidPoke.deps.json', 'HidPoke.runtimeconfig.json', 'HIDMaestro.Core.dll')) {
        $src = Join-Path $buildDir $name
        if (-not (Test-Path -LiteralPath $src)) {
            throw "HidPoke 构建输出缺少 $name：$src"
        }
        Copy-Item -LiteralPath $src -Destination (Join-Path $ArtifactsRoot "cp-test/$name") -Force
    }

    # 打包前硬校验：缺任何一个，Inno 的 [Files] 都会失败，提前给出明确位置。
    $required = @(
        'artifacts/publish-final4/Absentia.exe',
        'artifacts/publish-final4/libvlc/win-x64/libvlc.dll',
        'artifacts/cp/AbsentiaCredentialProvider.dll',
        'artifacts/cp-test/Overlay.exe',
        'artifacts/cp-test/Supervisor.exe',
        'artifacts/cp-test/SupervisorSvc.exe',
        'artifacts/cp-test/TpmSeal.exe',
        'artifacts/cp-test/HidPoke.exe',
        'artifacts/cp-test/HidPoke.dll',
        'artifacts/cp-test/HidPoke.deps.json',
        'artifacts/cp-test/HidPoke.runtimeconfig.json',
        'artifacts/cp-test/HIDMaestro.Core.dll'
    )
    $missing = @()
    foreach ($rel in $required) {
        $full = Join-Path $RepoRoot $rel
        if (-not (Test-Path -LiteralPath $full)) { $missing += $rel }
    }
    if ($missing.Count -gt 0) {
        throw "打包前缺少文件：$($missing -join ', ')"
    }

    $hidSize = (Get-Item -LiteralPath (Join-Path $ArtifactsRoot 'cp-test/HidPoke.exe')).Length
    if ($hidSize -lt 5MB) {
        throw "artifacts/cp-test/HidPoke.exe 只有 $hidSize bytes，不是 NativeAOT 产物。"
    }

    $numeric = $Version.Split('-')[0]
    $fileVersion = (Get-Item -LiteralPath (Join-Path $ArtifactsRoot 'publish-final4/Absentia.exe')).VersionInfo.FileVersion
    Write-Host "==> Absentia.exe FileVersion：$fileVersion"
    if (-not $fileVersion.StartsWith($numeric)) {
        throw "Absentia.exe 的 FileVersion（$fileVersion）与目标版本（$numeric）不一致。"
    }

    if (-not $SkipModels) {
        foreach ($model in @('face_detection_yunet_2023mar.onnx', 'face_recognition_sface_2021dec.onnx')) {
            $p = Join-Path $ArtifactsRoot "publish-final4/models/$model"
            if (-not (Test-Path -LiteralPath $p)) {
                throw "发布目录缺少模型：$p"
            }
        }
    }

    if (-not $SkipInstaller) {
        $iscc = Find-Iscc
        Write-Host ""
        Write-Host "==> Inno Setup：$iscc"
        Invoke-Native -Label '编译安装包' -FilePath $iscc -Arguments @(
            (Join-Path $RepoRoot 'installer/absentia.iss')
        )

        $setup = Join-Path $ArtifactsRoot "Absentia-$Version-Setup.exe"
        if (-not (Test-Path -LiteralPath $setup)) {
            throw "安装包没有生成：$setup"
        }
        Get-Item -LiteralPath $setup | Select-Object Name, Length, LastWriteTime | Format-List
    }

    Write-Host ""
    Write-Host "构建完成：$Version" -ForegroundColor Green
    if (-not $SkipInstaller) {
        Write-Host "安装包：$(Join-Path $ArtifactsRoot "Absentia-$Version-Setup.exe")"
    }
}
catch {
    $exitCode = 1
    Write-Host ""
    Write-Host "构建失败：$($_.Exception.Message)" -ForegroundColor Red
    Write-Host $_.ScriptStackTrace
}
finally {
    try { Stop-Transcript | Out-Null } catch { }
}

exit $exitCode
