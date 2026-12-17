# OpenCV / OpenCvSharp / FFmpeg videoio 许可文本

本目录包含随 Absentia 安装包分发的 OpenCvSharp 原生与托管组件、OpenCV、其第三方库及 FFmpeg videoio 包装的许可文本。
抓取日期：2026-12-17。

## 组件与许可

| 组件 | 版本 | 许可 | 随包文件 | 许可文本 |
| :--- | :--- | :--- | :--- | :--- |
| OpenCvSharp4（托管）| 4.13.0.20261107 | Apache-2.0 | `OpenCvSharp.dll` | `OpenCvSharp-LICENSE.txt`（另有 `../Apache-2.0.txt`） |
| OpenCvSharp4.runtime.win（原生）| 4.13.0.20261107 | Apache-2.0 | `OpenCvSharpExtern.dll`、`opencv_videoio_ffmpeg4130_64.dll` | `OpenCvSharp-LICENSE.txt` |
| OpenCV（编进 OpenCvSharpExtern.dll）| 4.x（确切构建版本未确认）| Apache-2.0 | `OpenCvSharpExtern.dll` | `OpenCV-LICENSE.txt` |
| opencv_contrib（若包含于构建）| 4.x | Apache-2.0 | `OpenCvSharpExtern.dll` | `OpenCV-contrib-LICENSE.txt` |
| OpenCV 的第三方图像编解码库 | 见 `3rdparty/README.txt`（确切版本未确认）| 各自许可（BSD 风格 / zlib 等）| `OpenCvSharpExtern.dll` | `3rdparty/` 下的文本 |
| FFmpeg videoio 包装 | `opencv_videoio_ffmpeg4130_64.dll` FileVersion 2025.12.0 | **UNCONFIRMED** | `opencv_videoio_ffmpeg4130_64.dll` | `FFmpeg-license.txt`（仅供参考，见下） |

### 出处

- OpenCvSharp 的 `LICENSE`：<https://github.com/shimat/opencvsharp/blob/b814c38cfc622d9277bb61f2abaf1b9654e65b38/LICENSE>（OpenCvSharp4 4.13.0.20261107 的 nuspec 记录的就是该 commit）——Apache License 2.0，附录版权行为 `Copyright 2008 shimat`。
- OpenCV 的 `LICENSE`：<https://github.com/opencv/opencv/blob/4.x/LICENSE>（Apache License 2.0；`4.x` 分支，抓取日快照）。
- opencv_contrib 的 `LICENSE`：<https://github.com/opencv/opencv_contrib/blob/4.x/LICENSE>（Apache License 2.0）。
- `3rdparty/` 与 `FFmpeg-license.txt`：<https://github.com/opencv/opencv/tree/4.x/3rdparty>（`4.x` 分支，抓取日快照）。
- `3rdparty/README.txt`：OpenCV 官方对 `3rdparty/` 中各库的说明（<https://github.com/opencv/opencv/blob/4.x/3rdparty/readme.txt>）。

## OpenCV 的第三方库

OpenCvSharp 的 native 包把 OpenCV（含 opencv_contrib / xfeatures2d / ximgproc）以及若干第三方库静态编进了 `OpenCvSharpExtern.dll`。
用字符串探测能确认该 DLL 内出现了下列名字（不等于完整清单，也不等于对应版本）：
`libjpeg-turbo`、`libpng`、`zlib`、`libtiff`、`libwebp`、`protobuf`、`ippicv`、`xfeatures2d`、`ximgproc`、`opencv_contrib`、`freetype`。
因此本目录附上 OpenCV `4.x` 的 `3rdparty/` 中这些库的官方许可文本：

- `3rdparty/libjpeg-turbo-LICENSE.md`（BSD 风格，三个兼容许可的汇总）
- `3rdparty/libpng-LICENSE.txt`（libpng 许可）
- `3rdparty/zlib-README.txt`（zlib 许可）
- `3rdparty/libtiff-LICENSE.md`（libtiff 许可）
- `3rdparty/libwebp-COPYING.txt`（BSD 风格）
- `3rdparty/protobuf-LICENSE.txt`（BSD 3-Clause）

**未确认**：OpenCvSharp 的 native 构建具体启用了哪些模块/哪些第三方库、各库的确切版本，以及是否带有其他声明——nupkg 内没有清单。`OpenCvSharpExtern.dll` 没有随附的 NOTICE 文本。
本目录提供的是 OpenCV 官方仓库在抓取日的对应文本，**不是**从实际二进制中提取的声明。

## FFmpeg videoio（重要，UNCONFIRMED）

`opencv_videoio_ffmpeg4130_64.dll` 是 OpenCV 的 FFmpeg videoio 包装（28,578,304 B，FileVersion 2025.12.0，产品名「OpenCV FFmpeg wrapper」）。
`FFmpeg-license.txt` 来自 OpenCV `3rdparty/ffmpeg/license.txt`：这是 OpenCV 为 FFmpeg 附带的 **LGPL-2.1-or-later** 文本。
但是：**仅凭这个文件不能确认随包的 `opencv_videoio_ffmpeg4130_64.dll` 是按 LGPL 还是按 GPL 选项构建的**——OpenCV 的 FFmpeg 构建脚本可以开启 GPL 组件（如 x264）。评估时的字符串探测没有找到 `--enable-gpl` / `libx264`，但这不足以证明构建配置。
因此该 DLL 的许可状态标注为 **UNCONFIRMED**；详见 `../UNCONFIRMED.md`。需要向 OpenCvSharp / OpenCV 的发布者确认该 DLL 的构建配置与 FFmpeg 源码获取方式。

参考：<https://github.com/opencv/opencv/tree/4.x/3rdparty/ffmpeg>、<https://ffmpeg.org/legal.html>。
