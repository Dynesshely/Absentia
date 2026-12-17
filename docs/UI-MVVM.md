# UI 层结构（MVVM 重构 + 首次运行引导）

> 本文件解释 `src/Absentia.App` 里 UI 层的分工。业务状态机（检测 / 锁屏 / 计时）仍然在
> `AppHost` + `Absentia.Core` 里，这次重构只动了"界面怎么写、界面怎么被调用"。

## 1. 目录与职责

| 位置 | 职责 |
| --- | --- |
| `Mvvm/ObservableObject.cs` | `INotifyPropertyChanged` 基类（`SetProperty` / `OnPropertyChanged`） |
| `Mvvm/RelayCommand.cs` | `ICommand` 实现（无参 / 泛型），支持 `RaiseCanExecuteChanged` |
| `Mvvm/Converters.cs` | `InverseBooleanToVisibilityConverter`、`NonEmptyStringToVisibilityConverter` |
| `Mvvm/PasswordBoxAssist.cs` | 附加属性，让 `PasswordBox.Password` 可以双向绑定 |
| `Styles/Controls.xaml` | 颜色/字号/圆角 token + 全部自绘控件模板（无第三方 UI 库） |
| `ViewModels/*.cs` | 每个窗口一个 ViewModel，绑定源 |
| `Services/*.cs` | 摄像头预览抓帧、TPM 封装、首次运行标记、AppHost↔界面通道 |
| `*.xaml.cs` | 只剩 `InitializeComponent` + `DataContext` 装配 + 窗口生命周期（`Loaded`/`Closed`/原生定位） |
| `LockScreenEditorView.xaml` / `.xaml.cs` | 锁屏布局编辑器的**视图**：整屏画布 + 悬浮工具条 + **右键位置弹出**的属性面板；code-behind 只放点选 / Ctrl 多选 / 框选 / 拖拽 / 缩放手势与「退出」事件，状态全在 `LockScreenEditorViewModel` |
| `LockScreenEditorWindow.xaml` / `.xaml.cs` | 编辑器**宿主**：无边框 + `WindowState=Maximized` 覆盖整屏，内容就是 `LockScreenEditorView`；只有 DataContext 装配、Esc / 按钮退出 |
| `WallpaperEngineVideoPickerWindow.xaml` / `.xaml.cs` | 「选择 Wallpaper Engine 视频壁纸」对话框：4 列缩略图网格 + 标题搜索 + 空状态说明；业务全在 `WallpaperEngineVideoPickerViewModel`，code-behind 只有模态打开、确认 / 取消 / 双击 / Esc |

## 2. ViewModel 一览

### SettingsViewModel
- 视图按 **TabControl 四组**（判定 / 锁屏 / 杂项 / 关于）呈现，Tab 是自绘胶囊选择器（`PillTabItem`），不是系统默认外观。
  Tab 容器整体拉伸、items host 是 `UniformGrid(Rows=1)`，所以**任意数量都等宽**（可用宽度均分），
  选中态就是整格底色 + 固定 `RadiusMd`，与文字中心天然对齐。
- 锁屏布局编辑**不再是 Tab**：`锁屏` 页底部有一个「打开锁屏布局编辑器」按钮（`OpenLockScreenEditorCommand`），
  点开独立的**全屏**窗口 `LockScreenEditorWindow`。
- 字段：`CameraDevices` / `SelectedCameraDevice` / `CameraIndexText`（兜底手填） / `CameraEnumerationSucceeded` /
  `CameraSelectionNote` / `CameraUrl` / `LeaveTimeoutText` / `IdentityEnabled` / `ThresholdText` /
  `EscapeSequenceText` / `FailTimesText` / `UpgradeMinutesText` / `TurnOffDisplay` /
  `PauseMinutesText` / `SafeMode` / `RunAtLogin` / `LogLevel` / `LogKeepDaysText` /
  `AppVersion` / `ProjectLinkText` / `StatusText` / `StatusIsError`
