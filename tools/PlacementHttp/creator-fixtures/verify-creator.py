# #155 batch 12: an independent check of creator variants and thumbnails (local only). For each case it decodes the
# server's WebP with Pillow, renders its own reference from the server's master (decoded by Pillow) with the same
# planRenditions rectangles over black, and reports format, size, PSNR against that reference and the largest value
# found in the bars. Usage: python verify-creator.py <cases.json>; prints one JSON line per case.
import io
import json
import math
import sys

from PIL import Image


def psnr(a: bytes, b: bytes) -> float:
    total = sum((x - y) * (x - y) for x, y in zip(a, b))
    return float("inf") if total == 0 else 10 * math.log10(255 * 255 * len(a) / total)


for case in json.load(open(sys.argv[1], encoding="utf-8")):
    out = Image.open(io.BytesIO(open(case["file"], "rb").read()))
    info = {"name": case["name"], "format": out.format, "size": list(out.size)}
    master = Image.open(case["master"])
    info["masterFormat"] = master.format
    info["masterLossless"] = master.info.get("lossless") if "lossless" in master.info else None
    master = master.convert("RGBA")
    ow, oh = case["out"]
    sx, sy, sw, sh = case["sourceRect"]
    dx, dy, dw, dh = case["destRect"]
    reference = Image.new("RGBA", (ow, oh), (0, 0, 0, 255))
    part = master.resize((dw, dh), Image.BILINEAR, box=(sx, sy, sx + sw, sy + sh))
    reference.alpha_composite(part, (dx, dy))
    got = out.convert("RGB")
    info["psnr"] = round(psnr(got.tobytes(), reference.convert("RGB").tobytes()), 2)
    bars = 0
    if dw < ow or dh < oh:
        px = got.load()
        for y in range(0, oh, 3):
            for x in range(0, ow, 3):
                # Lossy WebP's deblocking filter smooths across the picture's edge, so only bars 8+ pixels away count.
                if not (dx - 8 <= x < dx + dw + 8 and dy - 8 <= y < dy + dh + 8):
                    bars = max(bars, *px[x, y])
    info["maxInBars"] = bars
    print(json.dumps(info), flush=True)
