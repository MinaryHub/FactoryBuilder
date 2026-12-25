// 버전 기록 화면: 저장할 때마다 자동으로 남은 버전을 보고, 비교하고, 이름을 붙이고, 되돌린다.
(() => {
  const NAME_KEY = 'fb.studio.author';
  const KIND = { Baseline: '처음 상태', External: '프로그램 밖에서 바뀜', Imported: '예전 스냅샷' };
  const ROLE = { Admin: '관리자', Engineer: '엔지니어', Operator: '운전자', System: '프로그램' };
  const TYPE = { Added: '추가', Removed: '삭제', Modified: '변경' };

  let deps = null;
  let root = null;
  let data = { versions: [], current: null, keepUnnamed: 0 };
  let selected = null;      // 버전 번호 또는 'draft'(저장 안 한 변경)
  let against = 'previous'; // previous: 이 버전에서 바뀐 것 | now: 지금과 비교
  let namedOnly = false;
  let diffTicket = 0;

  const esc = s => deps.escapeHtml(s);
  const author = () => { try { return localStorage.getItem(NAME_KEY) || ''; } catch { return ''; } };

  function when(iso) {
    const t = new Date(iso), now = new Date(), mins = Math.floor((now - t) / 60000);
    const clock = t.toLocaleTimeString('ko-KR', { hour: '2-digit', minute: '2-digit', hour12: false });
    if (mins < 1) return '방금';
    if (mins < 60) return `${mins}분 전`;
    if (t.toDateString() === now.toDateString()) return `오늘 ${clock}`;
    if (t.toDateString() === new Date(now - 864e5).toDateString()) return `어제 ${clock}`;
    return `${t.getFullYear() === now.getFullYear() ? '' : `${t.getFullYear()}년 `}${t.getMonth() + 1}월 ${t.getDate()}일 ${clock}`;
  }

  function who(v) {
    const [role, ip = ''] = (v.actor || 'System').split('@');
    const place = !ip ? '' : /^(::1|127\.|::ffff:127\.|local$)/.test(ip) ? '이 PC' : ip.replace('::ffff:', '');
    const label = [ROLE[role] || role, place].filter(Boolean).join(' · ');
    return v.author ? `${v.author} (${label})` : v.actor === 'System' ? '' : label;
  }

  const kindText = v => v.kind === 'Restore' ? `v${v.restoredFrom} 내용으로 되돌림` : KIND[v.kind] || '';
  const areaChips = v => Object.entries(v.changedAreas || {}).map(([a, n]) => `<span class="ver-area">${esc(a)} ${n}</span>`).join('');

  async function load() {
    const resp = await fetch('/api/versions');
    if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
    data = await resp.json();
  }

  // number: 버전 번호 | 'draft' | null(가장 최근). 생략하면 고른 것을 그대로 두고 새로 고친다.
  async function show(number) {
    if (number !== undefined) { selected = number; against = 'previous'; }
    try { await load(); } catch (e) {
      root.innerHTML = `<div class="hist-empty">버전 기록을 불러오지 못했습니다 (${esc(e.message)}). 서버 연결을 확인하세요.</div>`;
      return;
    }
    render();
  }

  function render() {
    const dirty = deps.isDirty();
    if (selected === 'draft' && !dirty) selected = null;
    if (selected === null || (selected !== 'draft' && !data.versions.some(v => v.number === selected))) selected = dirty ? 'draft' : data.versions[0]?.number ?? null;
    const list = data.versions.filter(v => !namedOnly || v.name || v.number === selected);
    root.innerHTML = `
      <section class="ver-list" aria-label="버전 목록">
        <div class="ver-tools">
          <div class="hist-seg"><button data-ver-filter="all" class="${namedOnly ? '' : 'active'}">전체 ${data.versions.length}</button><button data-ver-filter="named" class="${namedOnly ? 'active' : ''}">이름 붙인 것 ${data.versions.filter(v => v.name).length}</button></div>
          <label class="ver-me" title="저장할 때 버전에 함께 남는 이름입니다">내 이름 <input class="inline-input" data-ver-author maxlength="40" placeholder="(선택)" value="${esc(author())}" /></label>
        </div>
        <div class="ver-items">
          ${dirty ? item('draft', '저장 안 한 변경', '', '지금 편집 중', '') : ''}
          ${list.map(v => item(v.number, v.name || v.note || kindText(v) || '저장', v.number === data.current ? '<span class="ver-now">지금</span>' : '', [when(v.createdAtUtc), who(v)].filter(Boolean).join(' · '), areaChips(v), v)).join('')}
          ${list.length ? '' : '<div class="hist-empty">이름을 붙인 버전이 없습니다.<br>버전을 고르고 이름을 적으면 여기 모입니다.</div>'}
        </div>
        <p class="ver-foot">저장할 때마다 자동으로 남습니다. 이름 없는 버전은 최근 ${data.keepUnnamed}개까지, 이름을 붙인 버전은 계속 남습니다.</p>
      </section>
      <section class="ver-detail" aria-label="고른 버전">${detail()}</section>`;
    root.querySelector('.ver-item.selected')?.scrollIntoView({ block: 'nearest' });
    if (selected !== null) loadDiff();
  }

  function item(id, title, tag, sub, areas, v = null) {
    return `<button class="ver-item ${id === selected ? 'selected' : ''} ${v?.name ? 'named' : ''} ${id === 'draft' ? 'draft' : ''}" data-ver-pick="${id}">
      <span class="ver-no">${v ? `v${v.number}` : '✎'}</span>
      <span class="ver-main"><span class="ver-title">${v?.name ? '★ ' : ''}${esc(title)} ${tag}</span><span class="ver-sub">${esc(sub)}</span>${areas ? `<span class="ver-areas">${areas}</span>` : ''}</span>
    </button>`;
  }

  function detail() {
    if (selected === null) return '<div class="hist-empty">아직 저장한 버전이 없습니다. [저장]을 누르면 첫 버전이 남습니다.</div>';
    if (selected === 'draft') {
      return `<header class="ver-head"><div><h2>저장 안 한 변경</h2><p>마지막으로 저장한 버전(v${data.versions[0]?.number ?? '-'})에서 고친 내용입니다. 저장해야 설비에 반영됩니다.</p></div>
        <div class="ver-actions"><button class="btn btn-danger-outline" data-ver-act="discard">변경 버리기</button><button class="btn" data-ver-act="save-note">메모 남기고 저장</button><button class="btn btn-primary" data-ver-act="save">저장</button></div></header>
        <div class="ver-diff" id="verDiff"><div class="hist-empty">비교하는 중…</div></div>`;
    }
    const v = data.versions.find(x => x.number === selected);
    const isNow = v.number === data.current;
    return `<header class="ver-head"><div><h2>v${v.number}${isNow ? ' <span class="ver-now">지금 쓰는 버전</span>' : ''}</h2>
        <p>${esc([new Date(v.createdAtUtc).toLocaleString('ko-KR'), who(v), kindText(v)].filter(Boolean).join(' · '))}</p></div>
        <div class="ver-actions">
          <a class="btn" href="/api/versions/${v.number}" download>파일로 받기</a>
          <button class="btn" data-ver-act="copy">새 프로젝트로 복사</button>
          ${isNow ? '' : '<button class="btn btn-primary" data-ver-act="restore">이 버전으로 되돌리기</button>'}
        </div></header>
      <div class="ver-describe">
        <label>이름 <input class="inline-input" data-ver-name maxlength="60" placeholder="예: 출하 버전, 튜닝 전" value="${esc(v.name)}" /></label>
        <label>메모 <input class="inline-input" data-ver-note maxlength="500" placeholder="무엇을 왜 바꿨는지" value="${esc(v.note)}" /></label>
      </div>
      <div class="hist-seg"><button data-ver-against="previous" class="${against === 'previous' ? 'active' : ''}">이 버전에서 바뀐 것</button><button data-ver-against="now" class="${against === 'now' ? 'active' : ''}">지금 내용과 비교</button></div>
      <div class="ver-diff" id="verDiff"><div class="hist-empty">비교하는 중…</div></div>`;
  }

  async function loadDiff() {
    const ticket = ++diffTicket;
    let body, empty;
    const at = data.versions.findIndex(v => v.number === selected);
    if (selected === 'draft') {
      body = { from: data.versions[0]?.number, candidateProject: deps.getProject() };
      empty = '바뀐 항목이 없습니다.';
    } else if (against === 'now') {
      body = { from: selected, candidateProject: deps.getProject() };
      empty = '지금 내용과 같습니다.';
    } else {
      const previous = data.versions[at + 1];
      if (!previous) { fill('<div class="hist-empty">가장 오래된 버전이라 앞 버전과 비교할 수 없습니다.</div>'); return; }
      body = { from: previous.number, to: selected };
      empty = '앞 버전과 내용이 같습니다.';
    }
    const res = await deps.post('/api/versions/compare', body);
    if (ticket !== diffTicket) return;
    if (!res.semanticChanges) { fill(`<div class="hist-empty">비교하지 못했습니다. ${esc(res.message || '')}</div>`); return; }
    const head = selected === 'draft' || against === 'previous' ? '' : `<p class="ver-diff-note">왼쪽은 v${selected}, 오른쪽은 지금 화면의 내용${deps.isDirty() ? '(저장 안 한 변경 포함)' : ''}입니다.</p>`;
    fill(res.semanticChanges.length ? head + changesHtml(res.semanticChanges) + rawHtml(res.unifiedDiffText) : `<div class="hist-empty">${empty}</div>`);
    function fill(html) { const box = document.getElementById('verDiff'); if (box) box.innerHTML = html; }
  }

  // 영역 → 대상 → 항목 순으로 묶는다
  function changesHtml(changes) {
    const areas = new Map();
    for (const c of changes) {
      if (!areas.has(c.area)) areas.set(c.area, new Map());
      const items = areas.get(c.area);
      if (!items.has(c.item)) items.set(c.item, []);
      items.get(c.item).push(c);
    }
    return [...areas].map(([area, items]) => `<section class="ver-group"><h3>${esc(area)} <small>${[...items.values()].flat().length}</small></h3>
      ${[...items].map(([name, list]) => `<div class="ver-target"><div class="ver-target-name">${esc(name || area)}</div>
        ${list.map(c => c.field === '추가' || c.field === '삭제'
          ? `<div class="ver-change"><span class="ver-type ${c.changeType}">${TYPE[c.changeType]}</span><span class="ver-value">${esc(deps.readable(c, c.changeType === 'Added' ? c.afterValue : c.beforeValue))}</span></div>`
          : `<div class="ver-change"><span class="ver-field">${esc(c.field)}</span>${c.beforeValue ? `<span class="ver-value old">${esc(deps.readable(c, c.beforeValue))}</span><span class="ver-arrow" aria-label="에서">→</span>` : ''}<span class="ver-value new">${esc(deps.readable(c, c.afterValue))}</span></div>`).join('')}
      </div>`).join('')}</section>`).join('');
  }

  const rawHtml = text => text ? `<details class="ver-raw" data-level="expert"><summary>파일 내용 그대로 비교 (JSON)</summary><pre class="code-viewer">${esc(text)}</pre></details>` : '';

  async function describe(patch) {
    const res = await deps.post(`/api/versions/${selected}/describe`, patch);
    if (!res.accepted) { deps.toast(res.message || '바꾸지 못했습니다.', false); return; }
    data.versions = data.versions.map(v => v.number === res.version.number ? res.version : v);
    deps.toast(`v${res.version.number}의 ${patch.name !== undefined ? '이름' : '메모'}을(를) 저장했습니다.`.replace('이름을(를)', '이름을').replace('메모을(를)', '메모를'), true);
    render();
  }

  async function act(kind) {
    if (kind === 'save') { await deps.save(); return show(); }
    if (kind === 'save-note') { await saveWithNote(); return show(); }
    if (kind === 'discard') {
      if (!await FBDialog.confirm({ title: '저장 안 한 변경을 버릴까요?', message: `마지막으로 저장한 v${data.versions[0]?.number} 내용으로 돌아갑니다. 버린 변경은 버전 기록에 남지 않습니다.`, ok: '변경 버리기', danger: true })) return;
      await deps.reload();
      return show();
    }
    const v = data.versions.find(x => x.number === selected);
    if (kind === 'restore') {
      const lost = deps.isDirty() ? '\n\n저장 안 한 변경은 사라집니다. 남기려면 [취소]하고 먼저 저장하세요.' : '';
      if (!await FBDialog.confirm({ title: `v${v.number} 내용으로 되돌릴까요?`, message: `설비 프로젝트 전체가 v${v.number}${v.name ? ` ‘${v.name}’` : ''} 내용으로 바뀌고 바로 설비에 반영됩니다.\n지금 버전(v${data.current ?? '-'})도 기록에 남아 있어 다시 돌아올 수 있습니다.${lost}`, ok: '되돌리기', danger: !!lost })) return;
      const res = await deps.post(`/api/versions/${v.number}/restore`, {}, { 'X-FB-Author': encodeURIComponent(author()) });
      deps.toast(res.message || '되돌리지 못했습니다.', !!res.accepted);
      if (!res.accepted) return;
      await deps.reload();
      return show(res.version?.number);
    }
    if (kind === 'copy') {
      const project = await (await fetch(`/api/versions/${v.number}`)).json();
      const slug = await FBDialog.prompt({ title: `v${v.number} 내용으로 새 프로젝트 만들기`, message: '지금 프로젝트는 그대로 두고, 이 버전의 내용으로 새 프로젝트를 만들어 엽니다.', ok: '만들기', field: { label: '새 프로젝트 폴더 이름 (영문·숫자·-)', value: `${(data.projectKey || '').split(':').pop()}-v${v.number}` } });
      if (!slug?.trim() || !await deps.leaveUnsaved()) return;
      const res = await deps.post('/api/projects/save-as', { slug: slug.trim(), equipmentId: `${project.equipment.id}_v${v.number}`, name: `${project.equipment.name} (v${v.number})`, domain: project.equipment.domain, project, note: `${data.projectKey.split(':').pop()} v${v.number}에서 복사` });
      deps.toast(res.message || '만들지 못했습니다.', !!res.accepted);
      if (res.accepted) { await deps.reload(); return show(); }
    }
  }

  async function saveWithNote() {
    const note = await FBDialog.prompt({ title: '메모 남기고 저장', ok: '저장', field: { label: '무엇을 왜 바꿨나요?', placeholder: '예: 픽업 위치 0.5mm 보정, 흡착 대기 120→150ms', multiline: true } });
    return note === null ? false : deps.save({ note });
  }

  function mount(el, dependencies) {
    root = el;
    deps = dependencies;
    root.addEventListener('click', e => {
      const t = e.target.closest('[data-ver-pick],[data-ver-filter],[data-ver-against],[data-ver-act]');
      if (!t) return;
      const d = t.dataset;
      if (d.verPick) { selected = d.verPick === 'draft' ? 'draft' : +d.verPick; against = 'previous'; render(); }
      else if (d.verFilter) { namedOnly = d.verFilter === 'named'; render(); }
      else if (d.verAgainst) { against = d.verAgainst; render(); }
      else if (d.verAct) act(d.verAct);
    });
    root.addEventListener('change', e => {
      const d = e.target.dataset;
      if (d.verAuthor !== undefined) { try { localStorage.setItem(NAME_KEY, e.target.value.trim()); } catch { /* 저장소 불가 */ } }
      else if (d.verName !== undefined) describe({ name: e.target.value.trim() });
      else if (d.verNote !== undefined) describe({ note: e.target.value.trim() });
    });
    return { show, saveWithNote, author, when, title: v => v.name || v.note || kindText(v) || '저장', who };
  }

  window.FBVersions = { mount };
})();
