"""Frames at 5x with a grid line every 4 sprite pixels (brighter every 8, labelled), to read box coordinates (row, col) off.
gridview.py out.png frames/a-0.png frames/b-1.png …"""
import sys
from PIL import Image, ImageDraw

k, cell = 5, 72
ims = [Image.open(p).convert("RGBA") for p in sys.argv[2:]]
out = Image.new("RGB", (len(ims) * (cell * k + 30) + 10, cell * k + 40), (24, 25, 30))
d = ImageDraw.Draw(out)
for n, (p, im) in enumerate(zip(sys.argv[2:], ims)):
    x0, y0 = 30 + n * (cell * k + 30), 24
    out.paste(im.resize((cell * k, cell * k), Image.NEAREST), (x0, y0), im.resize((cell * k, cell * k), Image.NEAREST))
    for g in range(0, cell + 1, 4):
        c = (90, 90, 110) if g % 8 else (150, 150, 175)
        d.line((x0 + g * k, y0, x0 + g * k, y0 + cell * k), fill=c if g % 8 == 0 else (55, 55, 70))
        d.line((x0, y0 + g * k, x0 + cell * k, y0 + g * k), fill=c if g % 8 == 0 else (55, 55, 70))
        if g % 8 == 0:
            d.text((x0 + g * k - 4, 6), str(g), fill=(200, 200, 120))
            d.text((x0 - 22, y0 + g * k - 6), str(g), fill=(200, 200, 120))
    d.text((x0, y0 + cell * k + 2), p.split('/')[-1], fill=(200, 200, 210))
out.save(sys.argv[1])
