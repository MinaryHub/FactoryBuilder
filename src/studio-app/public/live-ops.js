// Studio와 운전 화면(HMI)이 함께 쓰는 것: 실시간 연결 감시, 명령 전송, 알람 목록.
(() => {
  const esc = s => String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

  /**
   * 텔레메트리 연결. 서버는 0.05초마다 보내므로 3초 동안 아무것도 오지 않으면 끊긴 것으로 보고 다시 잇는다.
   * (랜선이 빠지면 브라우저는 몇 분 동안 연결이 살아 있다고 여긴다 — 그동안 옛 값을 지금 값처럼 보여 주면 안 된다)
   */
  function connect({ onData, onStatus }) {
    let ws = null;
    let lastAt = 0;
    let online = null;
    let retry = null;
    const setOnline = v => { if (online !== v) { online = v; document.body.classList.toggle('fb-offline', !v); onStatus?.(v); } };
    function open() {
      clearTimeout(retry);
      const mine = new WebSocket(`${location.protocol === 'https:' ? 'wss:' : 'ws:'}//${location.host}/ws/telemetry`);
      ws = mine;
      lastAt = Date.now();
      mine.onmessage = ev => {
        if (ws !== mine) return;
        lastAt = Date.now();
        setOnline(true);
        onData(JSON.parse(ev.data));
      };
      mine.onclose = () => { if (ws === mine) lost(); };
    }
    function lost() {
      const old = ws;
      ws = null;
      setOnline(false);
      try { old?.close(); } catch { /* 이미 닫힘 */ }
      clearTimeout(retry);
      retry = setTimeout(open, 1500);
    }
    setInterval(() => { if (ws && Date.now() - lastAt > 3000) lost(); }, 1000);
    open();
    return { isOnline: () => online === true };
  }

  /** 명령을 보낸다. 서버에 닿지 않아도 예외 대신 { accepted: false, unreachable: true, message } 를 돌려준다. */
  async function post(url, body, headers = {}) {
    const isAbort = body?.command === 'Abort';
    const failed = why => ({
      accepted: false,
      unreachable: true,
      message: isAbort
        ? `🛑 비상정지 명령이 서버에 전달되지 않았습니다 (${why}). 지금 바로 설비의 비상정지(EMO) 버튼을 누르세요!`
        : `서버에 연결할 수 없습니다 (${why}). 명령이 실행되지 않았습니다.`
    });
    const abort = new AbortController();
    // 비상정지는 오래 기다리지 않고 바로 알린다
    const timer = isAbort ? setTimeout(() => abort.abort(), 2000) : null;
    try {
      const resp = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json', ...headers }, body: JSON.stringify(body ?? {}), signal: abort.signal });
      const text = await resp.text();
      try {
        const res = JSON.parse(text);
        if (res && typeof res.message === 'string') res.message = res.message.replace(/^PackML -> (\w+)$/, (_, st) => `설비 상태: ${window.PackMlGuard?.stateLabel(st) || st}`);
        return res;
      }
      catch { return failed(`응답 코드 ${resp.status}`); }
    } catch (e) {
      return failed(e.name === 'AbortError' ? '응답 없음' : '연결 끊김');
    } finally { clearTimeout(timer); }
  }

  const SEVERITY = { Warning: '경고', Heavy: '중알람', CriticalAbort: '비상' };

  /** 켜져 있는 알람을 모두 보여 준다. 알람 설정에서 '무시'를 허용한 알람으로 멈춘 유닛에는 [이 스텝 건너뛰기]가 붙는다. */
  function alarmList(t) {
    const rank = { CriticalAbort: 0, Heavy: 1, Warning: 2 };
    return [...(t.activeAlarms || [])].sort((a, b) => (rank[a.severity] ?? 3) - (rank[b.severity] ?? 3)).map(a => {
      const units = t.packMlState === 'Held' && (a.recoveryOptions || []).some(o => /^ignore$/i.test(o)) ? (t.units || []).filter(u => u.faultAlarmCode === a.code) : [];
      return `<li class="alarm-item sev-${esc(a.severity)}">
        <span class="alarm-sev">${SEVERITY[a.severity] || esc(a.severity)}</span>
        <span class="alarm-body"><strong>${esc(a.code)} · ${esc(a.name)}</strong> ${esc(a.message)}${a.causeHint ? `<small>점검: ${esc(a.causeHint)}</small>` : ''}</span>
        ${units.map(u => `<button class="btn btn-sm" data-ops-skip="${esc(u.unitId)}" data-ops-skip-name="${esc(u.unitName)} — ${esc(u.activeStateName || u.activeStateId)}">이 스텝 건너뛰기</button>`).join('')}
      </li>`;
    }).join('');
  }

  // 텔레메트리는 초당 20번 온다. 내용이 같으면 다시 그리지 않아야 버튼을 누를 수 있다.
  function setHtml(el, html) {
    if (el && el._fbHtml !== html) { el._fbHtml = html; el.innerHTML = html; }
  }

  /** 알람 목록·부저·사이클 정지 버튼을 한 번만 연결한다. */
  function bindOps({ send, toast }) {
    document.addEventListener('click', async e => {
      const el = e.target.closest('[data-ops-skip],[data-ops-buzzer],[data-ops-cycle-stop]');
      if (!el) return;
      let res;
      if (el.dataset.opsSkip) {
        if (!await FBDialog.confirm({ title: '이 스텝을 건너뛸까요?', message: `${el.dataset.opsSkipName}\n\n이 스텝을 끝내지 않고 다음 스텝으로 넘깁니다. 제품과 기구 상태를 눈으로 확인하세요.\n넘긴 뒤 [운전 재개]를 눌러야 움직입니다.`, ok: '건너뛰기', danger: true })) return;
        res = await send('/api/command/skip-step', { unitId: el.dataset.opsSkip });
      } else if ('opsBuzzer' in el.dataset) res = await send('/api/command/buzzer-off', {});
      else res = await send('/api/command/cycle-stop', { enabled: el.getAttribute('aria-pressed') !== 'true' });
      toast(res.message, res.accepted);
    });
  }

  /** 부저·사이클 정지 버튼의 상태를 맞춘다. */
  function syncOps(t) {
    document.querySelectorAll('[data-ops-buzzer]').forEach(b => b.classList.toggle('hidden', !t.signalTower?.buzzer));
    document.querySelectorAll('[data-ops-cycle-stop]').forEach(b => {
      const on = !!t.cycleStopRequested;
      b.setAttribute('aria-pressed', String(on));
      b.classList.toggle('btn-active-mode', on);
      b.disabled = t.packMlState !== 'Execute' && !on;
    });
  }

  window.FBOps = { connect, post, alarmList, setHtml, bindOps, syncOps, SEVERITY };
})();
