#!/usr/bin/env bash
# 대상 장비에서 제어 스캔 주기·지터를 실측한다 (FactoryBuilder.Core/Diagnostics/ScanTimingProbe).
#
# usage: run-scenario.sh <installDir> <nTelemetryClients> <seconds> <label> [port]
#   installDir : bin/FactoryBuilder.Host 가 있는 설치 폴더 (예: /opt/factorybuilder)
#   예) Studio 화면 0대 / 3대를 띄운 상황을 30분씩 비교:
#     ./run-scenario.sh /opt/factorybuilder 0 1800 idle    >> result.jsonl
#     ./run-scenario.sh /opt/factorybuilder 3 1800 studio3 >> result.jsonl
#   결과의 jitterP99Ms / jitterP999Ms / jitterMaxMs / overrunCount 를 설비 요구 주기와 비교한다.
#   주의: 운전 중인 systemd 서비스와 포트가 겹치지 않게 별도 포트(기본 5181)를 쓴다.
set -euo pipefail
INSTALL_DIR="$1"; N_CLIENTS="$2"; SECONDS_RUN="$3"; LABEL="$4"; PORT="${5:-5181}"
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
# 예전 인스턴스가 남아 있으면 그 서버를 측정하게 되므로 포트가 비었는지 반드시 확인한다
if lsof -ti "tcp:${PORT}" -sTCP:LISTEN >/dev/null 2>&1; then
  echo "{\"label\":\"${LABEL}\",\"error\":\"port ${PORT} is still in use\"}"
  exit 1
fi

(cd "$INSTALL_DIR" && FB_HOST=127.0.0.1 FB_PORT="$PORT" \
   FB_BANGDB_HTTP_PORT=$((PORT + 12900)) FB_BANGDB_WIRE_PORT=$((PORT + 2252)) \
   nohup ./bin/FactoryBuilder.Host >"$LOG" 2>&1 &)

for _ in $(seq 1 120); do curl -s -o /dev/null "http://127.0.0.1:${PORT}/api/status" && break; sleep 0.5; done
node "$HERE/load.mjs" "http://127.0.0.1:${PORT}" "$N_CLIENTS" "$SECONDS_RUN" "$LABEL"
