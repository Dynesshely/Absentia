#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Absentia 锁屏磁贴图标 —— 资产生成脚本（可重跑，输出确定）

源文件（纯手工矢量，无外部素材）：
  absentia-tile-v3.svg       v3  扫描框 + 五官（当前 CP 内嵌版本）
  absentia-tile.svg          v1  脸轮廓 + 锁
  absentia-tile-v2-a.svg     v2A 脸轮廓 + 锁（细线精修）
  absentia-tile-v2-b.svg     v2B 取景框 + 锁
  absentia-tile-accent.svg   强调色 #5AA0FF

渲染：Inkscape 命令行（--export-width/height 矢量直出，不经过位图缩放）
ICO：各尺寸独立渲染后手工打包，避免小尺寸重采样发糊
C 数组：把内嵌版本的 48/96/144 三档 PNG 写进 TileImageData.h

为什么是 48/96/144（而不是 32/48）：
  LogonUI 的 V2 磁贴图标在 100% DPI 下就是 48x48。给 32x32 会被缩放，
  而 GDI 的 SRCCOPY 缩放路径不认 alpha —— 透明区会渲染成黑色方块。
  尺寸对齐后走的是 AlphaBlend，alpha 才生效。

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
# CP 内嵌档位：100% / 200% / 300% DPI
CP_SIZES = (48, 96, 144)
ALL_SIZES = tuple(sorted(set(ICO_SIZES) | set(CP_SIZES)))

CP_VARIANT = "absentia-tile-v3"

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


def render_set(svg_name, prefix, sizes, flat=False):
    svg_path = os.path.join(ASSETS, svg_name)
    result = {}
    for s in sizes:
        name = (prefix + ".png") if flat else ("%s-%d.png" % (prefix, s))
        out = os.path.join(ASSETS, name)
        render(svg_path, out, s)
        flatten_transparent(out)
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
// 三档位图对应 LogonUI 的磁贴图标尺寸：100% DPI = 48x48（V2 磁贴图标的基准尺寸），
// 200% = 96x96，300% = 144x144。尺寸必须与 LogonUI 的目标尺寸对齐，否则它会缩放位图，
// 而 GDI 的 SRCCOPY 缩放路径不识别 alpha 通道，透明背景会被画成黑色方块。
// Provider.cpp 里按系统 DPI 选一档，用 WIC 解码成 32bpp PBGRA 后交给 LogonUI。
#pragma once

"""


def write_cpp_header(png_by_size):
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
    with open(CP_HEADER, "w", encoding="utf-8", newline="\r\n") as f:
        f.write("".join(parts))
    print("  OK %s %dB" % (os.path.relpath(CP_HEADER, os.path.dirname(ASSETS)),
                           os.path.getsize(CP_HEADER)))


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


def _srccopy_view(im, bg):
    """模拟 LogonUI 的 SRCCOPY 绘制：alpha 被忽略，位图的 RGB 原样贴上去。

    CP 端解码后的位图里，alpha==0 的像素 RGB 已被填成磁贴底色，
    其余像素是预乘后的值；这里按同样规则还原，放大后重采样会破坏透明区
    RGB（Pillow 会把 alpha=0 的 RGB 清零），所以每个像素都重算一遍。
    """
    img = im.copy()
    px = img.load()
    w, h = img.size
    for y in range(h):
        for x in range(w):
            r, g, b, a = px[x, y]
            if a == 0:
                px[x, y] = (bg[0], bg[1], bg[2], 255)
            elif a == 255:
                px[x, y] = (r, g, b, 255)
            else:
                px[x, y] = ((r * a + 127) // 255, (g * a + 127) // 255, (b * a + 127) // 255, 255)
    return img


def build_preview(mono, prefix):
    """三联预览：
    上   深色底 + AlphaBlend 合成  -> 透明路径下锁屏应看到的样子
    中   深色底 + SRCCOPY 直贴    -> 当前真机实际走的样子（透明区=#1A1E24）
    下   浅色底 + SRCCOPY 直贴    -> 极端情况：壁纸很亮时能不能看
    """
    W = 660
    canvas = Image.new("RGBA", (W, 430), (26, 26, 28, 255))
    from PIL import ImageDraw
    d = ImageDraw.Draw(canvas)

    def strip(y, bg_color, mode, label):
        pad = Image.new("RGBA", (W, 96), bg_color + (255,))
        x = 20
        for s in (16, 24, 32, 48, 64):
            im = Image.open(mono[s]).convert("RGBA")
            pad.alpha_composite(im if mode == "blend" else _srccopy_view(im, bg_color), (x, 22))
            x += s + 14
        # 右侧 2x 放大
        im48 = Image.open(mono[48]).convert("RGBA").resize((96, 96), Image.LANCZOS)
        im96 = Image.open(mono[96]).convert("RGBA").resize((96, 96), Image.LANCZOS)
        for i, im in enumerate((im48, im96)):
            pad.alpha_composite(im if mode == "blend" else _srccopy_view(im, bg_color),
                                (330 + i * 110, 0))
        canvas.alpha_composite(pad, (0, y))
        d.text((20, y + 4), label, fill=(150, 200, 255, 255))

    strip(18, (26, 30, 36), "blend", "A  AlphaBlend 路径（透明区完全透明，理想情况）")
    strip(140, (26, 30, 36), "srccopy", "B  SRCCOPY 路径（真机现状：透明区显 #1A1E24）")
    strip(262, (208, 208, 214), "srccopy", "C  SRCCOPY + 浅色底（最坏情况参考）")

    out = os.path.join(ASSETS, prefix + "-preview.png")
    canvas.save(out)
    print("  OK %-28s %dx%d %6dB（AlphaBlend / SRCCOPY / 浅底 三联）"
          % (prefix + "-preview.png", canvas.size[0], canvas.size[1], os.path.getsize(out)))


def main():
    variants = [
        ("absentia-tile-v3.svg", "absentia-tile-v3", True),
        ("absentia-tile.svg", "absentia-tile", False),
        ("absentia-tile-v2-a.svg", "absentia-tile-v2-a", False),
        ("absentia-tile-v2-b.svg", "absentia-tile-v2-b", False),
    ]
    maps = {}
    for svg_name, prefix, _primary in variants:
        print("== 渲染 %s ==" % svg_name)
        m = render_set(svg_name, prefix, ALL_SIZES)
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
    build_preview(maps["absentia-tile-v3"], "absentia-tile-v3")

    print("== 生成 C++ 字节数组（嵌入版本：%s） ==" % CP_VARIANT)
    write_cpp_header(maps[CP_VARIANT])
    return 0


if __name__ == "__main__":
    sys.exit(main())
