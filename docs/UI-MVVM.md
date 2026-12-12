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
| `LockScreenEditorView.xaml` / `.xaml.cs` | 「锁屏布局」Tab 的编辑器视图：画布 + 属性面板；code-behind 只放鼠标拖拽 / 缩放手势，状态全在 `LockScreenEditorViewModel` |

## 2. ViewModel 一览

### SettingsViewModel
- 视图按 **TabControl 五组**（判定 / 锁屏 / 杂项 / 关于 / 锁屏布局）呈现，Tab 是自绘胶囊选择器（`PillTabItem`），不是系统默认外观。
- 字段：`CameraDevices` / `SelectedCameraDevice` / `CameraIndexText`（兜底手填） / `CameraEnumerationSucceeded` /
  `CameraSelectionNote` / `CameraUrl` / `LeaveTimeoutText` / `IdentityEnabled` / `ThresholdText` /
  `EscapeSequenceText` / `FailTimesText` / `UpgradeMinutesText` / `TurnOffDisplay` /
  `PauseMinutesText` / `SafeMode` / `RunAtLogin` / `LogLevel` / `LogKeepDaysText` /
  `AppVersion` / `ProjectLinkText` / `StatusText` / `StatusIsError`
- 命令：`SaveCommand`（校验 + 写盘 + `ISettingsApplier.ApplySettings()`）、`CancelCommand`、
  `OpenSetupCommand`（重跑引导）、`OpenDataDirectoryCommand`、`OpenProjectLinkCommand`
- 校验文案与重构前逐条一致（"摄像头序号无效""离开判定至少 3 秒"……），新增字段追加在末尾（"日志保留天数至少 1 天"）。

### LockScreenEditorViewModel（锁屏布局 Tab）
- 画布：`Components`（`ObservableCollection<ComponentItemViewModel>`）在 3413×1440 的设计稿坐标系里排版；
  视图按可用空间算 `PreviewScale`，item 只把 `Screen*` 派生属性暴露给画布（设计坐标 = 模型，像素 = 派生），
  所以拖拽 / 缩放改动始终写回设计坐标，保存时原样进 `settings.json`。
- 每个 `ComponentItemViewModel` 直接包着一个 `LockScreenComponent`（`LockScreenComponentFactory.Clone` 出来的副本），
  属性面板双向绑定到它；预览文字由 Kind + `Format` + 当前时间现算（Clock / Date）。
- 命令：`AddCommand`（按 `SelectedAddKind` 加一个默认组件到画布中心）、`DeleteCommand`、`ResetCommand`（恢复 `Default()`）、
  `SaveCommand`（`SettingsViewModel` 注入：写 `_settings.LockScreen` + `SettingsStore.Save` + `ApplySettings`）。
- 拖拽/缩放：code-behind 用 `e.GetPosition(DesignSurface)` 得到预览像素，除以 `PreviewScale` 换回设计坐标，
  手柄通过模板里的 `Tag="resize"` 命中；设置窗口「取消」不会改到内存里的 settings（编辑器持有副本）。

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
- token：`UiFont`、`FontSizeCaption/Small/Body/Subtitle/Title/Display`、`RadiusSm/Md/Lg/Pill`、`SpaceSm/Md/Lg`
- 控件样式键：`PrimaryButton` / `SecondaryButton` / `GhostButton` / `DangerButton` / `LinkButton` / `FieldBox` /
  `CardBorder` / `SectionTitle` / `FieldLabel` / `HintText` / `PillTabItem`（+ 隐式 `TabControl`/TabItem`） /
  `ChromeCaptionButton` / `ChromeCaptionCloseButton`
- 托盘右键菜单是全不透明底色（`{StaticResource Card}`），不再用 94% 透明。
- 新增窗口/控件时：优先用上面的样式键，不要写死颜色和字号。
