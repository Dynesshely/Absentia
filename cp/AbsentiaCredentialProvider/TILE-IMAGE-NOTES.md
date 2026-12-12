# 锁屏磁贴图标（CPFT_TILE_IMAGE）alpha 排查笔记

> 2026-12-12 复查。本文件只记录「为什么黑底、现在怎么画、怎么验证、怎么回退」，
> 代码实现在 `Provider.cpp` 的 tile image 段与 `TileImageData.h`（生成文件）。

## 一、为什么一直是黑底

1. **尺寸算错（本项目主因）**
   LogonUI 的 V2 磁贴图标是 **48 DIP**（Credential Provider Technical Reference：
   100% DPI 下 48x48），实际要的像素 = `48 * dpi / 96`。
   旧实现按「48 / 96 / 144」三档粗选：本机缩放 150%（144 dpi），宿主想要 **72**，
   我们给 **96** → 宿主必须缩放 → 走 GDI 的 `SRCCOPY` 缩放路径 → **alpha 被丢弃**。
   透明区于是连同 RGB 一起贴出来，就是那块黑底。
2. **老接口本来就不认 alpha**
   `ICredentialProviderCredential::GetBitmapValue` 只收 `HBITMAP`，LogonUI 绘制
   磁贴图标时不做 alpha 合成（社区一致结论；黑底现象与之吻合）。这条路上唯一能做的是
   把 `alpha==0` 的像素 RGB 填成底面色，让"黑块"没那么刺眼 —— 上一轮修的就是这个。

## 二、试过的格式与结果

| # | 交出什么 | 透明效果 | 结论 |
|---|---|---|---|
| 1 | `HBITMAP`（`CreateDIBSection`, 32bpp `BI_RGB`, 预乘 alpha） | 不透明，透明区显 RGB | 老接口，LogonUI 不做 alpha 合成 |
| 2 | 同上，但透明区 RGB 填 `#1A1E24` | 不透明方块（深灰） | **上一轮方案**：深色壁纸勉强，浅色壁纸仍是方块（本轮改成填「图形本体的平均色」`#242931`） |
| 3 | `HBITMAP` 尺寸与目标 1:1（48/96/144 三档） | 150% DPI 下仍然缩放 → 仍黑 | 三档与 `48*dpi/96` 不重叠 |
| 4 | `BI_BITFIELDS` / `AC_SRC_ALPHA` 掩码 | 无区别 | `HBITMAP` 不带 alpha 语义，LogonUI 不看 |
| 5 | **`ICredentialProviderCredential3::GetBitmapBufferValue`**（`BITMAPINFOHEADER` + 32bpp 预乘像素，`CoTaskMemAlloc`） | **alpha 参与合成** | 当前主路径（见下） |

第 5 项依据：

- 该接口未公开，但存在且被系统自带 CP 使用。IID
  `{64A5010E-4363-41F8-9738-19045C20DABC}` 在本机（Windows 11 build 26200）
  `System32` 的 `BioCredProv.dll` / `ngccredprov.dll` / `facecredentialprovider.dll` /
  `fidocredprov.dll` / `credprovhost.dll` / `TrustedSignalCredProv.dll` 里全部命中。
- 语义（Dennis Babkin 的复刻文档）：缓冲区 = `BITMAPINFO` + 像素，`CoTaskMemAlloc`
  分配、宿主释放；**返回失败码即自动回退到 `GetBitmapValue`**。
- 系统自带 CP 正是用它让「登录选项」里的小图标/Windows Hello 动画保持透明。

## 三、现在的实现

```
DPI 144（150%） ──► 目标 72px ──► TileImageData.h 里精确匹配 72 档 PNG
                                   ├─► GetBitmapBufferValue: BITMAPINFOHEADER + 72×72×4
                                   │   预乘 alpha，alpha==0 的 RGB 清 0（自下而上）
                                   └─► GetBitmapValue（回退）: 32bpp DIBSection，
                                       预乘 alpha，并把卡片边缘的颜色向外扩散填满
                                       透明区（丢弃 alpha 时看到的是"铺满方块的卡片"，
                                       不是"卡片外面套一圈别的颜色"）
```

