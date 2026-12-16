"""Draws Undertone.ico: the same five bars as the Mac icon, with fewer bars
at the smallest sizes so the tray icon stays crisp.

    python make_icon.py Undertone.ico
"""
import sys
from PIL import Image, ImageDraw

GROUND = (10, 9, 24, 255)
INK = (236, 235, 246, 255)
BLUE = (79, 175, 248, 255)


def draw(size):
    scale = 4  # draw large, then shrink, for smooth edges
    s = size * scale
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    inset = round(s * (0.04 if size <= 32 else 0.06))
    d.rounded_rectangle([inset, inset, s - inset, s - inset], radius=round(s * 0.22), fill=GROUND)
    if size <= 24:
        heights, bar = [0.36, 0.62, 0.40], 0.13
    else:
        heights, bar = [0.15, 0.29, 0.43, 0.29, 0.19], 0.057
    gap = bar * (0.6 if size <= 24 else 0.9)
    total = len(heights) * bar + (len(heights) - 1) * gap
    x = (1 - total) / 2
    middle = len(heights) // 2
    for i, h in enumerate(heights):
        left, right = round(x * s), round((x + bar) * s)
        top, bottom = round((0.5 - h / 2) * s), round((0.5 + h / 2) * s)
        d.rounded_rectangle([left, top, right, bottom], radius=(right - left) // 2, fill=BLUE if i == middle else INK)
        x += bar + gap
    return img.resize((size, size), Image.LANCZOS)


sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
images = [draw(n) for n in sizes]
images[-1].save(sys.argv[1], format="ICO", sizes=[(n, n) for n in sizes], append_images=images[:-1])
if len(sys.argv) > 2:
    images[-1].save(sys.argv[2])
