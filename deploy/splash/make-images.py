#!/usr/bin/env python3
"""Draws the loading screen's PNGs (deploy/splash/*.png). Run it again after changing a text or a size here:

    sudo apt install python3-pil fonts-inter
    python3 deploy/splash/make-images.py

The texts are pictures because Plymouth's own text drawing would need its label plugin and fonts in the initramfs.
Every picture is drawn twice: "-2160" for a 4K screen and "-1080" for anything smaller. videoloop.script only ever
scales a set down, and Plymouth's scaling is too coarse to turn the 4K set into a clean 1080p one.
"""
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

# Inter (SIL Open Font License 1.1), from the Debian and Ubuntu package fonts-inter.
FONT = "/usr/share/fonts/opentype/inter/Inter-{weight}.otf"

# Name, text, font weight, font size and grey level (0-255). Sizes are in pixels on a 2160p-high screen.
TEXTS = [
    ("loading", "Loading", "Light", 104, 225),
    ("setup", "Setting up for the first time", "Light", 104, 225),
    ("power", "Please keep the power on", "Regular", 56, 140),
]

# Diameter of one of the three pulsing dots, and the progress bar's width and height (pixels at 2160p).
DOT = 20
BAR_WIDTH = 960
BAR_HEIGHT = 12
BAR_TRACK_GREY = 55
BAR_FILL_GREY = 225

# Shapes are drawn this much larger and shrunk, which gives them smooth edges.
OVERSAMPLE = 8


def save(image, folder, name, height):
    image.save(folder / f"{name}-{height}.png", optimize=True)


def text_image(text, weight, size, grey):
    """The text in one grey on a transparent background, cropped at the sides but with the font's full line height."""
    font = ImageFont.truetype(FONT.format(weight=weight), size)
    ascent, descent = font.getmetrics()
    left, _, right, _ = font.getbbox(text)
    image = Image.new("RGBA", (right - left, ascent + descent), (grey, grey, grey, 0))
    ImageDraw.Draw(image).text((-left, 0), text, font=font, fill=(grey, grey, grey, 255))
    return image


def pill_image(width, height, grey):
    """A bar with fully rounded ends (a dot when width equals height)."""
    mask = Image.new("L", (width * OVERSAMPLE, height * OVERSAMPLE), 0)
    ImageDraw.Draw(mask).rounded_rectangle(
        (0, 0, width * OVERSAMPLE - 1, height * OVERSAMPLE - 1), radius=height * OVERSAMPLE // 2, fill=255)
    image = Image.new("RGBA", (width, height), (grey, grey, grey, 0))
    image.putalpha(mask.resize((width, height), Image.Resampling.LANCZOS))
    return image


def main():
    folder = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).resolve().parent
    for height in (2160, 1080):
        def scaled(size):
            return size * height // 2160

        for name, text, weight, size, grey in TEXTS:
            save(text_image(text, weight, scaled(size), grey), folder, name, height)
        save(pill_image(scaled(DOT), scaled(DOT), 255), folder, "dot", height)
        save(pill_image(scaled(BAR_WIDTH), scaled(BAR_HEIGHT), BAR_TRACK_GREY), folder, "bar-track", height)
        save(pill_image(scaled(BAR_WIDTH), scaled(BAR_HEIGHT), BAR_FILL_GREY), folder, "bar-fill", height)


if __name__ == "__main__":
    main()
