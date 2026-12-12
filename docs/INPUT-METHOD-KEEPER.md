# 输入法 / 键盘布局保持（锁屏前记录，解锁后恢复）

**症状**：每次锁屏再解锁后，键盘布局与输入法都会变回纯英文（中文输入法被关掉，或 HKL 变成系统默认的 en-US）。

**做法**：锁屏动作发生之前把「当前前台线程的 HKL + 本进程线程的 HKL + IME 开关状态」记录下来，
解锁后（等前台窗口从 LogonUI / LockApp 回来）做**一次**恢复。不改系统默认输入语言、不改注册表、
不做周期性重刷。

## 记录什么、从哪来

| 字段（input-state.json） | 来源 API | 说明 |
|---|---|---|
| `foregroundHkl` / `foregroundKlid` | `GetForegroundWindow` → `GetWindowThreadProcessId` → `GetKeyboardLayout(threadId)` | 用户锁屏那一刻前台窗口的键盘布局（真正要恢复的那个） |
| `threadHkl` / `threadKlid` | `GetKeyboardLayout(0)`、`GetKeyboardLayoutName` | Absentia 自己 UI 线程的布局；`GetKeyboardLayoutName` 返回的是权威 KLID（可能被归一成 `00000804` 形式） |
| `imeOpen` / `imeContextAvailable` | `ImmGetContext(hwnd)` → `ImmGetOpenStatus(himc)` | 「中文 / 英文」开关状态。TSF-only 的 App 没有 IMM 上下文，此时 `imeContextAvailable = false` |
| `installedKlids` | `GetKeyboardLayoutList` | 锁屏瞬间系统已安装的布局，用于判断解锁后记录值是否还在 |
| `foregroundProcessId` / `foregroundProcessName` | `GetWindowThreadProcessId` + `Process.GetProcessById` | 纯日志排查用：能看出记录时前台是不是已经变成 LogonUI 了 |
| `reason` / `capturedAtUtc` | — | 采集原因（系统锁屏事件 / 主动锁屏前）与时间 |

持久化位置：`%LOCALAPPDATA%\Absentia\input-state.json`（运行时状态，**不**放进 settings.json）。

## 恢复的多路兜底

按顺序执行，任何一步失败都只记日志、继续下一步：

1. **重新加载被卸载的布局**：记录的 HKL 已不在 `GetKeyboardLayoutList` 里时，
   先按候选 KLID 依次 `LoadKeyboardLayout(klid, KLF_ACTIVATE)`。
   候选顺序 = 记录值完整 8 位十六进制 → LANGID 归一形式（如 `00000804`），实测两者并不总相同。
2. **同语言降级**：HKL 不在列表但同 LANGID 的布局还在（例如 `08040804` 被换成 `00000804`），
   直接用已安装的同语言布局，而不是塞一个不存在的 HKL。
3. **本进程线程**：`ActivateKeyboardLayout(hkl, KLF_SETFORPROCESS)`（只影响当前线程）。
4. **跨进程切语言**：`PostMessage(前台窗口, WM_INPUTLANGCHANGEREQUEST, 0, hkl)`。
   这是让前台窗口换输入语言的标准做法；Absentia 是 asInvoker 进程，
   前台若是更高完整性级别的窗口会被 UIPI 拦下（会记 WARN 日志）。
5. **IME 开关**：记录时 `imeOpen = true` 的话，等 150ms（语言切换是异步消息）再
   `ImmSetOpenStatus(context, true)` 切回中文。

## 集成点（AppHost）

