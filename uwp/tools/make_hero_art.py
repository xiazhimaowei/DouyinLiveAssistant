# -*- coding: utf-8 -*-
"""生成 Microsoft Store 16:9 主角图像（1920x1080 / 3840x2160）
要求：不得包含产品名称（商店会在旁边显示应用名与图标）
"""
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
    layer = Image.new("RGBA", img.size, (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    d.ellipse([center[0] - radius, center[1] - radius, center[0] + radius, center[1] + radius],
              fill=color + (255,))
    layer = layer.filter(ImageFilter.GaussianBlur(radius // 2))
    a = layer.getchannel("A").point(lambda v: int(v * strength))
    layer.putalpha(a)
    return Image.alpha_composite(img, layer)


def font(path, size):
    try:
        return ImageFont.truetype(path, size)
    except Exception:
        return ImageFont.load_default()


def text_w(d, t, f):
    b = d.textbbox((0, 0), t, font=f)
    return b[2] - b[0]


def draw_tags(img, tags, cx, y, size, gap, pads, max_width):
    """以 cx 为中心画一排圆角标签，自动缩字号"""
    tmp = ImageDraw.Draw(img)
    f = font(FONT_RG, size)
    while True:
        widths = [text_w(tmp, t, f) + pads * 2 for t in tags]
        total = sum(widths) + gap * (len(tags) - 1)
        if total <= max_width or size <= 10:
            break
        size = int(size * 0.92)
        f = font(FONT_RG, size)
    x = cx - total // 2
    h = int(size * 2.0)
    for t, tw in zip(tags, widths):
        tmp.rounded_rectangle([x, y, x + tw, y + h], radius=h // 2,
                              fill=(43, 43, 57), outline=(88, 88, 108), width=3)
        tmp.text((x + pads, y + (h - size) // 2 - int(size * 0.12)), t, font=f, fill=(228, 230, 240))
        x += tw + gap
    return img


def make(W, H):
    s = 2
    w, h = W * s, H * s
    img = gradient(w, h, BG1, BG2).convert("RGBA")
    # 左侧红光 + 右侧青光（左文右图的构图底色）
    img = glow(img, (int(w * 0.14), int(h * 0.25)), int(w * 0.35), (70, 12, 30), 0.55)
    img = glow(img, (int(w * 0.88), int(h * 0.80)), int(w * 0.32), (8, 52, 52), 0.4)

    icon = Image.open(ICON).convert("RGBA")
    icon_size = int(h * 0.52)
    icon = icon.resize((icon_size, icon_size), Image.LANCZOS)

    shadow = Image.new("RGBA", (icon_size + 120, icon_size + 120), (0, 0, 0, 0))
    ImageDraw.Draw(shadow).rounded_rectangle([60, 60, 60 + icon_size, 60 + icon_size],
                                             radius=int(icon_size * 0.22), fill=(0, 0, 0, 170))
    shadow = shadow.filter(ImageFilter.GaussianBlur(34))
    # 右侧放图标（左文右图构图）
    ix = int(w * 0.665)
    iy = (h - icon_size) // 2
    img.alpha_composite(shadow, (ix - 60, iy - 60 + 18))
    img.alpha_composite(icon, (ix, iy))

    d = ImageDraw.Draw(img)
    # 左侧文案区（不含产品名称）
    f_big = font(FONT_BD, int(w * 0.062))     # 主标语
    f_red = font(FONT_BD, int(w * 0.042))     # 红色强调行
    f_tag = font(FONT_RG, int(w * 0.024))     # 标签
    f_foot = font(FONT_RG, int(w * 0.020))    # 底部行

    lx = int(w * 0.085)
    cy = int(h * 0.30)
    d.text((lx, cy), "弹幕实时捕获", font=f_big, fill=(255, 255, 255, 255))
    d.text((lx, cy + int(f_big.size * 1.30)), "感谢每一位观众", font=f_big, fill=(255, 255, 255, 255))
    d.text((lx, cy + int(f_big.size * 2.60)), "每一条都回应", font=f_red, fill=RED + (255,))

    tags = ["七类事件自动回复", "多话术随机发送", "数据仅存本机"]
    tag_y = cy + int(f_big.size * 3.85)
    img = draw_tags(img, tags, lx + int(w * 0.20), tag_y, f_tag.size, int(f_tag.size * 0.55),
                    int(f_tag.size * 0.9), int(w * 0.44))

    d = ImageDraw.Draw(img)
    foot_y = h - int(h * 0.10)
    d.text((lx, foot_y), "Windows 10 / 11  ·  Microsoft Store", font=f_foot, fill=(148, 150, 164, 255))
    line_y = foot_y + int(f_foot.size * 1.7)
    d.rectangle([lx, line_y, lx + int(w * 0.16), line_y + 3 * s], fill=RED)

    return img.convert("RGB").resize((W, H), Image.LANCZOS)


make(1920, 1080).save(os.path.join(OUT, "16x9_主角图_1920x1080.png"), "PNG")
make(3840, 2160).save(os.path.join(OUT, "16x9_主角图_3840x2160.png"), "PNG")
print("done")
