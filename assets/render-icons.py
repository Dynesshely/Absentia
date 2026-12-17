#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Absentia 锁屏磁贴图标 —— 资产生成脚本（可重跑，输出确定）

源文件（纯手工矢量，无外部素材）：
  absentia-tile-v6.svg       v6  Glimpse / 一瞥（品牌主 Logo：应用 / 托盘 / 安装器，**不是 CP 磁贴**）：墨底圆角方砖 + 骨白方印 + 雾蓝斜缝
  absentia-tile-v6-mono.svg  v6  单色版（深底用墨色，无底块；仅源文件，不参与渲染）
  absentia-tile-v6-mono-light.svg  v6  单色版（深底用骨白，无底块；仅源文件，不参与渲染）
  absentia-tile-v5.svg       v5  白色笑脸 + 四角扫描线（纯透明，无卡片）—— **CP 磁贴内嵌版本；不要换成品牌 Logo**
  absentia-tile-v4.svg       v4  圆角卡片 + 扫描框 + 五官
  absentia-tile-v3.svg       v3  扫描框 + 五官（纯线稿，无卡片）
  absentia-tile.svg          v1  脸轮廓 + 锁
  absentia-tile-v2-a.svg     v2A 脸轮廓 + 锁（细线精修）
  absentia-tile-v2-b.svg     v2B 取景框 + 锁
  absentia-tile-accent.svg   旧强调色 #5AA0FF（v5 时代，历史）

渲染：Inkscape 命令行（--export-width/height 矢量直出，不经过位图缩放）
ICO：各尺寸独立渲染后手工打包，避免小尺寸重采样发糊
C 数组：把内嵌版本的 48/60/72/84/96/120/144 七档 PNG 写进 TileImageData.h

为什么是 48/60/72/84/96/120/144（7 档，而不是 48/96/144 三档）：
  LogonUI 的 V2 磁贴图标是 48 DIP（100% DPI = 48x48，见 Credential Provider
  Technical Reference），实际像素尺寸 = 48 * dpi / 96。给错尺寸会触发宿主自己
  缩放，而 GDI 的 SRCCOPY 缩放路径不认 alpha —— 透明区会渲染成黑色方块。
  所以这里按常见缩放比（100/125/150/175/200/250/300%）逐档矢量直出。
  重要：150% DPI（144 dpi）要的是 48*1.5 = 72，不是 96 —— 旧的三档算法在
  150% 下必然选错，这是锁屏黑底一直没修干净的直接原因之一。

