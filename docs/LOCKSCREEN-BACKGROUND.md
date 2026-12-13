# 锁屏背景组件（静态图片 / Wallpaper Engine / 视频壁纸）

锁屏布局里新增了一类组件：\`ComponentKind.Background\`。它不参与组件列表的 z-order ——
渲染层永远把它铺在所有组件之下、铺满整块画布，坐标与宽高对背景没有意义
（只在编辑器画布上决定那枚「背景」标记放在哪）。

## 模型

\`src/Absentia.Core/LockScreenLayout.cs\`：

| 字段 | 取值 | 说明 |
| --- | --- | --- |
| \`Kind\` | \`Background\` | 组件种类 |
| \`BackgroundMode\` | \`none\` / \`color\` / \`image\` / \`wallpaperEngine\` / \`wallpaperEngineVideo\` / \`transparent\` | 写进 settings.json 时就是这些小驼峰字符串 |
| \`BackgroundImagePath\` | 路径 | png / jpg / jpeg / bmp / gif / webp |
| \`BackgroundWeVideoPath\` | 路径 | 视频壁纸的视频文件（见下面的「Wallpaper Engine 视频壁纸」一节） |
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
- \`wallpaperEngine\` → 实时画面；首帧到达前先铺纯色占位，不会有黑屏闪一下；
- \`wallpaperEngineVideo\` → \`MediaElement\` 直接播 WE 的视频壁纸（见下文）；路径不可用 /
  \`MediaFailed\` 时退回纯色。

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

## Wallpaper Engine 视频壁纸（wallpaperEngineVideo）

### 为什么要这一模式

WE 的壁纸分两类，用 `project.json` 的 `type` 区分（本机 2026-12-13 实测，497 个 workshop 目录）：

- `"type": "video"`：内容就是一个视频文件（`file` 字段，本机 62 个全是 `.mp4`），**外部可以直接播放**；
- `"type": "Scene"`：`scene.pkg` 里的 shader + 3D 模型 + 纹理，必须由 WE 自己的引擎渲染，外部复现不了
  （本机 387 个）；另有 4 个 `type` 为空、44 个目录根本没有 `project.json`。

原来的 `wallpaperEngine` 模式是「用 Windows.Graphics.Capture 抓 WE 渲染窗口」，它有两个绕不过去的限制：
抓的是**屏幕上正在画的东西**，所以锁屏 / 安全桌面阶段会停摆（跨进程帧通道那一节就是为了缓解它），
而且它要求 WE 正在桌面上跑。视频壁纸没有这两个问题：**解码与播放都在我们自己的进程里做**，
锁屏之后照放（WPF 遮罩阶段；Winlogon overlay 见下面的限制）。

### 扫描（Core，可单测）

两个文件，都是纯逻辑、不碰 WPF：

- `src/Absentia.Core/WallpaperEngineLocator.cs` —— 找 WE 在哪。
  主路径是 `...\steamapps\common\wallpaper_engine\config.json`（读其中的 `?installdirectory`），
  再由 `steamapps\common\wallpaper_engine` 上两级得到 `steamapps`，拼出 `steamapps\workshop\content\431960`。
  候选位置 = Steam 默认安装目录（Program Files / Program Files (x86)）+ 每块固定磁盘上的
  `SteamLibrary` / `Steam` / `SteamLibrary2` / `Games\SteamLibrary`。**不读注册表**（Core 不引 NuGet），
  也支持显式传入安装目录 / workshop 内容目录 / config.json 路径（以后加「手动指定」设置项就走这条口子）。
- `src/Absentia.Core/WallpaperEngineVideoScanner.cs` —— 遍历 `431960\*\project.json`，只留 `type == "video"`，
  读 `title` / `file` / `preview` / 目录名（workshop id），返回 `WallpaperEngineVideo`
  （`WorkshopId` / `Title` / `VideoPath` / `PreviewPath` / `ProjectDirectory` / `Width` / `Height`）。
- `src/Absentia.Core/Mp4VideoSize.cs` —— 从 mp4 文件头读视频真实宽高（**为什么必须有**见下）。
- `src/Absentia.Core/VideoAspectRatio.cs` —— 按最大公约数化简比例 + 生成 `1920×1080 · 16:9` 这类文案。
- `src/Absentia.Core/VideoPreviewLayout.cs` —— 编辑器画布上「视频画面」矩形的尺寸（四种填充方式）。

**为什么一定要读视频真实宽高**：WE 的 `preview.gif` / `preview.jpg` 是**正方形缩略图**
（本机实测 192×192、800×800，比例都是 1:1），而视频本身是 16:9 / 21:9 之类。拿缩略图当画面直接铺到
3413×1440 的画布上，看到的必然是「被压成正方形」的错误比例。

`Mp4VideoSize` 的解析方式：顶层 box 找 `moov` → 子 box 找 `trak` → 子 box 找 `tkhd`，
读 tkhd 末尾的 width / height（16.16 定点数、大端）。`tkhd` 的 version 0 / 1 时间字段长度不同
（4 / 8 字节），宽高偏移分别是 76 / 88，两种都支持；64 位 box 长度（size=1 + largesize）也支持。
只读 moov（几十 KB），mdat 用 seek 跳过 —— 几百 MB 的壁纸也只是几次定位。
本机实测 62 个真实视频：平均 **0.19 ms/个**（最大的 6.7 GB 文件 0.77 ms）。
解析失败（webm / mkv / 文件损坏 / 被独占占用）一律 `Width = Height = 0`，**不抛异常**。
解析结果已用 ffprobe 逐一对拍本机 62 个视频壁纸：**62/62 一致**。

健壮性策略（`WallpaperEngineVideoScannerTests` 逐条钉住）：

| 情况 | 处理 |
| --- | --- |
| 没有 `project.json`（本机 44 个） | 静默跳过 |
| JSON 损坏 / 不是 UTF-8 | 跳过并写一条 warn |
| 有 BOM 的 UTF-16（FF FE / FE FF） | 照常解析（WE 编辑器有时会写成宽字符） |
| `type` 不是 `video`（Scene / Web / 空） | 跳过 |
| `file` 缺失 / 路径非法 / 视频文件不存在 | 跳过（选了也只会黑屏） |
| `preview` 缺失或指向不存在的文件 | **只跳过预览图**：条目保留、`PreviewPath = null`，排序排到最后 |
| `title` 缺失 | 退回视频文件名，再退回 workshop id |
| 视频宽高读不出来（webm / mkv / 文件头损坏） | 条目保留，`Width = Height = 0`，界面标「尺寸未知」，画布按画布比例预览 |

排序：有预览图的在前 → 标题（`OrdinalIgnoreCase`）→ workshop id（保证稳定）。
本机实测：497 个目录扫出 **62 个视频壁纸**，耗时约 **35 ms**（含 62 个 mp4 头解析约 12 ms；
36 张 `preview.jpg` + 26 张 `preview.gif`）。

### 编辑器 UI

- 背景属性面板的「背景来源」下拉新增一项 **「Wallpaper Engine 视频壁纸（直接播放）」**
  （`BackgroundMode.WallpaperEngineVideo`，JSON 写 `wallpaperEngineVideo`，数字写法 `5`）。
- 选中后显示「视频文件」路径框 + **「选择壁纸…」** 按钮；路径框可以直接粘贴绝对路径。
- 「选择壁纸…」打开独立对话框 `WallpaperEngineVideoPickerWindow`（`ChromeWindow` 壳，1080×720）：
  - 顶部：说明（为什么只列 video）+ 扫描状态（共 N 个 / 有预览图的 M 个 / 来源目录）；
  - 搜索框按标题过滤（大小写不敏感）；
  - 4 列 `UniformGrid` 缩略图网格：`preview.gif` / `preview.jpg` 等比裁切 + 标题（两行截断）
    + **尺寸 · 比例标注**（Accent 色一行，`3840×2160 · 16:9`；读不到尺寸时「尺寸未知」）
    + 文件名 / workshop id；比例按最大公约数化简，所以 3840×2160 也是 16:9、1080×1920 是 9:16；
    当前配置里那个壁纸带「当前」角标，并在打开时**预选中**；选中项描边高亮（2px Accent）；
  - 双击缩略图 = 「使用选中」；「取消」/ Esc / 关闭按钮 = 一个字段都不写；
  - 空状态显示「没有找到 Wallpaper Engine 视频壁纸」+ 说明：找不到 WE 时列出**检查过的路径**（前 6 条），
    找到 WE 但没有视频壁纸时说明「已扫描 <目录>，里面没有 type = "video" 的壁纸」以及 Scene 为什么不可用。
- 扫描在后台线程（`Task.Run`）跑，缩略图也在这条线程上解码并 `Freeze()`，UI 只负责填列表。

### 渲染（WPF 遮罩）

`OverlayWindow.xaml` 的背景层多一层 `MediaElement`：

```xml
<MediaElement x:Name="BackgroundVideo" Stretch="UniformToFill" IsMuted="True"
              LoadedBehavior="Manual" UnloadedBehavior="Manual"
              MediaEnded="OnBackgroundVideoEnded" MediaFailed="OnBackgroundVideoFailed"/>
