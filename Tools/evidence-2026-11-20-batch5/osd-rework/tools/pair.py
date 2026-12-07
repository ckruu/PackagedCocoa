# Stacks the rest captures of one watcher run on one screen-aligned canvas, so
# the anchor rule is visible: a guide line marks the edge (or center) that must
# stay put while the pill changes width.
# usage: pair.py <tag> <out png> <x0> <y0> <x1> <y1> <guide x> <caption> [pill names, comma separated]
import sys, re, os
from PIL import Image, ImageDraw

tag, out = sys.argv[1], sys.argv[2]
x0, y0, x1, y1 = (int(v) for v in sys.argv[3:7])
gx, caption = int(sys.argv[7]), sys.argv[8]
names = sys.argv[9].split(',') if len(sys.argv) > 9 else []

here = os.path.dirname(os.path.abspath(__file__))
text = open(os.path.join(here, 'watch-%s.txt' % tag), encoding='utf-8').read()
shows = re.findall(r'show #(\d+): mode=(\w+) size=(\d+)x(\d+) at (-?\d+),(-?\d+)', text)
caps = {}
for m in re.finditer(r'rest capture: pill-' + re.escape(tag) + r'-(\d+)\.png\s+crop (-?\d+),(-?\d+) (\d+)x(\d+)', text):
    caps[m.group(1)] = tuple(int(v) for v in m.groups()[1:])

S = 2                      # output scale
strip = y1 - y0
head = 34
W, H = (x1 - x0) * S, head + len(shows) * (strip * S + 26)
img = Image.new('RGB', (W, H), (28, 28, 32))
d = ImageDraw.Draw(img)
d.text((8, 10), caption, fill=(255, 255, 255))
d.text((8, head - 14), 'screen region x %d..%d, y %d..%d (2x). Guide line: x = %d. Uncaptured areas are dark gray.' % (x0, x1, y0, y1, gx), fill=(170, 170, 175))

for i, (n, mode, w, h, px, py) in enumerate(shows):
    w, h, px, py = int(w), int(h), int(px), int(py)
    top = head + i * (strip * S + 26)
    tile = Image.new('RGB', ((x1 - x0) * S, strip * S), (70, 70, 74))
    if n in caps:
        cx, cy, cw, ch = caps[n]
        cap = Image.open(os.path.join(here, 'pill-%s-%s.png' % (tag, n))).convert('RGB')
        # overlap of the capture with the canvas region, in screen coordinates
        ax0, ay0 = max(x0, cx), max(y0, cy)
        ax1, ay1 = min(x1, cx + cw), min(y1, cy + ch)
        if ax1 > ax0 and ay1 > ay0:
            piece = cap.crop((ax0 - cx, ay0 - cy, ax1 - cx, ay1 - cy)).resize(((ax1 - ax0) * S, (ay1 - ay0) * S), Image.LANCZOS)
            tile.paste(piece, ((ax0 - x0) * S, (ay0 - y0) * S))
    img.paste(tile, (0, top))
    # guide line at the anchored coordinate
    gxp = (gx - x0) * S
    for yy in range(top, top + strip * S, 8):
        d.line([(gxp, yy), (gxp, min(yy + 4, top + strip * S))], fill=(255, 210, 0))
    # pill outline edges
    for ex in (px, px + w):
        exp_ = (ex - x0) * S
        d.line([(exp_, top), (exp_, top + strip * S)], fill=(90, 200, 255))
    name = names[i] if i < len(names) else ''
    d.text((8, top + strip * S + 6), '%d. %s  %s pill %dx%d px at x=%d: left edge %d, right edge %d, center %.1f'
           % (i + 1, name, mode, int(w), int(h), int(px), int(px), int(px) + int(w), int(px) + int(w) / 2.0), fill=(230, 230, 235))

img.save(out)
print('ok', img.size)
