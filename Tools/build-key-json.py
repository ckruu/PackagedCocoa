"""Build the keyboard JSON data files from the measured mockup rects.

Geometry: measured cap rects (Tools/measure-keyboards.py) snapped to 0.05u;
labels transcribed from the mockups (top-legend = label, bottom = sub).
Icons: win/copilot SVG keys. Shape: knob = rotary encoder (Essential75).
"""
import json, io

def snap(v): return round(v * 20) / 20.0

def K(x, y, w, h, label="", sub=None, icon=None, shape=None, wrap=False):
    k = {"x": snap(x), "y": snap(y), "w": snap(w), "h": snap(h)}
    if label: k["label"] = label
    if sub: k["sub"] = sub
    if icon: k["icon"] = icon
    if shape: k["shape"] = shape
    if wrap: k["wrap"] = True
    return k

# ---------------- Built-in laptop keyboard (unit = 1u cap width) ----------------
B = []
# row 0: half-height F-row (h 0.70)
f0x = [0, 1.30, 2.55, 3.85, 5.10, 6.38, 7.64, 8.92, 10.18, 11.46, 12.72, 14.00, 15.26, 16.54, 17.79, 19.08, 20.56, 21.92, 23.31, 24.67]
f0w = [1.00, 1.05, 1.10, 1.05, 1.10, 1.05, 1.10, 1.05, 1.10, 1.05, 1.10, 1.05, 1.10, 1.05, 1.10, 1.05, 1.15, 1.20, 1.15, 1.20]
f0l = [("Esc",None),("F1",None),("F2",None),("F3",None),("F4",None),("F5",None),("F6",None),("F7",None),("F8",None),("F9",None),("F10",None),("F11",None),("F12",None),("Prt Sc","SysRq"),("Ins","ScrLk"),("Del",None),("Home",None),("End",None),("Pg Up","Pause"),("Pg Dn","Break")]
for x, w, (l, s) in zip(f0x, f0w, f0l):
    B.append(K(x, 0, w, 0.70, l, s))
# row 1: ~ 1..0 - = Backspace + NumLk / * -
r1x = [0, 1.33, 2.69, 4.08, 5.46, 6.85, 8.21, 9.59, 10.97, 12.36, 13.72, 15.10, 16.49]
r1l = [("~","`"),("!","1"),("@","2"),("#","3"),("$","4"),("%","5"),("^","6"),("&","7"),("*","8"),("(","9"),(")","0"),("_","-"),("+","=")]
for x, (l, s) in zip(r1x, r1l):
    B.append(K(x, 0.90, 1.18, 1.18, l, s))
B += [K(17.87, 0.90, 2.28, 1.18, "Backspace"),
      K(20.56, 0.90, 1.18, 1.18, "Num Lk", wrap=True),
      K(21.92, 0.90, 1.18, 1.18, "/"),
      K(23.28, 0.90, 1.18, 1.18, "*"),
      K(24.67, 0.90, 1.18, 1.18, "-")]
# row 2: Tab Q..\ + 7 8 9 (+ tall)
r2x = [0, 2.18, 3.54, 4.92, 6.31, 7.69, 9.05, 10.44, 11.82, 13.21, 14.56, 15.95, 17.33]
r2l = [("Tab",None),("Q",None),("W",None),("E",None),("R",None),("T",None),("Y",None),("U",None),("I",None),("O",None),("P",None),("[","{"),("]","}")]
for x, (l, s) in zip(r2x, r2l):
    B.append(K(x, 2.28, 1.18 if x else 2.03, 1.18, l, s))
B += [K(18.72, 2.28, 1.44, 1.18, "\\"),
      K(20.56, 2.28, 1.18, 1.18, "7", "Home"),
      K(21.92, 2.28, 1.18, 1.18, "8", "\u2191"),
      K(23.28, 2.28, 1.18, 1.18, "9", "PgUp"),
      K(24.67, 2.28, 1.15, 2.56, "+", shape="tall")]
