"""Draws the Home Assistant app's icon.png (256x256) and logo.png (500x200) without image libraries: a briefcase with a
magnifying glass on a blue tile, and for the logo the same tile beside three "job list" bars."""
import math
import os
import struct
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "..", "..", "homeassistant", "jobscraper")
BLUE, WHITE, DARK, CLEAR = (44, 86, 201, 255), (255, 255, 255, 255), (29, 58, 140, 255), (0, 0, 0, 0)


def png(path, w, h, pixel):
    rows = b"".join(b"\x00" + b"".join(struct.pack("4B", *pixel(x, y)) for x in range(w)) for y in range(h))
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0))
                + chunk(b"IDAT", zlib.compress(rows, 9)) + chunk(b"IEND", b""))


def rounded(x, y, x0, y0, x1, y1, r):
    if x < x0 or x > x1 or y < y0 or y > y1:
        return False
    cx = min(max(x, x0 + r), x1 - r)
    cy = min(max(y, y0 + r), y1 - r)
    return (x - cx) ** 2 + (y - cy) ** 2 <= r * r


def tile(x, y, s):
    """The icon in a square of size s (coordinates relative to it), or None outside it."""
    u, v = x / s, y / s
    if not rounded(u, v, 0, 0, 1, 1, 0.18):
        return None
    # Magnifying glass ring and handle (drawn over the briefcase).
    d = math.hypot(u - 0.62, v - 0.60)
    if 0.13 <= d <= 0.18:
        return DARK if d > 0.165 or d < 0.135 else WHITE
    if 0.71 <= u <= 0.86 and abs((v - 0.69) - (u - 0.71)) <= 0.035:
        return WHITE
    if d < 0.13:
        return BLUE
    # Briefcase: handle, body, clasp line.
    if rounded(u, v, 0.36, 0.20, 0.64, 0.38, 0.05) and not rounded(u, v, 0.41, 0.25, 0.59, 0.40, 0.03):
        return WHITE
    if rounded(u, v, 0.18, 0.33, 0.82, 0.78, 0.06):
        return DARK if abs(v - 0.50) < 0.018 else WHITE
    return BLUE


def icon(x, y):
    return tile(x, y, 256) or CLEAR


def logo(x, y):
    if x < 200:
        return tile(x, y, 200) or CLEAR
    for i, length in enumerate((280, 230, 255)):
        top = 40 + i * 45
        if rounded(x, y, 220, top, 220 + length * 0.97, top + 26, 13):
            return BLUE if i == 0 else (120, 145, 215, 255)
    return CLEAR


png(os.path.join(OUT, "icon.png"), 256, 256, icon)
png(os.path.join(OUT, "logo.png"), 500, 200, logo)
print("icon.png and logo.png written")
