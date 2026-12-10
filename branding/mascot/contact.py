"""A contact sheet of animations: one row each, its frames at 3x, its name on the left. contact.py out.png id [id …]
(frames/<id>-<i>.png, as many as there are)."""
import sys
from pathlib import Path
from PIL import Image, ImageDraw

here = Path(__file__).parent / "frames"
ids, k, cell = sys.argv[2:], 3, 72
rows = []
for a in ids:
    fs = sorted(here.glob(f"{a}-[0-9].png"), key=lambda p: int(p.stem.rsplit("-", 1)[1]))
    rows.append((a, [Image.open(f) for f in fs]))
width = 110 + max(len(f) for _, f in rows) * (cell * k + 6)
sheet = Image.new("RGB", (width, len(rows) * (cell * k + 6) + 6), (20, 21, 24))
draw = ImageDraw.Draw(sheet)
for r, (a, fs) in enumerate(rows):
    y = 6 + r * (cell * k + 6)
    draw.text((6, y + cell * k // 2), a, fill=(200, 200, 210))
    for i, f in enumerate(fs):
        im = f.convert("RGBA").resize((cell * k, cell * k), Image.NEAREST)
        x = 110 + i * (cell * k + 6)
        draw.rectangle((x, y, x + cell * k - 1, y + cell * k - 1), fill=(28, 29, 34))
        sheet.paste(im, (x, y), im)
sheet.save(sys.argv[1])
print(sheet.size)