# row 3: Caps A..' Enter + 4 5 6
r3x = [0, 2.54, 3.90, 5.28, 6.67, 8.05, 9.44, 10.82, 12.21, 13.59, 14.97, 16.36]
r3l = [("CapsLk",None),("A",None),("S",None),("D",None),("F",None),("G",None),("H",None),("J",None),("K",None),("L",None),(":",";"),("\"","'")]
for x, (l, s) in zip(r3x, r3l):
    B.append(K(x, 3.67, 1.18 if x else 2.38, 1.18, l, s))
B += [K(17.74, 3.67, 2.41, 1.18, "Enter"),
      K(20.56, 3.67, 1.18, 1.18, "4", "\u2190"),
      K(21.92, 3.67, 1.18, 1.18, "5"),
      K(23.28, 3.67, 1.18, 1.18, "6", "\u2192")]
# row 4: Shift Z..M , . / Shift ↑ 1 2 3
r4x = [0, 3.18, 4.56, 5.95, 7.33, 8.72, 10.10, 11.49, 12.87, 14.26, 15.64, 17.03, 18.97, 20.56, 21.92, 23.28]
r4l = [("Shift",None),("Z",None),("X",None),("C",None),("V",None),("B",None),("N",None),("M",None),("<",","),(">","."),("?","/"),("Shift",None),("\u2191",None),("1","End"),("2","\u2193"),("3","PgDn")]
r4w = [3.03, 1.18, 1.18, 1.18, 1.18, 1.18, 1.18, 1.18, 1.18, 1.18, 1.18, 1.74, 1.18, 1.18, 1.18, 1.18]
for x, w, (l, s) in zip(r4x, r4w, r4l):
    B.append(K(x, 5.05, w, 1.18, l, s))
# row 5: Ctrl Fn Win Alt Space Alt Copilot Ctrl ← ↓ → 0 .  (+ tall Enter continues)
r5x = [0, 1.87, 3.23, 4.59, 5.97, 12.92, 14.28, 15.67, 17.62, 18.97, 20.56, 21.92, 23.28]
r5k = [K(0, 6.44, 1.72, 1.18, "Ctrl"), K(1.87, 6.44, 1.18, 1.18, "Fn"),
       K(3.23, 6.44, 1.18, 1.18, icon="win"), K(4.59, 6.44, 1.21, 1.18, "Alt"),
       K(5.97, 6.44, 6.77, 1.18),
       K(12.92, 6.44, 1.18, 1.18, "Alt"), K(14.28, 6.44, 1.21, 1.18, icon="copilot"),
       K(15.67, 6.44, 1.77, 1.18, "Ctrl"), K(17.62, 6.44, 1.18, 1.18, "\u2190"),
       K(18.97, 6.44, 1.18, 1.18, "\u2193"), K(20.56, 6.44, 1.18, 1.18, "\u2192"),
       K(21.92, 6.44, 1.18, 1.18, "0", "Ins"), K(23.28, 6.44, 1.18, 1.18, ".", "Del")]
B += r5k

# ---------------- Essential75 (75%, full-height F-row + encoder knob) ----------------
E = []
# row 0
e0x = [0, 1.36, 2.47, 3.60, 4.73, 6.09, 7.20, 8.33, 9.47, 10.82, 11.93, 13.07, 14.20, 15.56]
for x in e0x:
    E.append(K(x, 0, 1.02, 1.02, "Esc" if x == 0 else None) if x == 0 else K(x, 0, 1.02, 1.02))
E[0]["label"] = "Esc"
for i, x in enumerate(e0x[1:13], start=1):
    E[i]["label"] = f"F{i}"