```

- `LoadedBehavior=Manual`：窗口 `Loaded`（以及 `BackgroundVideoSource` 变化）时由 code-behind
  显式 `Position=0` + `Play()`，避免窗口还没建好就开始解码；
- 循环：`MediaEnded` 里把位置拉回 0 再 `Play()`（MediaElement 没有原生 Loop）；
- 视频路径不可用（空 / 文件不存在 / 扩展名不像视频）→ `OverlayViewModel` 退回纯色并写日志，
  不会出现「黑屏且没有任何解释」；
- 解码失败 / 不支持的容器 → `MediaFailed` → `OverlayViewModel.ReportVideoFailure()`：
  关掉视频层、退回纯色、日志里留下原因；
- 关窗时 `Stop()` + `Close()`，释放文件句柄。

**为什么视频模式必须切成非分层窗口**：`MediaElement` 的视频面由 DWM 单独合成，
`AllowsTransparency=True`（WS_EX_LAYERED + 逐像素 alpha）的窗口拿不到这一层，实际表现是
「其它内容都在、视频区域黑 / 透明」。所以 `LockScreenBackground.UsesVideoWallpaper()` 为真时，
`OverlayManager` 在 `Show()` 之前调用 `OverlayWindow.UseOpaqueVideoWindow()`：
`AllowsTransparency=false`、窗口底色换成 `OverlayBg`。`transparent` 模式仍然保持分层窗口，
两者互斥、按背景模式二选一。

### 编辑器画布

画布上不播视频（每次拖滑块开一路解码器不值当），显示 WE 自己写的预览图
（`preview.gif` / `preview.jpg`，WPF 的 `Image` 只画第一帧）；没有预览图时退回纯色。
真播效果在遮罩里。

**预览图不能直接铺到画布上**：它是正方形缩略图，直接 `UniformToFill` 到 3413×1440 只会得到一个
方形的裁切结果（这就是「画布上视频变竖屏 / 比例错」的根因）。现在的做法是两层：

1. VM 用 `VideoPreviewLayout.Compute` 按「视频真实宽高比 × 填充方式」算出**视频画面矩形**
   （居中，允许超出画布，超出部分由画布 `ClipToBounds` 裁掉）：
   - `UniformToFill`：等比放大到铺满画布，溢出的方向被裁；
   - `Uniform`：等比缩放到完整显示，另一个方向留黑边；
   - `Fill`：直接拉满画布（真实视频会被拉变形，预览如实呈现）；
   - `None`：按视频原始像素（× 画布缩放）居中；
   - 宽高未知（webm / 坏文件）：退回「按画布比例铺满」= 改动前的行为。
2. XAML 里这块矩形包住 `Image`，preview 图在里面 `UniformToFill` 铺满 —— 缩略图只当「画面内容」，
   方正与否不再影响画出来的比例。

例：3413×1440 画布 + 3840×2160 视频，`UniformToFill` → 3413×1919.8（铺满宽度，上下各裁 240 像素的
真实视频内容）；`Uniform` → 2560×1440（左右各留 426.5 像素黑边）。

### 限制：Winlogon overlay 阶段会退回纯色

本轮只做了 WPF 侧。锁屏升级到 **Winlogon overlay**（`cp/cp-test/Overlay.cpp`，跑在安全桌面上）
之后，背景由 C++ 用 GDI 绘制，它还不认识 `wallpaperEngineVideo`：

- C++ 侧会走「未知模式 → 不画背景」的兜底，视觉上就是纯色（与 `none` 一致）；
- `AppHost.StartWinlogonWeFramePump()` 对视频模式直接返回并记一条日志：
  「锁屏：背景是 Wallpaper Engine 视频壁纸；Winlogon overlay 的 C++ 侧还不支持视频，锁屏阶段会退回纯色」；
- 在 C++ 侧支持视频需要 Media Foundation + 跨会话，成本高，**后续单独排期**。

### 验证与未验证

- 已验证（纯逻辑 + 离屏）：①扫描器在本机真实 workshop 目录上跑通（62 个、约 30 ms，
  抽样 `3790716675` / `3787353838` / `3787777594` 的路径与预览图正确）；②坏数据用例全部通过；
  ③`settings.json` 往返能存住 `backgroundWeVideoPath`；④解决方案 0 错误 0 警告，单测全绿。
- **需要真机验证**（本轮没有 Show() 任何窗口）：把背景设成视频壁纸 → 触发缺席遮罩 →
  视频是否循环播放、无声、铺满；点亮后按 EscapeSequence 解锁是否正常；
  以及带「模糊」时 `BlurEffect` 与 `MediaElement` 的合成是否正常（效果上可能模糊不到视频本身）。
- 未验证：`.webm` 等容器在系统 WMF 解码器缺失时的表现（预期 `MediaFailed` → 纯色 + 日志）；
  多显示器（每屏一个遮罩窗口、各自一个 `MediaElement`）的解码与显存开销。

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

## 透明模式（transparent）：让 Wallpaper Engine 自己画锁屏壁纸

### 为什么要它

用户的 Wallpaper Engine 设置里勾了「覆盖壁纸图像」+「覆盖锁屏图像」，锁屏上本来就有动态壁纸。
原来 overlay 用不透明的 `#0B0D10` 铺满整屏、再靠「抓 WE 帧 → 跨会话 → 贴图」把画面搬过来；
既然下层已经有壁纸，正确做法是把 overlay 变成**只画信息组件的透明层**，帧通道整条都不需要。

