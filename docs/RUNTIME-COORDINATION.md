# 锁屏运行模型：在场状态、输入租约与解锁屏障

> 本文描述 Absentia 在「锁屏 / 安全桌面 / 自动解锁」这条链路上的运行模型。
> 目标不是让点击更准，而是让**任何合成输入都不会在用户桌面已经出现之后才落下**。

## 1. 问题：状态与注入权分离

旧模型只有「在场状态」这一条跨进程信息：

```text
Absentia(App) --ABS|present/absent--> SupervisorSvc
Overlay 每 200ms QUERY 读状态；点击由常驻 HidPoke serve 执行
CP 读到 present + Overlay SHOWN 后提交 TPM 凭据
```

这会产生四个互相独立的时序漏洞：

1. **Overlay 的点击不等于状态已经允许点击。** `PokeLogonUI` 在窗口创建前就可能等待 LogonUI 6 秒，等待结束后无条件补一击；这期间用户可能已经抬头，CP 已经开始解锁。
2. **HidPoke 是独立子进程，Overlay 被 `TerminateProcess` 时它不会被一起收掉。** 旧代码在 `WaitForSingleObject` 超时后只关闭句柄，子进程仍然可能按原计划点击。
3. **`SHOWN|present` 只代表「画面画完」，不代表「点击已经停」。** CP 拿到 SHOWN 就构造凭据，桌面切换比最后一击的 HID 报告更快时，点击落到用户桌面。
4. **present 只上报不撤销。** 锁屏期间识别到主人后，App 每帧上报 present；主人离开后没有撤销，CP 的 90 秒新鲜期内仍可能把旧 present 当成有效依据。

用户看到的现场就是：锁屏瞬间抬头，屏幕已经回到桌面，光标却还在被 HidPoke 点。

## 2. 新模型：一个权威、三份只读/遥测

```text
                  ┌─────────────────────────────┐
                  │ SupervisorSvc (SYSTEM)       │
                  │ 唯一 InputGate 权威           │
                  │ lease / episode / phase      │
                  └───────┬──────────┬──────────┘
         写 lease/phase     │          │ 读 lease + 写点击遥测
                  ┌───────▼────┐  ┌──▼──────────────┐
                  │ HidPoke    │  │ Overlay.exe      │
                  │ 只读校验    │  │ 点击前取 lease    │
                  └────────────┘  └──┬───────────────┘
                                      │ 每个 episode 一个 KILL_ON_JOB_CLOSE 作业
                                      ▼
                                  HidPoke serve 子进程（一次 CreateController）
```

### 2.1 责任边界

| 组件 | 职责 | 不再负责 |
| :--- | :--- | :--- |
| `Absentia.App` | 在场识别；把 present/absent 上报给 Supervisor；主人离开时撤销 present | 不直接控制锁屏点击 |
| `SupervisorSvc` | 锁屏 episode 生命周期；InputGate lease 的签发/撤销；解锁输入屏障；Overlay 看门狗 | 不判断人脸 |
| `Overlay.exe` | 画锁屏；在 lease 有效时请求一次点击；把在途/结束时刻写回遥测 | 不自行决定是否允许点击 |
| `HidPoke.exe` | 常驻 serve；读 lease，匹配才注入；每个 episode 只 CreateController 一次 | 不再为每次点击重建设备 |
| `CredentialProvider` | 等 Overlay 渲染确认，再等输入静默 READY，才提交凭据 | 不再把 SHOWN 当作点击已停 |

### 2.2 InputGate 共享页

定义在 `cp/cp-test/InputGateShared.h`，HidPoke 侧的只读视图在 `cp/cp-test/HidPoke/InputGateProtocol.cs`。
默认对象名 `Global\AbsentiaInputGate`，可用 `ABSENTIA_INPUT_GATE_MAPPING` 覆盖（自检用）。
生产模式（服务由 SCM 以 SYSTEM 拉起）DACL 只给 SYSTEM/管理员；独立调试模式额外给
交互用户只读，否则本地探针自己都读不到页。

关键字段（偏移固定，C++ 侧有 `static_assert`）：

