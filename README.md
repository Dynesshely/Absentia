<div align="center">
  <a href="https://github.com/Dynesshely/Absentia"><img src="assets/readme/banner.svg" alt="Absentia — Face-presence auto-lock for Windows"></a>
</div>

<p align="center">
  <b>用摄像头判断你是否在电脑前：离开就锁屏，回来就解锁。</b><br>
  <sub>Face-presence auto-lock for Windows 10 / 11 · 在场感知 · 缺席锁屏 · TPM 凭据</sub>
</p>

<p align="center">
  <a href="https://github.com/Dynesshely/Absentia/releases/latest"><img alt="Release" src="https://img.shields.io/github/v/release/Dynesshely/Absentia?style=flat-square&labelColor=0B0D10&color=1A1E24&label=release"></a>
  <img alt="Platform: Windows 10 / 11" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-1A1E24?style=flat-square&labelColor=0B0D10">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-1A1E24?style=flat-square&labelColor=0B0D10">
  <img alt="C# + C++" src="https://img.shields.io/badge/C%23-C%2B%2B-1A1E24?style=flat-square&labelColor=0B0D10">
  <a href="./LICENSE"><img alt="License: Apache-2.0" src="https://img.shields.io/badge/license-Apache--2.0-E7E9EC?style=flat-square&labelColor=0B0D10&logo=opensourceinitiative&logoColor=E7E9EC"></a>
  <a href="https://github.com/Dynesshely/Absentia/actions/workflows/release.yml"><img alt="release workflow" src="https://github.com/Dynesshely/Absentia/actions/workflows/release.yml/badge.svg"></a>
</p>

## 🎯 它解决什么

不是「防贼」，是**防误触**：

- 你起身离开，猫跳上键盘踩出一堆乱码 / 误发消息
- 你忘了锁屏，回来发现屏幕被家里的孩子乱点过

所以它不做全盘加密，也不替代 Windows 登录安全策略；它做的是**在场感知 + 缺席锁屏 + 回来解锁**。

## 🧭 核心链路

```text
Absentia.exe（用户会话）
  ├─ 摄像头抓帧 → YuNet 检测 + SFace 识别
  ├─ 状态机：Present / Absent / Paused / SafeLocked
  ├─ 缺席时按设置选择锁屏形态
  └─ 锁屏时把 Wallpaper Engine 实时画面经 \\.\pipe\AbsentiaWeFrame 推给服务
        │
        ▼
SupervisorSvc.exe（Windows 服务，SYSTEM）
  ├─ 命名管道 \\.\pipe\AbsentiaState 汇总在场状态
  ├─ 轮询 LogonUI 判断锁屏 → 拉起 / 清理 Overlay
  ├─ 把 WE 帧转存进 Global\AbsentiaWeFrame（只有 SYSTEM 建得出来，跨会话可见）
  └─ 转发状态给 Credential Provider
        │
        ▼
Overlay.exe（Winlogon 安全桌面）
  ├─ 全屏遮罩界面（时间 / 日期 / 状态 / escape 提示）
  ├─ 背景：纯色 / 静态图片 / Wallpaper Engine 实时帧（读共享内存，无帧 3 秒退回纯色）
  ├─ 低级键盘钩子：吞键 + escape 序列退出
  └─ 用 HidPoke.exe 注入一次驱动级点击，把 LogonUI 从锁屏第一屏切到凭据界面
        │
        ▼
AbsentiaCredentialProvider.dll（LogonUI 内）
  ├─ 锁屏磁贴（人脸解锁图标 + 状态文字）
  ├─ 主人在场且已封装密码时自动提交
  └─ TPM 取出密码 → CredPackAuthenticationBufferW → LsaLogonUser
```

## 🧠 关键设计决策

| 决策 | 原因 |
| :--- | :--- |
| **C# WPF 主程序** | 用户会话内的 UI、托盘、设置、人脸识别 |
| **C++ Credential Provider** | 系统登录界面必须用 COM + LSA，C# 无法直接做 |
| **Windows 服务而非计划任务** | `schtasks` 在安装器环境下静默失败（Inno 的 `Parameters` 不转义反斜杠），`sc.exe` 可靠 |
| **TPM 封装密码** | CP 需要明文密码才能构造 `KERB_INTERACTIVE_LOGON`；用 TPM machine key 加密存储，密钥不可导出 |
| **HIDMaestro 虚拟鼠标** | 安全桌面会丢弃 `SendInput` 的合成输入（用户真实交互前），只有驱动级虚拟 HID 能穿透 |
| **NativeAOT 发布 HidPoke** | 冷启动从 183 ms 降到 4 ms，锁屏响应明显更快 |