- 命令：`SaveCommand`（校验 + 写盘 + `ISettingsApplier.ApplySettings()`）、`CancelCommand`、
  `OpenSetupCommand`（重跑引导）、`OpenDataDirectoryCommand`、`OpenProjectLinkCommand`、`OpenHidProfilesDirectoryCommand`、
  `OpenLockScreenEditorCommand`（只发 `OpenLockScreenEditorRequested` 事件，开窗由 `SettingsWindow` 做，与 `CloseRequested` 同一套做法）
- 校验文案与重构前逐条一致（"摄像头序号无效""离开判定至少 3 秒"……），新增字段追加在末尾（"日志保留天数至少 1 天"）。

### LockScreenEditorViewModel（锁屏布局编辑器，全屏窗口）
- 画布：`Components`（`ObservableCollection<ComponentItemViewModel>`）在设计稿坐标系里排版；画布尺寸在启动 / 打开设置时由 `LockScreenCanvas` 按主屏**物理像素**分辨率自动对齐（不是 DPI 缩放后的 3413×1440 DIP），`LockScreenLayout.FitCanvasTo` 会等比缩放组件坐标 / 尺寸 / 字号 / 背景模糊；
  视图按可用空间算 `PreviewScale`，item 只把 `Screen*` 派生属性暴露给画布（设计坐标 = 模型，像素 = 派生），
  所以拖拽 / 缩放改动始终写回设计坐标，保存时原样进 `settings.json`。
- 每个 `ComponentItemViewModel` 直接包着一个 `LockScreenComponent`（`LockScreenComponentFactory.Clone` 出来的副本），
  属性面板双向绑定到它；预览文字由 Kind + `Format` + 当前时间现算（Clock / Date）。
- **选中是多选集合**：`SelectedItems` / `SelectionCount` / `HasSingleSelection` / `HasMultipleSelection` / `SelectionSummary`。
  普通左键单选，Ctrl+点击 追加 / 取消（`ToggleSelection`），空白处拖拽框选（`SelectInRect`，Ctrl 框选是追加）；
  拖动时整组一起移动（`BeginGroupDrag` / `DragSelectionBy` / `EndGroupDrag`，按开始拖动时的坐标 + 设计坐标增量回写）。
- **对齐**：`AlignCommand`（参数 `Left`/`Center`/`Right`/`Top`/`Middle`/`Bottom`）
  与 `DistributeCommand`（`Horizontal`/`Vertical`，至少 3 个选中才可用）。
  多选以选中组件的外接矩形为基准，单选相对于**画布**；分布是「两端不动、中间空档均分」。
- **属性面板不再常驻**：右键组件在鼠标位置弹出（`OpenPropertyPanel` / `TogglePropertyPanel` / `ClosePropertyPanel`），
  点画布空白处、Esc、再右键同一个组件都会关闭。`PlacePropertyPanel` 先试右下、放不下翻到左上、最后钳进窗口，
  面板不会越过屏幕边缘；面板实际高度由视图 `SizeChanged` 回送（`SetPropertyPanelSize`），窗口尺寸由 `SetHostSize` 回送。
  多选时面板切成「N 个组件」的紧凑视图（`MultiFontSizeText` / `MultiColor` / `MultiSelectedAlign` / `MultiVisible`），只改共有属性。
  双击组件是打开面板的次要入口。
- 背景组件（`ComponentItemViewModel`）的字段：`SelectedBackgroundMode`、`BackgroundImagePath` + 「浏览…」、
  `BackgroundWeVideoPath` + 「选择壁纸…」（`PickWallpaperEngineVideoCommand`，弹 `WallpaperEngineVideoPickerWindow`）、
  `BackgroundColor` / `BackgroundOpacity` / `BackgroundBlur`；画布背景层由 `RefreshCanvasBackground()` 重算
  （视频壁纸用 WE 的 preview 图当缩略图）。
- 命令：`AddCommand`（按 `SelectedAddKind` 加一个默认组件到画布中心）、`DeleteCommand`（删掉所有选中）、
  `ResetCommand`（恢复 `Default()`）、`SaveCommand`（`SettingsViewModel` 注入：写 `_settings.LockScreen` +
  `SettingsStore.Save` + `ApplySettings`）。