| 偏移 | 字段 | 写者 | 语义 |
| ---: | :--- | :--- | :--- |
| 0 | `magic` / `version` | 服务 | 布局校验 |
| 8 | `lease` | 服务 | 非 0 = 当前允许一次点击；0 = 禁点 |
| 16 | `inFlightLease` | Overlay | 正在执行的 lease；0 = 无在途点击 |
| 24 | `lastClickEndTick` | Overlay | 上一次点击结束时刻（`GetTickCount64`） |
| 32 | `clickCount` | Overlay | 诊断计数 |
| 40 | `episode` | 服务 | 锁屏 episode 序号 |
| 48 | `updatedTick` | 服务 | 心跳；超过 3s 未推进则 lease 失效 |
| 56 | `phase` / `reason` | 服务 | 诊断相位 |

服务只写 `lease`/`episode`/`phase`；Overlay 只写遥测字段；HidPoke 只读。

### 2.3 不变量

**I0：主程序不活，就没有锁屏 UI。**
App 每秒发一次 `ABS`；Supervisor 连续 5 秒收不到就认为主程序退出，把对外状态钉成
`offline`（`appAlive=0`）、结束 episode、停 Overlay、关闸门。正常退出前 App 还会发
`BYE` 立即触发同一路径；崩溃/强杀由 5 秒超时兜底。CP 看到 `appAlive=0` 时
`GetCredentialCount` 返回 0 条凭据，LogonUI 只剩系统密码/PIN；App 从未启动时同样如此。

App 状态机在锁屏期间停在 `SafeLocked`；`OnObservation` 识别到主人时单独向 Supervisor
上报 `present`。**1s 心跳必须重发这个 wire 状态**（`SupervisorReportState.Resolve`），
不能直接重发 `_state.State` 的 `SafeLocked`→`absent`：否则 0.8.2 的 1s 心跳会把
present 每秒覆盖一次，CP 一直 `DENY|not-present`，且反复 `CredentialsChanged` 会把
LogonUI 的 PIN 输入框打断。主人观测超过 4s 未更新时心跳自动回落 absent。

**I1：没有有效 lease 就不会注入点击。**
Overlay 点击前读 `lease`；一次性 `HidPoke click` 在启动时和按下左键前各校验一次
`--lease`；常驻 `serve` 在每个 `CLICK <lease>` 的进入前和按下左键前各校验一次，
lease 为 0 或不匹配时回 `DENY` 且不注入（设备可保留供下一轮有效点击复用）。

**I2：lease 不能跨 episode 复用。**
每次开闸都生成新的 64 位 token；present、解锁 barrier、episode 结束都先置 0。旧 HidPoke 会话即使还活着，它的 token 也已失效。

**I2b：lease 还绑定服务心跳。**
服务每 500ms 推进 `updatedTick`；Overlay/HidPoke 读到的心跳超过 3 秒未更新时，
即使 `lease` 非 0 也按撤销处理。服务崩溃 / 被挂起后不会留下一个永远有效的点击许可。

**I3：Overlay 的写入顺序防止「服务判定静默后刚开始点击」。**
Overlay 先写 `inFlightLease`，再复核 `lease`：

```text
lease = read()
if lease == 0: abort
inFlightLease = lease
if read(lease) != lease: inFlightLease = 0; abort
send CLICK <lease> to HidPoke serve
```

服务先置 `lease=0`，再读 `inFlightLease`。两边至少有一边能看见对方，所以不会出现「barrier 已 READY，点击却刚开始」。

**I4：SHOWN 只在没有在途点击时被接受。**
服务收到 `SHOWN|present` 时会等 `inFlightLease` 归零（最多 500ms），否则拒绝记录渲染确认。Overlay 侧也有 `g_pokeBusy` 检查；真撞上就延后到下一帧再发。

**I5：CP 只在输入静默后提交凭据。**
`UNLOCK_PREPARE` 返回 `READY` 的条件是：当前仍是新鲜 present、没有在途点击、距离最后点击结束 ≥ 200ms。等不到就在 1.5 秒后硬停 Overlay（Job 会带走 HidPoke），再返回 READY。

## 3. 时序：锁屏 → 抬头 → 自动解锁

