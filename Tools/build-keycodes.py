"""Build Assets/via-keycodes.json from the-via/app key-to-byte v12+v13 tables.

Categories follow VIA's own picker order (Basic/Media/Macro/Layers/Special/
Lightning/Custom). Labels are VIA-style: strip KC_, underscores to spaces,
special glyphs for nav/media.
"""
import json, io, re

V12 = r"C:\Users\caake\AppData\Local\Temp\cocoa-batch\via-ref\ktb-v12.ts"
V13 = r"C:\Users\caake\AppData\Local\Temp\cocoa-batch\via-ref\ktb-v13.ts"

def parse_ts(path, table):
    s = io.open(path, encoding='utf-8').read()
    out = {}
    for m in re.finditer(r'([A-Za-z0-9_]+):\s*(0x[0-9a-fA-F]+)', s):
        name, val = m.group(1), int(m.group(2), 16)
        if name.startswith('_'):
            continue  # versioning constants
        out[name] = val
    table.update(out)

table = {}
parse_ts(V12, table)
v13 = {}
parse_ts(V13, v13)

ARROWS = {0x004F: "\u2192", 0x0050: "\u2190", 0x0051: "\u2193", 0x0052: "\u2191"}

def category(name, val):
    if val in (0x0000, 0x0001) or name in ("KC_NO", "KC_TRNS", "RESET", "QK_BOOT", "DEBUG",
                                           "QK_CLEAR_EEPROM"):
        return "Special"
    if 0x7700 <= val <= 0x777F or name.startswith("DYN_"):
        return "Macro"
    if name.startswith(("QK_TO", "QK_MOMENTARY", "QK_DEF_LAYER", "QK_TOGGLE_LAYER",
                        "QK_ONE_SHOT_LAYER", "QK_LAYER_TAP", "QK_LAYER_MOD",
                        "QK_LAYER_TAP_TOGGLE", "FN_MO")):
        return "Layers"
    if 0x7800 <= val <= 0x7BFF:
        return "Lightning"
    if name.startswith("KC_") and (val <= 0x00A4 or 0x00E0 <= val <= 0x00E7):
        return "Basic"
    if name.startswith("KC_") and 0x00A5 <= val <= 0x00DF:
        return "Media"
    if name.startswith(("MAGIC_", "CMB_", "QK_GESC", "QK_GRAVE", "KC_SFTENT",
                        "KC_AS", "VLK_", "QK_REPEAT_KEY", "QK_ALT_REPEAT_KEY")):
        return "Special"
    return "Custom"  # MI_*, AU_*, MU_*, CLICKY_*, HPT_*, OUT_*, QK_KB ...

def label(name, val):
    if val in ARROWS:
        return ARROWS[val]
    n = name
    if n.startswith("KC_"):
        n = n[3:]
    if n.startswith("QK_"):
        n = n[3:]
    # macros show as M0..M15
    if name.startswith("QK_MACRO"):
        return f"M{val & 0x7F}"
    n = n.replace("_", " ").strip()
    return n or "Nothing"

entries = []
seen = set()
for name, val in sorted(table.items(), key=lambda kv: kv[1]):
    if val in seen:
        continue
    seen.add(val)
    if name.startswith("_"):
        continue
    entries.append({
        "value": val,
        "code": name,
        "label": label(name, val),
        "category": category(name, val),
    })
# v13 extensions (newer codes) appended, overriding duplicates by value
for name, val in sorted(v13.items(), key=lambda kv: kv[1]):
    if val in seen:
        continue
    seen.add(val)
    entries.append({
        "value": val,
        "code": name,
        "label": label(name, val),
        "category": category(name, val),
    })

# QK_MACRO_* are parameterized (0x7700+i) and absent from the ktb tables —
# synthesize the 16 slots so the Macro category matches the device's 16 macros.
for i in range(16):
    val = 0x7700 + i
    if val in seen:
        continue
    seen.add(val)
    entries.append({"value": val, "code": f"QK_MACRO_{i}", "label": f"M{i}", "category": "Macro"})
entries.sort(key=lambda e: e["value"])

data = {"version": "v12+v13", "keycodes": entries}
out = r"D:\Abima's User Folder\Desktop\Stuff\Home\Clevo Control Center\Nasi padang enak\Test\Build\ClevoKbGui\Assets\via-keycodes.json"
io.open(out, "w", encoding='utf-8').write(json.dumps(data, indent=1, ensure_ascii=False))
print(out, "entries:", len(entries))
for e in entries[:8]:
    print(" ", e)
