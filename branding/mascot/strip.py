"""Lumi's animation strips: a template for the image model, and cutting its answer into frames.

  strip.py template <front|side> <frames> <out.png>
      N cells (72x72 sprite px each, shown at 8x, on one 8 px grid), the master in each, feet at (32, 71).
  strip.py cut <raw.png> <frames> <out-prefix> [front|side] [head] [grid8]
      Checks the answer kept the 8 px grid, samples each cell's pixels at the known spots, locks them to the palette,
      removes the background, writes <prefix>-<i>.png (72x72 RGBA) and <prefix>-preview.png (frames at 4x, then 1x).
Run with: uv run --with numpy --with pillow python strip.py ...
"""
import sys
from pathlib import Path

import numpy as np
from PIL import Image

HERE = Path(__file__).parent
PALETTE = "141526 2A2C55 4A4E8A 6C6EB3 A6A9DD 25498A 3F7BFF 3BEFC4 28C7C3 DCE7F5 FFFFFF FECF9B D9A07A 7A543F B98763 E6849A".split()
EFFECTS = "FFE073".split()  # bubbles, sparkles, speed lines (never on her)
BG = (20, 21, 24)
SCALE, CELL, FEET_X, FEET_Y = 8, 72, 32, 71
HEIGHT = 1024


def rgb(h):
    return tuple(int(h[i:i + 2], 16) for i in (0, 2, 4))