```text
t0  WTS lock / WatchThread 发现锁屏
    Supervisor: episode++，InputGate 开闸（lease=T1），启动 Overlay
    Overlay: 建窗，PokeLogonUI 前先读 lease；点击时写 inFlight=T1
    HidPoke serve: 首次 READY 时 CreateController 一次；CLICK lease=T1 → 点击并常驻
    Overlay: lastClickEnd=now, inFlight=0

t1  用户抬头，App 识别到主人
    App: ABS|present → Supervisor
    Supervisor: GateApplyState(present) → lease=0，phase=Present
    Overlay: 200ms 内读到 present；不再发起新点击

t2  Overlay 画出 present
    Overlay: SHOWN|present（发送前确认 g_pokeBusy==0；服务再确认 inFlight==0）
    Supervisor: 记录 overlayShown

t3  CP 准备提交
    CP: QUERY 看到 present + fresh shown
    CP: UNLOCK_PREPARE → Supervisor 关闸、等待 inFlight=0 + quiet 200ms
    Supervisor: READY
    CP: 解封 TPM 密码，构造 KERB_INTERACTIVE_UNLOCK_LOGON
    （此期间 lease=0，Overlay/HidPoke 都不可能再点）

t4  LSA 验证通过，桌面切换
    WTS unlock → 结束 episode、收 Overlay、lease 保持 0
```

如果 t3 的 barrier 等不到静默：Supervisor 在 1.5 秒时硬停 Overlay；Overlay 的 `KILL_ON_JOB_CLOSE` 作业让常驻 HidPoke serve 一起死，然后才回 READY。

## 4. 协议扩展

状态管道 `\\.\pipe\AbsentiaState` 原有命令不变，新增：

| 命令 | 方向 | 应答 | 说明 |
| :--- | :--- | :--- | :--- |
| `ABS\|<state>\|<sim>` | App → Supervisor | `OK` | 同旧协议；present 会立即关闸 |
| `SHOWN\|present` | Overlay → Supervisor | `OK` / `OK\|ignored` | 现在还要满足 `inFlightLease==0` |
| `QUERY` | CP/Overlay → Supervisor | `<state>\|<sim>\|<age>\|<shownAge>\|<appAlive>` | 第 5 段新增 1/0；appAlive=0 时 state 强制为 offline、shownAge=-1 |
| `BYE` | App → Supervisor | `OK` | 新增；正常退出时立即 offline / 结束 episode |
| `UNLOCK_PREPARE` | CP → Supervisor | `READY\|...` / `DENY\|...` | 新增；提交凭据前的屏障 |
| `UNLOCK_ABORT` | CP → Supervisor | `OK` | 新增；凭据构造/登录失败时撤销屏障 |

`UNLOCK_PREPARE` 的 `READY` 前缀是唯一放行条件；`DENY` 表示人已离开，不提交。老版 Supervisor 返回 `ERR|bad-request` 时 CP 退回旧行为（兼容升级中版本）。

### 4.1 Overlay ↔ HidPoke serve（2026-12-30 起）

每个 Overlay episode 启动一个常驻 HidPoke 进程，命名管道名
`AbsentiaHidPoke.<overlayPid>.<seq>`。设备只创建一次，后续 repoke 复用；serve 启动时调用
`HMContext.InstallDriver()`，让随 2.4.5 DLL 带来的驱动在首次锁屏时升级。

| 消息 | 方向 | 说明 |
| :--- | :--- | :--- |
| `READY` | HidPoke → Overlay | 已连接，profile 与 HID 控制器创建完成 |
| `CLICK <lease>` | Overlay → HidPoke | 请求点击；lease 缺失/不匹配 → `DENY` |
| `OK` / `DENY` / `ERR ...` | HidPoke → Overlay | 点击结果；只有 `OK` 才算送出一击 |
| `EXIT` / `BYE` | Overlay → HidPoke / 应答 | 正常退出，HidPoke 释放设备；800ms 未退出才终止 |

## 5. 失败模式