用法：python render-icons.py
"""
import os
import struct
import subprocess
import sys

from PIL import Image

ASSETS = os.path.dirname(os.path.abspath(__file__))
INKSCAPE = r"C:\Program Files\Inkscape\bin\inkscape.com"
ICO_SIZES = (16, 24, 32, 48, 64)
# CP 内嵌档位：48 DIP × 常见缩放比（100%/125%/150%/175%/200%/250%/300%）
CP_SIZES = (48, 60, 72, 84, 96, 120, 144)
ALL_SIZES = tuple(sorted(set(ICO_SIZES) | set(CP_SIZES)))

# ============================================================================
# 警告：CP 磁贴（CPFT_TILE_IMAGE）不是品牌 Logo，固定保持 v5「白色笑脸 + 四角扫描线」。
#
# 2026-12-17 的教训：Logo 定稿换成 Glimpse / 一瞥（v6）时，子智能体顺手把 CP_VARIANT
# 也改成了 v6，登录界面磁贴上的「人脸扫描线」于是被换成了品牌方砖。
# 品牌 Logo 只用于 src/Absentia.App/assets/app.ico（应用 / 托盘 / 安装器）与 README。
# 不要再把 CP_VARIANT 改成 v6；只有用户明确要求修改 CP 磁贴图标时才动它，并在真机确认。
# ============================================================================
CP_VARIANT = "absentia-tile-v5"

CP_HEADER = os.path.join(
    os.path.dirname(ASSETS), "cp", "AbsentiaCredentialProvider", "TileImageData.h")


def render(svg_path, out_path, size):
    cmd = [
        INKSCAPE, svg_path,
        "--export-type=png",
        "--export-filename=" + out_path,
        "--export-width=%d" % size,
        "--export-height=%d" % size,
    ]
    subprocess.run(cmd, check=True, capture_output=True)


# ---------------------------------------------------------------------------
# 透明像素的 RGB 底色
#
# LogonUI 画 CPFT_TILE_IMAGE 走的是 SRCCOPY（真机日志已确认：alpha 通道完好，
# 但位图被原样拷贝），所以 alpha=0 的像素会连同 RGB 一起贴到屏幕上。
# 如果透明像素的 RGB 是 0，锁屏上就是一个黑色方块。
#
# 因此把 alpha=0 的像素 RGB 统一刷成磁贴底色 #1A1E24 (26,30,36)：
#   - SRCCOPY 路径：显示为深灰底，不再是黑块
#   - AlphaBlend 路径：alpha 仍然是 0，但预乘混合会把它算成 "Src.RGB + Dst"，
#     会略微提亮背景（这是预乘语义的固有限制，无法同时完美兼容两条路径）
# ---------------------------------------------------------------------------
TRANSPARENT_RGB = (26, 30, 36)

# v6（Glimpse）的方砖本体就是墨色 #0C1520：外角 alpha=0 的 RGB 也要刷成同一墨色，
# 否则 SRCCOPY 丢弃 alpha 时会在圆角外侧露出一圈旧底色 #1A1E24。
TRANSPARENT_RGB_V6 = (12, 21, 32)

# 各变体透明区 RGB 的覆盖值（未列出的沿用旧底色 #1A1E24；v5 单独清零）。
TRANSPARENT_RGB_BY_VARIANT = {
    "absentia-tile-v6": TRANSPARENT_RGB_V6,
}


def flatten_transparent(path, bg=TRANSPARENT_RGB):
    """把 alpha==0 的像素 RGB 设为磁贴底色，alpha 保持 0。"""
    img = Image.open(path).convert("RGBA")
    px = img.load()
    w, h = img.size
    changed = 0
    for y in range(h):
        for x in range(w):
            r, g, b, a = px[x, y]
            if a == 0 and (r, g, b) != bg:
                px[x, y] = (bg[0], bg[1], bg[2], 0)
                changed += 1
    if changed:
        img.save(path)
    return changed


def clear_transparent_rgb(path):
    """把 alpha==0 的像素 RGB 清零（v5 要求「透明 = 0,0,0,0」）。

    Inkscape 导出的 PNG 里透明区 RGB 是 (80,80,80)（它把画布底色写进了像素），
    这类像素在丢弃 alpha 的渲染路径上会变成一块灰方块。v5 要求干净的全透明，
    所以渲染后统一清零。
    """
    img = Image.open(path).convert("RGBA")
    px = img.load()
    w, h = img.size
    changed = 0
    for y in range(h):
        for x in range(w):
            r, g, b, a = px[x, y]
            if a == 0 and (r, g, b) != (0, 0, 0):
                px[x, y] = (0, 0, 0, 0)
                changed += 1
    if changed:
        img.save(path)
    return changed


def render_set(svg_name, prefix, sizes, flat=False, flatten=True, clear_transparent=False,
               transparent_rgb=TRANSPARENT_RGB):
    svg_path = os.path.join(ASSETS, svg_name)
    result = {}
    for s in sizes:
        name = (prefix + ".png") if flat else ("%s-%d.png" % (prefix, s))
        out = os.path.join(ASSETS, name)
        render(svg_path, out, s)
        if clear_transparent:
            clear_transparent_rgb(out)
        elif flatten:
            flatten_transparent(out, transparent_rgb)
        result[s] = out
    return result


def build_ico(png_by_size, ico_path):
    """手工写 ICO 容器：每个条目 32bpp BMP(DIB) + AND mask。"""
    entries = []
    for size in sorted(png_by_size):
        img = Image.open(png_by_size[size]).convert("RGBA")
        if img.size != (size, size):
            raise ValueError("%s 尺寸不符 %s" % (png_by_size[size], img.size))
        w, h = img.size
        px = img.load()

        xor = bytearray()
        for y in range(h - 1, -1, -1):
            for x in range(w):
                r, g, b, a = px[x, y]
                xor += bytes((b, g, r, a))

        mask_row = (w + 31) // 32 * 4
        and_mask = bytearray(mask_row * h)
        for y in range(h):
            row = (h - 1 - y) * mask_row
            for x in range(w):
                if px[x, y][3] == 0:
                    and_mask[row + x // 8] |= 0x80 >> (x % 8)

        bih = struct.pack("<IiiHHIIiiII", 40, w, h * 2, 1, 32, 0, len(xor), 0, 0, 0, 0)
        entries.append((size, bih + bytes(xor) + bytes(and_mask)))

    header = struct.pack("<HHH", 0, 1, len(entries))
    offset = 6 + 16 * len(entries)
    directory = b""
    blobs = b""
    for size, data in entries:
        dim = 0 if size >= 256 else size
        directory += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
        blobs += data
    with open(ico_path, "wb") as f:
        f.write(header + directory + blobs)


HEADER_PROLOG = """// TileImageData.h -- Absentia 锁屏磁贴图标（PNG 字节数组，供 WIC 运行时解码）
//
// 本文件由 assets/render-icons.py 自动生成，请勿手改。
// 重新生成：cd assets && python render-icons.py
//
// !! 不要把这个磁贴图标换成品牌主 Logo !!
// 这是 LogonUI 锁屏磁贴（CPFT_TILE_IMAGE）的图标，固定使用 v5「白色笑脸 + 四角扫描线」。
// 品牌 Glimpse / 一瞥（v6）只用于 src/Absentia.App/assets/app.ico、托盘与安装器。
// 2026-12-17 曾因 Logo 定稿误将 CP_VARIANT 从 v5 改成 v6；不要再改回去。
// 如需更换：只改 assets/render-icons.py 的 CP_VARIANT 并重跑，勿手改本文件。
//
// 每一档都是「48 DIP 磁贴图标」在某个缩放比下的精确像素尺寸（48 * dpi / 96）：
//   48 = 100%  60 = 125%  72 = 150%  84 = 175%  96 = 200%  120 = 250%  144 = 300%
// 尺寸必须与 LogonUI 要的尺寸一致：对不上时宿主会缩放，而 GDI 的 SRCCOPY
// 缩放路径不识别 alpha 通道，透明背景就变成黑色方块。
// Provider.cpp 按系统 DPI 取一档，WIC 解码成 32bpp BGRA，再交给
// ICredentialProviderCredential3::GetBitmapBufferValue（BITMAPINFO + 预乘 alpha）。
#pragma once

