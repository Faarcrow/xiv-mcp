"""Lumi's sheet: every animation's frames in one PNG, with Aseprite's JSON (array form): frames with their place and duration,
frameTags named by activity or state id, `repeat: "1"` for animations played once, `direction: "pingpong"` for gestures that
play forth and back (so they don't snap from the end of the gesture to its start). Also a GIF per animation (3x) for review.

  pack.py ../../XivMcp.Core/Mascot [gif-dir]   writes lumi.png and lumi.json there (the plugin's copy), and with a second folder
                                               a GIF of each animation in it
"""
import json
import sys
from pathlib import Path

from PIL import Image

here = Path(__file__).parent / "frames"
CELL = 72

# id (the tag the plugin asks for) -> (frames file prefix, milliseconds per frame (as many as frames used), how it plays:
# "loop", "once" (then holds the last frame) or "pingpong" (forth and back: 0 1 2 1 0 1 2 …))
ANIMATIONS = {
    # states
    "idle": ("idle", [700, 500, 140, 500], "loop"),
    "nap": ("nap", [700, 500, 500, 700], "loop"),
    "wait-turn": ("wait-turn", [400, 250, 400, 250], "loop"),
    "puzzled": ("puzzled", [350, 250, 350, 300], "loop"),
    "approval": ("approval", [400, 300, 400, 300], "loop"),
    "cheer": ("cheer", [200, 150, 250, 900], "once"),
    "shrug": ("shrug", [250, 200, 300, 900], "once"),
    # activities
    "work": ("work", [300, 250, 300, 700], "pingpong"),
    "think": ("think", [350, 350, 350, 350], "loop"),
    "travel.walk": ("walk", [180, 180, 180, 180], "loop"),
    "travel.ride": ("ride", [100] * 8, "loop"),
    "travel.teleport": ("teleport", [300, 250, 250, 300], "once"),
    "travel.zone": ("zone", [180, 180, 180, 180], "loop"),
    "talk": ("talk", [260, 220, 300], "pingpong"),
    "craft": ("craft", [300, 120, 200, 180], "loop"),
    "gather.mine": ("mine", [300, 120, 200, 180], "loop"),
    "gather.log": ("log", [300, 120, 200, 180], "loop"),
    "fish": ("fish", [400, 400, 400, 400], "loop"),
    "fight": ("fight", [250, 180, 120, 250], "loop"),
    "shop": ("shop", [400, 300, 500], "pingpong"),
    "deliver": ("deliver", [180, 180, 180, 180], "loop"),
    "wait": ("wait", [500, 500, 500, 500], "loop"),
}
# Generic activities that play a specific one's frames (tags may share frames): a tool that says "travel" walks, "gather" mines.
ALIASES = {"travel": "travel.walk", "gather": "gather.mine"}
# bubbles: drawn above her head over any animation (16x18, two frames bobbing)
BUBBLES = {
    "bubble.approval": "approval", "bubble.puzzled": "puzzled", "bubble.wait-turn": "wait-turn",
    "bubble.nap": "nap", "bubble.warning": "warning", "bubble.done": "done",
}


def main(out, gifs=None):
    out.mkdir(parents=True, exist_ok=True)
    per_row = 8
    anim_frames = [(tag, Image.open(here / f"{prefix}-{i}.png").convert("RGBA"), ms[i])
                   for tag, (prefix, ms, _) in ANIMATIONS.items() for i in range(len(ms))]
    bubble_frames = [(tag, Image.open(here / f"bubble-{name}-{i}.png").convert("RGBA"), 400)
                     for tag, name in BUBBLES.items() for i in range(2)]
    rows = -(-len(anim_frames) // per_row)
    sheet = Image.new("RGBA", (per_row * CELL, rows * CELL + 18), (0, 0, 0, 0))
    frames, tags, index = [], [], 0
    for n, (tag, im, ms) in enumerate(anim_frames):
        x, y = (n % per_row) * CELL, (n // per_row) * CELL
        sheet.alpha_composite(im, (x, y))
        frames.append({"filename": f"{tag} {n}", "frame": {"x": x, "y": y, "w": CELL, "h": CELL}, "duration": ms})
    for n, (tag, im, ms) in enumerate(bubble_frames):
        x, y = n * 16, rows * CELL
        sheet.alpha_composite(im, (x, y))
        frames.append({"filename": f"{tag} {n}", "frame": {"x": x, "y": y, "w": 16, "h": 18}, "duration": ms})
    for tag, (_, ms, mode) in ANIMATIONS.items():
        t = {"name": tag, "from": index, "to": index + len(ms) - 1,
             "direction": "pingpong" if mode == "pingpong" else "forward"}
        if mode == "once":
            t["repeat"] = "1"
        tags.append(t)
        index += len(ms)
    for alias, target in ALIASES.items():
        tags.append({**next(t for t in tags if t["name"] == target), "name": alias})
    for tag in BUBBLES:
        tags.append({"name": tag, "from": index, "to": index + 1, "direction": "forward"})
        index += 2
    sheet.save(out / "lumi.png")
    meta = {"app": "XIV MCP pack.py", "image": "lumi.png", "format": "RGBA8888",
            "size": {"w": sheet.width, "h": sheet.height}, "scale": "1", "frameTags": tags,
            "anchor": {"feet": {"x": 32, "y": 71}, "cell": CELL}}
    (out / "lumi.json").write_text(json.dumps({"frames": frames, "meta": meta}, indent=1), encoding="utf-8")
    print(f"{len(frames)} frames, {len(tags)} tags, sheet {sheet.size}")
    if gifs is None:
        return
    gifs.mkdir(parents=True, exist_ok=True)

    # A GIF per animation at 3x on a dark background (once-only ones play, then hold, then repeat for review).
    bg = (24, 25, 30)
    for tag, (prefix, ms, mode) in ANIMATIONS.items():
        order = list(range(len(ms)))
        if mode == "pingpong":
            order += order[-2:0:-1]
        imgs = []
        for i in order:
            f = Image.open(here / f"{prefix}-{i}.png").convert("RGBA").resize((CELL * 3, CELL * 3), Image.NEAREST)
            c = Image.new("RGB", f.size, bg)
            c.paste(f, (0, 0), f)
            imgs.append(c.quantize(colors=64))
        durations = [ms[i] for i in order]
        if mode == "once":
            durations[-1] = 1500
        imgs[0].save(gifs / f"{tag}.gif", save_all=True, append_images=imgs[1:], duration=durations, loop=0)


if __name__ == "__main__":
    main(Path(sys.argv[1]), Path(sys.argv[2]) if len(sys.argv) > 2 else None)
