"""Measure per-key unit geometry from the keyboard mockup PNGs.

Detects keycap rectangles (connected components of the cap-fill brightness
band), clusters them into rows, derives 1u from the smallest standard key,
and prints each key's (x, y, w, h) in key units snapped to 0.05u.
Reference: WINUI/RESOURCES/Keyboard/Mockup_*.png (measuring tool only).
"""
import sys
from collections import deque
from PIL import Image

def components(mask, w, h):
    seen = [[False] * w for _ in range(h)]
    comps = []
    for y0 in range(h):
        for x0 in range(w):
            if mask[y0][x0] and not seen[y0][x0]:
                q = deque([(x0, y0)])
                seen[y0][x0] = True
                mnx = mxx = x0
                mny = mxy = y0
                area = 0
                while q:
                    x, y = q.popleft()
                    area += 1
                    mnx = min(mnx, x); mxx = max(mxx, x)
                    mny = min(mny, y); mxy = max(mxy, y)
                    for dx, dy in ((1,0),(-1,0),(0,1),(0,-1)):
                        nx, ny = x+dx, y+dy
                        if 0 <= nx < w and 0 <= ny < h and mask[ny][nx] and not seen[ny][nx]:
                            seen[ny][nx] = True
                            q.append((nx, ny))
                comps.append((mnx, mny, mxx, mxy, area))
    return comps

def measure(path):
    im = Image.open(path).convert('RGB')
    W, H = im.size
    px = im.load()
    # cap fill band: noticeably brighter than the background, darker than legends
    mask = [[all(40 <= px[x, y][c] <= 110 for c in range(3)) for x in range(W)] for y in range(H)]
    comps = components(mask, W, H)
    # keycaps: area >= 400 px and not the full background
    caps = [(a,b,c,d) for (a,b,c,d,area) in comps if area >= 400 and (c-a) < W*0.9]
    if not caps:
        print(path, ': no caps found'); return
    minx = min(c[0] for c in caps)
    miny = min(c[1] for c in caps)
    # unit: smallest key width (1u keys) among components
    widths = sorted(c[2]-c[0]+1 for c in caps)
    unit = widths[0]
    print(f"\n== {path.split(chr(92))[-1]}  {W}x{H}  caps={len(caps)}  unit={unit}px ==")
    # cluster rows by y center
    rows = {}
    for (a,b,c,d) in caps:
        cy = (b+d)//2
        key = min(rows.keys(), key=lambda k: abs(k-cy)) if rows else None
        if key is None or abs(key-cy) > 12:
            rows[cy] = []
        rows[min(rows.keys(), key=lambda k: abs(k-cy))].append((a,b,c,d))
    for ry in sorted(rows):
        row = sorted(rows[ry], key=lambda c: c[0])
        out = []
        for (a,b,c,d) in row:
            ux = (a-minx)/unit
            uy = (b-miny)/unit
            uw = (c-a+1)/unit
            uh = (d-b+1)/unit
            out.append(f"x{ux:.2f} y{uy:.2f} w{uw:.2f} h{uh:.2f}")
        print(f" row@{ry}: " + ' | '.join(out))

measure(sys.argv[1] if len(sys.argv) > 1 else r"D:\Abima's User Folder\Desktop\Stuff\Home\Clevo Control Center\WINUI\RESOURCES\Keyboard\Mockup_Essential75 Keyboard Layout.png")