struct TilePngAsset
{
    unsigned size;               // 边长（像素），同时也是 48 * dpi / 96 的目标值
    const unsigned char* data;   // PNG 字节
    unsigned length;
};

"""


def transparent_fill_bgr(png_path):
    """老 SRCCOPY 路径用的「透明区填充色」= 图形本体的预乘平均色。

    只统计「半透明、且不是高亮图形」的像素：v4 的卡片本体（alpha≈209、深色）会命中，
    纯线稿（v3，只有 alpha=0/部分/255 的白色线条）不命中，回落到 #1A1E24。
    这样丢弃 alpha 时圆角外侧与卡片本体颜色接近，不会有「卡片套在方框里」的接缝。
    """
    img = Image.open(png_path).convert("RGBA")
    px = img.load()
    w, h = img.size
    sb = sg = sr = n = 0
    for y in range(h):
        for x in range(w):
            r, g, b, a = px[x, y]
            if a == 0 or a >= 250:
                continue
            if max(r, g, b) > 200:
                continue
            sb += b * a // 255
            sg += g * a // 255
            sr += r * a // 255
            n += 1
    if n == 0:
        return None, 0
    return (sr // n, sg // n, sb // n), n


def write_cpp_header(png_by_size, fill, samples):
    """fill/samples 来自 main() 对 CP_VARIANT 的透明区底色判定（samples=None 表示固定品牌色）。"""
    parts = [HEADER_PROLOG]
    for size in CP_SIZES:
        with open(png_by_size[size], "rb") as f:
            data = f.read()
        name = "kTilePng%d" % size
        parts.append("// %dx%d PNG, %d bytes\n" % (size, size, len(data)))
        parts.append("static const unsigned char %s[] = {\n" % name)
        for i in range(0, len(data), 20):
            parts.append("    " + "".join("0x%02X," % b for b in data[i:i + 20]) + "\n")
        parts.append("};\n\n")

    parts.append("// 老 HBITMAP 路径的透明区填充色（BGRA）。\n")
    if samples is None:
        parts.append("// v6（Glimpse）：由变体固定为方砖墨色 RGB(%d,%d,%d)，与透明区 RGB 一致。\n"
                     % (fill[0], fill[1], fill[2]))
    else:
        parts.append("// 生成时取样 %d 个「半透明且非高亮」像素得到 RGB(%d,%d,%d)。\n"
                     % (samples, fill[0], fill[1], fill[2]))
    parts.append("static const unsigned char kTileTransparentFillBgr[3] = { %d, %d, %d };\n\n"
                 % (fill[2], fill[1], fill[0]))

    parts.append("// 按 DPI 选档时用这张表：先找精确匹配，找不到取比目标大的最小一档\n")
    parts.append("static const TilePngAsset kTilePngAssets[] =\n{\n")
    for size in CP_SIZES:
        parts.append("    { %3d, kTilePng%-3d, sizeof(kTilePng%-3d) },\n" % (size, size, size))
    parts.append("};\n\n")
    parts.append("static const unsigned kTilePngAssetCount =\n")
    parts.append("    (unsigned)(sizeof(kTilePngAssets) / sizeof(kTilePngAssets[0]));\n")

    with open(CP_HEADER, "w", encoding="utf-8", newline="\r\n") as f:
        f.write("".join(parts))
    print("  OK %s %dB" % (os.path.relpath(CP_HEADER, os.path.dirname(ASSETS)),
                           os.path.getsize(CP_HEADER)))
    print("     透明区填充色（老路径兜底）RGB(%d,%d,%d)  取样=%s"
          % (fill[0], fill[1], fill[2], "固定" if samples is None else samples))


def verify(path, size=None):
    img = Image.open(path)
    img.load()
    assert img.mode == "RGBA", "%s 不是 RGBA: %s" % (path, img.mode)
    if size:
        assert img.size == (size, size), "%s 尺寸错: %s" % (path, img.size)
    alpha = img.getchannel("A")
    lo, hi = alpha.getextrema()
    assert hi > 0, "%s 全透明（空图）" % path
    assert lo < 255, "%s 无透明背景" % path
    covered = sum(1 for v in alpha.get_flattened_data() if v > 8)
    print("  OK %-28s %dx%d %6dB 实心像素=%d"
          % (os.path.basename(path), img.size[0], img.size[1], os.path.getsize(path), covered))


def _srccopy_view(im, fill=TRANSPARENT_RGB):
    """模拟「alpha 被丢弃」的绘制方式（GDI SRCCOPY / StretchBlt）。

    CP 交给老接口 GetBitmapValue 的位图里，alpha==0 的像素 RGB 已被填成
    图形本体的平均色，其余像素是预乘后的值；丢弃 alpha 后就等于把这些 RGB
    原样贴到屏幕上 —— 也就是老路径在锁屏上的样子。
    """
    img = im.copy()
    px = img.load()
    w, h = img.size
    for y in range(h):
        for x in range(w):
            r, g, b, a = px[x, y]
            if a == 0:
                px[x, y] = (fill[0], fill[1], fill[2], 255)
            elif a == 255:
                px[x, y] = (r, g, b, 255)
            else:
                px[x, y] = ((r * a + 127) // 255, (g * a + 127) // 255, (b * a + 127) // 255, 255)
    return img


def _gradient(size, top, bottom):
    """竖向渐变墙纸，用来看透明区到底透没透。"""
    from PIL import ImageDraw
    im = Image.new("RGBA", (size[0], size[1]), top + (255,))
    d = ImageDraw.Draw(im)
    for y in range(size[1]):
        t = y / max(1, size[1] - 1)
        c = tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(3))
        d.line([(0, y), (size[0], y)], fill=c + (255,))
    return im


def _label_font(px=14):
    from PIL import ImageFont
    for cand in (r"C:\Windows\Fonts\msyh.ttc", r"C:\Windows\Fonts\simhei.ttf"):
        try:
            return ImageFont.truetype(cand, px)
        except Exception:
            continue
    return ImageFont.load_default()


def build_preview(mono, prefix, fill=None):
    if fill is None:
        fill = TRANSPARENT_RGB
    """四联预览（每联都画 48/60/72/96 四档 + 72 与 96 的 2x 放大）：

    A  深色墙纸 + alpha 合成   -> V3 缓冲区路径生效时锁屏上应看到的样子
    B  浅色墙纸 + alpha 合成   -> 同上，浅色墙纸下的对照
    C  浅色墙纸 + 丢弃 alpha   -> 老 GetBitmapValue 路径（透明区显 #1A1E24 方块）
    D  深色墙纸 + 丢弃 alpha   -> 上一轮修复后的真机样子
    """
    from PIL import ImageDraw
    W, STRIP = 800, 200
    dark = ((24, 28, 34), (52, 60, 74))
    light = ((226, 234, 246), (255, 255, 255))
    canvas = Image.new("RGBA", (W, STRIP * 4), (18, 18, 20, 255))
    d = ImageDraw.Draw(canvas)
    font = _label_font(15)

    def strip(idx, wall, blend, label):
        y0 = idx * STRIP
        pad = _gradient((W, STRIP), wall[0], wall[1])
        x = 24
        for s in (48, 60, 72, 96):
            im = Image.open(mono[s]).convert("RGBA")
            pad.alpha_composite(im if blend else _srccopy_view(im, fill), (x, (STRIP - s) // 2))
            x += s + 16
        # 右侧：72 与 96 各放大到 192 显示（strip 高 200，放得下）
        for i, s in enumerate((72, 96)):
            im = Image.open(mono[s]).convert("RGBA").resize((192, 192), Image.LANCZOS)
            pad.alpha_composite(im if blend else _srccopy_view(im, fill), (392 + i * 204, 4))
        canvas.alpha_composite(pad, (0, y0))
        d.text((24, y0 + 8), label, fill=(255, 255, 255, 240), font=font)

    strip(0, dark, True, "A  深色墙纸 + 保留 alpha（V3 缓冲区路径，期望效果）")
    strip(1, light, True, "B  浅色墙纸 + 保留 alpha（同上）")
    strip(2, light, False, "C  浅色墙纸 + 丢弃 alpha（老 HBITMAP 路径：透明区 = #%02X%02X%02X 方块）"
          % (fill[0], fill[1], fill[2]))
    strip(3, dark, False, "D  深色墙纸 + 丢弃 alpha（上一轮修复后的真机表现）")

    out = os.path.join(ASSETS, prefix + "-preview.png")
    canvas.save(out)
    print("  OK %-28s %dx%d %6dB（alpha / 丢 alpha × 深/浅墙纸 四联）"
          % (prefix + "-preview.png", canvas.size[0], canvas.size[1], os.path.getsize(out)))


def main():
    variants = [
        # v6：Glimpse / 一瞥。墨底圆角方砖：外角透明区的 RGB 填墨色 #0C1520（alpha 仍为 0）
        ("absentia-tile-v6.svg", "absentia-tile-v6", True),
        # v5：纯透明背景，透明像素 RGB 必须是 0 —— 不跑 flatten_transparent
        ("absentia-tile-v5.svg", "absentia-tile-v5", True),
        ("absentia-tile-v4.svg", "absentia-tile-v4", False),
        ("absentia-tile-v3.svg", "absentia-tile-v3", False),
        ("absentia-tile.svg", "absentia-tile", False),
        ("absentia-tile-v2-a.svg", "absentia-tile-v2-a", False),
        ("absentia-tile-v2-b.svg", "absentia-tile-v2-b", False),
    ]
    maps = {}
    for svg_name, prefix, _primary in variants:
        print("== 渲染 %s ==" % svg_name)
        # v5 要求透明区 RGB=0：既不能刷成卡片底色，还要把 Inkscape 的 (80,80,80) 清零；
        # v6 的透明外角则刷成方砖墨色 #0C1520（TRANSPARENT_RGB_BY_VARIANT）。
        clear = prefix == "absentia-tile-v5"
        m = render_set(svg_name, prefix, ALL_SIZES,
                       flatten=not clear,
                       clear_transparent=clear,
                       transparent_rgb=TRANSPARENT_RGB_BY_VARIANT.get(prefix, TRANSPARENT_RGB))
        for s, p in m.items():
            verify(p, s)
        maps[prefix] = m

        print("== 打包 %s.ico ==" % prefix)
        ico = os.path.join(ASSETS, prefix + ".ico")
        build_ico({s: m[s] for s in ICO_SIZES}, ico)
        with Image.open(ico) as im:
            got = sorted(s[0] for s in im.info.get("sizes", []))
        print("  OK %-28s %dB 条目=%s" % (prefix + ".ico", os.path.getsize(ico), got))
        assert got == list(ICO_SIZES), got

    print("== 渲染强调色版 #5AA0FF ==")
    for s, p in render_set("absentia-tile-accent.svg", "absentia-tile-accent", (64,), flat=True).items():
        verify(p, s)

    print("== 预览图 ==")
    if CP_VARIANT in TRANSPARENT_RGB_BY_VARIANT:
        preview_fill, preview_samples = TRANSPARENT_RGB_BY_VARIANT[CP_VARIANT], None
    else:
        preview_fill, preview_samples = transparent_fill_bgr(maps[CP_VARIANT][CP_SIZES[-1]])
        if preview_fill is None:
            preview_fill = TRANSPARENT_RGB
    build_preview(maps[CP_VARIANT], CP_VARIANT, preview_fill)

    print("== 生成 C++ 字节数组（嵌入版本：%s） ==" % CP_VARIANT)
    write_cpp_header(maps[CP_VARIANT], preview_fill, preview_samples)
    return 0


if __name__ == "__main__":
    sys.exit(main())