### WE 到底画在哪一层（2026-12-13 调查）

- WE 自己的日志 `wallpaper_engine/log.txt` 里，「覆盖锁屏图像」的每一步都指向 **WinRT 静态图片接口**：
  `WinRTUtil setlockscreen path: ...\WallpaperEngineLockOverride_randomXXXX.jpg` ->
  `LockScreen::SetImageFileAsync called.`（配置项 `general.user.overridelockscreen = true`）。
  也就是说这条设置本身写的是**一张静态 JPG**。
- 但用户实测（临时退出 Absentia → Win+L）锁屏壁纸是**动的**。两者不矛盾：WE 还有自己的
  SYSTEM 服务（`wallpaperservice32.exe`，session 0），说明另有一条把画面送进 Winlogon 桌面的路径。
- 对本次实现来说两条路径的结论一样：**只要我们的层是透明的，LogonUI 桌面上有什么就透出什么**。
  想确认 WE 的窗口到底压不压在我们上面，用下面的 `--probe-desktop` 探针（需要 SYSTEM）。

### 实现（cp/cp-test/Overlay.cpp）

- 新增背景模式 `transparent`（枚举值 4，JSON 里写 `"transparent"`，也认 `alpha` / `transparency`），
  C++ 侧 `BGK_Transparent = 4`。
