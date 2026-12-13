# 锁屏磁贴图标（CPFT_TILE_IMAGE）透明问题 —— 逆向结论与现状

> 2026-12-13 复查。本文件记录「自带 CP 到底怎么画磁贴图标 / 为什么我们的不透明 /
> 现在怎么测」，代码在 `Provider.cpp` 的 tile image 段与 `TileImageData.h`（生成文件）。

## 一、逆向结论（有反汇编证据）

### 1.1 V3 接口的真实签名

`ICredentialProviderCredential3` 未公开，但 `credprovhost.dll`
（System32，导出 `DllGetClassObject`，含 `_GetGreetingRegkeyPath.GetLogonUIKeyPath`、
`CCredentialTileData::*`、`CFieldData::GetBitmapStream` 等函数名 —— 就是 LogonUI 的
CP 宿主）里有完整调用点：

```
1800183F8  lea  r8,  [rbp-0x71]      ; ppv
1800183FC  lea  rdx, [rip+0x3e30d]   ; -> IID {64A5010E-4363-41F8-9738-19045C20DABC}
180018403  mov  rcx, r14
180018406  mov  rax, rdi
180018409  call [CFG dispatch]        ; QueryInterface(IID_CredentialProviderCredential3)
...
180018429  mov  rcx, [rbp-0x71]       ; Credential3*
180018430  lea  r9,  [rsp+0x48]       ; arg4 = &pBuffer
180018435  lea  r8,  [rsp+0x44]       ; arg3 = &cbBuffer
18001843A  mov  edx, r15d             ; arg2 = fieldID
18001843D  mov  rax, [rax+0xa8]       ; vtable slot 21
180018444  call [CFG dispatch]        ; GetBitmapBufferValue(fieldID, &cb, &pb)
```

**结论**：`Credential3 = Credential2 + GetBitmapBufferValue(DWORD fieldID, DWORD* pcb,
BYTE** ppb)`，槽位 21（偏移 0xa8）。本项目当前声明与此一致。

### 1.2 缓冲区语义：raw DIB，宿主自己包 BMP 文件头

`credprovhost!0x1800186D0`（buffer 处理函数）逻辑：

1. `size <= 0x36 (54)` 直接丢弃；
2. 按魔数识别格式：`BM`(0x4D42) = BMP 文件 / `0xFFD8` = JPEG / `89 50 4E 47` = PNG /
   其余交给 `SHCreateMemStream + CreateXmlReader` 按 **SVG** 解析；
3. **都不识别（也就是 raw DIB）时**，走 `0x18001894E`：

```
18001894E  lea   r15d, [rsi+0xe]        ; size + 14
180018961  call  CoTaskMemAlloc         ; 分配 size+14
1800189A1  mov   eax, 0x4D42            ; bfType = 'BM'
1800189AA  mov   [rbp-0x6f], 0x36       ; bfOffBits = 54 (= 14 + 40)
1800189B1  mov   [rbp-0x77], r15d       ; bfSize = size+14
1800189BF  ... 写 14 字节 BITMAPFILEHEADER
1800189F8  lea   rcx, [rdi+0xe]         ; dst = buffer+14
180018A05  call  memcpy_s               ; 原样拷贝 DIB
180018A0A  mov   [rbx+0xd8], r15d       ; 保存 BMP 字节数
```

**结论**：V3 缓冲区就是 `BITMAPINFOHEADER(40) + 像素`，宿主会补 14 字节
`BITMAPFILEHEADER` 变成标准 BMP。本项目原先的 `40 + w*h*4`、`biSize=40`、
`BI_RGB`、`biHeight` 正数（自下而上）**格式是对的**（与自带 CP 的资源逐字段一致）。

### 1.3 自带 CP 的磁贴图到底是什么

`facecredentialprovider.dll / BioCredProv.dll / ngccredprov.dll / fidocredprov.dll /
credprovs.dll` **都不导入任何 GDI 绘图函数**（无 CreateDIBSection / CreateCompatibleBitmap /
LoadImage），它们不可能创建 HBITMAP。它们的磁贴图是 DLL 里的 `RT_BITMAP` 资源：

| DLL | 资源 | 尺寸 | 格式 | 颜色 |
| --- | --- | --- | --- | --- |
| facecredentialprovider | #1001 | 72×72 | 32bpp BI_RGB，biSizeImage=20738 | 只有 #474747 / #FFFFFF 等 17 色，**alpha 全 0** |
| ngccredprov | #1000/#1001/#1002 | 72×72 | 同上 | 2 色（#474747 底 + #FFFFFF 图），alpha 全 0 |
| BioCredProv | #1001 | 72×72 | 同上 | 同 face |
| fidocredprov | #100 | 48×48 | 同上 | 同 face |
| credprovs（自带密码 CP） | #13500 | 72×72 | **24bpp**（无 alpha 通道） | 灰度图 |

注意 **#474747 就是 matte 底色**（Windows 锁屏磁贴的深灰圆角卡片色），白色是图标本体。

**结论**：Windows 自带的解锁方式，磁贴图本身就是「深灰方底 + 白色图形」，
**alpha 全 0（或根本没有 alpha）**。也就是说 —— 它们看起来"透明"，是因为深灰底
和深色锁屏背景融为一体，**不是 alpha 合成出来的真透明**。用户看到的"自带 CP
能透明"是观感，不是机制。

