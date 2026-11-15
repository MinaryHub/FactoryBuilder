// 제어 스캔 지터 측정용 부하 생성기 (Node 22+, 외부 패키지 없음)
// - 3D 레이아웃 실시간 WS 클라이언트 N개 + Studio 텔레메트리 WS 1개
// - 시퀀스 연속 운전 (Stopped/Complete → Reset, Idle → Start, Aborted → Clear)
// - 워밍업 후 /api/diagnostics/scan-timing 을 초기화하고 지정 시간 뒤 결과를 JSON 한 줄로 출력
// usage: node load.mjs <baseUrl> <n3dClients> <seconds> <label>
const [, , base, n3d = '2', seconds = '1800', label = 'run'] = process.argv;
if (!base) { console.error('usage: node load.mjs <baseUrl> <n3dClients> <seconds> <label>'); process.exit(2); }

const post = (p, b) => fetch(base + p, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(b ?? {}) })
  .then(r => r.json()).catch(() => ({}));
const socks = [];
let bytes = 0, frames = 0;
const open = url => { const w = new WebSocket(url); w.onmessage = e => { frames++; bytes += e.data.length || 0; }; socks.push(w); };
const wsBase = base.replace(/^http/, 'ws');
for (let i = 0; i < +n3d; i++) open(`${wsBase}/layout3d/ws/live`);
open(`${wsBase}/ws/telemetry`);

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
console.log(JSON.stringify({ label, ws3d: +n3d, wsFramesPerSec: +(frames / elapsed).toFixed(1), wsKBps: +(bytes / 1024 / elapsed).toFixed(1), ...rep }));
process.exit(0);