- 拖拽/缩放：code-behind 用 `e.GetPosition(DesignSurface)` 得到预览像素，除以 `PreviewScale` 换回设计坐标，
  手柄通过模板里的 `Tag="resize"` 命中（只有单选时手柄参与缩放，多选时拖动就是整组平移）；
  设置窗口「取消」不会改到内存里的 settings（编辑器持有副本）。
- 提示卡片（`Kind=Hint`）：遮罩与画布预览共用 `Styles/Controls.xaml` 的 `HintCardPadding` / `HintCardRadius` /
  `HintCardTitleGap` / `HintCardFootnoteGap` token（设计稿像素），编辑器里再靠 `LayoutTransform` 按预览比例整体缩放，
  所以内边距 / 圆角 / 行距 / 字重和真实遮罩一致；三行文案来自 `LockScreenHintTexts`（`OverlayViewModel` 的默认值也取它），
  **不使用括号补充说明**（原来是「（或 Ctrl+Alt+Del 后用系统密码解锁）」）。
- 宿主：`LockScreenEditorWindow`（全屏、无标题栏）。画布层铺满整屏、深色底（`OverlayBg`，与真实遮罩一致），
  `PreviewScale` 按整屏可用空间算；画布尺寸跟随主屏物理分辨率（例如 5120×2160），1 设计像素 = 1 物理像素，编辑器和遮罩的观感保持一致。
  工具条浮在顶部（第二行是选中摘要 + 6 个对齐 + 2 个分布按钮），属性面板按右键位置浮动（`PanelScrim` 半透明卡片），都不占画布空间。
  Esc 先问视图 `TryHandleEscape()`：面板开着就只关面板、框选进行中就只取消框选，都没有才关窗。
- 生命周期：ViewModel 由 `SettingsViewModel` 长期持有，窗口每次打开都是新视图，关窗不丢未保存的改动；
  视图在 `Unloaded` 里退订 ViewModel 的 `PropertyChanged`，避免长命 VM 拖着已销毁的视图。

### WallpaperEngineVideoPickerViewModel（选择 WE 视频壁纸）
- `LoadAsync()`：在 `Task.Run` 里调 Core 的 `WallpaperEngineLocator.Resolve()` +
  `WallpaperEngineVideoScanner.Scan()`，顺手把 `preview.gif` / `preview.jpg` 解码成已冻结的 `ImageSource`
  （后台线程做完，UI 线程只负责填列表）。
- 字段：`Items`（过滤后的 4 列网格）、`SearchText`（按标题过滤）、`SelectedItem` / `SelectedVideo` /
  `HasSelection` / `SelectedDetailText`、`StatusText`（扫到几个 / 有预览图的几个 / 来源目录）、
  `IsBusy` / `ShowBusy` / `ShowEmpty` / `ShowList`、`EmptyTitle` / `EmptyDetail`
  （找不到 WE 时列出检查过的路径；找到 WE 但没有视频壁纸时解释 Scene 为什么不可用）。
- 打开时用 `CurrentVideoPath` 预选当前配置里的那个视频，并给对应卡片打「当前」角标；
  `RefreshCommand` 重新扫描（装了新壁纸之后用）。
- 选中结果由窗口在 `DialogResult == true` 时从 `SelectedVideo` 取；`ComponentItemViewModel`
  的「选择壁纸…」命令拿到后写 `BackgroundWeVideoPath` 并把背景模式切到 `WallpaperEngineVideo`。

### EnrollViewModel
- 抓帧不在 VM 里：`ICameraPreviewService` 负责打开摄像头、80ms 推送预览帧、检测人脸、取 SFace 特征。
- 字段：`PreviewImage` / `ProgressText` / `ProgressPercent` / `HintText`
- 命令：`CaptureCommand`（采集一张，上限 10 张）、`SaveCommand`（少于 5 张拒绝保存）、
  `CancelCommand`（取消：**不写任何数据**，已有模板不受影响；有未保存样本时第一次点击变成"确认放弃"）、
  `ClearSavedCommand`（危险色按钮，二次确认后调 `TemplateStore.Clear()`）