- `PaintBackground` 在 transparent 下一个像素都不画（`g_bgDrawnMode = 4`）；`PaintFrame` 也不再
  自铺遮罩底色（底色由分层绘制准备）。
- 窗口转成 **per-pixel alpha 分层窗口**：`WS_EX_LAYERED` + `UpdateLayeredWindow(..., ULW_ALPHA)`。
  为什么不是 `LWA_COLORKEY`：色键只有二值透明，时钟的细笔画与圆角卡片的抗锯齿会变成硬台阶。
  为什么不直接 `GDI → 32bpp DIB`：**GDI 写字不写 alpha 通道**，alpha 恒为 0，整层会消失；
  把文字改成 GDI+ 又会让排版与 WPF 对不上（HintCard 的逐像素对照会红）。
- 所以用**两遍绘制反解覆盖率**（与内容颜色无关，数学上精确）：

  ```text
  第 1 遍：铺纯黑再画一遍 → 像素 = t·C（正好是预乘 alpha 的颜色）
  第 2 遍：铺纯白再画一遍 → 像素 = t·C + (1-t)·255
  相减：(B - A) = (1-t)·255  ⇒  alpha = 255 - mean(B-A)
  ```

  alpha 是连续值，GDI 文字 / GDI+ 圆角 / 抗锯齿边缘都按真实覆盖率还原。
  代价：每次重画画两遍 + 一次逐像素合成（1080p 约 10~20ms，4K 约 50~80ms）；
  overlay 只在秒边界 / 状态变化时重画（1Hz 量级），可以接受。
