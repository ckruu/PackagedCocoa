# Contact sheets from a watcher burst directory: entrance frames (top rows) and exit frames (bottom rows).
# usage: sheet.py <burst dir> <pill x> <pill y> <pill w> <out png> [scale]
import sys, os, csv
from PIL import Image, ImageDraw
d, px, py, pw, out = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4]), sys.argv[5]
scale = float(sys.argv[6]) if len(sys.argv) > 6 else 1.0
# region origin was (px - 220, py - 92), clamped at 0
ox, oy = max(0, px - 220), max(0, py - 92)
rows = [(r[0], float(r[1])) for r in csv.reader(open(os.path.join(d, 'frames.csv')))][1:]
def nearest(t):
    return min(rows, key=lambda r: abs(r[1] - t))[0]
enter = [nearest(t) for t in (20, 50, 80, 110, 150, 200, 260, 320)]
leave = [nearest(t) for t in (1830, 1900, 1960, 2000, 2030, 2060, 2090, 2200)]
def load(i):
    return Image.open([os.path.join(d, f) for f in os.listdir(d) if f.startswith(f"{int(i):04d}-")][0])
cw, ch = 250, 150
sheet = Image.new('RGB', (int(cw * scale) * 8, int(ch * scale) * 2 + 22), (30, 30, 30))
for row, (ids, label) in enumerate(((enter, "entrance"), (leave, "exit"))):
    for k, i in enumerate(ids):
        im = load(i)
        t = dict((a, b) for a, b in rows)[i]
        # crop: around the pill column, from above the rest position to the taskbar top
        x0 = px - ox - (cw - pw) // 2
        y0 = py - oy - 45
        crop = im.crop((x0, y0, x0 + cw, y0 + ch))
        if scale != 1.0:
            crop = crop.resize((int(cw * scale), int(ch * scale)), Image.LANCZOS)
        x = int(k * cw * scale); y = int(row * ch * scale) + 22
        sheet.paste(crop, (x, y))
        ImageDraw.Draw(sheet).text((x + 4, y + 2), f"{label} +{t:.0f} ms", fill=(255, 255, 0))
ImageDraw.Draw(sheet).text((4, 4), os.path.basename(d) + "   (times measured from the show log line)", fill=(255, 255, 255))
sheet.save(out)
print("ok", sheet.size)
