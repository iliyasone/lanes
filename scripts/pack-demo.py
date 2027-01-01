"""Turns the recorded frames of a demo run (demo/frames-*/NNNN.png plus times.txt) into one
animated WebP each, at the recorded speed. Lossless, and about a tenth of the size. The PNGs
are deleted only after the WebP is read back and every frame found the same, pixel by pixel."""
import sys
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

from PIL import Image, ImageSequence


def load(path):
    with Image.open(path) as im:
        return im.convert("RGBA")


def pack(folder):
    times = [int(t) for t in (folder / "times.txt").read_text().split()]
    files = sorted(folder.glob("*.png"))
    if not files or len(files) != len(times):
        raise ValueError(f"{folder.name}: {len(files)} frames, {len(times)} times")
    before = sum(f.stat().st_size for f in files)

    # A screen that did not change is one frame, shown for longer.
    shown = []  # [picture, when it appeared]
    for f, t in zip(files, times):
        im = load(f)
        if not shown or im.tobytes() != shown[-1][0].tobytes():
            shown.append([im, t])
    ends = [t for _, t in shown[1:]] + [times[-1] + 40]
    durations = [max(1, end - t) for (_, t), end in zip(shown, ends)]
    frames = [im for im, _ in shown]

    out = folder / f"{folder.name}.webp"
    try:
        frames[0].save(out, save_all=True, append_images=frames[1:], duration=durations,
                       loop=0, lossless=True, exact=True, quality=30, method=1)
        with Image.open(out) as packed:
            count = 0
            for i, im in enumerate(ImageSequence.Iterator(packed)):
                if i >= len(frames) or im.convert("RGBA").tobytes() != frames[i].tobytes():
                    raise ValueError(f"{folder.name}: frame {i} differs after packing")
                count += 1
        if count != len(frames):
            raise ValueError(f"{folder.name}: {count} frames packed, not {len(frames)}")
    except BaseException:
        out.unlink(missing_ok=True)
        raise
    for f in files:
        f.unlink()
    return f"{folder.name}: {len(files)} frames, {before / 1e6:.1f} -> {out.stat().st_size / 1e6:.1f} MB"


def main(demo):
    failed = False
    folders = sorted(d for d in Path(demo).glob("frames-*") if d.is_dir())
    with ProcessPoolExecutor() as pool:
        for job in [pool.submit(pack, d) for d in folders]:
            try:
                print(job.result())
            except Exception as e:
                failed = True
                print(f"left as PNGs: {e}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1]))
