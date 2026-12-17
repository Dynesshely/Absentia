# LGPL 源码获取与三年书面要约（SOURCE OFFER）

适用版本：Absentia 0.7.0 安装包，以及随后包含相同 LGPL 组件的版本。
要约起始日期：2026-12-17。

## 涵盖的组件（LGPL-2.1-or-later）

| 组件 | 版本 | 随包文件 | 许可 |
| :--- | :--- | :--- | :--- |
| libvlc / libvlccore 及随包的 libvlc 插件 | 3.0.24 | `libvlc\win-x64\libvlc.dll`、`libvlccore.dll`、`plugins\`、`lua\`、`hrtfs\` | LGPL-2.1-or-later |
| LibVLCSharp | 3.10.2（commit `3082c09ca955131c705fc4767fde03e9c4a14999`）| `LibVLCSharp.dll` | LGPL-2.1-or-later |
| LibVLCSharp.WPF | 3.10.2（同一 commit）| `LibVLCSharp.WPF.dll` | LGPL-2.1-or-later |

## 是否修改

**未修改。** Dynesshely 没有修改 libvlc、LibVLCSharp 或 LibVLCSharp.WPF 的源代码或二进制；
它们直接取自上游 NuGet 包（`VideoLAN.LibVLC.Windows` 3.0.24、`LibVLCSharp` 3.10.2、`LibVLCSharp.WPF` 3.10.2），
没有补丁、没有重新编译。

## 对应源码在哪里

- **VLC 3.0.24**（含 libvlc、libvlccore 以及随包 plugins 所用的 modules 源码）：
  官方源码下载页 <https://www.videolan.org/vlc/download-sources.html>，选择 3.0.24；
  官方 Git 仓库 <https://code.videolan.org/videolan/vlc>（3.0.x 分支 / 3.0.24 发布）。
  随包 `libvlc/win-x64/lua`、`hrtfs` 等数据文件同样来自 VLC 3.0.24 的发行包。
- **LibVLCSharp 3.10.2**：<https://code.videolan.org/videolan/LibVLCSharp>，commit
  `3082c09ca955131c705fc4767fde03e9c4a14999`（GitHub 镜像 <https://github.com/videolan/libvlcsharp>）。
- **LibVLCSharp.WPF 3.10.2**：同一仓库、同一 commit 的 `src/LibVLCSharp.WPF`（NuGet 包 LibVLCSharp.WPF 3.10.2）。
- 许可全文：`licenses/LGPL-2.1.txt`（与 FSF 官方 LGPL-2.1 文本逐字节一致）。

## 三年书面要约

Dynesshely 在此向任何第三方发出书面要约：自本版本分发之日起**三（3）年内**，可依请求以不超过
实际执行源码分发所需成本的费用，获得上述 LGPL 覆盖组件的**完整对应源代码**（machine-readable
form），包括用于构建随包二进制的 modules 源码，以及（如有）任何修改。本产品未修改这些组件。

申请方式：发送电子邮件至 **dynesshely@gmail.com**，主题注明
“Absentia LGPL source request”，并说明需要 VLC 3.0.24 / LibVLCSharp 3.10.2 的源码。
我们会在合理时间内提供官方源码包（例如 `vlc-3.0.24.tar.xz` 及 LibVLCSharp 对应 commit 的源码归档）
或可下载地址。

本要约自 2026-12-17 起，对随后分发的 Absentia 0.7.0 及包含相同 LGPL 组件的版本有效至少三年
（至 2029-12-17；若后续版本另有说明，则以该版本随附的要约为准）。

## 用户可以替换这些库

- libvlc 以独立目录 `{app}\libvlc\win-x64\` 分发（`libvlc.dll`、`libvlccore.dll`、`plugins/` 等）；
  `LibVLCSharp.dll`、`LibVLCSharp.WPF.dll` 也是应用目录下的独立文件。
- 发布构建使用 `PublishSingleFile=false`（见仓库 `tools/build-release.ps1` 与 `Absentia.App.csproj` 的
  `ExcludeFromSingleFile` 注释），库没有被嵌入单一可执行文件。
- 按 LGPL-2.1-or-later，你可以为自己的使用修改这些库，并可为调试这些修改而进行反向工程；
  可将上述文件替换为接口兼容的修改版。Absentia 的其他部分不因这些库的 LGPL 许可而被要求开源。
- 随包 libvlc 的插件并非全部同为 LGPL：评估抽样确认了 GPLv2-or-later 模块（如 `libx26410b_plugin.dll`、
  `liblua_plugin.dll`），其余未逐一审计。该问题另见评估报告 §4.2 与 `licenses/UNCONFIRMED.md`；
  本源码要约提供 VLC 完整源码并不改变各插件自身的许可。

## English summary

Dynesshely offers, valid for at least three (3) years from the date of distribution of this release,
to give any third party, for a charge no more than the cost of physically performing source
distribution, a complete machine-readable copy of the corresponding source code for the
LGPL-2.1-or-later components distributed with Absentia: libvlc / libvlccore and the bundled VLC
plugins (VLC 3.0.24), LibVLCSharp 3.10.2 and LibVLCSharp.WPF 3.10.2 (commit
3082c09ca955131c705fc4767fde03e9c4a14999). These components are unmodified. Request by e-mail to
dynesshely@gmail.com with the subject "Absentia LGPL source request". License text:
licenses/LGPL-2.1.txt. Sources: <https://www.videolan.org/vlc/download-sources.html> and
<https://code.videolan.org/videolan/LibVLCSharp>.