- 透明层里禁用 ClearType（`ANTIALIASED_QUALITY`）：子像素彩边会被烘进预乘颜色，换壁纸就成了彩色描边。
- 背景模式在 settings.json 里热切换时由 `SyncLayerMode()` 动态加 / 摘 `WS_EX_LAYERED`，
  其它模式仍然是原来的不透明 GDI 双缓冲（行为不变）。
- `SaveWindowBmp` 在分层模式下改成导出合成好的预乘位图（分层窗口的窗口 DC 里没有内容）。

### 离屏验证（不建窗口、不切桌面）

```powershell
# 写 <out>.bmp（预乘 BGRA）+ <out>-checker.bmp（叠在棋盘格上的预览）
Overlay.exe --render-layer D:\tmp\layer.bmp 1600 675
# 想验证某份 settings.json 的真实效果（不强制改背景模式）：
$env:ABSENTIA_RENDER_LAYER_KEEP_BG = '1'
```

本机实测（1600×675，用户当前布局）：`alpha0=1061550`（98.3% 完全透明）、`half=2549`（抗锯齿边缘）、
`full=15901`（组件本体），角落像素 `00000000`，全图预乘不变式（RGB ≤ alpha）零违例；
`--render-frame` 在同一份设置下报 `background=transparent`。

### 已知影响 / 需要真机确认

1. **LogonUI 的凭据界面也会透出来**：overlay 仍然会 `PokeLogonUI()` 点击切到凭据界面，
   透明之后那个密码框 / 磁贴就看得见了。如果不想让它出现，需要在透明模式下去掉那次点击
   （`lock.pokeLogonUI` 这类开关），这是产品取舍，本期没有改。
