# Absentia 第三方许可与声明索引

本目录随 Absentia 安装包一起分发：安装后位于 `{app}\licenses\`。

## 安装时的“接受协议”页

- `installer/absentia.iss` 的 `[Setup]` 段设置 `LicenseFile=..\licenses\LICENSE-AGREEMENT.txt`；
  安装向导在欢迎页之后显示 License Agreement 页，用户必须选择 **I accept the agreement / 我接受协议**
  才能点 Next 继续（选“I do not accept the agreement”时 Next 被禁用）。
- `LICENSE-AGREEMENT.txt` = 开头的中英双语接受声明 + 本目录所有许可正文与声明的汇编，由
  `tools/build-license-agreement.ps1` 生成；`tools/check-licenses.ps1` 校验关键文件与安装脚本配置。
- `[Files]` 的 `Source: "..\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs`
  把整个目录装到 `{app}\licenses\`。

## 组件 → 许可文件

| 组件 | 版本 | 许可（SPDX）| 随包位置 | 许可/声明文件（本目录下）| 出处 | 状态 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| Absentia 自身代码（仓库根 `LICENSE` 当前为 Apache-2.0）| 0.7.0 | Apache-2.0 | `Absentia.exe` 等 | `Apache-2.0.txt` | 仓库根 `LICENSE` | 已附 |
| libvlc / libvlccore 与随包 VLC 插件 | 3.0.24 | LGPL-2.1-or-later（插件许可混合，见 UNCONFIRMED §3）| `libvlc\win-x64\` | `LGPL-2.1.txt`、`SOURCE-OFFER.md` | <https://www.videolan.org/vlc/download-sources.html> | 已附；插件逐个审计未完成 |
| LibVLCSharp / LibVLCSharp.WPF | 3.10.2 | LGPL-2.1-or-later | `LibVLCSharp.dll`、`LibVLCSharp.WPF.dll` | `LGPL-2.1.txt`、`SOURCE-OFFER.md` | <https://code.videolan.org/videolan/LibVLCSharp>（commit `3082c09…`）| 已附 |
| OpenCvSharp4 / OpenCvSharp4.runtime.win | 4.13.0.20261107 | Apache-2.0 | `OpenCvSharp.dll`、`OpenCvSharpExtern.dll` | `opencv/OpenCvSharp-LICENSE.txt`、`Apache-2.0.txt` | <https://github.com/shimat/opencvsharp>（commit `b814c38…`）| 已附 |
| OpenCV（编进 OpenCvSharpExtern.dll）| 4.x（确切版本未确认）| Apache-2.0 | `OpenCvSharpExtern.dll` | `opencv/OpenCV-LICENSE.txt` | <https://github.com/opencv/opencv> | 已附 |
| opencv_contrib（若包含于构建）| 4.x | Apache-2.0 | `OpenCvSharpExtern.dll` | `opencv/OpenCV-contrib-LICENSE.txt` | <https://github.com/opencv/opencv_contrib> | 已附；是否包含未确认 |
| OpenCV 第三方库：libjpeg-turbo、libpng、zlib、libtiff、libwebp、protobuf | 未确认 | 各自许可（BSD 风格 / zlib 等）| `OpenCvSharpExtern.dll` | `opencv/3rdparty/*` | <https://github.com/opencv/opencv/tree/4.x/3rdparty> | 官方文本已附；确切构建清单未确认 |
| FFmpeg videoio 包装（`opencv_videoio_ffmpeg4130_64.dll`）| FileVersion 2025.12.0 | **UNCONFIRMED**（LGPL-2.1+ 或 GPL 构建）| `opencv_videoio_ffmpeg4130_64.dll` | `opencv/FFmpeg-license.txt`（仅供参考）| <https://github.com/opencv/opencv/tree/4.x/3rdparty/ffmpeg> | **UNCONFIRMED** |
| .NET Runtime | 10.0.15 | MIT + .NET Library License + 第三方声明 | `coreclr.dll` 等 | `dotnet/LICENSE-NETCore.TXT`、`dotnet/THIRD-PARTY-NOTICES-NETCore.TXT`、`dotnet/NET-Library-License.txt`、`MIT.txt` | NuGet `Microsoft.NETCore.App.Runtime.win-x64` 10.0.15 | 已附 |
| .NET Windows Desktop Runtime（WPF / WinForms）| 10.0.15 | MIT + .NET Library License + Windows SDK License + 第三方声明 | `Presentation*.dll` 等 | `dotnet/LICENSE-WindowsDesktop.TXT`、`dotnet/THIRD-PARTY-NOTICES-WPF.TXT`、`dotnet/THIRD-PARTY-NOTICES-WinForms.TXT`、`dotnet/NET-Library-License.txt`、`dotnet/Windows-SDK-License.txt` | NuGet runtimepack 10.0.15；dotnet/wpf、dotnet/winforms v10.0.15 | 已附（tag 对应关系见 UNCONFIRMED §4）|
| Microsoft.Windows.SDK.NET.Ref（`Microsoft.Windows.SDK.NET.dll`、`WinRT.Runtime.dll`）| 10.0.26100.87 | Windows SDK License | 应用目录 | `dotnet/Windows-SDK-License.txt` | NuGet nuspec `licenseUrl` → <https://aka.ms/WinSDKLicenseURL> | 已附（Distributable Code 清单见 UNCONFIRMED §5）|
| System.Security.Cryptography.ProtectedData | 9.0.0 | MIT | `System.Security.Cryptography.ProtectedData.dll` | `ProtectedData-LICENSE.TXT`、`MIT.txt` | <https://github.com/dotnet/runtime> | 已附 |
| HIDMaestro | 2.4.2 | MIT | `cp\HIDMaestro.Core.dll` | `hidmaestro/LICENSE`、`MIT.txt` | <https://github.com/hifihedgehog/HIDMaestro> | 已附 |
| usbip-win2（HIDMaestro 内嵌驱动 payload）| 0.9.8.1 | BSD-2-Clause | HIDMaestro.Core.dll 内嵌 | `BSD-2-Clause.txt`、`hidmaestro/THIRD-PARTY-NOTICES.txt` | <https://github.com/vadimgrn/usbip-win2> | 已附 |
| DsHidMini（HIDMaestro 内嵌）| — | BSD-3-Clause | HIDMaestro.Core.dll 内嵌 | `BSD-3-Clause.txt`、`hidmaestro/THIRD-PARTY-NOTICES.txt` | <https://github.com/nefarius/DsHidMini> | 已附 |
| nlohmann/json | 3.11.3 | MIT | 编进 C++ 二进制 | `nlohmann-json-LICENSE.txt`、`MIT.txt` | <https://github.com/nlohmann/json> | 已附 |
| YuNet 人脸检测模型 | 2023mar | MIT | `models\face_detection_yunet_2023mar.onnx` | `models/YuNet-LICENSE.txt` | <https://github.com/opencv/opencv_zoo> | 已附 |
| SFace 人脸识别模型 | 2021dec | Apache-2.0 | `models\face_recognition_sface_2021dec.onnx` | `models/SFace-LICENSE.txt`、`Apache-2.0.txt` | <https://github.com/opencv/opencv_zoo> | 已附 |
| Inno Setup | 6.7.3 | Inno Setup License | 构建工具（其运行时代码随 Setup.exe；About 框保留）| `Inno-Setup-License.txt` | <https://jrsoftware.org/isinfo.php> | 已附 |

仅参与构建、**不随产品分发**：.NET SDK 11.0.100（MIT）、MSVC 工具链、xunit / coverlet / Microsoft.NET.Test.Sdk 等测试包。

## 本目录文件清单

```
licenses/
├─ README.md                       本索引
├─ LICENSE-AGREEMENT.txt           安装器 LicenseFile（接受声明 + 全部文本汇编）
├─ SOURCE-OFFER.md                 LGPL 源码获取 / 三年书面要约
├─ UNCONFIRMED.md                  未确认事项、原因与待补链接
├─ Apache-2.0.txt                  仓库根 LICENSE（Apache-2.0 全文）
├─ LGPL-2.1.txt                    GNU LGPL 2.1 全文（与 FSF 官方文本 SHA-256 一致）
├─ MIT.txt                         MIT 许可 + 各 MIT 组件版权行（HIDMaestro / nlohmann / YuNet / ProtectedData / .NET）
├─ BSD-2-Clause.txt                usbip-win2
├─ BSD-3-Clause.txt                DsHidMini
├─ nlohmann-json-LICENSE.txt       nlohmann/json 上游 LICENSE.MIT（v3.11.3）
├─ ProtectedData-LICENSE.TXT       ProtectedData 9.0.0 的 LICENSE.TXT
├─ Inno-Setup-License.txt          Inno Setup License（issrc main）
├─ dotnet/
│  ├─ README.md                    来源与二进制许可归属说明
│  ├─ LICENSE-NETCore.TXT          .NET Runtime 10.0.15 LICENSE.TXT（NuGet 原样）
│  ├─ THIRD-PARTY-NOTICES-NETCore.TXT  .NET Runtime 10.0.15 THIRD-PARTY-NOTICES（NuGet 原样）
│  ├─ LICENSE-WindowsDesktop.TXT   Windows Desktop Runtime 10.0.15 LICENSE（NuGet 原样）
│  ├─ THIRD-PARTY-NOTICES-WPF.TXT  dotnet/wpf v10.0.15
│  ├─ THIRD-PARTY-NOTICES-WinForms.TXT  dotnet/winforms v10.0.15
│  ├─ NET-Library-License.txt      Microsoft .NET Library License（官方页面）
│  ├─ Windows-SDK-License.txt      Windows SDK License（Microsoft Learn 官方）
│  └─ license-information-windows.md  微软对各二进制许可归属的说明
├─ opencv/
│  ├─ README.md                    来源、探测结果与 UNCONFIRMED 说明
│  ├─ OpenCvSharp-LICENSE.txt      shimat/opencvsharp（commit b814c38…）
│  ├─ OpenCV-LICENSE.txt           opencv/opencv（4.x）
│  ├─ OpenCV-contrib-LICENSE.txt   opencv/opencv_contrib（4.x）
│  ├─ FFmpeg-license.txt           opencv 4.x 3rdparty/ffmpeg/license.txt（LGPL-2.1 文本；不代表构建结论）
│  └─ 3rdparty/                    README.txt、libjpeg-turbo、libpng、zlib、libtiff、libwebp、protobuf
├─ models/
│  ├─ README.md                    模型来源、SHA-256
│  ├─ YuNet-LICENSE.txt            opencv_zoo face_detection_yunet LICENSE（MIT）
│  └─ SFace-LICENSE.txt            opencv_zoo face_recognition_sface LICENSE（Apache-2.0）
└─ hidmaestro/
   ├─ LICENSE                      HIDMaestro LICENSE（MIT，含上游前言）
   └─ THIRD-PARTY-NOTICES.txt      HIDMaestro 的第三方声明（usbip-win2 / DsHidMini）
```

## 来源与抓取说明

- 抓取/复制日期均为 **2026-12-17**。许可原文取自官方仓库 raw 文件、官方网页或本机 NuGet 缓存（版本已与
  `artifacts/publish-final4/Absentia.deps.json` 对照）。
- `.NET` 各文件的精确来源 URL 见 `dotnet/README.md`；OpenCV/FFmpeg 的见 `opencv/README.md`；模型见 `models/README.md`。
- 根 `THIRD-PARTY-NOTICES.md` 是面向读者的总声明（含义务与出处），和本目录一起随包。
- 如第三方许可与 Absentia 自身的许可/EULA 有冲突，就该第三方组件而言以第三方许可为准。

## 未确认事项

见 `UNCONFIRMED.md`。要点：`opencv_videoio_ffmpeg4130_64.dll` 的 FFmpeg 构建许可未确认；
`OpenCvSharpExtern.dll` 的确切第三方版本/构建模块未确认；libvlc 插件逐个许可未完成（且已知含 GPL 插件，
需另行处理）；WPF/WinForms notices 的版本对应关系与 Windows SDK projection 的 Distributable Code 归属
需向微软确认；模型训练数据许可未声明。

## 维护

- 新增/替换 `licenses/` 里的许可文本后，运行 `pwsh -File tools/build-license-agreement.ps1` 重新生成
  `LICENSE-AGREEMENT.txt`，再运行 `pwsh -File tools/check-licenses.ps1` 验证。
- 不要把 `LICENSE-AGREEMENT.txt` 手工编辑；它是生成物。
