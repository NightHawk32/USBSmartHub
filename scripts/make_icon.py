#!/usr/bin/env python3
"""Draws the application icon.

    python scripts/make_icon.py [--preview out.png]

Writes software/src/UsbSmartHub.App/Assets/app.ico with every size Windows
asks for (tray, title bar, taskbar, Start menu, Explorer), and app.png at
256 px beside it for Linux (window, tray, AppImage). The mark is the
accent coloured tile the title bar already shows, with a fan out: one feed
from below splitting into three switched outputs.

Every size is drawn on its own, at four times its size and then reduced,
with the stroke widths snapped to whole pixels of the target size. A single
large image scaled down to 16 px would blur the strokes into the tile.

Needs Pillow.
"""

import argparse
import pathlib

from PIL import Image, ImageDraw

ROOT = pathlib.Path(__file__).resolve().parent.parent
OUT = ROOT / "software" / "src" / "UsbSmartHub.App" / "Assets" / "app.ico"
PNG = OUT.with_suffix(".png")

SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]

ACCENT = (0x4E, 0x9B, 0xFF, 255)  # AccentColor in Themes/Dark.xaml
INK = (255, 255, 255, 255)
SCALE = 4


def draw(size: int) -> Image.Image:
    s = size * SCALE
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    def px(v: float) -> int:
        """A length in target pixels, snapped, in supersampled units."""
        return round(v) * SCALE

    # Tile. Small sizes use the whole square, large ones leave the margin
    # Windows icons usually have.
    inset = 0 if size <= 32 else round(size * 0.06)
    radius = max(2, round(size * 0.22))
    d.rounded_rectangle(
        [px(inset), px(inset), s - px(inset) - 1, s - px(inset) - 1],
        radius=px(radius), fill=ACCENT)

    # Geometry in target pixels relative to the tile.
    inner = size - 2 * inset
    stroke = max(2, round(inner * 0.11))
    cx = inset + inner / 2

    top = inset + inner * 0.22       # where the three outputs end
    split = inset + inner * 0.50     # where the feed fans out
    bottom = inset + inner * 0.82    # where the feed enters
    # Horizontal reach of the outer outputs. Small sizes spread wider and use
    # smaller terminals, or the three ports run together into one bar.
    small = size <= 24
    spread = inner * (0.31 if small else 0.27)

    def line(x0, y0, x1, y1):
        d.line([x0 * SCALE, y0 * SCALE, x1 * SCALE, y1 * SCALE],
               fill=INK, width=px(stroke))

    def dot(x, y, r):
        d.ellipse([(x - r) * SCALE, (y - r) * SCALE,
                   (x + r) * SCALE, (y + r) * SCALE], fill=INK)

    # Feed.
    line(cx, bottom, cx, split)
    # Three outputs: straight up, and two that bend out and up.
    line(cx, split, cx, top)
    for side in (-1, 1):
        x = cx + side * spread
        elbow = split - inner * 0.08
        line(cx, split, x, elbow)
        line(x, elbow, x, top)
        dot(x, elbow, stroke / 2)
    dot(cx, split, stroke / 2)

    # Output terminals, the switched ports.
    term = stroke * 0.7 if small else max(stroke * 0.85, inner * 0.09)
    for x in (cx - spread, cx, cx + spread):
        dot(x, top, term)

    # Input terminal, a square so it reads as the plug.
    h = stroke * 0.9
    d.rectangle([(cx - h) * SCALE, (bottom - h * 0.4) * SCALE,
                 (cx + h) * SCALE, (bottom + h * 1.2) * SCALE], fill=INK)

    return img.resize((size, size), Image.LANCZOS)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--preview", type=pathlib.Path,
                        help="also write every size side by side to this PNG")
    args = parser.parse_args()

    images = [draw(n) for n in SIZES]

    OUT.parent.mkdir(parents=True, exist_ok=True)
    largest = images[-1]
    largest.save(OUT, format="ICO", sizes=[(n, n) for n in SIZES],
                 append_images=images[:-1])
    print(f"wrote {OUT.relative_to(ROOT)}")
    largest.save(PNG, format="PNG")
    print(f"wrote {PNG.relative_to(ROOT)}")

    if args.preview:
        pad = 12
        width = sum(SIZES) + pad * (len(SIZES) + 1)
        sheet = Image.new("RGBA", (width * 2, (256 + 2 * pad) * 2), (32, 32, 32, 255))
        light = Image.new("RGBA", (width, 256 + 2 * pad), (240, 240, 240, 255))
        x = pad
        for img in images:
            sheet.alpha_composite(img, (x, pad))
            light.alpha_composite(img, (x, pad))
            x += img.width + pad
        sheet.alpha_composite(light, (0, 256 + 2 * pad))
        # Small sizes again, magnified, to judge them as pixels.
        x = width + pad
        for img in images[:5]:
            big = img.resize((img.width * 6, img.height * 6), Image.NEAREST)
            sheet.alpha_composite(big, (x, pad))
            x += big.width + pad
        sheet.save(args.preview)
        print(f"wrote {args.preview}")


if __name__ == "__main__":
    main()
