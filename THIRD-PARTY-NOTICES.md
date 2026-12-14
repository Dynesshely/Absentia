# 第三方依赖与许可声明

本项目（Absentia）以 [Apache License 2.0](./LICENSE) 发布。

下表列出随本项目分发或参与构建的第三方组件。**每个组件的许可对其自身部分生效**，不改变本项目整体的许可。

## 随安装包分发的组件

| 组件 | 版本 | 许可 | 本项目如何满足其义务 |
| :--- | :--- | :--- | :--- |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) / OpenCvSharp4.runtime.win | 4.13.0 | Apache-2.0 | 保留版权与许可声明（见本文件） |
| [libvlc](https://www.videolan.org/vlc/libvlc.html)（VideoLAN.LibVLC.Windows） | 3.0.24 | **LGPL-2.1-or-later** | 以**独立 DLL 目录**分发（`libvlc/win-x64/`），允许用户替换为修改版；许可全文见 [licenses/LGPL-2.1.txt](./licenses/LGPL-2.1.txt)；源码获取：<https://www.videolan.org/vlc/download-sources.html> |
| [LibVLCSharp](https://github.com/videolan/libvlcsharp) / LibVLCSharp.WPF | 3.10.2 | **LGPL-2.1-or-later** | 同上（托管 DLL 独立文件，可替换） |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) | 2.4.2 | MIT | 保留版权声明（`cp/third_party/hidmaestro/LICENSE`） |
| └ [usbip-win2](https://github.com/vadimgrn/usbip-win2)（HIDMaestro 内含） | 0.9.8.1 | BSD-2-Clause | 保留版权与免责声明（见 `cp/third_party/hidmaestro/THIRD-PARTY-NOTICES.txt`） |
| [nlohmann/json](https://github.com/nlohmann/json) | 3.11.3 | MIT | 保留版权声明（`cp/third_party/nlohmann/json.hpp` 头部） |
| [System.Security.Cryptography.ProtectedData](https://github.com/dotnet/runtime) | 9.0.0 | MIT | .NET Foundation 标准许可 |
| [YuNet](https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet) 模型 | 2023mar | MIT | 保留版权声明（Copyright 2020 Shiqi Yu） |
| [SFace](https://github.com/opencv/opencv_zoo/tree/main/models/face_recognition_sface) 模型 | 2021dec | Apache-2.0 | 保留声明与 NOTICE（若有） |

## 仅参与构建、不随产品分发的工具

| 工具 | 许可 | 说明 |
| :--- | :--- | :--- |
| [Inno Setup](https://jrsoftware.org/isinfo.php) | Inno Setup License（自定义） | 仅用于生成安装器；产物本身不受该许可约束 |
| [.NET SDK](https://github.com/dotnet/sdk) / MSVC 工具链 | MIT / MSVC 许可 | 构建工具 |
| xunit / coverlet / Microsoft.NET.Test.Sdk | MIT 等 | 仅测试期 |

## libvlc 的 LGPL 义务说明（重要）

libvlc 与 LibVLCSharp 以 **LGPL-2.1-or-later** 分发。LGPL 允许本项目以任何许可（包括 Apache-2.0）发布，但要求：

1. **可替换性**：libvlc 以独立文件分发（`libvlc/win-x64/libvlc.dll`、`libvlccore.dll`、`plugins/`），用户可用自己编译的版本替换。**因此在构建时不能把 libvlc 嵌入单文件发布**（`src/Absentia.App/Absentia.App.csproj` 中的 `ExcludeFromSingleFile` 注释即为此约束）。
2. **许可副本**：随包提供 LGPL-2.1 全文（[`licenses/LGPL-2.1.txt`](./licenses/LGPL-2.1.txt)）。
3. **源码获取方式**：见上文表格中的 VideoLAN 源码页链接。

如对本声明有疑问，请通过仓库 issue 联系。

---

本文件本身以 Apache-2.0 发布，可自由复制与修改。
