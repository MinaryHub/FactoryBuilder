// 알람 이력·통계와 생산 실적 화면. Studio와 운전 화면(HMI)이 함께 쓴다.
(() => {
  const esc = s => String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  const SEVERITY = { Warning: '경고', Heavy: '중알람', CriticalAbort: '비상' };
  const END_REASON = { Complete: '목표 달성', Stopped: '정지', Aborted: '비상정지', Shutdown: '프로그램 종료' };
  const VIEWS = { alarms: '알람 이력', stats: '자주 나는 알람', production: '생산 실적' };
  const LIMIT = 500;

  const pad = n => String(n).padStart(2, '0');
  const local = d => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
  const when = iso => { if (!iso) return ''; const d = new Date(iso); return `${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`; };
  const num = v => Number(v || 0).toLocaleString('ko-KR');
  function duration(ms) {
    if (ms === null || ms === undefined) return '';
    if (ms < 60000) return `${(ms / 1000).toFixed(1)}초`;
    const m = Math.floor(ms / 60000);
    return m < 60 ? `${m}분 ${Math.floor(ms / 1000) % 60}초` : `${Math.floor(m / 60)}시간 ${m % 60}분`;
  }
  const yieldPct = (ok, ng) => (ok + ng > 0 ? `${(ok / (ok + ng) * 100).toFixed(1)}%` : '—');

  function dayStart(daysAgo = 0) { const d = new Date(); d.setHours(0, 0, 0, 0); d.setDate(d.getDate() - daysAgo); return d; }
  const RANGES = {
    today: ['오늘', () => [dayStart(), null]],
    yesterday: ['어제', () => [dayStart(1), dayStart()]],
    week: ['7일', () => [dayStart(6), null]],
    month: ['30일', () => [dayStart(29), null]]
  };

  function mount(root) {
    const st = { view: 'alarms', range: 'today', from: '', to: '', severity: '', text: '', data: null, error: null, loading: false };
    let seq = 0;
    let textTimer = null;

    const bounds = () => (st.range === 'custom'
      ? [st.from ? new Date(st.from) : null, st.to ? new Date(st.to) : null]
      : RANGES[st.range][1]());
    function query(extra = {}) {
      const [from, to] = bounds();
      const q = new URLSearchParams();
      if (from) q.set('from', from.toISOString());
      if (to) q.set('to', to.toISOString());
      Object.entries(extra).forEach(([k, v]) => { if (v) q.set(k, v); });
      return q.toString();
    }

    async function load() {
      const mine = ++seq;
      st.loading = true;
      const url = st.view === 'alarms' ? `/api/alarms/history?${query({ severity: st.severity, text: st.text, limit: LIMIT })}`
        : st.view === 'stats' ? `/api/alarms/statistics?${query()}` : `/api/production/runs?${query({ limit: LIMIT })}`;
      try {
        const res = await fetch(url);
        const data = await res.json();
        if (mine !== seq) return;
        if (!res.ok) throw new Error(data.message || `응답 코드 ${res.status}`);
        st.data = data; st.error = null;
      } catch (e) {
        if (mine !== seq) return;
        st.data = null; st.error = `이력을 불러오지 못했습니다: ${e.message}`;
      }
      st.loading = false;
      renderBody();
    }

    function renderFrame() {
      root.innerHTML = `
        <div class="hist-bar">
          <div class="hist-seg" role="tablist">${Object.entries(VIEWS).map(([k, l]) => `<button role="tab" aria-selected="${k === st.view}" class="${k === st.view ? 'active' : ''}" data-h-view="${k}">${l}</button>`).join('')}</div>
          <div class="hist-seg">${Object.entries(RANGES).map(([k, [l]]) => `<button class="${k === st.range ? 'active' : ''}" data-h-range="${k}">${l}</button>`).join('')}<button class="${st.range === 'custom' ? 'active' : ''}" data-h-range="custom">직접 지정</button></div>
          ${st.range === 'custom' ? `<label>부터 <input class="inline-input" type="datetime-local" data-h="from" value="${st.from}"></label><label>까지 <input class="inline-input" type="datetime-local" data-h="to" value="${st.to}"></label>` : ''}
          ${st.view === 'alarms' ? `<select class="inline-input" data-h="severity" aria-label="등급"><option value="">모든 등급</option>${Object.entries(SEVERITY).map(([k, l]) => `<option value="${k}" ${k === st.severity ? 'selected' : ''}>${l}</option>`).join('')}</select>
            <input class="inline-input" data-h="text" placeholder="번호·이름·내용 찾기" value="${esc(st.text)}">` : ''}
          <span class="hist-gap"></span>
          <button class="btn btn-sm" data-h-reload>새로고침</button>
          <a class="btn btn-sm" data-h-csv download>CSV로 받기</a>
        </div>
        <div class="hist-body"></div>`;
      renderBody();
    }

    function renderBody() {
      const box = root.querySelector('.hist-body');
      if (!box) return;
      root.querySelector('[data-h-csv]').href = `/api/${st.view === 'production' ? 'production/runs' : 'alarms/history'}/export.csv?${query()}`;
      if (st.error) { box.innerHTML = `<div class="validation-box invalid">${esc(st.error)}</div>`; return; }
      if (!st.data) { box.innerHTML = `<div class="hist-empty">${st.loading ? '불러오는 중…' : ''}</div>`; return; }
      const warn = st.data.writeError ? `<div class="validation-box invalid">이력을 파일에 저장하지 못하고 있습니다: ${esc(st.data.writeError)}. 디스크 공간과 폴더 권한을 확인하세요. 프로그램을 끄면 저장되지 않은 이력은 사라집니다.</div>` : '';
      box.innerHTML = warn + (st.view === 'alarms' ? alarmsHtml(st.data.entries || []) : st.view === 'stats' ? statsHtml(st.data) : productionHtml(st.data));
    }

    function alarmsHtml(rows) {
      if (!rows.length) return '<div class="hist-empty">이 기간에는 알람이 없습니다.</div>';
      const cleared = e => {
        if (!e.clearedAtUtc) return e.clearedBy === 'Restart' ? '켜진 채 프로그램 재시작' : '<strong class="badge-err">켜져 있음</strong>';
        return `${when(e.clearedAtUtc)}${e.clearedBy === 'SkipStep' ? ' · 스텝 건너뜀' : ''}`;
      };
      return `<div class="hist-note">${num(rows.length)}건${rows.length >= LIMIT ? ` — 최근 ${LIMIT}건만 보입니다. 기간을 줄이거나 CSV로 받으세요.` : ''}</div>
        <div class="hist-table"><table class="data-table"><thead><tr><th>발생</th><th>등급</th><th>번호</th><th>이름 · 내용</th><th>해제</th><th>지속</th><th>레시피</th></tr></thead><tbody>
        ${rows.map(e => `<tr><td class="mono">${when(e.occurredAtUtc)}</td><td><span class="alarm-sev sev-${esc(e.severity)}">${SEVERITY[e.severity] || esc(e.severity)}</span></td><td class="mono">${esc(e.code)}</td>
          <td><strong>${esc(e.name)}</strong><small>${esc(e.message)}${e.sourceContext ? ` (${esc(e.sourceContext)})` : ''}</small></td><td class="mono">${cleared(e)}</td><td class="mono">${duration(e.durationMs)}</td><td class="mono">${esc(e.recipeId)}</td></tr>`).join('')}
        </tbody></table></div>`;
    }

    function statsHtml(d) {
      const rows = d.byCode || [];
      if (!rows.length) return '<div class="hist-empty">이 기간에는 알람이 없습니다.</div>';
      const max = Math.max(...rows.map(r => r.count));
      return `<div class="hist-tiles">
          <div class="hist-tile"><span>알람 발생</span><strong>${num(d.totalCount)}회</strong></div>
          <div class="hist-tile"><span>지금 켜져 있음</span><strong>${num(d.activeCount)}건</strong></div>
          <div class="hist-tile"><span>켜져 있던 시간 합계</span><strong>${duration(d.totalDurationMs)}</strong></div></div>
        <div class="hist-table"><table class="data-table"><thead><tr><th>번호</th><th>이름</th><th>등급</th><th class="hist-barcol">발생 횟수</th><th>합계 시간</th><th>평균 시간</th><th>마지막 발생</th></tr></thead><tbody>
        ${rows.map(r => `<tr><td class="mono">${esc(r.code)}</td><td>${esc(r.name)}</td><td><span class="alarm-sev sev-${esc(r.severity)}">${SEVERITY[r.severity] || esc(r.severity)}</span></td>
          <td class="hist-barcol"><div class="hist-hbar"><i style="width:${(r.count / max * 80).toFixed(1)}%"></i><span class="mono">${num(r.count)}</span></div></td>
          <td class="mono">${duration(r.totalDurationMs)}</td><td class="mono">${duration(r.avgDurationMs)}</td><td class="mono">${when(r.lastOccurredAtUtc)}</td></tr>`).join('')}
        </tbody></table></div>`;
    }

    // 시간별 실적: 하루 이내면 시간 단위, 더 길면 날짜 단위로 묶는다
    function buckets(hours) {
      const [from, to] = bounds();
      const start = from || (hours.length ? new Date(Math.min(...hours.map(h => +new Date(h.hourUtc)))) : dayStart());
      const end = to || new Date();
      const daily = end - start > 36 * 3600e3;
      const list = [];
      const cur = new Date(start);
      cur.setMinutes(0, 0, 0);
      if (daily) cur.setHours(0);
      while (cur < end && list.length < 62) {
        list.push({ at: new Date(cur), ok: 0, ng: 0, executeMs: 0 });
        if (daily) cur.setDate(cur.getDate() + 1); else cur.setHours(cur.getHours() + 1);
      }
      hours.forEach(h => {
        const t = +new Date(h.hourUtc);
        for (let i = list.length - 1; i >= 0; i--) if (t >= +list[i].at) { list[i].ok += h.goodCount; list[i].ng += h.ngCount; list[i].executeMs += h.executeMs; break; }
      });
      return { list, daily };
    }

    function chartHtml(hours) {
      const { list, daily } = buckets(hours);
      if (!list.length) return '';
      const label = b => (daily ? `${b.at.getMonth() + 1}/${b.at.getDate()}` : `${b.at.getHours()}시`);
      const peak = Math.max(...list.map(b => b.ok + b.ng), 1);
      const raw = peak / 4;
      const mag = 10 ** Math.floor(Math.log10(raw));
      const step = Math.max(1, [1, 2, 5, 10].map(m => m * mag).find(s => s >= raw));
      const top = Math.ceil(peak / step) * step;
      const H = 150;
      const every = Math.ceil(list.length / 16);
      const ticks = [];
      for (let v = 0; v <= top; v += step) ticks.push(v);
      return `<figure class="hist-chart"><figcaption>${daily ? '날짜별' : '시간별'} 생산 수량 <span class="hist-legend"><i class="ok"></i>양품 <i class="ng"></i>불량</span></figcaption>
        <div class="hist-plot" style="height:${H}px">
          ${ticks.map(v => `<div class="hist-grid" style="bottom:${v / top * 100}%"><span>${num(v)}</span></div>`).join('')}
          <div class="hist-cols">${list.map((b, i) => `<div class="hist-col" tabindex="0" data-h-tip="${esc(`${label(b)}|양품 ${num(b.ok)}|불량 ${num(b.ng)}|양품률 ${yieldPct(b.ok, b.ng)}|운전 ${duration(b.executeMs)}`)}" aria-label="${esc(`${label(b)} 양품 ${b.ok} 불량 ${b.ng}`)}">
            ${b.ng ? `<i class="ng" style="height:${b.ng / top * H}px"></i>` : ''}${b.ok ? `<i class="ok ${b.ng ? '' : 'cap'}" style="height:${b.ok / top * H}px"></i>` : ''}
            ${i % every === 0 ? `<span>${label(b)}</span>` : ''}</div>`).join('')}</div>
        </div><div class="hist-tip hidden" role="status"></div></figure>`;
    }

    function productionHtml(d) {
      const runs = d.runs || [];
      const hours = d.hours || [];
      const ok = hours.reduce((a, h) => a + h.goodCount, 0);
      const ng = hours.reduce((a, h) => a + h.ngCount, 0);
      const exec = hours.reduce((a, h) => a + h.executeMs, 0);
      const row = (r, live) => `<tr><td class="mono">${when(r.startedAtUtc)}</td><td class="mono">${live ? '<strong class="badge-ok">생산 중</strong>' : when(r.endedAtUtc)}</td><td class="mono">${esc(r.recipeId)}</td>
        <td class="mono">${r.targetQuantity ? num(r.targetQuantity) : '없음'}</td><td class="mono">${num(r.goodCount)}</td><td class="mono">${num(r.ngCount)}</td><td class="mono">${yieldPct(r.goodCount, r.ngCount)}</td>
        <td class="mono">${r.avgTactMs ? `${(r.avgTactMs / 1000).toFixed(2)}초` : '—'}</td><td class="mono">${duration(r.executeMs)}</td><td class="mono">${duration(r.heldMs)}</td><td>${live ? '' : END_REASON[r.endReason] || esc(r.endReason)}</td></tr>`;
      if (!runs.length && !d.current && !hours.length) return '<div class="hist-empty">이 기간에는 생산 실적이 없습니다.</div>';
      return `<div class="hist-tiles">
          <div class="hist-tile"><span>양품</span><strong>${num(ok)}개</strong></div><div class="hist-tile"><span>불량</span><strong>${num(ng)}개</strong></div>
          <div class="hist-tile"><span>양품률</span><strong>${yieldPct(ok, ng)}</strong></div><div class="hist-tile"><span>자동 운전 시간</span><strong>${duration(exec)}</strong></div></div>
        ${chartHtml(hours)}
        <div class="hist-table"><table class="data-table"><thead><tr><th>시작</th><th>끝</th><th>레시피</th><th>목표</th><th>양품</th><th>불량</th><th>양품률</th><th>평균 택트</th><th>운전</th><th>일시정지</th><th>끝난 이유</th></tr></thead>
        <tbody>${d.current ? row(d.current, true) : ''}${runs.map(r => row(r)).join('')}</tbody></table></div>`;
    }

    root.addEventListener('click', e => {
      const b = e.target.closest('button');
      if (!b) return;
      if (b.dataset.hView) { st.view = b.dataset.hView; st.data = null; }
      else if (b.dataset.hRange) {
        if (b.dataset.hRange === 'custom' && st.range !== 'custom') { const [f, t] = bounds(); st.from = local(f); st.to = local(t || new Date(Date.now() + 60000)); }
        st.range = b.dataset.hRange;
      } else if (!('hReload' in b.dataset)) return;
      load();
      renderFrame();
    });
    root.addEventListener('change', e => { const k = e.target.dataset.h; if (k && k !== 'text') { st[k] = e.target.value; load(); } });
    root.addEventListener('input', e => {
      if (e.target.dataset.h !== 'text') return;
      st.text = e.target.value.trim();
      clearTimeout(textTimer);
      textTimer = setTimeout(load, 300);
    });
    const tip = e => {
      const col = e.target.closest?.('[data-h-tip]');
      const box = root.querySelector('.hist-tip');
      if (!box) return;
      box.classList.toggle('hidden', !col);
      if (!col) return;
      const [head, ...lines] = col.dataset.hTip.split('|');
      box.innerHTML = `<strong>${esc(head)}</strong>${lines.map(l => `<div>${esc(l)}</div>`).join('')}`;
      const fig = box.parentElement.getBoundingClientRect();
      const r = col.getBoundingClientRect();
      box.style.left = `${Math.min(Math.max(0, r.left - fig.left + r.width / 2 - 60), fig.width - 130)}px`;
    };
    root.addEventListener('pointerover', tip);
    root.addEventListener('focusin', tip);
    root.addEventListener('pointerleave', tip);

    renderFrame();
    return { show: load };
  }

  window.FBHistory = { mount };
})();
