"""Draws icon.png (256 x 256) for Thunderstore: a planet held in ice, a snowflake over it, a pause mark."""
import math
import os
import random
from PIL import Image, ImageDraw

S = 4
W = 256 * S
img = Image.new('RGB', (W, W), (12, 20, 34))
d = ImageDraw.Draw(img)
random.seed(11)
for _ in range(120):
    x, y = random.randrange(W), random.randrange(W)
    r = random.choice((1, 1, 2)) * S // 2
    c = random.randrange(150, 255)
    d.ellipse((x - r, y - r, x + r, y + r), fill=(c, c, c))

cx, cy, R = 128 * S, 136 * S, 92 * S
# planet: bands of pale blue, frost rim
for k in range(R, 0, -S):
    t = k / R
    col = (int(70 + 120 * (1 - t)), int(130 + 100 * (1 - t)), int(190 + 55 * (1 - t)))
    d.ellipse((cx - k, cy - k, cx + k, cy + k), fill=col)
for i, (dy, w) in enumerate(((-40, 10), (-8, 14), (26, 9), (54, 7))):
    y = cy + dy * S
    half = int(math.sqrt(max(0, R * R - (y - cy) ** 2)))
    d.line((cx - half + 6 * S, y, cx + half - 6 * S, y), fill=(225, 242, 255), width=w * S // 2)
d.ellipse((cx - R, cy - R, cx + R, cy + R), outline=(235, 250, 255), width=6 * S)
# snowflake, upper right
fx, fy, fr = 196 * S, 60 * S, 40 * S
for a in range(6):
    ang = math.pi / 3 * a + math.pi / 6
    ex, ey = fx + fr * math.cos(ang), fy + fr * math.sin(ang)
    d.line((fx, fy, ex, ey), fill=(255, 255, 255), width=7 * S)
    for f in (0.55, 0.8):
        bx, by = fx + fr * f * math.cos(ang), fy + fr * f * math.sin(ang)
        for s in (-1, 1):
            b2 = ang + s * math.pi / 4
            d.line((bx, by, bx + 13 * S * math.cos(b2), by + 13 * S * math.sin(b2)), fill=(255, 255, 255), width=5 * S)
# pause mark on the planet
for x in (-26, 8):
    d.rounded_rectangle((cx + x * S, cy - 34 * S, cx + (x + 18) * S, cy + 34 * S), radius=5 * S, fill=(20, 48, 86))
img = img.resize((256, 256), Image.LANCZOS)
img.save(os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'icon.png'))
print('icon.png written')