| 时机 | 调用 |
|---|---|
| `LockScreenMode.WinlogonOverlay` 分支，`LockWorkStation()` 之前 | `SnapshotInputState("进入 Winlogon overlay 前")` |
| Topmost 遮罩升级系统锁屏之前 | `SnapshotInputState("Topmost 升级系统锁屏前")` |
| 离开超时升级系统锁屏之前 | `SnapshotInputState("离开超时升级系统锁屏前")` |
| 人脸识别失败转系统锁屏之前 | `SnapshotInputState("识别失败转系统锁屏前")` |
| `SystemEvents.SessionSwitch` → `SessionLock` | `_imeKeeper.Snapshot("系统锁屏事件", 30s)`（30 秒内已有快照且前台已是锁屏界面时沿用旧快照） |
| `SystemEvents.SessionSwitch` → `SessionUnlock` | `StartInputStateRestore()` → `RestoreAsync`（可取消，退出/再次锁屏时取消） |

会话事件沿用已有的 `SystemEvents.SessionSwitch` 订阅，没有新增 WTS 注册。

## 时机处理

- 解锁事件触发时前台往往还是 `LogonUI` / `LockApp`，立刻投递语言切换没有意义：
  先等 **400ms**，之后每 **250ms** 复查前台窗口，最多 5 次（约 1.65s 上限）。
- 复查只判断「前台是否已经回到真实应用」，**不会**重复执行恢复；确认后一次性恢复。
- 恢复只做一次，没有周期性重刷 —— 用户解锁后手动切输入法不会被扳回去。

## 手动验证

前提：Windows 上装了至少两个输入法（如「英语（美国）」+「微软拼音」），Absentia 正在运行。

1. **准备**：把输入法切到**微软拼音**，并在任一可输入窗口（记事本）里确认状态栏是「中」。
2. **记录**：`Win+L` 锁屏。打开 `%LOCALAPPDATA%\Absentia\logs\<今天>.log`，应能看到：
   ```
   [INFO] 已记录输入法状态（系统锁屏事件）：前台 notepad HKL=0x08040804（08040804），本线程 HKL=0x04090409（04090409），IME=中文，已安装布局 3 个 → C:\Users\<你>\AppData\Local\Absentia\input-state.json
   ```
   同目录 `input-state.json` 的 `imeOpen` 应为 `true`，`foregroundKlid` 是中文布局。
3. **解锁**：输入密码解锁。日志里应依次出现：
   ```
   [INFO] 输入法恢复：使用本次进程内存中的快照（系统锁屏事件，12-12 12:53:07）
   [INFO] 输入法恢复：记录布局 0x08040804 仍在已安装列表
   [INFO] 已激活本线程键盘布局 0x08040804（08040804）
   [INFO] 已向前台窗口（notepad）投递 WM_INPUTLANGCHANGEREQUEST → 0x08040804（08040804，匹配方式 完全一致）
   [INFO] IME 恢复：已把前台输入法切回打开（中文）状态
   ```
4. **看结果**：任选其一确认
   - 任务栏输入法指示器回到中文；或
   - 记事本里输入 `nihao` 出现候选词（说明是中文输入法，而不是英文直出）。
5. **反向验证（中文 → 英文）**：把输入法切成英文 → 锁屏 → 解锁，应保持英文
   （日志第三条会变成 `IME=英文`，不会强行切中文）。
6. **不打扰用户后续切换**：解锁后立刻手动切到另一个输入法，等 10 秒以上，不应被 Absentia 扳回去
   （日志里也不应出现新的恢复记录）。
7. **兜底路径（可选）**：锁屏期间在「设置 → 时间和语言 → 语言」里把记录的那个布局删掉再解锁，
   日志应出现 `按语言 ID ... 降级` 或 `已卸载，已用 LoadKeyboardLayout 重新加载`。

## 已知限制

- 后台任务入口记录的是「前台窗口线程」的布局。若锁屏瞬间前台是 Absentia 自己的遮罩，
  记录到的就是 Absentia 线程的布局（通常与用户刚才的选择一致，但不是百分百）。
- `ImmGetContext` 对 TSF-only 应用（Windows Terminal、UWP 等）返回 0，此时无法记录/恢复
  「中文 / 英文」开关，只能恢复键盘布局（日志会说明）。
- 前台窗口若以更高权限运行，`PostMessage` 会被 UIPI 拦下，同样只有本进程线程的布局被恢复。
