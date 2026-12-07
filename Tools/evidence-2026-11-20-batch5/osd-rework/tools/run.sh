#!/bin/bash
# usage: run.sh <tag> <burst|rest> "<actions>"   (env MAX = number of shows to capture)
tag="$1"; mode="$2"; actions="$3"
D='/c/Users/caake/AppData/Local/Temp/osd-evidence'
W='C:\Users\caake\AppData\Local\Temp\osd-evidence'
rm -f "$D/set-$tag.txt" "$D/watch-$tag.txt"
printf '%s' "$actions" > "$D/plan-$tag.txt"
B=""; [ "$mode" = "burst" ] && B="-Burst"
# WATCH_SECONDS = how long the watcher tails the log (default 90). Not named
# SECONDS: that is a bash built-in and is always set.
powershell -NoProfile -ExecutionPolicy Bypass -File "$W\\osd-watch.ps1" -Tag "$tag" -Seconds "${WATCH_SECONDS:-90}" $B -Max "${MAX:-1}" > /dev/null 2>&1 &
sleep 1.5
powershell -NoProfile -Command "Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File','$W\\osd-set.ps1','-Actions','file','-Tag','$tag','-Plan','$W\\plan-$tag.txt'"
for i in $(seq 1 100); do grep -q "DONE" "$D/set-$tag.txt" 2>/dev/null && break; sleep 1; done
for i in $(seq 1 100); do grep -q "DONE" "$D/watch-$tag.txt" 2>/dev/null && break; sleep 1; done
wait
echo "=== $tag ==="; grep -v "state.ini\|control \|gui still\|main window\|^$" "$D/set-$tag.txt" | cut -c14-170
cat "$D/watch-$tag.txt" | cut -c1-190
