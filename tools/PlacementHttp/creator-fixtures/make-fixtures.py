# #155 batch 12: synthetic creator-upload fixtures (Rosie). Small, made here from code, no real user content.
# Each accepted fixture is a pattern whose expected oriented pixels are written beside it as raw RGBA, so the server's
# normalizer can be checked exactly. Refused fixtures cover every format, animation and damage case the contract names.
# Usage: python make-fixtures.py <out-dir>   (writes the files and manifest.json)
import io
import json
import os
import struct
import sys
import zlib

from PIL import Image, ImageOps

out = sys.argv[1]
os.makedirs(out, exist_ok=True)
cases = []


def pattern(w, h, alpha=False):
    im = Image.new("RGBA" if alpha else "RGB", (w, h))
    px = im.load()
    for y in range(h):
        for x in range(w):
            c = ((x * 255) // max(1, w - 1), (y * 255) // max(1, h - 1), ((x // 4 + y // 4) % 2) * 255)
            px[x, y] = c + ((x * 7 + y * 3) % 256,) if alpha else c
    # A marker in the top-left corner, so orientation mistakes are visible.
    for y in range(min(4, h)):
        for x in range(min(6, w)):
            px[x, y] = (255, 0, 0, 255) if alpha else (255, 0, 0)
    return im


def save(name, data, expect, **extra):
    with open(os.path.join(out, name), "wb") as f:
        f.write(data)
    cases.append({"file": name, "expect": expect, **extra})


def encoded(im, fmt, **kw):
    b = io.BytesIO()
    im.save(b, fmt, **kw)
    return b.getvalue()


def accepted(name, im, fmt, lossy=False, **kw):
    data = encoded(im, fmt, **kw)
    # The reference is Pillow's own decode of the file, with its EXIF orientation applied.
    target = ImageOps.exif_transpose(Image.open(io.BytesIO(data))).convert("RGBA")
    raw = name + ".rgba"
    with open(os.path.join(out, raw), "wb") as f:
        f.write(target.tobytes())
    save(name, data, "ready", w=target.size[0], h=target.size[1], rgba=raw, lossy=lossy)


base = pattern(64, 40)
alpha = pattern(48, 30, alpha=True)
accepted("rgb.png", base, "PNG")
accepted("rgba.png", alpha, "PNG")
accepted("grey.png", base.convert("L"), "PNG")
accepted("palette.png", base.convert("P", palette=Image.Palette.ADAPTIVE, colors=64), "PNG")

accepted("baseline.jpg", base, "JPEG", lossy=True, quality=95)
accepted("progressive.jpg", base, "JPEG", lossy=True, quality=95, progressive=True)
accepted("lossy.webp", base, "WEBP", lossy=True, quality=95)
accepted("lossless-alpha.webp", alpha, "WEBP", lossless=True)
accepted("wide.png", pattern(300, 20), "PNG")
accepted("tall.png", pattern(20, 300), "PNG")
# EXIF orientations: the stored pixels are rotated, the tag says how to show them.
# Tag 6 means "turn 90 degrees clockwise to show", so the stored picture is the shown one turned counter-clockwise.
for tag, transpose in [(3, Image.Transpose.ROTATE_180), (6, Image.Transpose.ROTATE_90), (8, Image.Transpose.ROTATE_270)]:
    stored = base.transpose(transpose)
    exif = Image.Exif()
    exif[0x0112] = tag
    data = encoded(stored, "JPEG", quality=95, exif=exif.tobytes())
    shown = ImageOps.exif_transpose(Image.open(io.BytesIO(data))).convert("RGBA")
    assert shown.size == base.size, (tag, shown.size)
    raw = f"orientation-{tag}.jpg.rgba"
    with open(os.path.join(out, raw), "wb") as f:
        f.write(shown.tobytes())
    save(f"orientation-{tag}.jpg", data, "ready", w=shown.size[0], h=shown.size[1], rgba=raw, lossy=True)

# Refusals by format.
save("anim.gif", encoded(base, "GIF"), "unsupported")
save("pic.bmp", encoded(base, "BMP"), "unsupported")
save("pic.tiff", encoded(base, "TIFF"), "unsupported")
save("pic.ico", encoded(base, "ICO"), "unsupported")
save("pic.svg", b'<?xml version="1.0"?><svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"/>', "unsupported")
save("pic.avif", b"\x00\x00\x00\x1cftypavif\x00\x00\x00\x00avifmif1miaf" + b"\x00" * 64, "unsupported")
save("pic.heic", b"\x00\x00\x00\x18ftypheic\x00\x00\x00\x00mif1heic" + b"\x00" * 64, "unsupported")
save("random.bin", bytes(range(256)) * 4, "unsupported")
save("empty.png", b"", "empty")
# Animation.
frames = [base, base.transpose(Image.Transpose.FLIP_LEFT_RIGHT)]
b = io.BytesIO()
frames[0].save(b, "WEBP", save_all=True, append_images=frames[1:], duration=100)
save("anim.webp", b.getvalue(), "animated")
b = io.BytesIO()
frames[0].save(b, "PNG", save_all=True, append_images=frames[1:], duration=100)
save("anim.png", b.getvalue(), "animated")
# Damage.
good_png = encoded(base, "PNG")
good_jpg = encoded(base, "JPEG", quality=95)
good_webp = encoded(base, "WEBP", quality=95)
save("truncated.png", good_png[: len(good_png) // 2], "damaged")
save("truncated.jpg", good_jpg[: len(good_jpg) // 2], "damaged")
save("truncated.webp", good_webp[: len(good_webp) // 2], "damaged")
bad = bytearray(good_png)
bad[len(bad) // 2] ^= 0xFF
save("corrupt.png", bytes(bad), "damaged")
save("header-only.png", good_png[:33], "damaged")


def png_header(w, h, extra=b""):
    def chunk(t, d):
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xFFFFFFFF)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)) + extra


# Size limits read from the header alone (a decompression-bomb guard): nothing is decoded.
idat = zlib.compress(b"\x00" * 1000)
save("side-8001.png", png_header(8001, 10, b""), "too-big")
save("pixels-41m.png", png_header(6500, 6400, b""), "too-big")
# A tiny file that inflates to a 8000x5000 picture (40 MP, within the limits) and is truncated: refused as damaged,
# after a bounded decode, never stored.
bomb = zlib.compress(b"\x00" * (8000 * 3 + 1) * 64, 9)
def chunk(t, d):
    return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xFFFFFFFF)
save("bomb-truncated.png", png_header(8000, 5000, chunk(b"IDAT", bomb)), "damaged")


json.dump({"schema": 1, "note": "Synthetic creator-upload fixtures made by make-fixtures.py with Pillow; accepted cases carry their expected oriented RGBA pixels.", "cases": cases},
          open(os.path.join(out, "manifest.json"), "w", newline="\n"), indent=1)
print(len(cases))
