(function () {
  let layout = null;
  let telemetry = null;
  let frame = null;
  let catalog = null;
  let settings = null;
  let selected = null; // { type: 'node' | 'sensor', id: string }
  let renderer = null;
  let saveTimer = null;
  let lastKnownLayoutSignature = '';
  let lastCatalogSignature = '';

  function escapeHtml(s) {
    return String(s ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function showToast(msg, ok = true) {
    const el = document.getElementById('toast');
    if (!el) return;
    el.textContent = msg;
    el.style.borderColor = ok ? '#22c55e' : '#ef4444';
    el.classList.remove('hidden');
    clearTimeout(el._t);
    el._t = setTimeout(() => el.classList.add('hidden'), 3400);
  }

  async function apiJson(url, method = 'GET', body = null) {
    const opts = { method, headers: {} };
    if (body !== null) {
      opts.headers['Content-Type'] = 'application/json';
      opts.body = JSON.stringify(body);
    }
    const resp = await fetch(url, opts);
    return await resp.json();
  }

  function schedulePushLayout() {
    clearTimeout(saveTimer);
    saveTimer = setTimeout(async () => {
      if (!layout) return;
      await apiJson('/api/layout', 'PUT', layout);
      lastKnownLayoutSignature = `${layout.layoutId}:${layout.name}`;
    }, 120);
  }

  async function init() {
    const canvas = document.getElementById('layout3dCanvas');
    renderer = new window.LayoutCadRenderer3D(canvas, {
      onSelect: sel => {
        selected = sel;
        renderSceneTree();
        renderInspector();
      },
      onGizmoTranslate: (type, id, axis, deltaMm) => {
        if (!layout) return;
        if (type === 'node') {
          const n = layout.nodes.find(x => x.id === id);
          if (!n) return;
          n.localPosMm[axis] = Math.round((n.localPosMm[axis] + deltaMm) * 10) / 10;
        } else if (type === 'sensor') {
          const s = layout.sensors.find(x => x.id === id);
          if (!s) return;
          s.centerMm[axis] = Math.round((s.centerMm[axis] + deltaMm) * 10) / 10;
        }
        renderInspector();
        schedulePushLayout();
      }
    });

    bindUiControls();
    initColumnSplitters();

    const state = await apiJson('/api/state');
    applyFullState(state);
    connectLiveWebSocket();
  }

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
      renderer.selected = selected;
    }

    renderSceneTree();
    renderInspector();
    renderPreviewSliders();
    renderManualJogPanel();
    updateLiveTelemetryUi();
    renderer.updateScene(layout, frame, catalog, telemetry);
  }

  function populateSavedLayouts(list) {
    const sel = document.getElementById('savedLayoutSelect');
    sel.innerHTML = `<option value="">-- 저장된 레이아웃 (${list.length}개) --</option>` +
      list.map(x => `<option value="${escapeHtml(x.fileId)}">${escapeHtml(x.name)} [${escapeHtml(x.fileId)}]</option>`).join('');
  }

  function connectLiveWebSocket() {
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const ws = new WebSocket(`${proto}//${location.host}/ws/live`);
    ws.onmessage = async ev => {
      try {
        const msg = JSON.parse(ev.data);
        telemetry = msg.telemetry;
        frame = msg.frame;
        catalog = msg.catalog;
        settings = msg.settings;

        const sig = `${msg.layoutId}:${msg.layoutName}`;
        if (lastKnownLayoutSignature && sig !== lastKnownLayoutSignature) {
          lastKnownLayoutSignature = sig;
          layout = await apiJson('/api/layout');
          document.getElementById('layoutNameInput').value = layout.name || '';
          renderSceneTree();
          renderInspector();
          renderPreviewSliders();
        }

        const catSig = JSON.stringify((catalog?.axes || []).map(a => `${a.id}:${a.positions?.map(p => `${p.id}=${p.target}`).join(',')}`));
        if (catSig !== lastCatalogSignature) {
          lastCatalogSignature = catSig;
          renderManualJogPanel();
        }

        updateLiveTelemetryUi();
        renderer.updateScene(layout, frame, catalog, telemetry);
      } catch {
        // Ignore parse glitch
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
      txt.textContent = 'FactoryBuilder 오프라인 (독립 프리뷰 모드)';
    }

    const pBadge = document.getElementById('packMlBadge');
    pBadge.textContent = `PackML: ${telemetry?.packMlState || 'Disconnected'} | 생산: ${telemetry?.productionCount ?? 0}ea`;
    pBadge.style.color = telemetry?.estopLatched || telemetry?.packMlState === 'Aborted' ? '#f87171'
      : telemetry?.packMlState === 'Execute' ? '#4ade80' : '#38bdf8';

    // Axis live pills
    const axBar = document.getElementById('liveAxisBar');
    const axesObj = telemetry?.axes || {};
    const axEntries = Object.values(axesObj);
    const unitBadges = (telemetry?.units || []).map(u =>
      `<span class="axis-pill" style="border-color:#475569;color:#cbd5e1;">${escapeHtml(u.unitId)}: <strong style="color:#fde047">${escapeHtml(u.activeStateId)}</strong></span>`
    ).join('');

    axBar.innerHTML = axEntries.map(ax =>
      `<span class="axis-pill ${ax.isBusy ? 'busy' : ''}">${escapeHtml(ax.id)}: <strong>${ax.actualPos.toFixed(1)}</strong></span>`
    ).join('') + unitBadges;

    // Collision banner & scorecard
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

    // Update tree collision highlights lightly
    if (frame?.nodes) {
      const colSet = new Set(frame.nodes.filter(n => n.isColliding).map(n => n.id));
      document.querySelectorAll('[data-tree-node]').forEach(el => {
        el.classList.toggle('colliding', colSet.has(el.dataset.treeNode));
      });
    }

    // Verification Event Log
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

  function renderSceneTree() {
    if (!layout) return;
    document.getElementById('nodeCountBadge').textContent = `${layout.nodes.length} 노드`;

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
    // Any orphans
    for (const n of layout.nodes) {
      if (!visited.has(n.id)) ordered.push({ node: n, depth: 0 });
    }

    const treeEl = document.getElementById('sceneTreeList');
    treeEl.innerHTML = ordered.map(({ node, depth }) => {
      const isSel = selected?.type === 'node' && selected?.id === node.id;
      const indent = depth > 0 ? `${'&nbsp;&nbsp;'.repeat(depth - 1)}└─ ` : '';
      const bindTag = node.motion?.targetId ? node.motion.targetId : node.kind;
      return `
        <div class="tree-item ${isSel ? 'selected' : ''}" data-tree-node="${escapeHtml(node.id)}">
          <span style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">${indent}${escapeHtml(node.name)}</span>
          <span class="tree-badge mono">${escapeHtml(bindTag)}</span>
        </div>
      `;
    }).join('');

    treeEl.querySelectorAll('[data-tree-node]').forEach(el => {
      el.addEventListener('click', () => {
        selected = { type: 'node', id: el.dataset.treeNode };
        renderer.selected = selected;
        renderSceneTree();
        renderInspector();
        renderer.render();
      });
    });

    const sTree = document.getElementById('sensorTreeList');
    sTree.innerHTML = (layout.sensors || []).map(s => {
      const isSel = selected?.type === 'sensor' && selected?.id === s.id;
      return `
        <div class="tree-item ${isSel ? 'selected' : ''}" data-tree-sensor="${escapeHtml(s.id)}">
          <span>📡 ${escapeHtml(s.name)}</span>
          <span class="tree-badge mono">${escapeHtml(s.feedbackSymbol)}</span>
        </div>
      `;
    }).join('');

    sTree.querySelectorAll('[data-tree-sensor]').forEach(el => {
      el.addEventListener('click', () => {
        selected = { type: 'sensor', id: el.dataset.treeSensor };
        renderer.selected = selected;
        renderSceneTree();
        renderInspector();
        renderer.render();
      });
    });
  }

  function renderInspector() {
    const box = document.getElementById('inspectorContainer');
    if (!layout || !selected) return;

    if (selected.type === 'sensor') {
      const s = layout.sensors.find(x => x.id === selected.id);
      if (!s) return;
      const hsOpts = (catalog?.handshakeSignals || ['HS_PartReady', 'HS_StageEmpty', 'HS_StageBonded'])
        .map(h => `<option value="${escapeHtml(h)}"></option>`).join('');
      const diOpts = (catalog?.digitalInputs || ['DI_InTrayPartExist'])
        .map(d => `<option value="${escapeHtml(d)}"></option>`).join('');

      box.innerHTML = `
        <div class="section-title">
          <span>📡 가상 광센서 영역 편집 (${escapeHtml(s.id)})</span>
          <button id="btnDeleteSelected" class="btn btn-xs btn-danger">삭제</button>
        </div>
        <div style="display:flex;flex-direction:column;gap:7px;">
          <div>
            <label class="field-lbl">센서 이름</label>
            <input id="sName" type="text" value="${escapeHtml(s.name)}" />
          </div>
          <div>
            <label class="field-lbl">중심 좌표 [X, Y(높이), Z(전후)] (mm)</label>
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
        renderSceneTree();
        schedulePushLayout();
      };
      box.querySelectorAll('input, select').forEach(el => el.addEventListener('input', bindS));
      document.getElementById('btnDeleteSelected').addEventListener('click', () => {
        layout.sensors = layout.sensors.filter(x => x.id !== s.id);
        selected = layout.nodes[0] ? { type: 'node', id: layout.nodes[0].id } : null;
        renderer.selected = selected;
        renderSceneTree();
        renderInspector();
        schedulePushLayout();
      });
      return;
    }

    const n = layout.nodes.find(x => x.id === selected.id);
    if (!n) return;

    const kinds = ['BaseFrame', 'GantryFrame', 'Station', 'Conveyor', 'LinearAxis', 'RotaryAxis', 'PneumaticCylinder', 'VacuumTool', 'VisionCamera'];
    const colRoles = ['None', 'StaticFixture', 'MovingAssembly', 'ClampJaw', 'EndEffector'];
    const stRoles = ['None', 'PickLoader', 'VisionAlign', 'ProcessStage', 'UnloadBuffer'];
    const bindTypes = ['None', 'ServoAxis', 'CylinderStroke', 'VacuumState', 'DigitalOutput', 'HandshakeSignal'];

    const parentOpts = `<option value="">(World Root 기준)</option>` +
      layout.nodes.filter(p => p.id !== n.id).map(p =>
        `<option value="${escapeHtml(p.id)}" ${p.id === n.parentId ? 'selected' : ''}>${escapeHtml(p.name)} (${escapeHtml(p.id)})</option>`
      ).join('');

    const allSyms = [
      ...(catalog?.axes || []).map(a => a.id),
      ...(catalog?.cylinders || []),
      ...(catalog?.vacuums || []),
      ...(catalog?.digitalOutputs || []),
      ...(catalog?.handshakeSignals || []),
      'Axis_X', 'Axis_Y', 'Axis_Z', 'Axis_Theta', 'Cyl_StageClamp', 'Vac_HeadNozzle', 'DO_VisionTrigger'
    ];
    const uniqueSyms = [...new Set(allSyms)];

    box.innerHTML = `
      <div class="section-title">
        <span>🔩 기구 노드 속성 (${escapeHtml(n.id)})</span>
        <button id="btnDeleteSelected" class="btn btn-xs btn-danger">삭제</button>
      </div>
      <div style="display:flex;flex-direction:column;gap:7px;">
        <div class="form-grid-2">
          <div>
            <label class="field-lbl">부품 명칭</label>
            <input id="nName" type="text" value="${escapeHtml(n.name)}" />
          </div>
          <div>
            <label class="field-lbl">부품 종류 (Kind)</label>
            <select id="nKind">
              ${kinds.map(k => `<option value="${k}" ${k === n.kind ? 'selected' : ''}>${k}</option>`).join('')}
            </select>
          </div>
        </div>

        <div>
          <label class="field-lbl">기구학 부모 노드 (Parent Kinematic Link)</label>
          <select id="nParent">${parentOpts}</select>
        </div>

        <div>
          <label class="field-lbl">로컬 기준 좌표 [X, Y(높이), Z(전후)] (단위: mm)</label>
          <div class="form-grid-3">
            <input id="nPx" type="number" step="1" value="${n.localPosMm.x}" />
            <input id="nPy" type="number" step="1" value="${n.localPosMm.y}" />
            <input id="nPz" type="number" step="1" value="${n.localPosMm.z}" />
          </div>
        </div>

        <div>
          <label class="field-lbl">외형 치수 [가로 W, 높이 H, 깊이 D] (단위: mm)</label>
          <div class="form-grid-3">
            <input id="nSx" type="number" step="1" value="${n.sizeMm.x}" />
            <input id="nSy" type="number" step="1" value="${n.sizeMm.y}" />
            <input id="nSz" type="number" step="1" value="${n.sizeMm.z}" />
          </div>
        </div>

        <div class="form-grid-2">
          <div>
            <label class="field-lbl">충돌 판정 역할 (Collision)</label>
            <select id="nColRole">
              ${colRoles.map(r => `<option value="${r}" ${r === n.collisionRole ? 'selected' : ''}>${r}</option>`).join('')}
            </select>
          </div>
          <div>
            <label class="field-lbl">공정 스테이션 역할 (티칭 매핑)</label>
            <select id="nStRole">
              ${stRoles.map(r => `<option value="${r}" ${r === n.stationRole ? 'selected' : ''}>${r}</option>`).join('')}
            </select>
          </div>
        </div>

        <div class="form-grid-2">
          <div>
            <label class="field-lbl">연동 티칭 포지션 ID</label>
            <input id="nTeachId" class="mono" type="text" placeholder="예: Pos_PickTray" value="${escapeHtml(n.linkedTeachingPosId || '')}" />
          </div>
          <div>
            <label class="field-lbl">표시 색상 (Hex)</label>
            <input id="nColor" class="mono" type="text" value="${escapeHtml(n.colorHex || '#334155')}" />
          </div>
        </div>

        <hr style="border:none;border-top:1px solid #26354d;margin:2px 0;" />

        <div class="form-grid-2">
          <div>
            <label class="field-lbl">FB 구동 바인딩 타입</label>
            <select id="nBindType">
              ${bindTypes.map(b => `<option value="${b}" ${b === n.motion.bindingType ? 'selected' : ''}>${b}</option>`).join('')}
            </select>
          </div>
          <div>
            <label class="field-lbl">FB 대상 심볼 ID (축/실린더/진공)</label>
            <input id="nBindTarget" list="fbSymbolDatalist" class="mono" type="text" value="${escapeHtml(n.motion.targetId || '')}" />
            <datalist id="fbSymbolDatalist">
              ${uniqueSyms.map(s => `<option value="${escapeHtml(s)}"></option>`).join('')}
            </datalist>
          </div>
        </div>

        <div>
          <label class="field-lbl">구동 방향 벡터 [Vx, Vy, Vz] & 배율(Scale)</label>
          <div style="display:grid;grid-template-columns:1fr 1fr 1fr 1fr;gap:4px;">
            <input id="nVx" type="number" step="0.1" value="${n.motion.axisVector.x}" title="Vx" />
            <input id="nVy" type="number" step="0.1" value="${n.motion.axisVector.y}" title="Vy" />
            <input id="nVz" type="number" step="0.1" value="${n.motion.axisVector.z}" title="Vz" />
            <input id="nScale" type="number" step="0.1" value="${n.motion.scale}" title="Scale" />
          </div>
        </div>

        <div class="form-grid-2">
          <div>
            <label class="field-lbl">기구 하드리미트 [Neg ~ Pos]</label>
            <div class="form-grid-2">
              <input id="nLimNeg" type="number" value="${n.motion.hardLimitNeg}" />
              <input id="nLimPos" type="number" value="${n.motion.hardLimitPos}" />
            </div>
          </div>
          <div>
            <label class="field-lbl">양방향 클램프 반폭(mm)</label>
            <input id="nJawSpan" type="number" step="1" value="${n.motion.symmetricJawHalfSpanMm || 0}" />
          </div>
        </div>
      </div>
    `;

    const applyEdit = () => {
      n.name = document.getElementById('nName').value;
      n.kind = document.getElementById('nKind').value;
      n.parentId = document.getElementById('nParent').value || null;
      n.localPosMm.x = parseFloat(document.getElementById('nPx').value) || 0;
      n.localPosMm.y = parseFloat(document.getElementById('nPy').value) || 0;
      n.localPosMm.z = parseFloat(document.getElementById('nPz').value) || 0;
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

      renderSceneTree();
      renderPreviewSliders();
      schedulePushLayout();
    };

    box.querySelectorAll('input, select').forEach(el => el.addEventListener('input', applyEdit));
    document.getElementById('btnDeleteSelected').addEventListener('click', () => {
      const delId = n.id;
      layout.nodes.forEach(ch => { if (ch.parentId === delId) ch.parentId = n.parentId || null; });
      layout.nodes = layout.nodes.filter(x => x.id !== delId);
      selected = layout.nodes[0] ? { type: 'node', id: layout.nodes[0].id } : null;
      renderer.selected = selected;
      renderSceneTree();
      renderInspector();
      renderPreviewSliders();
      schedulePushLayout();
    });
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
        apiJson('/api/verification/preview-override', 'POST', { symbolId: rng.dataset.prevSym, value: val });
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
        const res = await apiJson('/api/bridge/command/manual', 'POST', {
          kind: 'AxisMoveNamed',
          target: btn.dataset.jogAx,
          argument: btn.dataset.jogPos
        });
        showToast(res.message, res.accepted);
      });
    });

    box.querySelectorAll('[data-cmd-kind]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await apiJson('/api/bridge/command/manual', 'POST', {
          kind: btn.dataset.cmdKind,
          target: btn.dataset.cmdT,
          argument: btn.dataset.cmdA
        });
        showToast(res.message, res.accepted);
      });
    });
  }

  function addComponentByKind(kind) {
    if (!layout) return;
    const idx = layout.nodes.length + 1;
    const defaults = {
      Station: { name: `추가 공정 스테이션 #${idx}`, pos: [260, 10, 55], size: [64, 20, 64], color: '#1d4ed8', col: 'StaticFixture', bind: 'None', target: '' },
      LinearAxis: { name: `추가 직교 서보축 #${idx}`, pos: [120, 80, 0], size: [40, 20, 40], color: '#0284c7', col: 'MovingAssembly', bind: 'ServoAxis', target: `Axis_Custom${idx}` },
      RotaryAxis: { name: `추가 회전 턴테이블 #${idx}`, pos: [240, 8, 0], size: [90, 10, 90], color: '#0f766e', col: 'MovingAssembly', bind: 'ServoAxis', target: 'Axis_Theta' },
      PneumaticCylinder: { name: `추가 공압 실린더 #${idx}`, pos: [280, 22, 0], size: [16, 18, 36], color: '#ea580c', col: 'MovingAssembly', bind: 'CylinderStroke', target: `Cyl_Aux${idx}` },
      VacuumTool: { name: `추가 진공 툴 #${idx}`, pos: [0, -8, 0], size: [22, 6, 22], color: '#cbd5e1', col: 'EndEffector', bind: 'VacuumState', target: 'Vac_HeadNozzle' },
      VisionCamera: { name: `추가 비전 카메라 #${idx}`, pos: [210, 65, -40], size: [34, 26, 34], color: '#7e22ce', col: 'StaticFixture', bind: 'DigitalOutput', target: 'DO_VisionTrigger' },
      Conveyor: { name: `추가 인라인 컨베이어 #${idx}`, pos: [210, 4, 75], size: [340, 8, 64], color: '#0f172a', col: 'None', bind: 'None', target: '' }
    };
    const d = defaults[kind] || defaults.Station;
    const newNode = {
      id: `Node_${kind}_${Date.now().toString().slice(-4)}`,
      name: d.name,
      parentId: kind === 'VacuumTool' && selected?.type === 'node' ? selected.id : null,
      kind,
      localPosMm: { x: d.pos[0], y: d.pos[1], z: d.pos[2] },
      sizeMm: { x: d.size[0], y: d.size[1], z: d.size[2] },
      colorHex: d.color,
      collisionRole: d.col,
      stationRole: 'None',
      linkedTeachingPosId: '',
      motion: {
        bindingType: d.bind,
        targetId: d.target,
        axisVector: { x: kind === 'RotaryAxis' ? 0 : 1, y: kind === 'RotaryAxis' ? 1 : 0, z: 0 },
        scale: kind === 'PneumaticCylinder' ? 18 : 1,
        zeroOffset: 0,
        hardLimitNeg: -20,
        hardLimitPos: 420,
        symmetricJawHalfSpanMm: 0
      }
    };
    layout.nodes.push(newNode);
    selected = { type: 'node', id: newNode.id };
    renderer.selected = selected;
    renderSceneTree();
    renderInspector();
    renderPreviewSliders();
    schedulePushLayout();
    showToast(`3D 부품 '${newNode.name}'이(가) 추가되었습니다. 기즈모 화살표로 위치를 조정하세요.`);
  }

  function bindUiControls() {
    // Bridge Controls
    document.getElementById('btnConnectFb').addEventListener('click', async () => {
      const url = document.getElementById('fbUrlInput').value.trim();
      const res = await apiJson('/api/bridge/settings', 'POST', {
        factoryBuilderBaseUrl: url,
        autoAdaptOnProjectChange: document.getElementById('chkAutoAdapt').checked,
        closedLoopSensorFeedback: document.getElementById('chkClosedLoopSensor').checked,
        autoAbortOnCollision: document.getElementById('chkAutoAbortCollision').checked
      });
      document.getElementById('openStudioLink').href = url;
      showToast(res.message, res.accepted);
    });

    const pushHilFlags = async () => {
      const res = await apiJson('/api/bridge/settings', 'POST', {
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
      const res = await apiJson('/api/bridge/pull-project', 'POST', { forceSynthesize: true });
      if (res.accepted && res.layout) {
        layout = res.layout;
        lastKnownLayoutSignature = `${layout.layoutId}:${layout.name}`;
        document.getElementById('layoutNameInput').value = layout.name || '';
        renderSceneTree();
        renderInspector();
        renderPreviewSliders();
      }
      showToast(res.message, res.accepted);
    });

    document.getElementById('btnSyncToFb').addEventListener('click', async () => {
      const res = await apiJson('/api/bridge/sync-to-fb', 'POST', {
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

      const res = await apiJson('/api/bridge/sync-to-fb', 'POST', {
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
      const presetId = document.getElementById('presetSelect').value;
      const res = await apiJson('/api/layouts/preset', 'POST', { presetId });
      if (res.accepted && res.layout) {
        layout = res.layout;
        lastKnownLayoutSignature = `${layout.layoutId}:${layout.name}`;
        document.getElementById('layoutNameInput').value = layout.name || '';
        selected = layout.nodes[0] ? { type: 'node', id: layout.nodes[0].id } : null;
        renderer.selected = selected;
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
      const res = await apiJson('/api/layouts/save', 'POST', { fileId, layout });
      if (res.savedLayouts) populateSavedLayouts(res.savedLayouts);
      showToast(res.message, res.accepted);
    });

    document.getElementById('btnOpenSavedLayout').addEventListener('click', async () => {
      const fileId = document.getElementById('savedLayoutSelect').value;
      if (!fileId) return;
      const res = await apiJson('/api/layouts/open', 'POST', { fileId });
      if (res.accepted && res.layout) {
        layout = res.layout;
        lastKnownLayoutSignature = `${layout.layoutId}:${layout.name}`;
        document.getElementById('layoutNameInput').value = layout.name;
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

    // Component Palette
    document.querySelectorAll('[data-add-kind]').forEach(btn => {
      btn.addEventListener('click', () => addComponentByKind(btn.dataset.addKind));
    });

    document.getElementById('btnAddSensor').addEventListener('click', () => {
      if (!layout) return;
      const idx = (layout.sensors?.length || 0) + 1;
      const ns = {
        id: `Sens_Custom_${idx}`,
        name: `추가 포토센서 #${idx}`,
        centerMm: { x: 150, y: 24, z: 0 },
        sizeMm: { x: 42, y: 18, z: 42 },
        detectTarget: 'AnyWorkpiece',
        targetNodeId: '',
        feedbackKind: 'HandshakeSignal',
        feedbackSymbol: 'HS_PartReady',
        invertLogic: false,
        enabled: true
      };
      layout.sensors.push(ns);
      selected = { type: 'sensor', id: ns.id };
      renderer.selected = selected;
      renderSceneTree();
      renderInspector();
      schedulePushLayout();
      showToast(`가상 광센서 '${ns.name}'가 추가되었습니다.`);
    });

    // Viewport Toolbar
    document.querySelectorAll('[data-view]').forEach(btn => {
      btn.addEventListener('click', () => renderer.setViewPreset(btn.dataset.view));
    });

    document.getElementById('snapStepSelect').addEventListener('change', e => {
      renderer.snapStepMm = parseInt(e.target.value, 10) || 5;
      renderer.render();
    });

    const bindToggle = (id, prop) => {
      const btn = document.getElementById(id);
      btn.addEventListener('click', () => {
        renderer[prop] = !renderer[prop];
        btn.classList.toggle('active', renderer[prop]);
        renderer.render();
      });
    };
    bindToggle('togTeaching', 'showTeaching');
    bindToggle('togSensors', 'showSensors');
    bindToggle('togSafety', 'showSafety');
    bindToggle('togBones', 'showBones');

    document.getElementById('btnRespawnWp').addEventListener('click', async () => {
      const res = await apiJson('/api/verification/respawn', 'POST');
      showToast(res.message, true);
    });

    document.getElementById('btnResetVerify').addEventListener('click', async () => {
      const res = await apiJson('/api/verification/reset', 'POST');
      showToast(res.message, true);
    });

    document.getElementById('btnClearPreview').addEventListener('click', async () => {
      const res = await apiJson('/api/verification/preview-override', 'POST', { clearAll: true });
      showToast(res.message, true);
    });

    // PackML buttons
    document.querySelectorAll('[data-packml]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await apiJson('/api/bridge/command/packml', 'POST', { command: btn.dataset.packml });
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
      const loader = layout.nodes.find(n => n.stationRole === 'PickLoader');
      if (!loader) return;
      loader.localPosMm.x = 145;
      const s = layout.sensors.find(x => x.id === 'Sens_LoaderPart');
      if (s) s.centerMm.x = 145;
      await apiJson('/api/layout', 'PUT', layout);
      await apiJson('/api/verification/respawn', 'POST');
      renderInspector();
      showToast('3D 공급 로더를 X=145mm로 이동했습니다. 이제 [▶ Start] 운전 시 FB 티칭(80mm)과 어긋나 허공 흡착(Air-Pick)이 검출됩니다!', true);
    });

    document.getElementById('btnTestTeachFix').addEventListener('click', async () => {
      const res = await apiJson('/api/bridge/sync-to-fb', 'POST', {
        deployAsNewProject: false,
        rebuildSequence: false,
        layout
      });
      await apiJson('/api/verification/respawn', 'POST');
      showToast(`3D 스테이션 좌표로 FB 티칭 보정 완료: ${res.message}`, res.accepted);
    });

    document.getElementById('btnTestInterlock').addEventListener('click', async () => {
      await apiJson('/api/bridge/command/packml', 'POST', { command: 'Reset' });
      await apiJson('/api/bridge/command/manual', 'POST', { kind: 'AxisMoveAbs', target: 'Axis_Z', argument: '45' });
      setTimeout(async () => {
        const res = await apiJson('/api/bridge/command/manual', 'POST', { kind: 'AxisMoveAbs', target: 'Axis_X', argument: '210' });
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
        const w = Math.max(230, Math.min(520, e.clientX));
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
