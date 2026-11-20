// 제어 스캔 지터 측정용 부하 생성기 (Node 22+, 외부 패키지 없음)
// - Studio 텔레메트리 WS 클라이언트 N개 (화면을 띄운 PC 수를 흉내 냄)
// - 시퀀스 연속 운전 (Stopped/Complete → Reset, Idle → Start, Aborted → Clear)
// - 워밍업 후 /api/diagnostics/scan-timing 을 초기화하고 지정 시간 뒤 결과를 JSON 한 줄로 출력
// usage: node load.mjs <baseUrl> <nTelemetryClients> <seconds> <label>
const [, , base, nClients = '1', seconds = '1800', label = 'run'] = process.argv;
if (!base) { console.error('usage: node load.mjs <baseUrl> <nTelemetryClients> <seconds> <label>'); process.exit(2); }

const post = (p, b) => fetch(base + p, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(b ?? {}) })
  .then(r => r.json()).catch(() => ({}));
const socks = [];
let bytes = 0, frames = 0;
const wsBase = base.replace(/^http/, 'ws');
for (let i = 0; i < +nClients; i++) {
  const w = new WebSocket(`${wsBase}/ws/telemetry`);
  w.onmessage = e => { frames++; bytes += e.data.length || 0; };
  socks.push(w);
}

const keepRunning = setInterval(async () => {
  const st = await fetch(base + '/api/status').then(r => r.json()).catch(() => ({}));
  if (st.packMlState === 'Stopped' || st.packMlState === 'Complete') await post('/api/command/packml', { command: 'Reset' });
  else if (st.packMlState === 'Idle') await post('/api/command/packml', { command: 'Start' });
  else if (st.packMlState === 'Aborted') await post('/api/command/packml', { command: 'Clear' });
}, 700);

const warmupMs = 8000;
await new Promise(r => setTimeout(r, warmupMs));
await post('/api/diagnostics/scan-timing/reset');
await new Promise(r => setTimeout(r, +seconds * 1000));
const rep = await fetch(base + '/api/diagnostics/scan-timing').then(r => r.json());
clearInterval(keepRunning);
socks.forEach(s => s.close());
const elapsed = +seconds + warmupMs / 1000;
console.log(JSON.stringify({ label, telemetryClients: +nClients, wsFramesPerSec: +(frames / elapsed).toFixed(1), wsKBps: +(bytes / 1024 / elapsed).toFixed(1), ...rep }));
process.exit(0);