2. **z-order**：`HideLogonUI()` 只是把 LogonUI 压到我们下面（不是隐藏），透明区域照常透出。
   理论上 DWM 不会把「只被 alpha=0 像素覆盖」的 LogonUI 判成遮挡，但**必须在真机锁一次屏确认**
   动态壁纸没有冻住。
3. **鼠标**：分层窗口 alpha=0 的区域不接收输入，点会落到 LogonUI 上；键盘仍被低级钩子吞掉。
4. 分层模式下 `--render-frame` 的前 3 张现场截图（`live-*.bmp`）写的是合成层，不是屏幕像素。

### 探针：安全桌面的窗口树

`Overlay.exe --probe-desktop [out.txt]`：打开 `WinSta0\Winlogon`、把它挂到当前线程（只影响本线程），
按 z-order 从上到下把顶层窗口的 类名 / 标题 / 进程 / 矩形 / TOPMOST·LAYERED 标志写进日志与文本。
普通用户 token 打不开安全桌面（`err=5`），要用 winlogon token 拉起：

```powershell
& 'C:\Program Files\Absentia\cp\Supervisor.exe' 'C:\Program Files\Absentia\cp\Overlay.exe' `
  --probe-desktop C:\ProgramData\Absentia\desktop-tree.txt
```

这条输出能直接回答「WE 的窗口在不在我们上面」「LogonUI 是不是 topmost」，不需要锁屏也能取证。
## 编辑器

- 工具条新增「背景」按钮：没有背景组件就加一个，有就选中它（背景在画布上只是一枚固定屏幕尺寸的
  「背景 · 图片 / 纯色 / Wallpaper Engine / WE 视频壁纸」标记，因为按设计坐标缩放后会小到点不中）。
- 画布最底层显示背景预览（与遮罩同一套规则，含 Wallpaper Engine 的实时画面；视频壁纸显示 preview 图）。
- 右键背景标记 → 属性面板里有：背景来源下拉、图片路径 + 「浏览…」、视频路径 + 「选择壁纸…」
  （打开 4 列缩略图网格的壁纸选择器）、纯色 + 预设色块、不透明度、模糊，
  以及 Wallpaper Engine 的捕获状态（失败原因直接显示在这里）。
- 「背景来源」下拉新增「Wallpaper Engine 视频壁纸（直接播放）」，属性面板里同时给出
  「Winlogon overlay 阶段会退回纯色」的提示（本轮 C++ 侧不做视频）。
- 背景没有「字号 / 字体 / 文字颜色 / 对齐」，属性面板对背景隐藏这几组；X / Y / 宽 / 高只决定标记位置。

## 验证方式

没有 Show() 任何窗口，全部是离屏渲染 + 纯逻辑测试：

- \`dotnet test\`：Core 单测覆盖模型默认值、旧配置兼容、JSON 往返、未知枚举、图片路径判定、
  颜色 / 不透明度 / 模糊夹取；视频壁纸另有 \`WallpaperEngineVideoScannerTests\`（扫描 / 定位 / 坏数据跳过 /
  排序）与 \`LockScreenBackgroundTests\` 里的视频路径、视频预览图、\`wallpaperEngineVideo\` 往返用例；
- 离屏渲染验证（临时工装，不在仓库里）：\`OverlayWindow\` + \`RenderTargetBitmap\` 检查纯色 / 图片 /
  实时画面等各态与实际像素，编辑器画布与属性面板同样离屏渲染出图；
- \`Overlay.exe --render-frame\`：C++ 侧背景 + 组件排版出图（1600×675）。

## 构建注意

- \`Absentia.App\` 的 TFM 必须是带平台版本的 \`net10.0-windows10.0.26100.0\`；
  用 \`net10.0-windows\` 就拿不到 \`Windows.Graphics.Capture\` 的投影，编译直接失败。
  投影包由 .NET SDK 自带（\`Microsoft.Windows.SDK.NET.Ref\`），不加 PackageReference。
- 单文件自包含发布（release.yml）仍然可用。
