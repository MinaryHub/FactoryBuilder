(() => {
  let project = null;
  let telemetry = null;
  let selectedUnitIndex = 0;
  let selectedStateId = null;
  let connectEdgeMode = false;
  let edgeSourceStateId = null;
  let dragCtx = null;
  let isDirty = false;
  let codegenReport = null;
  let selectedCodeFileIndex = 0;
  let twinMode = '3d';
  let twin3dEngine = null;

  const NODE_W = 215;
  const NODE_H = 74;

  async function init() {
    const canvas3d = document.getElementById('twin3dCanvas');
    if (canvas3d && window.FactoryTwin3D) {
      twin3dEngine = new window.FactoryTwin3D(canvas3d);
    }
    bindGlobalControls();
    await loadTemplates();
    await loadProject();
    await refreshCodegen();
    connectWebSocket();
  }

  function markDirty(flag = true) {
    isDirty = flag;
    document.getElementById('dirtyIndicator').classList.toggle('hidden', !isDirty);
  }

  function currentUnit() {
    if (!project || !project.units.length) return null;
    if (selectedUnitIndex >= project.units.length) selectedUnitIndex = 0;
    return project.units[selectedUnitIndex];
  }

  function bindGlobalControls() {
    document.querySelectorAll('.tab-btn').forEach(btn => {
      btn.addEventListener('click', () => {
        document.querySelectorAll('.tab-btn').forEach(b => b.classList.remove('active'));
        document.querySelectorAll('.tab-panel').forEach(p => p.classList.remove('active'));
        btn.classList.add('active');
        document.getElementById(btn.dataset.tab).classList.add('active');
      });
    });

    document.querySelectorAll('[data-packml]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await postJson('/api/command/packml', { command: btn.dataset.packml });
        if (!res.accepted) showToast(res.message || 'Command rejected', false);
      });
    });

    document.getElementById('templateSelect').addEventListener('change', async e => {
      await switchTemplate(e.target.value);
    });

    document.getElementById('recipeSelect').addEventListener('change', async e => {
      await postJson('/api/command/recipe', { recipeId: e.target.value });
      renderRecipeEditor();
    });

    document.getElementById('btnTwin3d').addEventListener('click', () => setTwinViewMode('3d'));
    document.getElementById('btnTwin2d').addEventListener('click', () => setTwinViewMode('2d'));
    document.getElementById('btnTwinResetCam').addEventListener('click', () => {
      twin3dEngine?.resetCamera();
      renderDigitalTwin();
    });

    document.getElementById('runFatSuiteBtn').addEventListener('click', runFatQualificationSuite);

    document.getElementById('globalSaveBtn').addEventListener('click', saveAndHotReloadProject);
    window.addEventListener('keydown', e => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
        e.preventDefault();
        saveAndHotReloadProject();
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
    document.getElementById('addIoPointBtn').addEventListener('click', promptAddIoPoint);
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

    // SVG Drag Move Listeners
    const svg = document.getElementById('fsmSvg');
    svg.addEventListener('pointermove', onSvgPointerMove);
    window.addEventListener('pointerup', onSvgPointerUp);
  }

  async function loadTemplates() {
    try {
      const resp = await fetch('/api/templates');
      const data = await resp.json();
      const sel = document.getElementById('templateSelect');
      if (!sel || !data.templates) return;
      sel.innerHTML = data.templates
        .map(t => `<option value="${escapeHtml(t.templateId)}" ${t.templateId === data.activeTemplateId ? 'selected' : ''}>[${escapeHtml(t.domain)}] ${escapeHtml(t.name)}</option>`)
        .join('');
    } catch {
      // Ignore if template endpoint unavailable
    }
  }

  async function switchTemplate(templateId) {
    if (!templateId) return;
    if (isDirty && !confirm('저장하지 않은 변경사항이 있습니다. 템플릿을 전환하시겠습니까?')) {
      await loadTemplates();
      return;
    }
    const res = await postJson('/api/templates/load', { templateId });
    if (res.accepted) {
      selectedUnitIndex = 0;
      await loadProject();
      await refreshCodegen();
      const tbody = document.querySelector('#fatResultsTable tbody');
      if (tbody) tbody.innerHTML = '';
      const fatBox = document.getElementById('fatSummaryBox');
      if (fatBox) {
        fatBox.className = 'validation-box';
        fatBox.innerHTML = `설비 템플릿이 <strong>${escapeHtml(project.equipment.name)}</strong>로 전환되었습니다. [▶ 전체 FAT 시나리오 일괄 검증 실행]을 클릭하여 품질 인증을 수행하십시오.`;
      }
      showToast(res.message, true);
    } else {
      alert(res.message || '템플릿 전환 실패');
    }
  }

  function setTwinViewMode(mode) {
    twinMode = mode === '2d' ? '2d' : '3d';
    const c3d = document.getElementById('twin3dCanvas');
    const s2d = document.getElementById('twinSvg');
    const b3d = document.getElementById('btnTwin3d');
    const b2d = document.getElementById('btnTwin2d');
    c3d?.classList.toggle('hidden', twinMode !== '3d');
    s2d?.classList.toggle('hidden', twinMode !== '2d');
    b3d?.classList.toggle('btn-reset', twinMode === '3d');
    b2d?.classList.toggle('btn-reset', twinMode === '2d');
    renderDigitalTwin();
  }

  async function runFatQualificationSuite() {
    const btn = document.getElementById('runFatSuiteBtn');
    const summary = document.getElementById('fatSummaryBox');
    const tbody = document.querySelector('#fatResultsTable tbody');
    if (!btn || !summary || !tbody) return;

    btn.disabled = true;
    btn.textContent = '⏳ FAT 시나리오 검증 실행 중...';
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
          <td><span class="verdict-pill ${r.passed ? 'verdict-pass' : 'verdict-fail'}">${r.passed ? 'PASS' : 'FAIL'}</span></td>
          <td class="mono">${r.durationMs.toFixed(2)} ms</td>
          <td class="mono" style="color:#cbd5e1">${escapeHtml(r.detail)}</td>
        </tr>
      `).join('');
    } finally {
      btn.disabled = false;
      btn.textContent = '▶ 전체 FAT 시나리오 일괄 검증 실행';
    }
  }

  async function saveAndHotReloadProject() {
    if (!project) return;
    const resp = await fetch('/api/project', {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(project)
    });
    const data = await resp.json();
    if (resp.ok && data.accepted) {
      markDirty(false);
      showToast(data.message, true);
      await refreshCodegen();
    } else {
      alert(data.message || '정적 검증 오류로 저장이 거부되었습니다.');
    }
  }

  async function loadProject() {
    const resp = await fetch('/api/project');
    project = await resp.json();
    project.handshakeSignals = project.handshakeSignals || [];

    document.getElementById('equipTitle').textContent =
      `${project.equipment.id} — ${project.equipment.name} [${project.equipment.domain}]`;

    const rcpSel = document.getElementById('recipeSelect');
    rcpSel.innerHTML = project.recipes
      .map(r => `<option value="${r.id}">${r.id} (${r.name})</option>`)
      .join('');

    const u = currentUnit();
    selectedStateId = u?.states?.[0]?.id || null;

    renderUnitStrip();
    renderFsmGraph();
    renderNodeInspector();
    renderHalConfiguration();
    renderRecipeEditor();
    renderInterlockTable();
    renderFieldDriversConfig();
    markDirty(false);
  }

  // --- Multi-Unit Selector & Authoring ---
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
        </div>
      `;
    }).join('');

    strip.querySelectorAll('[data-unit-idx]').forEach(el => {
      el.addEventListener('click', () => {
        selectedUnitIndex = parseInt(el.dataset.unitIdx, 10);
        const u = currentUnit();
        selectedStateId = u?.states?.[0]?.id || null;
        edgeSourceStateId = null;
        renderUnitStrip();
        renderFsmGraph();
        renderNodeInspector();
      });
    });
  }

  function addNewUnit() {
    const unitId = prompt('새 공정 유닛 ID (영문/숫자/언더스코어):', `AuxUnit_0${project.units.length + 1}`);
    if (!unitId) return;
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
          position: { x: 100, y: 120 },
          action: { command: 'None', target: '', argument: '', scriptPreview: '' },
          timeoutMs: 0,
          timeoutAlarmCode: 0,
          transitions: []
        }
      ]
    });
    selectedUnitIndex = project.units.length - 1;
    selectedStateId = initId;
    markDirty();
    renderUnitStrip();
    renderFsmGraph();
    renderNodeInspector();
  }

  // --- Interactive Drag & Wire FSM Canvas ---
  function updateConnectEdgeButton() {
    const btn = document.getElementById('connectEdgeBtn');
    btn.textContent = connectEdgeMode
      ? (edgeSourceStateId ? `도착 노드 클릭 (${edgeSourceStateId} -> ?)` : '출발 노드 클릭...')
      : '전이선 연결 모드: OFF';
    btn.classList.toggle('btn-active-mode', connectEdgeMode);
  }

  function addNewStateNode() {
    const unit = currentUnit();
    if (!unit) return;
    const nextNum = unit.states.length * 10;
    const newId = `S${nextNum}_NewStep`;
    unit.states.push({
      id: newId,
      name: '신규 동작 스텝',
      nodeType: 'Action',
      position: { x: 120 + (unit.states.length % 4) * 230, y: 90 + Math.floor(unit.states.length / 4) * 140 },
      action: { command: 'None', target: '', argument: '', scriptPreview: '' },
      timeoutMs: 2000,
      timeoutAlarmCode: 1010,
      transitions: []
    });
    selectedStateId = newId;
    markDirty();
    renderFsmGraph();
    renderNodeInspector();
  }

  function deleteSelectedStateNode() {
    const unit = currentUnit();
    if (!unit || !selectedStateId) return;
    if (selectedStateId === unit.initialStateId) {
      alert('초기 상태(Initial State) 노드는 삭제할 수 없습니다.');
      return;
    }
    unit.states = unit.states.filter(s => s.id !== selectedStateId);
    unit.states.forEach(s => {
      s.transitions = s.transitions.filter(t => t.toStateId !== selectedStateId);
    });
    selectedStateId = unit.states[0]?.id || null;
    markDirty();
    renderFsmGraph();
    renderNodeInspector();
  }

  function renderFsmGraph() {
    const svg = document.getElementById('fsmSvg');
    const unit = currentUnit();
    if (!unit) {
      svg.innerHTML = '';
      return;
    }

    const liveUnit = telemetry?.units?.find(tu => tu.unitId === unit.id);
    const bpSet = new Set(liveUnit?.breakpoints || []);
    const stateMap = new Map(unit.states.map(s => [s.id, s]));

    const defs = `
      <defs>
        <marker id="arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
          <path d="M 0 1 L 10 5 L 0 9 z" fill="#5b73a3" />
        </marker>
      </defs>`;

    let edgesHtml = '';
    for (const st of unit.states) {
      const sx = st.position.x + NODE_W / 2;
      const sy = st.position.y + NODE_H / 2;
      for (const tr of st.transitions) {
        const dst = stateMap.get(tr.toStateId);
        if (!dst) continue;
        const dx = dst.position.x + NODE_W / 2;
        const dy = dst.position.y + NODE_H / 2;
        const mx = (sx + dx) / 2;
        const my = (sy + dy) / 2 - 14;
        edgesHtml += `
          <path class="fsm-edge" d="M ${sx} ${sy} Q ${mx} ${my} ${dx} ${dy}" marker-end="url(#arrow)" />
          <text class="fsm-edge-label" x="${mx}" y="${my - 4}" text-anchor="middle">${escapeHtml((tr.label || tr.condition).slice(0, 32))}</text>
        `;
      }
    }

    let nodesHtml = '';
    for (const st of unit.states) {
      const actionDesc = st.action.command === 'InvokeCustomHook'
        ? `C# Hook: ${st.action.target}()`
        : `${st.action.command}(${st.action.target || ''}${st.action.argument ? ', ' + st.action.argument : ''})`;

      const classes = ['fsm-node'];
      if (st.id === selectedStateId) classes.push('selected');
      if (st.id === edgeSourceStateId) classes.push('edge-source');
      if (liveUnit?.activeStateId === st.id) {
        classes.push(liveUnit.isStepPaused ? 'paused-step' : 'active-step');
      }
      const hasBp = bpSet.has(st.id);

      nodesHtml += `
        <g class="${classes.join(' ')}" data-state-id="${st.id}" transform="translate(${st.position.x}, ${st.position.y})">
          <rect width="${NODE_W}" height="${NODE_H}" />
          ${hasBp ? `<circle class="bp-dot" cx="${NODE_W - 12}" cy="14" r="5.5" />` : ''}
          <text class="fsm-node-id" x="10" y="18">[${st.nodeType}] ${escapeHtml(st.id)}</text>
          <text class="fsm-node-title" x="10" y="38">${escapeHtml(st.name)}</text>
          <text class="fsm-node-sub" x="10" y="57">${escapeHtml(actionDesc.slice(0, 32))}</text>
        </g>`;
    }

    svg.innerHTML = defs + edgesHtml + nodesHtml;

    svg.querySelectorAll('.fsm-node').forEach(g => {
      g.addEventListener('pointerdown', ev => onNodePointerDown(ev, g.dataset.stateId));
    });
  }

  function svgPointFromEvent(ev) {
    const svg = document.getElementById('fsmSvg');
    const pt = svg.createSVGPoint();
    pt.x = ev.clientX;
    pt.y = ev.clientY;
    return pt.matrixTransform(svg.getScreenCTM().inverse());
  }

  function onNodePointerDown(ev, stateId) {
    ev.stopPropagation();
    const unit = currentUnit();
    if (!unit) return;

    if (connectEdgeMode) {
      if (!edgeSourceStateId) {
        edgeSourceStateId = stateId;
        updateConnectEdgeButton();
        renderFsmGraph();
      } else {
        if (edgeSourceStateId !== stateId) {
          const src = unit.states.find(s => s.id === edgeSourceStateId);
          if (src && !src.transitions.some(t => t.toStateId === stateId)) {
            src.transitions.push({ toStateId: stateId, condition: 'true', label: '조건 입력' });
            markDirty();
          }
        }
        selectedStateId = edgeSourceStateId;
        connectEdgeMode = false;
        edgeSourceStateId = null;
        updateConnectEdgeButton();
        renderFsmGraph();
        renderNodeInspector();
      }
      return;
    }

    selectedStateId = stateId;
    const st = unit.states.find(s => s.id === stateId);
    if (st) {
      const p = svgPointFromEvent(ev);
      dragCtx = {
        state: st,
        offsetX: p.x - st.position.x,
        offsetY: p.y - st.position.y,
        moved: false
      };
    }
    renderFsmGraph();
    renderNodeInspector();
  }

  function onSvgPointerMove(ev) {
    if (!dragCtx) return;
    const p = svgPointFromEvent(ev);
    const nx = Math.max(10, Math.min(895, Math.round((p.x - dragCtx.offsetX) / 10) * 10));
    const ny = Math.max(10, Math.min(595, Math.round((p.y - dragCtx.offsetY) / 10) * 10));
    if (nx !== dragCtx.state.position.x || ny !== dragCtx.state.position.y) {
      dragCtx.state.position.x = nx;
      dragCtx.state.position.y = ny;
      dragCtx.moved = true;
      renderFsmGraph();
    }
  }

  function onSvgPointerUp() {
    if (dragCtx?.moved) {
      markDirty();
    }
    dragCtx = null;
  }

  // --- Full Bidirectional Node & Multi-Transition Inspector ---
  function renderNodeInspector() {
    const box = document.getElementById('nodeInspector');
    const unit = currentUnit();
    if (!unit || !selectedStateId) {
      box.innerHTML = '<div style="color:#94a3b8">상태 노드를 클릭하여 편집하십시오.</div>';
      return;
    }
    const st = unit.states.find(s => s.id === selectedStateId);
    if (!st) return;

    const commands = ['None', 'MoveAxisNamed', 'CylinderActuate', 'VacuumActuate', 'SetSignal', 'DwellRecipeParam', 'InvokeCustomHook'];
    const nodeTypes = ['Initial', 'Action', 'Wait', 'CustomScript', 'CycleComplete'];

    const trRowsHtml = st.transitions.map((tr, idx) => `
      <div class="tr-row">
        <select data-tr-to="${idx}" class="inline-input">
          ${unit.states.map(opt => `<option value="${opt.id}" ${opt.id === tr.toStateId ? 'selected' : ''}>-> ${escapeHtml(opt.id)}</option>`).join('')}
        </select>
        <input type="text" data-tr-cond="${idx}" class="inline-input mono" placeholder="전이 조건식 (Guard)" value="${escapeHtml(tr.condition)}" />
        <input type="text" data-tr-lbl="${idx}" class="inline-input" placeholder="라벨" value="${escapeHtml(tr.label || '')}" />
        <button class="btn btn-sm btn-danger-outline" data-tr-del="${idx}">삭제</button>
      </div>
    `).join('');

    box.innerHTML = `
      <div style="display:flex;justify-content:space-between;align-items:center;">
        <strong>노드 편집: <span class="mono" style="color:#38bdf8">${escapeHtml(unit.id)}.${escapeHtml(st.id)}</span></strong>
        <button class="btn btn-sm" id="addTrRowBtn">+ 전이 조건 추가</button>
      </div>
      <div class="inspector-grid">
        <div class="inspector-field">
          <label>상태 이름</label>
          <input id="inspName" type="text" value="${escapeHtml(st.name)}" />
        </div>
        <div class="inspector-field">
          <label>노드 유형 (NodeType)</label>
          <select id="inspType">
            ${nodeTypes.map(nt => `<option value="${nt}" ${nt === st.nodeType ? 'selected' : ''}>${nt}</option>`).join('')}
          </select>
        </div>
        <div class="inspector-field">
          <label>액션 명령 (Command)</label>
          <select id="inspCmd">
            ${commands.map(c => `<option value="${c}" ${c === st.action.command ? 'selected' : ''}>${c}</option>`).join('')}
          </select>
        </div>
        <div class="inspector-field">
          <label>제한시간(ms) / 알람코드</label>
          <div style="display:flex;gap:4px;">
            <input id="inspTimeout" type="number" value="${st.timeoutMs || 0}" title="Timeout ms" />
            <input id="inspAlarm" type="number" value="${st.timeoutAlarmCode || 0}" title="Alarm Code" />
          </div>
        </div>
        <div class="inspector-field" style="grid-column: span 2;">
          <label>대상 디바이스/신호/훅 (Target: 예 Axis_X, Cyl_StageClamp, HS_PartReady)</label>
          <input id="inspTarget" type="text" class="mono" value="${escapeHtml(st.action.target || '')}" />
        </div>
        <div class="inspector-field" style="grid-column: span 2;">
          <label>액션 인자 (Argument: 예 Pos_PickTray, Fwd, Suction, true, PickDwellMs)</label>
          <input id="inspArg" type="text" class="mono" value="${escapeHtml(st.action.argument || '')}" />
        </div>
      </div>
      ${(st.nodeType === 'CustomScript' || st.action.command === 'InvokeCustomHook') ? `
        <div class="roslyn-editor-wrap">
          <div style="display:flex;justify-content:space-between;align-items:center;">
            <strong style="color:#a5f3fc">Roslyn 실시간 C# 공정 스크립트 편집기 (Execute(ScriptExecutionContext ctx))</strong>
            <button class="btn btn-sm btn-start" id="compileScriptBtn">⚡ Roslyn 컴파일 검증</button>
          </div>
          <textarea id="inspScriptCode" class="roslyn-textarea" spellcheck="false">${escapeHtml(st.action.scriptPreview || '// return ScriptResult.Ok();')}</textarea>
          <div id="roslynDiagBox" class="roslyn-diag hidden"></div>
        </div>
      ` : ''}
      <div class="transitions-list">${trRowsHtml}</div>
    `;

    document.getElementById('inspName').addEventListener('input', e => {
      st.name = e.target.value; markDirty(); renderFsmGraph();
    });
    document.getElementById('inspType').addEventListener('change', e => {
      st.nodeType = e.target.value; markDirty(); renderFsmGraph(); renderNodeInspector();
    });
    document.getElementById('inspCmd').addEventListener('change', e => {
      st.action.command = e.target.value; markDirty(); renderFsmGraph(); renderNodeInspector();
    });
    document.getElementById('inspTarget').addEventListener('input', e => {
      st.action.target = e.target.value; markDirty(); renderFsmGraph();
    });
    document.getElementById('inspArg').addEventListener('input', e => {
      st.action.argument = e.target.value; markDirty(); renderFsmGraph();
    });
    document.getElementById('inspTimeout').addEventListener('change', e => {
      st.timeoutMs = parseInt(e.target.value, 10) || 0; markDirty();
    });
    document.getElementById('inspAlarm').addEventListener('change', e => {
      st.timeoutAlarmCode = parseInt(e.target.value, 10) || 0; markDirty();
    });

    const scriptArea = document.getElementById('inspScriptCode');
    scriptArea?.addEventListener('input', () => {
      st.action.scriptPreview = scriptArea.value;
      markDirty();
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
      markDirty();
      renderFsmGraph();
      renderNodeInspector();
    });

    box.querySelectorAll('[data-tr-to]').forEach(sel => {
      sel.addEventListener('change', () => {
        st.transitions[parseInt(sel.dataset.trTo, 10)].toStateId = sel.value;
        markDirty(); renderFsmGraph();
      });
    });
    box.querySelectorAll('[data-tr-cond]').forEach(inp => {
      inp.addEventListener('input', () => {
        st.transitions[parseInt(inp.dataset.trCond, 10)].condition = inp.value;
        markDirty();
      });
    });
    box.querySelectorAll('[data-tr-lbl]').forEach(inp => {
      inp.addEventListener('input', () => {
        st.transitions[parseInt(inp.dataset.trLbl, 10)].label = inp.value;
        markDirty(); renderFsmGraph();
      });
    });
    box.querySelectorAll('[data-tr-del]').forEach(btn => {
      btn.addEventListener('click', () => {
        st.transitions.splice(parseInt(btn.dataset.trDel, 10), 1);
        markDirty(); renderFsmGraph(); renderNodeInspector();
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
    const svg = document.getElementById('twinSvg');
    if (!telemetry) return;

    if (twinMode === '3d' && twin3dEngine) {
      twin3dEngine.render(telemetry, project);
    } else if (svg) {

    const axX = telemetry.axes.find(a => a.id === 'Axis_X') || { actualPos: 0 };
    const axZ = telemetry.axes.find(a => a.id === 'Axis_Z') || { actualPos: 0 };
    const axT = telemetry.axes.find(a => a.id === 'Axis_Theta') || { actualPos: 0 };
    const clamp = telemetry.cylinders.find(c => c.id === 'Cyl_StageClamp') || { strokeRatio: 0 };
    const vac = telemetry.vacuums.find(v => v.id === 'Vac_HeadNozzle') || { isVacSensor: false, pressureKpa: 0 };
    const partReady = telemetry.handshakeSignals?.find(s => s.id === 'HS_PartReady')?.value;
    const stageBonded = telemetry.handshakeSignals?.find(s => s.id === 'HS_StageBonded')?.value;

    const headX = 70 + (Math.max(-10, Math.min(420, axX.actualPos)) / 400) * 370;
    const headZOffset = (Math.max(-2, Math.min(60, axZ.actualPos)) / 55) * 75;
    const safeZLineY = 74 + (5.0 / 55) * 75;
    const clampShift = clamp.strokeRatio * 12;

    svg.innerHTML = `
      <rect x="35" y="22" width="470" height="13" rx="4" fill="#1e293b" stroke="#475569" />
      <text x="42" y="16" fill="#94a3b8" font-size="10" font-family="Consolas">GANTRY RAIL (Axis_X: ${axX.actualPos.toFixed(1)} mm)</text>

      <line x1="35" y1="${safeZLineY}" x2="505" y2="${safeZLineY}" stroke="#f59e0b" stroke-dasharray="5,4" stroke-width="1" />
      <text x="500" y="${safeZLineY - 4}" fill="#f59e0b" font-size="9" text-anchor="end">Safe-Z Limit (5.0mm)</text>

      <!-- Loader Tray -->
      <rect x="114" y="165" width="62" height="20" rx="3" fill="#1e3a8a" stroke="#3b82f6" />
      ${partReady ? `<rect x="135" y="159" width="20" height="5" fill="#38bdf8" stroke="#fff" stroke-width="0.7" />` : ''}
      <text x="145" y="200" fill="#93c5fd" font-size="9.5" text-anchor="middle">Loader Tray</text>

      <!-- Bottom Vision -->
      <rect x="242" y="160" width="46" height="28" rx="4" fill="#3b0764" stroke="#a855f7" />
      <circle cx="265" cy="166" r="5.5" fill="#e9d5ff" />
      <text x="265" y="202" fill="#d8b4fe" font-size="9.5" text-anchor="middle">Align Vision</text>

      <!-- Bond Stage + Unloader -->
      <rect x="368" y="168" width="70" height="20" rx="3" fill="#14532d" stroke="#22c55e" />
      ${stageBonded ? `<rect x="393" y="162" width="20" height="5" fill="#4ade80" stroke="#fff" stroke-width="0.7" />` : ''}
      <rect x="${354 + clampShift}" y="158" width="10" height="15" rx="2" fill="#f97316" />
      <rect x="${442 - clampShift}" y="158" width="10" height="15" rx="2" fill="#f97316" />
      <text x="403" y="202" fill="#86efac" font-size="9.5" text-anchor="middle">Bond / Unloader</text>

      <!-- Moving Bond Head -->
      <g transform="translate(${headX}, 18)">
        <rect x="-21" y="0" width="42" height="24" rx="5" fill="#0284c7" stroke="#bae6fd" />
        <rect x="-5" y="24" width="10" height="${28 + headZOffset}" fill="#64748b" />
        <rect x="-11" y="${48 + headZOffset}" width="22" height="7" rx="2" fill="${vac.isVacSensor ? '#22c55e' : '#cbd5e1'}" />
        ${vac.isVacSensor ? `<rect x="-9" y="${55 + headZOffset}" width="18" height="5" fill="#38bdf8" stroke="#fff" stroke-width="0.7" />` : ''}
        <text x="0" y="-4" fill="#e0f2fe" font-size="9" text-anchor="middle" font-family="Consolas">θ:${axT.actualPos.toFixed(2)}° | ${vac.pressureKpa}kPa</text>
      </g>
    `;
    }

    document.getElementById('liveAxisReadout').innerHTML = telemetry.axes.map(ax => `
      <div class="axis-mini">
        <div class="axis-mini-top">
          <span>${ax.id}</span>
          <span style="color:${ax.isBusy ? '#fbbf24' : '#4ade80'}">${ax.isBusy ? 'MOVING' : 'IN-POS'}</span>
        </div>
        <div class="axis-mini-pos">${ax.actualPos.toFixed(2)} ${ax.unit}</div>
      </div>
    `).join('');
  }

  // --- Tab 2: Full Hardware, Teaching, Recipe & Interlock CRUD ---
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
        ${ax.positions.map((p, pIdx) => `
          <div class="pos-edit-row">
            <input class="inline-input mono" data-pos-field="id" data-ax="${axIdx}" data-p="${pIdx}" value="${escapeHtml(p.id)}" />
            <input class="inline-input mono" type="number" step="0.05" data-pos-field="target" data-ax="${axIdx}" data-p="${pIdx}" value="${p.target}" title="목표 위치" />
            <input class="inline-input mono" type="number" step="10" data-pos-field="velocity" data-ax="${axIdx}" data-p="${pIdx}" value="${p.velocity}" title="속도" />
            <input class="inline-input" data-pos-field="description" data-ax="${axIdx}" data-p="${pIdx}" value="${escapeHtml(p.description)}" />
            <div style="display:flex;gap:4px;">
              <button class="btn btn-sm btn-reset" data-jog-ax="${ax.id}" data-jog-pos="${p.id}">이동</button>
              <button class="btn btn-sm" data-teach-ax="${axIdx}" data-teach-p="${pIdx}" title="현재 엔코더 위치를 이 티칭점에 기록">Teach</button>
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
        pos[f] = (f === 'target' || f === 'velocity') ? parseFloat(inp.value) || 0 : inp.value;
        markDirty();
      });
    });

    axContainer.querySelectorAll('[data-add-pos]').forEach(btn => {
      btn.addEventListener('click', () => {
        const ax = project.axes[parseInt(btn.dataset.addPos, 10)];
        ax.positions.push({
          id: `Pos_Custom${ax.positions.length + 1}`,
          target: 10.0,
          velocity: 200.0,
          description: '신규 티칭 위치'
        });
        markDirty();
        renderHalConfiguration();
      });
    });

    axContainer.querySelectorAll('[data-teach-ax]').forEach(btn => {
      btn.addEventListener('click', () => {
        const ax = project.axes[parseInt(btn.dataset.teachAx, 10)];
        const pos = ax.positions[parseInt(btn.dataset.teachP, 10)];
        const liveAx = telemetry?.axes?.find(a => a.id === ax.id);
        if (liveAx) {
          pos.target = liveAx.actualPos;
          markDirty();
          renderHalConfiguration();
          showToast(`${ax.id}.${pos.id} 티칭값이 현재 위치(${liveAx.actualPos}${ax.unit})로 갱신되었습니다. [저장 & 핫리로드]를 눌러 적용하세요.`, true);
        }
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
           <button class="btn btn-sm" data-dev-kind="Vacuum" data-dev-id="${d.id}" data-dev-arg="Release">파기</button>`;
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
        <button class="btn btn-sm" id="addRcpParamBtn">+ 파라미터 추가</button>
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
        rcp.parameters[inp.dataset.rcpKey] = parseFloat(inp.value) || 0;
        markDirty();
      });
    });

    document.getElementById('addRcpParamBtn').addEventListener('click', () => {
      const k = prompt('새 레시피 파라미터 키 (영문):', 'CustomDwellMs');
      if (!k) return;
      rcp.parameters[k.trim()] = 100;
      markDirty();
      renderRecipeEditor();
    });
  }

  function promptAddIoPoint() {
    if (!project) return;
    const direction = (prompt('I/O 방향 입력 (DI 또는 DO):', 'DI') || 'DI').toUpperCase();
    if (direction !== 'DI' && direction !== 'DO') return;
    const usedCh = project.ioPoints.filter(i => i.direction === direction).map(i => i.channel);
    const nextCh = usedCh.length ? Math.max(...usedCh) + 1 : 0;
    const id = prompt('I/O 심볼 ID:', `${direction}_CustomSensor_${nextCh}`);
    if (!id) return;
    const desc = prompt('I/O 설명:', '사용자 추가 접점') || '';

    project.ioPoints.push({
      id: id.trim(),
      direction,
      channel: nextCh,
      description: desc,
      defaultSimValue: 0
    });
    markDirty();
    showToast(`${id} (${direction}${nextCh}) 접점이 추가되었습니다. [저장 & 핫리로드] 시 반영됩니다.`, true);
  }

  function renderInterlockTable() {
    const tbody = document.querySelector('#interlockTable tbody');
    if (!project) return;
    const ops = ['MoveAny', 'ActuateFwd', 'SystemExecute'];

    tbody.innerHTML = project.interlocks.map((r, idx) => `
      <tr>
        <td><input class="inline-input mono" data-ilk="id" data-idx="${idx}" value="${escapeHtml(r.id)}" /></td>
        <td><input class="inline-input" data-ilk="name" data-idx="${idx}" value="${escapeHtml(r.name)}" /></td>
        <td><input class="inline-input mono" data-ilk="targetDeviceOrAxis" data-idx="${idx}" value="${escapeHtml(r.targetDeviceOrAxis)}" /></td>
        <td>
          <select class="inline-input" data-ilk="blockedOperation" data-idx="${idx}">
            ${ops.map(o => `<option value="${o}" ${o === r.blockedOperation ? 'selected' : ''}>${o}</option>`).join('')}
          </select>
        </td>
        <td><input class="inline-input mono" style="color:#38bdf8" data-ilk="guardExpression" data-idx="${idx}" value="${escapeHtml(r.guardExpression)}" /></td>
        <td><input class="inline-input mono" type="number" style="width:72px" data-ilk="alarmCode" data-idx="${idx}" value="${r.alarmCode}" /></td>
        <td><input type="checkbox" data-ilk-bool="emergencyAbort" data-idx="${idx}" ${r.emergencyAbort ? 'checked' : ''} /></td>
        <td><button class="btn btn-sm btn-danger-outline" data-ilk-del="${idx}">삭제</button></td>
      </tr>
    `).join('');

    tbody.querySelectorAll('[data-ilk]').forEach(el => {
      el.addEventListener('change', () => {
        const rule = project.interlocks[parseInt(el.dataset.idx, 10)];
        const f = el.dataset.ilk;
        rule[f] = f === 'alarmCode' ? parseInt(el.value, 10) || 1000 : el.value;
        markDirty();
      });
    });

    tbody.querySelectorAll('[data-ilk-bool]').forEach(chk => {
      chk.addEventListener('change', () => {
        project.interlocks[parseInt(chk.dataset.idx, 10)].emergencyAbort = chk.checked;
        markDirty();
      });
    });

    tbody.querySelectorAll('[data-ilk-del]').forEach(btn => {
      btn.addEventListener('click', () => {
        project.interlocks.splice(parseInt(btn.dataset.ilkDel, 10), 1);
        markDirty();
        renderInterlockTable();
      });
    });
  }

  function addNewInterlockRow() {
    project.interlocks.push({
      id: `INTLK_CUSTOM_${project.interlocks.length + 1}`,
      name: '신규 사용자 정의 안전 인터락',
      targetDeviceOrAxis: 'Axis_X',
      blockedOperation: 'MoveAny',
      guardExpression: 'Axis_Z.ActualPos <= 5.0',
      alarmCode: 1010,
      emergencyAbort: false
    });
    markDirty();
    renderInterlockTable();
  }

  // --- Tab 4: Field Drivers & SECS/GEM ---
  function renderFieldDriversConfig() {
    const container = document.getElementById('driverCardsContainer');
    if (!project || !container) return;
    project.fieldDrivers = project.fieldDrivers || [];
    const protocols = ['ModbusTcp', 'MelsecMc3E', 'MotionBoardSdk', 'SecsGemHsms'];

    container.innerHTML = project.fieldDrivers.map((d, idx) => `
      <div class="drv-card">
        <div class="drv-head">
          <span>${escapeHtml(d.id)} — ${escapeHtml(d.name)}</span>
          <span class="badge-ok mono" id="drvStatus_${d.id}">READY</span>
        </div>
        <div class="drv-meta">
          <select class="inline-input" data-drv="protocol" data-idx="${idx}">
            ${protocols.map(p => `<option value="${p}" ${p === d.protocol ? 'selected' : ''}>${p}</option>`).join('')}
          </select>
          <input class="inline-input mono" data-drv="endpoint" data-idx="${idx}" value="${escapeHtml(d.endpoint)}" placeholder="IP:Port or SDK URI" />
          <label style="font-size:11px;display:flex;align-items:center;gap:4px;">
            <input type="checkbox" data-drv-bool="useLoopbackSimulation" data-idx="${idx}" ${d.useLoopbackSimulation ? 'checked' : ''} /> Loopback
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
        project.fieldDrivers[parseInt(el.dataset.idx, 10)][el.dataset.drv] = el.value;
        markDirty();
      });
    });
    container.querySelectorAll('[data-drv-bool]').forEach(chk => {
      chk.addEventListener('change', () => {
        project.fieldDrivers[parseInt(chk.dataset.idx, 10)][chk.dataset.drvBool] = chk.checked;
        markDirty();
      });
    });
    container.querySelectorAll('[data-drv-del]').forEach(btn => {
      btn.addEventListener('click', () => {
        project.fieldDrivers.splice(parseInt(btn.dataset.drvDel, 10), 1);
        markDirty();
        renderFieldDriversConfig();
      });
    });
  }

  function addNewFieldDriver() {
    project.fieldDrivers = project.fieldDrivers || [];
    project.fieldDrivers.push({
      id: `DRV_PLC_${project.fieldDrivers.length + 1}`,
      name: '신규 외부 설비 통신 드라이버',
      protocol: 'ModbusTcp',
      endpoint: '192.168.10.50:502',
      enabled: true,
      useLoopbackSimulation: true,
      pollIntervalMs: 50
    });
    markDirty();
    renderFieldDriversConfig();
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

  // --- Live Telemetry ---
  function connectWebSocket() {
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const ws = new WebSocket(`${proto}//${location.host}/ws/telemetry`);
    const dot = document.getElementById('wsStatusDot');
    const txt = document.getElementById('wsStatusText');

    ws.onopen = () => {
      dot.className = 'ws-dot online';
      txt.textContent = 'Live 20Hz Connected';
    };
    ws.onmessage = ev => {
      telemetry = JSON.parse(ev.data);
      applyTelemetry();
    };
    ws.onclose = () => {
      dot.className = 'ws-dot offline';
      txt.textContent = 'Reconnecting...';
      setTimeout(connectWebSocket, 1500);
    };
  }

  function applyTelemetry() {
    if (!telemetry) return;

    document.getElementById('halBackendBadge').textContent = telemetry.halBackend;
    const targetLot = telemetry.recipeParams?.TargetLotQuantity || 0;
    document.getElementById('lotCountVal').textContent = `${telemetry.productionCount} / ${targetLot} pcs`;

    const estopEl = document.getElementById('estopBadge');
    estopEl.textContent = telemetry.estopLatched ? 'E-STOP LATCHED' : 'NORMAL';
    estopEl.className = `metric-val ${telemetry.estopLatched ? 'badge-err' : 'badge-ok'}`;

    const pBadge = document.getElementById('packMlBadge');
    pBadge.textContent = telemetry.packMlState;
    pBadge.className = `packml-pill state-${telemetry.packMlState.toLowerCase()}`;

    const stepBtn = document.getElementById('toggleStepModeBtn');
    stepBtn.textContent = telemetry.singleStepMode ? '디버그: Single-Step ON' : '디버그: 연속 실행';
    stepBtn.classList.toggle('btn-active-mode', telemetry.singleStepMode);

    // Alarm banner
    const banner = document.getElementById('alarmBanner');
    if (telemetry.activeAlarms?.length > 0) {
      const a = telemetry.activeAlarms[0];
      banner.classList.remove('hidden');
      document.getElementById('alarmBannerText').textContent =
        `[ALARM #${a.code}] ${a.name} — ${a.message} (점검: ${a.causeHint})`;
    } else {
      banner.classList.add('hidden');
    }

    renderUnitStrip();
    if (!dragCtx) {
      renderFsmGraph();
    }
    renderHandshakeBar();
    renderDigitalTwin();

    telemetry.axes.forEach(ax => {
      const el = document.getElementById(`halAxisPos_${ax.id}`);
      if (el) el.textContent = `${ax.actualPos.toFixed(2)} ${ax.unit} (${ax.isBusy ? 'BUSY' : 'IDLE'})`;
    });

    // IO Matrix
    const ioBox = document.getElementById('ioMatrixContainer');
    if (ioBox && telemetry.ioStates) {
      ioBox.innerHTML = telemetry.ioStates.map(io => `
        <div class="io-item">
          <span class="led ${io.value ? (io.direction === 'DI' ? 'on-di' : 'on-do') : ''}"></span>
          <span class="mono" style="font-weight:700">${escapeHtml(io.id)}</span>
          <span style="color:#94a3b8;margin-left:auto">${io.direction}${io.channel}</span>
        </div>
      `).join('');
    }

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

  function showToast(msg, ok) {
    const el = document.getElementById('manualFeedbackToast');
    el.textContent = msg;
    el.className = `toast ${ok ? 'ok' : 'err'}`;
    el.classList.remove('hidden');
  }

  async function postJson(url, body) {
    const resp = await fetch(url, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body)
    });
    return resp.json();
  }

  function escapeHtml(str) {
    return String(str ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  window.addEventListener('DOMContentLoaded', init);
})();
