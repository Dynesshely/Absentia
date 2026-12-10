# Absentia

人脸在场检测锁屏器 —— 主人离开工位时遮蔽桌面并隔离键鼠，回来时自动恢复。

## 状态

**v0.1 工程骨架**（M0 未开始）。技术方案与决策记录在仓库外的 `.meta/dynesshely/absentia/`（不入库）。

## 结构

```
src/Absentia.App      WPF 外壳：托盘、遮罩、通知、设置窗口
src/Absentia.Core     纯逻辑：状态机 / escape 序列匹配 / 配置模型（不引用 WPF，可单测）
src/Absentia.Interop  Win32 互操作（所有 DllImport 集中于此）
```

窗口壳（`Chrome/` + `Themes/`）复用自 `D:/Projects/Dynesshely/AwesomeTemplates/Wpf/WindowShell`，
只用于设置窗口与注册向导；全屏遮罩与通知弹窗不用壳。

## 构建

```powershell
dotnet build -c Release -m:2
dotnet run --project src/Absentia.App
```

## 网络摄像头（调试/远程验证用）

`camera.url` 非空时忽略 `camera.index`，改用 OpenCV FFMPEG 后端打开流：

```json
{ "camera": { "index": 0, "url": "http://10.0.30.81:56800/stream", "captureIntervalMs": 500 } }
```

宿主侧 MJPEG 服务在 `D:\Projects\Special\Reverse\GroupyReverse\tools\camera-share\`（属于 Reverse Lab 项目）。
用它可以在没有摄像头的虚拟机里验证完整流程。

## 测试

```powershell
dotnet test src/Absentia.Core.Tests/Absentia.Core.Tests.csproj -m:2
```

覆盖 escape 序列匹配、人脸相似度、按键名解析、在/缺席状态机（32 个用例，纯逻辑、不碰摄像头）。

## 日志分析

```powershell
pwsh -File tools/analyze-log.ps1 -Days 1
```

统计锁定次数、每次缺席时长，并标出「5 秒内就恢复」的疑似误锁。

## 关键约定

| 约定 | 原因 |
| --- | --- |
| 键鼠活动**不作为**在场证据 | 否则猫踩键盘等于一直有人，永不锁屏 |
| escape 序列默认 `2×RightShift → 3×Esc` → 撤遮罩 + 系统锁屏 | 人脸永远认不出时也能回到真安全边界 |
| 摄像头不可用时**宁可不锁** | 摄像头坏掉不能变成「永远锁屏」 |
| 钩子回调内零分配、零 IO | 低级钩子有 ~300ms 超时，超时即漏输入 |
| 帧不落盘、不出网，只存 DPAPI 加密的特征向量 | 隐私 |

## 非商业

人脸识别权重（InsightFace）仅限非商业研究用途，本项目定位个人自用工具，不随产品分发。

## 许可

私有项目，未授权分发。
