#!/usr/bin/env bash
# Minimal Single-Window Wayland Touch Panel Kiosk for Ubuntu Server (No GNOME Desktop)
set -euo pipefail
HMI_URL="${1:-http://127.0.0.1:5180/hmi.html}"
exec cage -s -- chromium-browser \
  --kiosk \
  --noerrdialogs \
  --disable-infobars \
  --disable-pinch \
  --overscroll-history-navigation=0 \
  --check-for-update-interval=31536000 \
  "${HMI_URL}"
