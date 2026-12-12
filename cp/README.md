# cp/ —— Winlogon 接管实验与组件

这个目录存放「Credential Provider + Winlogon 桌面 overlay」这条技术路线的组件与验证工具。
**它们目前是实验形态**，尚未并入主线（主线是 Absentia.App 里的普通桌面遮罩）。

## 目录

| 路径 | 说明 |
| --- | --- |
| `AbsentiaCredentialProvider/` | C++ COM 凭据提供者。注册后锁屏会多一个磁贴；在 supervisor 状态为 present 时 TPM 解密账户密码并构造 `KERB_INTERACTIVE_LOGON` 提交。**当前 LSA 仍返回 0xC000006D，自动解锁未通**；失败时回退密码登录。 |
| `cp-test/Overlay` | 全屏 UI 进程，由 supervisor 用 winlogon token 放进 `WinSta0\\Winlogon` 桌面，盖住 LogonUI。内置低级键盘钩子：吞键 + `右Shift 右Shift Esc Esc Esc` 关闭。背景支持纯色 / 静态图片 / **Wallpaper Engine 实时帧**（读 `Global\AbsentiaWeFrame`）。 |
| `cp-test/WeFrameShared.h` | Overlay 与 SupervisorSvc 共用的帧通道协议（48 字节包头 + 128 字节共享内存头 + seqlock 读写helper，字段偏移有 `static_assert`）。 |
| `cp-test/WeFrameFeed` | 帧通道测试喂帧器（C#，引用 Absentia.Core 的协议）：按协议往管道里写合成画面并打印每帧 FNV，用于验证「管道 → 服务 → 共享内存 → 读取端」像素是否原样。 |
| `cp-test/Supervisor` | 提权启动器：枚举所有会话的 winlogon，为每个会话起一个 overlay（argv 除路径外原样透传，可用来把 `--probe-weframe` 探针拉进安全桌面）。 |
| `cp-test/SupervisorSvc` | SYSTEM 常驻状态中枢。命名管道 `\\.\pipe\AbsentiaState`，协议 `ABS|state|sim` / `QUERY` / `WEFRAME`；同时建 `Global\AbsentiaWeFrame` 并跑帧管道服务端（见上）。 |
| `cp-test/TpmSeal` | TPM 封装验证工具（machine key 加解密）。 |
| `cp-test/LsaTest` | LsaLogonUser 格式隔离验证工具。 |

## 已验证的事实

- CP 能被 LogonUI 加载（`DllGetClassObject → SetUsageScenario → GetCredentialCount`）
- overlay 能进 Winlogon 桌面并置顶（Z-order 上只有不可见 IME）
- 安全桌面上 `BitBlt(GetDC(NULL))` 截不到内容，必须用 `PrintWindow(PW_RENDERFULLCONTENT)`
- TPM machine key 跨身份可用（管理员加密 → SYSTEM 解密）
- overlay 的锁屏布局来自 settings.json 的 `lockScreen` 段，与 WPF 遮罩共用（组件化之后）。
  背景组件（`kind: background`）支持纯色 / 静态图片 / Wallpaper Engine 实时帧（见下）
- **Wallpaper Engine 帧能送到 overlay**：Absentia（用户会话）→ 命名管道 → SupervisorSvc（SYSTEM）
  → `Global\AbsentiaWeFrame` → Overlay 的 `PaintBackground`。协议、像素校验、3 秒超时
  退回纯色都已实测；连真机的 session 0 服务 → 安全桌面这一段需要管理员装新服务
  （`tools/verify-weframe.ps1 -Install / -CrossSession`）。细节见 `docs/LOCKSCREEN-BACKGROUND.md`
- CP 的 `GetSerialization` 序列化格式已被隔离测试证明正确

## 未完成

- LogonUI 调用 `LsaLogonUser` 的 LogonType 与 CP 自测不一致，自动解锁仍失败（0xC000006D / 0xC00000E5）
- 进一步排查需要 inline hook sspicli/sechost 的导出
- 锁屏推帧的真机联调：需要管理员把新版 `SupervisorSvc.exe` / `Overlay.exe` 装进
  `C:\Program Files\Absentia\cp`（`tools/verify-weframe.ps1 -Install`）后跑 `-CrossSession`

## 构建注意（本机实测）

- 本机是 **VS 2026（18.x）Enterprise** + 工具集 `v143`（14.44）：
  `C:\Program Files\Microsoft Visual Studio\18\Enterprise\MSBuild\Current\Bin\MSBuild.exe`。
  先 `call ...\Common7\Tools\VsDevCmd.bat -arch=x64 -host_arch=x64 -no_logo` 把 `CL.exe` 放进 PATH，
  直接调 MSBuild 会报 `TRK0005: 未能找到: "CL.exe"`。
  （另一个坑：VS2026 的 v145 工具集能编译但链接缺 `OLDNAMES.lib`。）
- **编译前必须清掉代理环境变量**：本机同时存在 `HTTP_PROXY` 与 `http_proxy`（大小写两份），
  `MSBuild` 的 `CL` 任务在枚举环境时会抛
  `MSB6001: CL.exe 的命令行开关无效 … 已添加项，字典中的关键字:"HTTP_PROXY"`。
  用 `cmd` 先 `set http_proxy=` / `set HTTP_PROXY=`（四个都要）再调 `MSBuild.exe` 即可，
  这不是工具集损坏。

```bat
set http_proxy=
set HTTP_PROXY=
set https_proxy=
set HTTPS_PROXY=
call "C:\Program Files\Microsoft Visual Studio\18\Enterprise\Common7\Tools\VsDevCmd.bat" -arch=x64 -host_arch=x64 -no_logo
"C:\Program Files\Microsoft Visual Studio\18\Enterprise\MSBuild\Current\Bin\MSBuild.exe" ^
  Overlay.vcxproj /p:Configuration=Release /p:Platform=x64 /m:2
```

## 安全说明

- 任何一步失败都会回退到密码磁贴，不会锁死账户
- 卸载：`tools\unregister-cp.ps1`（管理员）
- 帧通道的共享内存只授予读权限（SYSTEM / 管理员 / 交互用户），写只在本服务进程内
