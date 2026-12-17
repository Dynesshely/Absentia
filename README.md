<div align="center">
  <a href="https://github.com/Dynesshely/Absentia"><img src="assets/readme/banner.svg" alt="Absentia — Face-presence auto-lock for Windows"></a>
</div>

<p align="center">
  <b>在场即守护，缺席即锁屏。</b><br>
  <sub>用摄像头判断你是否在电脑前：离开就锁屏，回来就解锁。 · Face-presence auto-lock for Windows 10 / 11</sub>
</p>

<!-- languages:start · node scripts/lang-bar.mjs -->
<p align="center">
  <a href="README.md"><picture><source media="(prefers-color-scheme: dark)" srcset="assets/readme/languages/zh-CN-active-dark.svg"><img src="assets/readme/languages/zh-CN-active-light.svg" alt="简体中文" height="32"></picture></a>
  <a href="readme/README.en-US.md"><picture><source media="(prefers-color-scheme: dark)" srcset="assets/readme/languages/en-US-inactive-dark.svg"><img src="assets/readme/languages/en-US-inactive-light.svg" alt="English" height="32"></picture></a>
  <a href="readme/README.ja-JP.md"><picture><source media="(prefers-color-scheme: dark)" srcset="assets/readme/languages/ja-JP-inactive-dark.svg"><img src="assets/readme/languages/ja-JP-inactive-light.svg" alt="日本語" height="32"></picture></a>
  <a href="readme/README.ko-KR.md"><picture><source media="(prefers-color-scheme: dark)" srcset="assets/readme/languages/ko-KR-inactive-dark.svg"><img src="assets/readme/languages/ko-KR-inactive-light.svg" alt="한국어" height="32"></picture></a>
  <br>
  <a href="readme/README.es-ES.md"><picture><source media="(prefers-color-scheme: dark)" srcset="assets/readme/languages/es-ES-inactive-dark.svg"><img src="assets/readme/languages/es-ES-inactive-light.svg" alt="Español" height="32"></picture></a>
  <a href="readme/README.fr-FR.md"><picture><source media="(prefers-color-scheme: dark)" srcset="assets/readme/languages/fr-FR-inactive-dark.svg"><img src="assets/readme/languages/fr-FR-inactive-light.svg" alt="Français" height="32"></picture></a>
  <a href="readme/README.de-DE.md"><picture><source media="(prefers-color-scheme: dark)" srcset="assets/readme/languages/de-DE-inactive-dark.svg"><img src="assets/readme/languages/de-DE-inactive-light.svg" alt="Deutsch" height="32"></picture></a>
  <a href="readme/README.ru-RU.md"><picture><source media="(prefers-color-scheme: dark)" srcset="assets/readme/languages/ru-RU-inactive-dark.svg"><img src="assets/readme/languages/ru-RU-inactive-light.svg" alt="Русский" height="32"></picture></a>
</p>
<!-- languages:end -->

<p align="center">
  <a href="https://github.com/Dynesshely/Absentia/releases/latest"><img alt="Release" src="https://img.shields.io/github/v/release/Dynesshely/Absentia?style=flat-square&labelColor=0B0D10&color=1A1E24&label=release"></a>
  <img alt="Platform: Windows 10 / 11" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-1A1E24?style=flat-square&labelColor=0B0D10">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-1A1E24?style=flat-square&labelColor=0B0D10">
  <img alt="C# + C++" src="https://img.shields.io/badge/C%23-C%2B%2B-1A1E24?style=flat-square&labelColor=0B0D10">
  <img alt="i18n: 9 locales" src="https://img.shields.io/badge/i18n-9%20locales-1A1E24?style=flat-square&labelColor=0B0D10">
  <a href="./LICENSE"><img alt="License: Apache-2.0" src="https://img.shields.io/badge/license-Apache--2.0-E7E9EC?style=flat-square&labelColor=0B0D10&logo=opensourceinitiative&logoColor=E7E9EC"></a>
  <a href="https://github.com/Dynesshely/Absentia/actions/workflows/release.yml"><img alt="release workflow" src="https://github.com/Dynesshely/Absentia/actions/workflows/release.yml/badge.svg"></a>
</p>

<p align="center">
  <a href="#preview">界面预览</a> · <a href="#why">为什么</a> · <a href="#features">核心能力</a> · <a href="#arch">架构</a> · <a href="#install">安装</a> · <a href="#i18n">国际化</a> · <a href="#commercial">商业授权</a>
</p>

---

<a id="preview"></a>
## 界面预览