| 现象 | 新模型下的处理 |
| :--- | :--- |
| Overlay 在点击途中被终止 | 该 episode 的 Job 句柄随 Overlay 关闭，`KILL_ON_JOB_CLOSE` 杀掉常驻 HidPoke；HIDMaestro 2.4.5 清理被杀死程序遗留设备 |
| HidPoke 卡住/超时 | Overlay 先发 `EXIT` 等 800ms，超时才 `TerminateJobObject`/`TerminateProcess`；下次点击按新会话重建 |
| 服务崩溃/重启 | 新服务重建共享页，lease=0；Overlay/HidPoke 读不到新 lease，拒绝点击 |
| 共享页打不开 | Overlay 默认拒绝点击（安全优先）；开发自检可显式 `ABSENTIA_ALLOW_UNMANAGED_POKE=1` |
| 主人离开锁屏 | App 连续 3 帧未识别到主人后上报 absent，撤销 present |
| CP 登录失败 | `ReportResult` 非 0 或构造失败 → `UNLOCK_ABORT`，锁屏恢复可点击 |
| 主程序正常退出（托盘退出 / Dispose） | App 停心跳并发 `BYE`；Supervisor 立即收 Overlay、关闸、state=offline；CP 隐藏凭据 |
| 主程序崩溃 / 被强杀 | ABS 停止 1s 节拍；5 秒后 Supervisor 判 offline 并结束 episode；CP 5 秒内撤下磁贴 |
| 主程序从未启动 | 不拉起 Overlay；CP 返回 0 条凭据，系统密码登录 |

## 6. 涉及文件

| 文件 | 改动 |
| :--- | :--- |
| `cp/cp-test/InputGateShared.h` | 新增共享页布局与协议常量 |
| `cp/cp-test/SupervisorSvc.cpp` | 创建共享页；lease 生命周期；`UNLOCK_PREPARE`/`ABORT`；SHOWN 在途检查；解锁屏障 |
| `cp/cp-test/Overlay.cpp` | 读 lease；常驻 HidPoke 会话（命名管道/Job/EXIT）；点击前复核；SHOWN 在途延后 |
| `cp/cp-test/HidPoke/InputGateProtocol.cs` | HidPoke 只读共享页 |
| `cp/cp-test/HidPoke/Program.cs` | `serve --pipe=<name>` 常驻模式；CLICK lease 双重校验；EXIT 正常释放 |
| `cp/AbsentiaCredentialProvider/Provider.cpp` | `UNLOCK_PREPARE` / `UNLOCK_ABORT`；提交前静默等待 |
| `src/Absentia.App/SupervisorClient.cs` | 同状态 1s 合并；失败 500ms 重试；退出串行与 `BYE` |
| `src/Absentia.App/AppHost.cs` | 锁屏期间 present 的撤销；1s 心跳；退出/Dispose 停心跳并上报退出 |

## 7. 验证

- C++：`SupervisorSvc`、`Overlay`、`AbsentiaCredentialProvider` 均以 Release x64 编译通过。
- C#：`Absentia.App` Release 编译通过。
- HidPoke：NativeAOT 发布成功；`HidPoke help` / `loadcheck`（HIDMaestro 2.4.5）运行正常。
- 一次性 `click` 的闸门拒绝路径：无共享页 + `--lease`、共享页 lease=0 两种情况下均返回退出码 3，不创建 HID 设备。
- `serve` 的命名管道冒烟（非管理员环境）：连接成功 → `ERR UnauthorizedAccessException` → 进程退出码 1；真正的 `READY`/`OK` 需 SYSTEM 或管理员，未在本机验证。
- 服务独立模式：`QUERY` 初始返回 `offline|0.000|99999|-1|0`；`ABS|present` 后返回 `present|...|1`；5.6s 无 ABS 后回 `offline|...|0`；`BYE` 立即 offline；再次 ABS 可恢复。
- `UNLOCK_PREPARE` 在 app 已离线时返回 `DENY|not-present`（不再按 no-episode 放行）。
- 心跳：服务运行 1.2s 内 `updatedTick` 持续推进；停止后 3.5s 读取仍停在最后值（配合 3s 过期阈值，旧 lease 自动失效）。

> 端到端仍需在真机上锁屏一次验证「抬头瞬间」的时序；本仓库不能代替真实 Winlogon 桌面测试。

> 2026-12-30 后续：HIDMaestro 从 2.4.2 升至 2.4.5，HidPoke 改为常驻 serve 会话；事故与
> 脱敏日志见 issue #1。该常驻路径尚未在本机真机锁屏上验证。
