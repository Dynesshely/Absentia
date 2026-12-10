# cp/ —— Winlogon 接管实验与组件

这个目录存放「Credential Provider + Winlogon 桌面 overlay」这条技术路线的组件与验证工具。
**它们目前是实验形态**，尚未并入主线（主线是 Absentia.App 里的普通桌面遮罩）。

## 目录

| 路径 | 说明 |
| --- | --- |
| `AbsentiaCredentialProvider/` | C++ COM 凭据提供者。注册后锁屏会多一个磁贴；在 supervisor 状态为 present 时 TPM 解密账户密码并构造 `KERB_INTERACTIVE_LOGON` 提交。**当前 LSA 仍返回 0xC000006D，自动解锁未通**；失败时回退密码登录。 |
| `cp-test/Overlay` | 全屏 UI 进程，由 supervisor 用 winlogon token 放进 `WinSta0\\Winlogon` 桌面，盖住 LogonUI。内置低级键盘钩子：吞键 + `右Shift 右Shift Esc Esc Esc` 关闭。 |
| `cp-test/Supervisor` | 提权启动器：枚举所有会话的 winlogon，为每个会话起一个 overlay。 |
| `cp-test/SupervisorSvc` | SYSTEM 常驻状态中枢，命名管道 `\\.\pipe\AbsentiaState`，协议 `ABS|state|sim` / `QUERY`。 |
| `cp-test/TpmSeal` | TPM 封装验证工具（machine key 加解密）。 |
| `cp-test/LsaTest` | LsaLogonUser 格式隔离验证工具。 |

## 已验证的事实

- CP 能被 LogonUI 加载（`DllGetClassObject → SetUsageScenario → GetCredentialCount`）
- overlay 能进 Winlogon 桌面并置顶（Z-order 上只有不可见 IME）
- 安全桌面上 `BitBlt(GetDC(NULL))` 截不到内容，必须用 `PrintWindow(PW_RENDERFULLCONTENT)`
- TPM machine key 跨身份可用（管理员加密 → SYSTEM 解密）
- CP 的 `GetSerialization` 序列化格式已被隔离测试证明正确

## 未完成

- LogonUI 调用 `LsaLogonUser` 的 LogonType 与 CP 自测不一致，自动解锁仍失败（0xC000006D / 0xC00000E5）
- 进一步排查需要 inline hook sspicli/sechost 的导出

## 安全说明

- 任何一步失败都会回退到密码磁贴，不会锁死账户
- 卸载：`tools\unregister-cp.ps1`（管理员）