这也解释了为什么 LogonUI 把 BMP 的 alpha 当保留位：它的 tile 位图链路
（`CFieldData::GetBitmapStream` → BMP stream → 解码）本来就是为"不透明贴图"设计的。

### 1.4 唯一可能真透明的路径：PNG

`credprovhost` 的 `hasKnownImageFormat` 分支对 **PNG 魔数** 的 buffer **原样保存、
不加 BMP 头**（`0x1800188F6` 只做 `CoTaskMemAlloc(size)` + `memcpy`），之后作为
图像流交给 WIC/D2D 解码。PNG 的 alpha 是有语义的，这条路上 alpha 不会被 BMP 语义吞掉。

所以本轮把 `GetBitmapBufferValue` 的默认返回改成 **内嵌 PNG 的原始文件字节**。

## 二、现在的实现

```
GetBitmapBufferValue（V3，槽位 21）
  ├─ 默认 "png"：直接交 TileImageData.h 里那一档 PNG 文件字节（89 50 4E 47）
  │                宿主识别为 PNG -> 原样透传 -> WIC 解码 -> alpha 保留
  └─ 其它模式见下（tile-mode.txt）

GetBitmapValue（老接口，兜底）
  └─ 32bpp DIBSection，预乘 alpha，透明区统一填 kTileTransparentFillBgr
     （v5 图标 -> #1A1E24 深灰；丢弃 alpha 时是「深灰底 + 白图」，不是白板也不是黑块）
```

### 实验开关（不用重装 DLL）

写 `C:\ProgramData\Absentia\tile-mode.txt`（Users 可写），下次锁屏生效：

| 内容 | buffer 返回 | hbmp 返回 | 用途 |
| --- | --- | --- | --- |
| `png`（默认/文件不存在） | PNG 文件字节 | 正常 | 主方案：验证 PNG 路径是否保留 alpha |
| `dib` | BITMAPINFOHEADER + 预乘像素（自下而上） | 正常 | 旧方案对照 |
| `dib-topdown` | 同上，biHeight 为负 | 正常 | 验证行序 |
| `dib-straight` | 同上，非预乘 alpha | 正常 | 验证预乘 |
| `hbmp-only` | `E_NOTIMPL` | 正常 | 只走老 HBITMAP |
| `buffer-only` | DIB | `E_NOTIMPL` | 只给 DIB buffer |
| `png-only` | PNG | `E_NOTIMPL` | **决定性实验**：只给 PNG buffer，看磁贴还有没有图标 |

日志 `C:\ProgramData\Absentia\cp.log` 每次回调都会打：
`buffer-caller frame[i] 模块+偏移`（调用栈，定位到底谁在调）、
`GetBitmapBufferValue ok mode=... bytes=...`。

## 三、离线验证（已做）

探针 `tileprobe2.exe`（源码在 `.meta/dynesshely/absentia/verify/2026-12-13-tile-transparent/`）
直接 LoadLibrary 编译产物，走 QI(V3)，实测：

```
mode png, DPI 96  : bytes=682  magic=89504E47  WIC 48x48 transparent=1628 opaque=392
mode png, DPI 144 : bytes=1021 magic=89504E47  WIC 72x72 transparent=3691 opaque=1064 corner=0,0,0,0
mode dib          : bytes=20776 size=40 72x72 bpp=32 comp=0 premultViolations=0
mode dib-topdown  : biHeight=-72
mode dib-straight : premultViolations=429（符合非预乘）
mode hbmp-only    : GetBitmapBufferValue hr=0x80004001
mode buffer-only  : GetBitmapValue hr=0x80004001
mode png-only     : GetBitmapValue hr=0x80004001, buffer=1021B PNG 72x72 corner=0,0,0,0
```

## 四、真机验证（需要管理员 + 一次锁屏）

1. 管理员把 `artifacts\cp\AbsentiaCredentialProvider.dll` 复制到
   `C:\Program Files\Absentia\cp\`；
2. Win+L 锁屏，看磁贴图标：
   - **A**：白色圆脸 + 四角扫描线浮在壁纸上（无方底）→ 成功，收工；
   - **B**：深灰方块 + 白色图案 → 走的是 hbmp 兜底，把 `tile-mode.txt` 写成
     `buffer-only` 再锁一次：
     - 图标完全消失 → tile 用的就是 buffer，只是解码端丢了 alpha
       （此时 PNG 也没用，说明该 build 的宿主不支持 PNG buffer）；
     - 图标还是深灰方块 → tile 用的是 hbmp，buffer 只用于别处（UAC/凭据 UI）。
   - **C**：图标变空白/错位 → PNG 被识别但解码失败，回到 `dib` 对照。

## 五、回退

| 想要什么 | 怎么做 |
| --- | --- |
| 强制回老 HBITMAP | `tile-mode.txt` 写 `hbmp-only`，或放空文件 `tile-legacy.flag` |
| 换回 v4 卡片图标 | `assets/render-icons.py` 里 `CP_VARIANT = "absentia-tile-v4"`，重跑脚本并重编译 |
| 完全卸载 CP | `tools\unregister-cp.ps1`（管理员） |