E[13]["label"] = "Del"
E.append(K(16.67, 0, 1.04, 1.02, shape="knob"))
# row 1
e1x = [0, 1.13, 2.24, 3.38, 4.51, 5.64, 6.76, 7.89, 9.02, 10.16, 11.27, 12.40, 13.53]
e1l = [("~","`"),("!","1"),("@","2"),("#","3"),("$","4"),("%","5"),("^","6"),("&","7"),("*","8"),("(","9"),(")","0"),("_","-"),("+","=")]
for x, (l, s) in zip(e1x, e1l):
    E.append(K(x, 1.36, 1.02, 1.02, l, s))
E += [K(14.67, 1.36, 1.91, 1.02, "Backspace"), K(16.69, 1.36, 1.04, 1.02, "Home")]
# row 2
e2x = [0, 1.87, 2.96, 4.07, 5.18, 6.29, 7.40, 8.51, 9.62, 10.73, 11.84, 12.96, 14.07]
e2l = [("Tab",None),("Q",None),("W",None),("E",None),("R",None),("T",None),("Y",None),("U",None),("I",None),("O",None),("P",None),("[","{"),("]","}")]
for x, (l, s) in zip(e2x, e2l):
    E.append(K(x, 2.51, 1.02 if x else 1.76, 1.02, l, s))
E += [K(15.18, 2.51, 1.40, 1.02, "\\"), K(16.69, 2.51, 1.04, 1.02, "End")]
# row 3
e3x = [0, 2.18, 3.29, 4.42, 5.56, 6.69, 7.82, 8.96, 10.09, 11.22, 12.36, 13.49]
e3l = [("CapsLk",None),("A",None),("S",None),("D",None),("F",None),("G",None),("H",None),("J",None),("K",None),("L",None),(":",";"),("\"","'")]
for x, (l, s) in zip(e3x, e3l):
    E.append(K(x, 3.67, 1.02 if x else 2.07, 1.02, l, s))
E += [K(14.62, 3.67, 1.96, 1.02, "Enter"), K(16.69, 3.67, 1.04, 1.02, "PgUp")]
# row 4
e4x = [0, 2.73, 3.87, 5.00, 6.13, 7.27, 8.40, 9.53, 10.67, 11.80, 12.93, 14.07, 15.58]
e4l = [("Shift",None),("Z",None),("X",None),("C",None),("V",None),("B",None),("N",None),("M",None),("<",","),(">", "."),("?","/"),("Shift",None),("\u2191",None)]
e4w = [2.62, 1.02, 1.02, 1.02, 1.02, 1.02, 1.02, 1.02, 1.02, 1.02, 1.40, 1.40, 1.02]
for x, w, (l, s) in zip(e4x, e4w, e4l):
    E.append(K(x, 4.82, w, 1.02, l, s))
E.append(K(16.69, 4.82, 1.04, 1.02, "PgDn"))
# row 5
E += [K(0, 5.98, 1.29, 1.02, "Ctrl"), K(1.40, 5.98, 1.29, 1.02, icon="win"),
      K(2.80, 5.98, 1.29, 1.02, "Alt"), K(4.20, 5.98, 7.24, 1.02),
      K(11.56, 5.98, 1.29, 1.02, "Alt"), K(12.96, 5.98, 1.29, 1.02, "Fn"),
      K(14.47, 5.98, 1.02, 1.02, "\u2190"), K(15.58, 5.98, 1.02, 1.02, "\u2193"),
      K(16.69, 5.98, 1.04, 1.02, "\u2192")]

for name, keys, w, h in [("Built-in Keyboard", B, 25.85, 7.62), ("Essential75", E, 17.75, 7.00)]:
    data = {"name": name, "unit": 40, "gap": 5, "width": w, "height": h, "keys": keys}
    slug = "builtin" if "Built" in name else "esse75"
    path = rf"D:\Abima's User Folder\Desktop\Stuff\Home\Clevo Control Center\Nasi padang enak\Test\Build\ClevoKbGui\Assets\keyboard-{slug}.json"
    io.open(path, "w", encoding="utf-8").write(json.dumps(data, indent=1, ensure_ascii=False))
    print(path, "keys:", len(keys))
