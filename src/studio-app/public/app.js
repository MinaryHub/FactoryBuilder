(() => {
  let project = null;
  let telemetry = null;
  let selectedStateId = null;
  let codegenReport = null;
  let selectedCodeFileIndex = 0;

  const NODE_W = 210;
  const NODE_H = 74;

  // --- Initialization ---
  async function init() {
    bindStaticControls();
    await loadProject();
    await refreshCodegen();
    connectWebSocket();
  }

  function bindStaticControls() {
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
        const command = btn.dataset.packml;
        const res = await postJson('/api/command/packml', { command });
        if (!res.accepted) {
          showManualToast(res.message || 'Command rejected', false);
        }
      });
    });

    document.getElementById('recipeSelect').addEventListener('change', async e => {
      await postJson('/api/command/recipe', { recipeId: e.target.value });
    });

    document.getElementById('saveProjectBtn').addEventListener('click', async () => {
      if (!project) return;
      const resp = await fetch('/api/project', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(project)
      });
      const data = await resp.json();
      alert(data.message || 'Saved');
      await refreshCodegen();
    });

    document.getElementById('refreshCodegenBtn').addEventListener('click', refreshCodegen);

    document.querySelectorAll('[data-fault]').forEach(chk => {
      chk.addEventListener('change', async () => {
        await postJson('/api/sim/fault', {
          faultName: chk.dataset.fault,
          enabled: chk.checked
        });
      });
    });
  }

  async function loadProject() {
    const resp = await fetch('/api/project');
    project = await resp.json();

    document.getElementById('equipTitle').textContent =
      `${project.equipment.id} — ${project.equipment.name} [${project.equipment.domain}]`;

    const rcpSel = document.getElementById('recipeSelect');
    rcpSel.innerHTML = project.recipes
      .map(r => `<option value="${r.id}">${r.id} (${r.name})</option>`)
      .join('');

    renderFsmGraph();
    renderHalConfiguration();
    renderInterlockTable();
    renderAlarmCatalog();
  }

  // --- FSM SVG Graph Renderer & Node Inspector ---
  function renderFsmGraph() {
    const svg = document.getElementById('fsmSvg');
    if (!project || !project.units.length) return;
    const unit = project.units[0];
    const stateMap = new Map(unit.states.map(s => [s.id, s]));

    let defs = `
      <defs>
        <marker id="arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
          <path d="M 0 1 L 10 5 L 0 9 z" fill="#4f638c" />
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
        const my = (sy + dy) / 2 - 12;
        edgesHtml += `
          <path class="fsm-edge" d="M ${sx} ${sy} Q ${mx} ${my} ${dx} ${dy}" marker-end="url(#arrow)" />
          <text class="fsm-edge-label" x="${mx}" y="${my - 4}" text-anchor="middle">${escapeHtml(tr.label || tr.condition)}</text>
        `;
      }
    }

    let nodesHtml = '';
    for (const st of unit.states) {
      const actionDesc = st.action.command === 'InvokeCustomHook'
        ? `C# Hook: ${st.action.target}()`
        : `${st.action.command}(${st.action.target || ''}${st.action.argument ? ', ' + st.action.argument : ''})`;
      const isSelected = st.id === selectedStateId ? 'selected' : '';
      nodesHtml += `
        <g class="fsm-node ${isSelected}" data-state-id="${st.id}" transform="translate(${st.position.x}, ${st.position.y})">
          <rect width="${NODE_W}" height="${NODE_H}" />
          <text class="fsm-node-id" x="10" y="18">[${st.nodeType}] ${escapeHtml(st.id)}</text>
          <text class="fsm-node-title" x="10" y="38">${escapeHtml(st.name)}</text>
          <text class="fsm-node-sub" x="10" y="57">${escapeHtml(actionDesc.slice(0, 31))}</text>
        </g>`;
    }

    svg.innerHTML = defs + edgesHtml + nodesHtml;

    svg.querySelectorAll('.fsm-node').forEach(g => {
      g.addEventListener('click', () => {
        selectedStateId = g.dataset.stateId;
        renderFsmGraph();
        renderNodeInspector();
        updateActiveNodeHighlight();
      });
    });

    if (!selectedStateId && unit.states.length > 0) {
      selectedStateId = unit.states[0].id;
      renderNodeInspector();
    }
  }

  function renderNodeInspector() {
    const box = document.getElementById('nodeInspector');
    if (!project || !selectedStateId) return;
    const unit = project.units[0];
    const st = unit.states.find(s => s.id === selectedStateId);
    if (!st) return;

    const firstTr = st.transitions[0] || { condition: '', toStateId: '' };
    box.innerHTML = `
      <div style="display:flex;justify-content:space-between;align-items:center;">
        <strong>선택된 상태 노드: <span class="mono" style="color:#38bdf8">${escapeHtml(st.id)}</span> — ${escapeHtml(st.name)}</strong>
        <span class="mono" style="color:#94a3b8">NodeType: ${st.nodeType} | Alarm: #${st.timeoutAlarmCode || 0}</span>
      </div>
      <div class="inspector-grid">
        <div class="inspector-field">
          <label>액션 명령 (Command : Target : Arg)</label>
          <input type="text" readonly value="${escapeHtml(`${st.action.command} : ${st.action.target} (${st.action.argument})`)}" />
        </div>
        <div class="inspector-field">
          <label>전이 조건식 (Guard Expression -> ${escapeHtml(firstTr.toStateId)})</label>
          <input id="editGuardInput" type="text" value="${escapeHtml(firstTr.condition)}" />
        </div>
        <div class="inspector-field">
          <label>스텝 제한시간 (Timeout ms)</label>
          <input id="editTimeoutInput" type="number" value="${st.timeoutMs || 0}" />
        </div>
      </div>
      ${st.action.scriptPreview ? `<div class="script-preview-box">${escapeHtml(st.action.scriptPreview)}</div>` : ''}
    `;

    const guardIn = document.getElementById('editGuardInput');
    const timeoutIn = document.getElementById('editTimeoutInput');
    guardIn?.addEventListener('change', () => {
      if (st.transitions[0]) st.transitions[0].condition = guardIn.value;
    });
    timeoutIn?.addEventListener('change', () => {
      st.timeoutMs = parseInt(timeoutIn.value, 10) || 1000;
    });
  }

  // --- Kinematic Digital Twin Renderer ---
  function renderDigitalTwin() {
    const svg = document.getElementById('twinSvg');
    if (!telemetry) return;

    const axX = telemetry.axes.find(a => a.id === 'Axis_X') || { actualPos: 0 };
    const axZ = telemetry.axes.find(a => a.id === 'Axis_Z') || { actualPos: 0 };
    const axT = telemetry.axes.find(a => a.id === 'Axis_Theta') || { actualPos: 0 };
    const clamp = telemetry.cylinders.find(c => c.id === 'Cyl_StageClamp') || { strokeRatio: 0 };
    const vac = telemetry.vacuums.find(v => v.id === 'Vac_HeadNozzle') || { isVacSensor: false, pressureKpa: 0 };

    // Map Axis_X (0..400mm) -> SVG X (70..440)
    const headX = 70 + (Math.max(-10, Math.min(420, axX.actualPos)) / 400) * 370;
    // Map Axis_Z (0..55mm) -> SVG Y offset (0..82)
    const headZOffset = (Math.max(-2, Math.min(60, axZ.actualPos)) / 55) * 82;
    const nozzleTipY = 78 + headZOffset;
    const safeZLineY = 78 + (5.0 / 55) * 82; // Z <= 5.0mm safe horizontal plane
    const clampShift = clamp.strokeRatio * 12;

    svg.innerHTML = `
      <!-- Gantry Rail -->
      <rect x="35" y="24" width="470" height="14" rx="4" fill="#1e293b" stroke="#475569" />
      <text x="42" y="18" fill="#94a3b8" font-size="10" font-family="Consolas">GANTRY RAIL (Axis_X: ${axX.actualPos.toFixed(1)} mm)</text>

      <!-- Safe Z Interlock Plane -->
      <line x1="35" y1="${safeZLineY}" x2="505" y2="${safeZLineY}" stroke="#f59e0b" stroke-dasharray="5,4" stroke-width="1" />
      <text x="500" y="${safeZLineY - 4}" fill="#f59e0b" font-size="9.5" text-anchor="end">Z Safe Interlock Limit (5.0mm)</text>

      <!-- Station 1: Pick Tray (X=80mm -> ~144px) -->
      <rect x="114" y="175" width="62" height="22" rx="3" fill="#1e3a8a" stroke="#3b82f6" />
      <text x="145" y="212" fill="#93c5fd" font-size="10" text-anchor="middle">Supply Tray (80mm)</text>

      <!-- Station 2: Bottom Align Vision (X=210mm -> ~264px) -->
      <rect x="242" y="170" width="46" height="32" rx="4" fill="#3b0764" stroke="#a855f7" />
      <circle cx="265" cy="176" r="6" fill="#e9d5ff" />
      <text x="265" y="215" fill="#d8b4fe" font-size="10" text-anchor="middle">Align Vision (210mm)</text>

      <!-- Station 3: Bonding Stage + Clamp Cylinder (X=360mm -> ~403px) -->
      <rect x="368" y="180" width="70" height="22" rx="3" fill="#14532d" stroke="#22c55e" />
      <!-- Animated Stage Clamp Jaws -->
      <rect x="${354 + clampShift}" y="170" width="10" height="16" rx="2" fill="#f97316" />
      <rect x="${442 - clampShift}" y="170" width="10" height="16" rx="2" fill="#f97316" />
      <text x="403" y="215" fill="#86efac" font-size="10" text-anchor="middle">Bond Stage (360mm)</text>

      <!-- Moving Bond Head Carriage -->
      <g transform="translate(${headX}, 20)">
        <rect x="-22" y="0" width="44" height="26" rx="5" fill="#0284c7" stroke="#bae6fd" />
        <!-- Z-Axis Spindle -->
        <rect x="-6" y="26" width="12" height="${32 + headZOffset}" fill="#64748b" />
        <!-- Nozzle Tip -->
        <rect x="-12" y="${52 + headZOffset}" width="24" height="8" rx="2" fill="${vac.isVacSensor ? '#22c55e' : '#cbd5e1'}" />
        <!-- Attached Semiconductor Die when Vacuum is ON -->
        ${vac.isVacSensor ? `<rect x="-10" y="${60 + headZOffset}" width="20" height="5" fill="#38bdf8" stroke="#fff" stroke-width="0.8" />` : ''}
        <text x="0" y="-5" fill="#e0f2fe" font-size="9.5" text-anchor="middle" font-family="Consolas">θ:${axT.actualPos.toFixed(2)}° | ${vac.pressureKpa}kPa</text>
      </g>
    `;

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

  // --- HAL Configuration & Manual Controls ---
  function renderHalConfiguration() {
    if (!project) return;
    const axesHtml = project.axes.map(ax => `
      <div class="axis-card">
        <div class="axis-card-head">
          <span>${escapeHtml(ax.id)} — ${escapeHtml(ax.name)}</span>
          <span class="mono" id="halAxisPos_${ax.id}">0.00 ${ax.unit}</span>
        </div>
        <div class="pos-btn-row">
          ${ax.positions.map(p => `
            <button class="btn btn-sm" data-manual-axis="${ax.id}" data-manual-pos="${p.id}">
              ${escapeHtml(p.id)} (${p.target}${ax.unit})
            </button>
          `).join('')}
        </div>
      </div>
    `).join('');

    const axContainer = document.getElementById('axesConfigContainer');
    axContainer.innerHTML = axesHtml;
    axContainer.querySelectorAll('[data-manual-axis]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await postJson('/api/command/manual', {
          kind: 'AxisMoveNamed',
          target: btn.dataset.manualAxis,
          argument: btn.dataset.manualPos
        });
        showManualToast(res.message, res.accepted);
      });
    });

    const devContainer = document.getElementById('devicesManualContainer');
    devContainer.innerHTML = project.devices.map(d => {
      const btns = d.kind === 'DoubleActingCylinder'
        ? `<button class="btn btn-sm" data-dev-kind="Cylinder" data-dev-id="${d.id}" data-dev-arg="Fwd">전진 (Fwd)</button>
           <button class="btn btn-sm" data-dev-kind="Cylinder" data-dev-id="${d.id}" data-dev-arg="Bwd">후진 (Bwd)</button>`
        : `<button class="btn btn-sm" data-dev-kind="Vacuum" data-dev-id="${d.id}" data-dev-arg="Suction">흡착 (Suction)</button>
           <button class="btn btn-sm" data-dev-kind="Vacuum" data-dev-id="${d.id}" data-dev-arg="Release">파기 (Release)</button>`;
      return `
        <div class="dev-row">
          <div>
            <strong>${escapeHtml(d.id)}</strong>
            <span class="subtext">${escapeHtml(d.name)} (Timeout: ${d.timing.timeoutMs}ms)</span>
          </div>
          <div style="display:flex;gap:6px;">${btns}</div>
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
        showManualToast(res.message, res.accepted);
      });
    });
  }

  function renderInterlockTable() {
    const tbody = document.querySelector('#interlockTable tbody');
    tbody.innerHTML = project.interlocks.map(r => `
      <tr>
        <td class="mono">${escapeHtml(r.id)}</td>
        <td class="mono">${escapeHtml(r.targetDeviceOrAxis)}</td>
        <td>${escapeHtml(r.blockedOperation)}</td>
        <td class="mono" style="color:#38bdf8">${escapeHtml(r.guardExpression)}</td>
        <td class="mono">#${r.alarmCode}</td>
        <td>${r.emergencyAbort ? '<span class="badge-err">YES (L1 E-Stop)</span>' : 'Hold / Reject'}</td>
      </tr>
    `).join('');
  }

  function renderAlarmCatalog() {
    const tbody = document.querySelector('#alarmCatalogTable tbody');
    tbody.innerHTML = project.alarms.map(a => `
      <tr>
        <td class="mono">#${a.code}</td>
        <td><span class="${a.severity === 'CriticalAbort' ? 'badge-err' : ''}">${escapeHtml(a.severity)}</span></td>
        <td><strong>${escapeHtml(a.name)}</strong><br/>${escapeHtml(a.message)}</td>
        <td style="color:#94a3b8">${escapeHtml(a.causeHint || '')}</td>
      </tr>
    `).join('');
  }

  // --- C# Codegen Tab ---
  async function refreshCodegen() {
    codegenReport = await postJson('/api/codegen/preview', {});
    const valBox = document.getElementById('validationSummary');
    valBox.className = 'validation-box valid';
    valBox.textContent = codegenReport.isValid
      ? `정적 검증 통과 (오류 0건, 경고 ${codegenReport.issues.length}건) — 생성된 C# 파일 ${codegenReport.generatedFiles.length}개`
      : `정적 검증 오류 발생: ${codegenReport.issues.map(i => i.message).join(' | ')}`;

    renderCodeTabs();
  }

  function renderCodeTabs() {
    if (!codegenReport || !codegenReport.generatedFiles.length) return;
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

  // --- Live Telemetry Updates ---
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
    document.getElementById('scanCountVal').textContent = telemetry.scanCount.toLocaleString();

    const estopEl = document.getElementById('estopBadge');
    estopEl.textContent = telemetry.estopLatched ? 'E-STOP LATCHED' : 'NORMAL';
    estopEl.className = `metric-val ${telemetry.estopLatched ? 'badge-err' : 'badge-ok'}`;

    const pBadge = document.getElementById('packMlBadge');
    const stLower = telemetry.packMlState.toLowerCase();
    pBadge.textContent = telemetry.packMlState;
    pBadge.className = `packml-pill state-${stLower}`;

    // Alarm Banner
    const banner = document.getElementById('alarmBanner');
    if (telemetry.activeAlarms && telemetry.activeAlarms.length > 0) {
      const topAlm = telemetry.activeAlarms[0];
      banner.classList.remove('hidden');
      document.getElementById('alarmBannerText').textContent =
        `[ALARM #${topAlm.code}] ${topAlm.name} — ${topAlm.message} (원인 힌트: ${topAlm.causeHint})`;
    } else {
      banner.classList.add('hidden');
    }

    // Unit progress & active FSM node highlight
    if (telemetry.units && telemetry.units.length > 0) {
      const u = telemetry.units[0];
      const targetLot = telemetry.recipeParams?.TargetLotQuantity || 0;
      document.getElementById('unitProgressText').textContent =
        `Unit: ${u.unitId} | Active: ${u.activeStateId} (${u.stepElapsedMs}ms) | Lot Production: ${u.completedCycles} / ${targetLot} pcs | Last Tact: ${u.lastCycleTimeMs}ms`;
      updateActiveNodeHighlight(u.activeStateId);
    }

    // Digital Twin & Axis Readouts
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
          <span class="mono" style="font-weight:700">${io.id}</span>
          <span style="color:#94a3b8;margin-left:auto">${io.direction}${io.channel}</span>
        </div>
      `).join('');
    }

    // Sync fault checkboxes
    if (telemetry.faults) {
      document.querySelectorAll('[data-fault]').forEach(chk => {
        const key = chk.dataset.fault;
        if (typeof telemetry.faults[key] === 'boolean') {
          chk.checked = telemetry.faults[key];
        }
      });
    }

    // Event Logs
    const logEl = document.getElementById('eventLogConsole');
    if (logEl && telemetry.recentLogs) {
      logEl.innerHTML = telemetry.recentLogs.map(l => {
        const time = new Date(l.timestampUtc).toLocaleTimeString('ko-KR', { hour12: false });
        const cls = l.category === 'ALARM' ? 'alarm' : '';
        return `<div class="log-line ${cls}"><span class="ts">${time}</span><span class="cat">[${escapeHtml(l.category)}]</span>${escapeHtml(l.message)}</div>`;
      }).join('');
    }
  }

  function updateActiveNodeHighlight(activeId) {
    const currentId = activeId || telemetry?.units?.[0]?.activeStateId;
    document.querySelectorAll('.fsm-node').forEach(g => {
      g.classList.toggle('active-step', g.dataset.stateId === currentId);
    });
  }

  function showManualToast(msg, ok) {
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
