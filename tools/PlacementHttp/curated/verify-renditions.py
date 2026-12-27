# #155 batch 11: an independent check of the server's curated renditions, run by --catalog-batch11 (local only).
# For each case it:
# - decodes the server's JPEG with Pillow and reports its format, mode, size, progressive flag and subsampling;
# - compares the decode with the server's own pre-encode pixels (PSNR), next to the PSNR of Pillow's own encode of
#   those pixels at the same quality and subsampling, so the encoder is judged against a reference encoder;
# - recomputes the rendition from the source with its own exact area average (fractional pixel coverage, written
#   here independently of the C#), with black outside the destination, and reports the largest difference.
# Prints one JSON line per case. Usage: python verify-renditions.py <cases.json>
import io
import json
import math
import sys
from fractions import Fraction

from PIL import Image, JpegImagePlugin


def psnr(a: bytes, b: bytes) -> float:
    total = sum((x - y) * (x - y) for x, y in zip(a, b))
    return float("inf") if total == 0 else 10 * math.log10(255 * 255 * len(a) / total)


def coverage(start: int, length: int, count: int):
    """For each output sample, (source index, weight) pairs: the exact share of its footprint each source pixel covers."""
    scale = Fraction(length, count)
    taps = []
    for i in range(count):
        lo, hi = start + i * scale, start + (i + 1) * scale
        row = []
        p = math.floor(lo)
        while p < hi:
            weight = min(hi, p + 1) - max(lo, p)
            if weight > 0:
                row.append((p, float(weight / scale)))
            p += 1
        taps.append(row)
    return taps


def area_average(source: Image.Image, rect, dest):
    sx, sy, sw, sh = rect
    dx, dy, dw, dh = dest
    width = source.size[0]
    src = source.tobytes()
    cols = coverage(sx, sw, dw)
    rows = coverage(sy, sh, dh)
    # Horizontal pass over only the source rows used.
    needed = sorted({p for row in rows for p, _ in row})
    horizontal = {}
    for y in needed:
        base = y * width * 3
        line = []
        for taps in cols:
            r = g = b = 0.0
            for x, w in taps:
                at = base + x * 3
                r += src[at] * w
                g += src[at + 1] * w
                b += src[at + 2] * w
            line.append((r, g, b))
        horizontal[y] = line
    out = bytearray(1600 * 900 * 3)
    for j, taps in enumerate(rows):
        acc = [[0.0, 0.0, 0.0] for _ in range(dw)]
        for y, w in taps:
            line = horizontal[y]
            for i in range(dw):
                px = line[i]
                a = acc[i]
                a[0] += px[0] * w
                a[1] += px[1] * w
                a[2] += px[2] * w
        at = ((dy + j) * 1600 + dx) * 3
        for i in range(dw):
            for k in range(3):
                out[at + i * 3 + k] = max(0, min(255, math.floor(acc[i][k] + 0.5)))
    return bytes(out)


def main() -> None:
    cases = json.load(open(sys.argv[1], encoding="utf-8"))
    for case in cases:
        jpeg = open(case["jpeg"], "rb").read()
        decoded = Image.open(io.BytesIO(jpeg))
        info = {"name": case["name"], "format": decoded.format, "mode": decoded.mode, "size": list(decoded.size),
                "progressive": bool(decoded.info.get("progressive")), "subsampling": JpegImagePlugin.get_sampling(decoded)}
        pixels = open(case["rgb"], "rb").read()
        info["psnr"] = round(psnr(decoded.convert("RGB").tobytes(), pixels), 2)
        reference = io.BytesIO()
        Image.frombytes("RGB", (1600, 900), pixels).save(reference, "JPEG", quality=case["quality"], subsampling=2)
        info["pillowPsnr"] = round(psnr(Image.open(io.BytesIO(reference.getvalue())).convert("RGB").tobytes(), pixels), 2)
        info["bytes"] = len(jpeg)
        info["pillowBytes"] = reference.tell()
        expected = area_average(Image.open(case["source"]).convert("RGB"), case["sourceRect"], case["destRect"])
        diffs = [abs(x - y) for x, y in zip(expected, pixels)]
        info["maxDiffFromAreaAverage"] = max(diffs)
        info["differingSamples"] = sum(1 for d in diffs if d)
        print(json.dumps(info), flush=True)


main()