- 状态：`TemplateStatusText`（"已保存人脸模板（N 张样本）" / "未录入人脸"）、`CancelButtonText`、`ClearButtonText`
- 事件：`CloseRequested`（保存成功或取消后关窗）；清除已保存的人脸时会调用 `onSaved` 让宿主重新加载模板（此时为空）。

### SetupViewModel（首次运行引导）
- 四步：`Welcome` → `Password` → `Camera` → `Done`，`StepIndicator` / `StepProgress` / `AtXxx` 控制 UI
- 密码页：`Password` / `SkipPassword` / `SealPasswordCommand` / `TpmStatusText` / `PasswordSealed`
- 摄像头页：`PreviewImage` / `FaceStatusText` / `CameraStatusText`（500ms 轮询检测一次）
- 完成页：`PasswordSummary` / `CameraSummary` / `FaceSummary`
- 命令：`NextCommand`（末步 `Finish`：写 `.configured` → `Completed` → 关窗）、`BackCommand`、`CancelCommand`

### OverlayViewModel
- `Title` / `Subtitle` / `EscapeHint` / `HelpTitle` / `Footnote`
- `CreateAbsent(hint)` 是状态机当前唯一用法（文案与重构前一致）；`CreatePresent(hint)` 备用。
- 背景状态（由 `Layout` 派生的互斥几层）：`BackgroundBrush` / `BackgroundImage` / `BackgroundFrame` /
  `BackgroundVideoSource` + `ShowWindowScrim` / `ShowBackgroundColor` / `ShowBackgroundImage` /
  `ShowWallpaper` / `ShowBackgroundVideo`，以及 `BackgroundOpacity` / `BackgroundBlur`。
- 视频壁纸：`BackgroundVideoSource` 交给 `OverlayWindow` 的 `MediaElement` 播放；解码失败由窗口回调
  `ReportVideoFailure()` 关掉视频层、退回纯色并写日志（详见 `LOCKSCREEN-BACKGROUND.md`）。

### ToastViewModel
- `Title` / `Body`；淡入淡出动画留在窗口里（纯视觉）。

## 3. AppHost 的界面出口

`AppHost` 不再直接 `new SettingsWindow(...)` / `_overlay.ShowAll(...)` / `_toast.Show(...)`，
统一走 `IAppUi`（实现 `AppUiService`）：

```text
AppHost ──IAppUi──> AppUiService ──> SettingsWindow(SettingsViewModel)
                                 ├─> EnrollWizard(EnrollViewModel)
                                 ├─> SetupWizard(SetupViewModel)
                                 ├─> OverlayManager ──> OverlayWindow(OverlayViewModel)
                                 └─> ToastHost ──> ToastWindow(ToastViewModel)
```

- 录制向导前停常驻抓帧、关窗后重启，这段编排仍在 `AppHost`（由 `IAppUi.ShowEnroll` 的回调触发），
  与重构前完全一致。
- `AppHost` 实现 `ISettingsApplier`，设置保存后照旧刷 `CaptureInference` 的阈值与身份判定开关。

## 4. 首次运行引导与 TPM

```text
App.OnStartup
  ├─ FirstRunService.IsConfigured == true  ──> AppHost.Start()
  └─ 否则 ──> SetupWizard.Show()
                 ├─ 完成步「启动 Absentia」：MarkConfigured() + Completed → 关窗
                 └─ 关窗（任何原因）──> AppHost.Start()
```

- 标记文件：`%LOCALAPPDATA%\Absentia\.configured`（存在即视为配置过；删掉可重新触发引导）
- 设置窗口底部「重新运行引导」→ `IAppUi.ShowSetupWizard()`，可重入。
- TPM 封装（`TpmSealService`）：
  1. 写临时文件 `%TEMP%\absentia-pwd-<guid>.txt`，UTF-16LE **无 BOM**（与 `tools/setup-unlock-password.ps1` 一致）
  2. 提权启动 `TpmSeal.exe <动词> AbsentiaPwd <temp> <%ProgramData%\Absentia\pwd.bin>`
     - 优先 `conhost.exe --headless` 包一层（避免控制台窗口抢前台）
     - 没生成密文时回退成直接对 exe 用 `Verb=runas`，用退出码判定
  3. `finally` 删除临时文件