def layout(frames):
    """The sheet for N frames: up to 4 cells in a row, more in rows of 4 (8 frames: 2 rows, 2304x1280).
    Returns (columns, width, height, top) and cell i sits at column i % columns, row i // columns, below `top`."""
    cols = min(frames, 4)
    rows = -(-frames // 4)
    height = HEIGHT if rows == 1 else rows * CELL * SCALE + 128
    top = (height - rows * CELL * SCALE) // 2 // SCALE * SCALE
    return cols, cols * CELL * SCALE, height, top


def cell_origin(i, frames):
    """Cell i's top-left corner in the sheet, in sheet pixels."""
    cols, _, _, top = layout(frames)
    return (i % cols) * CELL * SCALE, top + (i // cols) * CELL * SCALE


def geometry(frames):
    _, width, _, top = layout(frames)
    return width, top


def template(view, frames, out):
    master = Image.open(HERE / f"master-{view}-v1.png").convert("RGBA")
    a = np.array(master)
    # Feet: the centre of the opaque pixels in the master's bottom 4 rows.
    xs = np.nonzero(a[-4:, :, 3])[1]
    feet = int(round(xs.mean()))
    _, width, height, _ = layout(frames)
    img = Image.new("RGBA", (width, height), BG + (255,))
    big = master.resize((master.width * SCALE, master.height * SCALE), Image.NEAREST)
    for i in range(frames):
        cx, cy = cell_origin(i, frames)
        img.alpha_composite(big, (cx + (FEET_X - feet) * SCALE, cy + (FEET_Y + 1 - master.height) * SCALE))
    img.convert("RGB").save(out)
    print(f"template {view} x{frames}: {width}x{height}, feet column {feet} of the master")


def grid_period(im, axis, periods=None):
    e = np.abs(np.diff(im.astype(int), axis=axis)).sum(axis=2) > 60
    prof = e.sum(axis=1 - axis).astype(float) if axis == 1 else e.sum(axis=1).astype(float)
    x = np.arange(len(prof)) + 1
    best = None
    for b in (np.arange(7.4, 8.601, 0.005) if periods is None else periods):
        z = (prof * np.exp(2j * np.pi * x / b)).sum()
        score = abs(z) / max(prof.sum(), 1)
        if best is None or score > best[0]:
            best = (score, b, (np.angle(z) / (2 * np.pi) * b) % b)
    return best


def master_cell(view):
    """The master as the template places it: a 72x72 RGBA frame, feet at (FEET_X, FEET_Y)."""
    master = Image.open(HERE / f"master-{view}-v1.png").convert("RGBA")
    feet = int(round(np.nonzero(np.array(master)[-4:, :, 3])[1].mean()))
    cell = Image.new("RGBA", (CELL, CELL), (0, 0, 0, 0))
    cell.alpha_composite(master, (FEET_X - feet, FEET_Y + 1 - master.height))
    return np.array(cell)


def shifted_ref(frame, ref, block=8):
    """The reference moved to match the frame block by block: each 8x8 block takes the shift (up to a pixel each way) under which
    the reference agrees with the frame most. A part that moved a pixel (a breath, a bob) then compares with itself."""
    out = ref.copy()
    pad = np.zeros((CELL + 2, CELL + 2, 4), ref.dtype)
    pad[1:-1, 1:-1] = ref
    for by in range(0, CELL, block):
        for bx in range(0, CELL, block):
            f = frame[by:by + block, bx:bx + block]
            if not f[:, :, 3].any() and not ref[by:by + block, bx:bx + block, 3].any():
                continue
            best = None
            for dy in (-1, 0, 1):
                for dx in (-1, 0, 1):
                    r = pad[1 + by - dy:1 + by - dy + block, 1 + bx - dx:1 + bx - dx + block]
                    miss = int((r != f).any(2).sum()) + (0 if (dy, dx) == (0, 0) else 1)
                    if best is None or miss < best[0]:
                        best = (miss, r)
            out[by:by + block, bx:bx + block] = best[1]
    return out


def align(frame, first, reach=4):
    """The frame moved sideways (up to `reach` pixels) to sit where the first frame does, when that clearly matches better: the
    model sometimes draws later cells a few pixels off. Intended motion barely changes the overlap, so it isn't undone."""
    def overlap(f):
        both = (f[:, :, 3] > 0) & (first[:, :, 3] > 0)
        return int((both & (f[:, :, :3] == first[:, :, :3]).all(2)).sum())
    base = overlap(frame)
    best = (base, 0)
    for dx in range(-reach, reach + 1):
        if dx == 0:
            continue
        moved = np.zeros_like(frame)
        if dx > 0:
            moved[:, dx:] = frame[:, :-dx]
        else:
            moved[:, :dx] = frame[:, -dx:]
        score = overlap(moved)
        if score > best[0]:
            best = (score, dx)
    opaque = max(1, int((first[:, :, 3] > 0).sum()))
    if best[1] == 0 or best[0] - base < 0.1 * opaque:
        return frame, 0
    dx = best[1]
    moved = np.zeros_like(frame)
    if dx > 0:
        moved[:, dx:] = frame[:, :-dx]
    else:
        moved[:, :dx] = frame[:, -dx:]
    return moved, dx


def settle(frame, ref, largest=3):
    """Undoes the frame's changes against ref that are specks (4-connected areas of at most `largest` pixels): the model
    redraws edges a little differently each frame, which shimmers when played; real motion changes larger areas."""
    d = (frame != ref).any(2)
    seen = np.zeros_like(d)
    out = frame.copy()
    undone = 0
    for y, x in zip(*np.nonzero(d)):
        if seen[y, x]:
            continue
        area, stack = [], [(y, x)]
        seen[y, x] = True
        while stack:
            cy, cx = stack.pop()
            area.append((cy, cx))
            for dy, dx in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                ny, nx = cy + dy, cx + dx
                if 0 <= ny < CELL and 0 <= nx < CELL and d[ny, nx] and not seen[ny, nx]:
                    seen[ny, nx] = True
                    stack.append((ny, nx))
        if len(area) <= largest:
            for cy, cx in area:
                out[cy, cx] = ref[cy, cx]
            undone += len(area)
    return out, undone


def load(raw, frames, exact=False):
    """The answer as RGB on the background colour (the model sometimes answers with a transparent background), resampled so its
    pixel grid is exactly SCALE px from the top-left corner (it sometimes draws the sheet a percent or two smaller or shifted).
    exact: the period is SCALE and only the offset is looked for (a soft answer can show a false peak at 7.4 to 7.5, which
    enlarges her and pushes her boots out of the cell; check her height in the answer against the template's)."""
    _, width, height, _ = layout(frames)
    src = Image.open(raw).convert("RGBA")
    flat = Image.new("RGBA", src.size, BG + (255,))
    flat.alpha_composite(src)
    im = np.array(flat.convert("RGB"))
    found = {name: grid_period(im, axis, periods=[float(SCALE)] if exact else None) for axis, name in ((1, "x"), (0, "y"))}
    # Pixels are square: an axis with no clear grid takes the other's period, and only its offset is looked for.
    clear = max(found, key=lambda n: found[n][0])
    for axis, name in ((1, "x"), (0, "y")):
        if name != clear and found[name][0] < 0.15:
            found[name] = grid_period(im, axis, periods=[found[clear][1]])
            print(f"grid {name}: no clear grid of its own; the {clear} period {found[clear][1]:.2f} with its own offset")
    for name, (score, period, offset) in found.items():
        print(f"grid {name}: period {period:.2f}, offset {offset:.1f}, score {score:.2f}")
    (_, px, ox), (_, py, oy) = found["x"], found["y"]
    xs = np.clip((ox + (np.arange(width) + 0.5) * px / SCALE).astype(int), 0, im.shape[1] - 1)
    ys = np.clip((oy + (np.arange(height) + 0.5) * py / SCALE).astype(int), 0, im.shape[0] - 1)
    return im[ys][:, xs]


def head_dx(frame, first, reach=(4, 10)):
    """The sideways shift that puts the frame's head over the first frame's (see head_shift). Only dx: a rise and fall (a
    jump, a run's bob) is meant, a sideways drift between cells is the model's."""
    return head_shift(frame, first, reach)[1]


def head_shift(frame, first, reach=(4, 10)):
    """The (dy, dx) that puts the frame's head over the first frame's: under which the most of the first frame's head pixels
    (the top 45% of what is drawn) find the same colour in the frame."""
    rows = np.nonzero(first[:, :, 3].any(1))[0]
    if len(rows) == 0 or not frame[:, :, 3].any():
        return 0, 0
    mask = np.zeros(first.shape[:2], bool)
    mask[rows[0]:rows[0] + max(1, (rows[-1] - rows[0]) * 9 // 20)] = True
    mask &= first[:, :, 3] > 0
    best = (-1, 0, 0)
    for dy in range(-reach[0], reach[0] + 1):
        for dx in range(-reach[1], reach[1] + 1):
            moved = shift(frame, dy, dx)
            score = int((mask & (moved[:, :, 3] > 0) & (moved[:, :, :3] == first[:, :, :3]).all(2)).sum()) - abs(dx) - abs(dy)
            if score > best[0]:
                best = (score, dy, dx)
    return best[1], best[2]


def shift(frame, dy, dx):
    out = np.zeros_like(frame)
    h, w = frame.shape[:2]
    out[max(0, dy):h + min(0, dy), max(0, dx):w + min(0, dx)] = frame[max(0, -dy):h + min(0, -dy), max(0, -dx):w + min(0, -dx)]
    return out


def cut(raw, frames, prefix, view=None, by_head=False, exact=False):
    """by_head: line frames up by the head instead of the overlap (a jump or a pose change, where the overlap misleads).
    exact: the grid's period is taken as SCALE (see load)."""
    im = load(raw, frames, exact)
    # The background the model used: asked for #141518, sometimes white. A dark one is told from her outline by colour; a light
    # one (white is also hers) by being reached from the cell's edge without crossing her outline.
    border = np.concatenate([im[:8].reshape(-1, 3), im[-8:].reshape(-1, 3), im[:, :8].reshape(-1, 3), im[:, -8:].reshape(-1, 3)])
    bgc = np.median(border, axis=0)
    dark = bgc.sum() < 150
    print(f"background {tuple(int(v) for v in bgc)} ({'dark' if dark else 'light: flood fill from the edges'})")
    pal = np.array([rgb(h) for h in PALETTE + EFFECTS] + ([list(bgc)] if dark else []), float)
    bg_index = len(pal) - 1 if dark else -1
    out = []
    for i in range(frames):
        cell = np.zeros((CELL, CELL, 4), np.uint8)
        near_bg = np.zeros((CELL, CELL), bool)
        ox, oy = cell_origin(i, frames)
        for r in range(CELL):
            for c in range(CELL):
                y0 = oy + r * SCALE + 2
                x0 = ox + c * SCALE + 2
                m = np.median(im[y0:y0 + SCALE - 4, x0:x0 + SCALE - 4].reshape(-1, 3), axis=0)
                k = int(((pal - m) ** 2).sum(1).argmin())
                if k == bg_index:
                    continue
                near_bg[r, c] = not dark and np.abs(m - bgc).sum() < 40
                cell[r, c, :3] = pal[k]
                cell[r, c, 3] = 255
        if not dark:
            stack = [(r, c) for r in range(CELL) for c in (0, CELL - 1)] + [(r, c) for c in range(CELL) for r in (0, CELL - 1)]
            seen = np.zeros_like(near_bg)
            while stack:
                r, c = stack.pop()
                if not (0 <= r < CELL and 0 <= c < CELL) or seen[r, c] or not near_bg[r, c]:
                    continue
                seen[r, c] = True
                cell[r, c] = 0
                stack += [(r + 1, c), (r - 1, c), (r, c + 1), (r, c - 1)]
        # The first frame settles against the master (when the strip is in its view), each next one against the one before.
        if out and by_head:
            dx = head_dx(cell, np.array(out[0]))
            cell = shift(cell, 0, dx)
            if dx:
                print(f"frame {i}: moved {dx:+d} px to put the head over the first frame's")
        elif out:
            cell, dx = align(cell, np.array(out[0]))
            if dx:
                print(f"frame {i}: moved {dx:+d} px to line up with the first")
        # A frame back near the first one (a loop coming round) settles against that too, so the rest pose doesn't drift.
        ref = master_cell(view) if i == 0 and view else (np.array(out[-1]) if out else None)
        if ref is not None:
            cell, undone = settle(cell, shifted_ref(cell, ref))
            if out:
                first = np.array(out[0])
                opaque = max(1, int((first[:, :, 3] > 0).sum()))
                if (cell != first).any(2).sum() < 0.3 * opaque:
                    cell, again = settle(cell, first)
                    undone += again
            print(f"frame {i}: settled {undone} speck pixels")
        frame = Image.fromarray(cell, "RGBA")
        frame.save(f"{prefix}-{i}.png")
        rows = np.nonzero(cell[:, :, 3].any(1))[0]
        print(f"frame {i}: rows {rows.min() if len(rows) else '-'}..{rows.max() if len(rows) else '-'} "
              f"({len(rows)} tall), {int(cell[:, :, 3].astype(bool).sum())} px")
        out.append(frame)
    k = 4
    prev = Image.new("RGBA", (frames * CELL * k + (frames + 1) * 8, CELL * k + 16 + CELL + 8), BG + (255,))
    for i, f in enumerate(out):
        prev.alpha_composite(f.resize((CELL * k, CELL * k), Image.NEAREST), (8 + i * (CELL * k + 8), 8))
        prev.alpha_composite(f, (8 + i * (CELL + 8), CELL * k + 16))
    prev.save(f"{prefix}-preview.png")


def lift(frame, above, up=1):
    """A breath: the rows above row `above` move up by `up` pixels, the row at the waist stretching to fill; rows below stay."""
    out = frame.copy()
    out[0:above - up] = frame[up:above]
    out[above - up:above] = frame[above - 1:above]
    return out


def box_of(frame, colours, rows):
    """The box (y0, y1, x0, x1) around the pixels of these colours within these rows, one pixel bigger each way."""
    r0, r1 = rows
    mask = np.zeros(frame.shape[:2], bool)
    for c in colours:
        mask[r0:r1] |= (frame[r0:r1, :, :3] == rgb(c)).all(2) & (frame[r0:r1, :, 3] > 0)
    ys, xs = np.nonzero(mask)
    return int(ys.min()) - 1, int(ys.max()) + 2, int(xs.min()) - 1, int(xs.max()) + 2


def best_shift(dest, source, box, reach=(3, 4), ring=3, inside=False):
    """The shift (dy, dx) of source that agrees most with dest just around the box (a band `ring` pixels wide outside it):
    where a part taken from source must join dest without a seam. inside: agreeing inside the box instead (a prop standing
    on its own, whose surroundings are background: its outline lines up)."""
    y0, y1, x0, x1 = box
    band = np.zeros(dest.shape[:2], bool)
    if inside:
        band[y0:y1, x0:x1] = True
    else:
        band[max(0, y0 - ring):y1 + ring, max(0, x0 - ring):x1 + ring] = True
        band[y0:y1, x0:x1] = False
    band &= dest[:, :, 3] > 0
    best = (-1, 0, 0)
    for dy in range(-reach[0], reach[0] + 1):
        for dx in range(-reach[1], reach[1] + 1):
            moved = shift(source, -dy, -dx)       # moved[y, x] = source[y + dy, x + dx]
            score = int((band & (moved == dest).all(2)).sum()) - (abs(dy) + abs(dx))
            if score > best[0]:
                best = (score, dy, dx)
    return best[1], best[2]


def patch(frame, source, box, src_dy=0, dst_dy=0, aligned=False):
    """The box (in the rest frame's rows) taken from source `src_dy` rows off and put into frame `dst_dy` rows off. aligned:
    source is first moved to agree with frame around the box (best_shift), so the part joins without a seam; "inside": to
    agree inside the box (a prop on its own)."""
    y0, y1, x0, x1 = box
    out = frame.copy()
    if aligned:
        dy, dx = best_shift(frame, source, (y0 + dst_dy, y1 + dst_dy, x0, x1), inside=aligned == "inside")
        source = shift(source, -dy, -dx)
    out[y0 + dst_dy:y1 + dst_dy, x0:x1] = source[y0 + src_dy:y1 + src_dy, x0:x1]
    return out


def row_of(frame, colour, least=2):
    """The first row with at least `least` pixels of this colour (a landmark to line frames up by)."""
    hits = ((frame[:, :, :3] == rgb(colour)).all(2) & (frame[:, :, 3] > 0)).sum(1)
    rows = np.nonzero(hits >= least)[0]
    return int(rows[0]) if len(rows) else None


def save_frames(frames, prefix):
    for i, f in enumerate(frames):
        Image.fromarray(f, "RGBA").save(f"{prefix}-{i}.png")
    k, n = 4, len(frames)
    prev = Image.new("RGBA", (n * CELL * k + (n + 1) * 8, CELL * k + 16 + CELL + 8), BG + (255,))
    for i, f in enumerate(frames):
        im = Image.fromarray(f, "RGBA")
        prev.alpha_composite(im.resize((CELL * k, CELL * k), Image.NEAREST), (8 + i * (CELL * k + 8), 8))
        prev.alpha_composite(im, (8 + i * (CELL + 8), CELL * k + 16))
    prev.save(f"{prefix}-preview.png")


def restrip(prefix, frames, out):
    """Cut frames back into a sheet like the template (8x, exact grid), for a clean-up pass by the model."""
    _, width, height, _ = layout(frames)
    img = Image.new("RGBA", (width, height), BG + (255,))
    for i in range(frames):
        f = Image.open(f"{prefix}-{i}.png").convert("RGBA").resize((CELL * SCALE, CELL * SCALE), Image.NEAREST)
        img.alpha_composite(f, cell_origin(i, frames))
    img.convert("RGB").save(out)


if __name__ == "__main__":
    if sys.argv[1] == "restrip":
        restrip(sys.argv[2], int(sys.argv[3]), sys.argv[4])
    elif sys.argv[1] == "template":
        template(sys.argv[2], int(sys.argv[3]), sys.argv[4])
    else:
        cut(sys.argv[2], int(sys.argv[3]), sys.argv[4], sys.argv[5] if len(sys.argv) > 5 else None, "head" in sys.argv[6:], "grid8" in sys.argv[6:])