- PNG 档位：48 / 60 / 72 / 84 / 96 / 120 / 144（100%…300%），由
  `assets/render-icons.py` 用 Inkscape 逐档矢量直出，不做位图重采样。
- 图形：`assets/absentia-tile-v4.svg`（圆角卡片 + 扫描框 + 五官，卡片 88% 不透明）。
  纯线稿的 v3 仍在，把 `render-icons.py` 里 `CP_VARIANT` 改成
  `"absentia-tile-v3"` 重新生成即可切回。
  为什么要卡片：白线稿在浅色墙纸上几乎看不见；万一宿主丢弃 alpha，
  卡片外侧填的是边缘扩散色，看到的是一整块深色方块而不是"卡片套方框"。

## 四、怎么验证

### 4.1 离线（已做，不需要管理员/锁屏）

```powershell
# 探针直接 LoadLibrary 编译产物，走 DllGetClassObject -> Credential -> QI(V3)
# 输出：QI 结果、BITMAPINFOHEADER 字段、字节数、alpha 区间、四角像素、预乘违例数
```

实测两种进程 DPI（探针源码在 `.meta\dynesshely\absentia\verify\2026-12-12-tile-image-alpha\tileprobe.cpp`）：

```
# 普通进程（DPI 不感知 -> GetDpiForSystem()=96 -> 48px 档）
hbmp 48x48 bpp=32
GetBitmapBufferValue hr=0x00000000 bytes=9256
header: size=40 48x48 planes=1 bpp=32 comp=0 sizeImage=9216 bottomUp=1
alpha=[0,255] transparent=608 opaque=157 partial=1539 premultViolations=0

# --dpi-aware（模拟 LogonUI：PMv2 感知 -> 144 dpi -> 72px 档，即本机锁屏真正要的尺寸）
SetProcessDpiAwarenessContext(PMv2) = 1
hbmp 72x72 bpp=32
GetBitmapBufferValue hr=0x00000000 bytes=20776
header: size=40 72x72 planes=1 bpp=32 comp=0 sizeImage=20736 bottomUp=1
alpha=[0,255] transparent=1300 opaque=404 partial=3480 premultViolations=0
corner(BL)=0,0,0,0 corner(BR)=0,0,0,0 corner(TL)=0,0,0,0 corner(TR)=0,0,0,0
```

9256 = 40 + 48·48·4，20776 = 40 + 72·72·4；四角全 0（真透明）；
`premultViolations=0` 说明每个像素都满足 `RGB <= A`（预乘 alpha 的必要条件）。

### 4.2 锁屏真机（需要管理员 + 锁屏）

1. 管理员：`pwsh -File tools\register-cp.ps1`（把新 DLL 复制进 `C:\ProgramData\Absentia\cp`）。
2. Win+L 锁屏，看磁贴图标。
3. 看日志 `C:\ProgramData\Absentia\cp.log`：

```
tile(buffer) dpi=144 target=72 asset=72 bytes=20776   <- 主路径生效
GetBitmapBufferValue hr=0x00000000 bytes=20776
tile(hbmp) dpi=144 target=72 asset=72 hbmp=...        <- 只有回退时才出现
tile-legacy.flag 存在，回退 GetBitmapValue            <- 走了回退开关
```

## 五、回退

| 想要什么 | 怎么做 |
|---|---|
| 临时回退到老 `GetBitmapValue` 路径 | 在 `C:\ProgramData\Absentia\` 放一个空文件 `tile-legacy.flag`（下次锁屏即生效，不用重装） |
| 回到纯线稿图标 | `assets/render-icons.py` 里 `CP_VARIANT = "absentia-tile-v3"`，重新跑一遍脚本并重编译 |
| 完全卸载 CP | `tools\unregister-cp.ps1`（管理员） |
