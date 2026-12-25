# Рисует значок программы icon.ico: стрелка (пересылка) над двумя карточками (дубликаты). Значки в трее рисует сама программа (TrayArt.cs).
import sys
from pathlib import Path
from PIL import Image, ImageDraw

OUT, S = Path(sys.argv[1]), 1024
SIZES = [16, 20, 24, 32, 40, 48, 64, 256]
BLUE, WHITE, PALE = (42, 127, 212), (255, 255, 255), (150, 200, 245)


def draw(small):
    im = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle((0, 0, S - 1, S - 1), 220, fill=BLUE)
    w = 110 if small else 84
    x, y = 150, 300
    d.rounded_rectangle((x, y - w // 2, x + 520, y + w // 2), w // 2, fill=WHITE)      # стрелка
    d.line([(x + 370, y - 165), (x + 540, y), (x + 370, y + 165)], fill=WHITE, width=w, joint="curve")
    for px, py in ((x + 370, y - 165), (x + 370, y + 165)):
        d.ellipse((px - w // 2, py - w // 2, px + w // 2, py + w // 2), fill=WHITE)
    d.rounded_rectangle((300, 540, 640, 800), 60, fill=PALE)                           # дубль
    d.rounded_rectangle((410, 600, 850, 930), 90, fill=BLUE)                           # зазор
    d.rounded_rectangle((460, 650, 830, 910), 60, fill=WHITE)                          # оригинал
    return im


pics = [draw(n <= 24).resize((n, n), Image.LANCZOS) for n in SIZES]
pics[-1].save(OUT / "icon.ico", append_images=pics[:-1], sizes=[p.size for p in pics])
