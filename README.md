# Absentia

> 拉丁语 "absentia"（缺席）。用摄像头判断你是否在电脑前，离开就锁屏，回来就解锁。

**版本：v0.5.0**

## 它解决什么

不是"防贼"，是**防误触**：

- 你起身离开，猫跳上键盘踩出一堆乱码 / 误发消息
- 你忘了锁屏，回来发现屏幕被家里的孩子乱点过

所以它不做全盘加密，也不替代 Windows 登录安全策略；它做的是**在场感知 + 缺席锁屏 + 回来解锁**。

## 核心链路

```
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

## 关键设计决策

| 决策 | 原因 |
| --- | --- |
| **C# WPF 主程序** | 用户会话内的 UI、托盘、设置、人脸识别 |
| **C++ Credential Provider** | 系统登录界面必须用 COM + LSA，C# 无法直接做 |
| **Windows 服务而非计划任务** | `schtasks` 在安装器环境下静默失败（Inno 的 `Parameters` 不转义反斜杠），`sc.exe` 可靠 |
| **TPM 封装密码** | CP 需要明文密码才能构造 `KERB_INTERACTIVE_LOGON`；用 TPM machine key 加密存储，密钥不可导出 |
| **HIDMaestro 虚拟鼠标** | 安全桌面会丢弃 `SendInput` 的合成输入（用户真实交互前），只有驱动级虚拟 HID 能穿透 |
| **NativeAOT 发布 HidPoke** | 冷启动从 183ms 降到 4ms，锁屏响应明显更快 |

## 功能

- **在场检测**：摄像头 + YuNet + SFace，支持本地摄像头与网络流（`camera.url`）
- **缺席锁屏**：三种形态可选
  - 轻量遮罩（不锁屏）
  - 系统锁屏（全屏接管）
  - 先遮罩稍后锁定（推荐）
- **人脸自动解锁**：识别到主人 → CP 自动提交 TPM 封装的密码
- **逃生通道**：`右Shift 右Shift Esc Esc Esc` 进系统密码登录；`Ctrl+Alt+Del` 始终可用
- **安全回退**：CP 只在"已封装密码 + 主人在场"时抢占锁屏；其他情况一律让位给系统密码/PIN

## 安装

```
Absentia-0.5.0-Setup.exe
```

安装器会：

1. 装到 `C:\Program Files\Absentia`
2. 注册 Credential Provider（64 位视图）
3. 创建 `AbsentiaSupervisor` Windows 服务（开机自启）
4. 创建开始菜单 / 桌面快捷方式

首次启动会弹**引导向导**：欢迎 → 录入账户密码（TPM 封装）→ 摄像头检查 → 完成。

## 配置

`%LOCALAPPDATA%\Absentia\settings.json`

主要项：

```json
{
  "camera": { "index": 0, "url": null },
  "detection": { "leaveTimeoutSec": 10, "returnGraceSec": 1.5 },
  "identity": { "enabled": true, "threshold": 0.363 },
  "lock": {
    "mode": "topmostThenOverlay",
    "overlaySwitchSec": 8,
    "escapeSequence": ["RightShift","RightShift","Esc","Esc","Esc"],
    "hidMouseProfile": "logitech-g502-hero"
  }
}
```

## 调试

| 文件 | 内容 |
| --- | --- |
| `%LOCALAPPDATA%\Absentia\logs\*.log` | 主程序日志（状态、识别、错误） |
| `C:\ProgramData\Absentia\supervisor.log` | 服务日志（锁屏检测、overlay 生命周期） |
| `C:\ProgramData\Absentia\cp.log` | Credential Provider 日志 |
| `C:\ProgramData\Absentia\overlay.log` | Overlay 日志（窗口、点击、Z-order） |
| `C:\ProgramData\Absentia\hidpoke-lock.log` | 安全桌面点击日志 |

## 已知限制

1. **安全桌面（Winlogon）是系统保护区**：第三方窗口无法稳定压过 LogonUI。我们靠"驱动级点击 + 隐藏 LogonUI + 延迟显示 overlay"绕过，但仍需一次 HidPoke 点击才能让 LogonUI 切到凭据界面。
2. **HIDMaestro 驱动需要管理员安装一次**（自签证书，不需要测试签名模式）。
3. **TPM 绑定本机**：换机器或重装系统后需要重新封装密码。
4. **Overlay 依赖 .NET**：HidPoke 是 NativeAOT 单文件，但 HIDMaestro.Core 仍需要随包分发。

## 项目结构

```
src/
  Absentia.App/        WPF 主程序（MVVM）
  Absentia.Core/       状态机、设置、模板、日志
  Absentia.Interop/    Win32 P/Invoke
  Absentia.Core.Tests/ 32 个单元测试
cp/
  AbsentiaCredentialProvider/  C++ COM 凭据提供程序
  cp-test/                     Overlay / Supervisor / SupervisorSvc / TpmSeal / HidPoke
  third_party/hidmaestro/      虚拟 HID 驱动 SDK
installer/             Inno Setup 脚本
tools/                 运维脚本（注册 CP、修服务、TPM 封装等）
assets/                图标资源
```

## 许可

本项目代码：待定。
第三方依赖：OpenCvSharp（Apache-2.0）、YuNet/SFace 模型（MIT）、HIDMaestro（MIT）、Inno Setup（修改版 BSD）。
