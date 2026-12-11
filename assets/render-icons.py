#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Absentia 锁屏磁贴图标 —— 资产生成脚本（可重跑，输出确定）

源文件：absentia-tile.svg / absentia-tile-accent.svg（纯手工矢量，无外部素材）
渲染：Inkscape 命令行（--export-width/height 矢量直出，不经过位图缩放）
采样：ICO 由各尺寸独立渲染的 PNG 直接打包，避免小尺寸重采样发糊
附带：把 32/48 的 PNG 转成 C++ 字节数组 cp/AbsentiaCredentialProvider/TileImageData.h

用法：python render-icons.py
"""
import os
import struct
import subprocess
import sys

from PIL import Image

ASSETS = os.path.dirname(os.path.abspath(__file__))
INKSCAPE = r"C:\Program Files\Inkscape\bin\inkscape.com"
SIZES = (16, 24, 32, 48, 64)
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


def render_set(svg_name, prefix, sizes=SIZES, flat=False):
    svg_path = os.path.join(ASSETS, svg_name)
    result = {}
    for s in sizes:
        name = (prefix + ".png") if flat else ("%s-%d.png" % (prefix, s))
        out = os.path.join(ASSETS, name)
        render(svg_path, out, s)
        result[s] = out
    return result


def build_ico(png_by_size, ico_path):
    """手工写 ICO 容器：每个条目 32bpp BMP(DIB) + AND mask。

    不用 Pillow 的 ICO 保存，因为它从单张大图重采样，小尺寸会发糊。
    """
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
// 32 = 100% DPI 档，48 = 150%/200% DPI 档。Provider.cpp 按系统 DPI 选一份，
// 用 WIC 解码成 32bpp PBGRA 位图后交给 LogonUI（CPFT_TILE_IMAGE）。
#pragma once

"""


def write_cpp_header(png_by_size):
    parts = [HEADER_PROLOG]
    for size, name in ((32, "kTilePng32"), (48, "kTilePng48")):
        with open(png_by_size[size], "rb") as f:
            data = f.read()
        parts.append("// %dx%d PNG, %d bytes\n" % (size, size, len(data)))
        parts.append("static const unsigned char %s[] = {\n" % name)
        for i in range(0, len(data), 20):
            parts.append("    " + "".join("0x%02X," % b for b in data[i:i + 20]) + "\n")
        parts.append("};\n\n")
    with open(CP_HEADER, "w", encoding="utf-8", newline="\r\n") as f:
        f.write("".join(parts))
    print("  OK %s %dB" % (os.path.relpath(CP_HEADER, os.path.dirname(ASSETS)),
                           os.path.getsize(CP_HEADER)))


def build_preview(mono):
    """深色底总览图：模拟锁屏磁贴上的观感（1x 实际尺寸 + 4x 放大）。"""
    bg = (28, 28, 30, 255)
    canvas = Image.new("RGBA", (300, 212), bg)
    x = 18
    for s in (16, 24, 32, 48, 64):
        im = Image.open(mono[s]).convert("RGBA")
        canvas.alpha_composite(im, (x, 26))
        x += s + 16
    accent = Image.open(os.path.join(ASSETS, "absentia-tile-accent.png")).convert("RGBA")
    canvas.alpha_composite(accent.resize((48, 48), Image.LANCZOS), (18, 96))
    for i, s in enumerate((32, 48)):
        im = Image.open(mono[s]).convert("RGBA").resize((s * 2, s * 2), Image.LANCZOS)
        canvas.alpha_composite(im, (92 + i * 108, 96))
    out = os.path.join(ASSETS, "absentia-tile-preview.png")
    canvas.save(out)
    print("  OK %-28s %dx%d %6dB 深色底观感预览"
          % ("absentia-tile-preview.png", canvas.size[0], canvas.size[1], os.path.getsize(out)))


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


def main():
    print("== 渲染单色版（白） ==")
    mono = render_set("absentia-tile.svg", "absentia-tile", SIZES)
    for s, p in mono.items():
        verify(p, s)

    print("== 渲染强调色版 #5AA0FF ==")
    for s, p in render_set("absentia-tile-accent.svg", "absentia-tile-accent", (64,), flat=True).items():
        verify(p, s)

    print("== 观感预览 ==")
    build_preview(mono)

    print("== 生成 C++ 字节数组 ==")
    write_cpp_header(mono)

    print("== 打包 ICO（16/24/32/48/64） ==")
    ico = os.path.join(ASSETS, "absentia-tile.ico")
    build_ico(mono, ico)
    with Image.open(ico) as im:
        got = sorted(s[0] for s in im.info.get("sizes", []))
    print("  OK absentia-tile.ico %dB 条目=%s" % (os.path.getsize(ico), got))
    assert got == list(SIZES), got
    return 0


if __name__ == "__main__":
    sys.exit(main())
