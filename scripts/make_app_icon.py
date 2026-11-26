#!/usr/bin/env python3
"""Build the desktop application's icon from the logo's geometry.

    python scripts/make_app_icon.py [--preview out.png]

Writes software/src/UsbSmartHub.App/Assets/app.ico. The icon is the logo mark
(docs/images/logo-mark.svg) in white on a blue rounded tile, which keeps its
contrast on both light and dark taskbars. Below 64 px the eight ports of the
mark turn into a stripe, so the smaller sizes use a simplified four port glyph.

Everything is drawn directly with Pillow, supersampled and scaled down, so no
SVG renderer is needed. Coordinates are in the 120 unit space of the SVG.
"""

import argparse
import os
import sys

from PIL import Image, ImageDraw

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ICO_PATH = os.path.join(ROOT, "software", "src", "UsbSmartHub.App", "Assets", "app.ico")

SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
SMALL_MAX = 48          # sizes up to this use the simplified glyph
SUPERSAMPLE = 8

TILE_TOP = (59, 130, 246)       # #3B82F6
TILE_BOTTOM = (29, 78, 216)     # #1D4ED8
TILE_RADIUS = 26
WHITE = (255, 255, 255, 255)
DIM = (255, 255, 255, 120)      # ports that are "off"


def _tile(px):
    """Blue rounded square with a vertical gradient."""
    grad = Image.new("RGBA", (1, px))
    for y in range(px):
        t = y / max(px - 1, 1)
        grad.putpixel((0, y), tuple(int(a + (b - a) * t) for a, b in zip(TILE_TOP, TILE_BOTTOM)) + (255,))
    grad = grad.resize((px, px))
    mask = Image.new("L", (px, px), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, px - 1, px - 1), radius=TILE_RADIUS * px / 120, fill=255)
    out = Image.new("RGBA", (px, px), (0, 0, 0, 0))
    out.paste(grad, (0, 0), mask)
    return out


class Pen:
    """Maps the 120 unit design space, scaled about a centre, to pixels."""

    def __init__(self, draw, px, scale, cy):
        self.d = draw
        self.f = px / 120.0
        self.k = scale
        self.cy = cy

    def pt(self, x, y):
        return ((60 + (x - 60) * self.k) * self.f, (60 + (y - self.cy) * self.k) * self.f)

    def w(self, width):
        return width * self.k * self.f

    def line(self, x0, y0, x1, y1, width, fill=WHITE):
        a, b = self.pt(x0, y0), self.pt(x1, y1)
        r = self.w(width) / 2
        self.d.line([a, b], fill=fill, width=max(1, round(self.w(width))))
        for cx, cy in (a, b):                       # round caps
            self.d.ellipse((cx - r, cy - r, cx + r, cy + r), fill=fill)

    def rrect(self, x, y, w, h, r, fill=None, outline=None, width=0):
        (x0, y0), (x1, y1) = self.pt(x, y), self.pt(x + w, y + h)
        self.d.rounded_rectangle((x0, y0, x1, y1), radius=self.w(r), fill=fill,
                                 outline=outline, width=max(0, round(self.w(width))) if outline else 0)

    def ring(self, cx, cy, r, width, fill=WHITE):
        (x, y) = self.pt(cx, cy)
        rr = self.w(r) + self.w(width) / 2
        self.d.ellipse((x - rr, y - rr, x + rr, y + rr), outline=fill, width=round(self.w(width)))

    def dot(self, cx, cy, r, fill=WHITE):
        (x, y) = self.pt(cx, cy)
        rr = self.w(r)
        self.d.ellipse((x - rr, y - rr, x + rr, y + rr), fill=fill)


def _glyph_full(pen):
    """The logo mark: input, bus, eight ports (on, on, off, on, on, off, on, off)."""
    on = [True, True, False, True, True, False, True, False]
    for i, lit in enumerate(on):
        x = 14 + 12 * i
        if lit:
            pen.rrect(x, 16, 8, 22, 4, fill=WHITE)
        else:
            pen.rrect(x + 1, 17.5, 6, 19, 3, outline=DIM, width=3)
    for i in range(8):
        pen.line(18 + 12 * i, 60, 18 + 12 * i, 42, 4)
    pen.line(17, 60, 103, 60, 6)
    pen.line(60, 60, 60, 92, 6)
    pen.ring(60, 101, 9, 5)
    pen.dot(60, 101, 3.5)


def _glyph_small(pen):
    """Four thick ports, for the sizes up to SMALL_MAX."""
    on = [True, True, False, True]
    for i, lit in enumerate(on):
        x = 33 + 18 * i
        pen.rrect(x - 6.5, 14, 13, 28, 6.5, fill=WHITE if lit else DIM)
        pen.line(x, 62, x, 42, 7)
    pen.line(30, 62, 90, 62, 10)
    pen.line(60, 62, 60, 88, 10)
    pen.ring(60, 99, 11, 8)


def render(size):
    px = size * SUPERSAMPLE
    img = _tile(px)
    layer = Image.new("RGBA", (px, px), (0, 0, 0, 0))
    draw = ImageDraw.Draw(layer)
    if size <= SMALL_MAX:
        _glyph_small(Pen(draw, px, 0.92 if size <= 20 else 0.80, 62))
    else:
        _glyph_full(Pen(draw, px, 0.70, 63))
    img.alpha_composite(layer)
    return img.resize((size, size), Image.LANCZOS)


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--preview", help="also write a PNG strip of every size")
    args = parser.parse_args(argv)

    images = [render(s) for s in SIZES]
    os.makedirs(os.path.dirname(ICO_PATH), exist_ok=True)
    largest = images[-1]
    largest.save(ICO_PATH, format="ICO", sizes=[(s, s) for s in SIZES],
                 append_images=images[:-1])
    print(f"wrote {os.path.relpath(ICO_PATH, ROOT)} ({', '.join(map(str, SIZES))} px)")

    if args.preview:
        pad = 16
        width = sum(SIZES) + pad * (len(SIZES) + 1)
        strip = Image.new("RGBA", (width, 256 + 2 * pad), (0, 0, 0, 0))
        x = pad
        for s, im in zip(SIZES, images):
            strip.alpha_composite(im, (x, pad + 256 - s))
            x += s + pad
        strip.save(args.preview)
        print(f"wrote {args.preview}")


if __name__ == "__main__":
    main(sys.argv[1:])
