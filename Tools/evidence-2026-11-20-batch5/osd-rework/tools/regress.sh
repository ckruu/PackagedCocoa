#!/bin/bash
# usage: regress.sh
# Replays the sequence that crashed the app on 2026-12-06 at 00:41 (two acrylic
# pills, the main window shown and hidden over five minutes, then the switch to
# Mica with a sample pill) against the deployed build.
D=/c/Users/caake/AppData/Local/Temp/osd-evidence
cd "$D" || exit 1
alive() { tasklist //FI "IMAGENAME eq PackagedCocoa.exe" 2>/dev/null | grep -c PackagedCocoa; }

echo "[$(date +%T)] step 1: two acrylic pills (frame bursts)"
MAX=2 ./run.sh reg-acrylic burst "set:OsdStyleCombo=Full;set:OsdBackdropCombo=Acrylic;set:OsdPositionCombo=Bottom center;set:OsdAnimationCombo=Windows 11;preview;wait:6500;preview" 2>&1 | grep -E "NOT FOUND|show #|rest capture|burst frames|new .* window|attached|shows captured"
T0=$(date +%s)

sleep 60
echo "[$(date +%T)] step 2: main window shown, idle, hidden"
MAX=1 SECONDS=4 ./run.sh reg-idle1 rest "wait:2500" 2>&1 | grep -E "ready=|NOT FOUND|gui still"
sleep 90
echo "[$(date +%T)] step 3: main window shown, idle, hidden"
MAX=1 SECONDS=4 ./run.sh reg-idle2 rest "wait:2500" 2>&1 | grep -E "ready=|NOT FOUND|gui still"

while [ $(( $(date +%s) - T0 )) -lt 310 ]; do sleep 2; done
echo "[$(date +%T)] step 4: after $(( $(date +%s) - T0 )) s parked: switch to Mica and show a pill"
MAX=1 ./run.sh reg-mica rest "set:OsdBackdropCombo=Mica;wait:800;preview" 2>&1 | grep -E "NOT FOUND|combo .* now|show #|rest capture|new .* window|attached|shows captured"

echo "app alive: $(alive)"
grep "osd" /c/Users/caake/AppData/Local/ClevoKb/gui.log | tail -14 | cut -c1-170
echo "REGRESSION DONE"
