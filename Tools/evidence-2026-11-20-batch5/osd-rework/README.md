# OSD rework evidence (2026-12-06)

Captured from the running PackagedCocoa app (ClevoKbGui), Windows App SDK 1.7.260224002,
Windows 11 Insider build 26340, 1920x1080 at 100 % scale. The app was launched by its
logon task (elevated); a UI Automation driver changed the Settings controls and pressed
"Show sample", a screen grabber watched the app log and captured the pill
(tools/ folder, more on the method below).

Every image is an unretouched screen capture, except the four marked "composed": those
only place captured frames on a labelled canvas, scaled 2x, with guide lines added.

## Backdrop options (Full style, Windows 11 animation, bottom center)

| File | What it shows |
|---|---|
| backdrop-acrylic.png | Acrylic: real `DesktopAcrylicController`, wallpaper shapes read through the blur |
| backdrop-mica.png | Mica: real `MicaController` (Kind Base) |
| backdrop-mica-alt.png | Mica Alt: `MicaController` Kind BaseAlt, visibly darker than Mica |
| backdrop-none.png | None: no window background at all, only the icon and the label |

The log (gui-log-osd-2026-12-06.txt) shows one window created per material
("osd: new acrylic window", "new mica window", "new micaAlt window", "new none window").

## Anchor-aware growth

| File | What it shows |
|---|---|
| anchor-growth-bottom-left.png (composed) | Three pills 146, 86 and 85 px wide all start at x = 16: the left edge stays, the right edge moves |
| anchor-growth-bottom-center.png (composed) | A 153 px pill at x = 883 and 86 / 85 px pills at x = 917: all centred on x = 960, both edges move |

The pill also hugs its content: widths are 85 to 153 px depending on the label (the
old window was fixed at 150 px). Bottom-anchored pills keep their bottom edge 15 px
above the taskbar whatever their height (48 px and 41 px pills in the same captures).

## Animation styles

| File | What it shows |
|---|---|
| animation-windows-11-frames.png (composed) | Windows 11 style: the pill rises from behind the taskbar with its final content from the first visible frame, holds, then sinks back behind the taskbar (window and content together) |
| animation-fade-frames.png (composed) | Fade style: the whole pill, backdrop included, dissolves in over about 200 ms, holds, dissolves out |
| animation-windows-11-at-rest.png, animation-fade-at-rest.png | The pill at rest in each style |

Motion numbers for the Windows 11 style were measured from the three recordings in
`WINUI\SCREEN RECORDS`: 305 ms entrance, cubic-bezier(0, 0.46, 0.39, 1), travel =
pill height + gap, no fade and no scale; 140 ms exit, cubic-bezier(0.70, 0.20, 0.85, 0.25).

## OSD on / off pills

| File | What it shows |
|---|---|
| pill-osd-off.png, pill-osd-on.png | Dedicated pills reading exactly "OSD Off" and "OSD On", no icon and no indicator; shown when the On-screen display switch is toggled |

## Settings

| File | What it shows |
|---|---|
| settings-osd-controls.png | The On-screen display section: Style, Position, Backdrop (Acrylic / Mica / Mica Alt / None), Animation (Windows 11 / Fade), Pause during games, lock-key pills, Show sample |

The wording of the Animation and Pause during games rows, and of the Backdrop
description, is placeholder text written for this build.

## Crash regression

| File | What it shows |
|---|---|
| regression-mica-pill-after-5-minutes.png | Result of replaying the sequence that crashed the app at 00:41:46 (two acrylic pills, the main window shown and hidden twice, then the switch to Mica) against the fixed build: the Mica pill shows, the app stays up |
| harness-runs.txt | Every scripted run made outside the app, before and after the fix |

## Tools (tools/)

`osd-set.ps1` (elevated UIA driver: opens Settings, runs actions, hides the window),
`osd-watch.ps1` (watches gui.log, captures the pill at rest and, with -Burst, frame
series of the entrance and exit), `run.sh`, `regress.sh` (the replay), `sheet.py` and
`pair.py` (the two composed image types), `osd-list-windows.ps1`.
