#!/usr/bin/env bash
# 3D 레이아웃 모듈 on/off 에 따른 제어 스캔 지터 비교 (docs/PHASE_B_SINGLE_HOST_DESIGN.md 9절)
#
# usage: run-scenario.sh <installDir> <on|off> <n3dClients> <seconds> <label> [port]
#   installDir : bin/FactoryBuilder.Host 가 있는 설치 폴더 (예: /opt/factorybuilder)
#   예) 30분씩 비교:
#     ./run-scenario.sh /opt/factorybuilder off 0 1800 off  >> result.jsonl
#     ./run-scenario.sh /opt/factorybuilder on  2 1800 on2  >> result.jsonl
#   수락 기준: on 의 jitterP99Ms 증가 ≤ 0.5ms, jitterMaxMs 증가 ≤ 2ms
#   주의: 운전 중인 systemd 서비스와 포트가 겹치지 않게 별도 포트(기본 5181)를 쓴다.
set -euo pipefail
INSTALL_DIR="$1"; MODE="$2"; N3D="$3"; SECONDS_RUN="$4"; LABEL="$5"; PORT="${6:-5181}"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LOG="${TMPDIR:-/tmp}/fb-jitter-${LABEL}.log"

stop() {
  local pids; pids="$(lsof -ti "tcp:${PORT}" -sTCP:LISTEN 2>/dev/null || true)"
  [[ -z "$pids" ]] && return 0
  kill $pids 2>/dev/null || true
  for _ in $(seq 1 20); do lsof -ti "tcp:${PORT}" -sTCP:LISTEN >/dev/null 2>&1 || return 0; sleep 0.5; done
  kill -9 $pids 2>/dev/null || true
}
trap stop EXIT
stop

(cd "$INSTALL_DIR" && FB_LAYOUT3D="$MODE" FB_HOST=127.0.0.1 FB_PORT="$PORT" \
   FB_BANGDB_HTTP_PORT=$((PORT + 12900)) FB_BANGDB_WIRE_PORT=$((PORT + 2252)) \
   nohup ./bin/FactoryBuilder.Host >"$LOG" 2>&1 &)

for _ in $(seq 1 120); do curl -s -o /dev/null "http://127.0.0.1:${PORT}/api/status" && break; sleep 0.5; done
ACTUAL="$(curl -s "http://127.0.0.1:${PORT}/api/layout3d/config" | python3 -c 'import json,sys; print(json.load(sys.stdin)["mode"])')"
if [[ "$ACTUAL" != "$MODE" ]]; then
  echo "{\"label\":\"${LABEL}\",\"error\":\"server reports mode ${ACTUAL}, expected ${MODE} (port ${PORT} busy?)\"}"
  exit 1
fi
node "$HERE/load.mjs" "http://127.0.0.1:${PORT}" "$N3D" "$SECONDS_RUN" "$LABEL"
