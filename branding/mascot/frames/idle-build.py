"""Idle (front, 4 frames): rest, breath in, blink during the breath, rest with the antennae bobbing.
The rest frame is the master; the blink's eyes and the bobbing antennae are the model's (idle-raw.png, cut and settled by
strip.py into idle-ai-*.png), lined up with the master by the blush and the headband; the breath is the upper body lifted a
pixel."""
import importlib.util
from pathlib import Path
import numpy as np
from PIL import Image

here = Path(__file__).parent
spec = importlib.util.spec_from_file_location("strip", here.parent / "strip.py")
strip = importlib.util.module_from_spec(spec)
spec.loader.exec_module(strip)

ai = [np.array(Image.open(here / f"idle-ai-{i}.png")) for i in range(4)]
rest = strip.master_cell("front")
WAIST = 46                         # the belt: everything above it breathes
EYES = (29, 34, 24, 42)            # rows 29-33 of the rest frame, the face's width
ANTENNAE = (2, 14, 0, strip.CELL)  # the antennae and their arcs, above the headband

blush = strip.row_of(rest, "E6849A")
headband = strip.row_of(rest, "28C7C3", 4)
blink_dy = strip.row_of(ai[2], "E6849A") - blush
bob_dy = strip.row_of(ai[3], "28C7C3", 4) - headband
print(f"blink frame {blink_dy:+d} rows, bob frame {bob_dy:+d} rows")

breath = strip.lift(rest, WAIST)
blink = strip.patch(breath, ai[2], EYES, src_dy=blink_dy, dst_dy=-1)
bob = strip.patch(rest, ai[3], ANTENNAE, src_dy=bob_dy)
strip.save_frames([rest, breath, blink, bob], str(here / "idle"))
