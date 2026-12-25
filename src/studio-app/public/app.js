(() => {
  let project = null;
  let telemetry = null;
  let selectedUnitIndex = 0;
  let selectedStateId = null;
  let connectEdgeMode = false;
  let edgeSourceStateId = null;
  let dragCtx = null;
  let wireDragCtx = null;
  let panCtx = null;
  let multiUnitView = true;
  let inspectorOpen = true;
  let inspectorWide = false;
  let svgViewBox = { x: 0, y: 0, w: 1480, h: 720, initialized: false };
  let pendingInterUnitModalCtx = null;
  let isDirty = false;
  let knownProjectSlugs = new Set();
  let codegenReport = null;
  let selectedCodeFileIndex = 0;
  let studioRole = 'Engineer';
  let studioToken = (() => { try { return sessionStorage.getItem('fb.studio.token') || ''; } catch { return ''; } })();
  let calPointsDraft = [];
  let lastSeenVisionId = '';
  let viewingArchivedBmp = false;
  let lastIoSig = '';
  let lastLadderSig = '';
  let lastWaferSig = '';
  let lastOeeSig = '';
  let hostRecipeSeq = 1;
  let historyView = null;
  let projectIssues = []; // 서버가 지금 편집 중인 내용을 검사한 결과
  let toastTimer = null;
  let projectRevision = '';  // 이 화면이 불러온(또는 저장한) 프로젝트 내용의 지문
  let foreignRevision = '';  // 다른 곳에서 저장한 것을 이미 알린 지문

  // Undo / Redo History Timeline (captures discrete edits, drags & coalesced typing bursts)
  const MAX_HISTORY_STEPS = 80;
  let historyTimeline = []; // [{ projectJson, selectedUnitIndex, selectedStateId, label, coalesceKey, ts }]
  let historyCursor = -1;
  let savedProjectJson = '';
  let isApplyingHistory = false;

  const NODE_W = 215;
  const NODE_H = 74;

  async function init() {
    FBEquipment.init({
      getProject: () => project, getTelemetry: () => telemetry, markDirty, showToast, escapeHtml, gotoTab, gotoState,
      refreshPanels: renderProjectPanels,
      unitDeleted: i => { if (selectedUnitIndex >= i && selectedUnitIndex > 0) selectedUnitIndex--; selectedStateId = currentUnit()?.states[0]?.id || null; },
      unitsSwapped: (a, b) => { if (selectedUnitIndex === a) selectedUnitIndex = b; else if (selectedUnitIndex === b) selectedUnitIndex = a; },
      onIssues: showProjectIssues
    });
    historyView = FBHistory.mount(document.getElementById('historyView'));
    FBOps.bindOps({ send: postJson, toast: showToast });
    bindGlobalControls();
    await loadTemplates();
    await loadProject();
    await loadSnapshots();
    await loadVisionState();
    await pollAnalyticsIfActive(true);
    await refreshCodegen();
    connectWebSocket();
    setInterval(pollOscilloscopeIfActive, 180);
    setInterval(pollAnalyticsIfActive, 1200);
    setInterval(pollLogisticsIfActive, 180);
    setInterval(pollTraceabilityIfActive, 1000);
    setInterval(pollRtMotionIfActive, 900);
  }

  function syncDirtyIndicator() {
    const curJson = historyTimeline[historyCursor]?.projectJson ?? (project ? JSON.stringify(project) : '');
    isDirty = !!savedProjectJson && curJson !== savedProjectJson;
    document.getElementById('dirtyIndicator')?.classList.toggle('hidden', !isDirty);
  }

  function syncUndoRedoButtons() {
    const undoCount = Math.max(0, historyCursor);
    const redoCount = Math.max(0, historyTimeline.length - 1 - historyCursor);
    const undoLbl = undoCount > 0 ? historyTimeline[historyCursor]?.label || '이전 편집' : '';
    const redoLbl = redoCount > 0 ? historyTimeline[historyCursor + 1]?.label || '다음 편집' : '';

    const gUndo = document.getElementById('globalUndoBtn');
    const cUndo = document.getElementById('canvasUndoBtn');
    const gRedo = document.getElementById('globalRedoBtn');
    const cRedo = document.getElementById('canvasRedoBtn');

    const undoTitle = undoCount > 0
      ? `실행 취소: ${undoLbl} (Ctrl+Z · ${undoCount}단계 가능)`
      : '실행 취소할 편집 내역이 없습니다 (Ctrl+Z)';
    const redoTitle = redoCount > 0
      ? `다시 실행: ${redoLbl} (Ctrl+Y / Ctrl+Shift+Z · ${redoCount}단계 가능)`
      : '다시 실행할 편집 내역이 없습니다 (Ctrl+Y)';

    if (gUndo) {
      gUndo.disabled = undoCount === 0;
      gUndo.textContent = undoCount > 0 ? `↩️ 취소 (${undoCount})` : '↩️ 취소';
      gUndo.title = undoTitle;
    }
    if (cUndo) {
      cUndo.disabled = undoCount === 0;
      cUndo.textContent = undoCount > 0 ? `↩️ 실행 취소 (${undoCount})` : '↩️ 실행 취소';
      cUndo.title = undoTitle;
    }
    if (gRedo) {
      gRedo.disabled = redoCount === 0;
      gRedo.textContent = redoCount > 0 ? `↪️ 재실행 (${redoCount})` : '↪️ 재실행';
      gRedo.title = redoTitle;
    }
    if (cRedo) {
      cRedo.disabled = redoCount === 0;
      cRedo.textContent = redoCount > 0 ? `↪️ 다시 실행 (${redoCount})` : '↪️ 다시 실행';
      cRedo.title = redoTitle;
    }
  }

  function resetHistoryBaseline(label = '프로젝트 초기 로드') {
    if (!project) {
      historyTimeline = [];
      historyCursor = -1;
      savedProjectJson = '';
      isDirty = false;
      document.getElementById('dirtyIndicator')?.classList.add('hidden');
      syncUndoRedoButtons();
      return;
    }
    const snapJson = JSON.stringify(project);
    savedProjectJson = snapJson;
    historyTimeline = [{
      projectJson: snapJson,
      selectedUnitIndex,
      selectedStateId,
      label,
      coalesceKey: null,
      ts: Date.now()
    }];
    historyCursor = 0;
    syncDirtyIndicator();
    syncUndoRedoButtons();
  }

  function markSavedBaseline() {
    savedProjectJson = project ? JSON.stringify(project) : '';
    if (historyTimeline[historyCursor]) {
      historyTimeline[historyCursor].coalesceKey = null;
    }
    syncDirtyIndicator();
    syncUndoRedoButtons();
  }

  function markDirty(flag = true, actionLabel = '프로젝트 편집', coalesceKey = null) {
    if (isApplyingHistory) return;
    FBEquipment.projectChanged();
    if (!flag) {
      isDirty = false;
      document.getElementById('dirtyIndicator')?.classList.add('hidden');
      return;
    }
    if (!project) return;

    const nextJson = JSON.stringify(project);
    const now = Date.now();

    if (historyCursor < 0 || !historyTimeline.length) {
      historyTimeline = [{
        projectJson: nextJson,
        selectedUnitIndex,
        selectedStateId,
        label: actionLabel,
        coalesceKey: coalesceKey || null,
        ts: now
      }];
      historyCursor = 0;
    } else {
      const currentEntry = historyTimeline[historyCursor];
      if (nextJson === currentEntry.projectJson) {
        syncDirtyIndicator();
        syncUndoRedoButtons();
        return;
      }

      if (historyCursor < historyTimeline.length - 1) {
        historyTimeline.splice(historyCursor + 1);
      }

      if (
        coalesceKey &&
        historyCursor > 0 &&
        currentEntry.coalesceKey === coalesceKey &&
        (now - currentEntry.ts) < 1100
      ) {
        const prevEntry = historyTimeline[historyCursor - 1];
        if (nextJson === prevEntry.projectJson) {
          historyTimeline.pop();
          historyCursor--;
        } else {
          currentEntry.projectJson = nextJson;
          currentEntry.selectedUnitIndex = selectedUnitIndex;
          currentEntry.selectedStateId = selectedStateId;
          currentEntry.label = actionLabel;
          currentEntry.ts = now;
        }
      } else {
        historyTimeline.push({
          projectJson: nextJson,
          selectedUnitIndex,
          selectedStateId,
          label: actionLabel,
          coalesceKey: coalesceKey || null,
          ts: now
        });
        if (historyTimeline.length > MAX_HISTORY_STEPS) {
          historyTimeline.shift();
        } else {
          historyCursor++;
        }
      }
    }

    syncDirtyIndicator();
    syncUndoRedoButtons();
  }

  function captureInspectorFocusDescriptor() {
    const el = document.activeElement;
    if (!el || !el.closest('#nodeInspector')) return null;
    if (el.id) return { kind: 'id', key: el.id };
    if (el.hasAttribute('data-tr-cond')) return { kind: 'attr', attr: 'data-tr-cond', val: el.getAttribute('data-tr-cond') };
    if (el.hasAttribute('data-tr-lbl')) return { kind: 'attr', attr: 'data-tr-lbl', val: el.getAttribute('data-tr-lbl') };
    return null;
  }

  function restoreInspectorFocusDescriptor(desc) {
    if (!desc) return;
    let target = null;
    if (desc.kind === 'id') {
      target = document.getElementById(desc.key);
    } else if (desc.kind === 'attr') {
      target = document.querySelector(`#nodeInspector [${desc.attr}="${CSS.escape(desc.val)}"]`);
    }
    if (target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA')) {
      target.focus({ preventScroll: true });
      try {
        const len = target.value.length;
        target.setSelectionRange(len, len);
      } catch {
        // Number inputs do not support setSelectionRange
      }
    }
  }

  function applyHistoryStep(targetCursor, isUndo) {
    if (targetCursor < 0 || targetCursor >= historyTimeline.length || targetCursor === historyCursor) {
      return false;
    }
    const actionLbl = isUndo
      ? (historyTimeline[historyCursor]?.label || '편집')
      : (historyTimeline[targetCursor]?.label || '편집');
    const focusDesc = captureInspectorFocusDescriptor();

    isApplyingHistory = true;
    try {
      historyCursor = targetCursor;
      const entry = historyTimeline[historyCursor];
      entry.coalesceKey = null;

      project = JSON.parse(entry.projectJson);
      project.handshakeSignals = project.handshakeSignals || [];

      const maxUnitIdx = Math.max(0, (project.units?.length || 1) - 1);
      selectedUnitIndex = Math.min(Math.max(0, entry.selectedUnitIndex ?? 0), maxUnitIdx);
      const u = currentUnit();
      const hasSavedState = u?.states?.some(s => s.id === entry.selectedStateId);
      selectedStateId = hasSavedState ? entry.selectedStateId : (u?.states?.[0]?.id || null);

      connectEdgeMode = false;
      edgeSourceStateId = null;
      wireDragCtx = null;
      dragCtx = null;
      updateConnectEdgeButton();

      renderProjectPanels();
      renderDigitalTwin();
      FBEquipment.render();
      FBEquipment.projectChanged();
      restoreInspectorFocusDescriptor(focusDesc);
    } finally {
      isApplyingHistory = false;
    }

    syncDirtyIndicator();
    syncUndoRedoButtons();

    const remUndo = Math.max(0, historyCursor);
    const remRedo = Math.max(0, historyTimeline.length - 1 - historyCursor);
    if (isUndo) {
      showToast(`↩️ 실행 취소: ${actionLbl} (남은 취소 ${remUndo}단계)`, true);
    } else {
      showToast(`↪️ 다시 실행: ${actionLbl} (남은 재실행 ${remRedo}단계)`, true);
    }
    return true;
  }

  function undoProjectEdit() {
    if (historyCursor <= 0) return false;
    return applyHistoryStep(historyCursor - 1, true);
  }

  function redoProjectEdit() {
    if (historyCursor < 0 || historyCursor >= historyTimeline.length - 1) return false;
    return applyHistoryStep(historyCursor + 1, false);
  }

  function currentUnit() {
    if (!project || !project.units.length) return null;
    if (selectedUnitIndex >= project.units.length) selectedUnitIndex = 0;
    return project.units[selectedUnitIndex];
  }

  // 2단 내비게이션: 모드 선택 시 해당 모드의 세부 탭만 보이고, 모드별 마지막 탭을 기억한다
  const lastTabByMode = {};
  // 서버가 보는 실제 권한과 화면의 권한 선택을 맞춘다. 다른 PC에서 로그인 없이 접속하면 운전자(Operator)다.
  async function syncEffectiveRole() {
    try {
      const who = await (await fetch('/api/auth/whoami', { headers: studioToken ? { 'X-FB-Token': studioToken } : {} })).json();
      const sel = document.getElementById('studioRoleSelect');
      if (studioToken && who.role !== 'Operator') {
        studioRole = who.role;
        if (sel) sel.value = who.role;
        return;
      }
      if (studioToken) {
        // 서버가 다시 시작되어 저장된 로그인이 만료됨
        studioToken = '';
        try { sessionStorage.removeItem('fb.studio.token'); } catch { /* 저장소 불가 */ }
      }
      if (who.role === 'Operator') {
        studioRole = 'Operator';
        if (sel) sel.value = 'Operator';
        showToast(who.local
          ? '이 서버는 이 PC에서도 로그인을 요구하도록 설정되어 있습니다. 설정을 바꾸려면 권한을 Engineer로 바꾸고 PIN을 입력하세요.'
          : '다른 PC에서 접속해 운전자(Operator) 권한입니다. 설계·티칭을 바꾸려면 위 권한을 Engineer로 바꾸고 PIN을 입력하세요.', 'warn');
      }
    } catch { /* 서버 연결 전이면 무시 */ }
  }

  function storageGet(k) { try { return localStorage.getItem(k); } catch { return null; } }
  function storageSet(k, v) { try { localStorage.setItem(k, v); } catch { /* 저장 불가 환경 무시 */ } }

  // ===== 보기 수준: 기본(입문자) / 전체(전문가) =====
  // 기본 보기에서는 data-level="expert" 화면·버튼을 숨긴다. 기능은 그대로이고 [전체 보기]로 언제든 다시 보인다.
  const hiddenByLevel = el => document.body.classList.contains('view-basic') && el?.closest('[data-level="expert"]');

  function setViewLevel(level, { persist = true } = {}) {
    const basic = level !== 'full';
    document.body.classList.toggle('view-basic', basic);
    if (persist) storageSet('fb.studio.viewLevel', basic ? 'basic' : 'full');
    const btn = document.getElementById('btnViewLevel');
    if (btn) {
      const hiddenCount = document.querySelectorAll('[data-level="expert"]').length;
      btn.textContent = basic ? '👁 기본 보기' : '👁 전체 보기';
      btn.title = basic
        ? `입문자용 기본 보기입니다. 전문가용 화면·버튼 ${hiddenCount}개를 숨겼습니다. 누르면 전체 보기로 바뀝니다.`
        : '모든 화면과 버튼을 보여 줍니다. 누르면 입문자용 기본 보기로 바뀝니다.';
      btn.classList.toggle('btn-active-soft', !basic);
    }
    // 지금 보던 화면이 숨겨졌으면 같은 단계의 첫 화면(또는 설계)으로 이동
    const activeMode = document.querySelector('.mode-btn.active')?.dataset.mode || 'design';
    const activeTab = document.querySelector('.tab-btn.active');
    if (hiddenByLevel(document.querySelector(`.mode-btn[data-mode="${activeMode}"]`))) activateMode('design');
    else if (!activeTab || hiddenByLevel(activeTab)) activateMode(activeMode);
  }

  function activateMode(mode) {
    if (hiddenByLevel(document.querySelector(`.mode-btn[data-mode="${CSS.escape(mode)}"]`))) mode = 'design';
    document.querySelectorAll('.mode-btn').forEach(b => b.classList.toggle('active', b.dataset.mode === mode));
    const tabs = [...document.querySelectorAll('.tab-btn')];
    tabs.forEach(b => b.classList.toggle('hidden', b.dataset.mode !== mode));
    const visible = tabs.filter(b => b.dataset.mode === mode && !hiddenByLevel(b));
    const target = visible.find(b => b.dataset.tab === lastTabByMode[mode]) || visible[0];
    target?.click();
  }

  function gotoTab(tabId) {
    const btn = document.querySelector(`.tab-btn[data-tab="${CSS.escape(tabId)}"]`);
    if (!btn) return;
    // 숨겨진 전문가 화면으로 가라는 요청이면 전체 보기로 바꿔서 보여 준다
    if (hiddenByLevel(btn) || hiddenByLevel(document.querySelector(`.mode-btn[data-mode="${btn.dataset.mode}"]`))) setViewLevel('full');
    lastTabByMode[btn.dataset.mode] = tabId;
    activateMode(btn.dataset.mode);
  }

  // ===== 시작 가이드 =====
  const FAT_PREVIEW_HTML = `<ol class="fat-preview">
            <li><strong>설계 검사</strong> — 시퀀스·신호 이름이 서로 맞는지, 실행 코드를 만들 수 있는지</li>
            <li><strong>비상정지</strong> — 비상정지를 누르면 모든 출력이 바로 꺼지는지</li>
            <li><strong>충돌 방지 인터락</strong> — 위험한 축 이동이 막히는지</li>
            <li><strong>운전 중 안전문 열림</strong> — 일부러 문을 열었을 때 즉시 멈추는지</li>
            <li><strong>실린더 센서 고장</strong> — 제한시간 알람 후 [운전 재개]로 복구되는지</li>
            <li><strong>LOT 완주</strong> — 목표 수량까지 끝까지 생산되는지, 사이클 시간</li>
          </ol>`;

  const START_GUIDE_STEPS = [
    { key: 'project', title: '프로젝트 고르기', desc: '비슷한 설비 템플릿에서 시작하면 가장 빠릅니다. 위쪽 프로젝트 목록에서 고르거나 [열기]를 누르세요.', go: () => document.getElementById('btnProjectOpen')?.click(), goLabel: '열기' },
    { key: 'equipment', title: '설비 구성 정하기', desc: '축·실린더·진공·I/O·알람·레시피를 추가하고 이름을 정합니다. 이름을 바꾸면 쓰이는 곳이 모두 함께 바뀝니다.', go: () => gotoTab('tab-equipment') },
    { key: 'sequence', title: '동작 순서 만들기', desc: '상자(스텝) = 한 가지 동작, 화살표 = 다음으로 넘어가는 조건. PLC 스텝 시퀀스와 같은 방식입니다.', go: () => gotoTab('tab-twin') },
    { key: 'hardware', title: '티칭 · I/O 확인', desc: '축 위치를 티칭하고, 실린더·센서를 직접 눌러 배선과 동작을 확인합니다.', go: () => gotoTab('tab-hal') },
    { key: 'dryrun', title: '가상으로 돌려 보기', desc: '위 운전 바에서 [원점 초기화] → [자동 시작]. 실제 장비 없이 시퀀스 그림의 현재 스텝과 오른쪽 기구 상태로 동작을 확인합니다.', go: () => gotoTab('tab-twin') },
    { key: 'verify', title: '출하 전 자동 점검 (FAT)', desc: '비상정지·인터락·알람 복구가 제대로 되는지 버튼 한 번으로 시험하고 성적서를 받습니다.', go: () => gotoTab('tab-fat') },
    { key: 'run', title: '현장 운전 화면 (HMI)', desc: '작업자용 터치 화면에서 생산을 시작합니다.', go: () => window.open('/hmi.html', '_blank'), goLabel: '열기' }
  ];
  function loadGuideDone() {
    try { return new Set(JSON.parse(storageGet('fb.studio.guideDone') || '[]')); } catch { return new Set(); }
  }
  function renderStartGuide() {
    const done = loadGuideDone();
    const list = document.getElementById('startGuideSteps');
    list.innerHTML = START_GUIDE_STEPS.map((st, i) => `
      <li class="start-guide-step ${done.has(st.key) ? 'done' : ''}">
        <label class="start-guide-check" title="완료 표시">
          <input type="checkbox" data-guide-key="${st.key}" ${done.has(st.key) ? 'checked' : ''} />
          <span class="start-guide-num">${done.has(st.key) ? '✓' : i + 1}</span>
        </label>
        <div class="start-guide-text">
          <div class="start-guide-title">${st.title}</div>
          <div class="start-guide-desc">${st.desc}</div>
        </div>
        <button class="btn btn-sm" data-guide-go="${i}">${st.goLabel || '이동'} →</button>
      </li>`).join('');
    document.getElementById('startGuideProgress').textContent = `${done.size} / ${START_GUIDE_STEPS.length}`;
    list.querySelectorAll('[data-guide-key]').forEach(cb => cb.addEventListener('change', () => {
      const d = loadGuideDone();
      if (cb.checked) d.add(cb.dataset.guideKey); else d.delete(cb.dataset.guideKey);
      storageSet('fb.studio.guideDone', JSON.stringify([...d]));
      renderStartGuide();
    }));
    list.querySelectorAll('[data-guide-go]').forEach(b => b.addEventListener('click', () => START_GUIDE_STEPS[+b.dataset.guideGo].go()));
  }
  function setStartGuideOpen(open) {
    document.getElementById('startGuide').classList.toggle('hidden', !open);
    if (open) renderStartGuide();
  }
  function bindStartGuide() {
    document.getElementById('btnStartGuide')?.addEventListener('click', () =>
      setStartGuideOpen(document.getElementById('startGuide').classList.contains('hidden')));
    document.getElementById('btnCloseStartGuide')?.addEventListener('click', () => setStartGuideOpen(false));
    // 처음 방문하면 자동으로 한 번 연다
    if (!storageGet('fb.studio.guideSeen')) {
      storageSet('fb.studio.guideSeen', '1');
      setStartGuideOpen(true);
    }
  }

  function bindModeNavigation() {
    document.querySelectorAll('[data-goto-tab]').forEach(b => b.addEventListener('click', () => gotoTab(b.dataset.gotoTab)));
    bindStartGuide();
    bindRealIoControls();
    document.getElementById('btnViewLevel')?.addEventListener('click', () =>
      setViewLevel(document.body.classList.contains('view-basic') ? 'full' : 'basic'));
    document.getElementById('btnGlossary')?.addEventListener('click', () => window.Glossary?.toggle());
    setViewLevel(storageGet('fb.studio.viewLevel') === 'full' ? 'full' : 'basic', { persist: false });
    document.querySelectorAll('.mode-btn').forEach(btn => btn.addEventListener('click', () => activateMode(btn.dataset.mode)));
    const savedTab = storageGet('fb.studio.lastTab');
    const savedBtn = savedTab && document.querySelector(`.tab-btn[data-tab="${CSS.escape(savedTab)}"]`);
    if (savedBtn) lastTabByMode[savedBtn.dataset.mode] = savedTab;
    activateMode(savedBtn?.dataset.mode || 'design');
  }

  function bindGlobalControls() {
    document.querySelectorAll('.tab-btn').forEach(btn => {
      btn.addEventListener('click', () => {
        lastTabByMode[btn.dataset.mode] = btn.dataset.tab;
        storageSet('fb.studio.lastTab', btn.dataset.tab);
        document.querySelectorAll('.tab-btn').forEach(b => b.classList.remove('active'));
        document.querySelectorAll('.tab-panel').forEach(p => p.classList.remove('active'));
        btn.classList.add('active');
        document.getElementById(btn.dataset.tab).classList.add('active');
        if (btn.dataset.tab === 'tab-equipment') FBEquipment.render();
        if (btn.dataset.tab === 'tab-history') historyView?.show();
        if (btn.dataset.tab === 'tab-spc') pollAnalyticsIfActive(true);
        if (btn.dataset.tab === 'tab-scope') pollOscilloscopeIfActive(true);
        if (btn.dataset.tab === 'tab-logistics') pollLogisticsIfActive(true);
        if (btn.dataset.tab === 'tab-trace-apc') pollTraceabilityIfActive(true);
        if (btn.dataset.tab === 'tab-rt-scurve') pollRtMotionIfActive(true);
      });
    });
    bindModeNavigation();

    document.querySelectorAll('[data-packml]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await postJson('/api/command/packml', { command: btn.dataset.packml });
        if (!res.accepted) showToast(res.message || '명령이 거부되었습니다.', false);
      });
    });

    document.getElementById('templateSelect').addEventListener('change', async e => {
      await switchTemplate(e.target.value);
    });

    document.getElementById('recipeSelect').addEventListener('change', async e => {
      const res = await postJson('/api/command/recipe', { recipeId: e.target.value });
      if (!res.accepted) {
        if (telemetry?.activeRecipeId) e.target.value = telemetry.activeRecipeId;
        showToast(res.message || '레시피를 변경할 수 없습니다.', false);
        return;
      }
      renderRecipeEditor();
    });

    document.getElementById('runFatSuiteBtn').addEventListener('click', runFatQualificationSuite);

    // RBAC Role Switcher in Studio
    syncEffectiveRole();
    document.getElementById('studioRoleSelect')?.addEventListener('change', async e => {
      const target = e.target.value;
      if (target === 'Operator') {
        if (studioToken) {
          try { await postJson('/api/auth/logout', {}); } catch { /* ignore */ }
        }
        studioRole = 'Operator';
        studioToken = '';
        try { sessionStorage.removeItem('fb.studio.token'); } catch { /* 저장소 불가 */ }
        showToast('Operator(운전자) 보호 잠금 모드로 전환되었습니다. 설정 저장 및 매뉴얼 조그가 차단됩니다.', true);
        return;
      }
      const pin = prompt(`${target} 보안 PIN을 입력하십시오:`, '');
      if (pin === null) {
        e.target.value = studioRole;
        return;
      }
      const res = await postJson('/api/auth/login', { role: target, pin });
      if (res.accepted) {
        studioRole = res.role;
        studioToken = res.token;
        // 새로고침해도 로그인이 유지되도록 탭 단위로 보관한다 (탭을 닫으면 사라짐)
        try { sessionStorage.setItem('fb.studio.token', res.token); } catch { /* 저장소 불가 */ }
        showToast(res.message, true);
      } else {
        showToast(res.message || 'PIN 인증 실패', false);
        e.target.value = studioRole;
      }
    });

    // Tab 3 Snapshot & Diff Controls
    document.getElementById('createSnapshotBtn')?.addEventListener('click', createNewSnapshot);
    document.getElementById('compareSnapshotBtn')?.addEventListener('click', compareWithSnapshot);
    document.getElementById('restoreSnapshotBtn')?.addEventListener('click', restoreSelectedSnapshot);

    // Tab 4 SDK/EtherCAT / Industrial Bus (CC-Link/DeviceNet/PROFINET/FOCAS) / GEM / OPC-UA Toggle
    const setDriverPane = mode => {
      document.getElementById('etherCatBrowserBox')?.classList.toggle('hidden', mode !== 'ec');
      document.getElementById('indNetBrowserBox')?.classList.toggle('hidden', mode !== 'ind');
      document.getElementById('secsGemPaneWrap')?.classList.toggle('hidden', mode !== 'gem');
      document.getElementById('opcUaBrowserBox')?.classList.toggle('hidden', mode !== 'opc');
      document.getElementById('btnViewEtherCat')?.classList.toggle('btn-reset', mode === 'ec');
      document.getElementById('btnViewIndNet')?.classList.toggle('btn-reset', mode === 'ind');
      document.getElementById('btnViewGem')?.classList.toggle('btn-reset', mode === 'gem');
      document.getElementById('btnViewOpcUa')?.classList.toggle('btn-reset', mode === 'opc');
    };
    document.getElementById('btnViewEtherCat')?.addEventListener('click', () => setDriverPane('ec'));
    document.getElementById('btnViewIndNet')?.addEventListener('click', () => setDriverPane('ind'));
    document.getElementById('btnViewGem')?.addEventListener('click', () => setDriverPane('gem'));
    document.getElementById('btnViewOpcUa')?.addEventListener('click', () => setDriverPane('opc'));

    // Tab 4 Bidirectional SECS/GEM Host Remote Control (S2F41 RCMD & S7F3 Recipe Download)
    document.getElementById('gemControlStateSelect')?.addEventListener('change', async e => {
      const res = await postJson('/api/drivers/secsgem/control-state', { state: e.target.value });
      showToast(res.message || e.target.value, res.accepted);
    });

    document.querySelectorAll('[data-host-rcmd]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const rcmd = btn.dataset.hostRcmd;
        let parameters = {};
        if (rcmd === 'PP-SELECT') {
          const allRcps = telemetry?.allRecipes || project?.recipes || [];
          const curId = telemetry?.activeRecipeId || '';
          const alt = allRcps.find(r => r.id !== curId) || allRcps[0];
          const ppid = prompt('MES 호스트가 선택할 레시피 PPID를 입력하십시오:', alt?.id || curId);
          if (!ppid) return;
          parameters = { PPID: ppid.trim() };
        }
        const res = await postJson('/api/drivers/secsgem/rcmd', { rcmd, parameters });
        showToast(`[S2F42 ${res.hcackLabel}] ${res.message}`, res.accepted);
      });
    });

    document.getElementById('btnHostDownloadS7F3')?.addEventListener('click', async () => {
      const defaultPpid = `RCP_MES_AUTO_V${hostRecipeSeq++}`;
      const ppid = prompt('호스트(S7F3)로부터 다운로드할 신규/갱신 PPID:', defaultPpid);
      if (!ppid) return;
      const res = await postJson('/api/drivers/secsgem/s7-download', {
        ppid: ppid.trim(),
        name: `MES Host Recipe (${ppid.trim()})`,
        selectImmediately: true,
        parameters: {
          TargetLotQuantity: 6,
          PickDwellMs: 35,
          BondDwellMs: 85,
          VisionToleranceMm: 0.14
        }
      });
      if (res.accepted) {
        await loadProject();
        showToast(`[S7F4 ACKC7=0x00] ${res.message}`, true);
      } else {
        showToast(res.message || 'S7F3 다운로드 거부됨', false);
      }
    });

    // Tab 2 I/O Force Override Event Delegation & Clear All
    document.getElementById('ioMatrixContainer')?.addEventListener('click', async ev => {
      const btn = ev.target.closest('[data-force-io]');
      if (!btn) return;
      const ioId = btn.dataset.forceIo;
      const act = btn.dataset.forceVal;
      const forcedValue = act === 'clear' ? null : (act === '1');
      const res = await postJson('/api/diagnostics/io-force', { ioId, forcedValue });
      lastIoSig = '';
      showToast(res.message || 'I/O Force 처리됨', res.accepted);
    });

    document.getElementById('clearAllForcesBtn')?.addEventListener('click', async () => {
      const res = await postJson('/api/diagnostics/io-force/clear', {});
      lastIoSig = '';
      showToast(res.accepted ? `활성 I/O 강제 오버라이드 ${res.clearedCount}건이 모두 안전 해제되었습니다.` : (res.message || '해제 실패'), !!res.accepted);
    });

    // Tab 10 SEMI E142 Wafer/Tray Map & SEMI E10 OEE Controls
    document.getElementById('waferMapGrid')?.addEventListener('click', async ev => {
      const cellEl = ev.target.closest('[data-die-r]');
      if (!cellEl) return;
      const row = parseInt(cellEl.dataset.dieR, 10);
      const col = parseInt(cellEl.dataset.dieC, 10);
      const cell = telemetry?.waferMap?.cells?.find(c => c.row === row && c.col === col);
      if (cell) {
        const infoBox = document.getElementById('waferSelectedDieBox');
        if (infoBox) {
          infoBox.innerHTML =
            `선택 다이 <strong>(Row ${cell.row}, Col ${cell.col})</strong> · 스캔 순번 <strong>#${cell.seqOrder}</strong> · 상태 <strong>${escapeHtml(cell.binCode)}</strong> | ` +
            `보정 오차 ΔX=${cell.offsetDxMm}mm, ΔY=${cell.offsetDyMm}mm | 택트=${cell.tactMs}ms (${escapeHtml(cell.note)})`;
        }
      }
      if (cell && (cell.binState === 0 || cell.binState === 1 || cell.binState === 2)) {
        const res = await postJson('/api/production/wafermap/toggle-skip', { row, col });
        lastWaferSig = '';
        if (res.accepted) {
          showToast(`다이 (${row}, ${col}) 작업 Skip 마스크가 토글되었습니다.`, true);
        }
      }
    });

    document.getElementById('btnResetWaferMap')?.addEventListener('click', async () => {
      await postJson('/api/production/wafermap/reset', {});
      lastWaferSig = '';
      showToast('신규 SEMI E142 웨이퍼/트레이 빈 맵이 로드되었습니다.', true);
    });

    document.getElementById('btnResetOeeShift')?.addEventListener('click', async () => {
      await postJson('/api/production/oee/reset', {});
      lastOeeSig = '';
      showToast('SEMI E10 교대조 OEE 및 MTBF/MTTR 누적 카운터가 리셋되었습니다.', true);
    });

    // Tab 11 SEMI E84 PIO & Multi-Cell Fleet Controls
    document.getElementById('btnE84Load')?.addEventListener('click', async () => {
      const res = await postJson('/api/logistics/e84/handoff', { direction: 'Load' });
      showToast(res.message || 'E84 Load 요청', !!res.accepted);
      await pollLogisticsIfActive(true);
    });
    document.getElementById('btnE84Unload')?.addEventListener('click', async () => {
      const res = await postJson('/api/logistics/e84/handoff', { direction: 'Unload' });
      showToast(res.message || 'E84 Unload 요청', !!res.accepted);
      await pollLogisticsIfActive(true);
    });
    document.getElementById('btnE84Curtain')?.addEventListener('click', async () => {
      const next = !(latestLogisticsState?.e84?.lightCurtainTripped);
      const res = await postJson('/api/logistics/e84/config', { lightCurtainTripped: next });
      showToast(res.message || '광학 안전 커튼 전환', !next);
      await pollLogisticsIfActive(true);
    });
    document.getElementById('btnE84TpFault')?.addEventListener('click', async () => {
      const next = !(latestLogisticsState?.e84?.injectTpTimeout);
      const res = await postJson('/api/logistics/e84/config', { injectTpTimeout: next });
      showToast(res.message || 'TP 타임아웃 주입 설정', !next);
      await pollLogisticsIfActive(true);
    });
    document.getElementById('btnE84Reset')?.addEventListener('click', async () => {
      const res = await postJson('/api/logistics/e84/config', { resetError: true });
      showToast(res.message || 'E84 리셋', !!res.accepted);
      await pollLogisticsIfActive(true);
    });
    document.getElementById('chkE84AutoLot')?.addEventListener('change', async ev => {
      const res = await postJson('/api/logistics/e84/config', { autoStartLotOnLoad: ev.target.checked });
      showToast(res.message || '자동 Lot 기동 변경', true);
    });
    document.getElementById('e84ActivePins')?.addEventListener('click', async ev => {
      const pinEl = ev.target.closest('[data-e84-pin]');
      if (!pinEl) return;
      const sigName = pinEl.dataset.e84Pin;
      const nextVal = pinEl.dataset.e84Val !== '1';
      const res = await postJson('/api/logistics/e84/signal', { signalName: sigName, value: nextVal });
      if (res.accepted) await pollLogisticsIfActive(true);
    });

    document.getElementById('btnFleetStartAll')?.addEventListener('click', () => sendFleetCmd('START_ALL'));
    document.getElementById('btnFleetHoldAll')?.addEventListener('click', () => sendFleetCmd('HOLD_ALL'));
    document.getElementById('btnFleetUnholdAll')?.addEventListener('click', () => sendFleetCmd('UNHOLD_ALL'));
    document.getElementById('btnFleetResetAll')?.addEventListener('click', () => sendFleetCmd('RESET_ALL'));
    document.getElementById('btnFleetSyncRecipe')?.addEventListener('click', () => {
      const rcp = telemetry?.activeRecipeId || document.getElementById('recipeSelect')?.value;
      sendFleetCmd('BROADCAST_RECIPE', 'ALL', rcp);
    });
    document.getElementById('btnFleetInjectDown')?.addEventListener('click', () => sendFleetCmd('INJECT_PEER_DOWN', 'CELL-03'));
    document.getElementById('btnFleetClearDown')?.addEventListener('click', () => sendFleetCmd('CLEAR_PEER_DOWN', 'ALL'));

    // Tab 12 RFID/S3F17 Genealogy, R2R Closed-Loop APC & 3D Blackbox Flight Recorder
    document.getElementById('btnRfidScanNormal')?.addEventListener('click', async () => {
      const res = await postJson('/api/traceability/rfid/scan', { injectCrossSlot: false, autoHostProceed: true });
      showToast(res.message || '정상 캐리어 RFID 스캔 완료', !!res.accepted);
      await pollTraceabilityIfActive(true);
    });
    document.getElementById('btnRfidScanCrossSlot')?.addEventListener('click', async () => {
      const res = await postJson('/api/traceability/rfid/scan', { injectCrossSlot: true, autoHostProceed: true });
      showToast(res.message || '슬롯 #7 Cross-Slot 감지!', false);
      await pollTraceabilityIfActive(true);
    });
    document.getElementById('btnHostS3F17Proceed')?.addEventListener('click', async () => {
      const res = await postJson('/api/traceability/s3f17', { carrierAction: 'ProceedWithCarrier' });
      showToast(res.message || 'S3F17 ProceedWithCarrier 처리됨', !!res.accepted);
      await pollTraceabilityIfActive(true);
    });
    document.getElementById('btnHostS3F17Cancel')?.addEventListener('click', async () => {
      const res = await postJson('/api/traceability/s3f17', { carrierAction: 'CancelCarrier' });
      showToast(res.message || 'S3F17 CancelCarrier 처리됨', false);
      await pollTraceabilityIfActive(true);
    });
    document.getElementById('btnGenealogySearch')?.addEventListener('click', () => pollTraceabilityIfActive(true));
    document.getElementById('genealogySearchInput')?.addEventListener('keydown', e => {
      if (e.key === 'Enter') pollTraceabilityIfActive(true);
    });

    document.getElementById('chkR2REnabled')?.addEventListener('change', async e => {
      const res = await postJson('/api/traceability/r2r/config', { enabled: e.target.checked });
      showToast(res.message || 'R2R APC 전환', true);
      await pollTraceabilityIfActive(true);
    });
    document.getElementById('btnR2RToggleDrift')?.addEventListener('click', async () => {
      const next = !(latestTraceState?.r2r?.injectThermalDrift);
      const res = await postJson('/api/traceability/r2r/config', { injectThermalDrift: next });
      showToast(next ? '스핀들 열변위 드리프트 주입 ON (+14.5um/cycle)' : '열변위 드리프트 해제 (자연 냉각)', !next);
      await pollTraceabilityIfActive(true);
    });
    document.getElementById('btnR2RSimBatch')?.addEventListener('click', async () => {
      const lambdaGain = parseFloat(document.getElementById('inpR2RLambda')?.value || '0.55');
      const guardbandLimitUm = parseFloat(document.getElementById('inpR2RClamp')?.value || '220');
      const res = await postJson('/api/traceability/r2r/config', {
        injectThermalDrift: true,
        lambdaGain,
        guardbandLimitUm,
        simulateDriftCycles: 6
      });
      showToast(res.message || '6사이클 R2R 시뮬레이션 완료', true);
      await pollTraceabilityIfActive(true);
    });
    document.getElementById('btnR2RReset')?.addEventListener('click', async () => {
      const res = await postJson('/api/traceability/r2r/config', { resetOffsets: true });
      showToast(res.message || 'R2R 오프셋 초기화', true);
      await pollTraceabilityIfActive(true);
    });

    document.getElementById('btnBlackboxFreezeNow')?.addEventListener('click', async () => {
      const res = await postJson('/api/traceability/blackbox/freeze', { reason: 'Studio 엔지니어 수동 동결 스냅샷' });
      showToast(res.message || '블랙박스 동결 완료', true);
      if (res.capsule) {
        setActiveBlackboxCapsule(res.capsule, res.incidents || []);
      } else {
        await pollTraceabilityIfActive(true);
      }
    });
    document.getElementById('blackboxIncidentSelect')?.addEventListener('change', async e => {
      await loadBlackboxCapsuleById(e.target.value);
    });
    document.getElementById('blackboxTimelineSlider')?.addEventListener('input', e => {
      stopBlackboxPlayback();
      renderBlackboxFrameAtIndex(parseInt(e.target.value, 10));
    });
    document.getElementById('btnBlackboxJumpZero')?.addEventListener('click', () => {
      stopBlackboxPlayback();
      if (activeBlackboxCapsule) {
        renderBlackboxFrameAtIndex(activeBlackboxCapsule.summary.triggerFrameIndex);
      }
    });
    document.getElementById('btnBlackboxPlayPause')?.addEventListener('click', toggleBlackboxPlayback);

    // Tab 13 7-Segment S-Curve Trajectory & Ubuntu Server RT / Watchdog Controls
    document.getElementById('btnScurvePresetFull')?.addEventListener('click', async () => {
      document.getElementById('inpScurveTarget').value = '360';
      document.getElementById('inpScurveVel').value = '1000';
      document.getElementById('inpScurveAccel').value = '6000';
      document.getElementById('inpScurveJerk').value = '60000';
      await computeSCurveFromInputs();
    });
    document.getElementById('btnScurvePresetMicro')?.addEventListener('click', async () => {
      document.getElementById('inpScurveTarget').value = '5';
      document.getElementById('inpScurveVel').value = '800';
      document.getElementById('inpScurveAccel').value = '5000';
      document.getElementById('inpScurveJerk').value = '50000';
      await computeSCurveFromInputs();
    });
    document.getElementById('btnScurveCompute')?.addEventListener('click', computeSCurveFromInputs);
    document.getElementById('btnRtInjectSpike')?.addEventListener('click', async () => {
      const next = !(latestRtKernelState?.injectJitterSpike);
      const guardbandLimitUs = parseFloat(document.getElementById('inpRtGuardbandUs')?.value || '1500');
      const res = await postJson('/api/rt-motion/watchdog', { injectJitterSpike: next, guardbandLimitUs });
      showToast(res.message || '지터 스파이크 설정 변경', !next);
      if (res.rtKernel) renderRtKernelDashboard(res.rtKernel);
    });
    document.getElementById('btnRtResetStats')?.addEventListener('click', async () => {
      const guardbandLimitUs = parseFloat(document.getElementById('inpRtGuardbandUs')?.value || '1500');
      const res = await postJson('/api/rt-motion/watchdog', { resetStats: true, guardbandLimitUs });
      showToast('L1 스캔 지터 히스토그램 및 스파이크 결함이 초기화되었습니다.', true);
      if (res.rtKernel) renderRtKernelDashboard(res.rtKernel);
    });
    document.getElementById('inpRtGuardbandUs')?.addEventListener('change', async e => {
      const guardbandLimitUs = parseFloat(e.target.value || '1500');
      const res = await postJson('/api/rt-motion/watchdog', { guardbandLimitUs });
      if (res.rtKernel) renderRtKernelDashboard(res.rtKernel);
    });

    // Tab 8 Vision & Calibration Controls
    document.getElementById('btnVisTrigOk')?.addEventListener('click', () =>
      triggerManualVision({ triggerSource: 'Studio_OK', shiftPxU: 1.5, shiftPxV: -1.1, angleDeg: 0.18, archiveAlways: true }));
    document.getElementById('btnVisTrigOffset')?.addEventListener('click', () =>
      triggerManualVision({ triggerSource: 'Studio_Offset', shiftPxU: 6.2, shiftPxV: -4.4, angleDeg: 0.62, archiveAlways: true }));
    document.getElementById('btnVisTrigOutTol')?.addEventListener('click', () =>
      triggerManualVision({ triggerSource: 'Studio_OutOfTol', shiftPxU: 25.0, shiftPxV: -16.0, angleDeg: 1.95 }));
    document.getElementById('btnVisTrigDefect')?.addEventListener('click', () =>
      triggerManualVision({ triggerSource: 'Studio_SurfaceDefect', shiftPxU: 2.0, shiftPxV: 1.5, angleDeg: 0.25, injectDefect: true }));
    document.getElementById('btnVisTrigMissing')?.addEventListener('click', () =>
      triggerManualVision({ triggerSource: 'Studio_MissingMark', shiftPxU: 0.0, shiftPxV: 0.0, angleDeg: 0.0, occludeFiducial: true }));
    document.getElementById('btnRefreshVisionArchive')?.addEventListener('click', loadVisionState);
    document.getElementById('btnAddCalPoint')?.addEventListener('click', addCalibrationPointRow);
    document.getElementById('btnSolveCalibration')?.addEventListener('click', solveAndSaveCalibration);
    document.getElementById('btnResetCalibration')?.addEventListener('click', resetCalibrationToFactory);

    // Tab 9 BangDB Historian, SPC & FDC Controls
    document.getElementById('spcParamSelect')?.addEventListener('change', () => pollAnalyticsIfActive(true));
    document.getElementById('btnFdcNormalBatch')?.addEventListener('click', () => triggerFdcSimulation('normal_batch'));
    document.getElementById('btnFdcInjectTorque')?.addEventListener('click', () => triggerFdcSimulation('torque_overload'));
    document.getElementById('btnFdcInjectVib')?.addEventListener('click', () => triggerFdcSimulation('vibration_drift'));
    document.getElementById('btnFdcClearFaults')?.addEventListener('click', () => triggerFdcSimulation('clear_faults'));

    // Tab 7 100Hz Oscilloscope Controls
    document.getElementById('scopeFreezeBtn')?.addEventListener('click', async () => {
      const nextFrozen = !(telemetry?.traceFrozen);
      await postJson('/api/trace/freeze', { frozen: nextFrozen, clear: false });
      await pollOscilloscopeIfActive(true);
    });
    document.getElementById('scopeClearBtn')?.addEventListener('click', async () => {
      await postJson('/api/trace/freeze', { frozen: false, clear: true });
      await pollOscilloscopeIfActive(true);
    });

    document.getElementById('globalSaveBtn').addEventListener('click', () => saveAndHotReloadProject());
    document.getElementById('globalUndoBtn')?.addEventListener('click', undoProjectEdit);
    document.getElementById('globalRedoBtn')?.addEventListener('click', redoProjectEdit);
    document.getElementById('canvasUndoBtn')?.addEventListener('click', undoProjectEdit);
    document.getElementById('canvasRedoBtn')?.addEventListener('click', redoProjectEdit);
    document.getElementById('btnProjectNew')?.addEventListener('click', () => openProjectManagerModal('create'));
    document.getElementById('btnProjectOpen')?.addEventListener('click', () => openProjectManagerModal('open'));
    document.getElementById('btnProjectSaveAs')?.addEventListener('click', () => openProjectManagerModal('saveas'));
    document.getElementById('btnCloseProjectModal')?.addEventListener('click', closeProjectManagerModal);
    document.getElementById('projectManagerModal')?.addEventListener('click', e => {
      if (e.target.id === 'projectManagerModal') closeProjectManagerModal();
    });
    document.querySelectorAll('[data-pm-tab]').forEach(btn => {
      btn.addEventListener('click', () => switchProjectManagerTab(btn.dataset.pmTab));
    });
    document.getElementById('btnRefreshProjectList')?.addEventListener('click', refreshProjectManagerDirectory);
    document.getElementById('btnConfirmProjectCreate')?.addEventListener('click', createNewEquipmentProject);
    document.getElementById('btnConfirmProjectSaveAs')?.addEventListener('click', saveCurrentProjectAs);
    document.getElementById('btnDownloadCurrentProject')?.addEventListener('click', downloadCurrentProjectJson);

    const createEqInput = document.getElementById('pmCreateEquipId');
    const createSlugInput = document.getElementById('pmCreateSlug');
    if (createEqInput && createSlugInput) {
      createSlugInput.addEventListener('input', () => { createSlugInput.dataset.manual = '1'; });
      createEqInput.addEventListener('input', () => {
        if (!createSlugInput.dataset.manual) {
          createSlugInput.value = toSafeProjectSlug(createEqInput.value);
        }
      });
    }

    const saveAsEqInput = document.getElementById('pmSaveAsEquipId');
    const saveAsSlugInput = document.getElementById('pmSaveAsSlug');
    if (saveAsEqInput && saveAsSlugInput) {
      saveAsSlugInput.addEventListener('input', () => { saveAsSlugInput.dataset.manual = '1'; });
      saveAsEqInput.addEventListener('input', () => {
        if (!saveAsSlugInput.dataset.manual) {
          saveAsSlugInput.value = toSafeProjectSlug(saveAsEqInput.value);
        }
      });
    }

    const fileInput = document.getElementById('pmLocalFileInput');
    fileInput?.addEventListener('change', async e => {
      const f = e.target.files?.[0];
      if (f) await importLocalProjectFile(f);
      e.target.value = '';
    });

    const dropzone = document.getElementById('pmLocalDropzone');
    if (dropzone) {
      dropzone.addEventListener('dragover', e => {
        e.preventDefault();
        dropzone.classList.add('drag-over');
      });
      dropzone.addEventListener('dragleave', () => dropzone.classList.remove('drag-over'));
      dropzone.addEventListener('drop', async e => {
        e.preventDefault();
        dropzone.classList.remove('drag-over');
        const f = e.dataTransfer?.files?.[0];
        if (f) await importLocalProjectFile(f);
      });
    }

    document.getElementById('pmProjectListContainer')?.addEventListener('click', async e => {
      const openBtn = e.target.closest('[data-pm-open]');
      if (openBtn) {
        await openServerProjectEntry(openBtn.dataset.pmOpen);
        return;
      }
      const expBtn = e.target.closest('[data-pm-export]');
      if (expBtn) {
        window.location.href = `/api/projects/export?projectKey=${encodeURIComponent(expBtn.dataset.pmExport)}`;
        return;
      }
      const delBtn = e.target.closest('[data-pm-delete]');
      if (delBtn) {
        await deleteServerProjectEntry(delBtn.dataset.pmDelete);
      }
    });

    window.addEventListener('keydown', e => {
      const key = e.key.toLowerCase();
      const mod = e.ctrlKey || e.metaKey;

      if (mod && !e.altKey && (key === 'z' || key === 'y')) {
        const activeEl = document.activeElement;
        const inModalOrExternalInput = activeEl && (
          activeEl.closest('#projectManagerModal') ||
          activeEl.closest('#interUnitLinkModal') ||
          activeEl.closest('#calPointsTable') ||
          activeEl.id === 'genealogySearchInput'
        );
        const isUncommittedDeferredInput = activeEl &&
          (activeEl.tagName === 'INPUT' || activeEl.tagName === 'TEXTAREA') &&
          !activeEl.dataset.liveHistory &&
          activeEl.value !== activeEl.defaultValue;

        if (!inModalOrExternalInput && !isUncommittedDeferredInput) {
          if (key === 'z' && !e.shiftKey) {
            e.preventDefault();
            undoProjectEdit();
            return;
          }
          if (key === 'y' || (key === 'z' && e.shiftKey)) {
            e.preventDefault();
            redoProjectEdit();
            return;
          }
        }
      }

      if (mod && e.shiftKey && key === 's') {
        e.preventDefault();
        openProjectManagerModal('saveas');
      } else if (mod && key === 's') {
        e.preventDefault();
        saveAndHotReloadProject();
      } else if (mod && key === 'o') {
        e.preventDefault();
        openProjectManagerModal('open');
      } else if (e.altKey && key === 'n') {
        e.preventDefault();
        openProjectManagerModal('create');
      } else if (e.key === 'Escape') {
        closeProjectManagerModal();
        closeInterUnitLinkModal();
      }
    });

    window.addEventListener('fb:pane-resized', ev => {
      renderDigitalTwin();
      if (latestSCurveProfile && document.getElementById('tab-rt-scurve')?.classList.contains('active')) {
        renderSCurveProfile(latestSCurveProfile);
      }
      if (ev.detail?.final) {
        pollOscilloscopeIfActive(true);
        pollAnalyticsIfActive(true);
        pollLogisticsIfActive(true);
        pollTraceabilityIfActive(true);
      }
    });

    // Authoring & Debugger Toolbar
    document.getElementById('addUnitBtn').addEventListener('click', addNewUnit);
    document.getElementById('addStateBtn').addEventListener('click', addNewStateNode);
    document.getElementById('deleteStateBtn').addEventListener('click', deleteSelectedStateNode);
    document.getElementById('connectEdgeBtn').addEventListener('click', () => {
      connectEdgeMode = !connectEdgeMode;
      edgeSourceStateId = null;
      updateConnectEdgeButton();
      renderFsmGraph();
    });
    document.getElementById('toggleMultiUnitViewBtn')?.addEventListener('click', () => {
      multiUnitView = !multiUnitView;
      const btn = document.getElementById('toggleMultiUnitViewBtn');
      if (btn) {
        btn.textContent = multiUnitView ? '🌐 전체 유닛 보기' : '🔍 선택 유닛만 보기';
        btn.classList.toggle('btn-save', multiUnitView);
      }
      fitFsmCanvas();
      renderFsmGraph();
    });
    document.getElementById('fitFsmCanvasBtn')?.addEventListener('click', () => {
      fitFsmCanvas();
      renderFsmGraph();
    });
    document.getElementById('toggleInspectorDrawerBtn')?.addEventListener('click', () => {
      setInspectorDrawerOpen(!inspectorOpen);
    });

    // Inter-Unit Handshake Link Modal Listeners
    document.getElementById('btnCancelInterUnitModal')?.addEventListener('click', closeInterUnitLinkModal);
    document.getElementById('btnCloseInterUnitModal')?.addEventListener('click', closeInterUnitLinkModal);
    document.getElementById('btnConfirmInterUnitLink')?.addEventListener('click', applyInterUnitHandshakeLink);
    document.getElementById('iuSignalSelect')?.addEventListener('change', syncInterUnitModalSignalFields);
    document.getElementById('iuSrcStateSelect')?.addEventListener('change', syncInterUnitProducerDefault);
    document.getElementById('iuDstStateSelect')?.addEventListener('change', syncInterUnitConsumerNextStates);

    document.getElementById('toggleBpBtn').addEventListener('click', async () => {
      const unit = currentUnit();
      if (!unit || !selectedStateId) return;
      await postJson('/api/debug/breakpoint', { unitId: unit.id, stateId: selectedStateId });
    });

    document.getElementById('toggleStepModeBtn').addEventListener('click', async () => {
      const next = !(telemetry?.singleStepMode);
      await postJson('/api/debug/mode', { singleStep: next });
    });

    document.getElementById('stepUnitBtn').addEventListener('click', async () => {
      const unit = currentUnit();
      if (unit) await postJson('/api/debug/step', { unitId: unit.id });
    });

    document.getElementById('stepAllBtn').addEventListener('click', async () => {
      await postJson('/api/debug/step', { unitId: null });
    });

    // Tab 2 CRUD buttons
    document.getElementById('addIoPointBtn').addEventListener('click', () => FBEquipment.open('io'));
    document.querySelectorAll('[data-eq-open]').forEach(b => b.addEventListener('click', () => FBEquipment.open(b.dataset.eqOpen)));
    document.getElementById('issueBadge').addEventListener('click', () => {
      const first = projectIssues.find(x => x.severity === 'Error');
      if (!first) { gotoTab('tab-equipment'); return; }
      FBEquipment.goToPath(first.path);
      showToast(first.message, 'warn');
    });
    document.getElementById('manualFeedbackToast').addEventListener('click', e => e.currentTarget.classList.add('hidden'));
    document.getElementById('addInterlockBtn').addEventListener('click', addNewInterlockRow);

    // Tab 4 Field Drivers & SECS/GEM
    document.getElementById('addDriverBtn').addEventListener('click', addNewFieldDriver);
    document.querySelectorAll('[data-gem-test]').forEach(btn => {
      btn.addEventListener('click', async () => {
        await postJson('/api/drivers/secsgem', { messageKind: btn.dataset.gemTest });
      });
    });

    // Tab 3 Codegen
    document.getElementById('refreshCodegenBtn').addEventListener('click', refreshCodegen);

    // Faults
    document.querySelectorAll('[data-fault]').forEach(chk => {
      chk.addEventListener('change', async () => {
        await postJson('/api/sim/fault', { faultName: chk.dataset.fault, enabled: chk.checked });
      });
    });

    // SVG Drag, Wire, Pan & Wheel Zoom Listeners
    const svg = document.getElementById('fsmSvg');
    svg.addEventListener('pointerdown', onSvgBackgroundPointerDown);
    svg.addEventListener('wheel', onSvgWheelZoom, { passive: false });
    window.addEventListener('pointermove', onSvgPointerMove);
    window.addEventListener('pointerup', onSvgPointerUp);
  }

  function toSafeProjectSlug(raw) {
    return String(raw || '')
      .trim()
      .toLowerCase()
      .replace(/[^a-z0-9_-]+/g, '-')
      .replace(/-+/g, '-')
      .replace(/^[-_]+|[-_]+$/g, '') || 'custom-equip-01';
  }

  function syncActiveProjectPathChip(source, slug) {
    const chip = document.getElementById('activeProjectPathChip');
    if (!chip || !slug) return;
    const isUser = source === 'project';
    chip.textContent = `${isUser ? 'projects' : 'templates'}/${slug}`;
    chip.classList.toggle('user-proj', isUser);
  }

  async function loadTemplates() {
    try {
      const resp = await fetch('/api/templates');
      const data = await resp.json();
      const sel = document.getElementById('templateSelect');
      if (!sel || !data.templates) return;

      const userItems = data.templates.filter(t => t.source === 'project');
      const tplItems = data.templates.filter(t => t.source !== 'project');

      const renderOpt = t =>
        `<option value="${escapeHtml(t.templateId)}" ${t.isActive || t.templateId === data.activeTemplateId ? 'selected' : ''}>[${escapeHtml(t.domain)}] ${escapeHtml(t.name)} (${escapeHtml(t.slug || t.templateId)})</option>`;

      let html = '';
      if (userItems.length > 0) {
        html += `<optgroup label="📁 내 설비 프로젝트 (projects/)">${userItems.map(renderOpt).join('')}</optgroup>`;
      }
      if (tplItems.length > 0) {
        html += `<optgroup label="📦 표준 레퍼런스 템플릿 (templates/)">${tplItems.map(renderOpt).join('')}</optgroup>`;
      }
      sel.innerHTML = html;

      const activeEntry = data.templates.find(t => t.isActive || t.templateId === data.activeTemplateId);
      if (activeEntry) {
        syncActiveProjectPathChip(activeEntry.source || 'template', activeEntry.slug || activeEntry.templateId);
      }
    } catch {
      // Ignore if template endpoint unavailable
    }
  }

  async function reloadFullStudioWorkspaceAfterProjectSwitch(toastMsg) {
    selectedUnitIndex = 0;
    markDirty(false);
    await loadTemplates();
    await loadProject();
    await loadSnapshots();
    await loadVisionState();
    await refreshCodegen();
    const tbody = document.querySelector('#fatResultsTable tbody');
    if (tbody) tbody.innerHTML = '';
    const fatBox = document.getElementById('fatSummaryBox');
    if (fatBox && project) {
      fatBox.className = 'validation-box';
      fatBox.innerHTML = `<strong>${escapeHtml(project.equipment.name)}</strong> (<span class="mono">${escapeHtml(project.equipment.id)}</span>)을 점검합니다. 오른쪽 위 <strong>[▶ 자동 점검 시작]</strong>을 누르면 가상 설비로 아래 6가지를 차례로 시험합니다 (실제 장비는 움직이지 않습니다).`+FAT_PREVIEW_HTML;
    }
    if (toastMsg) showToast(toastMsg, true);
  }

  async function switchTemplate(templateId) {
    if (!templateId) return;
    if (isDirty && !confirm('저장하지 않은 변경사항이 있습니다. 프로젝트를 전환하시겠습니까?')) {
      await loadTemplates();
      return;
    }
    const res = await postJson('/api/templates/load', { templateId });
    if (res.accepted) {
      await reloadFullStudioWorkspaceAfterProjectSwitch(res.message);
    } else {
      showToast(res.message || '프로젝트 전환 실패', false);
      await loadTemplates();
    }
  }

  function switchProjectManagerTab(tabName) {
    document.querySelectorAll('[data-pm-tab]').forEach(btn => {
      btn.classList.toggle('active', btn.dataset.pmTab === tabName);
    });
    document.getElementById('pmPaneOpen')?.classList.toggle('hidden', tabName !== 'open');
    document.getElementById('pmPaneCreate')?.classList.toggle('hidden', tabName !== 'create');
    document.getElementById('pmPaneSaveAs')?.classList.toggle('hidden', tabName !== 'saveas');
  }

  async function openProjectManagerModal(initialTab = 'open') {
    const modal = document.getElementById('projectManagerModal');
    if (!modal) return;
    switchProjectManagerTab(initialTab);

    if (project) {
      const saveEq = document.getElementById('pmSaveAsEquipId');
      const saveSlug = document.getElementById('pmSaveAsSlug');
      const saveName = document.getElementById('pmSaveAsName');
      const saveDomain = document.getElementById('pmSaveAsDomain');
      if (saveEq) saveEq.value = `${project.equipment.id}_Copy`;
      if (saveSlug) {
        delete saveSlug.dataset.manual;
        saveSlug.value = toSafeProjectSlug(`${project.equipment.id}-copy`);
      }
      if (saveName) saveName.value = `${project.equipment.name} (복제본)`;
      if (saveDomain) saveDomain.value = project.equipment.domain || 'Semiconductor';
    }

    modal.classList.remove('hidden');
    await refreshProjectManagerDirectory();
  }

  function closeProjectManagerModal() {
    document.getElementById('projectManagerModal')?.classList.add('hidden');
  }

  async function refreshProjectManagerDirectory() {
    try {
      const resp = await fetch('/api/projects');
      const data = await resp.json();
      const entries = data.entries || [];

      const activeLbl = document.getElementById('pmCurrentActiveLabel');
      if (activeLbl) {
        activeLbl.innerHTML = `현재 활성 경로: <strong class="mono" style="color:#38bdf8">${escapeHtml(data.relativePath || '')}</strong>${isDirty ? ' <span style="color:#fbbf24;">(● 미저장 편집 있음)</span>' : ''}`;
      }
      syncActiveProjectPathChip(data.activeSource, data.activeSlug);

      // Populate Starter Mode dropdown for Create tab
      const starterSel = document.getElementById('pmCreateStarterMode');
      if (starterSel) {
        const prevVal = starterSel.value || 'clean';
        const cloneOpts = entries.map(e =>
          `<option value="${escapeHtml(e.projectKey)}">${e.source === 'project' ? '📁 내 프로젝트 복사' : '📦 표준 템플릿'}: ${escapeHtml(e.name)} [${escapeHtml(e.domain)}]</option>`
        ).join('');
        knownProjectSlugs = new Set(entries.map(e => String(e.slug || '').toLowerCase()));
        starterSel.innerHTML = `
          <option value="clean">✨ 빈 기본 설비 (축 2개 · 실린더 1개 · 안전 인터락 · 유닛 1개)</option>
          <option value="current">📋 지금 열린 설비 복사 (${escapeHtml(project?.equipment?.name || 'Current')})</option>
          ${cloneOpts}
        `;
        if ([...starterSel.options].some(o => o.value === prevVal)) {
          starterSel.value = prevVal;
        }
      }

      // Render project & template cards
      const listEl = document.getElementById('pmProjectListContainer');
      if (!listEl) return;
      if (entries.length === 0) {
        listEl.innerHTML = '<div style="padding:14px;color:#94a3b8;text-align:center;">저장된 프로젝트가 없습니다.</div>';
        return;
      }

      listEl.innerHTML = entries.map(e => {
        const isUser = e.source === 'project';
        const dtStr = e.lastModifiedUtc ? new Date(e.lastModifiedUtc).toLocaleString('ko-KR') : '-';
        const kb = ((e.fileSizeBytes || 0) / 1024).toFixed(1);
        return `
          <div class="pm-project-item ${e.isActive ? 'active' : ''}">
            <div style="min-width:0;flex:1;">
              <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">
                <span class="pm-src-badge ${isUser ? 'project' : 'template'}">${isUser ? '📁 내 프로젝트' : '📦 표준 템플릿'}</span>
                <strong style="font-size:13px;color:#f8fafc;">${escapeHtml(e.name)}</strong>
                <span class="mono" style="font-size:11px;color:#38bdf8;">${escapeHtml(e.equipmentId)}</span>
                ${e.isActive ? '<span class="badge-ok mono" style="font-size:10px;padding:1px 6px;">현재 열림</span>' : ''}
              </div>
              <div class="mono" style="font-size:11px;color:#94a3b8;margin-top:3px;">
                경로: ${isUser ? 'projects' : 'templates'}/${escapeHtml(e.slug)}/project.json · 도메인: ${escapeHtml(e.domain)} · 유닛 ${e.unitCount} · 축 ${e.axisCount} · I/O ${e.ioCount} · ${kb} KB · 수정 ${escapeHtml(dtStr)}
              </div>
            </div>
            <div style="display:flex;gap:5px;flex-shrink:0;">
              <button class="btn btn-sm ${e.isActive ? 'btn-reset' : 'btn-start'}" data-pm-open="${escapeHtml(e.projectKey)}">📂 열기</button>
              <button class="btn btn-sm" data-pm-export="${escapeHtml(e.projectKey)}" title="PC로 JSON 파일 다운로드">⬇️ 내보내기</button>
              ${isUser ? `<button class="btn btn-sm btn-danger-outline" data-pm-delete="${escapeHtml(e.slug)}" title="서버 워크스페이스에서 삭제">🗑️</button>` : ''}
            </div>
          </div>
        `;
      }).join('');
    } catch (err) {
      console.error('Failed to refresh project list', err);
    }
  }

  async function openServerProjectEntry(projectKey) {
    if (!projectKey) return;
    if (isDirty && !confirm('현재 프로젝트에 저장하지 않은 변경사항이 있습니다. 저장하지 않고 다른 프로젝트를 여시겠습니까?')) {
      return;
    }
    const res = await postJson('/api/projects/open', { projectKey });
    if (res.accepted) {
      closeProjectManagerModal();
      await reloadFullStudioWorkspaceAfterProjectSwitch(res.message);
    } else {
      showToast(res.message || '프로젝트 열기 실패', false);
    }
  }

  async function createNewEquipmentProject() {
    if (isDirty && !confirm('현재 프로젝트에 저장하지 않은 변경사항이 있습니다. 계속해서 새 프로젝트를 생성하시겠습니까?')) {
      return;
    }
    const starterMode = document.getElementById('pmCreateStarterMode')?.value || 'clean';
    const overwriteChecked = !!document.getElementById('pmCreateOverwrite')?.checked;
    let equipmentId = document.getElementById('pmCreateEquipId')?.value?.trim() || 'NewEquip_Cell01';
    let slug = document.getElementById('pmCreateSlug')?.value?.trim() || toSafeProjectSlug(equipmentId);
    // 같은 폴더가 이미 있으면(기본값 그대로 두 번 만든 경우 등) 번호를 붙여 피한다
    if (!overwriteChecked && knownProjectSlugs.has(slug.toLowerCase())) {
      const baseSlug = slug, baseId = equipmentId;
      let n = 2;
      while (knownProjectSlugs.has(`${baseSlug}-${n}`.toLowerCase())) n++;
      slug = `${baseSlug}-${n}`;
      equipmentId = `${baseId}_${n}`;
    }
    const name = document.getElementById('pmCreateName')?.value?.trim() || '신규 자동화 설비 프로젝트';
    const domain = document.getElementById('pmCreateDomain')?.value || 'Semiconductor';
    const fastScanCycleMs = parseInt(document.getElementById('pmCreateFastMs')?.value || '2', 10);
    const sequenceScanCycleMs = parseInt(document.getElementById('pmCreateSeqMs')?.value || '10', 10);
    const overwrite = !!document.getElementById('pmCreateOverwrite')?.checked;

    const res = await postJson('/api/projects/create', {
      slug,
      equipmentId,
      name,
      domain,
      starterMode,
      fastScanCycleMs,
      sequenceScanCycleMs,
      overwrite
    });

    if (res.accepted) {
      closeProjectManagerModal();
      await reloadFullStudioWorkspaceAfterProjectSwitch(res.message);
    } else {
      showToast(res.message || '새 프로젝트 생성에 실패했습니다.', false);
    }
  }

  async function saveCurrentProjectAs() {
    if (!project) return;
    const equipmentId = document.getElementById('pmSaveAsEquipId')?.value?.trim() || project.equipment.id;
    const slug = document.getElementById('pmSaveAsSlug')?.value?.trim() || toSafeProjectSlug(equipmentId);
    const name = document.getElementById('pmSaveAsName')?.value?.trim() || project.equipment.name;
    const domain = document.getElementById('pmSaveAsDomain')?.value || project.equipment.domain;
    const overwrite = !!document.getElementById('pmSaveAsOverwrite')?.checked;

    const res = await postJson('/api/projects/save-as', {
      slug,
      equipmentId,
      name,
      domain,
      overwrite,
      project
    });

    if (res.accepted) {
      closeProjectManagerModal();
      await reloadFullStudioWorkspaceAfterProjectSwitch(res.message);
    } else {
      showToast(res.message || '다른 이름으로 저장 실패', false);
    }
  }

  function downloadCurrentProjectJson() {
    if (!project) return;
    const json = JSON.stringify(project, null, 2);
    const blob = new Blob([json], { type: 'application/json;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const safeId = (project.equipment?.id || 'EquipmentProject').replace(/[^a-zA-Z0-9_-]/g, '_');
    const a = document.createElement('a');
    a.href = url;
    a.download = `${safeId}.fbproj.json`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
    showToast(`로컬 PC 파일 다운로드 완료: ${safeId}.fbproj.json`, true);
  }

  async function importLocalProjectFile(file) {
    if (!file) return;
    if (isDirty && !confirm('현재 프로젝트에 저장하지 않은 변경사항이 있습니다. 선택한 로컬 파일을 열어 덮어쓰시겠습니까?')) {
      return;
    }
    try {
      const text = await file.text();
      const parsed = JSON.parse(text);
      if (!parsed || !parsed.equipment || !Array.isArray(parsed.units)) {
        showToast('유효한 FactoryBuilder 설비 프로젝트 JSON 형식이 아닙니다 (equipment 및 units 필드 필요).', false);
        return;
      }
      const baseSlug = toSafeProjectSlug(file.name.replace(/\.fbproj\.json$/i, '').replace(/\.json$/i, '') || parsed.equipment.id);
      const res = await postJson('/api/projects/import', {
        slug: baseSlug,
        overwrite: false,
        project: parsed
      });
      if (res.accepted) {
        closeProjectManagerModal();
        await reloadFullStudioWorkspaceAfterProjectSwitch(res.message);
      } else {
        showToast(res.message || '로컬 프로젝트 파일 가져오기 실패', false);
      }
    } catch (err) {
      showToast(`JSON 파일 파싱 오류: ${err.message || err}`, false);
    }
  }

  async function deleteServerProjectEntry(slug) {
    if (!slug) return;
    if (!confirm(`사용자 프로젝트 'projects/${slug}'를 영구 삭제하시겠습니까?\n(표준 템플릿은 보호되며 삭제되지 않습니다.)`)) {
      return;
    }
    const headers = { 'X-FB-Role': studioRole };
    if (studioToken) headers['X-FB-Token'] = studioToken;
    const resp = await fetch(`/api/projects/${encodeURIComponent(slug)}`, { method: 'DELETE', headers });
    const data = await resp.json();
    if (resp.ok && data.accepted) {
      showToast(data.message, true);
      if (data.project) {
        await reloadFullStudioWorkspaceAfterProjectSwitch();
      } else {
        await loadTemplates();
      }
      await refreshProjectManagerDirectory();
    } else {
      showToast(data.message || '프로젝트 삭제 실패', false);
    }
  }

  async function runFatQualificationSuite() {
    const btn = document.getElementById('runFatSuiteBtn');
    const summary = document.getElementById('fatSummaryBox');
    const tbody = document.querySelector('#fatResultsTable tbody');
    if (!btn || !summary || !tbody) return;

    btn.disabled = true;
    btn.textContent = '⏳ 점검 중…';
    summary.className = 'validation-box';
    summary.textContent = '격리된 SIL 가상 플랜트 샌드박스에서 6대 FAT 시나리오를 고속 실행 중입니다...';

    try {
      const rep = await postJson('/api/scenarios/run', {});
      const passCount = rep.results.filter(r => r.passed).length;
      summary.className = `validation-box ${rep.allPassed ? 'valid' : 'invalid'}`;
      summary.innerHTML = `
        <strong>[${rep.allPassed ? 'PASS — QUALIFIED FOR FAB DELIVERY' : 'FAIL — ACTION REQUIRED'}]</strong>
        설비: <span class="mono">${escapeHtml(rep.equipmentId)}</span> (${escapeHtml(rep.equipmentName)})
        | 통과: <strong>${passCount} / ${rep.results.length}</strong> 시나리오
        | 총 소요 시간: <span class="mono">${rep.totalDurationMs.toFixed(1)} ms</span>
      `;

      tbody.innerHTML = rep.results.map(r => `
        <tr>
          <td class="mono" style="font-weight:700;color:#38bdf8">${escapeHtml(r.scenarioId)}</td>
          <td><strong>${escapeHtml(r.name)}</strong></td>
          <td><span class="verdict-pill ${r.passed ? 'verdict-pass' : 'verdict-fail'}">${r.passed ? '✓ 통과' : '✗ 실패'}</span></td>
          <td class="mono">${r.durationMs.toFixed(2)} ms</td>
          <td class="mono" style="color:#cbd5e1">${escapeHtml(r.detail)}</td>
        </tr>
      `).join('');
    } finally {
      btn.disabled = false;
      btn.textContent = '▶ 자동 점검 시작';
    }
  }

  async function saveAndHotReloadProject(overwrite = false) {
    if (!project) return;
    const headers = { 'Content-Type': 'application/json', 'X-FB-Role': studioRole };
    if (studioToken) headers['X-FB-Token'] = studioToken;
    if (projectRevision && !overwrite) headers['X-FB-Base-Revision'] = projectRevision;
    let resp, data;
    try {
      resp = await fetch('/api/project', { method: 'PUT', headers, body: JSON.stringify(project) });
      data = await resp.json();
    } catch (e) {
      showToast(`저장하지 못했습니다. 서버에 연결할 수 없습니다 (${e.message}). 이 창을 닫지 말고 연결이 돌아오면 다시 저장하세요.`, false);
      return;
    }
    if (data.conflict) {
      if (confirm(`${data.message}\n\n[확인] 지금 화면의 내용으로 덮어쓰기\n[취소] 저장하지 않기 (편집한 내용은 화면에 그대로 남습니다)`)) return saveAndHotReloadProject(true);
      showToast('저장하지 않았습니다. 다른 곳에서 저장한 내용을 보려면 [다른 이름 저장]으로 지금 내용을 남긴 뒤 새로고침하세요.', 'warn');
      return;
    }
    if (resp.ok && data.accepted) {
      projectRevision = data.projectRevision || '';
      markSavedBaseline();
      const gaps = [...findSequenceGaps().entries()];
      if (gaps.length) {
        const names = gaps.slice(0, 4).map(([k, kind]) => `${k.split('::')[1]}(${kind === 'unreachable' ? '연결 없음' : '다음 없음'})`).join(', ');
        showToast(`${data.message} · ⚠ 확인 필요: ${names}${gaps.length > 4 ? ` 외 ${gaps.length - 4}개` : ''} — 그림에서 ⚠ 표시된 스텝을 확인하세요`, 'warn');
      } else {
        showToast(data.message, true);
      }
      await loadTemplates();
      await refreshCodegen();
    } else {
      showToast(`저장하지 않았습니다. ${data.message || '프로젝트에 오류가 있습니다.'}`, false);
      FBEquipment.projectChanged(0);
    }
  }

  async function loadProject() {
    const resp = await fetch('/api/project');
    project = await resp.json();
    projectRevision = resp.headers.get('X-FB-Revision') || '';
    foreignRevision = '';
    project.handshakeSignals = project.handshakeSignals || [];

    selectedStateId = currentUnit()?.states?.[0]?.id || null;
    svgViewBox.initialized = false;
    fitFsmCanvas();
    renderProjectPanels();
    FBEquipment.render();
    FBEquipment.projectChanged(0);
    resetHistoryBaseline('프로젝트 초기 로드');
  }

  // =========================================================================
  // Multi-Unit Swimlane Topology, Drag-and-Drop Wiring & Side Node Inspector
  // =========================================================================
  function setInspectorDrawerOpen(open) {
    inspectorOpen = !!open;
    const drawer = document.getElementById('nodeInspector');
    const btn = document.getElementById('toggleInspectorDrawerBtn');
    drawer?.classList.toggle('collapsed', !inspectorOpen);
    if (btn) {
      btn.textContent = inspectorOpen ? '📋 편집창 닫기' : '📋 편집창 열기';
      btn.classList.toggle('btn-reset', inspectorOpen);
    }
  }

  function computeUnitSwimlanes() {
    if (!project?.units?.length) {
      return { lanes: [], totalW: 1200, totalH: 680 };
    }
    if (!multiUnitView) {
      const u = currentUnit();
      if (!u) return { lanes: [], totalW: 1120, totalH: 680 };
      const maxX = Math.max(880, ...u.states.map(s => (s.position?.x || 40) + NODE_W + 60));
      const maxY = Math.max(620, ...u.states.map(s => (s.position?.y || 40) + NODE_H + 60));
      return {
        lanes: [{
          unitIdx: selectedUnitIndex,
          unit: u,
          x: 0,
          y: 0,
          contentOffsetX: 0,
          contentOffsetY: 0,
          w: maxX,
          h: maxY
        }],
        totalW: maxX,
        totalH: maxY
      };
    }

    const lanes = [];
    let cursorX = 24;
    let maxTotalH = 680;
    const laneTopY = 44;
    const headerH = 38;
    const padX = 26;
    const padBottom = 36;
    const interLaneGap = 86;

    project.units.forEach((u, idx) => {
      const maxNodeRight = u.states.length
        ? Math.max(...u.states.map(s => (s.position?.x || 40) + NODE_W))
        : 300;
      const maxNodeBottom = u.states.length
        ? Math.max(...u.states.map(s => (s.position?.y || 40) + NODE_H))
        : 240;

      const laneW = Math.max(340, maxNodeRight + padX * 2);
      const laneH = Math.max(540, headerH + maxNodeBottom + padBottom);
      lanes.push({
        unitIdx: idx,
        unit: u,
        x: cursorX,
        y: laneTopY,
        contentOffsetX: cursorX + padX - 20,
        contentOffsetY: laneTopY + headerH,
        w: laneW,
        h: laneH
      });
      cursorX += laneW + interLaneGap;
      maxTotalH = Math.max(maxTotalH, laneTopY + laneH + 28);
    });

    const contentW = cursorX - interLaneGap + 28;
    const contentH = Math.max(...lanes.map(l => l.y + l.h)) + 28;
    return {
      lanes,
      totalW: Math.max(1280, contentW),
      totalH: maxTotalH,
      contentW,
      contentH
    };
  }

  function fitFsmCanvas() {
    const layout = computeUnitSwimlanes();
    // 실제 그림 크기에 맞춘다 (예전에는 최소 1280×680 기준이라 유닛이 적으면 그림이 작게 보였다).
    // 위쪽 안내 문구가 그림을 가리지 않도록 위 여백을 둔다.
    const topPad = 70;
    const w = layout.contentW || layout.totalW;
    const h = (layout.contentH || layout.totalH) + topPad;
    svgViewBox = {
      x: 0,
      y: -topPad,
      w,
      h,
      initialized: true
    };
    const svg = document.getElementById('fsmSvg');
    if (svg) {
      svg.setAttribute('viewBox', `${svgViewBox.x} ${svgViewBox.y} ${svgViewBox.w} ${svgViewBox.h}`);
    }
  }

  function collectInterUnitHandshakeLinks() {
    if (!project?.units?.length) return [];
    const signals = project.handshakeSignals || [];
    const liveMap = new Map((telemetry?.handshakeSignals || []).map(s => [s.id, !!s.value]));
    const links = [];

    signals.forEach(sig => {
      const sigId = sig.id;
      const escapedSig = sigId.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
      const wordRe = new RegExp(`\\b${escapedSig}\\b`);

      const producers = [];
      project.units.forEach((u, uIdx) => {
        u.states.forEach(st => {
          if (st.action?.command === 'SetSignal' && st.action?.target === sigId) {
            const argStr = String(st.action.argument ?? 'true').trim().toLowerCase();
            const setsTrue = argStr === 'true' || argStr === '1';
            producers.push({ unitIdx: uIdx, unitId: u.id, stateId: st.id, setsTrue });
          }
        });
      });

      // Prefer primary asserting ('true') producers when displaying trigger flow; fallback to all if only 'false' exists
      const activeProducers = producers.some(p => p.setsTrue)
        ? producers.filter(p => p.setsTrue)
        : producers;

      project.units.forEach((cu, cuIdx) => {
        cu.states.forEach(cst => {
          (cst.transitions || []).forEach((tr, trIdx) => {
            const cond = tr.condition || '';
            if (!wordRe.test(cond)) return;

            activeProducers.forEach(prod => {
              if (prod.unitIdx === cuIdx) return;
              // Match polarity: if producer sets true(1), ignore consumer reset checks like `sig == 0` or `!sig`
              const checksZero = new RegExp(`!\\s*${escapedSig}\\b|\\b${escapedSig}\\s*==\\s*(0|false)\\b`).test(cond);
              if (prod.setsTrue && checksZero) return;
              if (!prod.setsTrue && !checksZero) return;

              links.push({
                signalId: sigId,
                description: sig.description || '',
                liveOn: liveMap.get(sigId) ?? !!sig.initialValue,
                srcUnitIdx: prod.unitIdx,
                srcUnitId: prod.unitId,
                srcStateId: prod.stateId,
                dstUnitIdx: cuIdx,
                dstUnitId: cu.id,
                dstStateId: cst.id,
                dstTransitionIdx: trIdx,
                setsTrue: prod.setsTrue
              });
            });
          });
        });
      });
    });

    return links;
  }

  function renderUnitStrip() {
    const strip = document.getElementById('unitSelectorStrip');
    if (!project) return;

    strip.innerHTML = project.units.map((u, idx) => {
      const liveU = telemetry?.units?.find(tu => tu.unitId === u.id);
      const activeText = liveU ? `${liveU.activeStateId} (${liveU.stepElapsedMs}ms)` : u.initialStateId;
      const pausedBadge = liveU?.isStepPaused ? `<span class="paused-tag">PAUSED</span>` : '';
      return `
        <div class="unit-pill ${idx === selectedUnitIndex ? 'selected' : ''}" data-unit-idx="${idx}">
          <div class="unit-pill-top">
            <span>${escapeHtml(u.id)}</span>
            ${pausedBadge}
          </div>
          <div class="unit-pill-sub">${escapeHtml(activeText)}</div>
          <span class="unit-drag-port" data-unit-drag-port="${idx}" title="이 아이콘을 다른 유닛 카드로 드래그 앤 드롭하면 유닛 간 핸드셰이크가 연결됩니다">🔗</span>
        </div>
      `;
    }).join('');

    strip.querySelectorAll('[data-unit-idx]').forEach(el => {
      el.addEventListener('click', ev => {
        if (ev.target.closest('[data-unit-drag-port]')) return;
        selectedUnitIndex = parseInt(el.dataset.unitIdx, 10);
        const u = currentUnit();
        selectedStateId = u?.states?.[0]?.id || null;
        edgeSourceStateId = null;
        if (!multiUnitView) fitFsmCanvas();
        renderUnitStrip();
        renderFsmGraph();
        renderNodeInspector();
      });
    });

    strip.querySelectorAll('[data-unit-drag-port]').forEach(portEl => {
      portEl.addEventListener('pointerdown', ev => {
        ev.preventDefault();
        ev.stopPropagation();
        const srcIdx = parseInt(portEl.dataset.unitDragPort, 10);
        const srcUnit = project.units[srcIdx];
        if (!srcUnit) return;
        const defaultSrcState = srcUnit.states[srcUnit.states.length - 1]?.id || srcUnit.initialStateId;
        const p = svgPointFromClient(ev.clientX, ev.clientY);
        wireDragCtx = {
          fromUnitPill: true,
          srcUnitIdx: srcIdx,
          srcStateId: defaultSrcState,
          startX: p.x,
          startY: p.y,
          curX: p.x,
          curY: p.y,
          hoverTarget: null
        };
        showToast(`🔗 [${srcUnit.id}]에서 연결할 도착 유닛 카드 또는 상태 노드 위로 드래그하여 놓으십시오.`, true);
      });
    });
  }

  function addNewUnit() {
    const unitId = prompt('새 공정 유닛 ID (영문/숫자/언더스코어):', FBEquipment.uniqueId(project.units, `AuxUnit_0${project.units.length + 1}`))?.trim();
    if (!unitId) return;
    if (project.units.some(u => FBRefs.same(u.id, unitId))) { showToast(`'${unitId}' 유닛은 이미 있습니다.`, false); return; }
    const unitName = prompt('유닛 설명:', '보조 공정 유닛') || unitId;
    const initId = 'S00_Idle';

    project.units.push({
      id: unitId.trim(),
      name: unitName.trim(),
      initialStateId: initId,
      states: [
        {
          id: initId,
          name: '초기 대기 상태',
          nodeType: 'Initial',
          position: { x: 40, y: 36 },
          action: { command: 'None', target: '', argument: '', scriptPreview: '' },
          timeoutMs: 0,
          timeoutAlarmCode: 0,
          transitions: []
        }
      ]
    });
    selectedUnitIndex = project.units.length - 1;
    selectedStateId = initId;
    markDirty(true, `유닛 추가 (${unitId.trim()})`);
    fitFsmCanvas();
    renderUnitStrip();
    renderFsmGraph();
    renderNodeInspector();
  }

  function updateConnectEdgeButton() {
    const btn = document.getElementById('connectEdgeBtn');
    btn.textContent = connectEdgeMode
      ? (edgeSourceStateId ? `다음 스텝을 클릭하세요 (${edgeSourceStateId} → ?)` : '먼저 출발 스텝을 클릭하세요…')
      : '→ 연결선 그리기';
    btn.classList.toggle('btn-active-mode', connectEdgeMode);
  }

  function addNewStateNode() {
    const unit = currentUnit();
    if (!unit) return;
    let nextNum = unit.states.length * 10;
    let newId = `S${nextNum}_Step`;
    while (unit.states.some(s => s.id === newId)) {
      nextNum += 5;
      newId = `S${nextNum}_Step`;
    }
    const maxY = unit.states.length
      ? Math.max(...unit.states.map(s => s.position?.y || 40))
      : 0;
    unit.states.push({
      id: newId,
      name: '신규 동작 스텝',
      nodeType: 'Action',
      position: { x: 50, y: Math.min(620, maxY + 105) },
      action: { command: 'None', target: '', argument: '', scriptPreview: '' },
      timeoutMs: 2000,
      // 이 프로젝트에 있는 알람만 쓴다 (앞 스텝이 쓰는 알람 우선)
      timeoutAlarmCode: [...unit.states].reverse().find(s => s.timeoutAlarmCode)?.timeoutAlarmCode || project.alarms?.find(a => a.severity === 'Heavy')?.code || 0,
      transitions: []
    });
    selectedStateId = newId;
    setInspectorDrawerOpen(true);
    markDirty(true, `상태 노드 추가 (${newId})`);
    fitFsmCanvas();
    renderFsmGraph();
    renderNodeInspector();
  }

  function duplicateSelectedState() {
    const unit = currentUnit();
    const src = unit?.states.find(s => s.id === selectedStateId);
    if (!src) return;
    const copy = JSON.parse(JSON.stringify(src));
    copy.id = FBEquipment.uniqueId(unit.states, `${src.id}_Copy`);
    copy.name = `${src.name} (복제)`;
    copy.position = { x: (src.position?.x || 40) + 40, y: (src.position?.y || 40) + 60 };
    if (copy.nodeType === 'Initial') copy.nodeType = (copy.action?.command || 'None') === 'None' ? 'Wait' : 'Action';
    unit.states.splice(unit.states.indexOf(src) + 1, 0, copy);
    selectedStateId = copy.id;
    markDirty(true, `스텝 복제 (${src.id} → ${copy.id})`);
    fitFsmCanvas();
    renderUnitStrip();
    renderFsmGraph();
    renderNodeInspector();
  }

  function gotoState(unitIdx, stateId) {
    selectedUnitIndex = Math.min(Math.max(0, unitIdx), project.units.length - 1);
    selectedStateId = stateId;
    gotoTab('tab-twin');
    setInspectorDrawerOpen(true);
    fitFsmCanvas();
    renderUnitStrip();
    renderFsmGraph();
    renderNodeInspector();
  }

  // 다른 화면에서 설비 구성을 바꾼 뒤, 그 내용을 쓰는 화면을 모두 다시 그린다
  function renderProjectPanels() {
    document.getElementById('equipTitle').textContent = `${project.equipment.id} — ${project.equipment.name} [${project.equipment.domain}]`;
    const rcpSel = document.getElementById('recipeSelect');
    const prev = telemetry?.activeRecipeId || rcpSel.value;
    rcpSel.innerHTML = project.recipes.map(r => `<option value="${escapeHtml(r.id)}">${escapeHtml(r.id)} (${escapeHtml(r.name)})</option>`).join('');
    if (project.recipes.some(r => r.id === prev)) rcpSel.value = prev;
    if (!currentUnit()?.states.some(s => s.id === selectedStateId)) selectedStateId = currentUnit()?.states[0]?.id || null;
    renderUnitStrip();
    renderFsmGraph();
    renderNodeInspector();
    renderHalConfiguration();
    renderRecipeEditor();
    renderInterlockTable();
    renderFieldDriversConfig();
    renderRealIoMapping();
  }

  function deleteSelectedStateNode() {
    const unit = currentUnit();
    if (!unit || !selectedStateId) return;
    if (selectedStateId === unit.initialStateId) {
      showToast('시작 스텝은 삭제할 수 없습니다. 다른 스텝을 [시작 스텝]으로 정한 뒤 지우세요.', false);
      return;
    }
    const deletedId = selectedStateId;
    unit.states = unit.states.filter(s => s.id !== selectedStateId);
    unit.states.forEach(s => {
      s.transitions = s.transitions.filter(t => t.toStateId !== selectedStateId);
    });
    selectedStateId = unit.states[0]?.id || null;
    markDirty(true, `상태 노드 삭제 (${deletedId})`);
    renderFsmGraph();
    renderNodeInspector();
  }

  function intersectNodeBox(cx, cy, tx, ty, hw, hh) {
    const vx = tx - cx;
    const vy = ty - cy;
    if (Math.abs(vx) < 1e-4 && Math.abs(vy) < 1e-4) return { x: cx + hw, y: cy };
    const scaleX = Math.abs(vx) > 1e-4 ? hw / Math.abs(vx) : Infinity;
    const scaleY = Math.abs(vy) > 1e-4 ? hh / Math.abs(vy) : Infinity;
    const t = Math.min(scaleX, scaleY);
    const hitSide = scaleX <= scaleY;
    const portPad = hitSide && Math.abs(vy * t) < 14 ? 8 : 0;
    const tAdj = hitSide && portPad > 0 ? (hw + portPad) / Math.abs(vx) : t;
    return { x: cx + vx * tAdj, y: cy + vy * tAdj };
  }

  function evalQuadBezier(p0, p1, p2, t) {
    const mt = 1 - t;
    const x = mt * mt * p0.x + 2 * mt * t * p1.x + t * t * p2.x;
    const y = mt * mt * p0.y + 2 * mt * t * p1.y + t * t * p2.y;
    const dx = 2 * mt * (p1.x - p0.x) + 2 * t * (p2.x - p1.x);
    const dy = 2 * mt * (p1.y - p0.y) + 2 * t * (p2.y - p1.y);
    const deg = (Math.atan2(dy, dx) * 180) / Math.PI;
    return { x, y, deg };
  }

  function evalCubicBezier(x1, y1, cx1, cy1, cx2, cy2, x2, y2, t) {
    const mt = 1 - t;
    const x = mt * mt * mt * x1 + 3 * mt * mt * t * cx1 + 3 * mt * t * t * cx2 + t * t * t * x2;
    const y = mt * mt * mt * y1 + 3 * mt * mt * t * cy1 + 3 * mt * t * t * cy2 + t * t * t * y2;
    const dx = 3 * mt * mt * (cx1 - x1) + 6 * mt * t * (cx2 - cx1) + 3 * t * t * (x2 - cx2);
    const dy = 3 * mt * mt * (cy1 - y1) + 6 * mt * t * (cy2 - cy1) + 3 * t * t * (y2 - cy2);
    const deg = (Math.atan2(dy, dx) * 180) / Math.PI;
    return { x, y, deg };
  }

  function renderFsmGraph() {
    const svg = document.getElementById('fsmSvg');
    if (!svg || !project?.units?.length) {
      if (svg) svg.innerHTML = '';
      return;
    }

    const layout = computeUnitSwimlanes();
    const seqGaps = findSequenceGaps();
    if (!svgViewBox.initialized) {
      fitFsmCanvas();
    }
    svg.setAttribute('viewBox', `${svgViewBox.x} ${svgViewBox.y} ${svgViewBox.w} ${svgViewBox.h}`);

    const defs = `
      <defs>
        <marker id="arrow" viewBox="0 0 12 12" refX="10" refY="6" markerWidth="7.5" markerHeight="7.5" orient="auto">
          <path d="M 0 1.5 L 11 6 L 0 10.5 L 2.6 6 z" fill="#7da2e0" />
        </marker>
        <marker id="arrowActive" viewBox="0 0 12 12" refX="10" refY="6" markerWidth="8" markerHeight="8" orient="auto">
          <path d="M 0 1.2 L 11.5 6 L 0 10.8 L 2.8 6 z" fill="#38bdf8" />
        </marker>
        <marker id="arrowReturn" viewBox="0 0 12 12" refX="10" refY="6" markerWidth="7.5" markerHeight="7.5" orient="auto">
          <path d="M 0 1.5 L 11 6 L 0 10.5 L 2.6 6 z" fill="#2dd4bf" />
        </marker>
        <marker id="arrowInter" viewBox="0 0 12 12" refX="10" refY="6" markerWidth="8" markerHeight="8" orient="auto">
          <path d="M 0 1.2 L 11.5 6 L 0 10.8 L 2.8 6 z" fill="#c084fc" />
        </marker>
        <marker id="arrowInterLive" viewBox="0 0 12 12" refX="10" refY="6" markerWidth="8.5" markerHeight="8.5" orient="auto">
          <path d="M 0 1.2 L 11.5 6 L 0 10.8 L 2.8 6 z" fill="#f0abfc" />
        </marker>
        <marker id="arrowRubberIntra" viewBox="0 0 12 12" refX="10" refY="6" markerWidth="8" markerHeight="8" orient="auto">
          <path d="M 0 1.2 L 11.5 6 L 0 10.8 L 2.8 6 z" fill="#38bdf8" />
        </marker>
      </defs>`;

    let swimlanesHtml = '';
    let intraEdgeLinesHtml = '';
    let intraEdgeHeadsHtml = '';
    let nodesHtml = '';
    const nodeWorldCoords = new Map(); // key `${unitIdx}::${stateId}` -> { x, y }

    for (const lane of layout.lanes) {
      const u = lane.unit;
      const uIdx = lane.unitIdx;
      const liveUnit = telemetry?.units?.find(tu => tu.unitId === u.id);
      const bpSet = new Set(liveUnit?.breakpoints || []);
      const stateMap = new Map(u.states.map(s => [s.id, s]));

      if (multiUnitView) {
        const isSelLane = uIdx === selectedUnitIndex;
        const isDropLane = wireDragCtx?.hoverTarget?.kind === 'lane' && wireDragCtx.hoverTarget.unitIdx === uIdx;
        const liveStepTxt = liveUnit ? `▶ ${liveUnit.activeStateId}` : `초기: ${u.initialStateId}`;
        swimlanesHtml += `
          <g class="unit-swimlane" data-lane-unit-idx="${uIdx}">
            <rect class="unit-lane-box ${isSelLane ? 'selected-lane' : ''} ${isDropLane ? 'drop-lane' : ''}"
                  x="${lane.x}" y="${lane.y}" width="${lane.w}" height="${lane.h}" data-lane-unit-idx="${uIdx}" />
            <rect class="unit-lane-header" x="${lane.x}" y="${lane.y}" width="${lane.w}" height="34" data-lane-header-idx="${uIdx}" />
            <text class="unit-lane-title" x="${lane.x + 12}" y="${lane.y + 22}">[${uIdx + 1}] ${escapeHtml(u.id)} — ${escapeHtml(u.name)}</text>
            <text class="unit-lane-sub" x="${lane.x + lane.w - 12}" y="${lane.y + 22}" text-anchor="end">${escapeHtml(liveStepTxt)}</text>
          </g>
        `;
      }

      for (const st of u.states) {
        const wx = lane.contentOffsetX + (st.position?.x || 40);
        const wy = lane.contentOffsetY + (st.position?.y || 40);
        nodeWorldCoords.set(`${uIdx}::${st.id}`, { x: wx, y: wy });
      }

      for (const st of u.states) {
        const srcCoord = nodeWorldCoords.get(`${uIdx}::${st.id}`);
        const scx = srcCoord.x + NODE_W / 2;
        const scy = srcCoord.y + NODE_H / 2;
        const isActiveSrc = liveUnit?.activeStateId === st.id || (uIdx === selectedUnitIndex && st.id === selectedStateId);

        for (const tr of st.transitions) {
          const dst = stateMap.get(tr.toStateId);
          if (!dst) continue;
          const dstCoord = nodeWorldCoords.get(`${uIdx}::${dst.id}`);
          const dcx = dstCoord.x + NODE_W / 2;
          const dcy = dstCoord.y + NODE_H / 2;

          const hasReverse = st.id !== dst.id && (dst.transitions || []).some(rt => rt.toStateId === st.id);
          const isReturnLoop = st.id !== dst.id && (
            dst.id === u.initialStateId ||
            st.nodeType === 'CycleComplete' ||
            (dcy < scy - 95 && Math.abs(dcx - scx) < 85)
          );

          const vx = dcx - scx;
          const vy = dcy - scy;
          const dist = Math.hypot(vx, vy) || 1;
          const nx = -vy / dist;
          const ny = vx / dist;

          let ctrlX = (scx + dcx) * 0.5;
          let ctrlY = (scy + dcy) * 0.5;

          if (st.id === dst.id) {
            ctrlX = scx + NODE_W * 0.65;
            ctrlY = scy - NODE_H * 1.1;
          } else if (isReturnLoop && Math.abs(dcx - scx) < 90) {
            // Bow vertical cycle-return loop out around the right side so it never cuts across intermediate stacked nodes
            ctrlX = Math.max(scx, dcx) + NODE_W * 0.78;
            ctrlY = (scy + dcy) * 0.5;
          } else if (hasReverse) {
            ctrlX += nx * 24;
            ctrlY += ny * 24;
          } else {
            ctrlX += nx * 10;
            ctrlY += ny * 10;
          }

          const pStart = intersectNodeBox(scx, scy, ctrlX, ctrlY, NODE_W / 2 + 2, NODE_H / 2 + 2);
          const pEnd = intersectNodeBox(dcx, dcy, ctrlX, ctrlY, NODE_W / 2 + 4, NODE_H / 2 + 4);
          const pCtrl = { x: ctrlX, y: ctrlY };

          const edgeCls = isActiveSrc
            ? 'fsm-edge active-flow'
            : (isReturnLoop ? 'fsm-edge return-loop' : 'fsm-edge');
          const markerId = isActiveSrc ? 'arrowActive' : (isReturnLoop ? 'arrowReturn' : 'arrow');
          const chevClass = isActiveSrc
            ? 'fsm-flow-chevron active-flow'
            : (isReturnLoop ? 'fsm-flow-chevron return-loop' : 'fsm-flow-chevron');

          intraEdgeLinesHtml += `
            <path class="${edgeCls}" d="M ${pStart.x.toFixed(1)} ${pStart.y.toFixed(1)} Q ${pCtrl.x.toFixed(1)} ${pCtrl.y.toFixed(1)} ${pEnd.x.toFixed(1)} ${pEnd.y.toFixed(1)}" marker-end="url(#${markerId})" />
          `;

          // Place crisp directional flow chevrons right along the curve
          const spanLen = Math.hypot(pEnd.x - pStart.x, pEnd.y - pStart.y);
          const sampleTs = spanLen > 210 ? [0.33, 0.7] : [0.5];
          for (const tVal of sampleTs) {
            const pt = evalQuadBezier(pStart, pCtrl, pEnd, tVal);
            intraEdgeHeadsHtml += `
              <polygon class="${chevClass}" points="-5.5,-4.2 6.2,0 -5.5,4.2 -2.6,0"
                       transform="translate(${pt.x.toFixed(1)}, ${pt.y.toFixed(1)}) rotate(${pt.deg.toFixed(1)})" />
            `;
          }

          const lblRaw = (tr.label || tr.condition || '').slice(0, 28);
          if (lblRaw) {
            const midPt = evalQuadBezier(pStart, pCtrl, pEnd, 0.5);
            const lblY = spanLen > 210 ? midPt.y - 4 : midPt.y - 11;
            const pillW = Math.max(46, lblRaw.length * 6.2 + 12);
            intraEdgeHeadsHtml += `
              <g class="fsm-edge-label-grp">
                <rect class="fsm-edge-label-bg" x="${(midPt.x - pillW / 2).toFixed(1)}" y="${(lblY - 9.5).toFixed(1)}" width="${pillW.toFixed(1)}" height="14" rx="4" />
                <text class="fsm-edge-label" x="${midPt.x.toFixed(1)}" y="${(lblY + 0.5).toFixed(1)}" text-anchor="middle">${escapeHtml(lblRaw)}</text>
              </g>
            `;
          }
        }
      }

      for (const st of u.states) {
        const coord = nodeWorldCoords.get(`${uIdx}::${st.id}`);
        const actionDesc = shortActionText(st.action);
        const gap = seqGaps.get(`${uIdx}::${st.id}`);

        const classes = ['fsm-node'];
        if (gap) classes.push(`gap-${gap}`);
        if (uIdx === selectedUnitIndex && st.id === selectedStateId) classes.push('selected');
        if (uIdx === selectedUnitIndex && st.id === edgeSourceStateId) classes.push('edge-source');
        if (liveUnit?.activeStateId === st.id) {
          classes.push(liveUnit.isStepPaused ? 'paused-step' : 'active-step');
        }
        if (wireDragCtx?.hoverTarget?.kind === 'node' &&
            wireDragCtx.hoverTarget.unitIdx === uIdx &&
            wireDragCtx.hoverTarget.stateId === st.id) {
          classes.push(wireDragCtx.srcUnitIdx === uIdx ? 'drop-target-intra' : 'drop-target-inter');
        }
        const hasBp = bpSet.has(st.id);

        nodesHtml += `
          <g class="${classes.join(' ')}" data-unit-idx="${uIdx}" data-state-id="${escapeHtml(st.id)}" transform="translate(${coord.x}, ${coord.y})">
            <rect width="${NODE_W}" height="${NODE_H}" />
            <circle class="node-port-in" cx="0" cy="${NODE_H / 2}" r="5.5" />
            ${hasBp ? `<circle class="bp-dot" cx="${NODE_W - 14}" cy="14" r="5.5" />` : ''}
            ${gap ? `<text class="fsm-node-gap" x="${NODE_W - 12}" y="19" text-anchor="end"><title>${escapeHtml(GAP_TEXT[gap])}</title>⚠</text>` : ''}
            <text class="fsm-node-id" x="11" y="18">[${escapeHtml(NODE_TYPE_SHORT[st.nodeType] || st.nodeType)}] ${escapeHtml(st.id)}</text>
            <text class="fsm-node-title" x="11" y="38">${escapeHtml(st.name.slice(0, 20))}</text>
            <text class="fsm-node-sub" x="11" y="57">${escapeHtml(actionDesc.slice(0, 31))}</text>
            <g class="node-port-out-wrap" data-port-unit="${uIdx}" data-port-state="${escapeHtml(st.id)}">
              <circle class="node-port-out" cx="${NODE_W}" cy="${NODE_H / 2}" r="8.5" />
              <text class="node-port-plus" x="${NODE_W}" y="${NODE_H / 2 + 3.8}" text-anchor="middle">+</text>
            </g>
          </g>`;
      }
    }

    // Inter-Unit Handshake Cables across Swimlanes (with directional flow chevrons & clear port arrowheads)
    let interWiresHtml = '';
    if (multiUnitView) {
      const hsLinks = collectInterUnitHandshakeLinks();
      hsLinks.forEach((lnk, idx) => {
        const srcC = nodeWorldCoords.get(`${lnk.srcUnitIdx}::${lnk.srcStateId}`);
        const dstC = nodeWorldCoords.get(`${lnk.dstUnitIdx}::${lnk.dstStateId}`);
        if (!srcC || !dstC) return;

        const x1 = srcC.x + NODE_W + 9;
        const y1 = srcC.y + NODE_H / 2;
        const x2 = dstC.x - 8;
        const y2 = dstC.y + NODE_H / 2;
        const goingLeft = x2 < x1;
        const bowOffset = goingLeft ? -78 - (idx % 3) * 24 : 0;
        const c1x = goingLeft ? x1 + 98 : x1 + Math.max(68, (x2 - x1) * 0.45);
        const c2x = goingLeft ? x2 - 98 : x2 - Math.max(68, (x2 - x1) * 0.45);
        const c1y = y1 + bowOffset;
        const c2y = y2 + bowOffset;
        const midPt = evalCubicBezier(x1, y1, c1x, c1y, c2x, c2y, x2, y2, 0.5);
        const arrowPt1 = evalCubicBezier(x1, y1, c1x, c1y, c2x, c2y, x2, y2, 0.24);
        const arrowPt2 = evalCubicBezier(x1, y1, c1x, c1y, c2x, c2y, x2, y2, 0.78);
        const dirGlyph = goingLeft ? '⬅ ' : ' ➜';
        const badgeText = goingLeft ? `${dirGlyph}⚡ ${lnk.signalId}` : `⚡ ${lnk.signalId}${dirGlyph}`;
        const badgeW = Math.max(106, badgeText.length * 6.8 + 18);

        interWiresHtml += `
          <g class="inter-unit-wire-group" data-hs-src-u="${lnk.srcUnitIdx}" data-hs-src-s="${escapeHtml(lnk.srcStateId)}" data-hs-sig="${escapeHtml(lnk.signalId)}">
            <path class="inter-unit-wire ${lnk.liveOn ? 'live-on' : ''}"
                  d="M ${x1} ${y1} C ${c1x} ${c1y}, ${c2x} ${c2y}, ${x2} ${y2}"
                  marker-end="url(#${lnk.liveOn ? 'arrowInterLive' : 'arrowInter'})" />
            <polygon class="inter-flow-chevron ${lnk.liveOn ? 'live-on' : ''}" points="-6,-4.6 7,0 -6,4.6 -2.8,0"
                     transform="translate(${arrowPt1.x.toFixed(1)}, ${arrowPt1.y.toFixed(1)}) rotate(${arrowPt1.deg.toFixed(1)})" />
            <polygon class="inter-flow-chevron ${lnk.liveOn ? 'live-on' : ''}" points="-6,-4.6 7,0 -6,4.6 -2.8,0"
                     transform="translate(${arrowPt2.x.toFixed(1)}, ${arrowPt2.y.toFixed(1)}) rotate(${arrowPt2.deg.toFixed(1)})" />
            <rect class="inter-unit-pill-bg ${lnk.liveOn ? 'live-on' : ''}"
                  x="${(midPt.x - badgeW / 2).toFixed(1)}" y="${(midPt.y - 10).toFixed(1)}" width="${badgeW}" height="20" />
            <text class="inter-unit-pill-txt" x="${midPt.x.toFixed(1)}" y="${(midPt.y + 3.5).toFixed(1)}" text-anchor="middle">${escapeHtml(badgeText)}</text>
          </g>
        `;
      });
    }

    // Active Drag-and-Drop Rubberband Wire Preview
    let rubberbandHtml = '';
    if (wireDragCtx && !wireDragCtx.fromUnitPill) {
      const isInter = wireDragCtx.hoverTarget && wireDragCtx.hoverTarget.unitIdx !== wireDragCtx.srcUnitIdx;
      const x1 = wireDragCtx.startX;
      const y1 = wireDragCtx.startY;
      const x2 = wireDragCtx.curX;
      const y2 = wireDragCtx.curY;
      const cx1 = x1 + (x2 - x1) * 0.45;
      const cx2 = x2 - (x2 - x1) * 0.45;
      rubberbandHtml = `
        <path class="${isInter ? 'wire-rubberband-inter' : 'wire-rubberband-intra'}"
              d="M ${x1} ${y1} C ${cx1} ${y1}, ${cx2} ${y2}, ${x2} ${y2}"
              marker-end="${isInter ? 'url(#arrowInterLive)' : 'url(#arrowRubberIntra)'}" />
      `;
    }

    svg.innerHTML = defs + swimlanesHtml + intraEdgeLinesHtml + nodesHtml + intraEdgeHeadsHtml + interWiresHtml + rubberbandHtml;

    svg.querySelectorAll('[data-lane-header-idx]').forEach(hdr => {
      hdr.addEventListener('pointerdown', ev => {
        ev.stopPropagation();
        const idx = parseInt(hdr.dataset.laneHeaderIdx, 10);
        selectedUnitIndex = idx;
        selectedStateId = project.units[idx]?.states?.[0]?.id || null;
        renderUnitStrip();
        renderFsmGraph();
        renderNodeInspector();
      });
    });

    svg.querySelectorAll('.inter-unit-wire-group').forEach(wg => {
      wg.addEventListener('pointerdown', ev => {
        ev.stopPropagation();
        selectedUnitIndex = parseInt(wg.dataset.hsSrcU, 10);
        selectedStateId = wg.dataset.hsSrcS;
        setInspectorDrawerOpen(true);
        renderUnitStrip();
        renderFsmGraph();
        renderNodeInspector();
      });
    });

    svg.querySelectorAll('.node-port-out-wrap').forEach(port => {
      port.addEventListener('pointerdown', ev => {
        ev.preventDefault();
        ev.stopPropagation();
        const uIdx = parseInt(port.dataset.portUnit, 10);
        const sId = port.dataset.portState;
        const coord = nodeWorldCoords.get(`${uIdx}::${sId}`);
        const sx = coord ? coord.x + NODE_W + 8 : 0;
        const sy = coord ? coord.y + NODE_H / 2 : 0;
        const p = svgPointFromEvent(ev);
        selectedUnitIndex = uIdx;
        selectedStateId = sId;
        wireDragCtx = {
          fromUnitPill: false,
          srcUnitIdx: uIdx,
          srcStateId: sId,
          startX: sx,
          startY: sy,
          curX: p.x,
          curY: p.y,
          hoverTarget: null
        };
        renderUnitStrip();
        renderFsmGraph();
        renderNodeInspector();
      });
    });

    svg.querySelectorAll('.fsm-node').forEach(g => {
      g.addEventListener('pointerdown', ev => {
        if (ev.target.closest('.node-port-out-wrap')) return;
        onNodePointerDown(ev, parseInt(g.dataset.unitIdx, 10), g.dataset.stateId);
      });
    });
  }

  function svgPointFromClient(clientX, clientY) {
    const svg = document.getElementById('fsmSvg');
    if (!svg || !svg.getScreenCTM()) return { x: 0, y: 0 };
    const pt = svg.createSVGPoint();
    pt.x = clientX;
    pt.y = clientY;
    return pt.matrixTransform(svg.getScreenCTM().inverse());
  }

  function svgPointFromEvent(ev) {
    return svgPointFromClient(ev.clientX, ev.clientY);
  }

  function onSvgBackgroundPointerDown(ev) {
    if (ev.button !== 0) return;
    if (ev.target.closest('.fsm-node') || ev.target.closest('.inter-unit-wire-group') || ev.target.closest('[data-lane-header-idx]')) {
      return;
    }
    panCtx = {
      startClientX: ev.clientX,
      startClientY: ev.clientY,
      origX: svgViewBox.x,
      origY: svgViewBox.y
    };
  }

  function onSvgWheelZoom(ev) {
    ev.preventDefault();
    const svg = document.getElementById('fsmSvg');
    if (!svg) return;
    const factor = ev.deltaY > 0 ? 1.12 : 0.89;
    const nextW = Math.max(520, Math.min(4200, svgViewBox.w * factor));
    const nextH = Math.max(320, Math.min(2600, svgViewBox.h * factor));
    const mouseSvg = svgPointFromEvent(ev);
    const rx = (mouseSvg.x - svgViewBox.x) / svgViewBox.w;
    const ry = (mouseSvg.y - svgViewBox.y) / svgViewBox.h;
    svgViewBox.x = mouseSvg.x - rx * nextW;
    svgViewBox.y = mouseSvg.y - ry * nextH;
    svgViewBox.w = nextW;
    svgViewBox.h = nextH;
    svg.setAttribute('viewBox', `${svgViewBox.x} ${svgViewBox.y} ${svgViewBox.w} ${svgViewBox.h}`);
  }

  function onNodePointerDown(ev, unitIdx, stateId) {
    ev.stopPropagation();
    const unit = project?.units?.[unitIdx];
    if (!unit) return;

    if (connectEdgeMode) {
      if (!edgeSourceStateId) {
        selectedUnitIndex = unitIdx;
        edgeSourceStateId = stateId;
        updateConnectEdgeButton();
        renderUnitStrip();
        renderFsmGraph();
      } else {
        if (unitIdx === selectedUnitIndex && edgeSourceStateId !== stateId) {
          const src = unit.states.find(s => s.id === edgeSourceStateId);
          if (src && !src.transitions.some(t => t.toStateId === stateId)) {
            src.transitions.push({ toStateId: stateId, condition: 'true', label: '조건 입력' });
            markDirty(true, `전이선 연결 (${src.id} → ${stateId})`);
          }
          selectedStateId = edgeSourceStateId;
        } else if (unitIdx !== selectedUnitIndex) {
          openInterUnitLinkModal(selectedUnitIndex, edgeSourceStateId, unitIdx, stateId);
        }
        connectEdgeMode = false;
        edgeSourceStateId = null;
        updateConnectEdgeButton();
        renderUnitStrip();
        renderFsmGraph();
        renderNodeInspector();
      }
      return;
    }

    const unitChanged = selectedUnitIndex !== unitIdx;
    selectedUnitIndex = unitIdx;
    selectedStateId = stateId;
    setInspectorDrawerOpen(true);

    const layout = computeUnitSwimlanes();
    const lane = layout.lanes.find(l => l.unitIdx === unitIdx);
    const st = unit.states.find(s => s.id === stateId);
    if (st && lane) {
      const p = svgPointFromEvent(ev);
      const localMouseX = p.x - lane.contentOffsetX;
      const localMouseY = p.y - lane.contentOffsetY;
      dragCtx = {
        unitIdx,
        lane,
        state: st,
        offsetX: localMouseX - (st.position?.x || 0),
        offsetY: localMouseY - (st.position?.y || 0),
        moved: false
      };
    }

    if (unitChanged) renderUnitStrip();
    renderFsmGraph();
    renderNodeInspector();
  }

  function resolveWireHoverTarget(clientX, clientY) {
    const el = document.elementFromPoint(clientX, clientY);
    if (!el || !wireDragCtx) return null;

    const pillEl = el.closest('.unit-pill[data-unit-idx]');
    if (pillEl) {
      const uIdx = parseInt(pillEl.dataset.unitIdx, 10);
      if (uIdx !== wireDragCtx.srcUnitIdx) {
        return { kind: 'pill', unitIdx: uIdx, stateId: project.units[uIdx]?.initialStateId || null };
      }
    }

    const nodeEl = el.closest('.fsm-node[data-unit-idx]');
    if (nodeEl) {
      const uIdx = parseInt(nodeEl.dataset.unitIdx, 10);
      const sId = nodeEl.dataset.stateId;
      if (uIdx !== wireDragCtx.srcUnitIdx || sId !== wireDragCtx.srcStateId) {
        return { kind: 'node', unitIdx: uIdx, stateId: sId };
      }
    }

    const laneEl = el.closest('[data-lane-unit-idx]');
    if (laneEl) {
      const uIdx = parseInt(laneEl.dataset.laneUnitIdx, 10);
      if (uIdx !== wireDragCtx.srcUnitIdx) {
        return { kind: 'lane', unitIdx: uIdx, stateId: project.units[uIdx]?.initialStateId || null };
      }
    }

    return null;
  }

  function onSvgPointerMove(ev) {
    if (wireDragCtx) {
      const p = svgPointFromClient(ev.clientX, ev.clientY);
      wireDragCtx.curX = p.x;
      wireDragCtx.curY = p.y;
      wireDragCtx.hoverTarget = resolveWireHoverTarget(ev.clientX, ev.clientY);

      document.querySelectorAll('.unit-pill.drop-target').forEach(el => el.classList.remove('drop-target'));
      if (wireDragCtx.hoverTarget?.kind === 'pill') {
        document.querySelector(`.unit-pill[data-unit-idx="${wireDragCtx.hoverTarget.unitIdx}"]`)?.classList.add('drop-target');
      }
      renderFsmGraph();
      return;
    }

    if (dragCtx) {
      const p = svgPointFromEvent(ev);
      const localX = p.x - dragCtx.lane.contentOffsetX - dragCtx.offsetX;
      const localY = p.y - dragCtx.lane.contentOffsetY - dragCtx.offsetY;
      const nx = Math.max(10, Math.min(1200, Math.round(localX / 10) * 10));
      const ny = Math.max(10, Math.min(1000, Math.round(localY / 10) * 10));
      if (nx !== dragCtx.state.position.x || ny !== dragCtx.state.position.y) {
        dragCtx.state.position.x = nx;
        dragCtx.state.position.y = ny;
        dragCtx.moved = true;
        renderFsmGraph();
      }
      return;
    }

    if (panCtx) {
      const svg = document.getElementById('fsmSvg');
      if (!svg) return;
      const rect = svg.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0) return;
      const dxSvg = ((ev.clientX - panCtx.startClientX) / rect.width) * svgViewBox.w;
      const dySvg = ((ev.clientY - panCtx.startClientY) / rect.height) * svgViewBox.h;
      svgViewBox.x = panCtx.origX - dxSvg;
      svgViewBox.y = panCtx.origY - dySvg;
      svg.setAttribute('viewBox', `${svgViewBox.x} ${svgViewBox.y} ${svgViewBox.w} ${svgViewBox.h}`);
    }
  }

  function onSvgPointerUp(ev) {
    if (wireDragCtx) {
      const finishCtx = wireDragCtx;
      const target = resolveWireHoverTarget(ev.clientX, ev.clientY) || finishCtx.hoverTarget;
      wireDragCtx = null;
      document.querySelectorAll('.unit-pill.drop-target').forEach(el => el.classList.remove('drop-target'));

      if (target) {
        if (target.unitIdx === finishCtx.srcUnitIdx && target.stateId && target.stateId !== finishCtx.srcStateId) {
          const unit = project.units[finishCtx.srcUnitIdx];
          const srcSt = unit?.states.find(s => s.id === finishCtx.srcStateId);
          if (srcSt) {
            if (!srcSt.transitions.some(t => t.toStateId === target.stateId)) {
              srcSt.transitions.push({ toStateId: target.stateId, condition: 'true', label: '조건 입력' });
              markDirty(true, `전이선 연결 (${srcSt.id} → ${target.stateId})`);
              showToast(`전이선 연결 완료: ${srcSt.id} → ${target.stateId}`, true);
            }
            selectedUnitIndex = finishCtx.srcUnitIdx;
            selectedStateId = srcSt.id;
            setInspectorDrawerOpen(true);
          }
        } else if (target.unitIdx !== finishCtx.srcUnitIdx) {
          openInterUnitLinkModal(finishCtx.srcUnitIdx, finishCtx.srcStateId, target.unitIdx, target.stateId);
        }
      }

      renderUnitStrip();
      renderFsmGraph();
      renderNodeInspector();
      return;
    }

    if (dragCtx?.moved) {
      markDirty(true, `노드 위치 이동 (${dragCtx.state.id})`);
    }
    dragCtx = null;
    panCtx = null;
  }

  // =========================================================================
  // Inter-Unit Drag & Drop Handshake Connection Builder Modal
  // =========================================================================
  function cleanUnitShortName(id) {
    return String(id || 'Unit').replace(/Unit$/i, '').replace(/[^A-Za-z0-9_]/g, '') || 'Unit';
  }

  function openInterUnitLinkModal(srcUnitIdx, srcStateId, dstUnitIdx, dstStateId) {
    const srcUnit = project?.units?.[srcUnitIdx];
    const dstUnit = project?.units?.[dstUnitIdx];
    if (!srcUnit || !dstUnit) return;

    pendingInterUnitModalCtx = { srcUnitIdx, dstUnitIdx };
    document.getElementById('iuSrcUnitLabel').textContent = `${srcUnit.id} (${srcUnit.name})`;
    document.getElementById('iuDstUnitLabel').textContent = `${dstUnit.id} (${dstUnit.name})`;

    const srcSel = document.getElementById('iuSrcStateSelect');
    const chosenSrcId = srcStateId || srcUnit.states[srcUnit.states.length - 1]?.id || srcUnit.initialStateId;
    srcSel.innerHTML = srcUnit.states
      .map(s => `<option value="${escapeHtml(s.id)}" ${s.id === chosenSrcId ? 'selected' : ''}>${escapeHtml(s.id)} (${escapeHtml(s.name)})</option>`)
      .join('');

    const dstSel = document.getElementById('iuDstStateSelect');
    const chosenDstId = dstStateId || dstUnit.initialStateId;
    dstSel.innerHTML = dstUnit.states
      .map(s => `<option value="${escapeHtml(s.id)}" ${s.id === chosenDstId ? 'selected' : ''}>${escapeHtml(s.id)} (${escapeHtml(s.name)})</option>`)
      .join('');

    const sigSel = document.getElementById('iuSignalSelect');
    const existingSignals = project.handshakeSignals || [];
    let suggestedNewId = `HS_${cleanUnitShortName(srcUnit.id)}_To_${cleanUnitShortName(dstUnit.id)}`;
    let suffix = 2;
    while (existingSignals.some(s => s.id.toLowerCase() === suggestedNewId.toLowerCase())) {
      suggestedNewId = `HS_${cleanUnitShortName(srcUnit.id)}_To_${cleanUnitShortName(dstUnit.id)}_${suffix++}`;
    }

    sigSel.innerHTML =
      `<option value="__NEW__" selected>✨ 새 핸드셰이크 신호 자동 생성 (${escapeHtml(suggestedNewId)})</option>` +
      existingSignals.map(s => `<option value="${escapeHtml(s.id)}">${escapeHtml(s.id)} — ${escapeHtml(s.description || '')}</option>`).join('');

    document.getElementById('iuNewSignalIdInput').value = suggestedNewId;
    document.getElementById('iuNewSignalDescInput').value = `${srcUnit.id} -> ${dstUnit.id}: 동기화 핸드셰이크 신호`;
    document.getElementById('iuSignalValueSelect').value = 'true';

    syncInterUnitModalSignalFields();
    syncInterUnitProducerDefault();
    syncInterUnitConsumerNextStates();

    document.getElementById('interUnitLinkModal')?.classList.remove('hidden');
  }

  function closeInterUnitLinkModal() {
    pendingInterUnitModalCtx = null;
    document.getElementById('interUnitLinkModal')?.classList.add('hidden');
  }

  function syncInterUnitModalSignalFields() {
    const isNew = document.getElementById('iuSignalSelect')?.value === '__NEW__';
    document.getElementById('iuNewSignalIdWrap')?.classList.toggle('hidden', !isNew);
    document.getElementById('iuNewSignalDescWrap')?.classList.toggle('hidden', !isNew);
  }

  function syncInterUnitProducerDefault() {
    if (!pendingInterUnitModalCtx) return;
    const srcUnit = project?.units?.[pendingInterUnitModalCtx.srcUnitIdx];
    const srcStateId = document.getElementById('iuSrcStateSelect')?.value;
    const st = srcUnit?.states.find(s => s.id === srcStateId);
    const modeSel = document.getElementById('iuProducerModeSelect');
    if (!st || !modeSel) return;
    const canDirect = !st.action?.command || st.action.command === 'None' || st.action.command === 'SetSignal';
    modeSel.value = canDirect ? 'direct' : 'appendStep';
  }

  function syncInterUnitConsumerNextStates() {
    if (!pendingInterUnitModalCtx) return;
    const dstUnit = project?.units?.[pendingInterUnitModalCtx.dstUnitIdx];
    const dstStateId = document.getElementById('iuDstStateSelect')?.value;
    const dstSt = dstUnit?.states.find(s => s.id === dstStateId);
    const nextSel = document.getElementById('iuDstNextStateSelect');
    if (!dstUnit || !nextSel) return;

    const existingNext = dstSt?.transitions?.[0]?.toStateId;
    const idxInUnit = dstUnit.states.findIndex(s => s.id === dstStateId);
    const fallbackNext = existingNext || dstUnit.states[(idxInUnit + 1) % dstUnit.states.length]?.id || dstUnit.initialStateId;

    nextSel.innerHTML = dstUnit.states
      .map(s => `<option value="${escapeHtml(s.id)}" ${s.id === fallbackNext ? 'selected' : ''}>→ ${escapeHtml(s.id)} (${escapeHtml(s.name)})</option>`)
      .join('');
  }

  function applyInterUnitHandshakeLink() {
    if (!pendingInterUnitModalCtx || !project) return;
    const { srcUnitIdx, dstUnitIdx } = pendingInterUnitModalCtx;
    const srcUnit = project.units[srcUnitIdx];
    const dstUnit = project.units[dstUnitIdx];
    if (!srcUnit || !dstUnit) return;

    const sigMode = document.getElementById('iuSignalSelect').value;
    let sigId = sigMode;
    const wantTrue = document.getElementById('iuSignalValueSelect').value === 'true';

    if (sigMode === '__NEW__') {
      sigId = (document.getElementById('iuNewSignalIdInput').value || '').trim().replace(/[^A-Za-z0-9_]/g, '_');
      if (!sigId) {
        showToast('신규 핸드셰이크 신호 ID를 입력하십시오.', false);
        return;
      }
      const desc = (document.getElementById('iuNewSignalDescInput').value || '').trim() || `${srcUnit.id} -> ${dstUnit.id}`;
      if (!project.handshakeSignals.some(s => s.id.toLowerCase() === sigId.toLowerCase())) {
        project.handshakeSignals.push({
          id: sigId,
          description: desc,
          initialValue: !wantTrue
        });
      }
    }

    const srcStateId = document.getElementById('iuSrcStateSelect').value;
    const producerMode = document.getElementById('iuProducerModeSelect').value;
    const srcSt = srcUnit.states.find(s => s.id === srcStateId);
    if (!srcSt) return;

    let finalProducerStateId = srcSt.id;
    if (producerMode === 'direct') {
      srcSt.action.command = 'SetSignal';
      srcSt.action.target = sigId;
      srcSt.action.argument = wantTrue ? 'true' : 'false';
      if (srcSt.transitions.length === 0) {
        srcSt.transitions.push({
          toStateId: srcUnit.initialStateId,
          condition: `${sigId} == ${wantTrue ? 1 : 0}`,
          label: '신호 송신 완료'
        });
      }
    } else {
      // Safe non-destructive chaining: insert dedicated SetSignal step immediately after srcSt
      let stepId = `${srcSt.id}_Notify_${sigId.replace(/^HS_/i, '').slice(0, 12)}`;
      let k = 2;
      while (srcUnit.states.some(s => s.id === stepId)) {
        stepId = `${srcSt.id}_Notify_${k++}`;
      }
      const prevTransitions = srcSt.transitions.length
        ? srcSt.transitions.map(t => ({ ...t }))
        : [{ toStateId: srcUnit.initialStateId, condition: 'true', label: '완료' }];
      const firstCond = prevTransitions[0]?.condition || 'true';
      const firstLbl = prevTransitions[0]?.label || '동작 완료';

      const notifyState = {
        id: stepId,
        name: `${dstUnit.id} 동기화(${sigId}) 송신`,
        nodeType: 'Action',
        position: { x: (srcSt.position?.x || 40), y: (srcSt.position?.y || 40) + 95 },
        action: { command: 'SetSignal', target: sigId, argument: wantTrue ? 'true' : 'false', scriptPreview: '' },
        timeoutMs: 1000,
        timeoutAlarmCode: 0,
        transitions: prevTransitions.map((pt, idx) => ({
          toStateId: pt.toStateId,
          condition: idx === 0 ? `${sigId} == ${wantTrue ? 1 : 0}` : pt.condition,
          label: pt.label || '동기화 완료'
        }))
      };
      srcSt.transitions = [{ toStateId: stepId, condition: firstCond, label: firstLbl }];
      srcUnit.states.push(notifyState);
      finalProducerStateId = stepId;
    }

    // Wire Consumer State Guard Condition
    const dstStateId = document.getElementById('iuDstStateSelect').value;
    const dstNextStateId = document.getElementById('iuDstNextStateSelect').value;
    const dstSt = dstUnit.states.find(s => s.id === dstStateId);
    if (dstSt) {
      const guardExpr = `${sigId} == ${wantTrue ? 1 : 0}`;
      const existingTr = dstSt.transitions.find(t => t.toStateId === dstNextStateId);
      if (existingTr) {
        if (!FBExpr.names(existingTr.condition).some(n => n.type === 'name' && FBRefs.same(n.text.replace(/^Signal\./i, ''), sigId))) {
          existingTr.condition = FBExpr.join(existingTr.condition, guardExpr);
        }
      } else {
        dstSt.transitions.push({
          toStateId: dstNextStateId,
          condition: guardExpr,
          label: `${sigId} 수신`
        });
      }
    }

    closeInterUnitLinkModal();
    selectedUnitIndex = srcUnitIdx;
    selectedStateId = finalProducerStateId;
    setInspectorDrawerOpen(true);
    markDirty(true, `유닛 간 핸드셰이크 연결 (${sigId})`);
    fitFsmCanvas();
    renderUnitStrip();
    renderFsmGraph();
    renderNodeInspector();
    showToast(`⚡ 유닛 간 핸드셰이크 연결 완료: ${srcUnit.id}.${finalProducerStateId} ━━[${sigId}]━━▶ ${dstUnit.id}.${dstStateId}`, true);
  }

  function disconnectInterUnitLink(signalId, dstUnitIdx, dstStateId, dstTransitionIdx) {
    const dstUnit = project?.units?.[dstUnitIdx];
    const dstSt = dstUnit?.states.find(s => s.id === dstStateId);
    const tr = dstSt?.transitions?.[dstTransitionIdx];
    if (tr) {
      const rest = FBExpr.dropTerm(tr.condition, signalId);
      if (rest === null) {
        showToast(`${dstUnit.id}.${dstStateId}의 조건에서 ${signalId}가 다른 조건과 섞여 있습니다. 조건식에서 직접 지우세요.`, 'warn');
        return;
      }
      tr.condition = rest;
      markDirty(true, `유닛 간 핸드셰이크 해제 (${signalId})`);
      renderFsmGraph();
      renderNodeInspector();
      showToast(`유닛 간 핸드셰이크 조건(${signalId})이 ${dstUnit.id}.${dstStateId}에서 해제되었습니다.`, true);
    }
  }

  // =========================================================================
  // Eye-Level Right Side Drawer Node & Handshake Inspector
  // =========================================================================
  // 스텝 동작/유형을 현장 용어로 보여 주기 위한 표시 이름 (저장 값은 영문 그대로)
  const COMMAND_LABELS = {
    None: '동작 없음 (조건만 기다림)',
    MoveAxisNamed: '축 이동 — 포지션으로',
    MoveAxisAbs: '축 이동 — 위치를 숫자·계산식으로',
    MoveAxisRel: '축 이동 — 지금 위치에서 얼마만큼',
    CylinderActuate: '실린더 전진 / 후진',
    VacuumActuate: '진공 흡착 / 파기 / 끄기',
    SetOutput: '출력 켜기 / 끄기 (램프·모터 등 DO)',
    SetAnalog: '아날로그 출력 (AO)',
    SetSignal: '신호 켜기 / 끄기 (다른 유닛에 알림)',
    Dwell: '대기 — 시간을 직접 입력',
    DwellRecipeParam: '대기 — 레시피 시간만큼',
    JudgePart: '양품 / 불량 판정',
    RaiseAlarm: '알람 내기',
    IncrementCycleCount: '사이클 수 올리기',
    InvokeCustomHook: '사용자 함수 호출 (고급)'
  };
  const COMMAND_GROUPS = [
    ['기다리기', ['None', 'Dwell', 'DwellRecipeParam']],
    ['움직이기', ['MoveAxisNamed', 'MoveAxisAbs', 'MoveAxisRel', 'CylinderActuate', 'VacuumActuate']],
    ['출력 · 신호', ['SetOutput', 'SetAnalog', 'SetSignal']],
    ['생산 · 알람', ['JudgePart', 'IncrementCycleCount', 'RaiseAlarm']],
    ['고급', ['InvokeCustomHook']]
  ];
  // [대상 이름, 값 이름, 값 입력 예시]. null이면 그 칸을 쓰지 않는다. 예시가 있으면 목록 대신 직접 적는다.
  const COMMAND_FIELDS = {
    None: [null, null],
    IncrementCycleCount: [null, null],
    MoveAxisNamed: ['어느 축?', '어느 포지션으로?'],
    MoveAxisAbs: ['어느 축?', '어느 위치로?  (위치 @ 속도, 속도는 선택)', '예: 120.5 @ 300  또는  Recipe.PitchX * 2 + 15'],
    MoveAxisRel: ['어느 축?', '얼마만큼?  (거리 @ 속도, 속도는 선택)', '예: -10 @ 50  또는  Recipe.PitchX'],
    CylinderActuate: ['어느 실린더?', '전진 / 후진'],
    VacuumActuate: ['어느 진공 패드?', '흡착 / 파기 / 끄기'],
    SetOutput: ['어느 출력?', '켜기 / 끄기'],
    SetAnalog: ['어느 아날로그 출력?', '값 (숫자·계산식)', '예: 2.5  또는  Recipe.DispensePressure'],
    SetSignal: ['어느 신호?', '켜기 / 끄기'],
    Dwell: [null, '몇 ms 기다릴까요? (숫자·계산식)', '예: 300  또는  Recipe.CureMs + 50'],
    DwellRecipeParam: [null, '어느 레시피 시간값?'],
    JudgePart: [null, '양품으로 볼 조건 (아니면 불량으로 셉니다)', '예: AI_Pressure <= -60 && DI_PartOk'],
    RaiseAlarm: ['어느 알람?', '덧붙일 내용 (선택)', '예: 트레이가 비었습니다'],
    InvokeCustomHook: ['함수 이름', '인자', '']
  };
  const NODE_TYPE_LABELS = {
    Initial: '시작 스텝',
    Action: '동작 스텝',
    Wait: '대기 스텝',
    CustomScript: '스크립트 스텝 (고급)',
    CycleComplete: '사이클 완료'
  };
  const ARG_LABELS = { Fwd: '전진', Bwd: '후진', Suction: '흡착', Release: '파기', On: '켜기', Off: '끄기', true: '켜기', false: '끄기' };
  const NODE_TYPE_SHORT = { Initial: '시작', Action: '동작', Wait: '대기', CustomScript: '스크립트', CycleComplete: '완료' };

  // 그림 속 스텝 상자에 보이는 짧은 동작 설명
  function shortActionText(action) {
    const t = action?.target || '';
    const arg = action?.argument || '';
    switch (action?.command) {
      case 'MoveAxisNamed': return `축 이동 ${t} → ${arg}`;
      case 'CylinderActuate': return `${t} ${ARG_LABELS[arg] || arg}`;
      case 'VacuumActuate': return `${t} ${ARG_LABELS[arg] || arg}`;
      case 'SetSignal': return `신호 ${t} ${ARG_LABELS[String(arg).toLowerCase()] || arg}`;
      case 'MoveAxisAbs': return `축 이동 ${t} → ${arg}`;
      case 'MoveAxisRel': return `축 이동 ${t} ${/^\s*-/.test(arg) ? '' : '+'}${arg}`;
      case 'SetOutput': return `출력 ${t} ${ARG_LABELS[arg] || arg}`;
      case 'SetAnalog': return `출력 ${t} = ${arg}`;
      case 'Dwell': return `대기 ${arg}${/^\s*\d+\s*$/.test(arg) ? 'ms' : ''}`;
      case 'DwellRecipeParam': return `대기 ${arg}`;
      case 'JudgePart': return `판정 ${arg}`;
      case 'RaiseAlarm': return `알람 ${t}`;
      case 'IncrementCycleCount': return '사이클 수 +1';
      case 'InvokeCustomHook': return `함수 ${t}()`;
      case 'None': case undefined: case '': return '동작 없음 (조건 대기)';
      default: return `${action.command}(${t}${arg ? ', ' + arg : ''})`;
    }
  }

  // 시퀀스 구멍 찾기: 시작 스텝에서 도달할 수 없는 스텝(실행되지 않음), 다음 스텝이 없는 스텝(여기서 멈춤)
  // 결과: Map("unitIdx::stateId" → 'unreachable' | 'deadEnd')
  function findSequenceGaps() {
    const gaps = new Map();
    (project?.units || []).forEach((u, uIdx) => {
      if (!u.states?.length) return;
      const byId = new Map(u.states.map(st => [st.id, st]));
      const queue = [byId.has(u.initialStateId) ? u.initialStateId : u.states[0].id];
      const seen = new Set(queue);
      while (queue.length) {
        const st = byId.get(queue.shift());
        (st?.transitions || []).forEach(tr => {
          if (byId.has(tr.toStateId) && !seen.has(tr.toStateId)) { seen.add(tr.toStateId); queue.push(tr.toStateId); }
        });
      }
      u.states.forEach(st => {
        if (!seen.has(st.id)) gaps.set(`${uIdx}::${st.id}`, 'unreachable');
        else if (!(st.transitions || []).length) gaps.set(`${uIdx}::${st.id}`, 'deadEnd');
      });
    });
    return gaps;
  }
  const GAP_TEXT = {
    unreachable: '이 스텝으로 들어오는 연결이 없어 실행되지 않습니다. 앞 스텝의 ⊕를 끌어 이 스텝에 연결하세요.',
    deadEnd: '다음 스텝이 없어 여기서 멈춥니다. [+ 연결 추가]로 다음 스텝을 정하세요.'
  };

  const isCylinder = d => /cylinder/i.test(d.kind || d.type || '');
  const isVacuum = d => /vacuum/i.test(d.kind || d.type || '');
  const positionsOf = ax => {
    const p = ax?.positions;
    if (Array.isArray(p)) return p.map(x => ({ id: x.id, desc: x.description || '' }));
    return p ? Object.keys(p).map(id => ({ id, desc: '' })) : [];
  };

  // 후보는 { value, label } 목록. label은 이름 옆에 함께 보인다.
  function buildTargetSuggestions(command) {
    if (!project) return [];
    const devs = project.devices || [];
    const points = dir => (project.ioPoints || []).filter(p => p.direction === dir).map(p => ({ value: p.id, label: p.description || '' }));
    switch (command) {
      case 'MoveAxisNamed': case 'MoveAxisAbs': case 'MoveAxisRel': return (project.axes || []).map(a => ({ value: a.id, label: a.name || '' }));
      case 'CylinderActuate': return devs.filter(isCylinder).map(d => ({ value: d.id, label: d.name || '' }));
      case 'VacuumActuate': return devs.filter(isVacuum).map(d => ({ value: d.id, label: d.name || '' }));
      case 'SetOutput': return points('DO');
      case 'SetAnalog': return points('AO');
      case 'SetSignal': return (project.handshakeSignals || []).map(x => ({ value: x.id, label: x.description || '' }));
      case 'RaiseAlarm': return (project.alarms || []).map(a => ({ value: String(a.code), label: a.name || '' }));
      case 'InvokeCustomHook': return [{ value: 'RoslynDynamicScript', label: '아래 C# 스크립트 실행' }, { value: 'VisionAlignCorrection', label: '비전 정렬 보정 (가상 카메라)' }];
      default: return [];
    }
  }

  function buildArgumentSuggestions(command, target) {
    if (!project) return [];
    const simple = vals => vals.map(v => ({ value: v, label: ARG_LABELS[v] || '' }));
    switch (command) {
      case 'MoveAxisNamed':
        return positionsOf((project.axes || []).find(a => a.id === target)).map(p => ({ value: p.id, label: p.desc }));
      case 'CylinderActuate': return simple(['Fwd', 'Bwd']);
      case 'VacuumActuate': return simple(['Suction', 'Release', 'Off']);
      case 'SetOutput': return simple(['On', 'Off']);
      case 'SetSignal': return simple(['true', 'false']);
      case 'DwellRecipeParam': {
        const keys = [...new Set((project.recipes || []).flatMap(r => Object.keys(r.parameters || {})))];
        return keys.map(k => ({ value: k, label: (project.recipes || []).map(r => r.parameters?.[k] ?? '빈칸').join(' / ') }));
      }
      default: return [];
    }
  }

  // 동작을 바꾸거나 대상을 바꾼 뒤, 목록에 없는 값이 남지 않게 맞춘다
  function fitActionValues(action) {
    const [targetLabel, argLabel, example] = COMMAND_FIELDS[action.command] || ['', '', ''];
    const targets = buildTargetSuggestions(action.command);
    const has = (list, v) => list.some(o => o.value.toLowerCase() === String(v ?? '').toLowerCase());
    if (targetLabel === null) action.target = action.command === 'DwellRecipeParam' ? 'Recipe' : '';
    else if (!has(targets, action.target)) action.target = targets[0]?.value || '';
    if (argLabel === null) action.argument = '';
    else if (example === undefined) {
      const args = buildArgumentSuggestions(action.command, action.target);
      if (!has(args, action.argument)) action.argument = args[0]?.value || '';
    }
  }

  // 직접 적는 값(계산식·조건식)이 맞는지 한 줄로 알려 준다
  function describeArgument(command, argument) {
    if (command === 'JudgePart') return String(argument || '').trim() ? FBExpr.describe(argument) : '⚠ 조건을 적으세요.';
    if (!['MoveAxisAbs', 'MoveAxisRel', 'SetAnalog', 'Dwell'].includes(command)) return '';
    const parts = String(argument || '').split('@');
    if (!parts[0].trim()) return '⚠ 값을 적으세요.';
    for (const part of parts) {
      const { error } = FBExpr.parse(part);
      if (error) return `⚠ ${error}`;
    }
    return parts.length > 1 && !parts[1].trim() ? '⚠ @ 뒤에 속도를 적으세요.' : '';
  }

  // 전이 조건식을 쉬운 말로 (문법은 expression.js)
  const describeCondition = expr => FBExpr.describe(expr);

  // 조건 만들기 도우미: 종류 → (대상, 값) 후보
  const COND_KINDS = [
    { key: 'axis', label: '축이 포지션에 도착' },
    { key: 'cylFwd', label: '실린더 전진 완료' },
    { key: 'cylBwd', label: '실린더 후진 완료' },
    { key: 'vac', label: '진공 흡착 확인' },
    { key: 'diOn', label: '입력(센서) 켜짐' },
    { key: 'diOff', label: '입력(센서) 꺼짐' },
    { key: 'axisDone', label: '축 이동 끝 (목표 도착)' },
    { key: 'aiGe', label: '아날로그 값이 얼마 이상' },
    { key: 'aiLe', label: '아날로그 값이 얼마 이하' },
    { key: 'sigOn', label: '유닛 신호 켜짐' },
    { key: 'sigOff', label: '유닛 신호 꺼짐' },
    { key: 'dwell', label: '스텝 동작·대기 끝' },
    { key: 'elapsed', label: '스텝 시작 후 몇 ms 지남' },
    { key: 'always', label: '항상 (바로 넘어감)' }
  ];
  function condTargets(kind) {
    if (!project) return [];
    const devs = project.devices || [];
    switch (kind) {
      case 'axis': case 'axisDone': return (project.axes || []).map(a => a.id);
      case 'aiGe': case 'aiLe': return (project.ioPoints || []).filter(p => p.direction === 'AI').map(p => p.id);
      case 'cylFwd': case 'cylBwd': return devs.filter(isCylinder).map(d => d.id);
      case 'vac': return devs.filter(isVacuum).map(d => d.id);
      case 'diOn': case 'diOff': return (project.ioPoints || []).filter(p => p.direction === 'DI').map(p => p.id);
      case 'sigOn': case 'sigOff': return (project.handshakeSignals || []).map(x => x.id);
      default: return [];
    }
  }
  function condClause(kind, target, extra) {
    switch (kind) {
      case 'axis': return target && extra ? `${target}.InPos(${extra})` : '';
      case 'axisDone': return target ? `${target}.InTarget` : '';
      case 'aiGe': return target && extra !== '' ? `${target} >= ${extra}` : '';
      case 'aiLe': return target && extra !== '' ? `${target} <= ${extra}` : '';
      case 'elapsed': return extra !== '' ? `StepElapsedMs >= ${extra}` : '';
      case 'cylFwd': return target ? `${target}.IsFwd` : '';
      case 'cylBwd': return target ? `${target}.IsBwd` : '';
      case 'vac': return target ? `${target}.IsVacuumOk` : '';
      case 'diOn': return target || '';
      case 'diOff': return target ? `!${target}` : '';
      case 'sigOn': return target ? `${target} == 1` : '';
      case 'sigOff': return target ? `${target} == 0` : '';
      case 'dwell': return 'StepDwellCompleted';
      case 'always': return 'true';
      default: return '';
    }
  }

  function renderNodeInspector() {
    const box = document.getElementById('nodeInspector');
    if (!box) return;
    box.classList.toggle('wide', inspectorWide);
    box.classList.toggle('collapsed', !inspectorOpen);

    const unit = currentUnit();
    if (!unit || !selectedStateId) {
      box.innerHTML = `
        <div class="insp-drawer-header">
          <strong>📋 스텝 편집</strong>
          <button class="btn btn-sm" id="btnCollapseInspectorEmpty">✕ 접기</button>
        </div>
        <div class="insp-drawer-body" style="color:#94a3b8;">왼쪽 그림에서 스텝(상자)을 클릭하면 여기서 편집할 수 있습니다.</div>
      `;
      document.getElementById('btnCollapseInspectorEmpty')?.addEventListener('click', () => setInspectorDrawerOpen(false));
      return;
    }

    const st = unit.states.find(s => s.id === selectedStateId);
    if (!st) return;

    const nodeTypes = ['Initial', 'Action', 'Wait', 'CustomScript', 'CycleComplete'];
    const targetOpts = buildTargetSuggestions(st.action.command);
    const cmdFields = COMMAND_FIELDS[st.action.command] || ['대상', '값', ''];
    const argOpts = buildArgumentSuggestions(st.action.command, st.action.target);

    // 목록에 있는 값은 고르고, 목록에 없는 지금 값은 ⚠로 보여 준다
    const pickHtml = (id, opts, cur) => {
      const known = opts.some(o => o.value.toLowerCase() === String(cur || '').toLowerCase());
      return `<select id="${id}" class="mono">${known ? '' : `<option value="${escapeHtml(cur || '')}" selected>${cur ? `⚠ ${escapeHtml(cur)} (없음)` : '고르세요…'}</option>`}${opts.map(o =>
        `<option value="${escapeHtml(o.value)}" ${o.value.toLowerCase() === String(cur || '').toLowerCase() ? 'selected' : ''}>${escapeHtml(o.value)}${o.label ? ` — ${escapeHtml(o.label)}` : ''}</option>`).join('')}</select>`;
    };
    const freeTarget = st.action.command === 'InvokeCustomHook' || !COMMAND_FIELDS[st.action.command];

    const allHsLinks = collectInterUnitHandshakeLinks();
    const myOutgoingHs = allHsLinks.filter(l => l.srcUnitIdx === selectedUnitIndex && l.srcStateId === st.id);
    const myIncomingHs = allHsLinks.filter(l => l.dstUnitIdx === selectedUnitIndex && l.dstStateId === st.id);

    const hsHtml = [
      ...myOutgoingHs.map(l => `
        <div class="insp-hs-pill">
          <span style="cursor:pointer;" data-jump-u="${l.dstUnitIdx}" data-jump-s="${escapeHtml(l.dstStateId)}">
            📤 <strong>${escapeHtml(l.signalId)}</strong> → ${escapeHtml(l.dstUnitId)}.${escapeHtml(l.dstStateId)}
          </span>
          <button class="btn btn-sm btn-danger-outline" data-unlink-sig="${escapeHtml(l.signalId)}" data-unlink-u="${l.dstUnitIdx}" data-unlink-s="${escapeHtml(l.dstStateId)}" data-unlink-tr="${l.dstTransitionIdx}">해제</button>
        </div>
      `),
      ...myIncomingHs.map(l => `
        <div class="insp-hs-pill">
          <span style="cursor:pointer;" data-jump-u="${l.srcUnitIdx}" data-jump-s="${escapeHtml(l.srcStateId)}">
            📥 <strong>${escapeHtml(l.signalId)}</strong> ← ${escapeHtml(l.srcUnitId)}.${escapeHtml(l.srcStateId)}
          </span>
          <button class="btn btn-sm btn-danger-outline" data-unlink-sig="${escapeHtml(l.signalId)}" data-unlink-u="${l.dstUnitIdx}" data-unlink-s="${escapeHtml(l.dstStateId)}" data-unlink-tr="${l.dstTransitionIdx}">해제</button>
        </div>
      `)
    ].join('');

    const trCardsHtml = st.transitions.map((tr, idx) => `
      <div class="insp-tr-card">
        <div style="display:flex;justify-content:space-between;gap:5px;align-items:center;">
          <select data-tr-to="${idx}" class="inline-input mono" style="flex:1;font-weight:700;color:#7dd3fc;">
            ${unit.states.map(opt => `<option value="${escapeHtml(opt.id)}" ${opt.id === tr.toStateId ? 'selected' : ''}>→ ${escapeHtml(opt.id)} (${escapeHtml(opt.name)})</option>`).join('')}
          </select>
          <button class="btn btn-sm btn-danger-outline" data-tr-del="${idx}">삭제</button>
        </div>
        <div>
          <label class="iu-field-lbl">넘어가는 조건</label>
          <div class="cond-readable" data-tr-read="${idx}">${escapeHtml(describeCondition(tr.condition))}</div>
          <div class="cond-builder">
            <select data-cb-kind="${idx}" class="inline-input" title="조건 종류">
              <option value="">+ 조건 고르기…</option>
              ${COND_KINDS.map(k => `<option value="${k.key}">${k.label}</option>`).join('')}
            </select>
            <select data-cb-a="${idx}" class="inline-input mono hidden"></select>
            <select data-cb-b="${idx}" class="inline-input mono hidden"></select>
            <input data-cb-n="${idx}" type="number" step="any" class="inline-input mono hidden" placeholder="값" aria-label="비교할 값" />
            <button class="btn btn-sm hidden" data-cb-add="${idx}" data-op="&amp;&amp;" title="지금 조건과 새 조건이 모두 맞아야 넘어갑니다">그리고</button>
            <button class="btn btn-sm hidden" data-cb-add="${idx}" data-op="||" title="지금 조건과 새 조건 가운데 하나만 맞아도 넘어갑니다">또는</button>
          </div>
          <details class="cond-raw">
            <summary>조건식 직접 입력</summary>
            <input type="text" data-live-history="1" data-tr-cond="${idx}" class="inline-input mono" placeholder="예: Axis_Z.InPos(Pos_SafeUp) && HS_PartReady == 1" value="${escapeHtml(tr.condition)}" />
          </details>
        </div>
        <div>
          <label class="iu-field-lbl">화살표에 보일 설명</label>
          <input type="text" data-live-history="1" data-tr-lbl="${idx}" class="inline-input" placeholder="예: 클램프 전진 완료" value="${escapeHtml(tr.label || '')}" />
        </div>
      </div>
    `).join('');

    const otherUnitIdx = project.units.findIndex((_, idx) => idx !== selectedUnitIndex);

    box.innerHTML = `
      <div class="insp-drawer-header">
        <div style="min-width:0;">
          <div style="font-size:10px;color:#94a3b8;">선택한 유닛 · 스텝</div>
          <div class="mono" style="font-size:12.5px;font-weight:800;color:#38bdf8;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;">
            ${escapeHtml(unit.id)} · ${escapeHtml(st.id)}
          </div>
        </div>
        <div style="display:flex;gap:4px;flex-shrink:0;">
          <button class="btn btn-sm" id="btnDupState" title="이 스텝을 똑같이 하나 더 만듭니다">복제</button>
          <button class="btn btn-sm" id="btnExpandInspector">${inspectorWide ? '⤡ 기본폭' : '⤢ 넓게'}</button>
          <button class="btn btn-sm" id="btnCollapseInspector">✕ 접기</button>
        </div>
      </div>

      <div class="insp-drawer-body">
        ${(() => { const g = findSequenceGaps().get(`${selectedUnitIndex}::${st.id}`); return g ? `<div class="insp-gap-warn">⚠ ${escapeHtml(GAP_TEXT[g])}</div>` : ''; })()}
        <!-- Quick Node Jump within Current Unit -->
        <div style="display:flex;gap:5px;align-items:center;">
          <select id="inspQuickNodeSelect" class="inline-input mono" style="font-size:11px;">
            ${unit.states.map(s => `<option value="${escapeHtml(s.id)}" ${s.id === st.id ? 'selected' : ''}>[${escapeHtml(NODE_TYPE_LABELS[s.nodeType] || s.nodeType)}] ${escapeHtml(s.id)} — ${escapeHtml(s.name)}</option>`).join('')}
          </select>
        </div>

        <!-- Section 1: Identity & Timeout -->
        <div class="insp-section-card">
          <div class="insp-section-title"><span>① 스텝 이름 · 제한시간</span></div>
          <div class="inspector-field">
            <label title="연결선과 조건이 이 ID로 스텝을 찾습니다. 바꾸면 연결도 함께 바뀝니다.">스텝 ID</label>
            <input id="inspId" class="mono" type="text" value="${escapeHtml(st.id)}" />
          </div>
          <div class="inspector-field">
            <label>스텝 이름 (화면에 보이는 이름)</label>
            <input id="inspName" data-live-history="1" type="text" value="${escapeHtml(st.name)}" />
          </div>
          <div class="insp-form-row">
            <div class="inspector-field">
              <label>스텝 종류</label>
              <select id="inspType">
                ${nodeTypes.map(nt => `<option value="${nt}" ${nt === st.nodeType ? 'selected' : ''}>${NODE_TYPE_LABELS[nt] || nt}</option>`).join('')}
              </select>
            </div>
            <div class="inspector-field">
              <label title="이 시간 안에 다음 스텝으로 못 넘어가면 알람을 냅니다. 0이면 감시하지 않습니다.">제한시간(ms) · 넘으면 알람 번호</label>
              <div style="display:flex;gap:4px;">
                <input id="inspTimeout" type="number" value="${st.timeoutMs || 0}" placeholder="ms" />
                <select id="inspAlarm" class="inline-input">
                  <option value="0">알람 없음</option>
                  ${(project.alarms || []).map(a => `<option value="${a.code}" ${a.code === st.timeoutAlarmCode ? 'selected' : ''}>${a.code} ${escapeHtml(a.name)}</option>`).join('')}
                  ${st.timeoutAlarmCode && !(project.alarms || []).some(a => a.code === st.timeoutAlarmCode) ? `<option value="${st.timeoutAlarmCode}" selected>⚠ ${st.timeoutAlarmCode} (없음)</option>` : ''}
                </select>
              </div>
            </div>
          </div>
        </div>

        <!-- Section 2: Device / Signal Action -->
        <div class="insp-section-card">
          <div class="insp-section-title"><span>② 이 스텝에서 할 동작</span></div>
          <div class="inspector-field">
            <label>무엇을 할까요?</label>
            <select id="inspCmd">
              ${COMMAND_GROUPS.map(([label, cmds]) => `<optgroup label="${label}">${cmds.map(c => `<option value="${c}" ${c === st.action.command ? 'selected' : ''}>${COMMAND_LABELS[c]}</option>`).join('')}</optgroup>`).join('')}
              ${COMMAND_LABELS[st.action.command] ? '' : `<option value="${escapeHtml(st.action.command)}" selected>⚠ ${escapeHtml(st.action.command)} (알 수 없는 동작)</option>`}
            </select>
          </div>
          ${cmdFields[0] === null ? '' : `<div class="inspector-field">
            <label>${escapeHtml(cmdFields[0])}</label>
            ${freeTarget ? `<input id="inspTarget" data-live-history="1" list="inspTargetDatalist" type="text" class="mono" value="${escapeHtml(st.action.target || '')}" />
            <datalist id="inspTargetDatalist">${targetOpts.map(o => `<option value="${escapeHtml(o.value)}" label="${escapeHtml(o.label)}"></option>`).join('')}</datalist>`
              : pickHtml('inspTarget', targetOpts, st.action.target)}
          </div>`}
          ${cmdFields[1] === null ? '' : `<div class="inspector-field">
            <label>${escapeHtml(cmdFields[1])}</label>
            ${cmdFields[2] !== undefined ? `<input id="inspArg" data-live-history="1" type="text" class="mono" value="${escapeHtml(st.action.argument || '')}" placeholder="${escapeHtml(cmdFields[2])}" />
            <div class="cond-readable" id="inspArgRead">${escapeHtml(describeArgument(st.action.command, st.action.argument))}</div>`
              : pickHtml('inspArg', argOpts, st.action.argument)}
          </div>`}
        </div>

        <!-- Section 3: Inter-Unit Handshake Links -->
        <div class="insp-section-card">
          <div class="insp-section-title">
            <span style="color:#e9d5ff;">③ 🔗 다른 유닛과 주고받는 신호</span>
            ${otherUnitIdx >= 0 ? `<button class="btn btn-sm btn-save" id="btnInspAddInterLink">+ 다른 유닛 연결</button>` : ''}
          </div>
          ${hsHtml || '<div style="font-size:11px;color:#94a3b8;">다른 유닛과 주고받는 신호가 없습니다. 스텝의 <strong>⊕</strong>를 다른 유닛 스텝으로 끌어 놓거나 위 버튼을 누르세요.</div>'}
        </div>

        <!-- Section 4: Outgoing Transitions -->
        <div class="insp-section-card">
          <div class="insp-section-title">
            <span>④ 다음 스텝으로 넘어가는 조건 (${st.transitions.length}개)</span>
            <button class="btn btn-sm" id="addTrRowBtn">+ 연결 추가</button>
          </div>
          <div class="transitions-list">${trCardsHtml || '<div style="font-size:11px;color:#94a3b8;">다음 스텝이 없습니다. [+ 연결 추가]로 만드세요.</div>'}</div>
        </div>

        <!-- Section 5: Roslyn Dynamic C# Script -->
        ${(st.nodeType === 'CustomScript' || st.action.command === 'InvokeCustomHook') ? `
          <div class="roslyn-editor-wrap" style="margin-top:0;">
            <div style="display:flex;justify-content:space-between;align-items:center;gap:6px;">
              <strong style="color:#a5f3fc;font-size:11px;">⑤ ⚡ Roslyn C# 스크립트</strong>
              <button class="btn btn-sm btn-start" id="compileScriptBtn">⚡ 컴파일 검증</button>
            </div>
            <textarea id="inspScriptCode" data-live-history="1" class="roslyn-textarea" spellcheck="false">${escapeHtml(st.action.scriptPreview || '// return ScriptResult.Ok();')}</textarea>
            <div id="roslynDiagBox" class="roslyn-diag hidden"></div>
          </div>
        ` : ''}
      </div>
    `;

    document.getElementById('btnExpandInspector')?.addEventListener('click', () => {
      inspectorWide = !inspectorWide;
      box.style.width = '';
      try { localStorage.removeItem('fb_pane_layout_v1:inspector:width'); } catch { /* ignore */ }
      renderNodeInspector();
    });
    document.getElementById('btnCollapseInspector')?.addEventListener('click', () => {
      setInspectorDrawerOpen(false);
    });
    document.getElementById('inspQuickNodeSelect')?.addEventListener('change', e => {
      selectedStateId = e.target.value;
      renderFsmGraph();
      renderNodeInspector();
    });
    document.getElementById('btnInspAddInterLink')?.addEventListener('click', () => {
      if (otherUnitIdx >= 0) {
        openInterUnitLinkModal(selectedUnitIndex, st.id, otherUnitIdx, project.units[otherUnitIdx].initialStateId);
      }
    });

    box.querySelectorAll('[data-jump-u]').forEach(el => {
      el.addEventListener('click', () => {
        selectedUnitIndex = parseInt(el.dataset.jumpU, 10);
        selectedStateId = el.dataset.jumpS;
        renderUnitStrip();
        renderFsmGraph();
        renderNodeInspector();
      });
    });

    box.querySelectorAll('[data-unlink-sig]').forEach(btn => {
      btn.addEventListener('click', () => {
        disconnectInterUnitLink(
          btn.dataset.unlinkSig,
          parseInt(btn.dataset.unlinkU, 10),
          btn.dataset.unlinkS,
          parseInt(btn.dataset.unlinkTr, 10)
        );
      });
    });

    const nodeKeyPrefix = `${selectedUnitIndex}:${st.id}`;
    document.getElementById('inspName').addEventListener('input', e => {
      st.name = e.target.value;
      markDirty(true, `노드 이름 변경 (${st.id})`, `inspName:${nodeKeyPrefix}`);
      renderFsmGraph();
    });
    document.getElementById('inspId').addEventListener('change', e => {
      const from = st.id;
      const to = e.target.value.trim();
      if (to === from) return;
      const problem = !FBEquipment.NAME_OK.test(to) ? '스텝 ID에는 글자·숫자·밑줄(_)만 쓰고, 숫자로 시작하지 마세요.'
        : unit.states.some(s => s !== st && FBRefs.same(s.id, to)) ? `'${to}' 스텝은 이미 있습니다.` : null;
      if (problem) { showToast(problem, false); e.target.value = from; return; }
      st.id = to;
      FBRefs.rename(project, 'state', from, to, unit.id);
      selectedStateId = to;
      markDirty(true, `스텝 ID 변경 (${from} → ${to})`);
      renderUnitStrip();
      renderFsmGraph();
      renderNodeInspector();
    });
    document.getElementById('btnDupState').addEventListener('click', duplicateSelectedState);
    document.getElementById('inspType').addEventListener('change', e => {
      if (st.id === unit.initialStateId && e.target.value !== 'Initial') {
        showToast('유닛의 시작 스텝입니다. 다른 스텝을 [시작 스텝]으로 정하면 이 스텝은 자동으로 바뀝니다.', false);
        e.target.value = 'Initial';
        return;
      }
      if (e.target.value === 'Initial') FBEquipment.setInitialStep(unit, st.id);
      else st.nodeType = e.target.value;
      markDirty(true, `노드 유형 변경 (${st.id})`);
      renderFsmGraph();
      renderNodeInspector();
    });
    document.getElementById('inspCmd').addEventListener('change', e => {
      st.action.command = e.target.value;
      if (COMMAND_FIELDS[st.action.command]?.[2] !== undefined) st.action.argument = '';
      fitActionValues(st.action);
      markDirty(true, `진입 액션 명령 변경 (${st.id})`);
      renderFsmGraph();
      renderNodeInspector();
    });
    const targetEl = document.getElementById('inspTarget');
    targetEl?.addEventListener('change', e => {
      st.action.target = e.target.value;
      if (!freeTarget) fitActionValues(st.action);
      markDirty(true, `액션 대상 변경 (${st.id})`, `inspTarget:${nodeKeyPrefix}`);
      renderFsmGraph();
      renderNodeInspector();
    });
    if (freeTarget) targetEl?.addEventListener('input', e => {
      st.action.target = e.target.value;
      markDirty(true, `액션 대상 변경 (${st.id})`, `inspTarget:${nodeKeyPrefix}`);
      renderFsmGraph();
    });
    document.getElementById('inspArg')?.addEventListener('input', e => {
      st.action.argument = e.target.value;
      const read = document.getElementById('inspArgRead');
      if (read) read.textContent = describeArgument(st.action.command, st.action.argument);
      markDirty(true, `액션 인자 변경 (${st.id})`, `inspArg:${nodeKeyPrefix}`);
      renderFsmGraph();
    });
    document.getElementById('inspTimeout').addEventListener('change', e => {
      st.timeoutMs = parseInt(e.target.value, 10) || 0;
      markDirty(true, `타임아웃 변경 (${st.id})`);
    });
    document.getElementById('inspAlarm').addEventListener('change', e => {
      st.timeoutAlarmCode = parseInt(e.target.value, 10) || 0;
      markDirty(true, `알람코드 변경 (${st.id})`);
    });

    const scriptArea = document.getElementById('inspScriptCode');
    scriptArea?.addEventListener('input', () => {
      st.action.scriptPreview = scriptArea.value;
      markDirty(true, `C# 스크립트 편집 (${st.id})`, `inspScript:${nodeKeyPrefix}`);
    });

    document.getElementById('compileScriptBtn')?.addEventListener('click', async () => {
      const diagBox = document.getElementById('roslynDiagBox');
      const code = scriptArea?.value || '';
      const rep = await postJson('/api/script/compile', { scriptCode: code });
      diagBox.classList.remove('hidden');
      if (rep.succeeded) {
        diagBox.className = 'roslyn-diag ok';
        diagBox.textContent = `✓ Roslyn C# 인메모리 컴파일 성공 (${rep.compileTimeMs}ms) — [저장 & 핫리로드] 시 시퀀서에 즉시 적용됩니다.`;
      } else {
        diagBox.className = 'roslyn-diag err';
        diagBox.textContent = rep.diagnostics
          .map(d => `[L${d.line}:C${d.column}] ${d.code} (${d.severity}): ${d.message}`)
          .join(' | ');
      }
    });

    document.getElementById('addTrRowBtn').addEventListener('click', () => {
      const fallbackTarget = unit.states[0]?.id || st.id;
      st.transitions.push({ toStateId: fallbackTarget, condition: 'true', label: '전이' });
      markDirty(true, `전이 조건 추가 (${st.id})`);
      renderFsmGraph();
      renderNodeInspector();
    });

    box.querySelectorAll('[data-tr-to]').forEach(sel => {
      sel.addEventListener('change', () => {
        st.transitions[parseInt(sel.dataset.trTo, 10)].toStateId = sel.value;
        markDirty(true, `전이 도착 노드 변경 (${st.id} → ${sel.value})`);
        renderFsmGraph();
      });
    });
    box.querySelectorAll('[data-tr-cond]').forEach(inp => {
      inp.addEventListener('input', () => {
        const idx = parseInt(inp.dataset.trCond, 10);
        st.transitions[idx].condition = inp.value;
        const read = box.querySelector(`[data-tr-read="${idx}"]`);
        if (read) read.textContent = describeCondition(inp.value);
        markDirty(true, `전이 조건식 편집 (${st.id})`, `trCond:${nodeKeyPrefix}:${idx}`);
        renderFsmGraph();
      });
    });
    // 조건 만들기 도우미
    box.querySelectorAll('[data-cb-kind]').forEach(kindSel => {
      const idx = kindSel.dataset.cbKind;
      const selA = box.querySelector(`[data-cb-a="${idx}"]`);
      const selB = box.querySelector(`[data-cb-b="${idx}"]`);
      const numIn = box.querySelector(`[data-cb-n="${idx}"]`);
      const addBtns = box.querySelectorAll(`[data-cb-add="${idx}"]`);
      const fillB = () => {
        const opts = kindSel.value === 'axis'
          ? positionsOf((project.axes || []).find(a => a.id === selA.value)).map(p => p.id) : [];
        selB.innerHTML = opts.map(o => `<option value="${escapeHtml(o)}">${escapeHtml(o)}</option>`).join('');
        selB.classList.toggle('hidden', !opts.length);
      };
      kindSel.addEventListener('change', () => {
        const targets = condTargets(kindSel.value);
        selA.innerHTML = targets.map(o => `<option value="${escapeHtml(o)}">${escapeHtml(o)}</option>`).join('');
        selA.classList.toggle('hidden', !targets.length);
        fillB();
        numIn.classList.toggle('hidden', !['aiGe', 'aiLe', 'elapsed'].includes(kindSel.value));
        const hasCond = !/^\s*(true)?\s*$/i.test(st.transitions[+idx].condition || '');
        addBtns.forEach(b => {
          b.classList.toggle('hidden', !kindSel.value || (!hasCond && b.dataset.op === '||'));
          b.textContent = !hasCond ? '추가' : b.dataset.op === '||' ? '또는' : '그리고';
        });
        if (kindSel.value && !targets.length && !['dwell', 'always', 'elapsed'].includes(kindSel.value)) showToast('고를 수 있는 대상이 없습니다. [설비 구성]에서 먼저 추가하세요.', 'warn');
      });
      selA.addEventListener('change', fillB);
      addBtns.forEach(addBtn => addBtn.addEventListener('click', () => {
        const clause = condClause(kindSel.value, selA.value, numIn.classList.contains('hidden') ? selB.value : numIn.value.trim());
        if (!clause) { showToast('대상과 값을 정하세요.', false); return; }
        const tr = st.transitions[parseInt(idx, 10)];
        tr.condition = FBExpr.join(tr.condition, clause, addBtn.dataset.op);
        if (!tr.label || tr.label === '전이') tr.label = describeCondition(clause);
        markDirty(true, `전이 조건 추가 (${st.id})`);
        renderFsmGraph();
        renderNodeInspector();
      }));
    });

    box.querySelectorAll('[data-tr-lbl]').forEach(inp => {
      inp.addEventListener('input', () => {
        const idx = parseInt(inp.dataset.trLbl, 10);
        st.transitions[idx].label = inp.value;
        markDirty(true, `전이 라벨 편집 (${st.id})`, `trLbl:${nodeKeyPrefix}:${idx}`);
        renderFsmGraph();
      });
    });
    box.querySelectorAll('[data-tr-del]').forEach(btn => {
      btn.addEventListener('click', () => {
        st.transitions.splice(parseInt(btn.dataset.trDel, 10), 1);
        markDirty(true, `전이 조건 삭제 (${st.id})`);
        renderFsmGraph();
        renderNodeInspector();
      });
    });
  }

  // --- Handshake Bus & Digital Twin ---
  function renderHandshakeBar() {
    const bar = document.getElementById('handshakeBar');
    if (!telemetry?.handshakeSignals) return;

    bar.innerHTML = telemetry.handshakeSignals.map(sig => `
      <div class="hs-chip ${sig.value ? 'on' : ''}" data-sig-id="${sig.id}" data-sig-val="${sig.value}" title="${escapeHtml(sig.description)}">
        <span class="led ${sig.value ? 'on-di' : ''}"></span>
        <span class="mono" style="font-weight:700">${escapeHtml(sig.id)}</span>
        <span>${sig.value ? 'ON' : 'OFF'}</span>
      </div>
    `).join('');

    bar.querySelectorAll('[data-sig-id]').forEach(el => {
      el.addEventListener('click', async () => {
        const cur = el.dataset.sigVal === 'true';
        await postJson('/api/command/signal', { signalId: el.dataset.sigId, value: !cur });
      });
    });
  }

  function renderDigitalTwin() {
    if (!telemetry) return;

    const axReadout = document.getElementById('liveAxisReadout');
    if (axReadout) {
      axReadout.innerHTML = (telemetry.axes || []).map(ax => `
        <div class="axis-mini">
          <div class="axis-mini-top">
            <span>${escapeHtml(ax.id)}</span>
            <span style="color:${ax.isBusy || !ax.isHomed ? '#fbbf24' : '#4ade80'}">${ax.isBusy ? '이동 중' : ax.isHomed ? '멈춤' : '원점 없음'}</span>
          </div>
          <div class="axis-mini-pos">${ax.actualPos.toFixed(2)} ${escapeHtml(ax.unit)}</div>
        </div>
      `).join('');
    }

    const devReadout = document.getElementById('liveDeviceReadout');
    if (devReadout) {
      const cylCards = (telemetry.cylinders || []).map(c => {
        const pct = Math.round((c.strokeRatio || 0) * 100);
        const stLbl = c.isFwdSensor ? 'FWD' : (c.isBwdSensor ? 'BWD' : `${pct}%`);
        const stColor = c.isFwdSensor ? '#38bdf8' : (c.isBwdSensor ? '#94a3b8' : '#fbbf24');
        return `
          <div class="device-mini-card">
            <div class="device-mini-top">
              <span>🔧 ${escapeHtml(c.id)}</span>
              <span style="color:${stColor}">${stLbl}</span>
            </div>
            <div class="device-stroke-track"><div class="device-stroke-fill" style="width:${pct}%;"></div></div>
          </div>`;
      });
      const vacCards = (telemetry.vacuums || []).map(v => {
        const on = !!v.isVacSensor;
        return `
          <div class="device-mini-card ${on ? 'vac-on' : ''}">
            <div class="device-mini-top">
              <span>🌀 ${escapeHtml(v.id)}</span>
              <span style="color:${on ? '#4ade80' : '#94a3b8'}">${on ? 'VAC ON' : 'VAC OFF'}</span>
            </div>
            <div class="mono" style="font-size:11px;color:#cbd5e1;margin-top:2px;">${v.pressureMeasured === false ? '압력 측정 안 함' : `${Number(v.pressureKpa || 0).toFixed(1)} kPa`}</div>
          </div>`;
      });
      devReadout.innerHTML = [...cylCards, ...vacCards].join('');
    }
  }

  // --- Tab 2: Full Hardware, Teaching, Recipe & Interlock CRUD ---
  const jogStep = {}; // 축별로 한 번에 움직일 거리
  function renderHalConfiguration() {
    if (!project) return;
    const axContainer = document.getElementById('axesConfigContainer');

    axContainer.innerHTML = project.axes.map((ax, axIdx) => `
      <div class="axis-card">
        <div class="axis-card-head">
          <span>${escapeHtml(ax.id)} (${escapeHtml(ax.unit)}) — ${escapeHtml(ax.name)}</span>
          <div style="display:flex;gap:8px;align-items:center;">
            <span class="mono" style="color:#38bdf8" id="halAxisPos_${ax.id}">0.00 ${ax.unit}</span>
            <button class="btn btn-sm" data-add-pos="${axIdx}">+ 포지션 추가</button>
          </div>
        </div>
        <div class="axis-jog">
          <button class="btn btn-sm" data-ax-cmd="AxisHome" data-ax-id="${escapeHtml(ax.id)}" title="이 축만 원점을 잡습니다">원점</button>
          <button class="btn btn-sm" data-ax-cmd="AxisMoveRel" data-ax-dir="-1" data-ax-id="${escapeHtml(ax.id)}" data-ax-i="${axIdx}" aria-label="${escapeHtml(ax.id)} 마이너스 방향 이동">◀ −</button>
          <input class="inline-input mono" type="number" min="0" step="any" data-ax-step="${axIdx}" value="${jogStep[ax.id] ?? 1}" aria-label="한 번에 움직일 거리" title="한 번 누를 때 움직일 거리" />
          <span class="subtext">${escapeHtml(ax.unit)}</span>
          <button class="btn btn-sm" data-ax-cmd="AxisMoveRel" data-ax-dir="1" data-ax-id="${escapeHtml(ax.id)}" data-ax-i="${axIdx}" aria-label="${escapeHtml(ax.id)} 플러스 방향 이동">+ ▶</button>
          <button class="btn btn-sm btn-stop" data-ax-cmd="AxisStop" data-ax-id="${escapeHtml(ax.id)}" title="움직이는 축을 멈춥니다 (비상정지가 아닙니다)">멈춤</button>
        </div>
        <div class="pos-edit-row pos-edit-head" aria-hidden="true">
          <span>포지션 이름</span><span>목표 위치 (${escapeHtml(ax.unit)})</span><span>속도 (${escapeHtml(ax.unit)}/s)</span><span>설명</span><span>동작</span>
        </div>
        ${ax.positions.map((p, pIdx) => `
          <div class="pos-edit-row">
            <input class="inline-input mono" data-pos-field="id" data-ax="${axIdx}" data-p="${pIdx}" value="${escapeHtml(p.id)}" />
            <input class="inline-input mono" type="number" step="0.05" data-pos-field="target" data-ax="${axIdx}" data-p="${pIdx}" value="${p.target}" title="목표 위치" />
            <input class="inline-input mono" type="number" step="10" data-pos-field="velocity" data-ax="${axIdx}" data-p="${pIdx}" value="${p.velocity}" title="속도" />
            <input class="inline-input" data-pos-field="description" data-ax="${axIdx}" data-p="${pIdx}" value="${escapeHtml(p.description)}" />
            <div style="display:flex;gap:4px;">
              <button class="btn btn-sm btn-reset" data-jog-ax="${ax.id}" data-jog-pos="${p.id}" title="축을 이 포지션으로 이동합니다">이동</button>
              <button class="btn btn-sm" data-teach-ax="${axIdx}" data-teach-p="${pIdx}" title="축의 지금 위치를 이 포지션의 목표 위치로 저장합니다 (티칭)">Teach</button>
              <button class="btn btn-sm btn-danger-outline" data-del-pos="${axIdx}" data-p="${pIdx}" aria-label="${escapeHtml(p.id)} 삭제">×</button>
            </div>
          </div>
        `).join('')}
      </div>
    `).join('');

    axContainer.querySelectorAll('[data-pos-field]').forEach(inp => {
      inp.addEventListener('change', () => {
        const ax = project.axes[parseInt(inp.dataset.ax, 10)];
        const pos = ax.positions[parseInt(inp.dataset.p, 10)];
        const f = inp.dataset.posField;
        if (f === 'id') {
          const from = pos.id;
          const to = inp.value.trim();
          if (to === from) return;
          const problem = !FBEquipment.NAME_OK.test(to) ? '포지션 이름에는 글자·숫자·밑줄(_)만 쓰고, 숫자로 시작하지 마세요.'
            : ax.positions.some(p => p !== pos && FBRefs.same(p.id, to)) ? `${ax.id}에 '${to}' 포지션이 이미 있습니다.` : null;
          if (problem) { showToast(problem, false); inp.value = from; return; }
          pos.id = to;
          const n = FBRefs.rename(project, 'position', from, to, ax.id);
          markDirty(true, `포지션 이름 변경 (${ax.id}.${from} → ${to})`);
          renderProjectPanels();
          showToast(`${ax.id}.${from} → ${to}${n ? ` · 쓰이는 ${n}곳도 함께 바꿨습니다.` : ''}`, true);
          return;
        }
        if (f === 'target' || f === 'velocity') {
          const v = parseFloat(inp.value);
          if (!Number.isFinite(v)) { showToast('숫자를 적으세요.', false); inp.value = pos[f]; return; }
          pos[f] = v;
        } else pos[f] = inp.value;
        markDirty(true, `서보 티칭 변경 (${ax.id}.${pos.id})`);
      });
    });

    axContainer.querySelectorAll('[data-add-pos]').forEach(btn => {
      btn.addEventListener('click', () => {
        const ax = project.axes[parseInt(btn.dataset.addPos, 10)];
        const newPosId = FBEquipment.uniqueId(ax.positions, `Pos_Custom${ax.positions.length + 1}`);
        ax.positions.push({
          id: newPosId,
          target: Math.min(Math.max(telemetry?.axes?.find(a => a.id === ax.id)?.actualPos ?? 0, ax.softLimitNeg), ax.softLimitPos),
          velocity: Math.min(100, ax.maxVelocity),
          description: '신규 티칭 위치'
        });
        markDirty(true, `티칭 포지션 추가 (${ax.id}.${newPosId})`);
        renderHalConfiguration();
      });
    });

    axContainer.querySelectorAll('[data-teach-ax]').forEach(btn => {
      btn.addEventListener('click', () => {
        const ax = project.axes[parseInt(btn.dataset.teachAx, 10)];
        const pos = ax.positions[parseInt(btn.dataset.teachP, 10)];
        const liveAx = telemetry?.axes?.find(a => a.id === ax.id);
        if (liveAx) {
          if (!liveAx.isHomed && !confirm(`${ax.id}는 아직 원점을 잡지 않아 지금 위치(${liveAx.actualPos}${ax.unit})가 정확하지 않을 수 있습니다. 그래도 저장할까요?`)) return;
          pos.target = Math.round(liveAx.actualPos * 1e4) / 1e4;
          markDirty(true, `엔코더 위치 티칭 (${ax.id}.${pos.id})`);
          renderHalConfiguration();
          showToast(`${ax.id}.${pos.id} 티칭값이 현재 위치(${pos.target}${ax.unit})로 갱신되었습니다. [저장 & 핫리로드]를 눌러 적용하세요.`, true);
        }
      });
    });

    axContainer.querySelectorAll('[data-del-pos]').forEach(btn => {
      btn.addEventListener('click', () => {
        const ax = project.axes[+btn.dataset.delPos];
        const pos = ax.positions[+btn.dataset.p];
        const uses = FBRefs.find(project, 'position', pos.id, ax.id);
        if (uses.length && !confirm(`${ax.id}.${pos.id}은(는) ${uses.length}곳(${uses.slice(0, 3).map(u => u.where).join(', ')}${uses.length > 3 ? ' …' : ''})에서 쓰고 있습니다. 지우면 그곳을 고칠 때까지 시작할 수 없습니다. 그래도 삭제할까요?`)) return;
        ax.positions.splice(+btn.dataset.p, 1);
        markDirty(true, `티칭 포지션 삭제 (${ax.id}.${pos.id})`);
        renderHalConfiguration();
      });
    });

    axContainer.querySelectorAll('[data-ax-step]').forEach(inp => {
      inp.addEventListener('change', () => { jogStep[project.axes[+inp.dataset.axStep].id] = Math.abs(parseFloat(inp.value)) || 1; });
    });
    axContainer.querySelectorAll('[data-ax-cmd]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const step = btn.dataset.axI === undefined ? 0 : Math.abs(parseFloat(axContainer.querySelector(`[data-ax-step="${btn.dataset.axI}"]`).value)) || 0;
        const res = await postJson('/api/command/manual', {
          kind: btn.dataset.axCmd, target: btn.dataset.axId,
          argument: btn.dataset.axCmd === 'AxisMoveRel' ? String(step * +btn.dataset.axDir) : ''
        });
        showToast(res.message, res.accepted);
      });
    });

    axContainer.querySelectorAll('[data-jog-ax]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await postJson('/api/command/manual', {
          kind: 'AxisMoveNamed',
          target: btn.dataset.jogAx,
          argument: btn.dataset.jogPos
        });
        showToast(res.message, res.accepted);
      });
    });

    // Composite Devices manual control
    const devContainer = document.getElementById('devicesManualContainer');
    devContainer.innerHTML = project.devices.map(d => {
      const btns = d.kind === 'DoubleActingCylinder'
        ? `<button class="btn btn-sm" data-dev-kind="Cylinder" data-dev-id="${d.id}" data-dev-arg="Fwd">전진</button>
           <button class="btn btn-sm" data-dev-kind="Cylinder" data-dev-id="${d.id}" data-dev-arg="Bwd">후진</button>`
        : `<button class="btn btn-sm" data-dev-kind="Vacuum" data-dev-id="${d.id}" data-dev-arg="Suction">흡착</button>
           <button class="btn btn-sm" data-dev-kind="Vacuum" data-dev-id="${d.id}" data-dev-arg="Release">파기</button>
           <button class="btn btn-sm" data-dev-kind="Vacuum" data-dev-id="${d.id}" data-dev-arg="Off">끄기</button>`;
      return `
        <div class="dev-row">
          <div><strong>${escapeHtml(d.id)}</strong> <span style="color:#94a3b8;font-size:11px;">${escapeHtml(d.name)}</span></div>
          <div style="display:flex;gap:5px;">${btns}</div>
        </div>
      `;
    }).join('');

    devContainer.querySelectorAll('[data-dev-id]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await postJson('/api/command/manual', {
          kind: btn.dataset.devKind,
          target: btn.dataset.devId,
          argument: btn.dataset.devArg
        });
        showToast(res.message, res.accepted);
      });
    });
  }

  function renderRecipeEditor() {
    if (!project) return;
    const selId = document.getElementById('recipeSelect').value || project.recipes[0]?.id;
    const rcp = project.recipes.find(r => r.id === selId) || project.recipes[0];
    if (!rcp) return;

    const box = document.getElementById('recipeEditorContainer');
    const entries = Object.entries(rcp.parameters);
    box.innerHTML = `
      <div style="display:flex;justify-content:space-between;align-items:center;">
        <strong>활성 레시피 파라미터 편집 (${escapeHtml(rcp.id)})</strong>
        <button class="btn btn-sm" id="editRecipesBtn">레시피 추가 · 비교</button>
      </div>
      <div class="rcp-grid">
        ${entries.map(([k, v]) => `
          <div class="inspector-field">
            <label>${escapeHtml(k)}</label>
            <input type="number" step="0.01" data-rcp-key="${escapeHtml(k)}" value="${v}" />
          </div>
        `).join('')}
      </div>
    `;

    box.querySelectorAll('[data-rcp-key]').forEach(inp => {
      inp.addEventListener('change', () => {
        const v = parseFloat(inp.value);
        if (!Number.isFinite(v)) { showToast('숫자를 적으세요.', false); inp.value = rcp.parameters[inp.dataset.rcpKey]; return; }
        rcp.parameters[inp.dataset.rcpKey] = v;
        markDirty(true, `레시피 파라미터 변경 (${inp.dataset.rcpKey})`);
      });
    });

    document.getElementById('editRecipesBtn').addEventListener('click', () => FBEquipment.open('recipes'));
  }

  const guardText = expr => (String(expr || '').trim() ? `허용: ${FBExpr.describe(expr)}`.replace('허용: ⚠', '⚠') : '⚠ 조건이 비면 아무것도 막지 못합니다');

  function renderInterlockTable() {
    const tbody = document.querySelector('#interlockTable tbody');
    if (!project) return;
    // 대상에 따라 막을 수 있는 동작 (서버 InterlockEngine.KnownOperations와 같은 이름)
    const OPS = {
      axis: [['MoveAny', '모든 이동'], ['MovePositive', '+ 방향 이동'], ['MoveNegative', '− 방향 이동'], ['Home', '원점 복귀']],
      cylinder: [['ActuateFwd', '전진'], ['ActuateBwd', '후진']],
      vacuum: [['Suction', '흡착'], ['Release', '파기']],
      output: [['OutputOn', '켜기'], ['OutputOff', '끄기']]
    };
    const system = [['SystemExecute', '모든 동작']];
    const kindOf = id => {
      if (project.axes.some(a => FBRefs.same(a.id, id))) return 'axis';
      const dev = project.devices.find(d => FBRefs.same(d.id, id));
      if (dev) return isCylinder(dev) ? 'cylinder' : 'vacuum';
      return project.ioPoints.some(p => FBRefs.same(p.id, id) && /O$/.test(p.direction)) ? 'output' : null;
    };
    const opsFor = target => (target === '*' ? [...system, ...Object.values(OPS).flat()] : [...(OPS[kindOf(target)] || Object.values(OPS).flat()), ...system]);
    const opt = (v, l, cur) => `<option value="${escapeHtml(v)}" ${FBRefs.same(v, cur) ? 'selected' : ''}>${escapeHtml(l)}</option>`;
    const missing = (list, cur) => (list.some(([v]) => FBRefs.same(v, cur)) ? '' : `<option value="${escapeHtml(cur)}" selected>⚠ ${escapeHtml(cur)} (없음)</option>`);
    const targets = [['*', '* (설비 전체)'], ...project.axes.map(a => [a.id, a.id]), ...project.devices.map(d => [d.id, d.id]), ...project.ioPoints.filter(p => /O$/.test(p.direction)).map(p => [p.id, p.id])];
    const alarmList = (project.alarms || []).map(a => [String(a.code), `${a.code} ${a.name}`]);

    tbody.innerHTML = project.interlocks.map((r, idx) => {
      const ops = opsFor(r.targetDeviceOrAxis);
      return `
      <tr>
        <td><input class="inline-input mono" data-ilk="id" data-idx="${idx}" value="${escapeHtml(r.id)}" aria-label="인터락 이름" /></td>
        <td><input class="inline-input" data-ilk="name" data-idx="${idx}" value="${escapeHtml(r.name)}" aria-label="설명" /></td>
        <td><select class="inline-input mono" data-ilk="targetDeviceOrAxis" data-idx="${idx}" aria-label="보호 대상">${missing(targets, r.targetDeviceOrAxis)}${targets.map(([v, l]) => opt(v, l, r.targetDeviceOrAxis)).join('')}</select></td>
        <td><select class="inline-input" data-ilk="blockedOperation" data-idx="${idx}" aria-label="막을 동작">${missing(ops, r.blockedOperation)}${ops.map(([v, l]) => opt(v, `${l} (${v})`, r.blockedOperation)).join('')}</select></td>
        <td><input class="inline-input mono" style="color:#38bdf8" data-ilk="guardExpression" data-idx="${idx}" value="${escapeHtml(r.guardExpression)}" aria-label="안전 조건" /><div class="cond-readable" data-ilk-read="${idx}">${escapeHtml(guardText(r.guardExpression))}</div></td>
        <td><select class="inline-input" data-ilk="alarmCode" data-idx="${idx}" aria-label="알람">${missing(alarmList, String(r.alarmCode))}${alarmList.map(([v, l]) => opt(v, l, String(r.alarmCode))).join('')}</select></td>
        <td><input type="checkbox" data-ilk-bool="emergencyAbort" data-idx="${idx}" ${r.emergencyAbort ? 'checked' : ''} aria-label="어긋나면 비상정지" /></td>
        <td><button class="btn btn-sm btn-danger-outline" data-ilk-del="${idx}">삭제</button></td>
      </tr>`;
    }).join('');

    tbody.querySelectorAll('[data-ilk="guardExpression"]').forEach(el => el.addEventListener('input', () => {
      tbody.querySelector(`[data-ilk-read="${el.dataset.idx}"]`).textContent = guardText(el.value);
    }));
    tbody.querySelectorAll('[data-ilk]').forEach(el => {
      el.addEventListener('change', () => {
        const rule = project.interlocks[parseInt(el.dataset.idx, 10)];
        const f = el.dataset.ilk;
        rule[f] = f === 'alarmCode' ? parseInt(el.value, 10) || 0 : el.value.trim();
        if (f === 'targetDeviceOrAxis' && !opsFor(rule.targetDeviceOrAxis).some(([v]) => FBRefs.same(v, rule.blockedOperation))) {
          rule.blockedOperation = opsFor(rule.targetDeviceOrAxis)[0][0];
        }
        markDirty(true, `안전 인터락 변경 (${rule.id})`);
        if (f === 'targetDeviceOrAxis') renderInterlockTable();
      });
    });

    tbody.querySelectorAll('[data-ilk-bool]').forEach(chk => {
      chk.addEventListener('change', () => {
        const rule = project.interlocks[parseInt(chk.dataset.idx, 10)];
        rule.emergencyAbort = chk.checked;
        markDirty(true, `안전 인터락 비상차단 변경 (${rule.id})`);
      });
    });

    tbody.querySelectorAll('[data-ilk-del]').forEach(btn => {
      btn.addEventListener('click', () => {
        const idx = parseInt(btn.dataset.ilkDel, 10);
        const delId = project.interlocks[idx]?.id || '';
        project.interlocks.splice(idx, 1);
        markDirty(true, `안전 인터락 삭제 (${delId})`);
        renderInterlockTable();
      });
    });
  }

  function addNewInterlockRow() {
    const newId = FBEquipment.uniqueId(project.interlocks, `INTLK_CUSTOM_${project.interlocks.length + 1}`);
    const door = project.ioPoints.find(p => p.direction === 'DI' && /door|문/i.test(`${p.id}${p.description}`)) || project.ioPoints.find(p => p.direction === 'DI');
    project.interlocks.push({
      id: newId,
      name: '새 인터락 — 설명을 적으세요',
      targetDeviceOrAxis: project.axes[0]?.id || '*',
      blockedOperation: project.axes.length ? 'MoveAny' : 'SystemExecute',
      guardExpression: door?.id || 'true',
      alarmCode: project.alarms?.find(a => a.severity === 'Heavy')?.code || project.alarms?.[0]?.code || 0,
      emergencyAbort: false
    });
    markDirty(true, `안전 인터락 추가 (${newId})`);
    renderInterlockTable();
  }

  // --- Tab 4: Field Drivers & SECS/GEM ---
  // ===== 실장비 연결 · I/O 주소 매핑 (equipment.plantMode, ioPoints[].driverId/address) =====
  // 실장비 입출력을 지원하는 프로토콜: 주소 예시와 자동으로 채울 때 쓸 주소. 맞는 주소인지는 서버가 검사한다.
  const pad2 = n => String(n).padStart(2, '0');
  const s7Bit = (db, c) => `DB${db}.DBX${c >> 3}.${c & 7}`;
  const xgtBit = word => c => `M${pad2(Math.floor((word + (c >> 4)) / 100))}${pad2((word + (c >> 4)) % 100)}${(c & 15).toString(16).toUpperCase()}`;
  const REAL_IO = [
    {
      match: /modbus/i, name: 'Modbus TCP', port: 502, endpoint: '192.168.0.10:502',
      hint: { DI: 'DI:0 또는 COIL:0', DO: 'COIL:0', AI: 'IR:0 또는 HR:0', AO: 'HR:0' }, reg: ['HR:100', 'HR:150', 'IR:200'],
      auto: { DI: c => `DI:${c}`, DO: c => `COIL:${c}`, AI: c => `IR:${c}`, AO: c => `HR:${c}` },
      axis: n => ({ targetPosRegister: `HR:${100 + n * 2}`, actualPosRegister: `IR:${200 + n * 2}` })
    },
    {
      match: /melsec|mc3e/i, name: 'MELSEC MC 3E', port: 5007, endpoint: '192.168.0.10:5007',
      hint: { DI: 'X:0x1F 또는 M:200', DO: 'Y:0x10 또는 M:400', AI: 'D:100', AO: 'D:200' }, reg: ['D:100', 'D:150', 'D:200'],
      auto: { DI: c => `M:${200 + c}`, DO: c => `M:${500 + c}`, AI: c => `D:${1000 + c}`, AO: c => `D:${1100 + c}` },
      axis: n => ({ targetPosRegister: `D:${100 + n * 2}`, actualPosRegister: `D:${200 + n * 2}` })
    },
    {
      match: /siemens|^s7/i, name: 'Siemens S7', port: 102, endpoint: '192.168.0.10:102/0/1',
      hint: { DI: 'DB10.DBX0.0 또는 I0.0', DO: 'DB11.DBX0.0 또는 Q0.0', AI: 'DB12.DBW0 또는 IW64', AO: 'DB13.DBW0 또는 QW80' }, reg: ['DB14.DBD0', 'DB14.DBD8', 'DB15.DBD0'],
      auto: { DI: c => s7Bit(10, c), DO: c => s7Bit(11, c), AI: c => `DB12.DBW${c * 2}`, AO: c => `DB13.DBW${c * 2}` },
      axis: n => ({ targetPosRegister: `DB14.DBD${n * 4}`, actualPosRegister: `DB15.DBD${n * 4}` })
    },
    {
      match: /xgt|lsis/i, name: 'LS XGT FEnet', port: 2004, endpoint: '192.168.0.10:2004',
      hint: { DI: 'M0010A (워드 10, 비트 A)', DO: 'M01000', AI: 'D100', AO: 'D200' }, reg: ['D300', 'D350', 'D400'],
      // 출력 워드는 PC가 통째로 쓰므로 입력과 다른 워드에 둔다
      auto: { DI: xgtBit(0), DO: xgtBit(100), AI: c => `D${100 + c}`, AO: c => `D${200 + c}` },
      axis: n => ({ targetPosRegister: `D${300 + n * 2}`, actualPosRegister: `D${400 + n * 2}` })
    }
  ];
  const REAL_IO_NAMES = REAL_IO.map(x => x.name).join(', ');
  const realIoProtocol = proto => REAL_IO.find(x => x.match.test(proto || '')) || null;

  function renderRealIoMapping() {
    if (!project) return;
    const body = document.getElementById('realIoTableBody');
    const modeSel = document.getElementById('plantModeSelect');
    if (!body || !modeSel) return;
    modeSel.value = project.equipment.plantMode === 'Real' ? 'Real' : 'Simulation';
    const drivers = project.fieldDrivers || [];
    const points = (project.ioPoints || []).filter(p => ['DI', 'DO', 'AI', 'AO'].includes(p.direction));
    body.innerHTML = points.map(p => {
      const idx = project.ioPoints.indexOf(p);
      const drv = drivers.find(d => d.id === p.driverId);
      const placeholder = (realIoProtocol(drv?.protocol) || REAL_IO[0]).hint[p.direction];
      return `
      <tr>
        <td class="mono">${escapeHtml(p.id)}</td>
        <td class="mono">${p.direction}${p.channel}</td>
        <td>${escapeHtml(p.description || '')}</td>
        <td>
          <select class="inline-input" data-rio-driver="${idx}">
            <option value="">— 없음 —</option>
            ${drivers.map(d => `<option value="${escapeHtml(d.id)}" ${d.id === p.driverId ? 'selected' : ''}>${escapeHtml(d.id)} (${escapeHtml(d.protocol)}${d.useLoopbackSimulation ? ', 가상' : ''})</option>`).join('')}
          </select>
        </td>
        <td><input class="inline-input mono" data-rio-addr="${idx}" value="${escapeHtml(p.address || '')}" placeholder="${placeholder}" /></td>
        <td class="mono" data-rio-live="${escapeHtml(p.id)}">-</td>
      </tr>`;
    }).join('') || '<tr><td colspan="6" class="subtext">입출력이 없습니다.</td></tr>';

    body.querySelectorAll('[data-rio-driver]').forEach(sel => sel.addEventListener('change', () => {
      project.ioPoints[+sel.dataset.rioDriver].driverId = sel.value || null;
      markDirty(true, `I/O 드라이버 지정 (${project.ioPoints[+sel.dataset.rioDriver].id})`);
      renderRealIoMapping();
    }));
    body.querySelectorAll('[data-rio-addr]').forEach(inp => inp.addEventListener('input', () => {
      project.ioPoints[+inp.dataset.rioAddr].address = inp.value.trim() || null;
      markDirty(true, `I/O 주소 변경 (${project.ioPoints[+inp.dataset.rioAddr].id})`, `rioAddr:${inp.dataset.rioAddr}`);
      renderRealIoNotice();
    }));
    renderRealAxisMapping();
    renderRealIoNotice();
  }

  // 축 ↔ PLC 위치결정 연결 (axes[].motion)
  const AXIS_SIGNAL_FIELDS = [
    { key: 'homeStartDo', dir: 'DO', required: true }, { key: 'homeDoneDi', dir: 'DI', required: true },
    { key: 'moveStartDo', dir: 'DO', required: true }, { key: 'busyDi', dir: 'DI', required: true },
    { key: 'stopDo', dir: 'DO', required: false }, { key: 'alarmDi', dir: 'DI', required: false }
  ];
  function renderRealAxisMapping() {
    const body = document.getElementById('realAxisTableBody');
    if (!body || !project) return;
    const drivers = project.fieldDrivers || [];
    const ioOpts = dir => (project.ioPoints || []).filter(p => p.direction === dir).map(p => p.id);
    body.innerHTML = (project.axes || []).map((ax, i) => {
      const m = ax.motion || {};
      const reg = (realIoProtocol(drivers.find(d => d.id === m.driverId)?.protocol) || REAL_IO[0]).reg;
      const sel = f => `<td><select class="inline-input mono" data-rax="${i}" data-rax-key="${f.key}">
          <option value="">—</option>${ioOpts(f.dir).map(id => `<option value="${escapeHtml(id)}" ${id === m[f.key] ? 'selected' : ''}>${escapeHtml(id)}</option>`).join('')}</select></td>`;
      return `<tr>
        <td class="mono">${escapeHtml(ax.id)}</td>
        <td><select class="inline-input" data-rax="${i}" data-rax-key="driverId"><option value="">— 연결 안 함 —</option>${drivers.map(d => `<option value="${escapeHtml(d.id)}" ${d.id === m.driverId ? 'selected' : ''}>${escapeHtml(d.id)}</option>`).join('')}</select></td>
        ${AXIS_SIGNAL_FIELDS.map(sel).join('')}
        <td><input class="inline-input mono" data-rax="${i}" data-rax-key="targetPosRegister" value="${escapeHtml(m.targetPosRegister || '')}" placeholder="${reg[0]}" /></td>
        <td><input class="inline-input mono" data-rax="${i}" data-rax-key="targetVelRegister" value="${escapeHtml(m.targetVelRegister || '')}" placeholder="${reg[1]}" /></td>
        <td><input class="inline-input mono" data-rax="${i}" data-rax-key="actualPosRegister" value="${escapeHtml(m.actualPosRegister || '')}" placeholder="${reg[2]}" /></td>
        <td><input class="inline-input mono" type="number" min="1" data-rax="${i}" data-rax-key="countsPerUnit" value="${m.countsPerUnit ?? 1000}" title="위치 1${escapeHtml(ax.unit || 'mm')}당 PLC 값 (예: 0.001${escapeHtml(ax.unit || 'mm')} 단위면 1000)" /></td>
        <td><select class="inline-input" data-rax="${i}" data-rax-key="wordOrder" title="32비트 값의 앞뒤 순서. 위치가 엉뚱한 큰 숫자로 보이면 바꿔 보세요."><option value="LowHigh" ${m.wordOrder !== 'HighLow' ? 'selected' : ''}>하위 먼저</option><option value="HighLow" ${m.wordOrder === 'HighLow' ? 'selected' : ''}>상위 먼저</option></select></td>
        <td><input class="inline-input mono" type="number" min="1" data-rax="${i}" data-rax-key="homeTimeoutS" value="${Math.round((m.homeTimeoutMs ?? 60000) / 1000)}" title="이 시간 안에 원점 완료가 오지 않으면 알람을 냅니다" /></td>
        <td class="mono" data-rax-live="${escapeHtml(ax.id)}">-</td>
      </tr>`;
    }).join('') || '<tr><td colspan="15" class="subtext">축이 없습니다.</td></tr>';
    body.querySelectorAll('[data-rax]').forEach(el => el.addEventListener('change', () => {
      const ax = project.axes[+el.dataset.rax];
      const key = el.dataset.raxKey;
      if (key === 'driverId' && !el.value) { ax.motion = null; renderRealAxisMapping(); }
      else {
        ax.motion = ax.motion || { countsPerUnit: 1000, wordOrder: 'LowHigh', homeTimeoutMs: 60000 };
        const val = el.value.trim();
        if (key === 'homeTimeoutS') ax.motion.homeTimeoutMs = Math.max(1, parseFloat(val) || 60) * 1000;
        else ax.motion[key] = key === 'countsPerUnit'
          ? (parseFloat(val) || 1000)
          : ((key === 'stopDo' || key === 'targetVelRegister' || key === 'alarmDi') ? (val || null) : val);
      }
      markDirty(true, `축 연결 변경 (${ax.id}.${key})`);
      renderRealIoNotice();
    }));
  }

  function autoCreateAxisSignals() {
    if (!project) return;
    project.fieldDrivers = project.fieldDrivers || [];
    const drv = project.fieldDrivers.find(d => realIoProtocol(d.protocol));
    if (!drv) { showToast(`실장비를 지원하는 드라이버(${REAL_IO_NAMES})가 없습니다. 먼저 [+ 드라이버 추가]로 만드세요.`, false); return; }
    const proto = realIoProtocol(drv.protocol);
    const nextCh = dir => { const used = new Set(project.ioPoints.filter(p => p.direction === dir).map(p => p.channel)); let c = 0; while (used.has(c)) c++; return c; };
    let created = 0;
    (project.axes || []).forEach((ax, n) => {
      if (ax.motion?.driverId) return;
      const add = (suffix, dir, desc) => {
        const id = `${dir}_${ax.id}_${suffix}`;
        if (!project.ioPoints.some(p => p.id === id)) {
          const ch = nextCh(dir);
          if (ch > 255) return id;
          const addr = proto.auto[dir](ch);
          project.ioPoints.push({ id, direction: dir, channel: ch, description: `${ax.id} ${desc}`, defaultSimValue: 0, driverId: drv.id, address: addr });
          created++;
        }
        return id;
      };
      ax.motion = {
        driverId: drv.id,
        homeStartDo: add('HomeReq', 'DO', '원점 시작 요청'),
        homeDoneDi: add('HomeDone', 'DI', '원점 완료'),
        moveStartDo: add('MoveReq', 'DO', '이동 시작 요청'),
        busyDi: add('Busy', 'DI', '이동 중'),
        ...proto.axis(n),
        countsPerUnit: 1000, wordOrder: 'LowHigh', homeTimeoutMs: 60000
      };
    });
    markDirty(true, `축 신호 자동 만들기 (${created}점)`);
    renderRealIoMapping();
    showToast(`축 신호 ${created}점과 위치 레지스터를 만들었습니다. 채널·주소·레지스터 번호를 PLC 프로그램과 꼭 맞추세요.`, 'warn');
  }

  // 실장비로 저장하기 전에 고칠 것: 서버 검증 결과에서 실장비 항목만 고른다
  function realIoClientIssues() {
    if (project?.equipment.plantMode !== 'Real') return [];
    return projectIssues.filter(x => /^VAL_(REAL_|HEARTBEAT)/.test(x.code)).map(x => x.message);
  }

  // 편집할 때마다 서버가 검사한 결과가 온다. null이면 검사하지 못한 것(연결 끊김 등)이다.
  function showProjectIssues(issues) {
    projectIssues = issues || [];
    const errors = projectIssues.filter(x => x.severity === 'Error').length;
    const badge = document.getElementById('issueBadge');
    badge.classList.toggle('hidden', !errors);
    badge.textContent = `⚠ 고칠 것 ${errors}건`;
    renderRealIoNotice();
  }

  function renderRealIoNotice() {
    const box = document.getElementById('realIoNotice');
    if (!box || !project) return;
    const issues = realIoClientIssues();
    const serverProblems = telemetry?.realPlantMode ? (telemetry.realIoProblems || []) : [];
    const lines = [...issues, ...serverProblems];
    box.classList.toggle('hidden', lines.length === 0);
    box.innerHTML = lines.length
      ? `<strong>${issues.length ? `⚠ 실장비로 저장하기 전에 고칠 것 ${issues.length}건` : 'ℹ 확인'}</strong><ul>${lines.slice(0, 12).map(l => `<li>${escapeHtml(l)}</li>`).join('')}</ul>${lines.length > 12 ? `<div class="subtext">외 ${lines.length - 12}건</div>` : ''}`
      : '';
  }

  function renderRealIoLiveValues() {
    for (const ax of telemetry?.axes || []) {
      const td = document.querySelector(`[data-rax-live="${CSS.escape(ax.id)}"]`);
      if (td) td.textContent = `${ax.isHomed ? '원점 OK' : '원점 없음'} · ${Number(ax.actualPos).toFixed(2)}`;
    }
    const states = new Map((telemetry?.ioStates || []).map(i => [i.id, i]));
    document.querySelectorAll('[data-rio-live]').forEach(td => {
      const item = states.get(td.dataset.rioLive);
      if (!item) { td.textContent = '-'; td.classList.remove('badge-ok'); return; }
      if (item.direction === 'AI' || item.direction === 'AO') {
        td.textContent = item.analogValue !== null && item.analogValue !== undefined ? Number(item.analogValue).toFixed(2) : '0.00';
        td.classList.toggle('badge-ok', Math.abs(item.analogValue || 0) > 1e-6);
      } else {
        td.textContent = item.value ? 'ON' : 'OFF';
        td.classList.toggle('badge-ok', !!item.value);
      }
    });
  }

  function bindRealIoControls() {
    document.getElementById('plantModeSelect')?.addEventListener('change', e => {
      if (!project) return;
      project.equipment.plantMode = e.target.value;
      markDirty(true, `설비 모드 변경 (${e.target.value === 'Real' ? '실장비' : '가상 설비'})`);
      renderRealIoNotice();
      showToast(e.target.value === 'Real'
        ? '실장비 모드로 바꿨습니다. 모든 입출력의 드라이버·주소를 확인한 뒤 [정지] 상태에서 [💾 저장]하세요. 저장하면 가상 설비가 꺼지고 출력이 실제 장비로 나갑니다.'
        : '가상 설비 모드로 바꿨습니다. [💾 저장]하면 실제 장비와의 입출력이 멈추고 가상 설비가 센서 값을 만듭니다.', 'warn');
    });
    document.getElementById('autoAxisSignalsBtn')?.addEventListener('click', autoCreateAxisSignals);
    document.getElementById('autoMapIoBtn')?.addEventListener('click', () => {
      if (!project) return;
      project.fieldDrivers = project.fieldDrivers || [];
      let drv = project.fieldDrivers.find(d => realIoProtocol(d.protocol) && !d.useLoopbackSimulation) || project.fieldDrivers.find(d => realIoProtocol(d.protocol));
      let created = false;
      if (!drv) {
        // 쓸 수 있는 드라이버가 없으면 Modbus 드라이버를 하나 만든다 (주소는 PLC에 맞게 고쳐야 함)
        drv = { id: 'PLC1', name: '현장 PLC (Modbus TCP)', protocol: 'ModbusTcp', endpoint: '192.168.0.10:502', enabled: true, useLoopbackSimulation: false, pollIntervalMs: 20 };
        project.fieldDrivers.push(drv);
        created = true;
        renderFieldDriversConfig();
      }
      let n = 0;
      for (const p of project.ioPoints || []) {
        const auto = realIoProtocol(drv.protocol).auto[p.direction];
        if (!auto || p.address) continue;
        p.driverId = drv.id;
        p.address = auto(p.channel);
        n++;
      }
      markDirty(true, `I/O 주소 자동 채우기 (${n}점)`);
      renderRealIoMapping();
      showToast((created ? `Modbus 드라이버 '${drv.id}'(${drv.endpoint})를 만들었습니다 — 아래 통신 설정에서 PLC 주소로 고치세요. ` : '')
        + (n ? `${n}점에 ${drv.id}(${realIoProtocol(drv.protocol).name}) 주소를 채널 순서대로 채웠습니다. 실제 배선표와 맞는지 꼭 확인하세요.` : '비어 있는 주소가 없습니다.'), created ? 'warn' : true);
    });
  }

  function renderFieldDriversConfig() {
    const container = document.getElementById('driverCardsContainer');
    if (!project || !container) return;
    project.fieldDrivers = project.fieldDrivers || [];
    const protocols = [
      'ModbusTcp', 'MelsecMc3E', 'SiemensS7', 'LsXgtFenet',
      'CCLinkIe', 'DeviceNet', 'ProfinetIo', 'FanucFocas',
      'OpcUa', 'AjinAxl', 'AcsMotion', 'EtherCatMaster', 'MotionBoardSdk', 'SecsGemHsms'
    ];

    container.innerHTML = project.fieldDrivers.map((d, idx) => `
      <div class="drv-card">
        <div class="drv-head">
          <input class="inline-input mono" style="flex:0 1 150px;font-weight:700;" data-drv-id="${idx}" value="${escapeHtml(d.id)}" aria-label="드라이버 이름" title="드라이버 이름. 바꾸면 I/O·축 연결도 함께 바뀝니다" />
          <input class="inline-input" style="flex:1;" data-drv="name" data-idx="${idx}" value="${escapeHtml(d.name)}" aria-label="설명" />
          <span class="badge-ok mono" id="drvStatus_${d.id}">READY</span>
        </div>
        <div class="drv-meta">
          <select class="inline-input" data-drv="protocol" data-idx="${idx}">
            <optgroup label="실장비 입출력 지원">${protocols.filter(realIoProtocol).map(p => `<option value="${p}" ${p === d.protocol ? 'selected' : ''}>${realIoProtocol(p).name}</option>`).join('')}</optgroup>
            <optgroup label="가상 시험·상위 통신">${protocols.filter(p => !realIoProtocol(p)).map(p => `<option value="${p}" ${p === d.protocol ? 'selected' : ''}>${p}</option>`).join('')}</optgroup>
          </select>
          <input class="inline-input mono" data-drv="endpoint" data-idx="${idx}" value="${escapeHtml(d.endpoint)}" placeholder="${realIoProtocol(d.protocol)?.endpoint || 'IP:Port 또는 SDK URI'}" title="${/s7/i.test(d.protocol) ? 'IP:포트/랙/슬롯 (S7-1200·1500은 /0/1, S7-300은 /0/2)' : 'IP 주소와 포트'}" />
          <label style="font-size:11px;display:flex;align-items:center;gap:4px;" title="PLC를 읽는 주기">주기 <input class="inline-input mono" style="width:62px;" type="number" min="10" step="10" data-drv="pollIntervalMs" data-idx="${idx}" value="${d.pollIntervalMs ?? 50}" />ms</label>
          <label style="font-size:11px;display:flex;align-items:center;gap:4px;">
            <input type="checkbox" data-drv-bool="useLoopbackSimulation" data-idx="${idx}" ${d.useLoopbackSimulation ? 'checked' : ''} /> 가상 (Loopback)
          </label>
          <div style="display:flex;gap:5px;align-items:center;">
            <label style="font-size:11px;display:flex;align-items:center;gap:4px;">
              <input type="checkbox" data-drv-bool="enabled" data-idx="${idx}" ${d.enabled ? 'checked' : ''} /> 활성
            </label>
            <button class="btn btn-sm btn-danger-outline" data-drv-del="${idx}">삭제</button>
          </div>
        </div>
        <div class="drv-stats">
          <span id="drvCounters_${d.id}">TX: 0 | RX: 0 | ERR: 0</span>
          <span id="drvAct_${d.id}">Waiting...</span>
        </div>
        <div class="hex-badge" id="drvHex_${d.id}">HEX: -</div>
      </div>
    `).join('');

    container.querySelectorAll('[data-drv]').forEach(el => {
      el.addEventListener('change', () => {
        const drv = project.fieldDrivers[parseInt(el.dataset.idx, 10)];
        const key = el.dataset.drv;
        if (key === 'pollIntervalMs') { drv[key] = Math.max(10, parseInt(el.value, 10) || 50); el.value = drv[key]; }
        else if (key === 'protocol') {
          // 포트가 이전 프로토콜의 기본값이면 새 프로토콜의 기본값으로 바꾼다
          const from = realIoProtocol(drv.protocol);
          const to = realIoProtocol(el.value);
          if (from && to && from !== to) drv.endpoint = drv.endpoint.split('/')[0].replace(new RegExp(`:${from.port}$`), `:${to.port}`) + (to.port === 102 ? '/0/1' : '');
          drv.protocol = el.value;
        } else drv[key] = el.value.trim();
        markDirty(true, `통신 드라이버 변경 (${drv.id})`);
        if (key === 'protocol') renderFieldDriversConfig();
        renderRealIoMapping();
      });
    });
    container.querySelectorAll('[data-drv-id]').forEach(el => {
      el.addEventListener('change', () => {
        const drv = project.fieldDrivers[+el.dataset.drvId];
        const from = drv.id;
        const to = el.value.trim();
        if (to === from) return;
        const problem = !to ? '드라이버 이름을 비울 수 없습니다.' : project.fieldDrivers.some(d => d !== drv && FBRefs.same(d.id, to)) ? `'${to}' 드라이버는 이미 있습니다.` : null;
        if (problem) { showToast(problem, false); el.value = from; return; }
        drv.id = to;
        const n = FBRefs.rename(project, 'driver', from, to);
        markDirty(true, `드라이버 이름 변경 (${from} → ${to})`);
        renderFieldDriversConfig();
        renderRealIoMapping();
        showToast(`${from} → ${to}${n ? ` · 연결된 ${n}곳도 함께 바꿨습니다.` : ''}`, true);
      });
    });
    container.querySelectorAll('[data-drv-bool]').forEach(chk => {
      chk.addEventListener('change', () => {
        const drv = project.fieldDrivers[parseInt(chk.dataset.idx, 10)];
        drv[chk.dataset.drvBool] = chk.checked;
        markDirty(true, `통신 드라이버 옵션 변경 (${drv.id})`);
        renderRealIoNotice();
      });
    });
    container.querySelectorAll('[data-drv-del]').forEach(btn => {
      btn.addEventListener('click', () => {
        const idx = parseInt(btn.dataset.drvDel, 10);
        const delId = project.fieldDrivers[idx]?.id || '';
        const uses = FBRefs.find(project, 'driver', delId);
        if (uses.length && !confirm(`${delId} 드라이버는 ${uses.length}곳(${uses.slice(0, 3).map(u => u.where).join(', ')}${uses.length > 3 ? ' …' : ''})에서 쓰고 있습니다. 그래도 삭제할까요?`)) return;
        project.fieldDrivers.splice(idx, 1);
        markDirty(true, `통신 드라이버 삭제 (${delId})`);
        renderFieldDriversConfig();
        renderRealIoMapping();
      });
    });
  }

  function addNewFieldDriver() {
    project.fieldDrivers = project.fieldDrivers || [];
    const newId = FBEquipment.uniqueId(project.fieldDrivers, `DRV_PLC_${project.fieldDrivers.length + 1}`);
    project.fieldDrivers.push({
      id: newId,
      name: '신규 외부 설비 통신 드라이버',
      protocol: 'ModbusTcp',
      endpoint: '192.168.10.50:502',
      enabled: true,
      useLoopbackSimulation: true,
      pollIntervalMs: 50
    });
    markDirty(true, `통신 드라이버 추가 (${newId})`);
    renderFieldDriversConfig();
    renderRealIoMapping();
  }

  // --- Tab 3: Codegen ---
  async function refreshCodegen() {
    codegenReport = await postJson('/api/codegen/preview', {});
    const valBox = document.getElementById('validationSummary');
    valBox.className = 'validation-box valid';
    valBox.textContent = codegenReport.isValid
      ? `정적 검증 통과 (오류 0건, 경고 ${codegenReport.issues.length}건) — 생성된 C# Partial Class 파일 ${codegenReport.generatedFiles.length}개`
      : `정적 검증 오류: ${codegenReport.issues.map(i => i.message).join(' | ')}`;
    renderCodeTabs();
  }

  function renderCodeTabs() {
    if (!codegenReport?.generatedFiles?.length) return;
    if (selectedCodeFileIndex >= codegenReport.generatedFiles.length) selectedCodeFileIndex = 0;
    const tabs = document.getElementById('codeFileTabs');
    tabs.innerHTML = codegenReport.generatedFiles.map((f, idx) => `
      <button class="btn btn-sm ${idx === selectedCodeFileIndex ? 'btn-reset' : ''}" data-code-idx="${idx}">
        ${escapeHtml(f.fileName)}
      </button>
    `).join('');

    tabs.querySelectorAll('[data-code-idx]').forEach(btn => {
      btn.addEventListener('click', () => {
        selectedCodeFileIndex = parseInt(btn.dataset.codeIdx, 10);
        renderCodeTabs();
      });
    });

    document.getElementById('codeViewerContent').textContent =
      codegenReport.generatedFiles[selectedCodeFileIndex]?.content || '';
  }

  // --- Tab 3: Project Version Snapshots & Semantic Diff ---
  async function loadSnapshots() {
    const sel = document.getElementById('snapshotSelect');
    if (!sel) return;
    const resp = await fetch('/api/snapshots');
    const list = await resp.json();
    sel.innerHTML = list.map(s => {
      const dt = new Date(s.createdAtUtc).toLocaleTimeString('ko-KR', { hour12: false });
      return `<option value="${escapeHtml(s.snapshotId)}">${escapeHtml(s.label)} (${dt} | ${escapeHtml(s.authorRole)})</option>`;
    }).join('');
  }

  async function createNewSnapshot() {
    const lbl = prompt('저장할 스냅샷 버전 이름 (예: Pre_Tune_v1):', 'Engineer_Checkpoint');
    if (!lbl) return;
    const res = await postJson('/api/snapshots', { label: lbl.trim() });
    if (res.accepted) {
      await loadSnapshots();
      showToast(`버전 스냅샷 '${lbl}'이 저장되었습니다.`, true);
    } else {
      showToast(res.message || '스냅샷 저장 실패', false);
    }
  }

  async function compareWithSnapshot() {
    const snapId = document.getElementById('snapshotSelect')?.value;
    if (!snapId || !project) return;
    const diff = await postJson('/api/snapshots/diff', { snapshotId: snapId, candidateProject: project });
    const summaryBox = document.getElementById('diffSemanticSummary');
    const tbody = document.querySelector('#semanticDiffTable tbody');
    const uniBox = document.getElementById('unifiedDiffViewer');

    if (summaryBox) {
      summaryBox.className = `validation-box ${diff.totalChanges === 0 ? 'valid' : ''}`;
      summaryBox.innerHTML = `<strong>${escapeHtml(diff.baselineLabel)}</strong> 대비 총 <strong>${diff.totalChanges}건</strong>의 엔지니어링 구성 변경점이 감지되었습니다.`;
    }
    if (tbody) {
      tbody.innerHTML = (diff.semanticChanges || []).map(c => `
        <tr>
          <td><strong>${escapeHtml(c.category)}</strong></td>
          <td><span class="verdict-pill ${c.changeType === 'Removed' ? 'verdict-fail' : 'verdict-pass'}">${escapeHtml(c.changeType)}</span></td>
          <td class="mono">${escapeHtml(c.path)}</td>
          <td class="mono" style="color:#fca5a5">${escapeHtml(c.beforeValue)}</td>
          <td class="mono" style="color:#86efac">${escapeHtml(c.afterValue)}</td>
        </tr>
      `).join('');
    }
    if (uniBox) {
      uniBox.textContent = diff.unifiedDiffText || '';
    }
  }

  async function restoreSelectedSnapshot() {
    const snapId = document.getElementById('snapshotSelect')?.value;
    if (!snapId) return;
    if (!confirm('선택한 스냅샷으로 설비 프로젝트 전체를 복원하시겠습니까?')) return;
    const res = await postJson('/api/snapshots/restore', { snapshotId: snapId });
    if (res.accepted) {
      await loadProject();
      await refreshCodegen();
      showToast(res.message, true);
    } else {
      showToast(res.message || '스냅샷 복원 실패', false);
    }
  }

  // --- Tab 8: Machine Vision Fiducial Pipeline & 3-Point Hand-Eye Calibration ---
  async function loadVisionState() {
    try {
      const resp = await fetch('/api/vision/state');
      const data = await resp.json();
      if (data.calibration) {
        calPointsDraft = (data.calibration.calibrationPoints || []).map(p => ({ ...p }));
        renderCalibrationEditor(data.calibration);
      }
      if (data.latest) {
        viewingArchivedBmp = false;
        renderVisionInspectionRecord(data.latest, data.stats);
      }
      renderVisionArchiveTable(data.archivedNg || []);
    } catch {
      // Ignore if server restarting
    }
  }

  async function triggerManualVision(payload) {
    viewingArchivedBmp = false;
    const res = await postJson('/api/vision/inspect', payload);
    if (res.accepted && res.record) {
      await loadVisionState();
      const img = document.getElementById('visionLiveImg');
      if (img) img.src = `/api/vision/latest.bmp?t=${Date.now()}`;
      showToast(`[${res.record.inspectionId}] ${res.record.verdictCode}: ${res.record.verdictDetail}`, res.record.passed);
    }
  }

  function renderVisionInspectionRecord(rec, stats) {
    if (!rec) return;
    const yieldEl = document.getElementById('visionYieldBadge');
    if (yieldEl && stats) {
      const yPct = stats.total > 0 ? ((stats.pass / stats.total) * 100).toFixed(1) : '100.0';
      yieldEl.textContent = `YIELD ${yPct}% (OK ${stats.pass} / NG ${stats.ng})`;
      yieldEl.className = `mono ${stats.ng > 0 ? 'badge-err' : 'badge-ok'}`;
    }

    const banner = document.getElementById('visionVerdictBanner');
    if (banner) {
      banner.className = `validation-box ${rec.passed ? 'valid' : ''}`;
      banner.style.borderColor = rec.passed ? '#22c55e' : '#f85149';
      banner.innerHTML = `<strong>[${escapeHtml(rec.inspectionId)}] ${rec.passed ? 'PASS (정렬 양호)' : 'NG (불량 알람 #3001)'} — ${escapeHtml(rec.verdictCode)}</strong><br/>${escapeHtml(rec.verdictDetail)}`;
    }

    const grid = document.getElementById('visionMetricsGrid');
    if (grid) {
      grid.innerHTML = `
        <div class="axis-mini"><div class="axis-mini-top"><span>보정 ΔX / ΔY</span></div><div class="axis-mini-pos">${rec.offsetDxMm >= 0 ? '+' : ''}${rec.offsetDxMm.toFixed(3)} / ${rec.offsetDyMm >= 0 ? '+' : ''}${rec.offsetDyMm.toFixed(3)} mm</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>회전 보정 Δθ</span></div><div class="axis-mini-pos">${rec.offsetDThetaDeg >= 0 ? '+' : ''}${rec.offsetDThetaDeg.toFixed(3)} °</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>ZNCC 일치율 (L/R)</span></div><div class="axis-mini-pos">${(rec.primaryScore * 100).toFixed(1)}% / ${(rec.secondaryScore * 100).toFixed(1)}%</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>표면 이물 / 연산시간</span></div><div class="axis-mini-pos">${rec.defectPixelCount} px | ${rec.processingTimeMs.toFixed(2)} ms</div></div>
      `;
    }

    if (!viewingArchivedBmp && rec.inspectionId !== lastSeenVisionId) {
      lastSeenVisionId = rec.inspectionId;
      const img = document.getElementById('visionLiveImg');
      if (img) img.src = `/api/vision/latest.bmp?id=${encodeURIComponent(rec.inspectionId)}&t=${Date.now()}`;
      const cap = document.getElementById('visionImgCaption');
      if (cap) cap.textContent = `실시간 뷰포트 [${rec.inspectionId}] 중심=(${rec.centerU.toFixed(2)}, ${rec.centerV.toFixed(2)})px | Sobel=${rec.sobelEdgeStrength}`;
    }
  }

  function renderVisionArchiveTable(records) {
    const tbody = document.querySelector('#visionArchiveTable tbody');
    if (!tbody) return;
    if (!records.length) {
      tbody.innerHTML = '<tr><td colspan="5" style="color:#94a3b8;text-align:center;">저장된 아카이브 이미지가 없습니다. 상단 수동 촬상 또는 결함 주입을 실행해 보십시오.</td></tr>';
      return;
    }

    tbody.innerHTML = records.map(r => {
      const ts = new Date(r.timestampUtc).toLocaleTimeString('ko-KR', { hour12: false });
      const pill = r.passed ? 'verdict-pass' : 'verdict-fail';
      const bmpBtn = r.archivedBmpFileName
        ? `<button class="btn btn-sm" data-view-bmp="${escapeHtml(r.archivedBmpFileName)}" data-vis-id="${escapeHtml(r.inspectionId)}">🖼️ BMP 열기</button>`
        : '-';
      return `
        <tr>
          <td class="mono">${escapeHtml(r.inspectionId)} (${ts})</td>
          <td><span class="verdict-pill ${pill}">${escapeHtml(r.verdictCode)}</span></td>
          <td class="mono">ΔX=${r.offsetDxMm.toFixed(3)}mm, ΔY=${r.offsetDyMm.toFixed(3)}mm, Δθ=${r.offsetDThetaDeg.toFixed(2)}°</td>
          <td class="mono">ZNCC ${(Math.min(r.primaryScore, r.secondaryScore) * 100).toFixed(1)}% | 이물 ${r.defectPixelCount}px</td>
          <td>${bmpBtn}</td>
        </tr>
      `;
    }).join('');

    tbody.querySelectorAll('[data-view-bmp]').forEach(btn => {
      btn.addEventListener('click', () => {
        viewingArchivedBmp = true;
        const file = btn.dataset.viewBmp;
        const img = document.getElementById('visionLiveImg');
        if (img) img.src = `/api/vision/archive/${encodeURIComponent(file)}`;
        const cap = document.getElementById('visionImgCaption');
        if (cap) cap.textContent = `아카이브 원장 조회 중: ${file}`;
      });
    });
  }

  function renderCalibrationEditor(cal) {
    const cards = document.getElementById('calSummaryCards');
    if (cards) {
      cards.innerHTML = `
        <div class="axis-mini"><div class="axis-mini-top"><span>픽셀 분해능 (X / Y)</span></div><div class="axis-mini-pos">${cal.scaleUmPerPxX.toFixed(2)} / ${cal.scaleUmPerPxY.toFixed(2)} μm/px</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>카메라 장착 회전각</span></div><div class="axis-mini-pos">${cal.cameraRotationDeg >= 0 ? '+' : ''}${cal.cameraRotationDeg.toFixed(3)} °</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>RMS 재투영 잔차</span></div><div class="axis-mini-pos" style="color:${cal.rmsErrorMm < 0.01 ? '#4ade80' : '#fbbf24'}">${cal.rmsErrorMm.toFixed(5)} mm</div></div>
      `;
    }

    const matBox = document.getElementById('calMatrixViewer');
    if (matBox) {
      matBox.textContent =
        `[ X_mm ]   [ ${cal.m00.toFixed(6)}   ${cal.m01.toFixed(6)} ] [ u - ${cal.originPixelU.toFixed(1)} ]   [ ${cal.txMm.toFixed(4)} ]\n` +
        `[ Y_mm ] = [ ${cal.m10.toFixed(6)}   ${cal.m11.toFixed(6)} ] [ v - ${cal.originPixelV.toFixed(1)} ] + [ ${cal.tyMm.toFixed(4)} ]`;
    }

    renderCalibrationPointsTable();
  }

  function renderCalibrationPointsTable() {
    const tbody = document.querySelector('#calPointsTable tbody');
    if (!tbody) return;
    tbody.innerHTML = calPointsDraft.map((p, idx) => `
      <tr>
        <td class="mono">#${idx + 1}</td>
        <td><input type="number" step="0.1" class="inline-input mono" data-cal="pixelU" data-idx="${idx}" value="${p.pixelU}" /></td>
        <td><input type="number" step="0.1" class="inline-input mono" data-cal="pixelV" data-idx="${idx}" value="${p.pixelV}" /></td>
        <td><input type="number" step="0.001" class="inline-input mono" data-cal="worldXMm" data-idx="${idx}" value="${p.worldXMm}" /></td>
        <td><input type="number" step="0.001" class="inline-input mono" data-cal="worldYMm" data-idx="${idx}" value="${p.worldYMm}" /></td>
        <td><button class="btn btn-sm btn-danger-outline" data-cal-del="${idx}">×</button></td>
      </tr>
    `).join('');

    tbody.querySelectorAll('[data-cal]').forEach(inp => {
      inp.addEventListener('change', () => {
        const i = parseInt(inp.dataset.idx, 10);
        calPointsDraft[i][inp.dataset.cal] = parseFloat(inp.value) || 0;
      });
    });

    tbody.querySelectorAll('[data-cal-del]').forEach(btn => {
      btn.addEventListener('click', () => {
        if (calPointsDraft.length <= 3) {
          showToast('2D (X, Y, θ) 아핀 행렬 해를 구하려면 최소 3개 이상의 보정점이 유지되어야 합니다.', false);
          return;
        }
        calPointsDraft.splice(parseInt(btn.dataset.calDel, 10), 1);
        renderCalibrationPointsTable();
      });
    });
  }

  function addCalibrationPointRow() {
    const n = calPointsDraft.length + 1;
    calPointsDraft.push({ index: n, pixelU: 120.0 + n * 8, pixelV: 90.0 - n * 6, worldXMm: n * 0.08, worldYMm: -n * 0.06 });
    renderCalibrationPointsTable();
  }

  async function solveAndSaveCalibration() {
    const points = calPointsDraft.map((p, idx) => ({
      index: idx + 1,
      pixelU: Number(p.pixelU),
      pixelV: Number(p.pixelV),
      worldXMm: Number(p.worldXMm),
      worldYMm: Number(p.worldYMm)
    }));
    const res = await postJson('/api/vision/calibrate', { points });
    if (res.accepted && res.calibration) {
      calPointsDraft = (res.calibration.calibrationPoints || []).map(p => ({ ...p }));
      renderCalibrationEditor(res.calibration);
      showToast(`캘리브레이션 행렬 저장 완료! (RMS 잔차 = ${res.calibration.rmsErrorMm.toFixed(5)} mm)`, true);
    } else {
      showToast(res.message || '캘리브레이션 계산 실패', false);
    }
  }

  async function resetCalibrationToFactory() {
    const res = await postJson('/api/vision/calibrate/reset', {});
    if (res.accepted && res.calibration) {
      calPointsDraft = (res.calibration.calibrationPoints || []).map(p => ({ ...p }));
      renderCalibrationEditor(res.calibration);
      showToast('기본 4-Point 텔레센트릭 캘리브레이션 행렬로 초기화되었습니다.', true);
    }
  }

  // --- Tab 9: BangDB Historian (knoxxr/bangdb), SPC (Cp/Cpk/Ppk) & FDC Predictive Maintenance ---
  async function pollAnalyticsIfActive(force = false) {
    const tab = document.getElementById('tab-spc');
    if (!force && (!tab || !tab.classList.contains('active'))) return;
    try {
      const param = document.getElementById('spcParamSelect')?.value || 'vision_dx';
      const resp = await fetch(`/api/analytics/dashboard?param=${encodeURIComponent(param)}&window=60`);
      const data = await resp.json();
      renderAnalyticsDashboard(data);
    } catch {
      // Ignore transient errors
    }
  }

  async function triggerFdcSimulation(mode) {
    const res = await postJson('/api/analytics/fdc-simulate', { mode });
    if (res.accepted) {
      await pollAnalyticsIfActive(true);
      showToast(`FDC 시뮬레이션 실행 완료: ${mode}`, mode === 'clear_faults' || mode === 'normal_batch');
    } else {
      showToast(res.message || 'FDC 시뮬레이션 실패', false);
    }
  }

  function renderAnalyticsDashboard(data) {
    if (!data) return;
    const dbBadge = document.getElementById('bangDbBadge');
    if (dbBadge) {
      const wireNote = data.wireTcpAddr ? ` · bangdb://${data.wireTcpAddr}` : '';
      dbBadge.textContent = `${data.engine} | DB 크기: ${data.dbSizeKb} KB (Seq #${data.commitSeq ?? 0})${wireNote} | 누적 샘플: ${data.totalSpcRows}건 · Lot: ${data.totalLotRows}건 · FDC 알람: ${data.totalFdcRows}건`;
    }

    const consoleBtn = document.getElementById('btnBangDbConsole');
    if (consoleBtn) {
      if (data.webConsoleUrl) {
        consoleBtn.href = data.webConsoleUrl;
        consoleBtn.classList.remove('hidden');
      } else {
        consoleBtn.classList.add('hidden');
      }
    }

    const spc = data.spc;
    if (spc) {
      const cpkColor = spc.cpk >= 1.67 ? '#4ade80' : (spc.cpk >= 1.33 ? '#38bdf8' : (spc.cpk >= 1.0 ? '#fbbf24' : '#f87171'));
      const kpiBox = document.getElementById('spcKpiCards');
      if (kpiBox) {
        kpiBox.innerHTML = `
          <div class="axis-mini"><div class="axis-mini-top"><span>공정능력 Cp / Cpk</span></div><div class="axis-mini-pos" style="color:${cpkColor}">${spc.cp.toFixed(2)} / ${spc.cpk.toFixed(2)}</div></div>
          <div class="axis-mini"><div class="axis-mini-top"><span>장기 성능 Ppk</span></div><div class="axis-mini-pos">${spc.ppk.toFixed(2)}</div></div>
          <div class="axis-mini"><div class="axis-mini-top"><span>평균 μ / 군내 σ</span></div><div class="axis-mini-pos">${spc.mean} / ${spc.stdDevWithin} ${escapeHtml(spc.unit)}</div></div>
          <div class="axis-mini"><div class="axis-mini-top"><span>판정 등급 (${spc.sampleCount}점)</span></div><div class="axis-mini-pos" style="font-size:11.5px;color:${cpkColor}">${escapeHtml(spc.capabilityGrade)}</div></div>
        `;
      }

      drawSpcControlChart(spc);

      const nelsonBox = document.getElementById('spcNelsonBox');
      if (nelsonBox) {
        if (!spc.violations?.length) {
          nelsonBox.className = 'validation-box valid';
          nelsonBox.style.borderColor = '#22c55e';
          nelsonBox.innerHTML = `✅ <strong>통계적 관리 상태 (In-Control)</strong> — 최근 ${spc.sampleCount}개 샘플에서 Nelson / Western Electric 이상 규칙 위반 0건`;
        } else {
          const latestV = spc.violations[spc.violations.length - 1];
          nelsonBox.className = 'validation-box';
          nelsonBox.style.borderColor = '#f85149';
          nelsonBox.innerHTML = `⚠️ <strong>Nelson 관리도 이상 감지 (${spc.violations.length}건)</strong> — 최근: [${escapeHtml(latestV.ruleCode)}] 샘플 #${latestV.sampleIndex + 1} (${latestV.value} ${escapeHtml(spc.unit)}) ${escapeHtml(latestV.description)}`;
        }
      }
    }

    if (data.health) {
      const h = data.health;
      const hb = document.getElementById('fdcHealthBadge');
      if (hb) {
        hb.textContent = h.hasData === false ? '측정 데이터 없음' : `HEALTH ${h.overallHealthScore.toFixed(1)}% — ${h.healthGrade}`;
        hb.className = `mono ${h.hasData === false ? 'paused-tag' : h.overallHealthScore >= 80 ? 'badge-ok' : 'badge-err'}`;
      }

      const chBox = document.getElementById('fdcChannelsContainer');
      if (chBox) {
        chBox.innerHTML = (h.channels || []).map(ch => {
          if (!measured(ch.latestValue)) return `<div class="axis-mini" style="padding:8px 10px;color:#94a3b8;"><strong>${escapeHtml(ch.parameterName)}</strong> — 측정하는 센서가 없습니다</div>`;
          const az = Math.abs(ch.zScore);
          const barPct = Math.min(100, Math.round((az / 6.0) * 100));
          const col = ch.status === 'CRITICAL' ? '#f85149' : (ch.status === 'WARNING' ? '#f59e0b' : '#22c55e');
          return `
            <div class="axis-mini" style="padding:8px 10px;">
              <div style="display:flex;justify-content:space-between;align-items:center;font-size:12px;">
                <span><strong>${escapeHtml(ch.parameterName)}</strong> <span style="color:#94a3b8;">(기준 ${ch.baselineMean}±${ch.baselineSigma} ${escapeHtml(ch.unit)})</span></span>
                <span class="mono" style="color:${col};font-weight:700;">현재 ${ch.latestValue} | EWMA ${ch.ewmaValue} | Z=${ch.zScore >= 0 ? '+' : ''}${ch.zScore.toFixed(2)}σ [${ch.status}]</span>
              </div>
              <div style="width:100%;height:7px;background:#1e293b;border-radius:4px;margin-top:5px;overflow:hidden;">
                <div style="width:${Math.max(4, barPct)}%;height:100%;background:${col};"></div>
              </div>
            </div>
          `;
        }).join('');
      }
    }

    const lotBody = document.querySelector('#bangDbLotsTable tbody');
    if (lotBody) {
      const lots = data.lots || [];
      lotBody.innerHTML = lots.length
        ? lots.map(l => {
            const ts = new Date(l.timestampUtc).toLocaleTimeString('ko-KR', { hour12: false });
            return `<tr>
              <td class="mono">#${l.id}</td>
              <td class="mono">${ts}</td>
              <td class="mono">${escapeHtml(l.recipeId)}</td>
              <td class="mono">${l.completedQty}/${l.targetQty} pcs</td>
              <td class="mono">${l.avgTactMs.toFixed(1)} ms</td>
              <td class="mono" style="color:#4ade80;">${l.estimatedUph.toFixed(0)}</td>
              <td class="mono">${measured(l.visionCpk) ? l.visionCpk.toFixed(2) : '—'}</td>
              <td class="mono">${measured(l.fdcHealthScore) ? `${l.fdcHealthScore.toFixed(1)}%` : '—'}</td>
            </tr>`;
          }).join('')
        : '<tr><td colspan="8" style="color:#94a3b8;text-align:center;">자동운전(START)으로 Lot 완주 시 BangDB lot_summaries 테이블에 자동 기록됩니다.</td></tr>';
    }

    const anomBody = document.querySelector('#fdcAnomaliesTable tbody');
    if (anomBody) {
      const anoms = data.anomalies || [];
      anomBody.innerHTML = anoms.length
        ? anoms.map(a => {
            const ts = new Date(a.timestampUtc).toLocaleTimeString('ko-KR', { hour12: false });
            const cls = a.severity === 'Critical' ? 'verdict-fail' : 'verdict-pass';
            return `<tr>
              <td class="mono">${ts}</td>
              <td><span class="verdict-pill ${cls}">${escapeHtml(a.parameterName)}</span></td>
              <td class="mono">${a.observedValue} (${a.ewmaValue})</td>
              <td class="mono" style="color:#fca5a5;">${a.zScore >= 0 ? '+' : ''}${a.zScore}σ</td>
              <td style="font-size:11.5px;">${escapeHtml(a.diagnosis)}</td>
            </tr>`;
          }).join('')
        : '<tr><td colspan="5" style="color:#94a3b8;text-align:center;">감지된 FDC 이상 징후 없음 (설비 정상)</td></tr>';
    }
  }

  function drawSpcControlChart(spc) {
    const canvas = document.getElementById('spcChartCanvas');
    if (!canvas) return;
    const dpr = window.devicePixelRatio || 1;
    const rect = canvas.getBoundingClientRect();
    const w = Math.max(340, Math.floor(rect.width));
    const h = Math.max(210, Math.floor(rect.height));
    if (canvas.width !== Math.floor(w * dpr) || canvas.height !== Math.floor(h * dpr)) {
      canvas.width = Math.floor(w * dpr);
      canvas.height = Math.floor(h * dpr);
    }

    const ctx = canvas.getContext('2d');
    ctx.save();
    ctx.scale(dpr, dpr);
    ctx.fillStyle = '#060a12';
    ctx.fillRect(0, 0, w, h);

    const vals = spc.seriesValues || [];
    const allBounds = [...vals, spc.usl, spc.lsl, spc.ucl, spc.lcl];
    const rawMin = Math.min(...allBounds);
    const rawMax = Math.max(...allBounds);
    const pad = Math.max(1e-5, (rawMax - rawMin) * 0.12);
    const minY = rawMin - pad;
    const maxY = rawMax + pad;

    const mapY = v => h - 22 - ((v - minY) / Math.max(1e-6, maxY - minY)) * (h - 44);

    const drawHoriz = (val, color, label, dashed = true) => {
      const py = mapY(val);
      ctx.strokeStyle = color;
      ctx.lineWidth = 1.2;
      ctx.setLineDash(dashed ? [5, 4] : []);
      ctx.beginPath();
      ctx.moveTo(42, py);
      ctx.lineTo(w - 14, py);
      ctx.stroke();
      ctx.setLineDash([]);
      ctx.fillStyle = color;
      ctx.font = '10.5px Consolas, monospace';
      ctx.fillText(`${label}: ${val}`, 46, Math.max(11, py - 4));
    };

    drawHoriz(spc.usl, '#ef4444', 'USL', true);
    drawHoriz(spc.ucl, '#f59e0b', 'UCL(+3σ)', true);
    drawHoriz(spc.mean, '#22c55e', 'CL(μ)', false);
    drawHoriz(spc.lcl, '#f59e0b', 'LCL(-3σ)', true);
    drawHoriz(spc.lsl, '#ef4444', 'LSL', true);

    if (vals.length >= 2) {
      ctx.strokeStyle = '#38bdf8';
      ctx.lineWidth = 2.0;
      ctx.beginPath();
      vals.forEach((v, idx) => {
        const px = 42 + (idx / (vals.length - 1)) * (w - 64);
        const py = mapY(v);
        if (idx === 0) ctx.moveTo(px, py);
        else ctx.lineTo(px, py);
      });
      ctx.stroke();

      vals.forEach((v, idx) => {
        const px = 42 + (idx / (vals.length - 1)) * (w - 64);
        const py = mapY(v);
        const ooc = v > spc.ucl || v < spc.lcl || v > spc.usl || v < spc.lsl;
        ctx.fillStyle = ooc ? '#ef4444' : '#e0f2fe';
        ctx.beginPath();
        ctx.arc(px, py, ooc ? 4.2 : 2.6, 0, Math.PI * 2);
        ctx.fill();
      });
    }

    ctx.restore();
  }

  // --- Tab 7: 100Hz Digital Storage Oscilloscope & Tact-Time Bottleneck Profiler ---
  async function pollOscilloscopeIfActive(force = false) {
    const tab = document.getElementById('tab-scope');
    if (!force && (!tab || !tab.classList.contains('active'))) return;
    try {
      const resp = await fetch('/api/trace/oscilloscope?samples=240');
      const data = await resp.json();
      drawOscilloscopeCanvas(data.samples || []);
      renderStepBottleneckProfiler(data.stepTimings || []);
    } catch {
      // Ignore transient poll errors
    }
  }

  function drawOscilloscopeCanvas(samples) {
    const canvas = document.getElementById('oscilloscopeCanvas');
    if (!canvas) return;
    const dpr = window.devicePixelRatio || 1;
    const rect = canvas.getBoundingClientRect();
    const w = Math.max(320, Math.floor(rect.width));
    const h = Math.max(220, Math.floor(rect.height));
    if (canvas.width !== Math.floor(w * dpr) || canvas.height !== Math.floor(h * dpr)) {
      canvas.width = Math.floor(w * dpr);
      canvas.height = Math.floor(h * dpr);
    }

    const ctx = canvas.getContext('2d');
    ctx.save();
    ctx.scale(dpr, dpr);
    ctx.fillStyle = '#060a12';
    ctx.fillRect(0, 0, w, h);

    // Oscilloscope Graticule Grid
    ctx.strokeStyle = 'rgba(56, 189, 248, 0.12)';
    ctx.lineWidth = 1;
    for (let gx = 0; gx <= w; gx += w / 10) {
      ctx.beginPath(); ctx.moveTo(gx, 0); ctx.lineTo(gx, h); ctx.stroke();
    }
    for (let gy = 0; gy <= h; gy += h / 6) {
      ctx.beginPath(); ctx.moveTo(0, gy); ctx.lineTo(w, gy); ctx.stroke();
    }

    if (samples.length < 2) {
      ctx.fillStyle = '#64748b';
      ctx.font = '12px Consolas, monospace';
      ctx.fillText('Waiting for 100Hz scan samples...', 16, 26);
      ctx.restore();
      return;
    }

    const plotChannel = (color, getter, minVal, maxVal) => {
      ctx.strokeStyle = color;
      ctx.lineWidth = 1.8;
      ctx.beginPath();
      samples.forEach((s, idx) => {
        const px = (idx / Math.max(1, samples.length - 1)) * (w - 20) + 10;
        const norm = (getter(s) - minVal) / Math.max(1e-6, maxVal - minVal);
        const py = h - 18 - Math.max(0, Math.min(1, norm)) * (h - 36);
        if (idx === 0) ctx.moveTo(px, py);
        else ctx.lineTo(px, py);
      });
      ctx.stroke();
    };

    plotChannel('#38bdf8', s => s.axisXPos, -15, 420);     // Ch1: Axis_X Pos (mm)
    plotChannel('#f59e0b', s => s.axisZPos, -5, 60);       // Ch2: Axis_Z Pos (mm)
    plotChannel('#22c55e', s => Math.abs(s.axisXVel), 0, 1200); // Ch3: |Axis_X Vel| (mm/s)
    plotChannel('#a855f7', s => Math.abs(s.vacuumKpa), 0, 95);  // Ch4: |Vacuum| (kPa)

    ctx.font = '11px Consolas, monospace';
    ctx.fillStyle = '#38bdf8'; ctx.fillText('■ CH1 Axis_X Pos (mm)', 12, 16);
    ctx.fillStyle = '#f59e0b'; ctx.fillText('■ CH2 Axis_Z Pos (mm)', 175, 16);
    ctx.fillStyle = '#22c55e'; ctx.fillText('■ CH3 |Axis_X Vel|', 338, 16);
    ctx.fillStyle = '#a855f7'; ctx.fillText('■ CH4 |Vacuum kPa|', 485, 16);
    ctx.restore();

    const peakVel = Math.max(...samples.map(s => Math.abs(s.axisXVel)));
    const peakVac = Math.min(...samples.map(s => s.vacuumKpa));
    const latest = samples[samples.length - 1];
    const peakBox = document.getElementById('scopePeakReadout');
    if (peakBox) {
      peakBox.innerHTML = `
        <div class="axis-mini"><div class="axis-mini-top"><span>PEAK |X-VEL|</span></div><div class="axis-mini-pos">${peakVel.toFixed(1)} mm/s</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>PEAK VACUUM</span></div><div class="axis-mini-pos">${peakVac.toFixed(1)} kPa</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>WINDOW SAMPLES</span></div><div class="axis-mini-pos">${samples.length} pts (${latest.timeSec.toFixed(1)}s)</div></div>
      `;
    }
  }

  function renderStepBottleneckProfiler(stepTimings) {
    const box = document.getElementById('stepBottleneckContainer');
    if (!box) return;
    if (!stepTimings.length) {
      box.innerHTML = '<div style="color:#94a3b8;padding:12px;">자동운전(START)을 실행하면 각 유닛 스텝별 실측 소요 시간 및 병목 순위가 실시간 집계됩니다.</div>';
      return;
    }

    const sorted = [...stepTimings].sort((a, b) => b.avgDurationMs - a.avgDurationMs);
    const maxAvg = Math.max(1, sorted[0].avgDurationMs);

    box.innerHTML = sorted.map((st, idx) => {
      const pct = Math.min(100, Math.round((st.avgDurationMs / maxAvg) * 100));
      const barColor = idx === 0 ? '#f59e0b' : (idx < 3 ? '#38bdf8' : '#22c55e');
      const rankTag = idx === 0 ? '<span class="paused-tag">병목 #1</span>' : `#${idx + 1}`;
      return `
        <div class="axis-mini" style="padding:8px 10px;">
          <div style="display:flex;justify-content:space-between;align-items:center;font-size:11.5px;">
            <span><strong>${rankTag} ${escapeHtml(st.unitId)}.${escapeHtml(st.stateId)}</strong> — ${escapeHtml(st.stateName)}</span>
            <span class="mono" style="color:${barColor};font-weight:700;">평균 ${st.avgDurationMs} ms (최대 ${st.maxDurationMs} ms | ${st.hitCount}회)</span>
          </div>
          <div style="width:100%;height:7px;background:#1e293b;border-radius:4px;margin-top:5px;overflow:hidden;">
            <div style="width:${pct}%;height:100%;background:${barColor};"></div>
          </div>
        </div>
      `;
    }).join('');
  }

  // --- 쉬운 말 안내: 지금 할 일 / 알람 복구 순서 ---
  function renderRunHint() {
    const el = document.getElementById('runHintText');
    if (!el || !window.PackMlGuard) return;
    const alarm = telemetry.activeAlarms?.[0] || null;
    const base = window.PackMlGuard.hint(telemetry.packMlState, { estopLatched: telemetry.estopLatched, alarm, startBlockers: telemetry.startBlockers, cycleStop: telemetry.cycleStopRequested });
    // 편집 내용은 저장(핫리로드)해야 운전에 반영된다 — 모르면 "고쳤는데 그대로"에서 막힌다
    el.textContent = isDirty && !alarm && !telemetry.estopLatched
      ? `${base}  ·  ✏ 고친 내용은 ${['Stopped', 'Idle', 'Complete', 'Aborted'].includes(telemetry.packMlState) ? '[💾 저장]을 누르면' : '[정지] 후 [💾 저장]하면'} 반영됩니다.`
      : base;
    const tone = alarm || telemetry.estopLatched ? 'err' : window.PackMlGuard.stateTone(telemetry.packMlState);
    document.getElementById('runHint').dataset.tone = tone;
  }

  function alarmRecoverySteps(alarm, state) {
    const btn = name => `<strong>[${name}]</strong>`;
    const cause = escapeHtml(alarm.causeHint || '설비 상태와 센서를 확인하세요');
    const steps = [`원인 점검: ${cause}`];
    if (state === 'Aborted' || state === 'Aborting') {
      steps.push(`${btn('알람 해제')}를 누릅니다`, `${btn('원점 초기화')}로 시작 위치에 보냅니다`, `${btn('자동 시작')}으로 생산을 다시 시작합니다`);
    } else if (state === 'Held' || state === 'Holding') {
      steps.push(`${btn('운전 재개')}를 누르면 멈춘 곳부터 이어서 생산합니다`);
    } else {
      steps.push(`${btn('알람 해제')}를 누릅니다`);
    }
    return steps;
  }

  // --- Live Telemetry ---
  function connectWebSocket() {
    const dot = document.getElementById('wsStatusDot');
    const txt = document.getElementById('wsStatusText');
    FBOps.connect({
      onData: data => { telemetry = data; applyTelemetry(); },
      onStatus: online => {
        dot.className = `ws-dot ${online ? 'online' : 'offline'}`;
        txt.textContent = online ? '서버 연결됨' : '서버 연결 끊김 — 다시 잇는 중';
        if (online) return;
        const badge = document.getElementById('packMlBadge');
        badge.textContent = '연결 끊김';
        badge.className = 'packml-pill state-stopped tone-err';
        document.getElementById('runHintText').textContent = '서버와 연결이 끊겼습니다. 화면의 값은 끊기기 직전 값입니다. 설비를 멈춰야 하면 설비의 비상정지(EMO) 버튼을 누르세요.';
        document.getElementById('runHint').dataset.tone = 'err';
      }
    });
  }

  // 다른 화면에서 저장했으면: 고친 것이 없을 때는 새 내용을 불러오고, 고치던 중이면 알려만 준다
  function followForeignSave() {
    const now = telemetry.projectRevision;
    if (!now || !projectRevision || now === projectRevision || now === foreignRevision) return;
    foreignRevision = now;
    // 이 화면이 방금 저장·전환한 것이면 응답이 곧 도착해 지문이 같아진다
    setTimeout(async () => {
      if (telemetry.projectRevision !== now || now === projectRevision) return;
      if (isDirty) showToast('다른 화면에서 프로젝트를 저장했습니다. 이 화면에는 저장하지 않은 편집이 있어 새 내용을 불러오지 않았습니다.', 'warn');
      else { await loadProject(); showToast('다른 화면에서 저장한 프로젝트를 불러왔습니다.', true); }
    }, 1500);
  }

  function applyTelemetry() {
    if (!telemetry) return;
    followForeignSave();

    const hal = telemetry.halBackend || '';
    document.getElementById('halBackendBadge').textContent = /rust|native/i.test(hal) ? '고속(네이티브)' : '표준';
    document.getElementById('halChip').title = `I/O 처리 엔진: ${hal}`;
    const simChip = document.getElementById('simChip');
    if (simChip) simChip.classList.toggle('hidden', telemetry.simulationEnabled === false);
    document.getElementById('realChip')?.classList.toggle('hidden', !telemetry.realPlantMode);
    document.body.classList.toggle('real-mode-active', !!telemetry.realPlantMode);
    ['tab-vision', 'tab-logistics', 'tab-trace-apc'].forEach(tabId => {
      const panel = document.getElementById(tabId);
      if (!panel) return;
      let banner = panel.querySelector('.sim-only-real-banner');
      if (telemetry.realPlantMode) {
        if (!banner) {
          banner = document.createElement('div');
          banner.className = 'sim-only-real-banner';
          banner.textContent = '🧪 가상 설비 전용 화면 — 현재 실장비 모드로 운전 중이므로 시뮬레이션 기능(가상 비전·가상 E84/플릿·가상 R2R)은 실제 장비에 반영되지 않습니다.';
          panel.prepend(banner);
        }
        banner.classList.remove('hidden');
      } else if (banner) {
        banner.classList.add('hidden');
      }
    });
    renderRealIoLiveValues();
    const targetLot = telemetry.recipeParams?.TargetLotQuantity || 0;
    document.getElementById('lotCountVal').textContent = targetLot > 0
      ? `${telemetry.productionCount} / ${targetLot}개`
      : `${telemetry.productionCount}개 (목표 없음)`;

    const estopEl = document.getElementById('estopBadge');
    estopEl.textContent = telemetry.estopLatched ? '걸림' : '정상';
    estopEl.className = `metric-val ${telemetry.estopLatched ? 'badge-err' : 'badge-ok'}`;

    const guard = window.PackMlGuard;
    const pState = telemetry.packMlState;
    const pBadge = document.getElementById('packMlBadge');
    pBadge.textContent = guard ? guard.stateLabel(pState) : pState;
    pBadge.className = `packml-pill state-${String(pState).toLowerCase()} tone-${guard?.stateTone(pState) || 'stop'}`;
    pBadge.title = `설비 운전 상태 — PackML 표준 상태: ${pState}`;
    guard?.apply(pState);
    FBOps.syncOps(telemetry);
    renderRunHint();

    const stepBtn = document.getElementById('toggleStepModeBtn');
    stepBtn.textContent = telemetry.singleStepMode ? '🐢 한 스텝씩 실행 중' : '실행 방식: 연속';
    stepBtn.classList.toggle('btn-active-mode', telemetry.singleStepMode);

    // Alarm banner
    const banner = document.getElementById('alarmBanner');
    if (telemetry.activeAlarms?.length > 0) {
      banner.classList.remove('hidden');
      FBOps.setHtml(document.getElementById('alarmBannerText'), `<ul class="alarm-list">${FBOps.alarmList(telemetry)}</ul>`);
      FBOps.setHtml(document.getElementById('alarmBannerSteps'),
        alarmRecoverySteps(telemetry.activeAlarms[0], telemetry.packMlState).map(t => `<li>${t}</li>`).join(''));
    } else {
      banner.classList.add('hidden');
    }

    if (!dragCtx && !wireDragCtx && !panCtx) {
      renderUnitStrip();
      renderFsmGraph();
    }
    renderHandshakeBar();
    renderDigitalTwin();

    telemetry.axes.forEach(ax => {
      const el = document.getElementById(`halAxisPos_${ax.id}`);
      if (el) el.textContent = `${ax.actualPos.toFixed(2)} ${ax.unit} · ${ax.isBusy ? '이동 중' : ax.isHomed ? '멈춤' : '원점 없음'}`;
    });

    // Sync active recipe & GEM ControlState dropdowns with Host RCMD / S7F3 updates
    const rcpSel = document.getElementById('recipeSelect');
    if (rcpSel && telemetry.allRecipes) {
      // 편집 중에는 편집한 레시피 목록을 그대로 둔다
      if (!isDirty && rcpSel.options.length !== telemetry.allRecipes.length) {
        rcpSel.innerHTML = telemetry.allRecipes.map(r =>
          `<option value="${escapeHtml(r.id)}">${escapeHtml(r.name)} (${escapeHtml(r.id)})</option>`).join('');
      }
      if (telemetry.activeRecipeId && rcpSel.value !== telemetry.activeRecipeId && document.activeElement !== rcpSel) {
        rcpSel.value = telemetry.activeRecipeId;
        renderRecipeEditor();
      }
    }

    const gemSel = document.getElementById('gemControlStateSelect');
    if (gemSel && telemetry.gemControlState && document.activeElement !== gemSel) {
      gemSel.value = telemetry.gemControlState;
    }

    // Tab 2: IO Matrix with Safe Force Overrides, Actuator Timing & IEC 61131-3 Visual Ladder (LD)
    renderIoAndLadderCommissioning();

    // Tab 10: SEMI E142 2D Wafer/Tray Map & SEMI E10 OEE + SOP Guide
    renderWaferMapAndOee();

    // Fault checkboxes
    if (telemetry.faults) {
      document.querySelectorAll('[data-fault]').forEach(chk => {
        const k = chk.dataset.fault;
        if (typeof telemetry.faults[k] === 'boolean') chk.checked = telemetry.faults[k];
      });
    }

    // Field Drivers live stats
    if (telemetry.drivers) {
      telemetry.drivers.forEach(d => {
        const stEl = document.getElementById(`drvStatus_${d.id}`);
        const cntEl = document.getElementById(`drvCounters_${d.id}`);
        const actEl = document.getElementById(`drvAct_${d.id}`);
        const hexEl = document.getElementById(`drvHex_${d.id}`);
        if (stEl) {
          stEl.textContent = d.status;
          stEl.className = `mono ${d.errorCount > 0 ? 'badge-err' : 'badge-ok'}`;
        }
        if (cntEl) cntEl.textContent = `TX: ${d.txFrames} | RX: ${d.rxFrames} | ERR: ${d.errorCount}`;
        if (actEl) actEl.textContent = d.lastActivity;
        if (hexEl && d.lastFrameHex) hexEl.textContent = `FRAME HEX: ${d.lastFrameHex}`;
      });
    }

    // SECS/GEM SML Console
    const smlBox = document.getElementById('secsGemConsole');
    if (smlBox && telemetry.secsGemTraces) {
      smlBox.innerHTML = telemetry.secsGemTraces.map(t => {
        const ts = new Date(t.timestampUtc).toLocaleTimeString('ko-KR', { hour12: false });
        const cls = t.streamFunction.startsWith('S5') ? 'alarm-sml' : '';
        return `
          <div class="sml-item ${cls}">
            <div class="sml-head">
              <span><strong>[${escapeHtml(t.direction)}] ${escapeHtml(t.streamFunction)}</strong> — ${escapeHtml(t.title)}</span>
              <span class="mono">${ts} | HSMS: ${escapeHtml(t.hsmsHex.slice(0, 28))}</span>
            </div>
            <div class="sml-body">${escapeHtml(t.smlText)}</div>
          </div>
        `;
      }).join('');
    }

    // OPC-UA Live AddressSpace Node Table
    const opcBody = document.querySelector('#opcUaNodesTable tbody');
    if (opcBody && telemetry.opcUaNodes) {
      opcBody.innerHTML = telemetry.opcUaNodes.map(n => `
        <tr>
          <td class="mono" style="color:#a5f3fc;font-size:11px;">${escapeHtml(n.nodeId)}</td>
          <td><strong>${escapeHtml(n.browseName)}</strong></td>
          <td class="mono">${escapeHtml(n.dataType)}</td>
          <td class="mono" style="color:#4ade80;font-weight:700;">${escapeHtml(n.value)}</td>
          <td><span class="badge-ok">${escapeHtml(n.quality)}</span></td>
        </tr>
      `).join('');
    }

    // Hardware SDK Native P/Invoke Adapter Cards & EtherCAT CiA-402 Slave Topology
    const sdkBox = document.getElementById('sdkAdapterCards');
    if (sdkBox && telemetry.hardwareSdks) {
      sdkBox.innerHTML = telemetry.hardwareSdks.map(s => `
        <div class="axis-mini" style="padding:8px 10px;">
          <div style="display:flex;justify-content:space-between;align-items:center;">
            <strong>${escapeHtml(s.vendorName)}</strong>
            <span class="${s.nativeDllDetected ? 'badge-ok' : 'paused-tag'} mono" style="font-size:10px;">${escapeHtml(s.nativeDllName)}: ${s.nativeDllDetected ? 'HW BOUND' : 'SIL EMUL'}</span>
          </div>
          <div class="mono" style="font-size:11px;color:#38bdf8;margin-top:4px;">${escapeHtml(s.executionMode)} | WKC ${s.actualWkc}/${s.expectedWkc} | DC ${s.lastDcJitterNs}ns</div>
          <div class="mono" style="font-size:10.5px;color:#94a3b8;margin-top:3px;word-break:break-all;">${escapeHtml(s.lastApiTrace)}</div>
        </div>
      `).join('');
    }

    const ecBody = document.querySelector('#etherCatSlavesTable tbody');
    if (ecBody && telemetry.etherCatSlaves) {
      ecBody.innerHTML = telemetry.etherCatSlaves.map(sl => `
        <tr>
          <td class="mono">#${sl.slavePosition}</td>
          <td><strong>${escapeHtml(sl.modelName)}</strong></td>
          <td style="font-size:11px;color:#94a3b8;">${escapeHtml(sl.deviceProfile)}</td>
          <td><span class="${sl.alState.startsWith('OP') ? 'badge-ok' : 'badge-err'} mono">${escapeHtml(sl.alState)}</span></td>
          <td class="mono">0x${sl.controlWord6040.toString(16).toUpperCase().padStart(4, '0')}</td>
          <td class="mono">0x${sl.statusWord6041.toString(16).toUpperCase().padStart(4, '0')}</td>
          <td class="mono" style="color:#4ade80;">${sl.actualPulses6064.toLocaleString()} pls</td>
        </tr>
      `).join('');
    }

    // FANUC FOCAS2 CNC & CC-Link IE / PROFINET / DeviceNet Live Diagnostics
    const focasHud = document.getElementById('focasCncHud');
    if (focasHud && telemetry.focasCnc) {
      const fc = telemetry.focasCnc;
      const runBadge = fc.emergencyActive ? 'badge-err' : (fc.runState === 'STaRT' ? 'badge-ok' : 'paused-tag');
      focasHud.innerHTML = `
        <div style="display:flex;justify-content:space-between;align-items:center;flex-wrap:wrap;gap:6px;">
          <strong>⚙️ ${escapeHtml(fc.cncSeries)} (FOCAS2 TCP 8193 · 0xA0A0A0A0)</strong>
          <span class="${runBadge} mono">${escapeHtml(fc.activeProgram)} | ${escapeHtml(fc.cncMode)} / ${escapeHtml(fc.runState)} | EW_OK(${fc.focasReturnCode})</span>
        </div>
        <div class="mono" style="display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:6px;margin-top:7px;font-size:11.5px;color:#e2e8f0;">
          <div>Abs X/Y/Z: <strong style="color:#38bdf8;">${fc.absXMm.toFixed(3)} / ${fc.absYMm.toFixed(3)} / ${fc.absZMm.toFixed(3)} mm</strong></div>
          <div>Spindle: <strong style="color:#4ade80;">${fc.actualSpindleRpm.toLocaleString()} RPM</strong> (Load ${fc.spindleLoadPct.toFixed(1)}%)</div>
          <div>Feedrate: <strong>${fc.feedRateMmMin} mm/min</strong></div>
          <div>PMC: <span style="color:#a5f3fc;">G0008=${escapeHtml(fc.pmcG0008Hex)} · R0100=${escapeHtml(fc.pmcR0100Hex)}</span></div>
        </div>
      `;
    }

    const pnBody = document.querySelector('#profinetSlotsTable tbody');
    if (pnBody && telemetry.profinetSlots) {
      pnBody.innerHTML = telemetry.profinetSlots.map(s => `
        <tr>
          <td class="mono" style="color:#38bdf8;">${escapeHtml(s.stationName)}</td>
          <td class="mono">${s.slot}.${s.subslot}</td>
          <td><strong>${escapeHtml(s.moduleIdent)}</strong></td>
          <td class="mono">${escapeHtml(s.direction)}</td>
          <td><span class="badge-ok mono">${escapeHtml(s.iopsStatus)}</span></td>
          <td class="mono" style="color:#4ade80;">${escapeHtml(s.dataPreviewHex)}</td>
          <td class="mono">${s.cycleCounter}</td>
        </tr>
      `).join('');
    }

    const ccBody = document.querySelector('#ccLinkStationsTable tbody');
    if (ccBody && telemetry.ccLinkStations) {
      ccBody.innerHTML = telemetry.ccLinkStations.map(st => `
        <tr>
          <td class="mono">ST#${st.stationNo}</td>
          <td><strong>${escapeHtml(st.stationModel)}</strong></td>
          <td class="mono">${st.occupiedStations}국</td>
          <td><span class="badge-ok mono">${escapeHtml(st.state)}</span></td>
          <td class="mono" style="color:#38bdf8;">${escapeHtml(st.ryOutputHex)}</td>
          <td class="mono" style="color:#4ade80;">${escapeHtml(st.rxInputHex)}</td>
          <td class="mono" style="font-size:11px;">${escapeHtml(st.rWwPreview)} / ${escapeHtml(st.rWrPreview)}</td>
        </tr>
      `).join('');
    }

    const dnBody = document.querySelector('#deviceNetNodesTable tbody');
    if (dnBody && telemetry.deviceNetNodes) {
      dnBody.innerHTML = telemetry.deviceNetNodes.map(nd => `
        <tr>
          <td class="mono">MAC#${String(nd.macId).padStart(2, '0')}</td>
          <td><strong>${escapeHtml(nd.vendorProduct)}</strong></td>
          <td style="font-size:11px;color:#94a3b8;">${escapeHtml(nd.connectionType)}</td>
          <td class="mono">0x${nd.canIdHex.toString(16).toUpperCase().padStart(3, '0')}</td>
          <td class="mono" style="color:#4ade80;">${escapeHtml(nd.producedIoHex)}</td>
          <td class="mono" style="color:#fbbf24;">${escapeHtml(nd.consumedIoHex)}</td>
          <td><span class="badge-ok mono">${escapeHtml(nd.state)}</span></td>
        </tr>
      `).join('');
    }

    // Live Vision HUD auto-sync
    if (telemetry.visionLatest) {
      renderVisionInspectionRecord(telemetry.visionLatest, telemetry.visionStats);
    }

    // Oscilloscope Freeze button indicator
    const frzBtn = document.getElementById('scopeFreezeBtn');
    if (frzBtn) {
      frzBtn.textContent = telemetry.traceFrozen ? '▶ 파형 캡처 재개 (Resume)' : '⏸ 파형 홀드 (Freeze)';
      frzBtn.classList.toggle('btn-active-mode', !!telemetry.traceFrozen);
    }

    // Persistent Audit Trail Table
    const auditBody = document.querySelector('#auditHistoryTable tbody');
    if (auditBody && telemetry.auditRecords) {
      auditBody.innerHTML = telemetry.auditRecords.map(r => {
        const t = new Date(r.timestampUtc).toLocaleTimeString('ko-KR', { hour12: false });
        return `<tr>
          <td class="mono">${t}</td>
          <td><strong>${escapeHtml(r.eventType)}</strong></td>
          <td class="mono">${escapeHtml(r.subject)}</td>
          <td>${escapeHtml(r.detail)}</td>
        </tr>`;
      }).join('');
    }

    // Live Event Console
    const logEl = document.getElementById('eventLogConsole');
    if (logEl && telemetry.recentLogs) {
      logEl.innerHTML = telemetry.recentLogs.map(l => {
        const time = new Date(l.timestampUtc).toLocaleTimeString('ko-KR', { hour12: false });
        const cls = l.category === 'ALARM' ? 'alarm' : '';
        return `<div class="log-line ${cls}"><span class="ts">${time}</span><span class="cat">[${escapeHtml(l.category)}]</span>${escapeHtml(l.message)}</div>`;
      }).join('');
    }
  }

  function renderIoAndLadderCommissioning() {
    if (!telemetry) return;
    const forceMap = new Map((telemetry.ioForces || []).map(f => [f.ioId, f]));
    const clrBtn = document.getElementById('clearAllForcesBtn');
    if (clrBtn) {
      clrBtn.textContent = `🚨 전체 Force 해제 (${forceMap.size})`;
      clrBtn.classList.toggle('btn-abort', forceMap.size > 0);
    }

    const ioBox = document.getElementById('ioMatrixContainer');
    if (ioBox && telemetry.ioStates) {
      const sig = telemetry.ioStates.map(i => `${i.id}:${i.value ? 1 : 0}:${forceMap.has(i.id) ? (forceMap.get(i.id).forcedValue ? 'F1' : 'F0') : '-'}`).join('|');
      if (sig !== lastIoSig) {
        lastIoSig = sig;
        ioBox.innerHTML = telemetry.ioStates.map(io => {
          const f = forceMap.get(io.id);
          const f1 = f && f.forcedValue === true;
          const f0 = f && f.forcedValue === false;
          return `
            <div class="io-item ${f ? 'forced' : ''}">
              <span class="led ${io.value ? (io.direction === 'DI' ? 'on-di' : 'on-do') : ''}"></span>
              <span class="mono" style="font-weight:700;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" title="${escapeHtml(io.description)}">${escapeHtml(io.id)}</span>
              <span style="color:#94a3b8;margin-left:auto;font-size:10px;">${io.direction}${io.channel}</span>
              <span class="force-btn-group">
                <button class="force-mini-btn ${f1 ? 'active-force' : ''}" data-force-io="${escapeHtml(io.id)}" data-force-val="1" title="강제 ON (Force 1)">1</button>
                <button class="force-mini-btn ${f0 ? 'active-force' : ''}" data-force-io="${escapeHtml(io.id)}" data-force-val="0" title="강제 OFF (Force 0)">0</button>
                ${f ? `<button class="force-mini-btn" data-force-io="${escapeHtml(io.id)}" data-force-val="clear" title="Force 해제">×</button>` : ''}
              </span>
            </div>
          `;
        }).join('');
      }
    }

    const timingBox = document.getElementById('actuatorTimingBox');
    if (timingBox && telemetry.actuatorTimings) {
      timingBox.innerHTML = telemetry.actuatorTimings.map(t => {
        const col = t.healthGrade === 'Optimal' ? '#4ade80' : (t.healthGrade === 'Sluggish' ? '#fbbf24' : '#f87171');
        return `
          <div class="axis-mini">
            <div class="axis-mini-top">
              <span>${escapeHtml(t.deviceId)} (${escapeHtml(t.actionName)})</span>
              <span style="color:${col}">${{ Optimal: '정상', Sluggish: '느려짐' }[t.healthGrade] || escapeHtml(t.healthGrade)}</span>
            </div>
            <div class="axis-mini-pos" style="font-size:12px;">응답 ${t.lastResponseMs} ms <span style="color:#94a3b8;font-size:10.5px;">(최대 ${t.maxResponseMs} / 한계 ${t.timeoutMs}ms)</span></div>
          </div>
        `;
      }).join('');
    }

    const ldBox = document.getElementById('ladderRungsContainer');
    if (ldBox && telemetry.ladderRungs) {
      const lSig = JSON.stringify(telemetry.ladderRungs.map(r => [r.interlockId, r.isSafeCoilEnergized, r.parallelBranches.map(b => b.seriesContacts.map(c => [c.isEnergized, c.liveValueText]))]));
      if (lSig !== lastLadderSig) {
        lastLadderSig = lSig;
        ldBox.innerHTML = telemetry.ladderRungs.map(r => {
          const branchesHtml = r.parallelBranches.map((br, bIdx) => {
            const contactsHtml = br.seriesContacts.map(c => `
              <div class="ld-wire ${c.isEnergized ? 'energized' : ''}"></div>
              <div class="ld-contact ${c.isEnergized ? 'energized' : 'open-trip'}">
                <div style="font-size:10.5px;font-weight:800;">${c.isNormallyClosed ? '--| / |--' : '--|   |--'} ${escapeHtml(c.conditionTag)}</div>
                <div style="font-size:11px;margin-top:2px;">${escapeHtml(c.symbol)}</div>
                <div style="font-size:10px;opacity:0.85;margin-top:1px;">${escapeHtml(c.liveValueText)}</div>
              </div>
            `).join('');
            return `
              <div class="ld-schematic-row">
                <div class="ld-power-rail"></div>
                ${contactsHtml}
                <div class="ld-wire ${br.isBranchEnergized ? 'energized' : ''}" style="flex:1;min-width:20px;"></div>
                ${bIdx === 0 ? `<div class="ld-coil ${r.isSafeCoilEnergized ? 'energized' : 'tripped'}">${r.isSafeCoilEnergized ? `( SAFE PERMIT )` : `( BLOCK #${r.alarmCode} )`}</div>` : ''}
              </div>
            `;
          }).join('');

          return `
            <div class="ld-rung">
              <div class="ld-rung-head">
                <span><strong class="mono" style="color:#38bdf8;">RUNG #${r.rungNumber} [${escapeHtml(r.interlockId)}]</strong> — ${escapeHtml(r.name)} <span style="color:#94a3b8;">(대상: ${escapeHtml(r.targetDeviceOrAxis)}.${escapeHtml(r.blockedOperation)})</span></span>
                <span class="${r.isSafeCoilEnergized ? 'badge-ok' : 'badge-err'} mono">${r.isSafeCoilEnergized ? '⚡ 통전 (안전 허용)' : `🚨 차단됨 (ALM #${r.alarmCode})`}</span>
              </div>
              ${branchesHtml}
            </div>
          `;
        }).join('');
      }
    }
  }

  function renderWaferMapAndOee() {
    const wm = telemetry?.waferMap;
    if (wm) {
      const kpiBox = document.getElementById('waferKpiCards');
      if (kpiBox) {
        kpiBox.innerHTML = `
          <div class="axis-mini"><div class="axis-mini-top"><span>SUBSTRATE ID</span></div><div class="axis-mini-pos">${escapeHtml(wm.substrateId)} (${wm.rows}×${wm.cols})</div></div>
          <div class="axis-mini"><div class="axis-mini-top"><span>진행 다이 / 전체</span></div><div class="axis-mini-pos">${wm.processedCount} / ${wm.totalActiveDies} <span style="font-size:11px;color:#94a3b8;">(Skip ${wm.skippedCount})</span></div></div>
          <div class="axis-mini"><div class="axis-mini-top"><span>BIN1 양품 / BIN9 불량</span></div><div class="axis-mini-pos"><span style="color:#4ade80">${wm.goodCount}</span> / <span style="color:#f87171">${wm.ngCount}</span></div></div>
          <div class="axis-mini"><div class="axis-mini-top"><span>서브스트레이트 수율</span></div><div class="axis-mini-pos" style="color:${wm.yieldPct >= 95 ? '#4ade80' : '#fbbf24'}">${wm.yieldPct.toFixed(1)} %</div></div>
        `;
      }

      const gridEl = document.getElementById('waferMapGrid');
      if (gridEl && wm.cells) {
        const wSig = `${wm.substrateId}:${wm.cells.map(c => c.binState).join('')}`;
        if (wSig !== lastWaferSig) {
          lastWaferSig = wSig;
          const isRound = wm.substrateKind === 'Wafer300mm';
          gridEl.className = `wafer-grid ${isRound ? 'round-wafer' : 'rect-tray'}`;
          gridEl.style.gridTemplateColumns = `repeat(${wm.cols}, 30px)`;
          gridEl.innerHTML = wm.cells.map(c => {
            if (c.isEdgeExcluded) {
              return `<div class="die-cell die-edge"></div>`;
            }
            const cls = c.binState === 0 ? 'die-skip'
              : c.binState === 2 ? 'die-active'
              : c.binState === 3 ? 'die-bin1'
              : c.binState === 4 ? 'die-bin9'
              : 'die-ready';
            const lbl = c.binState === 0 ? 'SKP'
              : c.binState === 2 ? '▶'
              : c.binState === 3 ? 'OK'
              : c.binState === 4 ? 'NG'
              : c.seqOrder;
            return `<div class="die-cell ${cls}" data-die-r="${c.row}" data-die-c="${c.col}" title="(${c.row},${c.col}) #${c.seqOrder} ${c.binCode}: ${escapeHtml(c.note)}">${lbl}</div>`;
          }).join('');
        }
      }
    }

    const oee = telemetry?.oee;
    if (oee) {
      const e10Badge = document.getElementById('e10StateBadge');
      if (e10Badge) {
        e10Badge.textContent = `SEMI E10: ${oee.currentE10State}`;
        e10Badge.className = `mono ${oee.currentE10State === 'UDT' ? 'badge-err' : 'badge-ok'}`;
      }

      const oeeKpis = document.getElementById('oeeKpiCards');
      if (oeeKpis) {
        const oeeCol = oee.oeePct >= 80 ? '#4ade80' : (oee.oeePct >= 60 ? '#38bdf8' : '#fbbf24');
        oeeKpis.innerHTML = `
          <div class="axis-mini"><div class="axis-mini-top"><span>종합설비효율 (OEE)</span></div><div class="axis-mini-pos" style="color:${oeeCol};font-size:17px;">${oee.oeePct.toFixed(1)} %</div></div>
          <div class="axis-mini"><div class="axis-mini-top"><span>가동률 (Availability)</span></div><div class="axis-mini-pos">${oee.availabilityPct.toFixed(1)} %</div></div>
          <div class="axis-mini"><div class="axis-mini-top"><span>성능효율 (Performance)</span></div><div class="axis-mini-pos">${oee.performancePct.toFixed(1)} %</div></div>
          <div class="axis-mini"><div class="axis-mini-top"><span>양품률 (Quality)</span></div><div class="axis-mini-pos" style="color:${oee.qualityPct >= 95 ? '#4ade80' : '#f87171'}">${oee.qualityPct.toFixed(1)} %</div></div>
        `;
      }

      const mtText = document.getElementById('oeeMtbfMttrText');
      if (mtText) {
        mtText.textContent = `MTBF: ${oee.mtbfSec.toFixed(1)}s | MTTR: ${oee.mttrSec.toFixed(1)}s | 비계획정지(고장): ${oee.failureCount}건`;
      }

      const totSec = Math.max(0.01, oee.productiveSec + oee.standbySec + oee.engineeringSec + oee.scheduledDowntimeSec + oee.unscheduledDowntimeSec);
      const segments = [
        { code: 'PRD(생산)', sec: oee.productiveSec, col: '#22c55e' },
        { code: 'SBY(대기)', sec: oee.standbySec, col: '#38bdf8' },
        { code: 'ENG(시운전)', sec: oee.engineeringSec, col: '#a855f7' },
        { code: 'SDT(계획정지)', sec: oee.scheduledDowntimeSec, col: '#f59e0b' },
        { code: 'UDT(고장정지)', sec: oee.unscheduledDowntimeSec, col: '#ef4444' }
      ];

      const barEl = document.getElementById('e10StackBar');
      if (barEl) {
        barEl.innerHTML = segments.map(s => {
          const pct = (s.sec / totSec) * 100;
          return pct > 0.2 ? `<div style="width:${pct.toFixed(2)}%;background:${s.col};" title="${s.code}: ${s.sec}s (${pct.toFixed(1)}%)"></div>` : '';
        }).join('');
      }

      const legEl = document.getElementById('e10LegendBox');
      if (legEl) {
        legEl.innerHTML = segments.map(s => {
          const pct = ((s.sec / totSec) * 100).toFixed(1);
          return `<span><strong style="color:${s.col}">■ ${s.code}</strong>: ${s.sec.toFixed(1)}s (${pct}%)</span>`;
        }).join('');
      }

      const sopBox = document.getElementById('sopChecklistContainer');
      if (sopBox) {
        const sSig = JSON.stringify(oee.activeSopGuides || []);
        if (sSig !== lastOeeSig) {
          lastOeeSig = sSig;
          if (!oee.activeSopGuides?.length) {
            sopBox.innerHTML = `
              <div class="validation-box valid">
                ✅ <strong>현재 활성 설비 알람 없음 (정상 운전 가능)</strong><br/>
                안전 도어 개방(#1002), 클램프 끼임(#2001), 진공 누설(#2003), 비전 NG(#3001), FDC 과부하(#4001) 등 알람 발생 시 해당 알람 전용 표준 조치 절차서(SOP)가 즉시 표시됩니다.
              </div>
            `;
          } else {
            sopBox.innerHTML = oee.activeSopGuides.map(sop => `
              <div class="sop-card">
                <div style="display:flex;justify-content:space-between;align-items:center;">
                  <strong style="color:#fca5a5;">📋 [${escapeHtml(sop.sopId)}] 알람 #${sop.alarmCode} (${escapeHtml(sop.alarmName)})</strong>
                  <span class="mono" style="font-size:11px;color:#fbbf24;">예상 복구시간: ${sop.estimatedRecoveryMin}분</span>
                </div>
                <div style="font-size:11.5px;color:#fde68a;font-weight:700;">⚠️ ${escapeHtml(sop.safetyLockoutNote)}</div>
                <div style="display:flex;flex-direction:column;gap:3px;font-size:11.5px;color:#e2e8f0;">
                  ${sop.checkSteps.map(step => `<div>☑️ ${escapeHtml(step)}</div>`).join('')}
                </div>
              </div>
            `).join('');
          }
        }
      }
    }
  }

  // --- Tab 11: SEMI E84 OHT/AGV Logistics & Multi-Cell Fleet Line Control ---
  let latestLogisticsState = null;

  async function pollLogisticsIfActive(force = false) {
    const tab = document.getElementById('tab-logistics');
    if (!force && (!tab || !tab.classList.contains('active'))) return;
    try {
      const resp = await fetch('/api/logistics/dashboard');
      const data = await resp.json();
      latestLogisticsState = data;
      renderLogisticsDashboard(data);
    } catch {
      // Ignore transient poll errors
    }
  }

  async function sendFleetCmd(command, targetCellId = 'ALL', recipeId = null) {
    const res = await postJson('/api/logistics/fleet/command', { command, targetCellId, recipeId });
    showToast(res.message || `플릿 지령(${command}) 처리됨`, !!res.accepted);
    await pollLogisticsIfActive(true);
  }

  function renderLogisticsDashboard(data) {
    if (!data) return;
    if (data.e84) renderE84Panel(data.e84);
    if (data.fleet) renderFleetPanel(data.fleet);
  }

  function renderE84Panel(e84) {
    const isErr = e84.step === 'TimeoutError' || e84.step === 'SafetyInterlockAborted' || e84.lightCurtainTripped;
    const badge = document.getElementById('e84StepBadge');
    if (badge) {
      badge.textContent = `${e84.portId} (${e84.vehicleType}): ${e84.step} · ${e84.carrierPresent ? e84.currentCarrierId : 'EMPTY'}`;
      badge.className = `mono ${isErr ? 'badge-err' : 'badge-ok'}`;
    }

    const vLabel = document.getElementById('e84VehicleLabel');
    if (vLabel) {
      const icon = e84.vehicleType === 'AGV' ? '🤖 AGV-01' : '🚈 OHT-01';
      vLabel.textContent = `${icon} ⇄ ${e84.portId} (${e84.direction === 'None' ? '대기' : e84.direction})`;
    }

    const tpLabel = document.getElementById('e84TimerLabel');
    if (tpLabel) {
      tpLabel.textContent = e84.activeTimerName !== 'None'
        ? `${e84.activeTimerName}: ${e84.activeTimerElapsedMs}/${e84.activeTimerLimitMs}ms`
        : `누적 Load:${e84.totalLoadsCompleted} / Unload:${e84.totalUnloadsCompleted}`;
    }

    const hoistPct = document.getElementById('e84HoistPctText');
    if (hoistPct) hoistPct.textContent = `${e84.hoistProgressPct.toFixed(0)}%`;
    const hoistBar = document.getElementById('e84HoistBar');
    if (hoistBar) hoistBar.style.width = `${Math.max(0, Math.min(100, e84.hoistProgressPct))}%`;

    const curtainBeam = document.getElementById('e84CurtainBeam');
    if (curtainBeam) curtainBeam.classList.toggle('tripped', !!e84.lightCurtainTripped);
    const curtainTxt = document.getElementById('e84CurtainStatus');
    if (curtainTxt) {
      curtainTxt.textContent = e84.lightCurtainTripped ? '🚨 INTRUSION!' : '✅ CLEAR';
      curtainTxt.style.color = e84.lightCurtainTripped ? '#f87171' : '#4ade80';
    }

    const btnCurtain = document.getElementById('btnE84Curtain');
    if (btnCurtain) {
      btnCurtain.textContent = e84.lightCurtainTripped ? '🟢 광학 안전 커튼 복구' : '🚧 광학 안전 커튼 침입';
    }
    const btnTp = document.getElementById('btnE84TpFault');
    if (btnTp) {
      btnTp.textContent = e84.injectTpTimeout ? '⏱️ TP 타임아웃 주입 해제(ON)' : '⏱️ TP 타임아웃 결함 주입';
      btnTp.style.borderColor = e84.injectTpTimeout ? '#f59e0b' : '';
    }
    const chkAuto = document.getElementById('chkE84AutoLot');
    if (chkAuto) chkAuto.checked = !!e84.autoStartLotOnLoad;

    const carrierBox = document.getElementById('e84CarrierBoxText');
    if (carrierBox) {
      carrierBox.textContent = e84.carrierPresent ? `📦 ${e84.currentCarrierId} (안착됨)` : '⬜ EMPTY (공포트)';
      carrierBox.style.color = e84.carrierPresent ? '#4ade80' : '#94a3b8';
    }

    const s = e84.signals || {};
    const activePins = [
      { id: 'CS_0', val: s.cs0 },
      { id: 'CS_1', val: s.cs1 },
      { id: 'VALID', val: s.valid },
      { id: 'TR_REQ', val: s.trReq },
      { id: 'BUSY', val: s.busy },
      { id: 'COMPT', val: s.compt }
    ];
    const activeBox = document.getElementById('e84ActivePins');
    if (activeBox) {
      activeBox.innerHTML = activePins.map(p => `
        <div class="e84-pin clickable ${p.val ? 'on-active' : ''}" data-e84-pin="${p.id}" data-e84-val="${p.val ? '1' : '0'}">
          <div>${p.id}</div>
          <div class="mono" style="font-size:10px;">${p.val ? 'HIGH(1)' : 'LOW(0)'}</div>
        </div>
      `).join('');
    }

    const passivePins = [
      { id: 'L_REQ', val: s.lReq, safety: false },
      { id: 'U_REQ', val: s.uReq, safety: false },
      { id: 'READY', val: s.ready, safety: false },
      { id: 'HO_AVBL', val: s.hoAvbl, safety: true },
      { id: 'ES', val: s.es, safety: true },
      { id: 'CONT', val: s.cont, safety: false }
    ];
    const passiveBox = document.getElementById('e84PassivePins');
    if (passiveBox) {
      passiveBox.innerHTML = passivePins.map(p => {
        const cls = p.val ? 'on-passive' : (p.safety ? 'off-danger' : '');
        return `
          <div class="e84-pin ${cls}">
            <div>${p.id}</div>
            <div class="mono" style="font-size:10px;">${p.val ? 'HIGH(1)' : 'LOW(0)'}</div>
          </div>
        `;
      }).join('');
    }

    const msgBox = document.getElementById('e84LastMsgBox');
    if (msgBox) {
      msgBox.className = isErr ? 'validation-box' : 'validation-box valid';
      msgBox.style.borderColor = isErr ? '#ef4444' : '#22c55e';
      msgBox.textContent = e84.lastEventMessage || '';
    }

    drawE84WaveformChart(e84.waveform || []);

    const logBox = document.getElementById('e84LogList');
    if (logBox) {
      logBox.innerHTML = (e84.transitionLogs || []).map(l => `<div>${escapeHtml(l)}</div>`).join('');
    }
  }

  function drawE84WaveformChart(samples) {
    const canvas = document.getElementById('e84WaveformCanvas');
    if (!canvas) return;
    const dpr = window.devicePixelRatio || 1;
    const w = canvas.clientWidth || 520;
    const h = canvas.clientHeight || 195;
    if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
      canvas.width = Math.round(w * dpr);
      canvas.height = Math.round(h * dpr);
    }
    const ctx = canvas.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const channels = [
      { bit: 0, name: 'CS_0', col: '#38bdf8' },
      { bit: 1, name: 'VALID', col: '#38bdf8' },
      { bit: 2, name: 'L_REQ', col: '#4ade80' },
      { bit: 3, name: 'U_REQ', col: '#4ade80' },
      { bit: 4, name: 'TR_REQ', col: '#38bdf8' },
      { bit: 5, name: 'READY', col: '#4ade80' },
      { bit: 6, name: 'BUSY', col: '#facc15' },
      { bit: 7, name: 'COMPT', col: '#38bdf8' },
      { bit: 8, name: 'HO_AVBL', col: '#a78bfa' },
      { bit: 9, name: 'ES', col: '#fb7185' }
    ];

    const leftPad = 62;
    const rightPad = 10;
    const rowH = (h - 8) / channels.length;
    const plotW = Math.max(40, w - leftPad - rightPad);

    ctx.font = 'bold 10px Consolas, monospace';
    channels.forEach((ch, idx) => {
      const yTop = 4 + idx * rowH;
      const yLow = yTop + rowH - 4;
      const yHigh = yTop + 4;

      ctx.strokeStyle = 'rgba(51, 65, 85, 0.35)';
      ctx.lineWidth = 1;
      ctx.beginPath();
      ctx.moveTo(leftPad, yLow);
      ctx.lineTo(w - rightPad, yLow);
      ctx.stroke();

      ctx.fillStyle = ch.col;
      ctx.fillText(ch.name, 6, yLow - 2);

      if (samples.length > 0) {
        ctx.strokeStyle = ch.col;
        ctx.lineWidth = 1.7;
        ctx.beginPath();
        const stepX = samples.length > 1 ? plotW / (samples.length - 1) : plotW;
        for (let i = 0; i < samples.length; i++) {
          const isHigh = ((samples[i].bitMask >> ch.bit) & 1) === 1;
          const x = leftPad + i * stepX;
          const y = isHigh ? yHigh : yLow;
          if (i === 0) {
            ctx.moveTo(x, y);
          } else {
            const prevHigh = ((samples[i - 1].bitMask >> ch.bit) & 1) === 1;
            const prevY = prevHigh ? yHigh : yLow;
            if (prevY !== y) ctx.lineTo(x, prevY); // crisp square-wave digital edge!
            ctx.lineTo(x, y);
          }
        }
        if (samples.length === 1) {
          const isHigh = ((samples[0].bitMask >> ch.bit) & 1) === 1;
          ctx.lineTo(w - rightPad, isHigh ? yHigh : yLow);
        }
        ctx.stroke();
      }
    });
  }

  function renderFleetPanel(fleet) {
    const badge = document.getElementById('fleetStatusBadge');
    if (badge) {
      badge.textContent = `${fleet.lineId} · ${fleet.lineStatus}`;
      badge.className = `mono ${fleet.lineStatus === 'DOWN_ALARM' ? 'badge-err' : 'badge-ok'}`;
    }

    const kpiBox = document.getElementById('fleetKpiCards');
    if (kpiBox) {
      const uphCol = fleet.totalLineUph > 0 ? '#4ade80' : '#f87171';
      kpiBox.innerHTML = `
        <div class="axis-mini"><div class="axis-mini-top"><span>라인 유효 처리량 (UPH)</span></div><div class="axis-mini-pos" style="color:${uphCol};font-size:16px;">${fleet.totalLineUph.toFixed(0)} pcs/h</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>플릿 평균 OEE</span></div><div class="axis-mini-pos">${fleet.fleetAvgOeePct.toFixed(1)} %</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>라인 밸런스 효율 (LOB)</span></div><div class="axis-mini-pos" style="color:#38bdf8;">${fleet.lineBalanceEfficiencyPct.toFixed(1)} %</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>라인 총 재공 (WIP)</span></div><div class="axis-mini-pos">${fleet.totalWipUnits} pcs</div></div>
      `;
    }

    const rail = document.getElementById('amhsRailTrack');
    if (rail) {
      const stops = [
        { pos: 15, lbl: 'CELL-01' },
        { pos: 40, lbl: 'CELL-02 [LIVE]' },
        { pos: 65, lbl: 'CELL-03' },
        { pos: 88, lbl: 'CELL-04' }
      ];
      rail.innerHTML = `
        <div class="amhs-rail-line"></div>
        ${stops.map(st => `<div class="amhs-stop-marker" style="left:${st.pos}%;">▲ ${st.lbl}</div>`).join('')}
        ${(fleet.vehicles || []).map(v => {
          const icon = v.vehicleKind === 'AGV' ? '🤖' : '🚈';
          const leftClamped = Math.max(6, Math.min(94, v.bayPositionPct));
          return `<div class="amhs-vehicle-tag" style="left:${leftClamped}%;">${icon} ${escapeHtml(v.vehicleId)} [${escapeHtml(v.carryingId)}] → ${escapeHtml(v.targetStop)}</div>`;
        }).join('')}
      `;
    }

    const cellsGrid = document.getElementById('fleetCellsGrid');
    if (cellsGrid) {
      cellsGrid.innerHTML = (fleet.cells || []).map(c => {
        const cardCls = [
          'fleet-cell-card',
          c.isLivePrimary ? 'primary-live' : '',
          c.isBottleneck ? 'bottleneck' : '',
          c.activeAlarm ? 'down-alarm' : ''
        ].filter(Boolean).join(' ');
        const stateCol = c.activeAlarm ? '#f87171' : (c.packMlState === 'Execute' ? '#4ade80' : '#38bdf8');
        return `
          <div class="${cardCls}">
            <div style="display:flex;justify-content:space-between;align-items:center;gap:4px;">
              <strong style="font-size:12.5px;color:#f8fafc;">${escapeHtml(c.cellId)} · ${escapeHtml(c.cellName)}</strong>
              <div style="display:flex;gap:4px;align-items:center;">
                ${c.isBottleneck ? '<span class="verdict-pill verdict-fail" style="background:#92400e;color:#fde68a;">🔥 병목</span>' : ''}
                <span class="mono" style="font-size:11px;font-weight:800;color:${stateCol};">${escapeHtml(c.packMlState)} (${escapeHtml(c.semiE10State)})</span>
              </div>
            </div>
            <div style="font-size:11px;color:#94a3b8;">${escapeHtml(c.processRole)} · 캐리어 <span class="mono" style="color:#cbd5e1;">${escapeHtml(c.carrierId)}</span></div>
            <div class="mono" style="display:grid;grid-template-columns:repeat(4,1fr);gap:4px;font-size:11px;background:#070c16;padding:5px 6px;border-radius:5px;">
              <span>Tact: <strong>${c.cycleTactMs.toFixed(0)}ms</strong></span>
              <span>UPH: <strong style="color:#4ade80;">${c.uph.toFixed(0)}</strong></span>
              <span>OEE: <strong>${c.oeePct.toFixed(1)}%</strong></span>
              <span>WIP: <strong>${c.wipCount}</strong> (${c.completedCount}완)</span>
            </div>
            ${c.activeAlarm
              ? `<div style="font-size:11px;color:#fca5a5;font-weight:700;">🚨 ${escapeHtml(c.activeAlarm)}</div>`
              : `<div style="font-size:10.5px;color:#64748b;display:flex;justify-content:space-between;"><span>레시피: ${escapeHtml(c.activeRecipeId)}</span><span>건강도 ${measured(c.fdcHealthPct) ? `${c.fdcHealthPct.toFixed(1)}%` : '측정 안 함'} · ${escapeHtml(c.gemControlState)}</span></div>`}
          </div>
        `;
      }).join('');
    }

    const bnBox = document.getElementById('fleetBottleneckBox');
    if (bnBox) {
      const isDown = fleet.lineStatus === 'DOWN_ALARM';
      bnBox.style.borderColor = isDown ? '#ef4444' : '#f59e0b';
      bnBox.innerHTML = `${isDown ? '🚨' : '🔍'} <strong>라인 제약 공정(Bottleneck) 진단:</strong> ${escapeHtml(fleet.bottleneckSummary)}`;
    }

    const evBox = document.getElementById('fleetEventList');
    if (evBox) {
      evBox.innerHTML = (fleet.fleetEvents || []).map(e => `<div>${escapeHtml(e)}</div>`).join('');
    }
  }

  // --- Tab 12: RFID/S3F17 Genealogy (e-DHR), Run-to-Run (R2R) APC & 3D Blackbox Flight Recorder ---
  let latestTraceState = null;
  let activeBlackboxCapsule = null;
  let lastLoadedIncidentId = '';
  let blackboxPlayTimer = null;

  async function pollTraceabilityIfActive(force = false) {
    const tab = document.getElementById('tab-trace-apc');
    if (!force && (!tab || !tab.classList.contains('active'))) return;
    try {
      const q = document.getElementById('genealogySearchInput')?.value || '';
      const resp = await fetch(`/api/traceability/dashboard?query=${encodeURIComponent(q)}`);
      const data = await resp.json();
      latestTraceState = data;
      renderRfidAndGenealogy(data.rfid, data.genealogyRows || []);
      renderR2RPanel(data.r2r);
      await syncBlackboxIncidents(data.blackboxIncidents || [], data.blackboxRollingFrames || 0);
    } catch {
      // Ignore transient poll errors
    }
  }

  function renderRfidAndGenealogy(rfid, rows) {
    if (rfid) {
      const isOk = rfid.verificationStatus === 'VERIFIED_PROCEED';
      const badge = document.getElementById('rfidStatusBadge');
      if (badge) {
        badge.textContent = `${rfid.carrierId} · ${rfid.verificationStatus}`;
        badge.className = `mono ${isOk ? 'badge-ok' : 'badge-err'}`;
      }

      const meta = document.getElementById('rfidMetaBar');
      if (meta) {
        meta.innerHTML = `🏷️ UID: <strong style="color:#38bdf8;">${escapeHtml(rfid.rfidUidHex)}</strong> | Lot: <strong style="color:#4ade80;">${escapeHtml(rfid.lotId)}</strong> | 자재: ${escapeHtml(rfid.materialGrade)} | Host: ${escapeHtml(rfid.lastHostAction)}`;
      }

      const validTxt = document.getElementById('rfidValidSlotText');
      if (validTxt) {
        validTxt.textContent = `${rfid.validSlotCount} / ${(rfid.slotMap || []).length} 매`;
      }

      const grid = document.getElementById('rfidSlotMapGrid');
      if (grid) {
        grid.innerHTML = (rfid.slotMap || []).map((st, idx) => {
          const cls = st === 2 ? 'slot-pill cross' : (st === 1 ? 'slot-pill present' : 'slot-pill');
          const lbl = st === 2 ? 'X' : (idx + 1);
          return `<div class="${cls}" title="Slot #${idx + 1}: ${st === 2 ? 'CROSS-SLOTTED (불량!)' : (st === 1 ? 'Present' : 'Empty')}">${lbl}</div>`;
        }).join('');
      }
    }

    const tbody = document.querySelector('#genealogyTable tbody');
    if (tbody) {
      tbody.innerHTML = rows.length
        ? rows.map(r => {
            const ok = r.verdict === 'BIN1_GOOD';
            return `<tr>
              <td class="mono" style="color:#38bdf8;font-weight:700;">${escapeHtml(r.unitSerialId)}</td>
              <td class="mono">${escapeHtml(r.carrierId)}<br/><span style="color:#64748b;font-size:10px;">${escapeHtml(r.lotId)}</span></td>
              <td class="mono">${escapeHtml(r.substrateCoord)}</td>
              <td class="mono">${r.rawVisionDxMm.toFixed(3)}, ${r.rawVisionDyMm.toFixed(3)}</td>
              <td class="mono" style="color:#a78bfa;">${r.appliedR2ROffsetXUm.toFixed(1)}, ${r.appliedR2ROffsetYUm.toFixed(1)}</td>
              <td class="mono" style="color:${r.residualErrorUm <= 45 ? '#4ade80' : '#fbbf24'};font-weight:700;">${r.residualErrorUm.toFixed(1)}</td>
              <td class="mono">${r.peakVacuumKpa.toFixed(0)}kPa / ${r.servoTorquePct.toFixed(0)}%</td>
              <td><span class="verdict-pill ${ok ? 'verdict-ok' : 'verdict-fail'}">${ok ? 'BIN1' : 'BIN9'}</span></td>
            </tr>`;
          }).join('')
        : '<tr><td colspan="8" style="text-align:center;color:#64748b;padding:12px;">아직 생산된 단품 e-DHR 이력이 없습니다. 자동운전(START) 또는 R2R 시뮬레이션을 실행하십시오.</td></tr>';
    }
  }

  function renderR2RPanel(r2r) {
    if (!r2r) return;
    const badge = document.getElementById('r2rStatusBadge');
    if (badge) {
      badge.textContent = r2r.isClampAlarmLatched
        ? `⚠️ CLAMP LIMIT (±${r2r.guardbandLimitUm}um)`
        : `${r2r.enabled ? '🟢 APC ON' : '⚪ APC OFF'} · 오차절감 ${r2r.errorReductionPct.toFixed(1)}%`;
      badge.className = `mono ${r2r.isClampAlarmLatched ? 'badge-err' : (r2r.enabled ? 'badge-ok' : 'paused-tag')}`;
    }

    const chk = document.getElementById('chkR2REnabled');
    if (chk) chk.checked = !!r2r.enabled;

    const btnDrift = document.getElementById('btnR2RToggleDrift');
    if (btnDrift) {
      btnDrift.textContent = r2r.injectThermalDrift ? '🔥 열변위 드리프트 주입: ON' : '🔥 열변위 드리프트 주입: OFF';
      btnDrift.className = `btn btn-sm ${r2r.injectThermalDrift ? 'btn-abort' : 'btn-hold'}`;
    }

    const kpiBox = document.getElementById('r2rKpiCards');
    if (kpiBox) {
      kpiBox.innerHTML = `
        <div class="axis-mini"><div class="axis-mini-top"><span>현재 R2R 역보정량 (X, Y)</span></div><div class="axis-mini-pos" style="color:#a78bfa;">${r2r.currentOffsetXUm.toFixed(1)}, ${r2r.currentOffsetYUm.toFixed(1)} um</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>누적 스핀들 열변위</span></div><div class="axis-mini-pos" style="color:${Math.abs(r2r.accumulatedThermalXUm) > 60 ? '#fb923c' : '#cbd5e1'};">${r2r.accumulatedThermalXUm.toFixed(1)}, ${r2r.accumulatedThermalYUm.toFixed(1)} um</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>미보정 평균 → 보정 후 잔차</span></div><div class="axis-mini-pos" style="color:#4ade80;">${r2r.avgUncompensatedUm.toFixed(1)} → ${r2r.avgResidualUm.toFixed(1)} um</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>APC 오차 억제율</span></div><div class="axis-mini-pos" style="color:#38bdf8;">${r2r.errorReductionPct.toFixed(1)} %</div></div>
      `;
    }

    drawR2RTrendChart(r2r);
  }

  function drawR2RTrendChart(r2r) {
    const canvas = document.getElementById('r2rTrendCanvas');
    if (!canvas) return;
    const pts = r2r.history || [];
    const dpr = window.devicePixelRatio || 1;
    const rect = canvas.getBoundingClientRect();
    const w = Math.max(320, rect.width || 520);
    const h = Math.max(130, rect.height || 150);
    if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
      canvas.width = Math.round(w * dpr);
      canvas.height = Math.round(h * dpr);
    }
    const ctx = canvas.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const padL = 46;
    const padR = 14;
    const padT = 20;
    const padB = 20;
    const pw = w - padL - padR;
    const ph = h - padT - padB;

    const maxVal = Math.max(120, r2r.guardbandLimitUm * 1.05, ...pts.map(p => Math.max(p.uncompensatedErrorUm, p.residualRadialUm)));
    const yOf = val => padT + ph - (Math.min(maxVal, Math.max(0, val)) / maxVal) * ph;

    // Guardband line
    const yClamp = yOf(r2r.guardbandLimitUm);
    ctx.setLineDash([4, 4]);
    ctx.strokeStyle = 'rgba(239, 68, 68, 0.7)';
    ctx.beginPath(); ctx.moveTo(padL, yClamp); ctx.lineTo(w - padR, yClamp); ctx.stroke();
    ctx.setLineDash([]);
    ctx.font = '10px Consolas, monospace';
    ctx.fillStyle = '#f87171';
    ctx.fillText(`Clamp ${r2r.guardbandLimitUm}um`, padL + 4, Math.max(11, yClamp - 4));

    // Zero baseline & Y labels
    ctx.strokeStyle = '#1e293b';
    ctx.beginPath(); ctx.moveTo(padL, padT + ph); ctx.lineTo(w - padR, padT + ph); ctx.stroke();
    ctx.fillStyle = '#94a3b8';
    ctx.fillText(`${Math.round(maxVal)}u`, 4, padT + 8);
    ctx.fillText('0u', 18, padT + ph);

    // Legend
    ctx.fillStyle = '#fb923c';
    ctx.fillText('--- 미보정 열변위 오차(um)', w - 275, 13);
    ctx.fillStyle = '#4ade80';
    ctx.fillText('━━ R2R 보정 후 잔차(um)', w - 135, 13);

    if (pts.length < 2) return;
    const stepX = pw / (pts.length - 1);

    // 1) Orange dashed curve: Uncompensated thermal drift error
    ctx.setLineDash([5, 3]);
    ctx.strokeStyle = '#fb923c';
    ctx.lineWidth = 1.6;
    ctx.beginPath();
    pts.forEach((p, i) => {
      const x = padL + i * stepX;
      const y = yOf(p.uncompensatedErrorUm);
      if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
    });
    ctx.stroke();
    ctx.setLineDash([]);

    // 2) Neon green solid curve: Closed-loop R2R residual error
    ctx.strokeStyle = '#4ade80';
    ctx.lineWidth = 2.1;
    ctx.beginPath();
    pts.forEach((p, i) => {
      const x = padL + i * stepX;
      const y = yOf(p.residualRadialUm);
      if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
    });
    ctx.stroke();
  }

  async function syncBlackboxIncidents(incidents, rollingFrames) {
    const bufBadge = document.getElementById('blackboxBufferBadge');
    if (bufBadge) {
      bufBadge.textContent = `50Hz 버퍼 ${rollingFrames}f · 캡슐 ${incidents.length}건`;
    }

    const sel = document.getElementById('blackboxIncidentSelect');
    if (!sel) return;

    if (!incidents.length) {
      sel.innerHTML = '<option value="">(보존된 사고 캡슐 없음 — 알람 발생 시 자동 동결)</option>';
      return;
    }

    const sig = incidents.map(i => i.incidentId).join(',');
    if (sel.dataset.sig !== sig) {
      sel.dataset.sig = sig;
      sel.innerHTML = incidents.map(inc => {
        const alarmTag = inc.triggerAlarmCode > 0 ? `#${inc.triggerAlarmCode}` : 'SNAPSHOT';
        return `<option value="${escapeHtml(inc.incidentId)}">[${escapeHtml(inc.incidentId)}] ${alarmTag} ${escapeHtml(inc.triggerTitle)} (${inc.frameCount}f)</option>`;
      }).join('');
    }

    if (!activeBlackboxCapsule || (incidents[0].incidentId !== lastLoadedIncidentId && !blackboxPlayTimer)) {
      await loadBlackboxCapsuleById(incidents[0].incidentId);
    }
  }

  async function loadBlackboxCapsuleById(incidentId) {
    if (!incidentId) return;
    const resp = await fetch(`/api/traceability/blackbox/capsule?incidentId=${encodeURIComponent(incidentId)}`);
    const data = await resp.json();
    if (data.found && data.capsule) {
      setActiveBlackboxCapsule(data.capsule, data.incidents || []);
    }
  }

  function setActiveBlackboxCapsule(capsule, incidents) {
    stopBlackboxPlayback();
    activeBlackboxCapsule = capsule;
    lastLoadedIncidentId = capsule.summary.incidentId;

    const sel = document.getElementById('blackboxIncidentSelect');
    if (sel && incidents?.length) {
      sel.dataset.sig = incidents.map(i => i.incidentId).join(',');
      sel.innerHTML = incidents.map(inc => {
        const alarmTag = inc.triggerAlarmCode > 0 ? `#${inc.triggerAlarmCode}` : 'SNAPSHOT';
        return `<option value="${escapeHtml(inc.incidentId)}">[${escapeHtml(inc.incidentId)}] ${alarmTag} ${escapeHtml(inc.triggerTitle)} (${inc.frameCount}f)</option>`;
      }).join('');
      sel.value = capsule.summary.incidentId;
    }

    const slider = document.getElementById('blackboxTimelineSlider');
    if (slider) {
      slider.min = '0';
      slider.max = String(Math.max(0, capsule.frames.length - 1));
      slider.value = String(capsule.summary.triggerFrameIndex);
    }

    const minLbl = document.getElementById('blackboxMinTimeLbl');
    const maxLbl = document.getElementById('blackboxMaxTimeLbl');
    if (minLbl) minLbl.textContent = `-${capsule.summary.preWindowMs.toFixed(0)} ms`;
    if (maxLbl) maxLbl.textContent = `+${capsule.summary.postWindowMs.toFixed(0)} ms`;

    const titleEl = document.getElementById('blackboxIncidentTitle');
    if (titleEl) {
      titleEl.textContent = `📼 [${capsule.summary.incidentId}] ${capsule.summary.triggerTitle} — ${capsule.summary.triggerDetail}`;
    }

    renderBlackboxFrameAtIndex(capsule.summary.triggerFrameIndex);
  }

  function renderBlackboxFrameAtIndex(idx) {
    if (!activeBlackboxCapsule || !activeBlackboxCapsule.frames?.length) return;
    const clamped = Math.max(0, Math.min(activeBlackboxCapsule.frames.length - 1, idx));
    const frame = activeBlackboxCapsule.frames[clamped];
    const slider = document.getElementById('blackboxTimelineSlider');
    if (slider && parseInt(slider.value, 10) !== clamped) {
      slider.value = String(clamped);
    }

    const t = frame.relativeOffsetMs;
    const isTrig = clamped === activeBlackboxCapsule.summary.triggerFrameIndex;
    const timeEl = document.getElementById('blackboxTimeReadout');
    if (timeEl) {
      timeEl.textContent = `Frame ${clamped + 1}/${activeBlackboxCapsule.frames.length} · t = ${t >= 0 ? '+' : ''}${t.toFixed(1)} ms${isTrig ? ' [💥 TRIGGER]' : ''}`;
      timeEl.style.color = isTrig ? '#f87171' : (t < 0 ? '#38bdf8' : '#fbbf24');
    }

    const insp = document.getElementById('blackboxFrameInspector');
    if (insp) {
      const axesCards = (frame.axes || []).map(a => `
        <div class="axis-mini" style="padding:6px 8px;">
          <div class="axis-mini-top">
            <span>${escapeHtml(a.id)}</span>
            <span style="color:${a.isBusy ? '#fbbf24' : '#4ade80'}">${a.isBusy ? 'MOVING' : 'IN-POS'}</span>
          </div>
          <div class="axis-mini-pos">${a.actualPos.toFixed(2)} <span style="font-size:10px;color:#94a3b8;">(목표 ${a.targetPos.toFixed(1)})</span></div>
        </div>`).join('');

      const cylCards = (frame.cylinders || []).map(c => {
        const pct = Math.round((c.strokeRatio || 0) * 100);
        return `<span class="hs-chip" style="cursor:default;">🔧 ${escapeHtml(c.id)}: <strong>${pct}%</strong></span>`;
      }).join('');

      const vacCards = (frame.vacuums || []).map(v => {
        const on = !!v.isVacSensor;
        return `<span class="hs-chip ${on ? 'on' : ''}" style="cursor:default;">🌀 ${escapeHtml(v.id)}: <strong>${on ? 'ON' : 'OFF'}</strong> (${v.pressureMeasured === false || !measured(v.pressureKpa) ? '측정 안 함' : `${Number(v.pressureKpa || 0).toFixed(1)}kPa`})</span>`;
      }).join('');

      const unitsHtml = (frame.units || []).map(u => `
        <div class="axis-mini" style="padding:6px 8px;">
          <div style="color:#7dd3fc;font-weight:700;font-size:11px;">${escapeHtml(u.unitId)}</div>
          <div style="color:#e2e8f0;margin-top:2px;">▶ ${escapeHtml(u.activeStateId)}</div>
        </div>`).join('');

      const diHex = '0x' + Number(frame.diMask || 0).toString(16).toUpperCase().padStart(4, '0');
      const doHex = '0x' + Number(frame.doMask || 0).toString(16).toUpperCase().padStart(4, '0');
      insp.innerHTML = `
        <div style="display:flex;justify-content:space-between;align-items:center;padding-bottom:7px;margin-bottom:8px;border-bottom:1px solid #1e293b;">
          <span>PackML: <strong style="color:${frame.eStopLatched ? '#f87171' : '#4ade80'};">${escapeHtml(frame.packMlState)}</strong> | E-Stop: <strong style="color:${frame.eStopLatched ? '#f87171' : '#4ade80'};">${frame.eStopLatched ? 'LATCHED (차단됨)' : 'OK'}</strong></span>
          <span>DI=<strong style="color:#4ade80;">${diHex}</strong> · DO=<strong style="color:#38bdf8;">${doHex}</strong></span>
        </div>
        <div style="font-size:11px;color:#94a3b8;margin-bottom:4px;">🎯 서보 축 궤적 (50Hz 스냅샷)</div>
        <div class="axis-bars" style="margin-bottom:8px;">${axesCards || '<span style="color:#64748b;">축 데이터 없음</span>'}</div>
        ${(cylCards || vacCards) ? `<div style="font-size:11px;color:#94a3b8;margin-bottom:4px;">🔧 공압 실린더 &amp; 진공 상태</div><div style="display:flex;flex-wrap:wrap;gap:6px;margin-bottom:8px;">${cylCards}${vacCards}</div>` : ''}
        <div style="font-size:11px;color:#94a3b8;margin-bottom:4px;">🧩 병렬 유닛 실행 단계</div>
        <div class="axis-bars">${unitsHtml || '<span style="color:#64748b;">유닛 데이터 없음</span>'}</div>
      `;
    }
  }

  function toggleBlackboxPlayback() {
    if (!activeBlackboxCapsule || !activeBlackboxCapsule.frames?.length) {
      showToast('먼저 [📼 현재 순간 스냅샷 동결] 또는 알람 발생으로 캡슐을 생성하십시오.', false);
      return;
    }
    if (blackboxPlayTimer) {
      stopBlackboxPlayback();
      return;
    }
    const btn = document.getElementById('btnBlackboxPlayPause');
    if (btn) btn.textContent = '⏸ 일시정지';

    const slider = document.getElementById('blackboxTimelineSlider');
    let cur = parseInt(slider?.value || '0', 10);
    if (cur >= activeBlackboxCapsule.frames.length - 1) cur = 0;

    blackboxPlayTimer = setInterval(() => {
      if (!activeBlackboxCapsule) {
        stopBlackboxPlayback();
        return;
      }
      cur++;
      if (cur >= activeBlackboxCapsule.frames.length) {
        stopBlackboxPlayback();
        return;
      }
      renderBlackboxFrameAtIndex(cur);
    }, 100); // 20ms frame played every 100ms = crisp 0.2x Slow-Motion Forensic Replay!
  }

  function stopBlackboxPlayback() {
    if (blackboxPlayTimer) {
      clearInterval(blackboxPlayTimer);
      blackboxPlayTimer = null;
    }
    const btn = document.getElementById('btnBlackboxPlayPause');
    if (btn) btn.textContent = '▶ 슬로모션 재생';
  }

  // =========================================================================
  // Tab 13: 7-Segment S-Curve Trajectory & Ubuntu Server RT / Watchdog
  // =========================================================================
  let latestRtKernelState = null;
  let latestSCurveProfile = null;

  async function pollRtMotionIfActive(force = false) {
    const panel = document.getElementById('tab-rt-scurve');
    if (!force && (!panel || !panel.classList.contains('active'))) return;
    try {
      const targetPos = parseFloat(document.getElementById('inpScurveTarget')?.value || '360');
      const maxVel = parseFloat(document.getElementById('inpScurveVel')?.value || '1000');
      const maxAccel = parseFloat(document.getElementById('inpScurveAccel')?.value || '6000');
      const maxJerk = parseFloat(document.getElementById('inpScurveJerk')?.value || '60000');
      const url = `/api/rt-motion/dashboard?startPos=0&targetPos=${encodeURIComponent(targetPos)}&maxVel=${encodeURIComponent(maxVel)}&maxAccel=${encodeURIComponent(maxAccel)}&maxJerk=${encodeURIComponent(maxJerk)}`;
      const resp = await fetch(url);
      if (!resp.ok) return;
      const data = await resp.json();
      if (data.scurve && (!latestSCurveProfile || force)) {
        renderSCurveProfile(data.scurve);
      }
      if (data.rtKernel) {
        renderRtKernelDashboard(data.rtKernel);
      }
    } catch {
      // Ignore transient poll error
    }
  }

  async function computeSCurveFromInputs() {
    const targetPos = parseFloat(document.getElementById('inpScurveTarget')?.value || '360');
    const maxVelocity = parseFloat(document.getElementById('inpScurveVel')?.value || '1000');
    const maxAcceleration = parseFloat(document.getElementById('inpScurveAccel')?.value || '6000');
    const maxJerk = parseFloat(document.getElementById('inpScurveJerk')?.value || '60000');
    const profile = await postJson('/api/rt-motion/scurve', {
      startPos: 0,
      targetPos,
      maxVelocity,
      maxAcceleration,
      maxJerk
    });
    if (profile && profile.samples) {
      renderSCurveProfile(profile);
      showToast(`7구간 S-Curve 계산 완료: ${profile.totalDurationMs.toFixed(1)}ms (잔류진동 -${profile.vibrationReductionPct.toFixed(1)}%)`, true);
    }
  }

  function renderSCurveProfile(profile) {
    latestSCurveProfile = profile;
    const badge = document.getElementById('scurveRegimeBadge');
    if (badge) {
      badge.textContent = profile.profileRegime;
    }

    const kpi = document.getElementById('scurveKpiCards');
    if (kpi) {
      const diffMs = (profile.totalDurationMs - profile.trapezoidDurationMs).toFixed(1);
      kpi.innerHTML = `
        <div class="axis-mini"><div class="axis-mini-top"><span>S-Curve 총 도달시간</span></div><div class="axis-mini-pos" style="color:#38bdf8;">${profile.totalDurationMs.toFixed(1)} ms</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>사다리꼴 대비 시간차</span></div><div class="axis-mini-pos" style="color:#cbd5e1;">+${diffMs} ms (Trap ${profile.trapezoidDurationMs.toFixed(1)}ms)</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>구간 시간 (Tj / Ta / Tv)</span></div><div class="axis-mini-pos" style="color:#a78bfa;">${(profile.tjSec * 1000).toFixed(0)} / ${(profile.taSec * 1000).toFixed(0)} / ${(profile.tvSec * 1000).toFixed(0)} ms</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>85Hz 기구 잔류진동 억제율</span></div><div class="axis-mini-pos" style="color:#4ade80;">-${profile.vibrationReductionPct.toFixed(1)} %</div></div>
      `;
    }

    drawSCurveCanvas(profile);
  }

  function drawSCurveCanvas(profile) {
    const canvas = document.getElementById('scurveChartCanvas');
    if (!canvas || !profile?.samples?.length) return;
    const dpr = window.devicePixelRatio || 1;
    const rect = canvas.getBoundingClientRect();
    const w = Math.max(420, rect.width || 620);
    const h = Math.max(320, rect.height || 390);
    if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
      canvas.width = Math.round(w * dpr);
      canvas.height = Math.round(h * dpr);
    }

    const ctx = canvas.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const pts = profile.samples;
    const padL = 62;
    const padR = 16;
    const padT = 18;
    const padB = 22;
    const gapY = 12;
    const pw = w - padL - padR;
    const trackH = (h - padT - padB - gapY * 3) / 4;
    const totalMs = Math.max(1e-3, profile.totalDurationMs);

    const xOf = tMs => padL + (Math.min(totalMs, Math.max(0, tMs)) / totalMs) * pw;

    // Draw 7-segment vertical boundary guide lines
    const tjMs = profile.tjSec * 1000;
    const taMs = profile.taSec * 1000;
    const tvMs = profile.tvSec * 1000;
    const segBoundsMs = [
      tjMs,
      tjMs + taMs,
      2 * tjMs + taMs,
      2 * tjMs + taMs + tvMs,
      3 * tjMs + taMs + tvMs,
      3 * tjMs + 2 * taMs + tvMs,
      4 * tjMs + 2 * taMs + tvMs
    ];

    ctx.save();
    ctx.setLineDash([3, 3]);
    ctx.strokeStyle = 'rgba(100, 116, 139, 0.28)';
    segBoundsMs.forEach((bMs, idx) => {
      const bx = xOf(bMs);
      ctx.beginPath();
      ctx.moveTo(bx, padT);
      ctx.lineTo(bx, h - padB);
      ctx.stroke();
      if (idx < 7) {
        const prevMs = idx === 0 ? 0 : segBoundsMs[idx - 1];
        if (bMs - prevMs > totalMs * 0.045) {
          ctx.fillStyle = '#64748b';
          ctx.font = '10px Consolas, monospace';
          ctx.fillText(`S${idx + 1}`, (xOf(prevMs) + bx) / 2 - 6, 12);
        }
      }
    });
    ctx.restore();

    const tracks = [
      {
        label: 'Position (mm)',
        color: '#38bdf8',
        trapColor: 'rgba(251, 146, 60, 0.75)',
        bipolar: false,
        maxAbs: Math.max(1, ...pts.map(p => Math.max(Math.abs(p.position), Math.abs(p.trapezoidPosition)))),
        getVal: p => p.position,
        getTrap: p => p.trapezoidPosition
      },
      {
        label: 'Velocity (mm/s)',
        color: '#4ade80',
        trapColor: 'rgba(251, 146, 60, 0.75)',
        bipolar: false,
        maxAbs: Math.max(1, ...pts.map(p => Math.max(Math.abs(p.velocity), Math.abs(p.trapezoidVelocity)))),
        getVal: p => p.velocity,
        getTrap: p => p.trapezoidVelocity
      },
      {
        label: 'Accel (mm/s²)',
        color: '#a78bfa',
        trapColor: null,
        bipolar: true,
        maxAbs: Math.max(1, ...pts.map(p => Math.abs(p.acceleration))),
        getVal: p => p.acceleration
      },
      {
        label: 'Jerk (mm/s³)',
        color: '#f472b6',
        trapColor: null,
        bipolar: true,
        maxAbs: Math.max(1, ...pts.map(p => Math.abs(p.jerk))),
        getVal: p => p.jerk
      }
    ];

    tracks.forEach((tr, idx) => {
      const top = padT + idx * (trackH + gapY);
      const bottom = top + trackH;
      const mid = top + trackH / 2;

      ctx.strokeStyle = '#1e293b';
      ctx.lineWidth = 1;
      ctx.strokeRect(padL, top, pw, trackH);

      if (tr.bipolar) {
        ctx.strokeStyle = 'rgba(148, 163, 184, 0.25)';
        ctx.beginPath();
        ctx.moveTo(padL, mid);
        ctx.lineTo(padL + pw, mid);
        ctx.stroke();
      }

      const yOf = val => tr.bipolar
        ? mid - (val / tr.maxAbs) * (trackH * 0.44)
        : bottom - (Math.abs(val) / tr.maxAbs) * (trackH * 0.88) - trackH * 0.05;

      // Reference Trapezoid dashed overlay
      if (tr.trapColor && tr.getTrap) {
        ctx.save();
        ctx.setLineDash([4, 3]);
        ctx.strokeStyle = tr.trapColor;
        ctx.lineWidth = 1.4;
        ctx.beginPath();
        pts.forEach((p, i) => {
          const x = xOf(p.timeMs);
          const y = yOf(tr.getTrap(p));
          if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
        });
        ctx.stroke();
        ctx.restore();
      }

      // Main C² S-Curve waveform
      ctx.strokeStyle = tr.color;
      ctx.lineWidth = 2.0;
      ctx.beginPath();
      pts.forEach((p, i) => {
        const x = xOf(p.timeMs);
        const y = yOf(tr.getVal(p));
        if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
      });
      ctx.stroke();

      ctx.font = '10px Consolas, monospace';
      ctx.fillStyle = tr.color;
      ctx.fillText(tr.label, padL + 6, top + 12);
      if (idx === 0) {
        ctx.fillStyle = '#fb923c';
        ctx.fillText('--- 사다리꼴(Trapezoid) 비교선', w - 185, top + 12);
      }
      ctx.fillStyle = '#94a3b8';
      ctx.fillText(`${Math.round(tr.maxAbs)}`, 4, top + 11);
      ctx.fillText(tr.bipolar ? `-${Math.round(tr.maxAbs)}` : '0', 4, bottom - 2);
    });

    ctx.fillStyle = '#94a3b8';
    ctx.font = '10px Consolas, monospace';
    ctx.fillText('0 ms', padL, h - 5);
    ctx.fillText(`${(totalMs / 2).toFixed(0)} ms`, padL + pw / 2 - 18, h - 5);
    ctx.fillText(`${totalMs.toFixed(1)} ms`, padL + pw - 48, h - 5);
  }

  function renderRtKernelDashboard(rt) {
    latestRtKernelState = rt;

    const statusBadge = document.getElementById('rtKernelStatusBadge');
    if (statusBadge) {
      const bad = rt.injectJitterSpike || rt.lastJitterUs > rt.guardbandLimitUs;
      statusBadge.className = `mono ${bad ? 'badge-err' : 'badge-ok'}`;
      statusBadge.textContent = bad ? 'JITTER SPIKE (#7001)' : (rt.isPreemptRtKernel ? 'PREEMPT_RT LOCKED' : 'RT WATCHDOG OK');
    }

    const btnSpike = document.getElementById('btnRtInjectSpike');
    if (btnSpike) {
      btnSpike.textContent = rt.injectJitterSpike
        ? '🛑 지터 스파이크 주입 중 (클릭 시 해제)'
        : '⚡ 지터 스파이크 결함 주입 (#7001)';
    }

    const cards = document.getElementById('rtKernelSummaryCards');
    if (cards) {
      const lanColor = rt.isLanExposed ? '#4ade80' : '#38bdf8';
      cards.innerHTML = `
        <div class="axis-mini"><div class="axis-mini-top"><span>호스트 OS · 아키텍처</span></div><div class="axis-mini-pos" style="font-size:12px;">${escapeHtml(rt.osPlatform)} (${escapeHtml(rt.architecture)})</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>RT 커널 · CPU 코어 격리</span></div><div class="axis-mini-pos" style="font-size:11.5px;color:${rt.isPreemptRtKernel ? '#4ade80' : '#fbbf24'};">${rt.isPreemptRtKernel ? 'PREEMPT_RT ON' : 'Standard Kernel'} · ${escapeHtml(rt.isolatedCpus)}</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>서버 네트워크 바인딩 (FB_HOST)</span></div><div class="axis-mini-pos" style="font-size:12px;color:${lanColor};">${escapeHtml(rt.bindUrl)} (${rt.isLanExposed ? 'LAN 개방' : 'Localhost'})</div></div>
        <div class="axis-mini"><div class="axis-mini-top"><span>네이티브 HAL · Watchdog</span></div><div class="axis-mini-pos" style="font-size:11.5px;color:#a78bfa;">${escapeHtml(rt.nativeHalBinaryName)} · HB #${rt.watchdogHeartbeatCount}</div></div>
      `;
    }

    const strip = document.getElementById('rtJitterStatsStrip');
    if (strip) {
      const over = rt.lastJitterUs > rt.guardbandLimitUs;
      strip.innerHTML = `
        <span>최근 지터: <strong style="color:${over ? '#f87171' : '#4ade80'};">${rt.lastJitterUs.toFixed(1)} µs</strong></span>
        <span>평균(Avg): <strong>${rt.avgJitterUs.toFixed(1)} µs</strong></span>
        <span>P99(상위1%): <strong style="color:#38bdf8;">${rt.p99JitterUs.toFixed(1)} µs</strong></span>
        <span>최대(Max): <strong style="color:${rt.maxJitterUs > rt.guardbandLimitUs ? '#f87171' : '#fbbf24'};">${rt.maxJitterUs.toFixed(1)} µs</strong></span>
      `;
    }

    drawRtJitterHistogram(rt);
  }

  function drawRtJitterHistogram(rt) {
    const canvas = document.getElementById('rtJitterHistogramCanvas');
    if (!canvas || !rt?.histogram?.length) return;
    const dpr = window.devicePixelRatio || 1;
    const rect = canvas.getBoundingClientRect();
    const w = Math.max(360, rect.width || 520);
    const h = Math.max(150, rect.height || 185);
    if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
      canvas.width = Math.round(w * dpr);
      canvas.height = Math.round(h * dpr);
    }

    const ctx = canvas.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const padL = 36;
    const padR = 16;
    const padT = 22;
    const padB = 28;
    const pw = w - padL - padR;
    const ph = h - padT - padB;

    const buckets = rt.histogram;
    const maxPct = Math.max(25, ...buckets.map(b => b.ratioPct));
    const slotW = pw / buckets.length;

    ctx.strokeStyle = '#1e293b';
    ctx.beginPath();
    ctx.moveTo(padL, padT + ph);
    ctx.lineTo(w - padR, padT + ph);
    ctx.stroke();

    const colors = ['#4ade80', '#22d3ee', '#38bdf8', '#a78bfa', '#fbbf24', '#f87171'];
    ctx.font = '10.5px Consolas, monospace';

    buckets.forEach((b, i) => {
      const bw = Math.max(20, slotW * 0.62);
      const bx = padL + i * slotW + (slotW - bw) / 2;
      const bh = (b.ratioPct / maxPct) * (ph - 8);
      const by = padT + ph - bh;

      ctx.fillStyle = colors[i % colors.length];
      ctx.fillRect(bx, by, bw, Math.max(2, bh));

      ctx.fillStyle = '#e2e8f0';
      ctx.fillText(`${b.ratioPct.toFixed(0)}%`, bx + 4, Math.max(12, by - 5));

      ctx.fillStyle = '#94a3b8';
      ctx.fillText(b.rangeLabel, bx - 4, padT + ph + 16);
    });
  }

  function showToast(msg, ok) {
    const el = document.getElementById('manualFeedbackToast');
    el.textContent = msg;
    el.className = `toast ${ok === 'warn' ? 'warn' : ok ? 'ok' : 'err'}`;
    el.classList.remove('hidden');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.add('hidden'), ok === true ? 6000 : 15000);
  }

  const postJson = (url, body) => FBOps.post(url, body, { 'X-FB-Role': studioRole, ...(studioToken ? { 'X-FB-Token': studioToken } : {}) });

  // 서버는 측정하지 않은 값을 -999999로 보낸다
  const measured = v => Number.isFinite(v) && v > -999998;

  function escapeHtml(str) {
    return String(str ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  window.addEventListener('DOMContentLoaded', init);
})();
