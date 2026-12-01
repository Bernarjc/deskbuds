"""Gera os ícones do DeskBuds sem dependências externas.

Uso: python tools/generate-icons.py
Saída: src/DeskBuds.App/Assets/AppIcon.ico, TrayIcon.ico e AppIcon.png (256 px).
"""

import math
import struct
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ASSETS = ROOT / "src" / "DeskBuds.App" / "Assets"


def rounded_rect(x, y, cx, cy, hw, hh, r):
    dx = abs(x - cx) - (hw - r)
    dy = abs(y - cy) - (hh - r)
    outside = math.hypot(max(dx, 0), max(dy, 0))
    inside = min(max(dx, dy), 0)
    return outside + inside - r


def capsule(x, y, ax, ay, bx, by, r):
    px, py = x - ax, y - ay
    vx, vy = bx - ax, by - ay
    t = max(0.0, min(1.0, (px * vx + py * vy) / (vx * vx + vy * vy)))
    return math.hypot(px - vx * t, py - vy * t) - r


def circle(x, y, cx, cy, r):
    return math.hypot(x - cx, y - cy) - r


def bud(x, y, cx, cy, mirror):
    """Um fone: cabeça arredondada + haste, inclinado levemente."""
    s = -1 if mirror else 1
    head = circle(x, y, cx, cy, 0.13)
    stem = capsule(x, y, cx + s * 0.01, cy + 0.02, cx + s * 0.05, cy + 0.30, 0.055)
    tip = circle(x, y, cx - s * 0.085, cy - 0.01, 0.06)
    return min(head, stem, tip)


def shade(u, v, tray):
    """Retorna RGBA (0..1) para a coordenada normalizada (u, v) em [0, 1]."""
    bg = rounded_rect(u, v, 0.5, 0.5, 0.47, 0.47, 0.22 if not tray else 0.24)
    left = bud(u, v, 0.36, 0.34, mirror=False)
    right = bud(u, v, 0.64, 0.44, mirror=True)
    buds = min(left, right)

    # Fundo: degradê verde-água → azul petróleo.
    t = max(0.0, min(1.0, (u + v) / 2))
    top = (0.20, 0.86, 0.66)
    bottom = (0.05, 0.42, 0.55)
    base = tuple(top[i] * (1 - t) + bottom[i] * t for i in range(3))

    color = base
    alpha = 1.0 if bg <= 0 else 0.0
    if buds <= 0:
        color = (0.97, 0.99, 1.0)
        # brilho sutil na cabeça
        if circle(u, v, 0.33, 0.30, 0.04) <= 0 or circle(u, v, 0.61, 0.40, 0.04) <= 0:
            color = (0.80, 0.93, 0.95)
    elif buds <= 0.018:
        color = tuple(c * 0.55 for c in base)  # contorno escuro que separa os fones do fundo
    return (*color, alpha)


def render(size, tray=False):
    samples = 4
    pixels = bytearray()
    for py in range(size):
        pixels.append(0)  # filtro PNG "None"
        for px in range(size):
            acc = [0.0, 0.0, 0.0, 0.0]
            for sy in range(samples):
                for sx in range(samples):
                    u = (px + (sx + 0.5) / samples) / size
                    v = (py + (sy + 0.5) / samples) / size
                    r, g, b, a = shade(u, v, tray)
                    acc[0] += r * a
                    acc[1] += g * a
                    acc[2] += b * a
                    acc[3] += a
            n = samples * samples
            a = acc[3] / n
            if a > 0:
                rgb = [acc[i] / acc[3] for i in range(3)]
            else:
                rgb = [0, 0, 0]
            pixels.extend(int(round(c * 255)) for c in rgb)
            pixels.append(int(round(a * 255)))
    return png(size, size, bytes(pixels))


def png(width, height, raw):
    def chunk(kind, data):
        body = kind + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)

    header = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")


def ico(images):
    header = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries = b""
    data = b""
    for size, blob in images:
        entries += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)
        data += blob
    return header + entries + data


def main():
    ASSETS.mkdir(parents=True, exist_ok=True)
    app_sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    rendered = {size: render(size) for size in app_sizes}
    (ASSETS / "AppIcon.ico").write_bytes(ico([(s, rendered[s]) for s in app_sizes]))
    (ASSETS / "AppIcon.png").write_bytes(rendered[256])
    tray_sizes = [16, 20, 24, 32, 40, 48, 64]
    (ASSETS / "TrayIcon.ico").write_bytes(ico([(s, render(s, tray=True)) for s in tray_sizes]))
    print("Ícones gerados em", ASSETS)


if __name__ == "__main__":
    main()
