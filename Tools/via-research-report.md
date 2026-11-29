# VIA full-feature research — Essential75 (VID 36B0, PID 3058)

Batch: research + live probe only (no keymap/macro feature implementation).
Probe: `PackagedCocoa.exe --via-probe` (headless, `Services/ViaProbe.cs` over
`ViaHidService.RawTransactionAsync`), full raw log at
`%LocalAppData%\ClevoKb\via-probe.log` (2026-11-20 01:32 run).

## Sources checked (ground truth)

| Claim | Source |
|---|---|
| Command-id table (0x01..0x15, 0xFF) | QMK `quantum/via.h` lines 55–76 (`id_dynamic_keymap_get_keycode = 0x04`, `id_dynamic_keymap_get_layer_count = 0x11`, macros `0x0C`–`0x10`, encoder `0x14`/`0x15`) — fetched from qmk_firmware master |
| Reply construction | QMK `quantum/via.c` lines 398–476 (keymap get echoes `[id, layer, row, col, kc_hi, kc_lo]`; set = `(command_data[3] << 8) | command_data[4]`; encoder `command_data[2] != 0` = clockwise) |
| Macro buffer validity convention | QMK `quantum/dynamic_keymap.c` lines 140–149: "Check the last byte of the buffer. If it's not zero, then we are in the middle of buffer writing, possibly an aborted buffer write. So do nothing." → a host must keep the LAST byte 0 except while writing (VIA sets 0xFF first, 0 at the end) |
| Keycode name↔value | `the-via/app` `src/utils/key-to-byte/v11.ts`/`v12.ts`/`v13.ts` (the `the-via/keycodes` repo no longer exists — org now hosts releases/app/keyboards/firmware/website/reader/devtools/pelpi/preview-kb/plavit; the app consumes versioned keycode tables in `key-to-byte/`) |

## Live probe results (actual read-backs)

| Command | Expected (QMK source) | Observed on Essential75 |
|---|---|---|
| `0x01` protocol version | `[id, minor, major]` | **minor 12, major 0 → protocol 0x000C** |
| `0x11` layer count | `command_data[0] = count` | **4 layers** |
| `0x04` get keycode (layer,row,col) | echoes `[id, layer, row, col, kc_hi, kc_lo]` | **matrix 8 rows × 22 cols answered (176/176 positions on layer 0)**; samples: (0,0,0)=`0x7C16` **KC_GESC** on ALL layers (identical — the Esc key is a Grave-Escape); (0,0,1..)=KC_F5..; layer 1: 0x00BE/0x00BD (media); layer 2: 0x0808 QK_MODS; layer 3: KC_F1.. |
| `0x05` set keycode | echoes the write | **round trip at (0,0,0) wrote the key's own value (0x7C16) back and verified identical** — no functional change, 2 EEPROM writes total |
| `0x0C` macro count | `command_data[0] = count` | **16 macros** (QMK default `DYNAMIC_KEYMAP_MACRO_COUNT`) |
| `0x0D` macro buffer size | 16-bit BE `command_data[0..1]` | **322 bytes** |
| `0x0E` macro get buffer (28-byte chunks, `[off_hi, off_lo, size]` tail) | bytes at `command_data[3..]` | **322/322 bytes read, 0 failed chunks**; head `01 02 e3 01 02 e1 73 00…` (non-empty — the user has ≥1 macro; 0x00 terminators delimit macros; 0x01/0x02 prefixes = down/up events per QMK send_string encoding) |
| `0x14` get encoder (layer 0, id 0) | `[id, layer, id, cw, kc_hi, kc_lo]` | **CW = 0x00A9 `KC_VOLU`, CCW = 0x00AA `KC_VOLD`** — the knob is a volume encoder on layer 0 |
| `0x0F` macro set buffer | requires the validity convention | **NOT SENT** (implementation must set last byte 0xFF → write → 0) |
| `0x10` macro reset | erases all macros | **NOT SENT** (destructive) |

## Deviations / flags vs the QMK source

1. **Reply offset layout is `[command_id, command_data...]`** — the lighting
   commands (0x07/0x08) put the channel at payload[1], which had anchored a
   wrong first probe; dynamic-keymap replies carry command_data from payload[1]
   instead (0x11's count at [1], 0x04's layer echo at [1]). The probe's first
   run mis-parsed all three; fixed by reading via.c's dispatch before trusting
   any offset.
2. **The `the-via/keycodes` repo no longer exists** (GitHub org lists it not).
   The keycode dataset now ships inside `the-via/app` as versioned TS tables
   (`key-to-byte/v10..v13.ts`); v12 is the 501-entry base (KC_A=0x0004 …
   FN_MO13=0x7C77, `_QK_MACRO: 0x7700..0x777F`). A future picker UI should
   convert v12+v13 into a JSON asset (same pattern as the keyboard layouts).
3. **Macro buffer non-empty (user data present)** — any future implementation
   MUST round-trip the full buffer (validity flag convention above) and never
   call `0x10`.
4. The matrix answers on all 8×22 positions — the board's wiring is dense;
   positions beyond the physical keys return `KC_NO`/`KC_TRNS` padding, so a
   keymap UI should map matrix (row,col) → visual keys via the layout data
   rather than assuming a rectangle.

## Feature-batch implementation skeleton (NOT built here)

- `ViaHidService`: typed wrappers `GetLayerCount()`, `GetKeycode(l,r,c)`,
  `SetKeycode(l,r,c,kc)`, `GetMacroCount/Size`, `GetMacroBuffer/SetMacroBuffer`
  (chunked, validity-flag protocol), `GetEncoder(l,id,cw)` — all over
  `RawTransactionAsync`.
- `KbState` additions next to `[External]`: per-device keymap snapshot cache,
  macro list, layer visibility.
- UI: Keymap pane on the External page keyed off the Essential75 layout JSON
  (click a visual key → keycode picker fed by a converted keycode JSON asset);
  macro editor over the 322-byte buffer with the validity-flag write sequence;
  encoder editor for (layer, id, cw/ccw).
- Probe remains as the regression harness (`--via-probe`) for any firmware
  change.