- 工具路径解析顺序（`TpmSealService.ResolveToolPath`）：
  `ABSENTIA_TPMSEAL` 环境变量 → `<AppBase>\cp\TpmSeal.exe`（安装目录）→ `<AppBase>\TpmSeal.exe`
  → 向上 6 层找 `artifacts\cp-test\TpmSeal.exe`（开发目录）
- 缺工具 / 非管理员都会在密码页明说；缺工具时自动勾选"跳过"，引导不会卡住。

## 4.1 摄像头设备枚举（DirectShow，手写 COM interop）

`Services/CameraDeviceService.cs`，无第三方库：

```text
Type.GetTypeFromCLSID(CLSID_SystemDeviceEnum) → ICreateDevEnum
  → CreateClassEnumerator(CLSID_VideoInputDeviceCategory) → IEnumMoniker
  → IMoniker::BindToStorage(IID_IPropertyBag) → IPropertyBag::Read("FriendlyName")
```

- **GUID 族必须是 `-00A0C911CE86`**（devenum 的设备类族）：`CLSID_SystemDeviceEnum = 62BE5D10-60EB-11D0-BD3B-00A0C911CE86`、
  `IID_ICreateDevEnum = 29840822-5B84-11D0-BD3B-00A0C911CE86`、
  `CLSID_VideoInputDeviceCategory = 860BB310-5D01-11D0-BD3B-00A0C911CE86`。
  用错成 MIT 家族的 `…8E1B` 会 `REGDB_E_CLASSNOTREG`（枚举恒为空，而且错了会被 catch 吞掉）。
- `IMoniker` 只声明到 `BindToStorage` 为止，但**必须保留 vtable 前段**（IPersist::GetClassID + IPersistStream 四个方法）。
- 枚举顺序 = DSHOW 索引；MSMF 后端顺序可能不同，界面上已注明。
- 枚举失败时不阻塞：`ICameraDeviceProvider.LastError` 会显示在 "摄像头设备" 下方，输入控件自动退回"手填序号"。

## 5. 样式约定

- 语义色：`Bg` `Card` `Fg` `Muted` `Accent` `Line`（沿用）+ `AccentHover` `Danger` `Success` `Warning` `Border`（新增）
  + `PanelScrim`（`Card` 的 86% 不透明度，全屏编辑器里浮在画布上的卡片底）
- token：`UiFont`、`FontSizeCaption/Small/Body/Subtitle/Title/Display`、`RadiusSm/Md/Lg/Pill`、`SpaceSm/Md/Lg`
  + `HintCardPadding` / `HintCardRadius` / `HintCardTitleGap` / `HintCardFootnoteGap`（提示卡片排版，设计稿像素，
  遮罩与编辑器画布预览共用同一组，见 `LockScreenHintTexts`）
- 控件样式键：`PrimaryButton` / `SecondaryButton` / `GhostButton` / `DangerButton` / `LinkButton` / `FieldBox` /
  `CardBorder` / `SectionTitle` / `FieldLabel` / `HintText` / `PillTabItem`（+ 隐式 `TabControl`/TabItem`） /
  `ChromeCaptionButton` / `ChromeCaptionCloseButton`
- 托盘右键菜单是全不透明底色（`{StaticResource Card}`），不再用 94% 透明。
- 新增窗口/控件时：优先用上面的样式键，不要写死颜色和字号。
- **ComboBox 绑定对象集合必须给 `ItemTemplate`**：自定义 ComboBox 模板只认 `SelectionBoxItemTemplate`，
  而 `DisplayMemberPath` 不会生成它，于是选择框会退化成记录类型的 `ToString`
  （现场表现：`LockModeOption { Value = WinlogonOverlay, Label = 系 ...`）。
  共用模板：`LabelItemTemplate`（绑 `Label`）、`DisplayNameItemTemplate`（绑 `DisplayName`）。
