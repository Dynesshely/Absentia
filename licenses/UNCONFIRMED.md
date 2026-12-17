# 未确认事项（UNCONFIRMED）

日期：2026-12-17。以下事项在本轮补齐许可文本时无法从官方来源确认；这里如实记录原因与需要补的链接，
**不用猜测代替事实**。

## 1. FFmpeg videoio DLL 的构建许可（高风险，UNCONFIRMED）

- 文件：`artifacts/publish-final4/opencv_videoio_ffmpeg4130_64.dll`（28,578,304 B，FileVersion 2025.12.0，
  产品名 “OpenCV FFmpeg wrapper”）。
- 现状：OpenCV 在 `3rdparty/ffmpeg/license.txt` 附的是 **LGPL-2.1-or-later** 文本，本目录已作为
  `opencv/FFmpeg-license.txt` 收入；但 OpenCV 的 FFmpeg 构建可以开启 GPL 组件（如 x264）。
  **无法确认这个 DLL 是按 LGPL 还是按 GPL 选项构建的**，也无法确认其对应的 FFmpeg 版本与源码。
- 本次探测：在 DLL 中搜索 `--enable-gpl`、`libx264`、`libx265` 未命中；但这不能证明构建没有启用 GPL 代码
  （配置字符串可能被裁剪或不以该形式出现）。未能从二进制中读出 FFmpeg configure 参数。
- 需要：向 OpenCvSharp 维护者确认 native 构建的 FFmpeg 配置；或查看 OpenCvSharp 的构建脚本 / CI 日志；
  核对 OpenCV 官方发布的 FFmpeg 构建说明。参考：
  <https://github.com/opencv/opencv/tree/4.x/3rdparty/ffmpeg>、<https://ffmpeg.org/legal.html>。
- 确认前不要把该 DLL 当作 LGPL 或 GPL 的任一种；若为 GPL 构建，则与 GPL 插件属同类风险。

## 2. `OpenCvSharpExtern.dll` 的确切第三方库、版本与构建模块清单（UNCONFIRMED）

- 字符串探测确认该 DLL 内出现：`libjpeg-turbo`、`libpng`、`zlib`、`libtiff`、`libwebp`、`protobuf`、
  `ippicv`、`xfeatures2d`、`ximgproc`、`opencv_contrib`、`freetype`（不等于完整清单，也不等于版本）。
- 已附 OpenCV `4.x` 的 `3rdparty/` 官方文本：libjpeg-turbo、libpng、zlib、libtiff、libwebp、protobuf，
  以及 OpenCV / opencv_contrib 的 Apache-2.0 文本。
- 未确认：实际构建启用哪些模块、每个第三方库的版本、OpenCV 的确切版本、是否还有其它声明；
  nupkg 内没有清单，也没有找到随包的 NOTICE 文本。
- 需要：OpenCvSharp 的构建脚本 / CI，或向维护者确认。

## 3. libvlc 3.0.24 的插件 / lua / hrtfs 逐个许可（UNCONFIRMED，阻塞项另见评估报告 §4.2）

- 评估报告抽样确认：`plugins\codec\libx26410b_plugin.dll`、`plugins\lua\liblua_plugin.dll` 为
  GPLv2-or-later；其余 321 个插件未逐一审计；`libvlc\lua\`（VLSub.luac、jQuery UI 1.8.13 等）与
  `hrtfs\*.sofa` 的许可未确认。
- **本许可包只补齐许可与声明文本，不解决 GPL 插件问题**；请按评估报告 §4.2 处理（删除 GPL 插件并审计）
  并请律师定性。`SOURCE-OFFER.md` 提供 VLC 完整源码，并不改变各插件自身的许可。

## 4. WPF / WinForms THIRD-PARTY-NOTICES 与 runtimepack 10.0.15 的对应关系（UNCONFIRMED）

- 已从 `dotnet/wpf`、`dotnet/winforms` 的 **v10.0.15** tag 取得 `THIRD-PARTY-NOTICES.TXT`
  （抓取时与两个仓库 `main` 的内容逐字节一致）。
- WindowsDesktop runtimepack 10.0.15 自带的只有 `LICENSE`，没有 notices；微软未在包内明确标注
  上述 tag 的 notices 就是随该 runtimepack 分发的版本。
- 需要：dotnet/wpf、dotnet/winforms 的发布说明或 issue，确认 10.0.15 的对应关系。

## 5. Microsoft.Windows.SDK.NET.Ref 是否完全属于 Windows SDK 的 “Distributable Code”（UNCONFIRMED）

- `Microsoft.Windows.SDK.NET.Ref` 10.0.26100.87 的 nuspec 没有 license 文件，`<licenseUrl>` 指向
  `https://aka.ms/WinSDKLicenseURL`（Windows SDK License）。本目录已附 Windows SDK License 全文
  （官方 Microsoft Learn 页面）。
- 未确认：`Microsoft.Windows.SDK.NET.dll`、`WinRT.Runtime.dll` 是否明确列在 Windows SDK 的
  REDIST.TXT / Distributable Code 清单中。需要向微软确认。

## 6. YuNet / SFace 的训练数据许可（UNCONFIRMED）

- 模型目录的 LICENSE 只给出模型/代码许可（YuNet：MIT；SFace：Apache-2.0）；模型卡未声明训练数据集的许可。
- 需要：复核 opencv_zoo 模型卡、上游论文与数据集来源。

## 7. 微软许可文本的“版本”（提示，不是缺失）

- `NET-Library-License.txt` 与 `Windows-SDK-License.txt` 取自抓取日（2026-12-17）的微软官方在线页面。
  微软可能更新页面文本；若需要与 10.0.15 发布时逐字一致，以微软随包/发布说明为准。
  .NET runtime / WindowsDesktop 的 `LICENSE` 与 `THIRD-PARTY-NOTICES` 则是从 10.0.15 NuGet 包原样复制的。

## 另：EULA / 项目自身许可的待办（不在本目录范围）

- 评估报告 §五 第 6、14 项（EULA 的 LGPL carve-out、微软 flow-down 条款）需要写入最终 EULA / 根 `LICENSE`；
  本目录只提供许可文本与通知，`LICENSE-AGREEMENT.txt` 只做开头的中英双语接受声明与文本汇编。
- 根 `THIRD-PARTY-NOTICES.md` 已补全；`licenses/` 的文本由安装器 `[Files]` 行安装到 `{app}\licenses\`。
