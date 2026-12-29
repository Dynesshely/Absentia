# cp/third_party —— 第三方虚拟输入（HID）库

本目录只放**原样引入**的第三方二进制与头文件，不做本地修改。

---

## hidmaestro/ —— 采用（安全桌面点击的主力方案）

| 项 | 值 |
|---|---|
| 来源 | https://github.com/hifihedgehog/HIDMaestro ，Release `v2.4.5`（`HIDMaestro-v2.4.5.zip`，2026-12-30 取） |
| 许可证 | MIT（见 `LICENSE`，随包附 `THIRD-PARTY-NOTICES.txt`） |
| `HIDMaestro.Core.dll` SHA256 | `C6D26CDD10A7B5D282EE5EDCE79E9B20DD6820F236C52DAF6A9CD95CC6A01CC1`（5,231,104 字节） |
| 运行时依赖 | .NET 10（`Microsoft.NETCore.App 10.0.x`）；本机已装 10.0.13 / 10.0.15 |

文件说明：

- `HIDMaestro.Core.dll` —— SDK 本体，AnyCPU，**内嵌 x64 的 UMDF2 驱动 payload**（安装时释放、用本机自签名证书签名、再装进 DriverStore）。
- `VENDOR-README.md` —— 上游 README 原件（命中文档很多，按需查）。
- `LICENSE` / `THIRD-PARTY-NOTICES.txt` —— 上游许可与第三方声明。

驱动落地情况（2.4.2 时本机实测；2.4.5 的驱动 payload 随 DLL 更新，需安装/升级后生效）：

- 发布名 `oem79.inf`（`hidmaestro.inf`，HIDClass）+ `oem80.inf`（`hidmaestro_xusb.inf`，System）
- 签名者 `CN=HIDMaestroTestCert`，证书自动装进 `LocalMachine\Root` 与 `LocalMachine\TrustedPublisher`（有效期 10 年）
- **不需要** `testsigning`、**不需要**重启（用户模式驱动，HVCI/VBS 开着也照装）
- 需要**管理员**：SDK 用 `\\.\pipe\ProtectedPrefix\Administrators\HIDMaestro.Owner.*` 做机器级所有权声明，非提权进程会直接抛 `UnauthorizedAccessException`

使用方式见 `cp/cp-test/HidPoke/`：

```text
HidPoke.exe install         # 首次：创建证书、签名并安装驱动（管理员）
HidPoke.exe serve --pipe=<name>  # 常驻点击服务（Overlay 每个锁屏 episode 启动一次）
HidPoke.exe click           # 手动：光标移到屏幕中心并左键单击
HidPoke.exe verify          # 普通桌面自检
HidPoke.exe waitlock 120    # 等锁屏出现后，在安全桌面上点一下
```

卸载：上游 release 里带 `HIDMaestroUninstall.exe`，或调 SDK 的 `HMContext.RemoveAllVirtualControllers(HMCleanupScope.Everything, preserveInstall: false)`。

---

## interception/ —— 未采用（仅留档，勿接入）

| 项 | 值 |
|---|---|
| 来源 | https://github.com/oblitum/Interception ，Release `v1.0.1`（`Interception.zip`） |
| 包 SHA256 | `AD038963D6413055765128B0B931F6E765147C9916DBA79E65D872B261F9AF10` |
| 许可证 | 包内为 **LGPL-3.0（非商业）/ 商业授权** 两条路线（`licenses/`），**不是 MIT**——与最初的任务描述不一致，采用前需核对 |

内容：`include/interception.h`、`lib/interception.lib`、`bin/interception.dll`（x64/x86）、`installer/install-interception.exe`。

**为什么放弃**：

1. `install-interception.exe /install` 不是装一个独立驱动，而是**直接覆盖系统的**
   `C:\Windows\System32\drivers\keyboard.sys` 与 `mouse.sys`（键盘/鼠标类上过滤驱动），
   并把 `keyboard` / `mouse` 写进 `Control\Class\{4d36e96b…}\UpperFilters` 与 `{4d36e96f…}\UpperFilters`。
2. 该驱动是 2012 年 GlobalSign 的 legacy（非微软 WHQL/attestation）签名，本机 VBS/HVCI 与
   易受攻击驱动黑名单均开启，**重启后极可能加载失败**；而过滤器加载失败会连带键盘/鼠标设备起不来。
3. 生效必须重启，成本与风险都不划算。

本机实测结果为 `Interception successfully installed. You must reboot for it to take effect.`，
随后已**完整回滚**（删两个 `.sys`、删两个服务键、UpperFilters 还原为 `kbdclass` / `mouclass`）。
事故记录见 `.meta/special/incidents/2026-12-11-interception-driver-replace.md`（工作区 `.meta`，不入库）。
