#!/usr/bin/env bash
set -euo pipefail
export LANG=C.UTF-8
openbox >"$RUNNER_TEMP/kolechko-openbox.log" 2>&1 &
wm_pid=$!
for ((attempt = 0; attempt < 50; attempt++)); do
    if xprop -root _NET_SUPPORTING_WM_CHECK | grep -q 'window id # 0x'; then break; fi
    sleep 0.1
done
/opt/kolechko/Kolechko &
app_pid=$!
trap 'kill "$app_pid" "$wm_pid" 2>/dev/null || true' EXIT

# Avalonia exports the UTF-8 title in _NET_WM_NAME and the real process ID
# in _NET_WM_PID. Older xdotool builds search the legacy WM_NAME property.
for ((attempt = 0; attempt < 60; attempt++)); do
    kill -0 "$app_pid" || { wait "$app_pid"; exit 1; }
    for win in $(xdotool search --onlyvisible --pid "$app_pid" || true); do
        title=$(xprop -id "$win" _NET_WM_NAME)
        geometry=$(xdotool getwindowgeometry --shell "$win")
        width=$(sed -n 's/^WIDTH=//p' <<< "$geometry")
        height=$(sed -n 's/^HEIGHT=//p' <<< "$geometry")
        if [[ "$title" == *'UTF8_STRING)'* ]] && (( width >= 500 && height >= 300 )); then
            echo "Found installed application window $win ($title)"
            exit 0
        fi
    done
    sleep 0.5
done

xwininfo -root -tree >&2
exit 1
