# 锁屏背景组件（静态图片 / Wallpaper Engine）

锁屏布局里新增了一类组件：\`ComponentKind.Background\`。它不参与组件列表的 z-order ——
渲染层永远把它铺在所有组件之下、铺满整块画布，坐标与宽高对背景没有意义
（只在编辑器画布上决定那枚「背景」标记放在哪）。

## 模型

\`src/Absentia.Core/LockScreenLayout.cs\`：

| 字段 | 取值 | 说明 |
| --- | --- | --- |
| \`Kind\` | \`Background\` | 组件种类 |
| \`BackgroundMode\` | \`none\` / \`color\` / \`image\` / \`wallpaperEngine\` | 写进 settings.json 时就是这四个小驼峰字符串 |
| \`BackgroundImagePath\` | 路径 | png / jpg / jpeg / bmp / gif / webp |
| \`BackgroundColor\` | \`#RRGGBB\` / \`#AARRGGBB\` | 纯色；也是图片不可用时、以及动态壁纸首帧到达前的兜底色 |
| \`BackgroundOpacity\` | 0 ~ 1 | 背景整体不透明度 |
| \`BackgroundBlur\` | 0 ~ 64（设计稿像素） | 模糊；**只有 WPF 实现了**（BlurEffect） |

只读规则集中在 \`src/Absentia.Core/LockScreenBackground.cs\`（取哪个组件、能不能画、
颜色 / 不透明度 / 模糊怎么夹取、图片路径是否可用、一句话状态文案），这条规则由单测覆盖
（\`src/Absentia.Core.Tests/LockScreenBackgroundTests.cs\`）。

**向后兼容**：字段全部带默认值（\`none\` / \`#0B0D10\` / \`1.0\` / \`0\`），旧 settings.json 没有这些键时
行为与加背景之前完全一致；默认布局里也**不含**背景组件，必须由用户在编辑器里显式添加。

**写错不会毁配置**：\`backgroundMode\` 由 \`BackgroundModeJsonConverter\` 解析，未知值退回 \`none\`。
没有复用全局的 \`JsonStringEnumConverter\`，因为它遇到未知成员会抛异常，而 \`SettingsStore.Load\`
的兜底是「整份配置回到默认值」—— 手写错一个背景模式不该把用户的全部设置清掉
（\`LockScreenBackgroundTests.A_typo_in_background_mode_does_not_reset_the_whole_settings_file\` 覆盖这点）。

## WPF 渲染

\`src/Absentia.App/OverlayWindow.xaml\` 的根 \`Grid\` 有两层：

1. \`BackgroundHost\`：三个互斥图层 —— \`Rectangle\`（纯色）/ \`Image\`（静态图片）/
   \`Image\`（实时画面），\`Stretch=UniformToFill\`，整层套 \`Opacity\`；
2. \`Viewbox + Canvas + ItemsControl\`：原有组件，坐标与以前完全一样。

背景组件的 \`DataTemplate\` 命中 \`ComponentKind.Background\` 时把自己整块 \`Collapsed\` ——
它已经在最底层画过了，留在列表里只会盖住组件。状态派生在
\`OverlayViewModel.RefreshBackground()\`（与编辑器画布共用同一套判断）：

- \`color\` → 纯色；
- \`image\` → 图片；路径不可用 / 解码失败退回纯色；
- \`wallpaperEngine\` → 实时画面；首帧到达前先铺纯色占位，不会有黑屏闪一下。

模糊在 \`OverlayWindow.ApplyBackgroundBlur()\` 里做：模型是**设计稿像素**，按
\`窗口宽 / CanvasWidth\` 换算成设备无关像素再套 \`BlurEffect\`；半径为 0 时把 \`Effect\` 置空
（留着 \`Radius=0\` 的 BlurEffect 也会多一层离屏渲染）。

## Wallpaper Engine 捕获

实现在 \`src/Absentia.App/Services/WallpaperCaptureService.cs\`，用
**Windows.Graphics.Capture**（WGC）。传统 \`BitBlt\` / \`PrintWindow\` 面对 DWM 合成的 DirectX 表面
只能截到黑屏，这条路线在本机也验证过同样的结论。

### 为什么 .NET 侧能做

- \`Absentia.App\` 的 TFM 带平台版本（\`net10.0-windows10.0.26100.0\`），于是 SDK 自动引入
  WinRT 投影（\`Microsoft.Windows.SDK.NET.dll\` / \`WinRT.Runtime.dll\`），**不需要额外 NuGet 包**；
- 非打包 Win32 进程可以用 WGC（不需要 MSIX 身份）；
- 手写的互操作只有三块：\`IGraphicsCaptureItemInterop\`（\`RoGetActivationFactory\` 取工厂，
  \`CreateForWindow\` 造 \`GraphicsCaptureItem\`）、\`CreateDirect3D11DeviceFromDXGIDevice\`
  （由 D3D11 设备得到 WinRT 的 \`IDirect3DDevice\`）、\`SoftwareBitmap\` → CPU 像素。

### 目标窗口探测顺序

1. **经典 WE 形态**：含 \`SHELLDLL_DefView\` 的 \`WorkerW\` 的**下一个同级 \`WorkerW\`**（就是渲染层）；
2. **新 WE 形态**（本机 Windows 11 26100 + 当前 WE 版本）：WE 把
   \`WPEDesktopDX11Window\` 作为 **\`Progman\` 的子窗口**渲染，没有独立的 WorkerW。
   WGC 只能抓顶层窗口（对那张子窗口调 \`CreateForWindow\` 返回 \`E_INVALIDARG\`），
   所以抓 \`Progman\`，子窗口内容会一起被合成进结果；
3. 兜底：仍然抓 \`Progman\`（此时就是普通 Windows 壁纸，状态栏会注明「未检测到 Wallpaper Engine 渲染层」）。

### 帧循环

- 帧池按**源尺寸**建（WGC 不缩放：池子小于目标窗口时只给左上角一块，本机实测），
  降采样在 CPU 侧做：比例正好 2 时走 2×2 盒式平均，否则最近邻；目标最长边 ≤ 2560×1440；
- 目标 15fps，UI 线程还没画完上一帧时**直接丢帧**，不排队；
- 双缓冲：帧 Pool 线程写一块，UI 线程读另一块，写进复用的 \`WriteableBitmap\`；
- \`IsBorderRequired = false\`（Win11 22000+）避免捕获时那圈黄边框；\`IsCursorCaptureEnabled = false\`；
- 目标窗口被关掉（explorer 重启）时自动停止，3 秒后重试；
- 引用计数：遮罩与编辑器各自 \`Acquire\`/\`Release\`，归零才停（多块屏共用一路捕获）。

### 本机实测（2026-12-12）

- \`GraphicsCaptureSession.IsSupported()\` = true；无需打包身份；
- 目标窗口：\`Progman\`（子窗口 \`WPEDesktopDX11Window\`，pid 属于 \`wallpaper64.exe\`）；
- 捕获尺寸 5120×2160（本机主屏物理分辨率）→ 降采样到 2560×1080；
- 连续取 3 帧，相邻帧有 0.5% ~ 1% 的像素变化（meanLum 稳定在 40.5）—— 说明拿到的是
  **动态**壁纸画面，不是一张静态截图；
- 遮罩与编辑器的离屏渲染都能看到真实壁纸画面（见「验证方式」）。

### 已知限制

- **桌面图标可能进画面**：抓的是 \`Progman\`（含 \`SHELLDLL_DefView\` 图标层）。本机桌面没有图标所以
  画面干净；如果用户桌面上摆了图标，锁屏背景上也会出现它们。
- **多显示器**：只用一路捕获（主屏那张壁纸），多块屏显示同一画面。分屏各自捕获要按显示器定位
  \`WorkerW\`/目标窗口，本期没做。
- **Winlogon overlay 自己抓不了屏**：它是纯 GDI 进程、又跑在安全桌面上，没有 WGC / D3D。
  画面由 Absentia 抓、经 SupervisorSvc 转存进共享内存，见下面的「跨进程帧通道」。
- 捕获期间会持续占用 GPU 合成与一点 CPU（15fps × 2560×1080 的 CPU 拷贝），
  只在遮罩 / 编辑器打开、以及锁屏推帧期间运行。

## C++ overlay（cp/cp-test/Overlay.cpp）

- \`PaintFrame\` 先 \`PaintBackground\`（\`color\` \`FillRect\` / \`image\` GDI+ 解码图片 + 等比裁切填充 /
  \`wallpaperEngine\` 读共享内存里的 BGRA 帧 + \`StretchBlt\`），再画组件；组件循环跳过
  \`CK_Background\`，所以背景永远在最底层。
- 图片按「路径 + 修改时间」缓存，并预缩放到窗口尺寸后再做 1:1 合成（overlay 秒级重画，
  每帧对 4K 图做双三次插值会拖慢时钟）；文件是整块读进内存再解码，不长期占用文件句柄。
- \`wallpaperEngine\` 的帧来自 SupervisorSvc 转存的 \`Global\AbsentiaWeFrame\`（见下节）。
  超过 3 秒没有新帧 / 共享内存不存在 → 退回纯色并只打一条日志（不白屏、也不冻住旧画面）。
- 缩放模式按倍数自动选：整数倍放大（本机 2560×1080 → 5120×2160 正好 2×）用 \`COLORONCOLOR\`，
  非整数倍用 \`HALFTONE\`。本机 5120×2160 整屏实测：\`HALFTONE\` **75.07 ms/帧**（超过 15fps 的
  66ms 预算）、\`COLORONCOLOR\` **10.36 ms/帧**，所以整数倍走快路径。
- 新增两种离屏自检（都不建窗口、不切桌面），用来在没有真实锁屏时检查排版与帧通道：

  \`\`\`powershell
  # 只画排版与背景（如果共享内存里正好有一帧，也会画进去）
  $env:ABSENTIA_SETTINGS = 'D:\tmp\bg.json'   # 一份带 background 组件的 settings.json
  .\artifacts\cp-test\Overlay.exe --render-frame D:\tmp\bg.bmp 1600 675

  # 帧通道探针：读 N 秒帧，打印尺寸 / 序号 / 帧龄 / 写者会话，实测整屏绘制耗时，并出图
  .\artifacts\cp-test\Overlay.exe --probe-weframe 6 D:\tmp\probe.bmp 1600 675
  \`\`\`

## Winlogon overlay 的动态壁纸：跨进程帧通道

WGC 只能抓自己会话里的窗口，\`Global\\\` 命名对象又只有持有 \`SeCreateGlobalPrivilege\` 的进程
（SYSTEM 服务）建得出来，所以帧分三段走：

\`\`\`
Absentia.exe（session 1，普通用户）
  WGC 抓 Progman → 降采样到 2560×1080 BGRA32
      │  \\\\.\\pipe\\AbsentiaWeFrame        一帧一个包：48 字节包头 + 像素
      ▼
SupervisorSvc.exe（SYSTEM 服务）
  建 Global\AbsentiaWeFrame（4KB 头 + 14.7MB 像素区）+ 帧管道服务端
  像素直接从管道读进映射区，seqlock 发布（seq 奇数 = 写入中，frameReady 只在完整帧后置 1）
      ▼
Overlay.exe（SYSTEM token，WinSta0\Winlogon 安全桌面）
  OpenFileMapping(FILE_MAP_READ) → 读头 → frameCounter 变了才拷像素 → StretchBlt 到背景层
\`\`\`

### 帧协议

C++ 侧：\`cp/cp-test/WeFrameShared.h\`（服务与 overlay 共用，字段偏移有 \`static_assert\`）
C# 侧：\`src/Absentia.Core/WinlogonWeFrameProtocol.cs\`（生产者，\`WinlogonWeFrameProtocolTests\` 钉住字节布局）

| 项 | 值 |
| --- | --- |
| 管道 | \`\\\\.\\pipe\\AbsentiaWeFrame\`（环境变量 \`ABSENTIA_WEFRAME_PIPE\` 可覆盖） |
| 共享内存 | \`Global\AbsentiaWeFrame\`（环境变量 \`ABSENTIA_WEFRAME_MAPPING\` 可覆盖） |
| 包头 | 48 字节：魔数 \`'AWF1'\`、版本 1、flags、宽、高、stride、payloadBytes、帧序号、UTC 毫秒、保留 |
| 像素 | BGRA32（= GDI 32bpp BI_RGB），stride = width × 4 |
| 共享内存头 | 128 字节：magic/version/seq/frameCounter/尺寸/源序号/源时间戳/写入时刻（GetTickCount64）/写者 pid+session/属主 pid+session/frameReady/capacity/lastError |
| 像素区 | 偏移 4096，容量 2560×1440×4 = 14,745,600 字节 |
| 过期 | 最后一帧发布超过 3000ms → overlay 退回纯色 |

**踩过的坑**：读端用的是 \`FILE_MAP_READ\` 只读映射，读 \`seq\` 必须用对齐的普通 8 字节读；
调 \`InterlockedCompareExchange64\` 即使是"只读比较"也会对只读页发起锁定写周期 → 访问违例
（本机实测：探针一读就 \`0xC0000005\`）。见 \`WeFrameShared.h\` 里 \`SeqRead\` 的注释。

### 为什么必须由服务中转

- 普通用户进程没有 \`SeCreateGlobalPrivilege\`：本机实测创建 \`Global\\...\` 返回 win32=5（拒绝访问），
  同一进程创建 \`Local\\...\` 成功；而 \`Local\\\` 对象带会话前缀，跨会话不可见。
- 共享内存只由服务写（DACL 只授予 SYSTEM / 管理员 / 交互用户**读**），用户会话无法往安全桌面塞任意画面。
- 命名管道是机器级命名空间，跨会话可连 —— 这条腿在生产环境本来就跑着（状态管道 \`AbsentiaState\`）。
- 用户会话里的进程**能打开**系统进程建的 `Global\` 对象（本机实测：`OpenExisting(Global\windows_shell_global_counters, Read)`
  与 `Global\__ComCatalogCache__` 均可读）；创建则被拒（win32=5）。所以「服务建映射、Overlay 读」
  这两条系统事实在本机都成立。

### 生命周期

- Absentia 在 \`SystemEvents.SessionSwitch\` 的 \`SessionLock\` 上开始推送（\`WinlogonWeFramePump\`），
  \`SessionUnlock\` 停止；只有「锁屏布局背景 = wallpaperEngine」才启动。
- 推送期间泵自己对 \`WallpaperCaptureService\` 做 \`Acquire\`/\`Release\`（锁屏时 WPF 遮罩已收起，
  不额外持有引用的话捕获会停，锁屏上就只剩纯色）。
- 前 60 秒 15fps，之后降到 5fps（人不在屏前，不必一直烧内存带宽）。
- 发送线程 \`BelowNormal\`、跟不上就丢帧；UI 线程只做一次 11MB 内存拷贝，不碰管道 IO。
- WE 停止 / explorer 重启 / 用户换成静态壁纸 → 捕获停 → 3 秒后 overlay 自动退回纯色。

### 实测（2026-12-12，本机）

- \`tools/verify-weframe.ps1 -SelfTest\`（不需要管理员，Local\ 命名空间两个进程）：
  - \`WEFRAME\` 查询 → \`ok|2560x1080|frames=37|writer=124748/1|owner=128400/1|ready=1\`；
  - 喂帧侧 \`seq=1 fnv=47C0CE40\` 与探针读到的 \`帧#1 srcSeq=1 fnv=47C0CE40\` **完全一致**
    （像素原样穿过 管道 → 共享内存 → 读取端）；
  - 停喂帧后 3015ms：日志 \`背景退回纯色\`，\`--probe-weframe\` 出图中心像素 = \`#0B0D10\`（遮罩底色）。
- 会话拓扑（和最初"overlay 在 session 0"的假设不同）：本机 \`SupervisorSvc\` 在 **session 0**，
  但 \`winlogon.exe\` 在 **session 1**；服务日志 \`winlogon pid=2508 session=1\` + \`CreateProcessAsUser ok=1\`
  说明本机的 Overlay 实际跑在 **session 1 的 WinSta0\Winlogon**（SYSTEM token、安全桌面）。
  通道对两种拓扑都成立（Global 命名空间 + SYSTEM 属主）。
- **未验证**（本会话没有提权，无法替换 \`C:\Program Files\Absentia\cp\` 下的服务）：
  装上新二进制后由 session 0 服务创建映射、安全桌面上的 Overlay 读帧的真机联调；
  以及锁屏期间 WGC 是否持续出帧（锁屏后 session 1 的 DWM 是否还在合成桌面）。
  验证入口：\`tools/verify-weframe.ps1 -Install\` / \`-CrossSession\`。

## 编辑器

- 工具条新增「背景」按钮：没有背景组件就加一个，有就选中它（背景在画布上只是一枚固定屏幕尺寸的
  「背景 · 图片 / 纯色 / Wallpaper Engine」标记，因为按设计坐标缩放后会小到点不中）。
- 画布最底层显示背景预览（与遮罩同一套规则，含 Wallpaper Engine 的实时画面）。
- 右键背景标记 → 属性面板里有：背景来源下拉、图片路径 + 「浏览…」、纯色 + 预设色块、
  不透明度、模糊，以及 Wallpaper Engine 的捕获状态（失败原因直接显示在这里）。
- 背景没有「字号 / 字体 / 文字颜色 / 对齐」，属性面板对背景隐藏这几组；X / Y / 宽 / 高只决定标记位置。

## 验证方式

没有 Show() 任何窗口，全部是离屏渲染 + 纯逻辑测试：

- \`dotnet test\`：Core 单测覆盖模型默认值、旧配置兼容、JSON 往返、未知枚举、图片路径判定、
  颜色 / 不透明度 / 模糊夹取；
- 离屏渲染验证（临时工装，不在仓库里）：\`OverlayWindow\` + \`RenderTargetBitmap\` 检查纯色 / 图片 /
  实时画面三态与实际像素，编辑器画布与属性面板同样离屏渲染出图；
- \`Overlay.exe --render-frame\`：C++ 侧背景 + 组件排版出图（1600×675）。

## 构建注意

- \`Absentia.App\` 的 TFM 必须是带平台版本的 \`net10.0-windows10.0.26100.0\`；
  用 \`net10.0-windows\` 就拿不到 \`Windows.Graphics.Capture\` 的投影，编译直接失败。
  投影包由 .NET SDK 自带（\`Microsoft.Windows.SDK.NET.Ref\`），不加 PackageReference。
- 单文件自包含发布（release.yml）仍然可用。
