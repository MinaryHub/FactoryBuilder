(function () {
  let layout = null;
  let telemetry = null;
  let frame = null;
  let catalog = null;
  let settings = null;

  // Selection state: primary + multi-select set for group CAD operations
  let selected = null; // { type: 'node' | 'sensor', id: string }
  const multiSelectedNodeIds = new Set();

  // 60-Step Undo / Redo Stacks
  const MAX_HISTORY = 60;
  const undoStack = [];
  const redoStack = [];

  // Active Ghost Placement Descriptor
  let activeGhost = null;

  let renderer = null;
  let saveTimer = null;
  let liveTeachTimer = null;
  let pendingLayoutSyncCount = 0;
  let optimisticFreezeUntilMs = 0;
  let lastKnownLayoutSignature = '';
  let lastCatalogSignature = '';

  function escapeHtml(s) {
    return String(s ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function cloneDeep(obj) {
    return JSON.parse(JSON.stringify(obj));
  }

  function round1(v) {
    return Math.round((Number(v) || 0) * 10) / 10;
  }

  function normDeg(d) {
    let r = (Number(d) || 0) % 360;
    if (r < 0) r += 360;
    return round1(r);
  }

  function showToast(msg, ok = true) {
    const el = document.getElementById('toast');
    if (!el) return;
    el.textContent = msg;
    el.style.borderColor = ok ? '#22c55e' : '#ef4444';
    el.classList.remove('hidden');
    clearTimeout(el._t);
    el._t = setTimeout(() => el.classList.add('hidden'), 3200);
  }

  async function apiJson(url, method = 'GET', body = null) {
    const opts = { method, headers: {} };
    // Studio 안에 내장되어 있으면 Studio 로그인 토큰을 함께 보낸다 (같은 탭·같은 출처의 sessionStorage)
    try { const tok = sessionStorage.getItem('fb.studio.token'); if (tok) opts.headers['X-FB-Token'] = tok; } catch { /* 저장소 불가 */ }
    if (body !== null) {
      opts.headers['Content-Type'] = 'application/json';
      opts.body = JSON.stringify(body);
    }
    const resp = await fetch(url, opts);
    return await resp.json();
  }

  // ==================== Undo / Redo History Engine ====================
  function pushUndoSnapshot() {
    if (!layout) return;
    undoStack.push(JSON.stringify(layout));
    if (undoStack.length > MAX_HISTORY) undoStack.shift();
    redoStack.length = 0;
    updateUndoRedoButtons();
  }

  function updateUndoRedoButtons() {
    const uBtn = document.getElementById('btnUndo');
    const rBtn = document.getElementById('btnRedo');
    if (uBtn) {
      uBtn.disabled = undoStack.length === 0;
      uBtn.textContent = undoStack.length ? `↩ 취소(${undoStack.length})` : '↩ 취소';
    }
    if (rBtn) {
      rBtn.disabled = redoStack.length === 0;
      rBtn.textContent = redoStack.length ? `↪ 재실행(${redoStack.length})` : '↪ 재실행';
    }
  }

  function performUndo() {
    if (!layout || undoStack.length === 0) return;
    redoStack.push(JSON.stringify(layout));
    layout = JSON.parse(undoStack.pop());
    afterStructuralMutation('실행 취소 (Undo)');
  }

  function performRedo() {
    if (!layout || redoStack.length === 0) return;
    undoStack.push(JSON.stringify(layout));
    layout = JSON.parse(redoStack.pop());
    afterStructuralMutation('다시 실행 (Redo)');
  }

  function afterStructuralMutation(toastMsg = null) {
    updateUndoRedoButtons();
    validateSelectionExists();
    syncLocalFramePreview();
    renderSceneTree();
    renderInspector();
    renderPreviewSliders();
    schedulePushLayout(true);
    maybeScheduleLiveTeachingSync();
    if (toastMsg) showToast(toastMsg, true);
  }

  function validateSelectionExists() {
    if (!layout) return;
    for (const id of [...multiSelectedNodeIds]) {
      if (!layout.nodes.some(n => n.id === id)) multiSelectedNodeIds.delete(id);
    }
    if (selected?.type === 'node' && !layout.nodes.some(n => n.id === selected.id)) {
      selected = layout.nodes[0] ? { type: 'node', id: layout.nodes[0].id } : null;
    } else if (selected?.type === 'sensor' && !layout.sensors.some(s => s.id === selected.id)) {
      selected = layout.nodes[0] ? { type: 'node', id: layout.nodes[0].id } : null;
    }
    syncSelectionToRenderer();
  }

  function syncSelectionToRenderer() {
    if (!renderer) return;
    renderer.selected = selected;
    renderer.multiSelectedNodeIds = new Set(multiSelectedNodeIds);
    updateSelectionToolState();
  }

  // 선택 도구는 실제 편집 가능한 부품이 선택됐을 때만, 정렬 도구는 2개 이상 선택됐을 때만 활성화
  function updateSelectionToolState() {
    const selNode = selected?.type === 'node' ? layout?.nodes?.find(n => n.id === selected.id) : null;
    const hasSel = (selNode && selNode.kind !== 'BaseFrame') || selected?.type === 'sensor';
    const multiCount = new Set([...multiSelectedNodeIds, ...(selected?.type === 'node' ? [selected.id] : [])]).size;
    document.querySelectorAll('[data-needs-sel]').forEach(b => { b.disabled = !hasSel; });
    document.querySelectorAll('[data-needs-multi]').forEach(b => { b.disabled = multiCount < 2; });
  }

  // ▾ 드롭다운 메뉴: 바깥 클릭 / Esc 로 닫고, 한 번에 하나만 열린다
  function bindToolbarMenus() {
    const menus = [...document.querySelectorAll('details.tb-menu')];
    menus.forEach(m => m.addEventListener('toggle', () => {
      if (m.open) menus.forEach(o => { if (o !== m) o.open = false; });
    }));
    document.addEventListener('click', e => {
      menus.forEach(m => { if (m.open && !m.contains(e.target)) m.open = false; });
    });
    window.addEventListener('keydown', e => {
      const typing = ['INPUT', 'SELECT', 'TEXTAREA'].includes(document.activeElement?.tagName);
      if (e.key === 'Escape') menus.forEach(m => { m.open = false; });
      if (e.key === '?' && !typing) {
        const sc = document.getElementById('shortcutMenuBtn')?.parentElement;
        if (sc) sc.open = !sc.open;
      }
    });
  }

  // ==================== Client-Side Zero-Latency Kinematic Pose Helper ====================
  function rotateXz(x, z, yawDeg) {
    if (!yawDeg || Math.abs(yawDeg) < 1e-4) return { x, z };
    const rad = (yawDeg * Math.PI) / 180.0;
    const c = Math.cos(rad), s = Math.sin(rad);
    return { x: x * c - z * s, z: x * s + z * c };
  }

  function computeNodeWorldPosesMap() {
    const map = new Map();
    if (!layout?.nodes) return map;
    const byId = new Map(layout.nodes.map(n => [n.id, n]));
    const liveById = new Map((frame?.nodes || []).map(fn => [fn.id, fn]));
    const visiting = new Set();

    function evalPose(id) {
      if (map.has(id)) return map.get(id);
      const spec = byId.get(id);
      if (!spec || visiting.has(id)) {
        return { x: 0, y: 0, z: 0, yawDeg: 0 };
      }
      visiting.add(id);

      const pPose = (spec.parentId && byId.has(spec.parentId))
        ? evalPose(spec.parentId)
        : { x: 0, y: 0, z: 0, yawDeg: 0 };

      // Preserve live motion delta (servo stroke / rotary angle) if currently active
      const liveNode = liveById.get(id);
      let motionLocalDx = 0, motionLocalDy = 0, motionLocalDz = 0, motionYaw = 0;
      if (liveNode && spec.motion?.bindingType && spec.motion.bindingType !== 'None') {
        const mv = liveNode.motionValue || 0;
        if (spec.kind === 'RotaryAxis') {
          motionYaw = mv * (spec.motion.axisVector?.y || 1);
        } else if (spec.collisionRole !== 'ClampJaw') {
          motionLocalDx = (spec.motion.axisVector?.x || 0) * mv;
          motionLocalDy = (spec.motion.axisVector?.y || 0) * mv;
          motionLocalDz = (spec.motion.axisVector?.z || 0) * mv;
        }
      }

      const selfYaw = (spec.localYawDeg || 0) + motionYaw;
      const totalYaw = pPose.yawDeg + selfYaw;
      const rotLocal = rotateXz(spec.localPosMm.x, spec.localPosMm.z, pPose.yawDeg);
      const rotMotion = rotateXz(motionLocalDx, motionLocalDz, totalYaw);

      const res = {
        x: round1(pPose.x + rotLocal.x + rotMotion.x),
        y: round1(pPose.y + spec.localPosMm.y + motionLocalDy),
        z: round1(pPose.z + rotLocal.z + rotMotion.z),
        yawDeg: normDeg(totalYaw)
      };
      visiting.delete(id);
      map.set(id, res);
      return res;
    }

    for (const n of layout.nodes) evalPose(n.id);
    return map;
  }

  function worldToParentLocal(wx, wy, wz, parentId, posesMap = null) {
    if (!parentId) return { x: round1(wx), y: round1(wy), z: round1(wz) };
    const map = posesMap || computeNodeWorldPosesMap();
    const p = map.get(parentId);
    if (!p) return { x: round1(wx), y: round1(wy), z: round1(wz) };
    const dx = wx - p.x;
    const dy = wy - p.y;
    const dz = wz - p.z;
    const inv = rotateXz(dx, dz, -p.yawDeg);
    return { x: round1(inv.x), y: round1(dy), z: round1(inv.z) };
  }

  function worldDeltaToParentLocalDelta(dx, dy, dz, parentId, posesMap = null) {
    if (!parentId) return { x: dx, y: dy, z: dz };
    const map = posesMap || computeNodeWorldPosesMap();
    const p = map.get(parentId);
    if (!p) return { x: dx, y: dy, z: dz };
    const inv = rotateXz(dx, dz, -p.yawDeg);
    return { x: inv.x, y: dy, z: inv.z };
  }

  function syncLocalFramePreview() {
    if (!layout) return;
    const poses = computeNodeWorldPosesMap();
    if (!frame) frame = { nodes: [], sensors: [], scorecard: {} };

    const oldNodes = new Map((frame.nodes || []).map(fn => [fn.id, fn]));
    frame.nodes = layout.nodes.map(n => {
      const p = poses.get(n.id) || { x: n.localPosMm.x, y: n.localPosMm.y, z: n.localPosMm.z, yawDeg: n.localYawDeg || 0 };
      const prev = oldNodes.get(n.id);
      return {
        ...(prev || {}),
        id: n.id,
        name: n.name,
        parentId: n.parentId || null,
        kind: n.kind,
        collisionRole: n.collisionRole,
        stationRole: n.stationRole,
        linkedTeachingPosId: n.linkedTeachingPosId || '',
        colorHex: n.colorHex || '#334155',
        worldCenterMm: { x: p.x, y: p.y, z: p.z },
        sizeMm: { ...n.sizeMm },
        yawDeg: p.yawDeg,
        motionValue: prev?.motionValue || 0,
        symmetricJawCurrentSpanMm: prev?.symmetricJawCurrentSpanMm || (n.collisionRole === 'ClampJaw' ? (n.motion?.symmetricJawHalfSpanMm || 0) : 0),
        isColliding: prev?.isColliding || false,
        isActiveSignal: prev?.isActiveSignal || false
      };
    });

    const oldSens = new Map((frame.sensors || []).map(fs => [fs.sensorId, fs]));
    frame.sensors = (layout.sensors || []).map(s => {
      const prev = oldSens.get(s.id);
      let wc = { ...s.centerMm };
      let syaw = 0;
      if (s.parentId && poses.has(s.parentId)) {
        const pp = poses.get(s.parentId);
        const off = rotateXz(s.centerMm.x, s.centerMm.z, pp.yawDeg);
        wc = { x: round1(pp.x + off.x), y: round1(pp.y + s.centerMm.y), z: round1(pp.z + off.z) };
        syaw = pp.yawDeg;
      }
      return {
        ...(prev || {}),
        sensorId: s.id,
        name: s.name,
        parentId: s.parentId || null,
        feedbackSymbol: s.feedbackSymbol,
        triggered: prev?.triggered || false,
        worldCenterMm: wc,
        sizeMm: { ...s.sizeMm },
        yawDeg: syaw
      };
    });

    renderer?.updateScene(layout, frame, catalog, telemetry);
  }

  function schedulePushLayout(immediate = false) {
    optimisticFreezeUntilMs = performance.now() + 450;
    clearTimeout(saveTimer);
    saveTimer = setTimeout(async () => {
      if (!layout) return;
      lastKnownLayoutSignature = `${layout.layoutId}:${layout.name}`;
      pendingLayoutSyncCount++;
      try {
        await apiJson('api/layout', 'PUT', layout);
      } finally {
        pendingLayoutSyncCount = Math.max(0, pendingLayoutSyncCount - 1);
        optimisticFreezeUntilMs = performance.now() + 180;
      }
    }, immediate ? 12 : 75);
  }

  function maybeScheduleLiveTeachingSync() {
    const chk = document.getElementById('chkLiveSyncTeach');
    if (!chk?.checked || !layout || !telemetry?.connected) return;
    clearTimeout(liveTeachTimer);
    liveTeachTimer = setTimeout(async () => {
      const res = await apiJson('api/bridge/sync-to-fb', 'POST', {
        deployAsNewProject: false,
        rebuildSequence: false,
        layout
      });
      if (res.accepted) showToast('⚡ 3D 스테이션 좌표 → FB 티칭 실시간 자동 반영됨', true);
    }, 220);
  }

  // ==================== Initialization ====================
  async function init() {
    const canvas = document.getElementById('layout3dCanvas');
    renderer = new window.LayoutCadRenderer3D(canvas, {
      onSelect: (sel, toggleMulti = false) => {
        handleSelectEntity(sel, toggleMulti);
      },
      onDragStart: () => {
        pushUndoSnapshot();
      },
      onDragEnd: () => {
        schedulePushLayout(true);
        maybeScheduleLiveTeachingSync();
      },
      onGizmoTranslate: (type, id, axis, deltaMm) => {
        const dVec = {
          dx: axis === 'x' ? deltaMm : 0,
          dy: axis === 'y' ? deltaMm : 0,
          dz: axis === 'z' ? deltaMm : 0
        };
        applyWorldTranslationToSelection(dVec);
      },
      onPlanarTranslate: ({ dx, dy, dz }) => {
        applyWorldTranslationToSelection({ dx, dy, dz });
      },
      onScaleDimension: (type, id, axis, deltaMm) => {
        applyScaleDimension(type, id, axis, deltaMm);
      },
      onGhostPlace: placement => {
        commitGhostPlacement(placement);
      },
      onGhostCancel: () => {
        cancelGhostMode();
      }
    });

    bindUiControls();
    bindKeyboardShortcuts();
    initColumnSplitters();

    const state = await apiJson('api/state');
    applyFullState(state);
    connectLiveWebSocket();
  }

  function handleSelectEntity(sel, toggleMulti) {
    if (!sel) return;
    if (toggleMulti && sel.type === 'node') {
      if (selected?.type === 'node' && !multiSelectedNodeIds.has(selected.id)) {
        multiSelectedNodeIds.add(selected.id);
      }
      if (multiSelectedNodeIds.has(sel.id)) {
        multiSelectedNodeIds.delete(sel.id);
      } else {
        multiSelectedNodeIds.add(sel.id);
      }
      selected = sel;
    } else {
      selected = sel;
      multiSelectedNodeIds.clear();
      if (sel.type === 'node') multiSelectedNodeIds.add(sel.id);
    }
    syncSelectionToRenderer();
    renderSceneTree();
    renderInspector();
  }

  function getActiveNodeGroupIds() {
    const ids = new Set(multiSelectedNodeIds);
    if (selected?.type === 'node') ids.add(selected.id);
    // Exclude descendants if their ancestor is also in `ids` so children don't move 2x!
    const byId = new Map((layout?.nodes || []).map(n => [n.id, n]));
    const filtered = [];
    for (const id of ids) {
      let cur = byId.get(id)?.parentId;
      let ancestorSelected = false;
      const guard = new Set();
      while (cur && !guard.has(cur)) {
        guard.add(cur);
        if (ids.has(cur)) { ancestorSelected = true; break; }
        cur = byId.get(cur)?.parentId;
      }
      if (!ancestorSelected) filtered.push(id);
    }
    return filtered;
  }

  function applyWorldTranslationToSelection({ dx, dy, dz }) {
    if (!layout || !selected) return;
    const poses = computeNodeWorldPosesMap();

    if (selected.type === 'sensor') {
      const s = layout.sensors.find(x => x.id === selected.id);
      if (!s) return;
      const ld = worldDeltaToParentLocalDelta(dx, dy, dz, s.parentId, poses);
      s.centerMm.x = round1(s.centerMm.x + ld.x);
      s.centerMm.y = round1(s.centerMm.y + ld.y);
      s.centerMm.z = round1(s.centerMm.z + ld.z);
    } else {
      const moveIds = getActiveNodeGroupIds();
      for (const id of moveIds) {
        const n = layout.nodes.find(x => x.id === id);
        if (!n) continue;
        const ld = worldDeltaToParentLocalDelta(dx, dy, dz, n.parentId, poses);
        n.localPosMm.x = round1(n.localPosMm.x + ld.x);
        n.localPosMm.y = round1(n.localPosMm.y + ld.y);
        n.localPosMm.z = round1(n.localPosMm.z + ld.z);
      }
    }

    syncLocalFramePreview();
    renderInspector();
    schedulePushLayout();
  }

  function applyScaleDimension(type, id, axis, deltaMm) {
    if (!layout) return;
    if (type === 'sensor') {
      const s = layout.sensors.find(x => x.id === id);
      if (!s) return;
      const next = Math.max(6, round1(s.sizeMm[axis] + deltaMm * 2));
      s.sizeMm[axis] = next;
    } else {
      const n = layout.nodes.find(x => x.id === id);
      if (!n) return;
      const oldVal = n.sizeMm[axis];
      const nextVal = Math.max(6, round1(oldVal + deltaMm * 2));
      const actualChange = nextVal - oldVal;
      n.sizeMm[axis] = nextVal;
      // Keep bottom face anchored when stretching height (+Y) on stations/fixtures!
      if (axis === 'y' && (n.kind === 'Station' || n.kind === 'Conveyor' || n.kind === 'PneumaticCylinder')) {
        n.localPosMm.y = round1(n.localPosMm.y + actualChange * 0.5);
      }
    }
    syncLocalFramePreview();
    renderInspector();
    schedulePushLayout();
  }

  // ==================== Ghost Placement & Composite Macro Prefabs ====================
  const COMPONENT_DEFAULTS = {
    Station: { label: '공정 스테이션', size: { x: 64, y: 20, z: 64 }, color: '#1d4ed8', col: 'StaticFixture', bind: 'None', target: '' },
    LinearAxis: { label: '직교 서보축', size: { x: 42, y: 20, z: 42 }, color: '#0284c7', col: 'MovingAssembly', bind: 'ServoAxis', target: 'Axis_Aux' },
    RotaryAxis: { label: '회전축/턴테이블', size: { x: 110, y: 12, z: 110 }, color: '#0f766e', col: 'MovingAssembly', bind: 'ServoAxis', target: 'Axis_Theta' },
    PneumaticCylinder: { label: '공압 실린더', size: { x: 16, y: 16, z: 36 }, color: '#ea580c', col: 'MovingAssembly', bind: 'CylinderStroke', target: 'Cyl_Aux' },
    VacuumTool: { label: '진공 그리퍼', size: { x: 22, y: 8, z: 22 }, color: '#cbd5e1', col: 'EndEffector', bind: 'VacuumState', target: 'Vac_HeadNozzle' },
    VisionCamera: { label: '비전 카메라', size: { x: 34, y: 26, z: 34 }, color: '#7e22ce', col: 'StaticFixture', bind: 'DigitalOutput', target: 'DO_VisionTrigger' },
    Conveyor: { label: '인라인 컨베이어', size: { x: 320, y: 10, z: 66 }, color: '#0f172a', col: 'None', bind: 'None', target: '' },
    Sensor: { label: '가상 광센서 영역', size: { x: 44, y: 18, z: 44 }, color: '#06b6d4' }
  };

  const MACRO_SPECS = {
    stationFull: { label: '🍱 스테이션 풀세트 (스테이션+클램프+광센서)', kind: 'Station', sizeMm: { x: 68, y: 20, z: 68 }, colorHex: '#1d4ed8' },
    head2Axis: { label: '🦾 2축(X-Z-θ) 픽앤플레이스 헤드 세트', kind: 'GantryFrame', sizeMm: { x: 420, y: 18, z: 46 }, colorHex: '#334155' },
    gantry3Axis: { label: '🏗️ 3축(X-Y-Z-θ) 직교 갠트리 로봇 세트', kind: 'GantryFrame', sizeMm: { x: 440, y: 18, z: 220 }, colorHex: '#334155' },
    conveyorStopper: { label: '🛤️ 스토퍼·광센서 컨베이어 모듈', kind: 'Conveyor', sizeMm: { x: 320, y: 10, z: 68 }, colorHex: '#0f172a' }
  };

  function armGhostMode(desc) {
    if (activeGhost && activeGhost.key === desc.key) {
      cancelGhostMode();
      return;
    }
    activeGhost = desc;
    document.querySelectorAll('.ghost-armed').forEach(b => b.classList.remove('ghost-armed'));
    if (desc.buttonEl) desc.buttonEl.classList.add('ghost-armed');

    const banner = document.getElementById('ghostBanner');
    const txt = document.getElementById('ghostBannerText');
    txt.textContent = `👻 배치 모드: [${desc.label}] — 뷰포트 원하는 위치를 클릭해 배치하세요 (표면 자동 적층 · Shift+클릭: 연속 배치 · ESC/우클릭: 취소)`;
    banner.classList.remove('hidden');

    renderer.setGhostSpec({
      kind: desc.kind,
      label: desc.label,
      sizeMm: { ...desc.sizeMm },
      colorHex: desc.colorHex,
      yawDeg: 0,
      worldPos: null
    });
  }

  function cancelGhostMode() {
    activeGhost = null;
    document.querySelectorAll('.ghost-armed').forEach(b => b.classList.remove('ghost-armed'));
    document.getElementById('ghostBanner')?.classList.add('hidden');
    renderer?.setGhostSpec(null);
  }

  function commitGhostPlacement({ worldPos, surfaceY, hostNodeId, keepArmed }) {
    if (!layout || !activeGhost) return;
    pushUndoSnapshot();
    const poses = computeNodeWorldPosesMap();
    const uid = Date.now().toString().slice(-4) + Math.floor(Math.random() * 90 + 10);

    if (activeGhost.mode === 'sensor') {
      const idx = (layout.sensors?.length || 0) + 1;
      const parentId = hostNodeId || null;
      const localC = worldToParentLocal(worldPos.x, worldPos.y, worldPos.z, parentId, poses);
      const ns = {
        id: `Sens_Custom_${uid}`,
        name: `포토센서 #${idx}`,
        parentId,
        centerMm: localC,
        sizeMm: { ...activeGhost.sizeMm },
        detectTarget: 'AnyWorkpiece',
        targetNodeId: '',
        feedbackKind: 'HandshakeSignal',
        feedbackSymbol: 'HS_PartReady',
        invertLogic: false,
        enabled: true
      };
      layout.sensors.push(ns);
      selected = { type: 'sensor', id: ns.id };
      multiSelectedNodeIds.clear();
      afterStructuralMutation(`📡 광센서 '${ns.name}' 배치 완료${parentId ? ` (부모 종속: ${parentId})` : ''}`);
    } else if (activeGhost.mode === 'single') {
      const kind = activeGhost.kind;
      const d = COMPONENT_DEFAULTS[kind] || COMPONENT_DEFAULTS.Station;
      const idx = layout.nodes.length + 1;

      let parentId = null;
      if (hostNodeId) {
        const host = layout.nodes.find(n => n.id === hostNodeId);
        if (host) {
          if (kind === 'PneumaticCylinder' || kind === 'VisionCamera') parentId = host.id;
          else if (kind === 'Station' && host.kind === 'RotaryAxis') parentId = host.id;
          else if (kind === 'VacuumTool' && (host.kind === 'LinearAxis' || host.kind === 'RotaryAxis' || host.kind === 'PneumaticCylinder')) parentId = host.id;
        }
      } else if (kind === 'VacuumTool' && selected?.type === 'node') {
        parentId = selected.id;
      }

      const wy = kind === 'VisionCamera' && !parentId ? Math.max(65, worldPos.y) : worldPos.y;
      const localP = worldToParentLocal(worldPos.x, wy, worldPos.z, parentId, poses);

      const newNode = {
        id: `Node_${kind}_${uid}`,
        name: `${d.label} #${idx}`,
        parentId,
        kind,
        localPosMm: localP,
        localYawDeg: 0,
        sizeMm: { ...d.size },
        colorHex: d.color,
        collisionRole: d.col,
        stationRole: kind === 'Station' ? 'ProcessStage' : 'None',
        linkedTeachingPosId: kind === 'Station' ? `Pos_St${idx}` : '',
        motion: {
          bindingType: d.bind,
          targetId: d.bind === 'None' ? '' : `${d.target}_${idx}`,
          axisVector: { x: kind === 'RotaryAxis' ? 0 : 1, y: kind === 'RotaryAxis' ? 1 : 0, z: 0 },
          scale: kind === 'PneumaticCylinder' ? 18 : 1,
          zeroOffset: 0,
          hardLimitNeg: -20,
          hardLimitPos: 450,
          symmetricJawHalfSpanMm: 0
        }
      };
      layout.nodes.push(newNode);
      selected = { type: 'node', id: newNode.id };
      multiSelectedNodeIds.clear();
      multiSelectedNodeIds.add(newNode.id);
      afterStructuralMutation(`🧱 '${newNode.name}' 배치 완료${parentId ? ` (🔗 자동 부모: ${parentId})` : ''}`);
    } else if (activeGhost.mode === 'macro') {
      placeCompositeMacro(activeGhost.macroId, worldPos, surfaceY, uid);
    }

    if (!keepArmed) cancelGhostMode();
  }

  function placeCompositeMacro(macroId, worldPos, surfaceY, uid) {
    const wx = worldPos.x, wz = worldPos.z;
    if (macroId === 'stationFull') {
      const stId = `Node_Stage_${uid}`;
      const clampId = `Node_Clamp_${uid}`;
      const sensId = `Sens_Stage_${uid}`;
      layout.nodes.push(
        {
          id: stId,
          name: `공정 스테이션 세트 #${uid.slice(-2)}`,
          parentId: null,
          kind: 'Station',
          localPosMm: { x: wx, y: round1(surfaceY + 10), z: wz },
          localYawDeg: 0,
          sizeMm: { x: 68, y: 20, z: 68 },
          colorHex: '#1d4ed8',
          collisionRole: 'StaticFixture',
          stationRole: 'ProcessStage',
          linkedTeachingPosId: `Pos_Stage_${uid.slice(-2)}`,
          motion: { bindingType: 'None', targetId: '', axisVector: { x: 0, y: 0, z: 0 }, scale: 1, zeroOffset: 0, hardLimitNeg: 0, hardLimitPos: 0, symmetricJawHalfSpanMm: 0 }
        },
        {
          id: clampId,
          name: `스테이지 양방향 클램프 #${uid.slice(-2)}`,
          parentId: stId,
          kind: 'PneumaticCylinder',
          localPosMm: { x: 0, y: 15, z: 0 },
          localYawDeg: 0,
          sizeMm: { x: 10, y: 10, z: 46 },
          colorHex: '#ea580c',
          collisionRole: 'ClampJaw',
          stationRole: 'None',
          linkedTeachingPosId: '',
          motion: { bindingType: 'CylinderStroke', targetId: 'Cyl_StageClamp', axisVector: { x: -1, y: 0, z: 0 }, scale: 12, zeroOffset: 0, hardLimitNeg: 0, hardLimitPos: 1, symmetricJawHalfSpanMm: 30 }
        }
      );
      layout.sensors.push({
        id: sensId,
        name: `스테이지 안착 광센서 #${uid.slice(-2)}`,
        parentId: stId,
        centerMm: { x: 0, y: 16, z: 0 },
        sizeMm: { x: 46, y: 16, z: 46 },
        detectTarget: 'AnyWorkpiece',
        targetNodeId: '',
        feedbackKind: 'HandshakeSignal',
        feedbackSymbol: 'HS_StageBonded',
        invertLogic: false,
        enabled: true
      });
      selected = { type: 'node', id: stId };
      multiSelectedNodeIds.clear();
      multiSelectedNodeIds.add(stId);
      afterStructuralMutation('🍱 스테이션 + 클램프 + 종속 광센서 풀세트가 일괄 배치되었습니다.');
      return;
    }

    if (macroId === 'head2Axis' || macroId === 'gantry3Axis') {
      const bridgeId = `Node_Bridge_${uid}`;
      const xId = `Node_AxisX_${uid}`;
      const yId = `Node_AxisY_${uid}`;
      const zId = `Node_AxisZ_${uid}`;
      const thId = `Node_AxisTh_${uid}`;
      const nozId = `Node_Nozzle_${uid}`;
      const hasY = macroId === 'gantry3Axis';

      layout.nodes.push({
        id: bridgeId,
        name: hasY ? '3축 갠트리 메인 프레임' : '2축 오버헤드 갠트리 브리지',
        parentId: null,
        kind: 'GantryFrame',
        localPosMm: { x: wx, y: 112, z: wz },
        localYawDeg: 0,
        sizeMm: { x: 420, y: 14, z: hasY ? 200 : 38 },
        colorHex: '#334155',
        collisionRole: 'None',
        stationRole: 'None',
        linkedTeachingPosId: '',
        motion: { bindingType: 'None', targetId: '', axisVector: { x: 0, y: 0, z: 0 }, scale: 1, zeroOffset: 0, hardLimitNeg: 0, hardLimitPos: 0, symmetricJawHalfSpanMm: 0 }
      });

      layout.nodes.push({
        id: xId,
        name: 'X축 서보 캐리지',
        parentId: bridgeId,
        kind: 'LinearAxis',
        localPosMm: { x: -160, y: -12, z: 0 },
        localYawDeg: 0,
        sizeMm: { x: 44, y: 18, z: hasY ? 190 : 44 },
        colorHex: '#0284c7',
        collisionRole: 'MovingAssembly',
        stationRole: 'None',
        linkedTeachingPosId: '',
        motion: { bindingType: 'ServoAxis', targetId: 'Axis_X', axisVector: { x: 1, y: 0, z: 0 }, scale: 1, zeroOffset: 0, hardLimitNeg: -20, hardLimitPos: 420, symmetricJawHalfSpanMm: 0 }
      });

      let zParent = xId;
      if (hasY) {
        layout.nodes.push({
          id: yId,
          name: 'Y축 전후 크로스 슬라이드',
          parentId: xId,
          kind: 'LinearAxis',
          localPosMm: { x: 0, y: -14, z: 0 },
          localYawDeg: 0,
          sizeMm: { x: 40, y: 14, z: 42 },
          colorHex: '#0ea5e9',
          collisionRole: 'MovingAssembly',
          stationRole: 'None',
          linkedTeachingPosId: '',
          motion: { bindingType: 'ServoAxis', targetId: 'Axis_Y', axisVector: { x: 0, y: 0, z: 1 }, scale: 1, zeroOffset: 0, hardLimitNeg: -110, hardLimitPos: 110, symmetricJawHalfSpanMm: 0 }
        });
        zParent = yId;
      }

      layout.nodes.push(
        {
          id: zId,
          name: 'Z축 수직 승강 슬라이드',
          parentId: zParent,
          kind: 'LinearAxis',
          localPosMm: { x: 0, y: -22, z: 0 },
          localYawDeg: 0,
          sizeMm: { x: 26, y: 36, z: 26 },
          colorHex: '#38bdf8',
          collisionRole: 'MovingAssembly',
          stationRole: 'None',
          linkedTeachingPosId: '',
          motion: { bindingType: 'ServoAxis', targetId: 'Axis_Z', axisVector: { x: 0, y: -1, z: 0 }, scale: 1, zeroOffset: 0, hardLimitNeg: -5, hardLimitPos: 75, symmetricJawHalfSpanMm: 0 }
        },
        {
          id: thId,
          name: 'θ 회전 헤드',
          parentId: zId,
          kind: 'RotaryAxis',
          localPosMm: { x: 0, y: -22, z: 0 },
          localYawDeg: 0,
          sizeMm: { x: 24, y: 8, z: 24 },
          colorHex: '#0f766e',
          collisionRole: 'MovingAssembly',
          stationRole: 'None',
          linkedTeachingPosId: '',
          motion: { bindingType: 'ServoAxis', targetId: 'Axis_Theta', axisVector: { x: 0, y: 1, z: 0 }, scale: 1, zeroOffset: 0, hardLimitNeg: -360, hardLimitPos: 360, symmetricJawHalfSpanMm: 0 }
        },
        {
          id: nozId,
          name: '진공 흡착 그리퍼 노즐',
          parentId: thId,
          kind: 'VacuumTool',
          localPosMm: { x: 0, y: -7, z: 0 },
          localYawDeg: 0,
          sizeMm: { x: 20, y: 6, z: 20 },
          colorHex: '#cbd5e1',
          collisionRole: 'EndEffector',
          stationRole: 'None',
          linkedTeachingPosId: '',
          motion: { bindingType: 'VacuumState', targetId: 'Vac_HeadNozzle', axisVector: { x: 0, y: 0, z: 0 }, scale: 1, zeroOffset: 0, hardLimitNeg: 0, hardLimitPos: 1, symmetricJawHalfSpanMm: 0 }
        }
      );

      selected = { type: 'node', id: bridgeId };
      multiSelectedNodeIds.clear();
      multiSelectedNodeIds.add(bridgeId);
      afterStructuralMutation(hasY ? '🏗️ 3축(X-Y-Z-θ) 직교 갠트리 로봇 세트가 배치되었습니다.' : '🦾 2축(X-Z-θ) 픽앤플레이스 헤드 세트가 배치되었습니다.');
      return;
    }

    if (macroId === 'conveyorStopper') {
      const convId = `Node_Conv_${uid}`;
      const stopId = `Node_Stopper_${uid}`;
      const sensId = `Sens_Conv_${uid}`;
      layout.nodes.push(
        {
          id: convId,
          name: `인라인 벨트 컨베이어 #${uid.slice(-2)}`,
          parentId: null,
          kind: 'Conveyor',
          localPosMm: { x: wx, y: round1(surfaceY + 5), z: wz },
          localYawDeg: 0,
          sizeMm: { x: 320, y: 10, z: 68 },
          colorHex: '#0f172a',
          collisionRole: 'None',
          stationRole: 'None',
          linkedTeachingPosId: '',
          motion: { bindingType: 'None', targetId: '', axisVector: { x: 0, y: 0, z: 0 }, scale: 1, zeroOffset: 0, hardLimitNeg: 0, hardLimitPos: 0, symmetricJawHalfSpanMm: 0 }
        },
        {
          id: stopId,
          name: `컨베이어 스토퍼 실린더 #${uid.slice(-2)}`,
          parentId: convId,
          kind: 'PneumaticCylinder',
          localPosMm: { x: 95, y: 10, z: 0 },
          localYawDeg: 0,
          sizeMm: { x: 10, y: 16, z: 48 },
          colorHex: '#ea580c',
          collisionRole: 'MovingAssembly',
          stationRole: 'None',
          linkedTeachingPosId: '',
          motion: { bindingType: 'CylinderStroke', targetId: `Cyl_Stopper_${uid.slice(-2)}`, axisVector: { x: 0, y: 1, z: 0 }, scale: 12, zeroOffset: 0, hardLimitNeg: 0, hardLimitPos: 1, symmetricJawHalfSpanMm: 0 }
        }
      );
      layout.sensors.push({
        id: sensId,
        name: `컨베이어 도착 광센서 #${uid.slice(-2)}`,
        parentId: convId,
        centerMm: { x: 70, y: 14, z: 0 },
        sizeMm: { x: 40, y: 18, z: 48 },
        detectTarget: 'AnyWorkpiece',
        targetNodeId: '',
        feedbackKind: 'HandshakeSignal',
        feedbackSymbol: 'HS_PartReady',
        invertLogic: false,
        enabled: true
      });
      selected = { type: 'node', id: convId };
      multiSelectedNodeIds.clear();
      multiSelectedNodeIds.add(convId);
      afterStructuralMutation('🛤️ 스토퍼·광센서 내장 컨베이어 모듈이 배치되었습니다.');
    }
  }

  // ==================== CAD Authoring Actions (Clone, Rotate, Floor, Align, Pitch, Nozzle Snap) ====================
  function duplicateSelected() {
    if (!layout || !selected) return;
    pushUndoSnapshot();
    const uid = Date.now().toString().slice(-4);

    if (selected.type === 'sensor') {
      const src = layout.sensors.find(s => s.id === selected.id);
      if (!src) return;
      const copy = cloneDeep(src);
      copy.id = `${src.id}_cp${uid}`;
      copy.name = `${src.name} (복제)`;
      copy.centerMm.x = round1(copy.centerMm.x + 35);
      layout.sensors.push(copy);
      selected = { type: 'sensor', id: copy.id };
      afterStructuralMutation(`📡 센서 '${copy.name}' 복제 완료`);
      return;
    }

    const rootIds = getActiveNodeGroupIds();
    if (!rootIds.length) return;

    // Collect selected roots + all their descendants so child clamps & sensors clone together!
    const toCloneSet = new Set(rootIds);
    let added = true;
    while (added) {
      added = false;
      for (const n of layout.nodes) {
        if (n.parentId && toCloneSet.has(n.parentId) && !toCloneSet.has(n.id)) {
          toCloneSet.add(n.id);
          added = true;
        }
      }
    }

    const idMap = new Map();
    const newRootIds = [];
    let seq = 1;
    for (const id of toCloneSet) {
      idMap.set(id, `${id}_cp${uid}_${seq++}`);
    }

    for (const id of toCloneSet) {
      const orig = layout.nodes.find(n => n.id === id);
      if (!orig) continue;
      const copy = cloneDeep(orig);
      copy.id = idMap.get(id);
      copy.name = `${orig.name} (복제)`;
      if (orig.parentId && idMap.has(orig.parentId)) {
        copy.parentId = idMap.get(orig.parentId);
      } else {
        copy.localPosMm.x = round1(copy.localPosMm.x + 45);
        copy.localPosMm.z = round1(copy.localPosMm.z + 15);
        newRootIds.push(copy.id);
      }
      if (copy.linkedTeachingPosId) {
        copy.linkedTeachingPosId = `${copy.linkedTeachingPosId}_Cp${seq}`;
      }
      layout.nodes.push(copy);
    }

    // Clone sensors attached to any cloned parent node
    for (const s of [...layout.sensors]) {
      if (s.parentId && idMap.has(s.parentId)) {
        const sc = cloneDeep(s);
        sc.id = `${s.id}_cp${uid}_${seq++}`;
        sc.name = `${s.name} (복제)`;
        sc.parentId = idMap.get(s.parentId);
        layout.sensors.push(sc);
      }
    }

    multiSelectedNodeIds.clear();
    for (const nid of newRootIds) multiSelectedNodeIds.add(nid);
    if (newRootIds[0]) selected = { type: 'node', id: newRootIds[0] };
    afterStructuralMutation(`복제 완료 (${newRootIds.length}개 어셈블리)`);
  }

  function rotateSelected90(dir = 1) {
    if (!layout || !selected) return;
    if (selected.type !== 'node') {
      showToast('센서 자체 회전 대신 부모 스테이션을 회전하거나 치수를 조절하세요.', false);
      return;
    }
    pushUndoSnapshot();
    const ids = getActiveNodeGroupIds();
    for (const id of ids) {
      const n = layout.nodes.find(x => x.id === id);
      if (!n) continue;
      n.localYawDeg = normDeg((n.localYawDeg || 0) + dir * 90);
    }
    afterStructuralMutation(`↻ ${dir > 0 ? '+90°' : '-90°'} 회전 적용됨`);
  }

  function dropSelectedToSurface() {
    if (!layout || !selected) return;
    pushUndoSnapshot();
    const poses = computeNodeWorldPosesMap();

    if (selected.type === 'sensor') {
      const s = layout.sensors.find(x => x.id === selected.id);
      if (!s) return;
      if (s.parentId) {
        const pSpec = layout.nodes.find(n => n.id === s.parentId);
        const topLocalY = pSpec ? (pSpec.sizeMm.y * 0.5 + s.sizeMm.y * 0.5) : s.sizeMm.y * 0.5;
        s.centerMm.y = round1(topLocalY);
      } else {
        s.centerMm.y = round1(s.sizeMm.y * 0.5);
      }
      afterStructuralMutation('⤓ 센서 바닥면 밀착 완료');
      return;
    }

    const ids = getActiveNodeGroupIds();
    for (const id of ids) {
      const n = layout.nodes.find(x => x.id === id);
      if (!n) continue;
      if (n.parentId) {
        const pSpec = layout.nodes.find(p => p.id === n.parentId);
        if (pSpec) {
          n.localPosMm.y = round1(pSpec.sizeMm.y * 0.5 + n.sizeMm.y * 0.5);
        }
      } else {
        const wp = poses.get(n.id);
        const sup = renderer.findSupportSurfaceAtXZ(wp?.x || n.localPosMm.x, wp?.z || n.localPosMm.z, n.kind);
        n.localPosMm.y = round1((sup?.surfaceY || 0) + n.sizeMm.y * 0.5);
      }
    }
    afterStructuralMutation('⤓ 바닥 / 지지 상면 0mm 밀착 완료');
  }

  function alignSelectedAxis(axis) {
    if (!layout || selected?.type !== 'node') return;
    const ids = getActiveNodeGroupIds();
    const poses = computeNodeWorldPosesMap();
    const refPose = poses.get(selected.id);
    if (!refPose) return;

    pushUndoSnapshot();
    if (ids.length === 1) {
      // Single node: align to Z=0 equipment centerline if axis==='z'
      if (axis === 'z') {
        const n = layout.nodes.find(x => x.id === ids[0]);
        const loc = worldToParentLocal(refPose.x, refPose.y, 0, n.parentId, poses);
        n.localPosMm.z = loc.z;
        afterStructuralMutation('⫼ Z=0mm 설비 중심선 정렬 완료');
        return;
      }
      showToast('Shift+클릭으로 2개 이상의 부품을 선택한 뒤 X중심 정렬을 실행하세요.', false);
      undoStack.pop();
      updateUndoRedoButtons();
      return;
    }

    for (const id of ids) {
      if (id === selected.id) continue;
      const n = layout.nodes.find(x => x.id === id);
      const cur = poses.get(id);
      if (!n || !cur) continue;
      const wx = axis === 'x' ? refPose.x : cur.x;
      const wz = axis === 'z' ? refPose.z : cur.z;
      const loc = worldToParentLocal(wx, cur.y, wz, n.parentId, poses);
      n.localPosMm.x = loc.x;
      n.localPosMm.z = loc.z;
    }
    afterStructuralMutation(`선택된 ${ids.length}개 부품 ${axis.toUpperCase()}축 중심 일렬 정렬 완료`);
  }

  function distributeSelectedAlongX() {
    if (!layout) return;
    const ids = getActiveNodeGroupIds();
    if (ids.length < 2) {
      showToast('Shift+클릭으로 2개 이상의 스테이션을 먼저 선택하세요.', false);
      return;
    }
    const poses = computeNodeWorldPosesMap();
    const items = ids.map(id => ({ node: layout.nodes.find(n => n.id === id), pose: poses.get(id) }))
      .filter(x => x.node && x.pose)
      .sort((a, b) => a.pose.x - b.pose.x);

    if (items.length === 2) {
      const curPitch = Math.round(Math.abs(items[1].pose.x - items[0].pose.x));
      const inp = prompt('두 부품 사이의 목표 중심 간격 Pitch X (mm):', String(curPitch || 120));
      if (inp === null) return;
      const pitch = parseFloat(inp);
      if (!Number.isFinite(pitch) || pitch <= 0) return;
      pushUndoSnapshot();
      const targetX = items[0].pose.x + pitch;
      const loc = worldToParentLocal(targetX, items[1].pose.y, items[1].pose.z, items[1].node.parentId, poses);
      items[1].node.localPosMm.x = loc.x;
      afterStructuralMutation(`⇔ 두 부품 간 X 피치 ${pitch}mm 설정 완료`);
      return;
    }

    pushUndoSnapshot();
    const minX = items[0].pose.x;
    const maxX = items[items.length - 1].pose.x;
    const step = (maxX - minX) / (items.length - 1);
    for (let i = 1; i < items.length - 1; i++) {
      const targetX = minX + step * i;
      const loc = worldToParentLocal(targetX, items[i].pose.y, items[i].pose.z, items[i].node.parentId, poses);
      items[i].node.localPosMm.x = loc.x;
    }
    afterStructuralMutation(`⇔ ${items.length}개 부품 등간격 배분 완료 (피치: ${step.toFixed(1)}mm)`);
  }

  function snapSelectedUnderNozzle() {
    if (!layout || !selected || selected.type !== 'node') {
      showToast('먼저 위치를 맞출 스테이션 노드를 선택하세요.', false);
      return;
    }
    const nozzle = frame?.nodes?.find(n => n.kind === 'VacuumTool' || n.collisionRole === 'EndEffector');
    if (!nozzle) {
      showToast('현재 3D 씬에서 진공 그리퍼/노즐(EndEffector)을 찾을 수 없습니다.', false);
      return;
    }
    const n = layout.nodes.find(x => x.id === selected.id);
    if (!n || n.id === nozzle.id) return;

    pushUndoSnapshot();
    const poses = computeNodeWorldPosesMap();
    const cur = poses.get(n.id) || { y: n.localPosMm.y };
    const loc = worldToParentLocal(nozzle.worldCenterMm.x, cur.y, nozzle.worldCenterMm.z, n.parentId, poses);
    n.localPosMm.x = loc.x;
    n.localPosMm.z = loc.z;
    afterStructuralMutation(`📌 '${n.name}' 위치가 노즐 직하방 (${nozzle.worldCenterMm.x.toFixed(1)}, ${nozzle.worldCenterMm.z.toFixed(1)}mm)으로 스냅되었습니다.`);
  }

  function deleteSelectedEntities() {
    if (!layout || !selected) return;
    pushUndoSnapshot();

    if (selected.type === 'sensor') {
      layout.sensors = layout.sensors.filter(s => s.id !== selected.id);
      selected = layout.nodes[0] ? { type: 'node', id: layout.nodes[0].id } : null;
      multiSelectedNodeIds.clear();
      afterStructuralMutation('센서가 삭제되었습니다.');
      return;
    }

    const delIds = new Set(getActiveNodeGroupIds());
    const poses = computeNodeWorldPosesMap();

    // Reparent surviving children cleanly while preserving their world positions
    for (const ch of layout.nodes) {
      if (ch.parentId && delIds.has(ch.parentId) && !delIds.has(ch.id)) {
        const deletedParent = layout.nodes.find(p => p.id === ch.parentId);
        const newParentId = deletedParent && !delIds.has(deletedParent.parentId) ? (deletedParent.parentId || null) : null;
        const wp = poses.get(ch.id);
        ch.parentId = newParentId;
        if (wp) ch.localPosMm = worldToParentLocal(wp.x, wp.y, wp.z, newParentId, poses);
      }
    }
    for (const s of layout.sensors) {
      if (s.parentId && delIds.has(s.parentId)) {
        const pp = poses.get(s.parentId);
        if (pp) {
          const off = rotateXz(s.centerMm.x, s.centerMm.z, pp.yawDeg);
          s.centerMm = { x: round1(pp.x + off.x), y: round1(pp.y + s.centerMm.y), z: round1(pp.z + off.z) };
        }
        s.parentId = null;
      }
    }

    layout.nodes = layout.nodes.filter(n => !delIds.has(n.id));
    multiSelectedNodeIds.clear();
    selected = layout.nodes[0] ? { type: 'node', id: layout.nodes[0].id } : null;
    if (selected?.type === 'node') multiSelectedNodeIds.add(selected.id);
    afterStructuralMutation(`선택된 부품(${delIds.size}개)이 삭제되었습니다.`);
  }

  // ==================== Scene Tree Drag-and-Drop Reparenting (World-Preserving!) ====================
  function isDescendantOf(candidateParentId, nodeId) {
    if (!candidateParentId || !nodeId) return false;
    if (candidateParentId === nodeId) return true;
    const byId = new Map((layout?.nodes || []).map(n => [n.id, n]));
    let cur = candidateParentId;
    const guard = new Set();
    while (cur && !guard.has(cur)) {
      guard.add(cur);
      if (cur === nodeId) return true;
      cur = byId.get(cur)?.parentId;
    }
    return false;
  }

  function reparentEntityPreserveWorld(dragInfo, newParentId) {
    if (!layout || !dragInfo) return;
    const targetParent = newParentId || null;
    const poses = computeNodeWorldPosesMap();

    if (dragInfo.type === 'node') {
      const n = layout.nodes.find(x => x.id === dragInfo.id);
      if (!n || n.parentId === targetParent) return;
      if (targetParent && isDescendantOf(targetParent, n.id)) {
        showToast('자식 노드를 자신의 하위 노드로 지정할 수 없습니다 (순환 참조 방지).', false);
        return;
      }
      pushUndoSnapshot();
      const wp = poses.get(n.id) || { x: n.localPosMm.x, y: n.localPosMm.y, z: n.localPosMm.z, yawDeg: n.localYawDeg || 0 };
      const newParentPose = targetParent ? poses.get(targetParent) : { yawDeg: 0 };
      n.parentId = targetParent;
      n.localPosMm = worldToParentLocal(wp.x, wp.y, wp.z, targetParent, poses);
      n.localYawDeg = normDeg(wp.yawDeg - (newParentPose?.yawDeg || 0));
      afterStructuralMutation(`🌳 '${n.name}' 부모 변경 → ${targetParent || 'World Root'} (월드 좌표 유지)`);
      return;
    }

    if (dragInfo.type === 'sensor') {
      const s = layout.sensors.find(x => x.id === dragInfo.id);
      if (!s || (s.parentId || null) === targetParent) return;
      pushUndoSnapshot();
      let wx = s.centerMm.x, wy = s.centerMm.y, wz = s.centerMm.z;
      if (s.parentId && poses.has(s.parentId)) {
        const pp = poses.get(s.parentId);
        const off = rotateXz(s.centerMm.x, s.centerMm.z, pp.yawDeg);
        wx = pp.x + off.x;
        wy = pp.y + s.centerMm.y;
        wz = pp.z + off.z;
      }
      s.parentId = targetParent;
      s.centerMm = worldToParentLocal(wx, wy, wz, targetParent, poses);
      afterStructuralMutation(`📡 센서 '${s.name}' 부모 변경 → ${targetParent || 'World Root'} (월드 좌표 유지)`);
    }
  }

  // ==================== Parametric Layout Wizards ====================
  function executeTurntableWizard() {
    if (!layout) return;
    const cx = parseFloat(document.getElementById('wizTtCx').value) || 280;
    const cz = parseFloat(document.getElementById('wizTtCz').value) || 0;
    const div = Math.max(2, Math.min(24, parseInt(document.getElementById('wizTtDiv').value, 10) || 4));
    const dia = Math.max(60, parseFloat(document.getElementById('wizTtDia').value) || 180);
    const rad = Math.max(20, parseFloat(document.getElementById('wizTtRad').value) || 65);
    const axisSym = document.getElementById('wizTtAxis').value.trim() || 'Axis_Index';

    pushUndoSnapshot();
    const uid = Date.now().toString().slice(-4);
    const ttId = `Node_Turntable_${uid}`;

    layout.nodes.push({
      id: ttId,
      name: `${div}분할 로터리 인덱스 테이블`,
      parentId: null,
      kind: 'RotaryAxis',
      localPosMm: { x: cx, y: 6, z: cz },
      localYawDeg: 0,
      sizeMm: { x: dia, y: 12, z: dia },
      colorHex: '#0f766e',
      collisionRole: 'MovingAssembly',
      stationRole: 'None',
      linkedTeachingPosId: '',
      motion: {
        bindingType: 'ServoAxis',
        targetId: axisSym,
        axisVector: { x: 0, y: 1, z: 0 },
        scale: 1,
        zeroOffset: 0,
        hardLimitNeg: -720,
        hardLimitPos: 720,
        symmetricJawHalfSpanMm: 0
      }
    });

    const nestSize = Math.max(24, Math.min(46, Math.round((2 * Math.PI * rad) / (div * 1.9))));
    const processIdx = Math.floor(div / 2);

    for (let i = 0; i < div; i++) {
      const deg = (360 / div) * i;
      const rAng = (deg * Math.PI) / 180.0;
      const lx = round1(rad * Math.cos(rAng));
      const lz = round1(rad * Math.sin(rAng));
      const nestId = `Node_IdxNest_${uid}_${i + 1}`;
      const role = i === 0 ? 'PickLoader' : (i === processIdx ? 'ProcessStage' : 'None');

      layout.nodes.push({
        id: nestId,
        name: `인덱스 네스트 #${i + 1} (${deg.toFixed(0)}°)`,
        parentId: ttId,
        kind: 'Station',
        localPosMm: { x: lx, y: 11, z: lz },
        localYawDeg: normDeg(deg),
        sizeMm: { x: nestSize, y: 10, z: nestSize },
        colorHex: i === 0 ? '#1d4ed8' : (i === processIdx ? '#0369a1' : '#1e293b'),
        collisionRole: 'StaticFixture',
        stationRole: role,
        linkedTeachingPosId: role !== 'None' ? `Pos_Nest${i + 1}` : '',
        motion: { bindingType: 'None', targetId: '', axisVector: { x: 0, y: 0, z: 0 }, scale: 1, zeroOffset: 0, hardLimitNeg: 0, hardLimitPos: 0, symmetricJawHalfSpanMm: 0 }
      });

      if (i === 0 || i === processIdx) {
        layout.sensors.push({
          id: `Sens_Nest_${uid}_${i + 1}`,
          name: `네스트 #${i + 1} 자재감지 센서`,
          parentId: nestId,
          centerMm: { x: 0, y: 12, z: 0 },
          sizeMm: { x: nestSize, y: 14, z: nestSize },
          detectTarget: 'AnyWorkpiece',
          targetNodeId: '',
          feedbackKind: 'HandshakeSignal',
          feedbackSymbol: i === 0 ? 'HS_PartReady' : 'HS_StageBonded',
          invertLogic: false,
          enabled: true
        });
      }
    }

    selected = { type: 'node', id: ttId };
    multiSelectedNodeIds.clear();
    multiSelectedNodeIds.add(ttId);
    document.getElementById('wizardModal').classList.add('hidden');
    afterStructuralMutation(`🔄 ${div}분할 로터리 턴테이블 + 등각 네스트 ${div}개가 자동 생성되었습니다.`);
  }

  function executeGridWizard() {
    if (!layout) return;
    const x0 = parseFloat(document.getElementById('wizGrX0').value) || 60;
    const z0 = parseFloat(document.getElementById('wizGrZ0').value) || -45;
    const cols = Math.max(1, Math.min(12, parseInt(document.getElementById('wizGrCols').value, 10) || 3));
    const rows = Math.max(1, Math.min(12, parseInt(document.getElementById('wizGrRows').value, 10) || 2));
    const px = parseFloat(document.getElementById('wizGrPx').value) || 55;
    const pz = parseFloat(document.getElementById('wizGrPz').value) || 55;
    const w = Math.max(10, parseFloat(document.getElementById('wizGrW').value) || 40);
    const h = Math.max(6, parseFloat(document.getElementById('wizGrH').value) || 16);
    const d = Math.max(10, parseFloat(document.getElementById('wizGrD').value) || 40);

    pushUndoSnapshot();
    const uid = Date.now().toString().slice(-3);
    multiSelectedNodeIds.clear();
    let firstId = null;

    for (let r = 0; r < rows; r++) {
      for (let c = 0; c < cols; c++) {
        const pid = `Node_Tray_${uid}_R${r + 1}C${c + 1}`;
        if (!firstId) firstId = pid;
        layout.nodes.push({
          id: pid,
          name: `트레이 포켓 R${r + 1}-C${c + 1}`,
          parentId: null,
          kind: 'Station',
          localPosMm: { x: round1(x0 + c * px), y: round1(h * 0.5), z: round1(z0 + r * pz) },
          localYawDeg: 0,
          sizeMm: { x: w, y: h, z: d },
          colorHex: '#1e40af',
          collisionRole: 'StaticFixture',
          stationRole: (r === 0 && c === 0) ? 'PickLoader' : 'None',
          linkedTeachingPosId: `Pos_Tray_R${r + 1}C${c + 1}`,
          motion: { bindingType: 'None', targetId: '', axisVector: { x: 0, y: 0, z: 0 }, scale: 1, zeroOffset: 0, hardLimitNeg: 0, hardLimitPos: 0, symmetricJawHalfSpanMm: 0 }
        });
        multiSelectedNodeIds.add(pid);
      }
    }

    if (firstId) selected = { type: 'node', id: firstId };
    document.getElementById('wizardModal').classList.add('hidden');
    afterStructuralMutation(`🔢 ${rows}행 × ${cols}열 (총 ${rows * cols}개) 그리드 포켓이 일괄 생성되었습니다.`);
  }

  // ==================== State & WebSocket ====================
  function applyFullState(state) {
    layout = state.layout;
    telemetry = state.telemetry;
    frame = state.frame;
    catalog = state.catalog;
    settings = state.settings;
    lastKnownLayoutSignature = `${layout.layoutId}:${layout.name}`;

    document.getElementById('layoutNameInput').value = layout.name || '';
    if (settings) {
      document.getElementById('fbUrlInput').value = settings.factoryBuilderBaseUrl;
      document.getElementById('openStudioLink').href = settings.factoryBuilderBaseUrl;
      document.getElementById('chkAutoAdapt').checked = !!settings.autoAdaptOnProjectChange;
      document.getElementById('chkClosedLoopSensor').checked = !!settings.closedLoopSensorFeedback;
      document.getElementById('chkAutoAbortCollision').checked = !!settings.autoAbortOnCollision;
    }

    if (state.presets) {
      const pSel = document.getElementById('presetSelect');
      pSel.innerHTML = state.presets.map(p =>
        `<option value="${escapeHtml(p.presetId)}" ${p.presetId === layout.layoutId ? 'selected' : ''}>${escapeHtml(p.name)}</option>`
      ).join('');
    }

    if (state.savedLayouts) {
      populateSavedLayouts(state.savedLayouts);
    }

    if (!selected && layout.nodes.length) {
      const station = layout.nodes.find(n => n.stationRole === 'PickLoader') || layout.nodes[0];
      selected = { type: 'node', id: station.id };
      multiSelectedNodeIds.clear();
      multiSelectedNodeIds.add(station.id);
    }
    syncSelectionToRenderer();

    renderSceneTree();
    renderInspector();
    renderPreviewSliders();
    renderManualJogPanel();
    updateLiveTelemetryUi();
    updateUndoRedoButtons();
    renderer.updateScene(layout, frame, catalog, telemetry);
    renderer.fitAll();
  }

  function populateSavedLayouts(list) {
    const sel = document.getElementById('savedLayoutSelect');
    sel.innerHTML = `<option value="">-- 저장된 레이아웃 (${list.length}개) --</option>` +
      list.map(x => `<option value="${escapeHtml(x.fileId)}">${escapeHtml(x.fileId === layout?.layoutId ? '★ ' : '')}${escapeHtml(x.name)} [${escapeHtml(x.fileId)}]</option>`).join('');
  }

  function connectLiveWebSocket() {
    // 상대 경로로 계산해서 단독 실행(/)과 FactoryBuilder 내장(/layout3d/) 모두에서 동작
    const wsUrl = new URL('ws/live', location.href);
    wsUrl.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
    wsUrl.search = '';
    const ws = new WebSocket(wsUrl);
    ws.onmessage = async ev => {
      try {
        const msg = JSON.parse(ev.data);
        telemetry = msg.telemetry;
        const holdOptimistic =
          !!renderer?.dragMode ||
          pendingLayoutSyncCount > 0 ||
          performance.now() < optimisticFreezeUntilMs;

        if (!holdOptimistic) {
          frame = msg.frame;
        } else if (msg.frame && frame) {
          // Merge live motion/workpiece/scorecard without overwriting optimistic local node edits!
          frame.workpiece = msg.frame.workpiece;
          frame.scorecard = msg.frame.scorecard;
          frame.recentEvents = msg.frame.recentEvents;
          if (msg.frame.nodes && frame.nodes) {
            const srvMap = new Map(msg.frame.nodes.map(n => [n.id, n]));
            for (const fn of frame.nodes) {
              const sn = srvMap.get(fn.id);
              if (sn) {
                fn.motionValue = sn.motionValue;
                fn.symmetricJawCurrentSpanMm = sn.symmetricJawCurrentSpanMm;
                fn.isColliding = sn.isColliding;
                fn.isActiveSignal = sn.isActiveSignal;
              }
            }
          }
          syncLocalFramePreview();
        }
        if (msg.catalog) catalog = msg.catalog; // 서버는 카탈로그가 바뀔 때만 보낸다
        settings = msg.settings;

        const sig = `${msg.layoutId}:${msg.layoutName}`;
        if (lastKnownLayoutSignature && sig !== lastKnownLayoutSignature && !holdOptimistic) {
          lastKnownLayoutSignature = sig;
          layout = await apiJson('api/layout');
          document.getElementById('layoutNameInput').value = layout.name || '';
          validateSelectionExists();
          renderSceneTree();
          renderInspector();
          renderPreviewSliders();
          renderer.updateScene(layout, frame, catalog, telemetry);
          renderer.fitAll();
        }

        const catSig = JSON.stringify((catalog?.axes || []).map(a => `${a.id}:${a.positions?.map(p => `${p.id}=${p.target}`).join(',')}`));
        if (catSig !== lastCatalogSignature) {
          lastCatalogSignature = catSig;
          renderManualJogPanel();
        }

        updateLiveTelemetryUi();
        if (!holdOptimistic) {
          renderer.updateScene(layout, frame, catalog, telemetry);
        }
      } catch {
        // Ignore transient WS parse error
      }
    };
    ws.onclose = () => setTimeout(connectLiveWebSocket, 1200);
  }

  function updateLiveTelemetryUi() {
    const pill = document.getElementById('connPill');
    const txt = document.getElementById('connStatusText');
    if (telemetry?.connected) {
      pill.className = 'conn-pill online';
      txt.textContent = `연결됨: ${catalog?.equipmentId || 'FB'} (${telemetry.activeProjectKey || 'active'}) | Scan #${telemetry.scanCount}`;
    } else {
      pill.className = 'conn-pill offline';
      txt.textContent = 'FactoryBuilder 오프라인 (독립 CAD 프리뷰 모드)';
    }

    const pBadge = document.getElementById('packMlBadge');
    const guard = window.PackMlGuard;
    const pState = telemetry?.packMlState;
    pBadge.textContent = `운전 상태: ${pState ? (guard?.stateLabel(pState) || pState) : '연결 안 됨'} | 생산 ${telemetry?.productionCount ?? 0}개`;
    pBadge.title = `설비 운전 상태 — PackML: ${pState || '-'}`;
    const hintEl = document.getElementById('runHintText');
    if (hintEl && guard) {
      hintEl.textContent = pState
        ? `👉 ${guard.hint(pState, { estopLatched: !!telemetry?.estopLatched, alarm: telemetry?.activeAlarms?.[0] || null })}`
        : '';
    }
    pBadge.style.color = telemetry?.estopLatched || telemetry?.packMlState === 'Aborted' ? '#f87171'
      : telemetry?.packMlState === 'Execute' ? '#4ade80' : '#38bdf8';
    window.PackMlGuard?.apply(telemetry?.packMlState);

    const axBar = document.getElementById('liveAxisBar');
    const axesObj = telemetry?.axes || {};
    const axEntries = Object.values(axesObj);
    const unitBadges = (telemetry?.units || []).map(u =>
      `<span class="axis-pill" style="border-color:#475569;color:#cbd5e1;">${escapeHtml(u.unitId)}: <strong style="color:#fde047">${escapeHtml(u.activeStateId)}</strong></span>`
    ).join('');

    axBar.innerHTML = axEntries.map(ax =>
      `<span class="axis-pill ${ax.isBusy ? 'busy' : ''}">${escapeHtml(ax.id)}: <strong>${ax.actualPos.toFixed(1)}</strong></span>`
    ).join('') + unitBadges;

    const sc = frame?.scorecard;
    const banner = document.getElementById('collisionBanner');
    if (sc?.currentlyColliding) {
      banner.textContent = `⚠️ 3D 기구 물리 충돌 감지! [${(sc.activeInterferencePairs || []).join(' | ')}]`;
      banner.classList.remove('hidden');
    } else {
      banner.classList.add('hidden');
    }

    if (sc) {
      document.getElementById('scCollision').textContent = sc.collisionCount;
      document.getElementById('scAirPick').textContent = sc.airPickFaultCount;
      document.getElementById('scDrop').textContent = sc.midAirDropFaultCount;
      document.getElementById('scSafeZ').textContent = sc.safeZBreachWhileMovingCount;
      document.getElementById('scPickOk').textContent = sc.successfulPickCount;
      document.getElementById('scPlaceOk').textContent = sc.successfulPlaceCount;
    }

    if (frame?.nodes) {
      const colSet = new Set(frame.nodes.filter(n => n.isColliding).map(n => n.id));
      document.querySelectorAll('[data-tree-node]').forEach(el => {
        el.classList.toggle('colliding', colSet.has(el.dataset.treeNode));
      });
    }

    const logBox = document.getElementById('verifyEventLog');
    if (logBox && frame?.recentEvents) {
      const sig = frame.recentEvents.map(e => `${e.timestampUtc}:${e.code}`).join('|');
      if (logBox._sig !== sig) {
        logBox._sig = sig;
        logBox.innerHTML = frame.recentEvents.slice(0, 30).map(ev => {
          const t = new Date(ev.timestampUtc).toLocaleTimeString('ko-KR', { hour12: false });
          return `<div class="ev-row ${escapeHtml(ev.severity)}"><strong>[${t}] ${escapeHtml(ev.code)}</strong> — ${escapeHtml(ev.message)}</div>`;
        }).join('');
      }
    }
  }

  // ==================== Scene Tree with Drag-and-Drop Reparenting ====================
  function renderSceneTree() {
    if (!layout) return;
    const selCount = multiSelectedNodeIds.size;
    document.getElementById('nodeCountBadge').textContent =
      selCount > 1 ? `${layout.nodes.length} 노드 (${selCount}개 다중선택)` : `${layout.nodes.length} 노드`;

    const childrenByParent = new Map();
    for (const n of layout.nodes) {
      const p = n.parentId || '__root__';
      if (!childrenByParent.has(p)) childrenByParent.set(p, []);
      childrenByParent.get(p).push(n);
    }

    const ordered = [];
    const visited = new Set();
    function walk(parentId, depth) {
      const list = childrenByParent.get(parentId) || [];
      for (const item of list) {
        if (visited.has(item.id)) continue;
        visited.add(item.id);
        ordered.push({ node: item, depth });
        walk(item.id, depth + 1);
      }
    }
    walk('__root__', 0);
    for (const n of layout.nodes) {
      if (!visited.has(n.id)) ordered.push({ node: n, depth: 0 });
    }

    const treeEl = document.getElementById('sceneTreeList');
    treeEl.innerHTML = ordered.map(({ node, depth }) => {
      const isPrimary = selected?.type === 'node' && selected?.id === node.id;
      const isMulti = !isPrimary && multiSelectedNodeIds.has(node.id);
      const indent = depth > 0 ? `${'&nbsp;&nbsp;'.repeat(depth - 1)}└─ ` : '';
      const bindTag = node.motion?.targetId ? node.motion.targetId : node.kind;
      const yawTag = node.localYawDeg ? ` <span style="color:#fcd34d;font-size:10px;">${node.localYawDeg}°</span>` : '';
      return `
        <div class="tree-item ${isPrimary ? 'selected' : ''} ${isMulti ? 'multi-selected' : ''}" draggable="true" data-tree-node="${escapeHtml(node.id)}">
          <span style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">${indent}${escapeHtml(node.name)}${yawTag}</span>
          <span class="tree-badge mono">${escapeHtml(bindTag)}</span>
        </div>
      `;
    }).join('');

    treeEl.querySelectorAll('[data-tree-node]').forEach(el => {
      const nodeId = el.dataset.treeNode;
      el.addEventListener('click', e => {
        handleSelectEntity({ type: 'node', id: nodeId }, e.shiftKey);
        renderer.render();
      });

      el.addEventListener('dragstart', e => {
        e.dataTransfer.setData('application/json', JSON.stringify({ type: 'node', id: nodeId }));
        e.dataTransfer.effectAllowed = 'move';
      });
      el.addEventListener('dragover', e => {
        e.preventDefault();
        el.classList.add('reparent-over');
      });
      el.addEventListener('dragleave', () => el.classList.remove('reparent-over'));
      el.addEventListener('drop', e => {
        e.preventDefault();
        el.classList.remove('reparent-over');
        try {
          const payload = JSON.parse(e.dataTransfer.getData('application/json'));
          reparentEntityPreserveWorld(payload, nodeId);
        } catch { /* ignore */ }
      });
    });

    const sTree = document.getElementById('sensorTreeList');
    sTree.innerHTML = (layout.sensors || []).map(s => {
      const isSel = selected?.type === 'sensor' && selected?.id === s.id;
      const pTag = s.parentId ? `🔗${s.parentId.replace('Node_', '')}` : s.feedbackSymbol;
      return `
        <div class="tree-item ${isSel ? 'selected' : ''}" draggable="true" data-tree-sensor="${escapeHtml(s.id)}">
          <span style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">📡 ${escapeHtml(s.name)}</span>
          <span class="tree-badge mono">${escapeHtml(pTag)}</span>
        </div>
      `;
    }).join('');

    sTree.querySelectorAll('[data-tree-sensor]').forEach(el => {
      const sId = el.dataset.treeSensor;
      el.addEventListener('click', () => {
        handleSelectEntity({ type: 'sensor', id: sId }, false);
        renderer.render();
      });
      el.addEventListener('dragstart', e => {
        e.dataTransfer.setData('application/json', JSON.stringify({ type: 'sensor', id: sId }));
        e.dataTransfer.effectAllowed = 'move';
      });
    });

    // Root unparent drop zone
    const rootDrop = document.getElementById('treeRootDropZone');
    if (rootDrop && !rootDrop._bound) {
      rootDrop._bound = true;
      rootDrop.addEventListener('dragover', e => { e.preventDefault(); rootDrop.classList.add('reparent-over'); });
      rootDrop.addEventListener('dragleave', () => rootDrop.classList.remove('reparent-over'));
      rootDrop.addEventListener('drop', e => {
        e.preventDefault();
        rootDrop.classList.remove('reparent-over');
        try {
          const payload = JSON.parse(e.dataTransfer.getData('application/json'));
          reparentEntityPreserveWorld(payload, null);
        } catch { /* ignore */ }
      });
    }
  }

  // ==================== Property Inspector ====================
  const inspectorOpenSections = new Set();

  function renderInspector() {
    const box = document.getElementById('inspectorContainer');
    if (!layout || !selected) return;

    if (selected.type === 'sensor') {
      const s = layout.sensors.find(x => x.id === selected.id);
      if (!s) return;
      const parentOpts = `<option value="">(World Root 절대좌표)</option>` +
        layout.nodes.map(p =>
          `<option value="${escapeHtml(p.id)}" ${p.id === s.parentId ? 'selected' : ''}>${escapeHtml(p.name)} (${escapeHtml(p.id)})</option>`
        ).join('');

      const hsOpts = (catalog?.handshakeSignals || ['HS_PartReady', 'HS_StageEmpty', 'HS_StageBonded'])
        .map(h => `<option value="${escapeHtml(h)}"></option>`).join('');
      const diOpts = (catalog?.digitalInputs || ['DI_InTrayPartExist'])
        .map(d => `<option value="${escapeHtml(d)}"></option>`).join('');

      box.innerHTML = `
        <div class="section-title">
          <span>📡 가상 광센서 편집 (${escapeHtml(s.id)})</span>
          <button id="btnDeleteSelected" class="btn btn-xs btn-danger">삭제</button>
        </div>
        <div style="display:flex;flex-direction:column;gap:7px;">
          <div>
            <label class="field-lbl">센서 이름</label>
            <input id="sName" type="text" value="${escapeHtml(s.name)}" />
          </div>
          <div>
            <label class="field-lbl">종속 부모 노드 (스테이션 이동/회전 시 자동 추종)</label>
            <select id="sParent">${parentOpts}</select>
          </div>
          <div>
            <label class="field-lbl">${s.parentId ? '부모 기준 로컬 오프셋 [ΔX, ΔY, ΔZ] (mm)' : '월드 중심 좌표 [X, Y(높이), Z(전후)] (mm)'}</label>
            <div class="form-grid-3">
              <input id="sCx" type="number" step="1" value="${s.centerMm.x}" />
              <input id="sCy" type="number" step="1" value="${s.centerMm.y}" />
              <input id="sCz" type="number" step="1" value="${s.centerMm.z}" />
            </div>
          </div>
          <div>
            <label class="field-lbl">감지 볼륨 크기 [W, H, D] (mm)</label>
            <div class="form-grid-3">
              <input id="sSx" type="number" step="1" value="${s.sizeMm.x}" />
              <input id="sSy" type="number" step="1" value="${s.sizeMm.y}" />
              <input id="sSz" type="number" step="1" value="${s.sizeMm.z}" />
            </div>
          </div>
          <div class="form-grid-2">
            <div>
              <label class="field-lbl">감지 대상</label>
              <select id="sDetect">
                <option value="AnyWorkpiece" ${s.detectTarget === 'AnyWorkpiece' ? 'selected' : ''}>3D 워크피스(자재)</option>
                <option value="AnyMovingTool" ${s.detectTarget === 'AnyMovingTool' ? 'selected' : ''}>이동 헤드/툴</option>
                <option value="SpecificNode" ${s.detectTarget === 'SpecificNode' ? 'selected' : ''}>특정 기구 노드</option>
              </select>
            </div>
            <div>
              <label class="field-lbl">피드백 종류</label>
              <select id="sFbKind">
                <option value="HandshakeSignal" ${s.feedbackKind === 'HandshakeSignal' ? 'selected' : ''}>Handshake 신호</option>
                <option value="IoForceDi" ${s.feedbackKind === 'IoForceDi' ? 'selected' : ''}>DI 입력 접점 Force</option>
              </select>
            </div>
          </div>
          <div>
            <label class="field-lbl">FactoryBuilder 피드백 심볼 ID</label>
            <input id="sFbSym" list="sensorSymList" class="mono" type="text" value="${escapeHtml(s.feedbackSymbol)}" />
            <datalist id="sensorSymList">${hsOpts}${diOpts}</datalist>
          </div>
        </div>
      `;

      document.getElementById('sParent').addEventListener('change', e => {
        reparentEntityPreserveWorld({ type: 'sensor', id: s.id }, e.target.value || null);
      });

      const bindS = () => {
        s.name = document.getElementById('sName').value;
        s.centerMm.x = parseFloat(document.getElementById('sCx').value) || 0;
        s.centerMm.y = parseFloat(document.getElementById('sCy').value) || 0;
        s.centerMm.z = parseFloat(document.getElementById('sCz').value) || 0;
        s.sizeMm.x = Math.max(4, parseFloat(document.getElementById('sSx').value) || 20);
        s.sizeMm.y = Math.max(4, parseFloat(document.getElementById('sSy').value) || 20);
        s.sizeMm.z = Math.max(4, parseFloat(document.getElementById('sSz').value) || 20);
        s.detectTarget = document.getElementById('sDetect').value;
        s.feedbackKind = document.getElementById('sFbKind').value;
        s.feedbackSymbol = document.getElementById('sFbSym').value.trim();
        syncLocalFramePreview();
        renderSceneTree();
        schedulePushLayout();
      };
      box.querySelectorAll('input, #sDetect, #sFbKind').forEach(el => el.addEventListener('input', bindS));
      document.getElementById('btnDeleteSelected').addEventListener('click', deleteSelectedEntities);
      return;
    }

    const n = layout.nodes.find(x => x.id === selected.id);
    if (!n) return;

    const poses = computeNodeWorldPosesMap();
    const wp = poses.get(n.id) || { x: n.localPosMm.x, y: n.localPosMm.y, z: n.localPosMm.z, yawDeg: n.localYawDeg || 0 };

    const kinds = ['BaseFrame', 'GantryFrame', 'Station', 'Conveyor', 'LinearAxis', 'RotaryAxis', 'PneumaticCylinder', 'VacuumTool', 'VisionCamera'];
    const colRoles = ['None', 'StaticFixture', 'MovingAssembly', 'ClampJaw', 'EndEffector'];
    const stRoles = ['None', 'PickLoader', 'VisionAlign', 'ProcessStage', 'UnloadBuffer'];
    const bindTypes = ['None', 'ServoAxis', 'CylinderStroke', 'VacuumState', 'DigitalOutput', 'HandshakeSignal'];

    const parentOpts = `<option value="">(World Root 기준)</option>` +
      layout.nodes.filter(p => p.id !== n.id && !isDescendantOf(p.id, n.id)).map(p =>
        `<option value="${escapeHtml(p.id)}" ${p.id === n.parentId ? 'selected' : ''}>${escapeHtml(p.name)} (${escapeHtml(p.id)})</option>`
      ).join('');

    const allSyms = [
      ...(catalog?.axes || []).map(a => a.id),
      ...(catalog?.cylinders || []),
      ...(catalog?.vacuums || []),
      ...(catalog?.digitalOutputs || []),
      ...(catalog?.handshakeSignals || []),
      'Axis_X', 'Axis_Y', 'Axis_Z', 'Axis_Theta', 'Axis_Index', 'Cyl_StageClamp', 'Vac_HeadNozzle', 'DO_VisionTrigger'
    ];
    const uniqueSyms = [...new Set(allSyms)];

    const kindLabels = {
      BaseFrame: '베이스 프레임', GantryFrame: '갠트리 프레임', Station: '공정 스테이션', Conveyor: '컨베이어',
      LinearAxis: '직교 서보축', RotaryAxis: '회전축/턴테이블', PneumaticCylinder: '공압 실린더',
      VacuumTool: '진공 그리퍼', VisionCamera: '비전 카메라'
    };
    const colRoleLabels = { None: '충돌 판정 안 함', StaticFixture: '고정 구조물', MovingAssembly: '이동 기구', ClampJaw: '클램프 조', EndEffector: '툴 끝단(노즐 등)' };
    const stRoleLabels = { None: '없음', PickLoader: '자재 공급(픽업)', VisionAlign: '비전 정렬', ProcessStage: '공정 스테이지', UnloadBuffer: '배출 버퍼' };
    const bindLabels = { None: '연동 안 함', ServoAxis: '서보축 위치', CylinderStroke: '실린더 스트로크', VacuumState: '진공 상태', DigitalOutput: '디지털 출력(DO)', HandshakeSignal: '핸드셰이크 신호' };
    const opt = (list, labels, cur) => list.map(v => `<option value="${v}" ${v === cur ? 'selected' : ''}>${labels[v] || v}</option>`).join('');
    const hasBinding = n.motion.bindingType && n.motion.bindingType !== 'None';

    box.innerHTML = `
      <div class="section-title">
        <span>🔩 ${escapeHtml(n.name)} <span style="color:#94a3b8;font-weight:400;font-size:11px;">${escapeHtml(kindLabels[n.kind] || n.kind)}</span></span>
        <button id="btnDeleteSelected" class="btn btn-xs btn-danger">삭제</button>
      </div>
      <div style="font-size:10.5px;color:#7dd3fc;margin-bottom:6px;" class="mono">
        월드 중심: [${wp.x.toFixed(1)}, ${wp.y.toFixed(1)}, ${wp.z.toFixed(1)} mm] · 월드 회전: ${wp.yawDeg.toFixed(0)}°
      </div>
      <div style="display:flex;flex-direction:column;gap:7px;">
        <div>
          <label class="field-lbl">이름</label>
          <input id="nName" type="text" value="${escapeHtml(n.name)}" />
        </div>

        <div>
          <label class="field-lbl">위치 [X 좌우, Y 높이, Z 전후] (mm)${n.parentId ? ' — 부모 기준' : ''}</label>
          <div class="form-grid-3">
            <input id="nPx" type="number" step="1" value="${n.localPosMm.x}" title="X (좌우)" />
            <input id="nPy" type="number" step="1" value="${n.localPosMm.y}" title="Y (높이)" />
            <input id="nPz" type="number" step="1" value="${n.localPosMm.z}" title="Z (전후)" />
          </div>
        </div>

        <div>
          <label class="field-lbl">회전 (°)</label>
          <div style="display:grid;grid-template-columns:1.4fr repeat(4,1fr);gap:3px;">
            <input id="nYaw" type="number" step="15" value="${n.localYawDeg || 0}" />
            <button class="btn btn-xs" data-qyaw="0">0°</button>
            <button class="btn btn-xs" data-qyaw="90">90°</button>
            <button class="btn btn-xs" data-qyaw="180">180°</button>
            <button class="btn btn-xs" data-qyaw="270">270°</button>
          </div>
        </div>

        <div>
          <label class="field-lbl">크기 [가로 W, 높이 H, 깊이 D] (mm)</label>
          <div class="form-grid-3">
            <input id="nSx" type="number" step="1" value="${n.sizeMm.x}" title="가로 W" />
            <input id="nSy" type="number" step="1" value="${n.sizeMm.y}" title="높이 H" />
            <input id="nSz" type="number" step="1" value="${n.sizeMm.z}" title="깊이 D" />
          </div>
        </div>

        <details class="insp-advanced" data-insp-section="fb" ${inspectorOpenSections.has('fb') || hasBinding ? 'open' : ''}>
          <summary>🔗 FactoryBuilder 연동 ${hasBinding ? `· ${escapeHtml(bindLabels[n.motion.bindingType] || n.motion.bindingType)}` : ''}${n.linkedTeachingPosId ? ` · 🎯${escapeHtml(n.linkedTeachingPosId)}` : ''}</summary>
          <div style="display:flex;flex-direction:column;gap:7px;">
            <div class="form-grid-2">
              <div>
                <label class="field-lbl">움직임 연동</label>
                <select id="nBindType">${opt(bindTypes, bindLabels, n.motion.bindingType)}</select>
              </div>
              <div>
                <label class="field-lbl">대상 심볼 (축/실린더/진공)</label>
                <input id="nBindTarget" list="fbSymbolDatalist" class="mono" type="text" value="${escapeHtml(n.motion.targetId || '')}" />
                <datalist id="fbSymbolDatalist">
                  ${uniqueSyms.map(s => `<option value="${escapeHtml(s)}"></option>`).join('')}
                </datalist>
              </div>
            </div>
            <div class="form-grid-2">
              <div>
                <label class="field-lbl">스테이션 역할</label>
                <select id="nStRole">${opt(stRoles, stRoleLabels, n.stationRole)}</select>
              </div>
              <div>
                <label class="field-lbl">연결된 티칭 포지션</label>
                <input id="nTeachId" class="mono" type="text" placeholder="예: Pos_PickTray" value="${escapeHtml(n.linkedTeachingPosId || '')}" />
              </div>
            </div>
          </div>
        </details>

        <details class="insp-advanced" data-insp-section="adv" ${inspectorOpenSections.has('adv') ? 'open' : ''}>
          <summary>⚙ 고급 설정</summary>
          <div style="display:flex;flex-direction:column;gap:7px;">
            <div class="form-grid-2">
              <div>
                <label class="field-lbl">부품 종류</label>
                <select id="nKind">${opt(kinds, kindLabels, n.kind)}</select>
              </div>
              <div>
                <label class="field-lbl">충돌 판정</label>
                <select id="nColRole">${opt(colRoles, colRoleLabels, n.collisionRole)}</select>
              </div>
            </div>
            <div>
              <label class="field-lbl">부모 부품 (변경해도 현재 위치는 유지)</label>
              <select id="nParent">${parentOpts}</select>
            </div>
            <div>
              <label class="field-lbl">구동 방향 벡터 [Vx, Vy, Vz] · 배율</label>
              <div style="display:grid;grid-template-columns:1fr 1fr 1fr 1fr;gap:4px;">
                <input id="nVx" type="number" step="0.1" value="${n.motion.axisVector.x}" title="Vx" />
                <input id="nVy" type="number" step="0.1" value="${n.motion.axisVector.y}" title="Vy" />
                <input id="nVz" type="number" step="0.1" value="${n.motion.axisVector.z}" title="Vz" />
                <input id="nScale" type="number" step="0.1" value="${n.motion.scale}" title="Scale" />
              </div>
            </div>
            <div class="form-grid-2">
              <div>
                <label class="field-lbl">이동 한계 [− ~ +]</label>
                <div class="form-grid-2">
                  <input id="nLimNeg" type="number" value="${n.motion.hardLimitNeg}" />
                  <input id="nLimPos" type="number" value="${n.motion.hardLimitPos}" />
                </div>
              </div>
              <div>
                <label class="field-lbl">클램프 반폭 (mm)</label>
                <input id="nJawSpan" type="number" step="1" value="${n.motion.symmetricJawHalfSpanMm || 0}" />
              </div>
            </div>
            <div>
              <label class="field-lbl">표시 색상</label>
              <input id="nColor" class="mono" type="text" value="${escapeHtml(n.colorHex || '#334155')}" />
            </div>
          </div>
        </details>
      </div>
    `;

    // 접기 상태는 다른 부품을 선택해도 유지
    box.querySelectorAll('details[data-insp-section]').forEach(d => d.addEventListener('toggle', () => {
      if (d.open) inspectorOpenSections.add(d.dataset.inspSection);
      else inspectorOpenSections.delete(d.dataset.inspSection);
    }));

    document.getElementById('nParent').addEventListener('change', e => {
      reparentEntityPreserveWorld({ type: 'node', id: n.id }, e.target.value || null);
    });

    box.querySelectorAll('[data-qyaw]').forEach(btn => {
      btn.addEventListener('click', () => {
        pushUndoSnapshot();
        n.localYawDeg = parseFloat(btn.dataset.qyaw) || 0;
        afterStructuralMutation();
      });
    });

    const applyEdit = () => {
      n.name = document.getElementById('nName').value;
      n.kind = document.getElementById('nKind').value;
      n.localPosMm.x = parseFloat(document.getElementById('nPx').value) || 0;
      n.localPosMm.y = parseFloat(document.getElementById('nPy').value) || 0;
      n.localPosMm.z = parseFloat(document.getElementById('nPz').value) || 0;
      n.localYawDeg = normDeg(parseFloat(document.getElementById('nYaw').value) || 0);
      n.sizeMm.x = Math.max(4, parseFloat(document.getElementById('nSx').value) || 20);
      n.sizeMm.y = Math.max(4, parseFloat(document.getElementById('nSy').value) || 10);
      n.sizeMm.z = Math.max(4, parseFloat(document.getElementById('nSz').value) || 20);
      n.collisionRole = document.getElementById('nColRole').value;
      n.stationRole = document.getElementById('nStRole').value;
      n.linkedTeachingPosId = document.getElementById('nTeachId').value.trim();
      n.colorHex = document.getElementById('nColor').value.trim() || '#334155';

      n.motion.bindingType = document.getElementById('nBindType').value;
      n.motion.targetId = document.getElementById('nBindTarget').value.trim();
      n.motion.axisVector.x = parseFloat(document.getElementById('nVx').value) || 0;
      n.motion.axisVector.y = parseFloat(document.getElementById('nVy').value) || 0;
      n.motion.axisVector.z = parseFloat(document.getElementById('nVz').value) || 0;
      n.motion.scale = parseFloat(document.getElementById('nScale').value) || 1;
      n.motion.hardLimitNeg = parseFloat(document.getElementById('nLimNeg').value) || -20;
      n.motion.hardLimitPos = parseFloat(document.getElementById('nLimPos').value) || 450;
      n.motion.symmetricJawHalfSpanMm = parseFloat(document.getElementById('nJawSpan').value) || 0;

      syncLocalFramePreview();
      renderSceneTree();
      renderPreviewSliders();
      schedulePushLayout();
    };

    box.querySelectorAll('input, #nKind, #nColRole, #nStRole, #nBindType').forEach(el => {
      el.addEventListener('change', () => pushUndoSnapshot(), { once: false });
      el.addEventListener('input', applyEdit);
    });
    document.getElementById('btnDeleteSelected').addEventListener('click', deleteSelectedEntities);
  }

  function renderPreviewSliders() {
    const box = document.getElementById('previewSlidersBox');
    if (!box || !layout) return;

    const boundNodes = layout.nodes.filter(n => n.motion?.bindingType && n.motion.bindingType !== 'None' && n.motion.targetId);
    const seen = new Set();
    const sliders = [];

    for (const n of boundNodes) {
      const sym = n.motion.targetId;
      if (seen.has(sym)) continue;
      seen.add(sym);

      let min = n.motion.hardLimitNeg, max = n.motion.hardLimitPos, step = 1, init = 0;
      if (n.motion.bindingType === 'CylinderStroke' || n.motion.bindingType === 'VacuumState' || n.motion.bindingType === 'DigitalOutput') {
        min = 0; max = 1; step = 0.05; init = 0;
      }
      sliders.push({ sym, name: n.name, min, max, step, init });
    }

    box.innerHTML = sliders.map(s => `
      <div style="display:grid;grid-template-columns:115px 1fr 48px;gap:6px;align-items:center;">
        <span class="mono" style="font-size:11px;overflow:hidden;text-overflow:ellipsis;">${escapeHtml(s.sym)}</span>
        <input type="range" min="${s.min}" max="${s.max}" step="${s.step}" value="${s.init}" data-prev-sym="${escapeHtml(s.sym)}" />
        <span class="mono" style="font-size:11px;text-align:right;" id="prevVal_${escapeHtml(s.sym)}">${s.init}</span>
      </div>
    `).join('');

    box.querySelectorAll('[data-prev-sym]').forEach(rng => {
      rng.addEventListener('input', () => {
        const val = parseFloat(rng.value) || 0;
        const lbl = document.getElementById(`prevVal_${rng.dataset.prevSym}`);
        if (lbl) lbl.textContent = val.toFixed(1);
        apiJson('api/verification/preview-override', 'POST', { symbolId: rng.dataset.prevSym, value: val });
      });
    });
  }

  function renderManualJogPanel() {
    const box = document.getElementById('manualJogBox');
    if (!box) return;
    if (!catalog?.axes?.length) {
      box.innerHTML = '<div style="color:#94a3b8;">FactoryBuilder 연결 시 활성 설비의 축 티칭 조그 및 액추에이터 버튼이 표시됩니다.</div>';
      return;
    }

    const axHtml = catalog.axes.map(ax => `
      <div style="background:#0b1120;padding:6px;border-radius:4px;border:1px solid #26354d;">
        <div class="mono" style="font-weight:700;font-size:11px;margin-bottom:4px;color:#7dd3fc;">${escapeHtml(ax.id)} (${escapeHtml(ax.name)})</div>
        <div style="display:flex;gap:4px;flex-wrap:wrap;">
          ${(ax.positions || []).map(p =>
            `<button class="btn btn-xs" data-jog-ax="${escapeHtml(ax.id)}" data-jog-pos="${escapeHtml(p.id)}">${escapeHtml(p.id)} (${p.target})</button>`
          ).join('')}
        </div>
      </div>
    `).join('');

    const cylHtml = (catalog.cylinders || []).map(c => `
      <div style="display:flex;justify-content:space-between;align-items:center;background:#0b1120;padding:5px 7px;border-radius:4px;">
        <span class="mono" style="font-size:11px;">${escapeHtml(c)}</span>
        <div style="display:flex;gap:4px;">
          <button class="btn btn-xs" data-cmd-kind="Cylinder" data-cmd-t="${escapeHtml(c)}" data-cmd-a="Fwd">전진</button>
          <button class="btn btn-xs" data-cmd-kind="Cylinder" data-cmd-t="${escapeHtml(c)}" data-cmd-a="Bwd">후진</button>
        </div>
      </div>
    `).join('');

    const vacHtml = (catalog.vacuums || []).map(v => `
      <div style="display:flex;justify-content:space-between;align-items:center;background:#0b1120;padding:5px 7px;border-radius:4px;">
        <span class="mono" style="font-size:11px;">${escapeHtml(v)}</span>
        <div style="display:flex;gap:4px;">
          <button class="btn btn-xs btn-success" data-cmd-kind="Vacuum" data-cmd-t="${escapeHtml(v)}" data-cmd-a="Suction">흡착</button>
          <button class="btn btn-xs" data-cmd-kind="Vacuum" data-cmd-t="${escapeHtml(v)}" data-cmd-a="Release">파기</button>
        </div>
      </div>
    `).join('');

    box.innerHTML = axHtml + cylHtml + vacHtml;

    box.querySelectorAll('[data-jog-ax]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await apiJson('api/bridge/command/manual', 'POST', {
          kind: 'AxisMoveNamed',
          target: btn.dataset.jogAx,
          argument: btn.dataset.jogPos
        });
        showToast(res.message, res.accepted);
      });
    });

    box.querySelectorAll('[data-cmd-kind]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await apiJson('api/bridge/command/manual', 'POST', {
          kind: btn.dataset.cmdKind,
          target: btn.dataset.cmdT,
          argument: btn.dataset.cmdA
        });
        showToast(res.message, res.accepted);
      });
    });
  }

  // ==================== CAD Keyboard Shortcuts ====================
  function bindKeyboardShortcuts() {
    window.addEventListener('keydown', e => {
      const tag = document.activeElement?.tagName;
      const inInput = tag === 'INPUT' || tag === 'SELECT' || tag === 'TEXTAREA';

      if (e.key === 'Escape') {
        if (activeGhost) { cancelGhostMode(); e.preventDefault(); return; }
        const modal = document.getElementById('wizardModal');
        if (modal && !modal.classList.contains('hidden')) { modal.classList.add('hidden'); return; }
      }

      if (inInput) return;

      const ctrl = e.ctrlKey || e.metaKey;
      if (ctrl && e.key.toLowerCase() === 'z' && !e.shiftKey) {
        e.preventDefault();
        performUndo();
        return;
      }
      if ((ctrl && e.key.toLowerCase() === 'y') || (ctrl && e.shiftKey && e.key.toLowerCase() === 'z')) {
        e.preventDefault();
        performRedo();
        return;
      }
      if (ctrl && e.key.toLowerCase() === 'd') {
        e.preventDefault();
        duplicateSelected();
        return;
      }

      if (!ctrl && e.key.toLowerCase() === 'r') {
        e.preventDefault();
        rotateSelected90(e.shiftKey ? -1 : 1);
        return;
      }
      if (!ctrl && e.key.toLowerCase() === 'g') {
        e.preventDefault();
        dropSelectedToSurface();
        return;
      }
      if (!ctrl && e.key.toLowerCase() === 'f') {
        e.preventDefault();
        renderer?.focusOnSelection();
        return;
      }
      if (!ctrl && (e.key.toLowerCase() === 'h' || e.key === 'Home')) {
        e.preventDefault();
        renderer?.fitAll();
        return;
      }
      if (e.key === 'Delete' || e.key === 'Backspace') {
        e.preventDefault();
        deleteSelectedEntities();
        return;
      }

      // 1mm / 10mm Precision Arrow Key Nudge
      const step = e.shiftKey ? 10 : 1;
      if (e.key === 'ArrowLeft') { e.preventDefault(); pushUndoSnapshot(); applyWorldTranslationToSelection({ dx: -step, dy: 0, dz: 0 }); maybeScheduleLiveTeachingSync(); }
      else if (e.key === 'ArrowRight') { e.preventDefault(); pushUndoSnapshot(); applyWorldTranslationToSelection({ dx: step, dy: 0, dz: 0 }); maybeScheduleLiveTeachingSync(); }
      else if (e.key === 'ArrowUp') { e.preventDefault(); pushUndoSnapshot(); applyWorldTranslationToSelection({ dx: 0, dy: 0, dz: -step }); maybeScheduleLiveTeachingSync(); }
      else if (e.key === 'ArrowDown') { e.preventDefault(); pushUndoSnapshot(); applyWorldTranslationToSelection({ dx: 0, dy: 0, dz: step }); maybeScheduleLiveTeachingSync(); }
      else if (e.key === 'PageUp') { e.preventDefault(); pushUndoSnapshot(); applyWorldTranslationToSelection({ dx: 0, dy: step, dz: 0 }); }
      else if (e.key === 'PageDown') { e.preventDefault(); pushUndoSnapshot(); applyWorldTranslationToSelection({ dx: 0, dy: -step, dz: 0 }); }
    });
  }

  // ==================== UI Control Bindings ====================
  function bindUiControls() {
    bindToolbarMenus();
    // Bridge Controls
    document.getElementById('btnConnectFb').addEventListener('click', async () => {
      const url = document.getElementById('fbUrlInput').value.trim();
      const res = await apiJson('api/bridge/settings', 'POST', {
        factoryBuilderBaseUrl: url,
        autoAdaptOnProjectChange: document.getElementById('chkAutoAdapt').checked,
        closedLoopSensorFeedback: document.getElementById('chkClosedLoopSensor').checked,
        autoAbortOnCollision: document.getElementById('chkAutoAbortCollision').checked
      });
      document.getElementById('openStudioLink').href = url;
      showToast(res.message, res.accepted);
    });

    const pushHilFlags = async () => {
      const res = await apiJson('api/bridge/settings', 'POST', {
        factoryBuilderBaseUrl: document.getElementById('fbUrlInput').value.trim(),
        autoAdaptOnProjectChange: document.getElementById('chkAutoAdapt').checked,
        closedLoopSensorFeedback: document.getElementById('chkClosedLoopSensor').checked,
        autoAbortOnCollision: document.getElementById('chkAutoAbortCollision').checked
      });
      showToast(res.message, res.accepted);
    };
    document.getElementById('chkAutoAdapt').addEventListener('change', pushHilFlags);
    document.getElementById('chkClosedLoopSensor').addEventListener('change', pushHilFlags);
    document.getElementById('chkAutoAbortCollision').addEventListener('change', pushHilFlags);

    document.getElementById('btnPullFromFb').addEventListener('click', async () => {
      pushUndoSnapshot();
      const res = await apiJson('api/bridge/pull-project', 'POST', { forceSynthesize: true });
      if (res.accepted && res.layout) {
        layout = res.layout;
        lastKnownLayoutSignature = `${layout.layoutId}:${layout.name}`;
        document.getElementById('layoutNameInput').value = layout.name || '';
        validateSelectionExists();
        syncLocalFramePreview();
        renderer?.fitAll();
        renderSceneTree();
        renderInspector();
        renderPreviewSliders();
      }
      showToast(res.message, res.accepted);
    });

    document.getElementById('btnSyncToFb').addEventListener('click', async () => {
      const res = await apiJson('api/bridge/sync-to-fb', 'POST', {
        deployAsNewProject: false,
        rebuildSequence: false,
        layout
      });
      if (res.savedLayouts) populateSavedLayouts(res.savedLayouts);
      showToast(res.message, res.accepted);
    });

    document.getElementById('btnDeployNewToFb').addEventListener('click', async () => {
      const defaultId = layout?.targetEquipmentId || 'Custom3DEquip_01';
      const eqId = prompt('FactoryBuilder에 새로 생성할 설비 ID (영문/숫자):', defaultId);
      if (!eqId) return;
      const eqName = prompt('새 설비 프로젝트 이름:', layout?.name || '3D 레이아웃 검증 설비');
      if (!eqName) return;

      const res = await apiJson('api/bridge/sync-to-fb', 'POST', {
        deployAsNewProject: true,
        rebuildSequence: true,
        newSlug: eqId.toLowerCase(),
        newEquipmentId: eqId,
        newName: eqName,
        layout
      });
      if (res.savedLayouts) populateSavedLayouts(res.savedLayouts);
      showToast(res.message, res.accepted);
    });

    // Presets & File Save/Open
    document.getElementById('btnLoadPreset').addEventListener('click', async () => {
      pushUndoSnapshot();
      const presetId = document.getElementById('presetSelect').value;
      const res = await apiJson('api/layouts/preset', 'POST', { presetId });
      if (res.accepted && res.layout) {
        layout = res.layout;
        lastKnownLayoutSignature = `${layout.layoutId}:${layout.name}`;
        document.getElementById('layoutNameInput').value = layout.name || '';
        selected = layout.nodes[0] ? { type: 'node', id: layout.nodes[0].id } : null;
        multiSelectedNodeIds.clear();
        if (selected) multiSelectedNodeIds.add(selected.id);
        syncSelectionToRenderer();
        syncLocalFramePreview();
        renderer?.fitAll();
        renderSceneTree();
        renderInspector();
        renderPreviewSliders();
      }
      showToast(res.message, res.accepted);
    });

    document.getElementById('btnSaveLayout').addEventListener('click', async () => {
      if (!layout) return;
      layout.name = document.getElementById('layoutNameInput').value.trim() || layout.name;
      const fileId = prompt('저장할 3D 레이아웃 파일 ID:', layout.layoutId || 'custom-layout-01');
      if (!fileId) return;
      const res = await apiJson('api/layouts/save', 'POST', { fileId, layout });
      if (res.savedLayouts) populateSavedLayouts(res.savedLayouts);
      showToast(res.message, res.accepted);
    });

    document.getElementById('btnOpenSavedLayout').addEventListener('click', async () => {
      const fileId = document.getElementById('savedLayoutSelect').value;
      if (!fileId) return;
      pushUndoSnapshot();
      const res = await apiJson('api/layouts/open', 'POST', { fileId });
      if (res.accepted && res.layout) {
        layout = res.layout;
        lastKnownLayoutSignature = `${layout.layoutId}:${layout.name}`;
        document.getElementById('layoutNameInput').value = layout.name;
        validateSelectionExists();
        syncLocalFramePreview();
        renderer?.fitAll();
        renderSceneTree();
        renderInspector();
        renderPreviewSliders();
      }
      showToast(res.message, res.accepted);
    });

    document.getElementById('layoutNameInput').addEventListener('change', e => {
      if (!layout) return;
      layout.name = e.target.value.trim() || layout.name;
      schedulePushLayout();
    });

    // Ghost Placement Palette: Single Components, Sensor & Composite Macros
    document.querySelectorAll('[data-add-kind]').forEach(btn => {
      btn.addEventListener('click', () => {
        const kind = btn.dataset.addKind;
        const d = COMPONENT_DEFAULTS[kind] || COMPONENT_DEFAULTS.Station;
        armGhostMode({
          key: `single:${kind}`,
          mode: 'single',
          kind,
          label: d.label,
          sizeMm: d.size,
          colorHex: d.color,
          buttonEl: btn
        });
      });
    });

    document.getElementById('btnAddSensor').addEventListener('click', e => {
      const d = COMPONENT_DEFAULTS.Sensor;
      armGhostMode({
        key: 'sensor',
        mode: 'sensor',
        kind: 'Sensor',
        label: d.label,
        sizeMm: d.size,
        colorHex: d.color,
        buttonEl: e.currentTarget
      });
    });

    document.querySelectorAll('[data-macro]').forEach(btn => {
      btn.addEventListener('click', () => {
        const macroId = btn.dataset.macro;
        const m = MACRO_SPECS[macroId];
        if (!m) return;
        armGhostMode({
          key: `macro:${macroId}`,
          mode: 'macro',
          macroId,
          kind: m.kind,
          label: m.label,
          sizeMm: m.sizeMm,
          colorHex: m.colorHex,
          buttonEl: btn
        });
      });
    });

    document.getElementById('btnCancelGhost').addEventListener('click', cancelGhostMode);

    // Parametric Wizard Modal
    const wizModal = document.getElementById('wizardModal');
    document.getElementById('btnOpenWizard').addEventListener('click', () => {
      cancelGhostMode();
      wizModal.classList.remove('hidden');
    });
    document.getElementById('btnCloseWizard').addEventListener('click', () => wizModal.classList.add('hidden'));
    wizModal.addEventListener('click', e => { if (e.target === wizModal) wizModal.classList.add('hidden'); });

    document.querySelectorAll('[data-wiztab]').forEach(btn => {
      btn.addEventListener('click', () => {
        document.querySelectorAll('[data-wiztab]').forEach(b => b.classList.toggle('active', b === btn));
        document.getElementById('wiz-turntable').classList.toggle('hidden', btn.dataset.wiztab !== 'turntable');
        document.getElementById('wiz-grid').classList.toggle('hidden', btn.dataset.wiztab !== 'grid');
      });
    });
    document.getElementById('btnExecTurntableWiz').addEventListener('click', executeTurntableWizard);
    document.getElementById('btnExecGridWiz').addEventListener('click', executeGridWizard);

    // Split Viewport & Camera Preset Toolbar
    document.querySelectorAll('[data-split]').forEach(btn => {
      btn.addEventListener('click', () => {
        document.querySelectorAll('[data-split]').forEach(b => b.classList.toggle('active', b === btn));
        renderer.setSplitLayout(btn.dataset.split);
      });
    });

    document.querySelectorAll('[data-view]').forEach(btn => {
      btn.addEventListener('click', () => renderer.setViewPreset(btn.dataset.view));
    });

    document.getElementById('snapStepSelect').addEventListener('change', e => {
      renderer.snapStepMm = parseInt(e.target.value, 10) || 5;
      renderer.render();
    });

    const bindToggle = (id, prop) => {
      const btn = document.getElementById(id);
      if (!btn) return;
      btn.addEventListener('click', () => {
        renderer[prop] = !renderer[prop];
        btn.classList.toggle('active', renderer[prop]);
        renderer.render();
      });
    };
    bindToggle('togSnapGuides', 'showSnapGuides');
    bindToggle('togDims', 'showDims');
    bindToggle('togTeaching', 'showTeaching');
    bindToggle('togSensors', 'showSensors');
    bindToggle('togSafety', 'showSafety');
    bindToggle('togBones', 'showBones');

    // Quick CAD Authoring Bar Buttons
    document.getElementById('btnUndo').addEventListener('click', performUndo);
    document.getElementById('btnRedo').addEventListener('click', performRedo);
    document.getElementById('btnDuplicate').addEventListener('click', duplicateSelected);
    document.getElementById('btnRotate90').addEventListener('click', () => rotateSelected90(1));
    document.getElementById('btnDropFloor').addEventListener('click', dropSelectedToSurface);
    document.getElementById('btnAlignZ').addEventListener('click', () => alignSelectedAxis('z'));
    document.getElementById('btnAlignX').addEventListener('click', () => alignSelectedAxis('x'));
    document.getElementById('btnDistributeX').addEventListener('click', distributeSelectedAlongX);
    document.getElementById('btnSnapUnderNozzle').addEventListener('click', snapSelectedUnderNozzle);

    // Floating Viewport Camera Navigation Overlay
    document.getElementById('btnNavFitAll')?.addEventListener('click', () => renderer?.fitAll());
    document.getElementById('btnNavFocus')?.addEventListener('click', () => renderer?.focusOnSelection());
    document.getElementById('btnNavZoomIn')?.addEventListener('click', () => renderer?.zoomStep(renderer.activePaneId || 'main', 1.22));
    document.getElementById('btnNavZoomOut')?.addEventListener('click', () => renderer?.zoomStep(renderer.activePaneId || 'main', 0.82));
    document.getElementById('btnNavProj')?.addEventListener('click', e => {
      if (!renderer) return;
      const isOrtho = renderer.toggleMainProjection();
      e.currentTarget.textContent = isOrtho ? '📐 직교투영' : '📐 원근투영';
      e.currentTarget.classList.toggle('active', isOrtho);
    });
    document.getElementById('btnNavBodyDrag')?.addEventListener('click', e => {
      if (!renderer) return;
      renderer.allow3DBodyDrag = !renderer.allow3DBodyDrag;
      e.currentTarget.textContent = renderer.allow3DBodyDrag ? '✋ 3D본체이동: ON' : '✋ 3D본체이동: OFF';
      e.currentTarget.classList.toggle('active', renderer.allow3DBodyDrag);
    });

    document.getElementById('btnRespawnWp').addEventListener('click', async () => {
      const res = await apiJson('api/verification/respawn', 'POST');
      showToast(res.message, true);
    });

    document.getElementById('btnResetVerify').addEventListener('click', async () => {
      const res = await apiJson('api/verification/reset', 'POST');
      showToast(res.message, true);
    });

    document.getElementById('btnClearPreview').addEventListener('click', async () => {
      const res = await apiJson('api/verification/preview-override', 'POST', { clearAll: true });
      showToast(res.message, true);
    });

    // PackML buttons
    document.querySelectorAll('[data-packml]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await apiJson('api/bridge/command/packml', 'POST', { command: btn.dataset.packml });
        showToast(`PackML [${btn.dataset.packml}]: ${res.message}`, res.accepted);
      });
    });

    // Right Tabs
    document.querySelectorAll('[data-rtab]').forEach(btn => {
      btn.addEventListener('click', () => {
        document.querySelectorAll('[data-rtab]').forEach(b => b.classList.toggle('active', b === btn));
        document.getElementById('rtab-inspector').classList.toggle('hidden', btn.dataset.rtab !== 'inspector');
        document.getElementById('rtab-verify').classList.toggle('hidden', btn.dataset.rtab !== 'verify');
      });
    });

    // 1-Click Verification Test Scenarios
    document.getElementById('btnTestMisalign').addEventListener('click', async () => {
      if (!layout) return;
      pushUndoSnapshot();
      const loader = layout.nodes.find(n => n.stationRole === 'PickLoader');
      if (!loader) return;
      loader.localPosMm.x = 145;
      const s = layout.sensors.find(x => x.id === 'Sens_LoaderPart');
      if (s && !s.parentId) s.centerMm.x = 145;
      syncLocalFramePreview();
      updateUndoRedoButtons();
      await apiJson('api/layout', 'PUT', layout);
      await apiJson('api/verification/respawn', 'POST');
      renderInspector();
      showToast('3D 공급 로더를 X=145mm로 이동했습니다 (종속 센서 자동 추종). 이제 [▶ Start] 운전 시 Air-Pick이 검출됩니다!', true);
    });

    document.getElementById('btnTestTeachFix').addEventListener('click', async () => {
      const res = await apiJson('api/bridge/sync-to-fb', 'POST', {
        deployAsNewProject: false,
        rebuildSequence: false,
        layout
      });
      await apiJson('api/verification/respawn', 'POST');
      showToast(`3D 스테이션 좌표로 FB 티칭 보정 완료: ${res.message}`, res.accepted);
    });

    document.getElementById('btnTestInterlock').addEventListener('click', async () => {
      await apiJson('api/bridge/command/packml', 'POST', { command: 'Reset' });
      await apiJson('api/bridge/command/manual', 'POST', { kind: 'AxisMoveAbs', target: 'Axis_Z', argument: '45' });
      setTimeout(async () => {
        const res = await apiJson('api/bridge/command/manual', 'POST', { kind: 'AxisMoveAbs', target: 'Axis_X', argument: '210' });
        showToast(`[Safe-Z 인터락 검증 결과] ${res.message}`, !res.accepted);
      }, 650);
    });
  }

  function initColumnSplitters() {
    const ws = document.getElementById('mainWorkspace');
    const leftSp = document.getElementById('leftSplitter');
    const rightSp = document.getElementById('rightSplitter');

    let dragging = null;
    leftSp.addEventListener('mousedown', () => { dragging = 'left'; leftSp.classList.add('dragging'); });
    rightSp.addEventListener('mousedown', () => { dragging = 'right'; rightSp.classList.add('dragging'); });

    window.addEventListener('mousemove', e => {
      if (!dragging) return;
      if (dragging === 'left') {
        const w = Math.max(240, Math.min(520, e.clientX));
        ws.style.setProperty('--left-w', `${w}px`);
      } else if (dragging === 'right') {
        const w = Math.max(280, Math.min(580, window.innerWidth - e.clientX));
        ws.style.setProperty('--right-w', `${w}px`);
      }
      renderer?.render();
    });

    window.addEventListener('mouseup', () => {
      dragging = null;
      leftSp.classList.remove('dragging');
      rightSp.classList.remove('dragging');
    });
  }

  window.addEventListener('DOMContentLoaded', init);
})();