## ✨ 功能

- **在场检测**：摄像头 + YuNet + SFace，支持本地摄像头与网络流（`camera.url`）
- **缺席锁屏**：三种形态可选
  - 轻量遮罩（不锁屏）
  - 系统锁屏（全屏接管）
  - 先遮罩稍后锁定（推荐）
- **人脸自动解锁**：识别到主人 → CP 自动提交 TPM 封装的密码
- **逃生通道**：`右Shift 右Shift Esc Esc Esc` 进系统密码登录；`Ctrl+Alt+Del` 始终可用
- **安全回退**：CP 只在「已封装密码 + 主人在场」时抢占锁屏；其他情况一律让位给系统密码 / PIN

## 📦 安装

从 [Releases](https://github.com/Dynesshely/Absentia/releases) 下载当前版本（`v0.7.0`）：

```text
Absentia-0.7.0-Setup.exe
```

安装器会：

1. 装到 `C:\Program Files\Absentia`
2. 注册 Credential Provider（64 位视图）
3. 创建 `AbsentiaSupervisor` Windows 服务（开机自启）
4. 创建开始菜单 / 桌面快捷方式

首次启动会弹**引导向导**：欢迎 → 录入账户密码（TPM 封装）→ 摄像头检查 → 完成。

> [!NOTE]
> 安装需要管理员权限，并且会改动登录链路：注册 Credential Provider、安装虚拟 HID 驱动、创建 SYSTEM 服务。
> 请先在可以接受这些改动的机器上验证；卸载器会把注册表项、服务与驱动一并清掉。

## ⚙️ 配置

`%LOCALAPPDATA%\Absentia\settings.json` 的主要项：

```json
{
  "camera": { "index": 0, "url": null },
  "detection": { "leaveTimeoutSec": 10, "returnGraceSec": 1.5 },
  "identity": { "enabled": true, "threshold": 0.363 },
  "lock": {
    "mode": "topmostThenOverlay",
    "overlaySwitchSec": 8,
    "escapeSequence": ["RightShift", "RightShift", "Esc", "Esc", "Esc"],
    "hidMouseProfile": "logitech-g502-hero"
  }
}
```

## 🪲 调试

| 文件 | 内容 |
| :--- | :--- |
| `%LOCALAPPDATA%\Absentia\logs\*.log` | 主程序日志（状态、识别、错误） |
| `C:\ProgramData\Absentia\supervisor.log` | 服务日志（锁屏检测、overlay 生命周期） |
| `C:\ProgramData\Absentia\cp.log` | Credential Provider 日志 |
| `C:\ProgramData\Absentia\overlay.log` | Overlay 日志（窗口、点击、Z-order） |
| `C:\ProgramData\Absentia\hidpoke-lock.log` | 安全桌面点击日志 |

## ⚠️ 已知限制

1. **安全桌面（Winlogon）是系统保护区**：第三方窗口无法稳定压过 LogonUI。我们靠「驱动级点击 + 隐藏 LogonUI + 延迟显示 overlay」绕过，但仍需一次 HidPoke 点击才能让 LogonUI 切到凭据界面。
2. **HIDMaestro 驱动需要管理员安装一次**（自签证书，不需要测试签名模式）。
3. **TPM 绑定本机**：换机器或重装系统后需要重新封装密码。
4. **Overlay 依赖 .NET**：HidPoke 是 NativeAOT 单文件，但 HIDMaestro.Core 仍需要随包分发。

## 🗂️ 项目结构

```text
src/
  Absentia.App/        WPF 主程序（MVVM）
  Absentia.Core/       状态机、设置、模板、日志
  Absentia.Interop/    Win32 P/Invoke
  Absentia.Core.Tests/ 32 个单元测试
cp/
  AbsentiaCredentialProvider/  C++ COM 凭据提供程序
  cp-test/                     Overlay / Supervisor / SupervisorSvc / TpmSeal / HidPoke
  third_party/hidmaestro/      虚拟 HID 驱动 SDK
installer/             Inno Setup / NSIS 脚本
tools/                 运维脚本（注册 CP、修服务、TPM 封装等）
assets/                图标与 README 素材
```

## 🧱 从源码构建

- **.NET SDK 11**（`global.json` 固定 `11.0.100`；目标框架 `net10.0-windows` / `net10.0-windows10.0.26100.0`）
- C++ 侧（Credential Provider、Overlay、SupervisorSvc、HidPoke）用 MSBuild 单独构建，产物输出到 `artifacts/cp`、`artifacts/cp-test`
- ONNX 模型不入库，先跑 `pwsh -File models/download-models.ps1` 下载 YuNet / SFace

```powershell
dotnet build Absentia.slnx -c Release
dotnet test  src/Absentia.Core.Tests/Absentia.Core.Tests.csproj
```

发布与打包的实际参数见 [.github/workflows/release.yml](.github/workflows/release.yml)（CI 用 NSIS）与 [installer/absentia.iss](installer/absentia.iss)（Inno Setup，本地用）。

## ⭐ Star History

<p align="center">
  <a href="https://star-history.com/#Dynesshely/Absentia&Date">
    <img src="https://api.star-history.com/svg?repos=Dynesshely/Absentia&type=Date&theme=dark" alt="Star History Chart" width="760">
  </a>
</p>

<a id="license" name="license"></a>

## 📄 许可

**本项目代码：[Apache License 2.0](./LICENSE)** —— 允许商用、修改、再分发；附带明示专利授权与专利报复条款。

完整第三方依赖清单（含 libvlc 的 LGPL 义务说明）见 [THIRD-PARTY-NOTICES.md](./THIRD-PARTY-NOTICES.md)，LGPL 全文见 [licenses/LGPL-2.1.txt](./licenses/LGPL-2.1.txt)。

### 第三方依赖

| 依赖 | 用途 | 许可 | 分发形态 |
| :--- | :--- | :--- | :--- |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) + `.runtime.win` 4.13.0 | 人脸检测 / 识别 | Apache-2.0 | NuGet，随程序分发 |
| YuNet `face_detection_yunet_2023mar.onnx` | 人脸检测模型 | MIT | 随构建输出到 `models/` |
| SFace `face_recognition_sface_2021dec.onnx` | 人脸识别模型 | Apache-2.0 | 随构建输出到 `models/` |
| [libvlc](https://www.videolan.org/vlc/libvlc.html)（VideoLAN.LibVLC.Windows 3.0.24） | 视频壁纸解码 | LGPL-2.1-or-later | 独立文件 `libvlc/win-x64/`，用户可替换 |
| LibVLCSharp / LibVLCSharp.WPF 3.10.2 | libvlc 的 .NET 绑定 | LGPL-2.1-or-later | NuGet，托管 DLL |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 2.4.2 | 驱动级虚拟鼠标（安全桌面点击） | MIT（内含 usbip-win2，BSD-2-Clause） | `cp/third_party/hidmaestro/` |
| [nlohmann/json](https://github.com/nlohmann/json) 3.11.3 | CP 侧 JSON 解析（header-only） | MIT | `cp/third_party/nlohmann/` |
| System.Security.Cryptography.ProtectedData 9.0.0 | 数据保护 API 绑定 | MIT | NuGet |
| [Inno Setup](https://jrsoftware.org/isinfo.php) | 安装器（本地构建） | Inno Setup License | 仅构建工具，不随产品分发 |
| [NSIS](https://nsis.sourceforge.io/) | 安装器（CI 构建） | zlib/libpng（LZMA 模块 CPL-1.0） | 仅构建工具，不随产品分发 |

> **libvlc 的 LGPL-2.1 义务**：以动态库方式使用，且安装包里它始终是独立可替换文件（`libvlc/win-x64/`，不塞进单文件），因此允许闭源分发；但分发时要随包提供 LGPL-2.1 许可文本与获取 libvlc 源码的方式（[VideoLAN 源码下载](https://www.videolan.org/vlc/download-sources.html)），并允许用户替换该库。

> 测试期依赖（xunit / coverlet / Microsoft.NET.Test.Sdk）不随产品分发，不在上述清单内。

---

<p align="center"><sub>Absentia · 拉丁语「缺席」 · 用摄像头的在场感知，换一次不漏锁的离开</sub></p>
