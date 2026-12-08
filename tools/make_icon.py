#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
Win11 工具箱图标生成器。

设计：Windows 11 Fluent 观感的深色圆角砖 + 青色（应用强调色 #60CDFF）开口扳手。
所有形状先用数学方式在 2 倍超采样画布上画好，再缩小，边缘干净；
最后导出多尺寸 PNG 与一份含 16~256 多档的 .ico（小尺寸用 DIB，大尺寸用 PNG）。

用法： python tools/make_icon.py
输出： src/Win11Toolbox/Assets/logo*.png、app.ico、data/tmp/icon-preview.png
"""

import io
import math
import os
import struct

from PIL import Image, ImageDraw, ImageFilter

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ASSETS = os.path.join(ROOT, "src", "Win11Toolbox", "Assets")
PREVIEW = os.path.join(ROOT, "src", "Win11Toolbox", "data", "tmp")

S = 1024          # 逻辑尺寸
K = 2             # 超采样倍数
N = S * K         # 实绘尺寸

# ---------- 配色（与应用主题一致） ----------
TILE_TOP = (44, 54, 68)        # #2C3644
TILE_BOT = (14, 17, 22)        # #0E1116
ACCENT = (96, 205, 255)        # #60CDFF
GLYPH_TOP = (198, 244, 255)    # #C6F4FF
GLYPH_MID = (106, 211, 252)    # #6AD3FC
GLYPH_BOT = (38, 148, 216)     # #2694D8


def lerp(a, b, t):
    return tuple(int(round(a[i] + (b[i] - a[i]) * t)) for i in range(3))


def diagonal_gradient(size, c0, c1, c_mid=None):
    """沿左上→右下做渐变。先画 256 再放大，够平滑且快。"""
    small = Image.new("RGB", (256, 256))
    px = small.load()
    for y in range(256):
        for x in range(256):
            t = (x + y) / 510.0
            if c_mid is None:
                px[x, y] = lerp(c0, c1, t)
            else:
                px[x, y] = lerp(c0, c_mid, t / 0.5) if t < 0.5 else lerp(c_mid, c1, (t - 0.5) / 0.5)
    return small.resize((size, size), Image.BICUBIC)


def radial(size, center, radius, color, peak_alpha):
    """径向柔光，返回 RGBA。"""
    small = Image.new("L", (128, 128))
    px = small.load()
    cx, cy = center
    for y in range(128):
        for x in range(128):
            dx = (x / 127.0 - cx) * size
            dy = (y / 127.0 - cy) * size
            d = math.hypot(dx, dy) / (radius * size)
            px[x, y] = 0 if d >= 1 else int(peak_alpha * (1 - d) ** 2.0)
    mask = small.resize((size, size), Image.BICUBIC)
    layer = Image.new("RGBA", (size, size), color + (0,))
    layer.putalpha(mask)
    return layer


def wrench_mask(size):
    """
    开口扳手：宽扁的头部（两侧近乎直边）+ U 形开口 + 圆角手柄，朝上。
    头部用圆角矩形而不是圆：圆做出来的"嘴"像月牙缺角，矩形才有扳手那种平直的两爪。
    """
    k = size / S
    m = Image.new("L", (size, size), 0)
    d = ImageDraw.Draw(m)

    cx, cy = 512 * k, 330 * k
    hw = 78 * k                       # 半柄宽
    half_w = 202 * k                  # 头部半宽
    top = cy - 228 * k                # 头顶
    bottom = cy + 120 * k             # 头底（与手柄重叠）

    # 头部：宽扁圆角矩形
    d.rounded_rectangle([cx - half_w, top, cx + half_w, bottom], radius=122 * k, fill=255)

    # U 形开口（左上角伸到画布外，保证顶部完全敞开）
    d.rounded_rectangle(
        [cx - 100 * k, top - 200 * k, cx + 100 * k, cy - 66 * k],
        radius=100 * k, fill=0,
    )

    # 手柄
    d.rounded_rectangle([cx - hw, cy + 30 * k, cx + hw, 985 * k], radius=hw, fill=255)
    return m


def fit(mask, box):
    """裁到内容包围盒，等比缩放到 box 见方内，居中放到 N×N 画布。"""
    bbox = mask.getbbox()
    cropped = mask.crop(bbox)
    w, h = cropped.size
    scale = box / max(w, h)
    nw, nh = max(1, int(w * scale)), max(1, int(h * scale))
    cropped = cropped.resize((nw, nh), Image.LANCZOS)
    canvas = Image.new("L", (N, N), 0)
    canvas.paste(cropped, ((N - nw) // 2, (N - nh) // 2))
    return canvas


def build_master(small=False):
    """
    small=True 用于 16/20/24/32 这类小尺寸：去掉外辉光与柔光、放大图形。
    小图标不是大图标等比缩小 —— 辉光和投影缩到 16px 就只是一层脏雾。
    """
    canvas = Image.new("RGBA", (N, N), (0, 0, 0, 0))

    # 1) 圆角砖
    inset = (10 if small else 28) * K
    radius = (236 if small else 226) * K
    tile_mask = Image.new("L", (N, N), 0)
    ImageDraw.Draw(tile_mask).rounded_rectangle(
        [inset, inset, N - inset, N - inset], radius=radius, fill=255
    )
    bg = diagonal_gradient(N, TILE_TOP, TILE_BOT)
    tile = Image.new("RGBA", (N, N), (0, 0, 0, 0))
    tile.paste(bg, (0, 0), tile_mask)

    # 2) 左上柔光 + 中央青色辉光
    tile = Image.alpha_composite(
        tile, radial(N, (0.30, 0.16), 0.75, (255, 255, 255), 34 if not small else 26)
    )
    tile = Image.alpha_composite(
        tile, radial(N, (0.52, 0.46), 0.58, ACCENT, 30 if not small else 18)
    )

    # 3) 内描边（一层很淡的白，让砖有厚度）
    stroke = Image.new("L", (N, N), 0)
    ImageDraw.Draw(stroke).rounded_rectangle(
        [inset, inset, N - inset, N - inset], radius=radius, outline=255,
        width=int((2.5 if not small else 5) * K)
    )
    edge = Image.new("RGBA", (N, N), (255, 255, 255, 46 if not small else 60))
    edge.putalpha(stroke)
    tile = Image.alpha_composite(tile, edge)
    tile.putalpha(tile_mask)

    # 4) 扳手：旋转 38°，缩放到 66% 砖宽
    g = wrench_mask(N)
    g = g.rotate(-40, resample=Image.BICUBIC, expand=False, center=(N / 2, N / 2))
    g = fit(g, (790 if small else 680) * K)

    # 投影
    shadow_mask = Image.new("L", (N, N), 0)
    shadow_mask.paste(g, (0, int((6 if small else 16) * K)))
    shadow_mask = shadow_mask.filter(ImageFilter.GaussianBlur((10 if small else 18) * K))
    shadow = Image.new("RGBA", (N, N), (0, 0, 0, 0))
    shadow.paste((0, 0, 0, 95), (0, 0), shadow_mask)

    # 外辉光（小尺寸不用：缩到 16px 只会让轮廓发糊）
    if not small:
        glow_mask = g.filter(ImageFilter.GaussianBlur(30 * K))
        glow = Image.new("RGBA", (N, N), ACCENT + (0,))
        glow.putalpha(glow_mask.point(lambda v: int(v * 0.30)))
    else:
        glow = Image.new("RGBA", (N, N), (0, 0, 0, 0))

    # 渐变填充
    grad = diagonal_gradient(N, GLYPH_TOP, GLYPH_BOT, GLYPH_MID)
    glyph = Image.new("RGBA", (N, N), (0, 0, 0, 0))
    glyph.paste(grad, (0, 0), g)

    # 顶部高光：把掩膜上移一点做差集，只留上边缘的亮线
    hi_mask = Image.new("L", (N, N), 0)
    hi_mask.paste(g, (0, int(-3 * K)))
    hi_mask = Image.composite(Image.new("L", (N, N), 0), hi_mask, g)
    hi_mask = hi_mask.filter(ImageFilter.GaussianBlur((6 if small else 3) * K))
    hi = Image.new("RGBA", (N, N), (255, 255, 255, 0))
    hi.putalpha(hi_mask.point(lambda v: int(v * 0.55)))

    canvas = Image.alpha_composite(canvas, tile)
    canvas = Image.alpha_composite(canvas, glow)
    canvas = Image.alpha_composite(canvas, shadow)
    canvas = Image.alpha_composite(canvas, glyph)
    canvas = Image.alpha_composite(canvas, hi)
    return canvas


def build_mark():
    """透明底的纯图形版本：应用内标题栏用。深色界面上不套砖才不会糊成一团黑方块。"""
    g = wrench_mask(N)
    g = g.rotate(-40, resample=Image.BICUBIC, expand=False, center=(N / 2, N / 2))
    g = fit(g, 940 * K)
    grad = diagonal_gradient(N, GLYPH_TOP, GLYPH_BOT, GLYPH_MID)
    mark = Image.new("RGBA", (N, N), (0, 0, 0, 0))
    mark.paste(grad, (0, 0), g)
    return mark


def dib_bytes(img):
    """32 位 BMP（ICO 内嵌格式）：BITMAPINFOHEADER + BGRA 自下而上 + AND 掩膜。"""
    w, h = img.size
    px = img.convert("RGBA").load()
    header = struct.pack("<IiiHHIIiiII", 40, w, h * 2, 1, 32, 0, w * h * 4, 0, 0, 0, 0)
    body = bytearray()
    for y in range(h - 1, -1, -1):
        for x in range(w):
            r, g, b, a = px[x, y]
            body += bytes((b, g, r, a))
    and_row = (w + 31) // 32 * 4
    mask_row = bytearray(and_row)
    and_mask = bytearray()
    for y in range(h - 1, -1, -1):
        row = bytearray(mask_row)
        for x in range(w):
            if px[x, y][3] == 0:
                row[x // 8] |= 0x80 >> (x % 8)
        and_mask += row
    return header + bytes(body) + bytes(and_mask)


def png_bytes(img):
    buf = io.BytesIO()
    img.save(buf, format="PNG", optimize=True)
    return buf.getvalue()


def write_ico(path, master, sizes, small_master=None):
    entries = []
    for s in sizes:
        src = small_master if (small_master is not None and s <= 32) else master
        im = src.resize((s, s), Image.LANCZOS)
        data = png_bytes(im) if s >= 128 else dib_bytes(im)
        entries.append((s, data))

    out = bytearray(struct.pack("<HHH", 0, 1, len(entries)))
    offset = 6 + 16 * len(entries)
    for s, data in entries:
        dim = 0 if s >= 256 else s
        out += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    for _, data in entries:
        out += data
    with open(path, "wb") as f:
        f.write(out)


def preview(master, small=None):
    sizes = [256, 128, 64, 48, 32, 16]
    pad = 28
    row_w = sum(sizes) + pad * (len(sizes) + 1)
    row_h = max(sizes) + pad * 2
    sheet = Image.new("RGBA", (row_w, row_h * 2), (0, 0, 0, 0))
    ImageDraw.Draw(sheet).rectangle([0, 0, row_w, row_h], fill=(243, 243, 243, 255))
    ImageDraw.Draw(sheet).rectangle([0, row_h, row_w, row_h * 2], fill=(27, 27, 27, 255))
    for i, bg_y in enumerate((0, row_h)):
        x = pad
        for s in sizes:
            src = small if (small is not None and s <= 32) else master
            im = src.resize((s, s), Image.LANCZOS)
            sheet.paste(im, (x, bg_y + pad + (max(sizes) - s)), im)
            x += s + pad
    sheet.save(os.path.join(PREVIEW, "icon-preview.png"))


def main():
    os.makedirs(ASSETS, exist_ok=True)
    os.makedirs(PREVIEW, exist_ok=True)
    master = build_master()
    small = build_master(small=True)

    for s in (16, 32):
        small.resize((s, s), Image.LANCZOS).save(os.path.join(ASSETS, f"logo{s}.png"))
    for s in (48, 64, 128, 256, 512):
        master.resize((s, s), Image.LANCZOS).save(os.path.join(ASSETS, f"logo{s}.png"))
    master.resize((256, 256), Image.LANCZOS).save(os.path.join(ASSETS, "logo.png"))

    mark = build_mark()
    mark.resize((64, 64), Image.LANCZOS).save(os.path.join(ASSETS, "mark64.png"))
    mark.resize((128, 128), Image.LANCZOS).save(os.path.join(ASSETS, "mark128.png"))

    write_ico(os.path.join(ASSETS, "app.ico"), master, [16, 20, 24, 32, 40, 48, 64, 128, 256], small)
    preview(master, small)
    print("icon ->", os.path.join(ASSETS, "app.ico"))


if __name__ == "__main__":
    main()
