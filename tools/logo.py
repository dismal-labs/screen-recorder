#!/usr/bin/env python3
"""
Draws docs/logo-light.svg and docs/logo-dark.svg: the app icon (assets/ScreenRecorder.svg) next to the name, with
the letters as outlines so they look the same in every browser.
Needs fontTools (pip install fonttools) and the Inter Display fonts from https://github.com/rsms/inter/releases:
  python tools/logo.py <folder with InterDisplay-SemiBold.ttf and InterDisplay-Regular.ttf>
"""
import os
import re
import sys

from fontTools.pens.svgPathPen import SVGPathPen
from fontTools.pens.transformPen import TransformPen
from fontTools.ttLib import TTFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
HEIGHT = 128  # the icon's size; the logo is this tall
SIZE = 72     # letter size in pixels
GAP = 32      # between the icon and the name
# Light text for GitHub's dark theme, dark text for its light theme: the icon's own greys.
COLOURS = {"light": "#171A20", "dark": "#F3F4F6"}


def word(font_path, text, x, baseline):
    """The outline of text set in the font, starting at x; returns (SVG path data, the x after it)."""
    font = TTFont(font_path)
    glyphs = font.getGlyphSet()
    cmap = font.getBestCmap()
    scale = SIZE / font["head"].unitsPerEm
    pen = SVGPathPen(glyphs)
    for ch in text:
        name = cmap[ord(ch)]
        glyphs[name].draw(TransformPen(pen, (scale, 0, 0, -scale, x, baseline)))
        x += glyphs[name].width * scale
    return pen.getCommands(), x


def main():
    fonts = sys.argv[1] if len(sys.argv) > 1 else sys.exit(__doc__)
    icon = open(os.path.join(ROOT, "assets", "ScreenRecorder.svg"), encoding="utf-8").read()
    inner = re.search(r"<svg[^>]*>(.*)</svg>", icon, re.S).group(1).strip()
    # Cap height of Inter is about 0.73 em: centre the capitals on the icon.
    baseline = HEIGHT / 2 + SIZE * 0.73 / 2
    x = HEIGHT + GAP
    screen, x = word(os.path.join(fonts, "InterDisplay-SemiBold.ttf"), "Screen", x, baseline)
    recorder, x = word(os.path.join(fonts, "InterDisplay-Regular.ttf"), "Recorder", x, baseline)
    width = round(x + 4)
    for theme, colour in COLOURS.items():
        svg = f"""<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{HEIGHT}" viewBox="0 0 {width} {HEIGHT}" role="img" aria-label="ScreenRecorder">
  <g transform="scale({HEIGHT / 256})">
    {inner.replace(chr(10), chr(10) + "    ")}
  </g>
  <path fill="{colour}" d="{screen}"/>
  <path fill="{colour}" d="{recorder}"/>
</svg>
"""
        path = os.path.join(ROOT, "docs", f"logo-{theme}.svg")
        with open(path, "w", encoding="utf-8") as f:
            f.write(svg)
        print(path)


if __name__ == "__main__":
    main()