<table>
  <tr>
    <td width="50%" align="center"><img src="assets/readme/shot-settings-overview.png" alt="Absentia 设置 · 概览"><br><sub><b>设置 · 概览</b> — 状态先于设置</sub></td>
    <td width="50%" align="center"><img src="assets/readme/shot-settings-lock.png" alt="Absentia 设置 · 锁屏与遮罩"><br><sub><b>锁屏与遮罩</b> — 三种锁屏形态</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="assets/readme/shot-editor.png" alt="Absentia 锁屏布局编辑器"><br><sub><b>锁屏布局编辑器</b> — 所见即所得的遮罩画布</sub></td>
    <td width="50%" align="center"><img src="assets/readme/shot-settings-en-US.png" alt="Absentia English UI"><br><sub><b>9 个 locale</b> — 默认跟随 Windows 语言</sub></td>
  </tr>
</table>

<a id="why"></a>
## 它解决什么

不是「防贼」，是**防误触**：

- 你起身离开，猫跳上键盘踩出一堆乱码 / 误发消息
- 你忘了锁屏，回来发现屏幕被家里的孩子乱点过

所以它不做全盘加密，也不替代 Windows 登录安全策略；它做的是**在场感知 + 缺席锁屏 + 回来解锁**。

<a id="features"></a>
## 核心能力

| 能力 | 说明 |
| :--- | :--- |
| **在场检测** | 摄像头 + YuNet 检测 + SFace 识别；支持本地摄像头与网络流（`camera.url`） |
| **缺席锁屏** | 三种形态可选：轻量遮罩（不锁屏） · 系统锁屏（全屏接管） · 先遮罩稍后锁定（推荐） |
| **人脸自动解锁** | 识别到主人 → Credential Provider 自动提交 TPM 封装的密码 |
| **逃生通道** | `右Shift 右Shift Esc Esc Esc` 进系统密码登录；`Ctrl+Alt+Del` 始终可用 |
| **安全回退** | CP 只在「已封装密码 + 主人在场」时抢占锁屏；其他情况一律让位给系统密码 / PIN |
| **静默守夜 · 青瓷 UI** | 全新 WPF 界面：六组设置导航、状态卡、锁屏布局编辑器、四步引导；窗口记住位置 / 尺寸 / 上次页面，设置窗单例 |
| **多语言** | 9 个 locale，默认跟随 Windows 系统 UI 语言；安装包自带 8 种语言的安装向导 |
| **可靠性与电源** | suspend / resume 适配、锁屏超时 re-poke、崩溃恢复、全局异常安全态、CP 有界超时 |
| **锁屏背景** | 纯色 / 静态图片 / Wallpaper Engine 实时画面 / 视频；组件化布局（时钟 / 日期 / 状态 / 提示卡） |
| **凭据安全** | Windows TPM 机器密钥封装密码；只在主人在场时自动提交 |

<a id="arch"></a>
## 核心链路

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
  ├─ 按 WTS 会话状态判断锁屏 → 拉起 / 清理 Overlay，并看守 Overlay 心跳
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
  ├─ 锁屏磁贴（Glimpse 标志 + 状态文字）
  ├─ 主人在场且已封装密码时自动提交
  └─ TPM 取出密码 → CredPackAuthenticationBufferW → LsaLogonUser
