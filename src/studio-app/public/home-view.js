// 홈: 지금 어디까지 했는지, 다음에 무엇을 할지, 고칠 것과 최근 버전을 한 화면에 보여 준다.
// 단계의 완료 표시는 사용자가 찍는 것이 아니라 실제 상태(검사 결과·원점·생산 수량·자동 점검 결과)에서 읽는다.
(() => {
  let deps = null;
  let root = null;
  let versions = [];
  let fat = null;
  let lastHtml = '';

  const esc = s => deps.escapeHtml(s);

  function steps() {
    const p = deps.getProject(), t = deps.getTelemetry(), issues = deps.getIssues(), gaps = deps.gapCount();
    const errors = issues.filter(x => x.severity === 'Error');
    const inSequence = x => /^units\./.test(x.path || '');
    const setupErrors = errors.filter(x => !inSequence(x)).length;
    const flowErrors = errors.filter(inSequence).length + gaps;
    const stepCount = p.units.reduce((n, u) => n + u.states.length, 0);
    const homed = (t?.axes || []).filter(a => a.isHomed).length;
    const own = deps.projectSource() === 'project';
    const made = t?.productionCount || 0;
    return [
      { key: 'project', title: '프로젝트 정하기', done: own, note: own ? `내 프로젝트 ‘${p.equipment.name}’` : '기본 템플릿을 보고 있습니다. 내 프로젝트로 저장하면 템플릿이 바뀌지 않습니다.',
        actions: own ? [['open', '다른 프로젝트 열기']] : [['saveas', '내 프로젝트로 저장'], ['create', '새로 만들기'], ['open', '열기']] },
      { key: 'equipment', title: '설비 구성', done: p.axes.length + p.devices.length + p.ioPoints.length > 0 && !setupErrors,
        note: `축 ${p.axes.length} · 실린더/진공 ${p.devices.length} · I/O ${p.ioPoints.length}`, warn: setupErrors ? `고칠 것 ${setupErrors}건` : '', actions: [['tab:tab-equipment', '구성하기']] },
      { key: 'sequence', title: '동작 순서', done: stepCount > 0 && !flowErrors, note: `유닛 ${p.units.length} · 스텝 ${stepCount}`, warn: flowErrors ? `확인할 스텝 ${flowErrors}곳` : '', actions: [['tab:tab-twin', '순서 만들기']] },
      { key: 'teach', title: '티칭 · 입출력 확인', done: p.axes.length > 0 && homed === p.axes.length, note: `원점 잡은 축 ${homed} / ${p.axes.length}. 축 위치를 맞추고 실린더와 센서를 눌러 확인합니다.`, actions: [['tab:tab-hal', '확인하기']] },
      { key: 'run', title: '돌려 보기', done: made > 0, note: made > 0 ? `이번 LOT에서 ${made}개 만들었습니다.` : '위쪽 운전 바에서 [원점 초기화] → [자동 시작]을 누릅니다.', actions: [['tab:tab-twin', '동작 보기']] },
      { key: 'verify', title: '출하 전 자동 점검', done: !!fat?.passed && fat.version === t?.projectVersion,
        note: !fat ? '비상정지·인터락·알람 복구를 가상 설비로 한 번에 시험합니다.' : `v${fat.version ?? '-'}에서 ${fat.passCount} / ${fat.total} 통과`,
        warn: fat && fat.version !== t?.projectVersion ? '그 뒤로 프로젝트가 바뀌었습니다. 다시 점검하세요.' : fat && !fat.passed ? '통과하지 못한 항목이 있습니다.' : '', actions: [['tab:tab-fat', '점검하기']] },
      { key: 'hmi', title: '현장 운전', done: false, optional: true, note: '작업자용 터치 화면에서 생산합니다.', actions: [['hmi', '운전 화면 열기']] }
    ];
  }

  function render() {
    const p = deps.getProject();
    if (!root || !p) return;
    const list = steps();
    const next = list.find(s => !s.done && !s.optional && s.key !== 'project') || list.at(-1);
    const doneCount = list.filter(s => s.done).length;
    const issues = deps.getIssues();
    const order = [...issues.filter(x => x.severity === 'Error'), ...issues.filter(x => x.severity !== 'Error')];
    const t = deps.getTelemetry();
    const html = `
      <div class="home-main">
        <header class="home-head"><h1>${esc(p.equipment.name)}</h1>
          <p>${t?.realPlantMode ? '실장비에 연결되어 있습니다.' : '가상 설비로 동작합니다. 실제 장비는 움직이지 않습니다.'}</p></header>
        <section class="card home-steps-card" aria-label="진행 순서">
          <div class="home-card-head"><h2>진행 순서</h2><span>${doneCount} / ${list.length - 1} 완료</span></div>
          <ol class="home-steps">${list.map((s, i) => `
            <li class="${s.done ? 'done' : ''} ${s === next ? 'next' : ''}">
              <span class="home-num" aria-label="${s.done ? '완료' : `${i + 1}단계`}">${s.done ? '✓' : i + 1}</span>
              <div class="home-step-text"><strong>${s.title}</strong><span>${esc(s.note)}${s.warn ? ` <em>⚠ ${esc(s.warn)}</em>` : ''}</span></div>
              <div class="home-step-actions">${s.actions.map(([go, label], k) => `<button class="btn ${s === next && k === 0 ? 'btn-primary' : ''}" data-home-go="${go}">${label}</button>`).join('')}</div>
            </li>`).join('')}</ol>
        </section>
      </div>
      <aside class="home-side">
        <section class="card" aria-label="고칠 것">
          <div class="home-card-head"><h2>고칠 것</h2><span>${order.length ? `${order.length}건` : ''}</span></div>
          ${order.length ? `<ul class="home-issues">${order.slice(0, 6).map(x => `<li class="${x.severity === 'Error' ? 'err' : ''}"><button data-home-issue="${esc(x.path)}">${esc(x.message)}</button></li>`).join('')}</ul>${order.length > 6 ? `<button class="btn btn-sm" data-home-go="tab:tab-equipment">나머지 ${order.length - 6}건 보기</button>` : ''}`
            : '<p class="home-ok">✓ 문제가 없습니다. 저장하고 시작할 수 있습니다.</p>'}
        </section>
        <section class="card" aria-label="최근 버전">
          <div class="home-card-head"><h2>최근 버전</h2><button class="btn btn-sm" data-home-go="tab:tab-versions">모두 보기</button></div>
          ${deps.isDirty() ? '<button class="home-version draft" data-home-go="draft"><b>✎</b><span>저장 안 한 변경이 있습니다</span></button>' : ''}
          ${versions.slice(0, 5).map(v => `<button class="home-version" data-home-version="${v.number}"><b>v${v.number}</b><span>${v.name ? '★ ' : ''}${esc(deps.versionTitle(v))}</span><small>${deps.when(v.createdAtUtc)}</small></button>`).join('')}
        </section>
        <section class="card" aria-label="도움말">
          <div class="home-card-head"><h2>모르는 말이 있나요?</h2></div>
          <p class="home-note">PackML, 인터락, 핸드셰이크 같은 말을 현장(PLC) 용어로 풀어 줍니다.</p>
          <button class="btn" data-home-go="glossary">용어 사전 열기</button>
        </section>
      </aside>`;
    if (html === lastHtml) return;
    // 값이 바뀔 때 다시 그려도 키보드로 고른 버튼을 잃지 않는다
    const focused = root.contains(document.activeElement) ? [...root.querySelectorAll('button')].indexOf(document.activeElement) : -1;
    root.innerHTML = lastHtml = html;
    if (focused >= 0) root.querySelectorAll('button')[focused]?.focus();
  }

  async function show() {
    render();
    const get = url => fetch(url).then(r => r.ok ? r.json() : null).catch(() => null);
    const [v, f] = await Promise.all([get('/api/versions'), get('/api/scenarios/latest')]);
    versions = v?.versions || [];
    fat = f?.total ? f : null;
    render();
  }

  function mount(el, dependencies) {
    root = el;
    deps = dependencies;
    root.addEventListener('click', e => {
      const b = e.target.closest('[data-home-go],[data-home-issue],[data-home-version]');
      if (!b) return;
      if (b.dataset.homeIssue !== undefined) deps.goToIssue(b.dataset.homeIssue);
      else if (b.dataset.homeVersion) deps.go('version', +b.dataset.homeVersion);
      else deps.go(...b.dataset.homeGo.split(':'));
    });
    return { show, render };
  }

  window.FBHome = { mount };
})();
