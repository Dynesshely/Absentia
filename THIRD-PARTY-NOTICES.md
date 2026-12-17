# 第三方依赖与许可声明

Absentia 安装包包含 Absentia 自身的软件与下列第三方组件。**每个第三方组件按其自身许可授权**；
本文件不改变这些许可，也不改变 Absentia 自身代码所适用的许可条款（见仓库根 `LICENSE` 与相关的
最终用户许可协议）。

所有随包的许可与声明全文都在安装后的 `{app}\licenses\`（即仓库 `licenses/`），入口索引见
[`licenses/README.md`](./licenses/README.md)；每个文件的来源、抓取日期与未确认事项见
[`licenses/README.md`](./licenses/README.md) 与 [`licenses/UNCONFIRMED.md`](./licenses/UNCONFIRMED.md)。
安装向导的协议页显示的是 [`licenses/LICENSE-AGREEMENT.txt`](./licenses/LICENSE-AGREEMENT.txt)，
用户必须选择「I accept the agreement / 我接受协议」才能继续安装。

## 随安装包分发的第三方组件

| 组件 | 版本 | 许可（SPDX）| 随包文件 | 许可 / 声明文本 | 出处 / 备注 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| [libvlc](https://www.videolan.org/vlc/libvlc.html) / libvlccore 及随包 VLC 插件（VideoLAN.LibVLC.Windows）| 3.0.24 | **LGPL-2.1-or-later**（插件许可混合，见下）| `libvlc\win-x64\libvlc.dll`、`libvlccore.dll`、`plugins\`、`lua\`、`hrtfs\` | [`licenses/LGPL-2.1.txt`](./licenses/LGPL-2.1.txt)、[`licenses/SOURCE-OFFER.md`](./licenses/SOURCE-OFFER.md) | VideoLAN 官方 3.0.24 发行包；未修改 |
| [LibVLCSharp](https://github.com/videolan/libvlcsharp) / LibVLCSharp.WPF | 3.10.2 | **LGPL-2.1-or-later** | `LibVLCSharp.dll`、`LibVLCSharp.WPF.dll` | [`licenses/LGPL-2.1.txt`](./licenses/LGPL-2.1.txt)、[`licenses/SOURCE-OFFER.md`](./licenses/SOURCE-OFFER.md) | commit `3082c09ca955131c705fc4767fde03e9c4a14999`；未修改 |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) / OpenCvSharp4.runtime.win | 4.13.0.20261107 | Apache-2.0 | `OpenCvSharp.dll`、`OpenCvSharpExtern.dll` | [`licenses/opencv/OpenCvSharp-LICENSE.txt`](./licenses/opencv/OpenCvSharp-LICENSE.txt)、[`licenses/Apache-2.0.txt`](./licenses/Apache-2.0.txt) | commit `b814c38cfc622d9277bb61f2abaf1b9654e65b38` |
| [OpenCV](https://github.com/opencv/opencv)（编进 `OpenCvSharpExtern.dll`）| 4.x（确切版本未确认）| Apache-2.0 | `OpenCvSharpExtern.dll` | [`licenses/opencv/OpenCV-LICENSE.txt`](./licenses/opencv/OpenCV-LICENSE.txt)、[`licenses/opencv/OpenCV-contrib-LICENSE.txt`](./licenses/opencv/OpenCV-contrib-LICENSE.txt) | 含 opencv_contrib / xfeatures2d / ximgproc |
| OpenCV 的第三方库（libjpeg-turbo、libpng、zlib、libtiff、libwebp、protobuf 等）| 见 `licenses/opencv/README.md`（确切版本未确认）| 各自许可（BSD 风格 / zlib 等）| `OpenCvSharpExtern.dll` | [`licenses/opencv/3rdparty/`](./licenses/opencv/3rdparty/) | 取自 OpenCV `4.x` 的 `3rdparty/` 官方文本 |
| **FFmpeg videoio 包装**（`opencv_videoio_ffmpeg4130_64.dll`）| FileVersion 2025.12.0 | **UNCONFIRMED**（LGPL 或 GPL 构建未确认）| `opencv_videoio_ffmpeg4130_64.dll` | [`licenses/opencv/FFmpeg-license.txt`](./licenses/opencv/FFmpeg-license.txt)（OpenCV 随附的 LGPL-2.1 文本，**不代表构建结论**）| 见 [`licenses/UNCONFIRMED.md`](./licenses/UNCONFIRMED.md) §1 |
| .NET Runtime（Microsoft.NETCore.App.Runtime.win-x64）| 10.0.15 | MIT；`coreclr.dll` 等为 **.NET Library License**；另附第三方声明 | `coreclr.dll`、`System.*.dll` 等 | [`licenses/dotnet/LICENSE-NETCore.TXT`](./licenses/dotnet/LICENSE-NETCore.TXT)、[`THIRD-PARTY-NOTICES-NETCore.TXT`](./licenses/dotnet/THIRD-PARTY-NOTICES-NETCore.TXT)、[`NET-Library-License.txt`](./licenses/dotnet/NET-Library-License.txt)、[`licenses/MIT.txt`](./licenses/MIT.txt) | NuGet 10.0.15 `LICENSE.TXT` / `THIRD-PARTY-NOTICES.TXT` 原样复制 |
| .NET Windows Desktop Runtime（WPF / WinForms，Microsoft.WindowsDesktop.App.Runtime.win-x64）| 10.0.15 | MIT；`PresentationNative_cor3.dll`、`vcruntime140_cor3.dll`、`wpfgfx_cor3.dll` 为 **.NET Library License**；`D3DCompiler_47_cor3.dll` 为 **Windows SDK License**；另附第三方声明 | `Presentation*.dll`、WPF/WinForms 程序集等 | [`licenses/dotnet/LICENSE-WindowsDesktop.TXT`](./licenses/dotnet/LICENSE-WindowsDesktop.TXT)、[`THIRD-PARTY-NOTICES-WPF.TXT`](./licenses/dotnet/THIRD-PARTY-NOTICES-WPF.TXT)、[`THIRD-PARTY-NOTICES-WinForms.TXT`](./licenses/dotnet/THIRD-PARTY-NOTICES-WinForms.TXT)、[`NET-Library-License.txt`](./licenses/dotnet/NET-Library-License.txt)、[`Windows-SDK-License.txt`](./licenses/dotnet/Windows-SDK-License.txt) | NuGet runtimepack 10.0.15（只有 LICENSE）；WPF / WinForms notices 取自 dotnet/wpf、dotnet/winforms `v10.0.15` tag |
| Microsoft.Windows.SDK.NET.Ref（`Microsoft.Windows.SDK.NET.dll`、`WinRT.Runtime.dll`）| 10.0.26100.87 | **Windows SDK License** | 应用目录 | [`licenses/dotnet/Windows-SDK-License.txt`](./licenses/dotnet/Windows-SDK-License.txt) | nuspec `<licenseUrl>` → <https://aka.ms/WinSDKLicenseURL>；Distributable Code 清单未确认 |
| [System.Security.Cryptography.ProtectedData](https://github.com/dotnet/runtime) | 9.0.0 | MIT | `System.Security.Cryptography.ProtectedData.dll` | [`licenses/ProtectedData-LICENSE.TXT`](./licenses/ProtectedData-LICENSE.TXT)、[`licenses/MIT.txt`](./licenses/MIT.txt) | Copyright (c) .NET Foundation and Contributors |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) | 2.4.2 | MIT | `cp\HIDMaestro.Core.dll`（含驱动 payload）| [`licenses/hidmaestro/LICENSE`](./licenses/hidmaestro/LICENSE)、[`licenses/MIT.txt`](./licenses/MIT.txt) | Copyright (c) 2026 HIDMaestro Contributors |
| └ [usbip-win2](https://github.com/vadimgrn/usbip-win2)（HIDMaestro 内嵌的已签名驱动）| 0.9.8.1 | BSD-2-Clause | HIDMaestro.Core.dll 内嵌 | [`licenses/BSD-2-Clause.txt`](./licenses/BSD-2-Clause.txt)、[`licenses/hidmaestro/THIRD-PARTY-NOTICES.txt`](./licenses/hidmaestro/THIRD-PARTY-NOTICES.txt) | Copyright (c) 2021-2026, Vadym Hrynchyshyn |
| └ [DsHidMini](https://github.com/nefarius/DsHidMini)（HIDMaestro 内嵌的报告描述符/行为）| — | BSD-3-Clause | HIDMaestro.Core.dll 内嵌 | [`licenses/BSD-3-Clause.txt`](./licenses/BSD-3-Clause.txt)、[`licenses/hidmaestro/THIRD-PARTY-NOTICES.txt`](./licenses/hidmaestro/THIRD-PARTY-NOTICES.txt) | Copyright (c) 2020-2025, Benjamin Höglinger-Stelzer |
| [nlohmann/json](https://github.com/nlohmann/json) | 3.11.3 | MIT | 仅编译进 C++ 二进制（源码不随包）| [`licenses/nlohmann-json-LICENSE.txt`](./licenses/nlohmann-json-LICENSE.txt)、[`licenses/MIT.txt`](./licenses/MIT.txt) | Copyright (c) 2013-2022 Niels Lohmann；`json.hpp` 头部 SPDX 2013-2023 |
| [YuNet](https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet) 人脸检测模型 | 2023mar | MIT | `models\face_detection_yunet_2023mar.onnx` | [`licenses/models/YuNet-LICENSE.txt`](./licenses/models/YuNet-LICENSE.txt) | Copyright (c) 2020 Shiqi Yu；SHA-256 见 `tools/fetch-models.ps1` |
| [SFace](https://github.com/opencv/opencv_zoo/tree/main/models/face_recognition_sface) 人脸识别模型 | 2021dec | Apache-2.0 | `models\face_recognition_sface_2021dec.onnx` | [`licenses/models/SFace-LICENSE.txt`](./licenses/models/SFace-LICENSE.txt)、[`licenses/Apache-2.0.txt`](./licenses/Apache-2.0.txt) | SHA-256 见 `tools/fetch-models.ps1`；训练数据许可未确认 |
| [Inno Setup](https://jrsoftware.org/isinfo.php) | 6.7.3 | Inno Setup License（自定义）| 构建工具；其运行时代码编进 `Setup.exe`（About 框保留）| [`licenses/Inno-Setup-License.txt`](./licenses/Inno-Setup-License.txt) | Copyright (C) 1997-2026 Jordan Russell；Portions (C) 2000-2026 Martijn Laan |

## 仅参与构建、不随产品分发的工具

| 工具 | 许可 | 说明 |
| :--- | :--- | :--- |
| [.NET SDK](https://github.com/dotnet/sdk) 11.0.100 / MSVC 工具链 | MIT / MSVC 许可 | 构建工具 |
| xunit / coverlet / Microsoft.NET.Test.Sdk / Newtonsoft.Json 等 | MIT / Apache-2.0 等 | 仅测试期，不随安装包分发 |
| Inno Setup 中文 `.isl`（installer/languages/）| Inno Setup License | 仅作为源文件在仓库中；文案编进 Setup.exe |

## libvlc / LibVLCSharp 的 LGPL-2.1-or-later 义务如何落实

**本产品使用了 libVLC 3.0.24（libvlc / libvlccore 及随包插件）与 LibVLCSharp 3.10.2（含 LibVLCSharp.WPF），
这些 Library 及其使用受 GNU Lesser General Public License 2.1-or-later 保护。**

1. **显著通知**：本文件、`licenses/README.md` 以及安装时强制展示的 `LICENSE-AGREEMENT.txt` 均有该通知。
   （评估报告 §P1 建议的应用内「开源许可」入口属后续改进，本轮未改应用 UI。）
2. **许可副本**：随包提供 LGPL-2.1 全文 [`licenses/LGPL-2.1.txt`](./licenses/LGPL-2.1.txt)（与 FSF 官方文本 SHA-256 一致）；
   安装后位于 `{app}\licenses\LGPL-2.1.txt`。
3. **源码获取**：[`licenses/SOURCE-OFFER.md`](./licenses/SOURCE-OFFER.md) 给出 VLC 3.0.24 与 LibVLCSharp 3.10.2（commit
   `3082c09ca955131c705fc4767fde03e9c4a14999`）的具体来源，以及有效期至少三年（自 2026-12-17 起）的
   书面要约；申请邮箱 **dynesshely@gmail.com**。**Dynesshely 未修改这些组件**（直接来自上游 NuGet 包）。
4. **可替换性**：libvlc 以独立目录 `{app}\libvlc\win-x64\` 分发（DLL + plugins），`LibVLCSharp.dll`、
   `LibVLCSharp.WPF.dll` 也是独立文件；发布使用 `PublishSingleFile=false`，未把库嵌进单一 exe。
   用户可为自己的使用修改这些库，并可为调试修改而进行反向工程，或替换为接口兼容的版本。
   这项 LGPL 例外条款还需写入最终 EULA（评估报告 §五 第 6 项）。
5. **未修改**：仓库没有对 libvlc / LibVLCSharp 的补丁或重新编译；保留上游版权与许可声明。

### ⚠ libvlc 插件许可（已知风险，未在本轮解决）

libvlc 3.0.24 的 323 个插件并非全部为 LGPL。评估抽样确认 `plugins\codec\libx26410b_plugin.dll` 与
`plugins\lua\liblua_plugin.dll` 为 **GPLv2-or-later**；其余插件与 `lua\`、`hrtfs\` 未逐一审计。
随包原样分发这些插件是否构成 GPL 的「结合工作」存在高风险，需按评估报告 §4.2 处理（建议删除 GPL 插件并
审计剩余插件）并请律师定性。**本文件与 `licenses/` 的补齐不消除该风险。**

## 微软组件（.NET Library License / Windows SDK License）的再分发要求

随包分发的 .NET 运行时、Windows Desktop 运行时与 Windows SDK 投影中有部分二进制适用
**Microsoft .NET Library License** 或 **Windows SDK License**（哪些二进制适用见
[`licenses/dotnet/README.md`](./licenses/dotnet/README.md) 与 [`licenses/dotnet/license-information-windows.md`](./licenses/dotnet/license-information-windows.md)）。
全文见 [`licenses/dotnet/NET-Library-License.txt`](./licenses/dotnet/NET-Library-License.txt) 与
[`licenses/dotnet/Windows-SDK-License.txt`](./licenses/dotnet/Windows-SDK-License.txt)。

这两份许可的 Distribution Requirements 要求再分发者：

- 仅将 Distributable Code 用在应用程序中，不得作为独立分发；
- **要求下游分销商与最终用户同意至少与本协议同等保护的条款**；
- 就分发或使用本应用程序引发的索赔（除仅基于未修改 Distributable Code 的索赔外）**为 Microsoft 抗辩、
  赔偿并使其免受损害**；
- 不得在应用名称或宣传中使用 Microsoft 商标或暗示微软背书；不得移除或修改微软及其供应商的通知。

这些 flow-down 条款还需写入最终 EULA（评估报告 §五 第 14 项）；本文件与 `licenses/dotnet/` 提供的是
许可全文与第三方声明。微软的第三方声明原文见 `licenses/dotnet/THIRD-PARTY-NOTICES-*.TXT`。

## Apache-2.0 组件的归属说明

OpenCvSharp（Apache-2.0，版权声明 `Copyright 2008 shimat`，nuspec `Copyright 2008-2026`）、OpenCV /
opencv_contrib（Apache-2.0）与 SFace 模型（Apache-2.0）均随包附带 Apache License 2.0 全文，并保留其版权与
许可声明。评估时未在 OpenCvSharp、OpenCV、opencv_zoo 的模型目录发现 `NOTICE` 文件（见评估报告 §4.3）；
若上游提供 `NOTICE`，再分发时应一并附带。Apache-2.0 不授予商标权。

## 未确认事项（摘要，详见 licenses/UNCONFIRMED.md）

- `opencv_videoio_ffmpeg4130_64.dll` 的 FFmpeg 构建许可（LGPL 还是 GPL 构建）未确认，本包只附了 OpenCV 的
  `3rdparty/ffmpeg/license.txt` 作为参考，**不构成结论**。
- `OpenCvSharpExtern.dll` 的确切第三方库/版本/构建模块清单未确认；本包附 OpenCV 4.x `3rdparty/` 的官方文本。
- libvlc 插件逐个许可未完成；已知含 GPLv2+ 插件（见上）。
- WPF / WinForms `THIRD-PARTY-NOTICES` 的 v10.0.15 对应关系、`Microsoft.Windows.SDK.NET.Ref` 是否完全属于
  Windows SDK 的 Distributable Code 清单，需向微软确认。
- YuNet / SFace 的训练数据许可未声明。
- EULA 里的 LGPL carve-out 与微软 flow-down 条款属于最终 EULA 的待办（本文件不改 EULA）。
