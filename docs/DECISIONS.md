# 决策记录

仓库内的公开摘要。完整过程见仓库外 `.meta/dynesshely/absentia/2026-12-09-决策记录.md`。

## 产品形态

| # | 决定 |
| --- | --- |
| Q1 | 默认用自绘全屏遮罩，不用系统锁屏作常规路径 |
| Q2 | 键鼠全部阻断；escape 序列命中后**退到系统锁屏**，不是解锁 |
| Q3 | 默认做身份判定（只有主人算在场），设置中可关 |
| Q4 | 摄像头被占用时不锁屏，自绘弹窗告知 |
| Q5 | 一开始就支持多显示器 |
| Q6 | 关闭显示器为配置项，默认关 |
| Q7 | C# / WPF / net10.0-windows，复用 AwesomeTemplates 的 WPF WindowShell；App 的 TFM 带平台版本 `net10.0-windows10.0.26100.0`（截图背景要用 WinRT 的 `Windows.Graphics.Capture`，投影由 SDK 自带，不加 NuGet 包） |
| Q8 | 首版即完整发布形态（安装 / 卸载 / 自启 / 发版） |
| Q9 | escape 默认 `RightShift, RightShift, Esc, Esc, Esc`；无时长判定、无二次确认 |
| Q10 | 默认不自动转系统锁屏；可配「连续 N 次识别失败转系统锁屏」，0 = 关闭 |
| Q11 | 托盘自绘右键菜单，暂停 30 分钟 |
| Q12 | 人脸模板 DPAPI 加密存储 |

## 已知技术冲突

`BlockInput(TRUE)` 会让低级钩子收不到事件，因此**无法**在它生效期间检测 escape 序列。
主路径用低级钩子吞输入（可见、可检测）；`BlockInput` 退为可选硬模式，该模式无序列逃生。

## 待验证（M0）

- `BlockInput` 生效期间钩子是否真的收不到事件（决定硬模式能否简化）
- `LowLevelHooksTimeout` 在本机实际值，以及高负载下钩子是否被系统移除
- OpenCvSharp native 与单文件发布的兼容性

## 实现期变更

- 识别模型用 SFace（OpenCV Zoo），阈值 0.363；不使用 InsightFace 权重（非商用）。
- OpenCvSharp 4.13 只提供 `FaceDetectorYN`，`FaceRecognizerSF` 与 `SetInputSize` 缺失，
  因此五点对齐与特征提取在 `SFaceRecognizer` 里自行实现，检测输入尺寸在启动时固定。

- 锁屏的动态壁纸不让 overlay 自己抓屏：Absentia 抓帧 → 命名管道 → SupervisorSvc 转存
  `Global\AbsentiaWeFrame` → overlay 读共享内存绘制（普通用户建不出 Global 对象，
  本机实测 win32=5；Local 对象又跨会话不可见）。见 `docs/LOCKSCREEN-BACKGROUND.md`。

## 运行模型（2026-12-21）

- **输入许可与在场状态分离。** SupervisorSvc 独占 `Global\AbsentiaInputGate` 的
  `lease`；Overlay/HidPoke 只读校验。present、解锁 barrier、episode 结束都先撤销 lease。
  详细协议见 `docs/RUNTIME-COORDINATION.md`。
- **每次点击一个 KILL_ON_JOB_CLOSE 作业。** Overlay 不再把 HidPoke 子进程留在后台：
  超时/撤销/被终止都会连带杀掉子进程，旧 token 也点不动新 episode。
- **SHOWN 不是「可以解锁」的同义词。** CP 提交前还要 `UNLOCK_PREPARE`，服务等到
  `inFlightLease==0` 且最后一次点击静默 200ms 才回 `READY`；等不到就硬停 Overlay。
- **present 可撤销。** 锁屏期间主人离开时 App 上报 absent，避免旧 present 在 90s
  新鲜期内继续被 CP 当作解锁依据。

## 主程序生命周期（2026-12-27）

- **主程序不活就没有锁屏 UI。** App 每秒发 ABS 心跳，Supervisor 5 秒收不到就判 offline；
  `BYE` 在正常退出时立即触发同一路径。WatchThread 不再拉起 Overlay，已有 episode 被结束、
  Overlay 被停止、InputGate 关闭。
- **CP 退出 = 撤下凭据。** CP 是 LogonUI 加载的 DLL，不能自行结束进程；收到 `appAlive=0`
  后 `GetCredentialCount` 返回 0 条凭据（Absentia 磁贴消失），`GetSerialization` 拒绝提交，
  watcher 仍保留以感知 App 回来。`QUERY` 第 5 段 `appAlive` 是判据，旧的 90s present 新鲜期
  不再能覆盖 App 已退出的事实。

## 打包注意（踩过的坑）

- `installer/absentia.nsi` **必须带 UTF-8 BOM**，否则 `makensis` 报 `Bad text encoding` 并中止。
  编辑工具写回时容易吞掉 BOM，保存后应确认首字节是 `EF BB BF`。
- `File /r` 必须用递归形式，否则 `models/` 子目录不会打进安装包。
- 单文件发布依赖 `IncludeNativeLibrariesForSelfExtract`，OpenCvSharp 的 native 才能在运行时解压可用。
