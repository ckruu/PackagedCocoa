# PackagedCocoa — Clevo keyboard control stack

A Windows control stack for Clevo/Acer OEM laptops (developed on an Aspire
A715-59G with the Clevo Control Center hotkey stack):

- **Helper daemon (C++, repo root)** — the elevated background service:
  EC/WMI hardware control (fans, power profiles, FlexiCharge, dGPU gate,
  Win-key lock), the per-app keyboard lighting engine (effects, audio reactivity,
  time-of-day schedule), the runtime/state INI contract shared with the GUI
  (`runtime.ini`, `state.ini`, `hardware.ini`, `hardware-cmd.ini`), and the
  InsydeDCHU.dll P/Invoke layer (`CppKbDeviceIdComWrapper`).
- **ClevoKbGui (WinUI 3 / Windows App SDK)** — the control app: per-app lighting,
  effects, external (VIA/QMK) keyboard support with keymap + macro editing,
  power/fan/charge dashboard, tray flyout, and the Settings pages
  (helper controls, Experimental stock-OEM Stash/Restore/Uninstall, native
  hotkey OSD).
- **Tools/** — research + evidence: WMI/EC/hotkey probe scripts, OEM
  stop-test evidence, UIA test drivers.

## Layout

```
CppKeyboardColour.vcxproj   helper daemon (builds KBInsydeColours.exe)
CppKbDeviceIdComWrapper     COM wrapper for InsydeDCHU device ids
ClevoKbGui/                 WinUI 3 GUI (dotnet build -c Release -p:Platform=x64)
Tools/                      probes + evidence
```

## Build

- Helper: Visual Studio C++ (vcpkg PulseAudio dependency for AudioPulse).
- GUI: `dotnet build ClevoKbGui -c Release -p:Platform=x64`
  (output: `ClevoKbGui/bin/x64/Release/net8.0-windows10.0.22621.0/win-x64/`).

Large binary artifacts, third-party tools (IRPMon, Procmon) and multi-MB raw
IRPMon capture dumps are gitignored; capture evidence lives in
`Tools/evidence-*/` as screenshots + logs.
