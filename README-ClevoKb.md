# PackagedCocoa v3.1 — WinUI 3 GUI + Background Helper

*(formerly "Clevo Keyboard Control" / ClevoKbGui; the exe is now `PackagedCocoa.exe`)*

A Windows 11 style control panel (WinUI 3, Mica, NavigationView) for Clevo single-zone RGB
keyboards (NP50SXX class, Insyde DCHU firmware), with a hidden helper that keeps effects
playing after the GUI closes.

```
PackagedCocoa.exe (WinUI 3 GUI, admin)
    │  writes
    ▼
%LocalAppData%\ClevoKb\state.ini          ← single source of truth
    │  polled every 50 ms                 (%LocalAppData%\ClevoKb\runtime.ini ← live output feed)
    ▼
KBInsydeColours.exe run  (hidden helper)  ← ALL keyboard/EC writes
    │                                     (InsydeDCHU.dll must sit next to it — the
    ▼                                      GUI build ships it automatically)
InsydeDCHU.dll → AcpiBridge.sys → EC
```

## GUI pages

**Effects ("Built-in Keyboard")** — realtime **keyboard preview** (full layout, follows the
helper's actual applied colour/brightness/backlight state via the `runtime.ini` feed),
**Enable backlight keyboard** switch with a Brightness expander, effect pills
(Static / Breathe / Color Breathe / Transform / Blink / Music Pulse / **Dynamic**) with
descriptions, and a two-column body: picker on the left, effect-specific customization on
the right.

- **Static**: "Based on" pills (Wallpaper / Windows accent / Manual) + **Recent colors**
  and **Built-in colors** swatch grids; the picker greys out while a system source drives
  the colour.
- **Effects**: palette chips (click to select, picker live-edits) + Speed + the
  **Effect Tune** expander (Bass/Mid/Treble/Full, Intensity, Smoothing) for Music Pulse,
  each with reset-to-defaults actions.
- **Dynamic**: the time-of-day schedule editor (migrated out of Static's sources).

**Settings** — Window backdrop (Mica / Mica Alt / Acrylic / None), Enable at boot (scheduled
task, no UAC at logon), close-behaviour selector, Restart/Stop background helper, preset
Export / Load (per-section checkboxes).

**External Keyboard** — control for a VIA-compatible QMK keyboard (raw HID, usage page
0xFF60/0x61, 32-byte reports, VIA protocol). Effect pills come from the device's own VIA
definition JSON (`%LocalAppData%\ClevoKb\via\*.json`, importable from the page; the
Essential75 definition ships there), falling back to the QMK standard RGB-matrix registry
plus a per-device trim editor for effects the firmware does not render. Brightness, effect
speed, hue/sat colour, and save-to-EEPROM (debounced auto-save + button). A
"Sync lighting between keyboards" toggle mirrors colour/brightness/effects in both
directions with an explicit internal→QMK effect mapping (static→solid, breathe→breathing,
colorbreathe→hue breathing, transform→cycle all, blink→jellybean raindrops, dynamic→solid);
unmatched effects sync colour+brightness only, and **Music Pulse streams the helper's live
pulse colour over HID at ≤30 Hz** (skip-unchanged, well inside the HID rate the hardware
accepts). Device-side changes (Fn shortcuts) are picked up by a 1 Hz poll.

> The VIA connection dislikes a second concurrent client: close the VIA app (or another
> PackagedCocoa instance) before using this page, or reads may interleave.

**About** — app name + version.

## Preview feed

The helper mirrors everything it actually pushes to the EC into
`%LocalAppData%\ClevoKb\runtime.ini` (`Color`, `Brightness`, `Enabled`, `Mode`, `Device`,
`Tick`). The GUI polls it at ~30 fps: effects animate the preview exactly like the hardware,
accent sync shows the true system colour, and the backlight switch dims/unlights the render.
Static sync only rewrites the feed when the colour actually changes, so on idle the GUI keeps
the helper's last applied look while the helper is alive; it falls back to the local state
only when the helper is stopped.

The `Device` field reports which write path is live: `insyde` (hardware), `fake`
(`CLEVO_KB_FAKE=1` test mode) or `none` (**InsydeDCHU.dll missing — every keyboard write
no-ops**). The status footer mirrors it: green dot = hardware writes, **orange dot =
"InsydeDCHU.dll not found, keyboard writes disabled"**, amber dot = test mode.

## Tray icon & close behaviour

A tray icon lives in the notification area (hidden overflow `^` until dragged out). Tooltip
shows the helper pid and current mode. Right-click menu: Open / Start / Restart / Stop /
Exit. Settings → *When the app closes*: Minimise to tray (default) / Keep helper running /
Stop the helper.

## Sidebar & window

`PaneDisplayMode="Auto"`: icon-only on narrow windows (hamburger expands), auto-expands on
wide windows. Pages slide in from the right/left depending on navigation direction. Content
centres with a max width on wide windows (Settings-app style).

## New in v3

- Realtime keyboard preview (see above).
- Backlight switch + brightness expander replace the "Off" pill.
- **Dynamic** effect: the schedule promoted to its own effect (`Mode=dynamic`; old
  `static` + `Source=schedule` states migrate automatically).
- Recent colors (last 8 picks) + Built-in colors on the Static page.
- Window backdrop setting (Mica default / Mica Alt / Acrylic / None).
- Full rename to PackagedCocoa (exe, tray, About); boot task re-registers itself to the new
  exe path on startup when "Enable at boot" is on. State folder stays `%LocalAppData%\ClevoKb`.
- Presets gained a "Dynamic schedule" section.

## Carried over from v2

- **Music Pulse** — WASAPI loopback beat envelope, tunable band/intensity/smoothing.
- **Static colour sync** — accent (`Explorer\Accent\AccentColorMenu`, ABGR), wallpaper
  dominant colour, schedule interpolation (now via the Dynamic effect).
- Live-applying throttle (picker updates the keyboard while dragging).
- Hardware EC modes removed (no effect on this keyboard).
- **Off** = master-off + brightness-0 (some firmwares ignore the master switch alone).

## CLI (additive, backwards compatible)

```
KBInsydeColours.exe setcolor R G B
KBInsydeColours.exe theme breathe|newcolourbreathe|colourtransform|blink
                        [--colors RRGGBB,RRGGBB,...] [--speed 0.25..4.0]
KBInsydeColours.exe brightness 0-255
KBInsydeColours.exe run          (background helper; do not run twice)
```

`CLEVO_KB_FAKE=1` routes every write to an in-memory fake (for testing without hardware).

## Safety — what is (and is never) sent

**Sent** (all through the keyboard command `SetDCHU_Data(103, …)`):

| Purpose | Payload (4 bytes) |
|---|---|
| Static colour | `{G, R, B, 0xF0}` + `WriteAppSettings(2,81,3,c)` + `WriteAppSettings(2,32,1,8)` |
| Brightness | `{raw, 0, 0, 0xF4}` → EC FDAT=6, 0–255 (fallback: 10-level `{0, lvl<<4, 0, 0xD0}` — flip via `CLEVO_KB_BRIGHTNESS_ENCODING_A`) |
| Master on/off | `{0,0,1/0,0x40}` |

**Never sent**: fan/thermal commands (`SetDCHU_Data` 104/105/121, packages 12/13/14), any
AppSettings page other than the two proven keyboard writes, and nothing at all unless
`InsydeDCHU.dll` and both exports load. Every EC write is paced (≥15 ms), inputs clamped,
unknown state values fall back to safe defaults, the helper refuses a second instance.

**Boot colour**: the EC forgets everything at power-off — "Enable at boot" re-applies the
last look at logon (scheduled task `ClevoKbHelper`), and the helper re-applies after sleep.

**Brightness polarity**: encoding B is anchored to the legacy codes (higher = brighter). If
inverted on your unit, rebuild with `/p:DefineConstants=CLEVO_KB_BRIGHTNESS_ENCODING_A`.

## Building

- C++ helper/CLI: build **Release | x64** (`CppKeyboardColour.sln`) → `KBInsydeColours.exe`,
  copy next to the GUI exe.
- GUI: `dotnet build ClevoKbGui/ClevoKbGui.csproj -c Release -p:Platform=x64`
  (needs .NET 8 SDK) → **`PackagedCocoa.exe`**.

## On-device verification checklist (things automation cannot prove)

1. Music Pulse while playing bass-heavy audio — pulse tracks beats.
2. Accent / wallpaper / Dynamic schedule colours and latency (~2 s) on real LEDs.
3. Brightness direction; flip encoding if inverted.
4. Sleep/resume re-apply and the logon task.
