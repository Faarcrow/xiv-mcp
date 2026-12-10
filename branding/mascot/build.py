"""Subtle loops built from parts: each frame starts from the model's first frame (frames/<id>-ai-0.png) and changes only what
moves, taken from the model's own frames (frames/<id>-ai-N.png), so the rest doesn't pop between frames.

  build.py <id> [<id> …]      writes frames/<id>-<i>.png and frames/<id>-preview.png

Model frames 1-3 are first moved to put their head over frame 0's (in a subtle loop any shift between cells is the model's).
Recipe per frame: ("from", N) starts from model frame N instead of 0 (whole-frame animations, keeping parts of another);
("patch", N, (row0, row1, col0, col1)) takes that box from model frame N, lined up with the frame around the box first so it
joins without a seam; ("place", N, box) takes it as is (props on the ground, whose surroundings are background); ("prop", N,
box) takes it lined up by what is inside the box (a prop that changes a little, like an hourglass's sand); ("lift", row)
raises everything above the row by a pixel (a breath). Boxes are in the 72x72 cell, feet at (32, 71). idle has its own script
(frames/idle-build.py): its rest frame is the master. run: the two strides (runa, runb) joined, see build_run."""
import importlib.util
import sys
from pathlib import Path

import numpy as np
from PIL import Image

here = Path(__file__).parent
spec = importlib.util.spec_from_file_location("strip", here / "strip.py")
strip = importlib.util.module_from_spec(spec)
spec.loader.exec_module(strip)

FEET = (60, 72, 14, 36)          # the foot on the viewer's left, front view
EYES = (27, 36, 20, 44)          # the eyes, front view
PUZ_HAND = (22, 44, 36, 56)      # puzzled (2026-12-10): the scratching hand and forearm, viewer's right
PUZ_EYES = (26, 38, 22, 42)      # puzzled: both eyes
WORK_ARM = (30, 58, 24, 56)      # work (2026-12-10): her near arm, the hand in the bag, the shard
WORK_FACE_ARM = (24, 58, 24, 56) # work: the same with her face (pleased look at the shard)
PAPER = (36, 58, 18, 48)         # a sheet held in both hands at the chest

CRAFT_FACE = (27, 40, 30, 43)   # side view, her face (frame 0's raised arm crosses it: take frame 1's)
ANVIL = (54, 72, 42, 66)        # the anvil's body, below where the hammer lands
ZONE_FACE = (26, 41, 30, 43)
HOURGLASS = (42, 62, 44, 60)    # wait, before it is put on the ground
WAIT_FACE = (32, 45, 30, 44)

RECIPES = {
    "wait-turn": [[], [("patch", 1, FEET)], [], [("patch", 3, FEET), ("patch", 3, EYES)]],
    "puzzled": [[], [("patch", 1, PUZ_HAND)], [], [("patch", 1, PUZ_HAND), ("patch", 2, PUZ_EYES)]],
    "work": [[], [("patch", 1, WORK_ARM)], [("patch", 2, WORK_ARM)], [("patch", 3, WORK_FACE_ARM)]],
    "approval": [[], [("patch", 1, PAPER)], [], [("patch", 3, PAPER)]],
    "nap": [[], [("lift", 54)], [("lift", 54)], []],
    "craft": [[("place", 0, ANVIL)], [("from", 1), ("place", 0, ANVIL)],
              [("from", 2), ("patch", 1, CRAFT_FACE), ("place", 0, ANVIL)],
              [("from", 3), ("patch", 1, CRAFT_FACE), ("place", 0, ANVIL)]],
    "travel.zone": [[], [("from", 1), ("patch", 0, ZONE_FACE)], [("from", 2), ("patch", 0, ZONE_FACE)],
                    [("from", 3), ("patch", 0, ZONE_FACE)]],
    "wait": [[], [("patch", 1, WAIT_FACE), ("prop", 1, HOURGLASS)], [("prop", 2, HOURGLASS)], [("prop", 3, HOURGLASS)]],
}
# the frames' file prefix when it isn't the id
PREFIX = {"travel.zone": "zone"}
# drawn above the ground line by the model: the frames all move down until frame 0's lowest pixel is on it
GROUND = {"wait"}


def build(name):
    prefix = PREFIX.get(name, name)
    ai = [np.array(Image.open(here / "frames" / f"{prefix}-ai-{i}.png")) for i in range(4)]
    for i in range(1, 4):
        dy, dx = strip.head_shift(ai[i], ai[0])
        ai[i] = strip.shift(ai[i], dy, dx)
        if dy or dx:
            print(f"{name}: model frame {i} moved ({dy:+d}, {dx:+d}) to put its head over frame 0's")
    frames = []
    for recipe in RECIPES[name]:
        f = ai[0].copy()
        for op in recipe:
            if op[0] == "from":
                f = ai[op[1]].copy()
            elif op[0] == "patch":
                f = strip.patch(f, ai[op[1]], op[2], aligned=True)
            elif op[0] == "place":
                f = strip.patch(f, ai[op[1]], op[2])
            elif op[0] == "prop":
                f = strip.patch(f, ai[op[1]], op[2], aligned="inside")
            elif op[0] == "lift":
                f = strip.lift(f, op[1])
        frames.append(f)
    if name in GROUND:
        drop = strip.FEET_Y - int(np.nonzero(frames[0][:, :, 3].any(1))[0].max())
        frames = [strip.shift(f, drop, 0) for f in frames]
        print(f"{name}: moved down {drop} px onto the ground line")
    strip.save_frames(frames, str(here / "frames" / prefix))
    print(f"{name}: {len(frames)} frames")


def build_run():
    """travel.ride: stride A (runa, near leg leading) then stride B (runb, the same poses with the legs swapped), 8 frames.
    B is lined up with A frame by frame (it was drawn as an edit of A, so the whole frame matches); the frames standing on a
    foot are moved down to the ground line (row 71), the airborne one with its neighbour, so the bob the model drew stays."""
    a = [np.array(Image.open(here / "frames" / f"runa-{i}.png")) for i in range(4)]
    b = [np.array(Image.open(here / "frames" / f"runb-{i}.png")) for i in range(4)]
    for i in range(4):
        dy, dx = strip.head_shift(b[i], a[i])
        b[i] = strip.shift(b[i], dy, dx)
    def bottom(f):
        return int(np.nonzero(f[:, :, 3].any(1))[0].max())
    drop = [strip.FEET_Y - bottom(a[i]) for i in range(3)]
    drop.append(drop[2])                   # frame 4 (up) is off the ground: it moves with the passing frame
    print("run: ground drop per pose", drop)
    frames = [strip.shift(f, drop[i % 4], 0) for i, f in enumerate(a + b)]
    strip.save_frames(frames, str(here / "frames" / "ride"))
    print(f"travel.ride: {len(frames)} frames")


if __name__ == "__main__":
    for name in sys.argv[1:]:
        build_run() if name == "travel.ride" else build(name)
