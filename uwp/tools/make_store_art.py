# -*- coding: utf-8 -*-
"""生成 Microsoft Store 宣传图：9:16 招贴画(720x1080/1440x2160) + 1:1 酷图(1080x1080)"""
import os
from PIL import Image, ImageDraw, ImageFilter, ImageFont

BASE = r"C:\Users\xiazhimaowei\Desktop\抖音直播助手\uwp"
ICON = os.path.join(BASE, "App", "Assets", "Square150x150Logo.png")
OUT = os.path.join(BASE, "商店素材")
os.makedirs(OUT, exist_ok=True)

FONT_BD = r"C:\Windows\Fonts\msyhbd.ttc"
FONT_RG = r"C:\Windows\Fonts\msyh.ttc"

RED = (254, 44, 85)
BG1 = (13, 13, 19)
BG2 = (30, 30, 41)


def gradient(w, h, c1, c2):
    base = Image.new("RGB", (1, h))
    for y in range(h):
        t = y / max(1, h - 1)
        base.putpixel((0, y), tuple(int(c1[i] + (c2[i] - c1[i]) * t) for i in range(3)))
    return base.resize((w, h), Image.BILINEAR)


def glow(img, center, radius, color, strength=0.45):
    """在 RGBA 图上叠加柔光"""
    layer = Image.new("RGBA", img.size, (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    d.ellipse([center[0] - radius, center[1] - radius, center[0] + radius, center[1] + radius],
              fill=color + (255,))
    layer = layer.filter(ImageFilter.GaussianBlur(radius // 2))
    # 降低 alpha
    a = layer.getchannel("A").point(lambda v: int(v * strength))
    layer.putalpha(a)
    return Image.alpha_composite(img, layer)


def rounded(img, r):
    mask = Image.new("L", img.size, 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, img.size[0] - 1, img.size[1] - 1], radius=r, fill=255)
    out = img.convert("RGBA")
    out.putalpha(mask)
    return out


def font(path, size):
    try:
        return ImageFont.truetype(path, size)
    except Exception:
        return ImageFont.load_default()


def text_w(d, t, f):
    b = d.textbbox((0, 0), t, font=f)
    return b[2] - b[0]


def center_text(d, t, f, y, fill, w):
    d.text(((w - text_w(d, t, f)) // 2, y), t, font=f, fill=fill)


def draw_tags(img, tags, y, w, size, max_width_ratio=0.9):
    """在 RGBA 图上画圆角标签，自动缩字号避免超出宽度"""
    tmp = ImageDraw.Draw(img)
    f = font(FONT_RG, size)
    while True:
        pads = int(size * 0.9)
        gaps = int(size * 0.55)
        widths = [text_w(tmp, t, f) + pads * 2 for t in tags]
        total = sum(widths) + gaps * (len(tags) - 1)
        if total <= w * max_width_ratio or size <= 10:
            break
        size = int(size * 0.92)
        f = font(FONT_RG, size)
    x = (w - total) // 2
    h = int(size * 2.0)
    for t, tw in zip(tags, widths):
        tmp.rounded_rectangle([x, y, x + tw, y + h], radius=h // 2,
                              fill=(43, 43, 57), outline=(88, 88, 108), width=2)
        tmp.text((x + pads, y + (h - size) // 2 - int(size * 0.12)), t, font=f, fill=(228, 230, 240))
        x += tw + gaps
    return img


def make(size, portrait):
    W, H = size
    s = 2
    w, h = W * s, H * s
    img = gradient(w, h, BG1, BG2).convert("RGBA")
    img = glow(img, (int(w * 0.10), int(h * 0.16)), int(w * 0.5), (70, 12, 30), 0.5)
    img = glow(img, (int(w * 0.95), int(h * 0.86)), int(w * 0.45), (8, 52, 52), 0.35)

    icon = Image.open(ICON).convert("RGBA")
    icon_size = int(w * (0.40 if portrait else 0.42))
    icon = icon.resize((icon_size, icon_size), Image.LANCZOS)
    icon = rounded(icon, int(icon_size * 0.22))

    shadow = Image.new("RGBA", (icon_size + 100, icon_size + 100), (0, 0, 0, 0))
    ImageDraw.Draw(shadow).rounded_rectangle([50, 50, 50 + icon_size, 50 + icon_size],
                                             radius=int(icon_size * 0.22), fill=(0, 0, 0, 160))
    shadow = shadow.filter(ImageFilter.GaussianBlur(30))
    ix = (w - icon_size) // 2
    iy = int(h * (0.14 if portrait else 0.115))
    img.alpha_composite(shadow, (ix - 50, iy - 50 + 16))
    img.alpha_composite(icon, (ix, iy))

    d = ImageDraw.Draw(img)
    f_t = font(FONT_BD, int(w * (0.078 if portrait else 0.074)))
    f_u = font(FONT_BD, int(f_t.size * 0.70))
    f_sub = font(FONT_RG, int(w * (0.037 if portrait else 0.034)))
    f_tag = font(FONT_RG, int(w * (0.030 if portrait else 0.026)))
    f_foot = font(FONT_RG, int(w * (0.026 if portrait else 0.024)))

    ty = iy + icon_size + int(h * (0.055 if portrait else 0.045))
    center_text(d, "直播间感谢助手", f_t, ty, (255, 255, 255, 255), w)
    center_text(d, "感谢每一位观众", f_u, ty + int(f_t.size * 1.38), RED + (255,), w)

    sy = ty + int(f_t.size * 2.45)
    center_text(d, "弹幕捕获 · 自动感谢 · 本地运行", f_sub, sy, (200, 202, 214, 255), w)

    tag_y = sy + int(f_sub.size * 1.9)
    tags = ["七类事件自动回复", "多话术随机发送", "数据仅存本机"] if not portrait else \
           ["七类事件自动回复", "多话术随机发送", "每厅独立配置"]
    img = draw_tags(img, tags, tag_y, w, f_tag.size)

    d = ImageDraw.Draw(img)
    foot_y = h - int(h * (0.055 if portrait else 0.048)) - f_foot.size
    center_text(d, "Windows 10 / 11  ·  Microsoft Store", f_foot, foot_y, (148, 150, 164), w)
    line_y = foot_y + int(f_foot.size * 1.55)
    d.rectangle([int(w * 0.42), line_y, int(w * 0.58), line_y + 3 * s], fill=RED)

    return img.convert("RGB").resize((W, H), Image.LANCZOS)


make((720, 1080), True).save(os.path.join(OUT, "9x16_招贴画_720x1080.png"), "PNG")
make((1440, 2160), True).save(os.path.join(OUT, "9x16_招贴画_1440x2160.png"), "PNG")
make((1080, 1080), False).save(os.path.join(OUT, "1x1_酷图_1080x1080.png"), "PNG")

# 1:1 应用磁贴图标（Microsoft Store 显示图像）
tile_src = Image.open(ICON).convert("RGBA")
for tsize in (300, 150, 71):
    t = tile_src.resize((tsize, tsize), Image.LANCZOS)
    t.save(os.path.join(OUT, f"磁贴图标_{tsize}x{tsize}.png"), "PNG")
print("done")
