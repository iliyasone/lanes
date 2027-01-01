import importlib.util
import tempfile
import unittest
from pathlib import Path

from PIL import Image, ImageSequence

SPEC = importlib.util.spec_from_file_location("pack_demo", Path(__file__).parents[1] / "scripts" / "pack-demo.py")
pack_demo = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(pack_demo)


class PackDemo(unittest.TestCase):
    def record(self, colors, times):
        folder = Path(self.enterContext(tempfile.TemporaryDirectory())) / "frames-test"
        folder.mkdir()
        for i, color in enumerate(colors):
            im = Image.new("RGBA", (64, 36), (10, 20, 30, 255))
            im.paste(color, (i, 5, i + 9, 20))
            im.putpixel((0, 0), (10, 20, 30, 128))  # the edges of real frames are see-through
            im.save(folder / f"{i:04d}.png")
        (folder / "times.txt").write_text("\n".join(map(str, times)))
        return folder

    def test_keeps_every_pixel_and_the_timing(self):
        folder = self.record([(255, 138, 61, 255), (1, 2, 3, 255), (254, 138, 61, 255)], [0, 94, 156])
        expected = []
        for f in sorted(folder.glob("*.png")):
            with Image.open(f) as im:
                self.assertEqual(im.mode, "RGBA")
                expected.append(im.tobytes())
        pack_demo.pack(folder)
        self.assertEqual(sorted(f.name for f in folder.iterdir()), ["frames-test.webp", "times.txt"])
        with Image.open(folder / "frames-test.webp") as im:
            got = [(f.convert("RGBA").tobytes(), f.info["duration"]) for f in ImageSequence.Iterator(im)]
        self.assertEqual(got, list(zip(expected, [94, 62, 40])))

    def test_leaves_an_unfinished_recording_alone(self):
        folder = self.record([(1, 2, 3, 255), (4, 5, 6, 255)], [0])
        with self.assertRaises(ValueError):
            pack_demo.pack(folder)
        self.assertEqual(len(list(folder.glob("*.png"))), 2)
        self.assertFalse(list(folder.glob("*.webp")))


if __name__ == "__main__":
    unittest.main()