```

## 关键设计决策

| 决策 | 原因 |
| :--- | :--- |
| **C# WPF 主程序** | 用户会话内的 UI、托盘、设置、人脸识别 |
| **C++ Credential Provider** | 系统登录界面必须用 COM + LSA，C# 无法直接做 |
| **Windows 服务而非计划任务** | `schtasks` 在安装器环境下静默失败（Inno 的 `Parameters` 不转义反斜杠），`sc.exe` 可靠 |
| **TPM 封装密码** | CP 需要明文密码才能构造 `KERB_INTERACTIVE_LOGON`；用 TPM machine key 加密存储，密钥不可导出 |
| **HIDMaestro 虚拟鼠标** | 安全桌面会丢弃 `SendInput` 的合成输入（用户真实交互前），只有驱动级虚拟 HID 能穿透 |
| **NativeAOT 发布 HidPoke** | 冷启动从 183 ms 降到 4 ms，锁屏响应明显更快 |

<a id="install"></a>
## 安装

从 [Releases](https://github.com/Dynesshely/Absentia/releases) 下载当前版本（`v0.7.0`）：

```text
Absentia-0.7.0-Setup.exe
```

安装器会：

1. 装到 `C:\Program Files\Absentia`
2. 以 8 种语言询问安装语言（简体中文 / English / 日本語 / 한국어 / 繁體中文 / Français / Deutsch / Español）
3. 显示许可协议页 —— 必须接受 `licenses/LICENSE-AGREEMENT.txt` 才能继续
4. 注册 Credential Provider（64 位视图）
5. 创建 `AbsentiaSupervisor` Windows 服务（开机自启）
6. 创建开始菜单 / 桌面快捷方式（Glimpse 图标）
7. 安装后 `C:\Program Files\Absentia\licenses\` 可查阅全部第三方许可全文与源码要约

首次启动会弹**引导向导**：欢迎 → 录入账户密码（TPM 封装）→ 摄像头检查 → 完成。

> [!NOTE]
> 安装需要管理员权限，并且会改动登录链路：注册 Credential Provider、安装虚拟 HID 驱动、创建 SYSTEM 服务。
> 请先在可以接受这些改动的机器上验证；卸载器会把注册表项、服务与驱动一并清掉。

<a id="i18n"></a>
## 国际化

首批支持 **9 个 locale**：`zh-CN` · `zh-Hans` · `zh-TW` · `en-US` · `ja-JP` · `ko-KR` · `fr-FR` · `de-DE` · `es-ES`。

- 默认跟随 **Windows 当前 UI 语言**；也可在「设置 → 通用 → 界面语言」中手动选择（重启 Absentia 生效）
- 安装向导支持 8 种语言，启动时由你选择；安装语言会被记住
- 全部界面文案（约 700 条）由 `src/Absentia.App/Localization/Strings/*.json` 承载

## 配置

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

<details>
<summary>调试日志位置</summary>

| 文件 | 内容 |
| :--- | :--- |
| `%LOCALAPPDATA%\Absentia\logs\*.log` | 主程序日志（状态、识别、错误） |
| `C:\ProgramData\Absentia\supervisor.log` | 服务日志（锁屏检测、overlay 生命周期） |
| `C:\ProgramData\Absentia\cp.log` | Credential Provider 日志 |
| `C:\ProgramData\Absentia\overlay.log` | Overlay 日志（窗口、点击、Z-order） |
| `C:\ProgramData\Absentia\hidpoke-lock.log` | 安全桌面点击日志 |

</details>

## 已知限制

1. **安全桌面（Winlogon）是系统保护区**：第三方窗口无法稳定压过 LogonUI。我们靠「驱动级点击 + 隐藏 LogonUI + 延迟显示 overlay」绕过，但仍需一次 HidPoke 点击才能让 LogonUI 切到凭据界面。
2. **HIDMaestro 驱动需要管理员安装一次**（自签证书，不需要测试签名模式）。
3. **TPM 绑定本机**：换机器或重装系统后需要重新封装密码。
4. **Overlay 依赖 .NET**：HidPoke 是 NativeAOT 单文件，但 HIDMaestro.Core 仍需要随包分发。

## 项目结构

```text
src/
  Absentia.App/        WPF 主程序（MVVM）+ Localization 9 locale
  Absentia.Core/       状态机、设置、模板、定位、日志
  Absentia.Interop/    Win32 P/Invoke / 托盘图标
  Absentia.Core.Tests/ 577 个单元测试
cp/
  AbsentiaCredentialProvider/  C++ COM 凭据提供程序
  cp-test/                     Overlay / Supervisor / SupervisorSvc / TpmSeal / HidPoke
  third_party/hidmaestro/      虚拟 HID 驱动 SDK
installer/             Inno Setup 脚本（8 语言消息 + LicenseFile）
licenses/              第三方许可全文 + SOURCE-OFFER / UNCONFIRMED
tools/                 构建 / 运维 / 许可校验脚本
assets/                图标与 README 素材
```

## 从源码构建

- **.NET SDK 11**（`global.json` 固定 `11.0.100`；目标框架 `net10.0-windows` / `net10.0-windows10.0.26100.0`）
- C++ 侧（Credential Provider、Overlay、SupervisorSvc、HidPoke）用 MSBuild 单独构建，产物输出到 `artifacts/cp`、`artifacts/cp-test`
- ONNX 模型不入库，先跑 `pwsh -File tools/fetch-models.ps1` 下载 YuNet / SFace

```powershell
dotnet build Absentia.slnx -c Release
dotnet test  src/Absentia.Core.Tests/Absentia.Core.Tests.csproj
```

发布与打包的实际参数见 [.github/workflows/release.yml](.github/workflows/release.yml) 与 [installer/absentia.iss](installer/absentia.iss)（Inno Setup）；本地打包前先 `pwsh -File tools/check-licenses.ps1` 校验许可文件完整。

<a id="commercial"></a>
## 商业授权与品牌定制

> [!IMPORTANT]
> **企业部署需要另行取得商业许可或额外授权。** 包括企业内部批量部署、闭源 / 商业再分发、OEM / 白牌，以及任何品牌定制用途。

Absentia 的公开源码以 [Apache License 2.0](./LICENSE) 发布，个人与开源场景可按该许可使用；上述企业场景请先取得我们的书面商业授权（以双方签署的商业授权协议为准）。

我们也提供 **品牌定制服务**：

- 产品名 / 图标 / Logo / 安装器 / 关于页的品牌化
- 预置默认策略、主题与界面语言；预置安装器语言与许可文案
- 企业内部批量部署方案、SLA、合规材料包（第三方许可清单 / SBOM）
- 按需定制功能与集成

商业授权 / 品牌定制咨询：**dynesshely@gmail.com**（请注明公司、场景与规模）

---

## Star History

<p align="center">
  <a href="https://star-history.com/#Dynesshely/Absentia&Date">
    <img src="https://api.star-history.com/svg?repos=Dynesshely/Absentia&type=Date&theme=dark" alt="Star History Chart" width="760">
  </a>
</p>

---

## 许可

**本项目代码：[Apache License 2.0](./LICENSE)** —— 允许商用、修改、再分发；附带明示专利授权与专利报复条款。

第三方依赖清单、版权声明与许可全文：

- [THIRD-PARTY-NOTICES.md](./THIRD-PARTY-NOTICES.md) —— 逐项清单与 LGPL 义务说明
- [licenses/](./licenses/) —— 完整许可原文（Apache-2.0、LGPL-2.1、MIT、BSD-2/3、.NET Runtime、WindowsDesktop、Windows SDK、OpenCV、模型等）；安装时随附到 `{app}\licenses\`（38 个文件）
- 安装协议页：[licenses/LICENSE-AGREEMENT.txt](./licenses/LICENSE-AGREEMENT.txt) —— 必须接受才能继续安装
- LGPL 源码要约：[licenses/SOURCE-OFFER.md](./licenses/SOURCE-OFFER.md)；未确认事项：[licenses/UNCONFIRMED.md](./licenses/UNCONFIRMED.md)

### 第三方依赖

| 依赖 | 用途 | 许可 | 分发形态 |
| :--- | :--- | :--- | :--- |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) + `.runtime.win` 4.13.0 | 人脸检测 / 识别 | Apache-2.0 | NuGet，随程序分发 |
| YuNet `face_detection_yunet_2023mar.onnx` | 人脸检测模型 | MIT | 随构建输出到 `models/` |
| SFace `face_recognition_sface_2021dec.onnx` | 人脸识别模型 | Apache-2.0 | 随构建输出到 `models/` |
| [libvlc](https://www.videolan.org/vlc/libvlc.html)（VideoLAN.LibVLC.Windows 3.0.24） | 视频壁纸解码 | LGPL-2.1-or-later | 独立文件 `libvlc/win-x64/`，用户可替换 |
| LibVLCSharp / LibVLCSharp.WPF 3.10.2 | libvlc 的 .NET 绑定 | LGPL-2.1-or-later | NuGet，托管 DLL |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 2.4.2 | 驱动级虚拟鼠标（安全桌面点击） | MIT（内含 usbip-win2 BSD-2-Clause、DsHidMini BSD-3-Clause） | `cp/third_party/hidmaestro/` |
| [nlohmann/json](https://github.com/nlohmann/json) 3.11.3 | CP 侧 JSON 解析（header-only） | MIT | `cp/third_party/nlohmann/` |
| System.Security.Cryptography.ProtectedData 9.0.0 | 数据保护 API 绑定 | MIT | NuGet |
| .NET 10 Runtime / WindowsDesktop / Windows SDK | 自包含运行时 | MIT + .NET Library License + Windows SDK License | 随 publish 分发 |
| [Inno Setup](https://jrsoftware.org/isinfo.php) 6.7.3 | 安装器 | Inno Setup License | 仅构建工具（不随产品分发）；条款见 `licenses/Inno-Setup-License.txt` |

> **libvlc 的 LGPL-2.1 义务**：以动态库方式使用，安装包里始终是独立可替换文件（`libvlc/win-x64/`，不塞进单文件）。分发时随包提供 LGPL-2.1 许可全文与源码获取方式，并允许用户替换该库。详见 [licenses/SOURCE-OFFER.md](./licenses/SOURCE-OFFER.md) 与 [licenses/README.md](./licenses/README.md)。

> 测试期依赖（xunit / coverlet / Microsoft.NET.Test.Sdk）不随产品分发，不在上述清单内。

---

<p align="center"><sub>Absentia · 拉丁语「缺席」 · 用摄像头的在场感知，换一次不漏锁的离开</sub></p>
