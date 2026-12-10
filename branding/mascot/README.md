# Lumi

XIV MCP's mascot: a girl drawn as a 16-bit JRPG pixel sprite, in the plugin's teal and blue. She acts out what a tool call or job is
doing on the activity overlay and in /xivmcp → Jobs. The plugin draws her from `XivMcp.Core/Mascot/lumi.png` and `lumi.json`
(Aseprite's array JSON: frames with durations, one frame tag per animation), which `pack.py` builds from the frames here. All of her
art was made with an AI image model, then cut, palette-locked and assembled by these scripts.

## Her design

`model-sheet-4.png` is the reference: pass it with every new animation. `master-front-v1.png` and `master-side-v1.png` are her at
native size, front and side.

- Dark indigo hair with straight bangs, long side locks and a long high ponytail with a small teal ribbon bow; a teal headband with
  two antennae topped by teal signal arcs; a hexagonal blue crystal clip above her right ear.
- Teal eyes with a lash pixel and a small blush.
- Cropped jacket, teal at the shoulders shading to blue, white fluffy collar and cuffs; short navy pleated skirt with a teal hem;
  knee-high blue socks with a teal stripe; navy ankle boots with white soles; blue fingerless gloves; a brown satchel with a teal
  crystal badge.
- In side views she always faces right and is never mirrored.

Palette, 16 colours, nothing else on her: `141526 2A2C55 4A4E8A 6C6EB3 A6A9DD 25498A 3F7BFF 3BEFC4 28C7C3 DCE7F5 FFFFFF FECF9B
D9A07A 7A543F B98763 E6849A`. `FFE073` only for effects (sparkles, the "!" bubble). Outline 1 pixel, `141526`.

Canvas: 72 × 72 per frame, feet at (32, 71). Bubbles: 16 × 18, two frames each.

## Animations

States, front view: `idle`, `nap`, `wait-turn`, `puzzled`, `approval`, `cheer` (once), `shrug` (once). Activities, side view:
`work`, `think`, `talk`, `wait`, `travel.walk`, `travel.ride`, `travel.teleport` (once), `travel.zone`, `craft`, `gather.mine`,
`gather.log`, `fish`, `fight`, `shop`, `deliver`; `travel` and `gather` play walk's and mine's frames. Bubbles: `bubble.approval`
(!), `bubble.puzzled` (?), `bubble.wait-turn` (…), `bubble.nap` (z), `bubble.warning` (a sweat drop), `bubble.done` (♪). Timings and
how each plays (loop, once, pingpong) are in `pack.py`.

An activity the sheet has no frames for plays its parent's (`gather.mine` → `gather` → `work` → `idle`), so a new activity id works
before it has art.

## Making an animation

Scripts run with `uv run --with numpy --with pillow python <script>`.

1. `strip.py template <front|side> 4 tpl.png`: her master four times at 8× on one 8 px grid (2304 × 1024). Pass it and
   `model-sheet-4.png` to the image model and ask it to redraw each cell as one frame, "using exactly the same big pixel size and
   her exact current height", on a flat `#141518` background, with the palette above.
2. `strip.py cut answer.png 4 frames/<id>-ai <view>`: the frames cut by cell, palette-locked, the background removed, and specks
   that flicker between frames undone. `head` lines frames up by her head (jumps, runs); `grid8` fixes the grid at 8 px when the
   answer's own grid reads wrong (her boots fall out of the cell).
3. Motion the model redraws pops between frames. For a loop where little moves, draw one key pose, copy it into four cells
   (`strip.py restrip`) and ask for one edit changing only the moving part per cell; then `build.py <id>` takes only those boxes
   from each frame (`RECIPES`), so nothing else changes. Big motions (walking, striking) use the model's frames whole.
4. Check with `contact.py out.png <id> …` (frames at 3×) and `gridview.py` (5×, with coordinates for boxes), then add the id with
   its timings to `pack.py` and run `pack.py ../../XivMcp.Core/Mascot gifs/` to rebuild the sheet and see GIFs.

`frames/` holds each animation's final frames (`<id>-<n>.png`) and what they were built from: the model's cut frames
(`<id>-ai-<n>.png`), the run's two strides (`runa`, `runb`, joined by `build.py travel.ride`), the cleaned key poses of puzzled and
work (`pclean`, `wclean`), and `idle-build.py`.
