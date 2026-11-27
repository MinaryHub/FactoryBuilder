(() => {
  let project = null;
  let telemetry = null;
  let currentRole = 'Operator';
  let authToken = '';
  let lastHmiVisionId = '';

  async function init() {
    bindEvents();
    await loadProject();
    updateRoleUi();
    connectWs();
  }

  function bindEvents() {
    document.querySelectorAll('[data-packml]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await apiPost('/api/command/packml', { command: btn.dataset.packml });
        showToast(res.message || btn.dataset.packml, res.accepted !== false);
      });
    });

    document.getElementById('hmiRecipeSelect').addEventListener('change', async e => {
      const res = await apiPost('/api/command/recipe', { recipeId: e.target.value });
      if (!res.accepted && telemetry?.activeRecipeId) {
        e.target.value = telemetry.activeRecipeId;
      }
      showToast(res.message, res.accepted);
    });

    document.getElementById('hmiE84LoadBtn')?.addEventListener('click', async () => {
      const res = await apiPost('/api/logistics/e84/handoff', { direction: 'Load' });
      showToast(res.message || 'E84 Load 시작', res.accepted !== false);
    });

    document.getElementById('hmiE84UnloadBtn')?.addEventListener('click', async () => {
      const res = await apiPost('/api/logistics/e84/handoff', { direction: 'Unload' });
      showToast(res.message || 'E84 Unload 시작', res.accepted !== false);
    });

    document.getElementById('hmiRoleBtn').addEventListener('click', async () => {
      if (currentRole !== 'Operator') {
        if (authToken) {
          try { await apiPost('/api/auth/logout', {}); } catch { /* ignore */ }
        }
        currentRole = 'Operator';
        authToken = '';
        updateRoleUi();
        showToast('운전자(Operator) 보호 모드로 잠금 전환되었습니다.', true);
      } else {
        document.getElementById('pinInputDisplay').value = '';
        document.getElementById('pinModal').classList.remove('hidden');
      }
    });

    document.getElementById('closePinModalBtn').addEventListener('click', () => {
      document.getElementById('pinModal').classList.add('hidden');
    });

    document.querySelectorAll('[data-digit]').forEach(btn => {
      btn.addEventListener('click', () => {
        const inp = document.getElementById('pinInputDisplay');
        if (inp.value.length < 8) inp.value += btn.dataset.digit;
      });
    });

    document.getElementById('pinClearBtn').addEventListener('click', () => {
      document.getElementById('pinInputDisplay').value = '';
    });

    document.getElementById('pinSubmitBtn').addEventListener('click', submitPinLogin);
    document.getElementById('pinInputDisplay').addEventListener('keydown', e => {
      if (e.key === 'Enter') submitPinLogin();
    });
  }

  async function submitPinLogin() {
    const pin = document.getElementById('pinInputDisplay').value.trim();
    // 관리자 PIN을 먼저 시도하고, 아니면 엔지니어 PIN으로 판정한다 (PIN 값은 서버만 알고 있음).
    let res = await apiPost('/api/auth/login', { role: 'Admin', pin });
    if (!res.accepted) res = await apiPost('/api/auth/login', { role: 'Engineer', pin });
    if (res.accepted) {
      currentRole = res.role;
      authToken = res.token;
      document.getElementById('pinModal').classList.add('hidden');
      updateRoleUi();
      showToast(res.message, true);
    } else {
      showToast(res.message || 'PIN 인증 실패', false);
    }
  }

  function updateRoleUi() {
    const badge = document.getElementById('hmiRoleBadge');
    const btn = document.getElementById('hmiRoleBtn');
    const lockedBox = document.getElementById('hmiManualLockedBox');
    const ctrlBox = document.getElementById('hmiManualControlsBox');

    if (currentRole === 'Operator') {
      badge.textContent = '🔒 OPERATOR (운전자)';
      badge.className = 'role-badge operator';
      btn.textContent = '권한 잠금해제 (PIN)';
      lockedBox.classList.remove('hidden');
      ctrlBox.classList.add('hidden');
    } else {
      badge.textContent = `🔓 ${currentRole.toUpperCase()} (수동조작 활성)`;
      badge.className = 'role-badge';
      btn.textContent = '운전자 모드로 잠금';
      lockedBox.classList.add('hidden');
      ctrlBox.classList.remove('hidden');
    }
  }

  async function loadProject() {
    const resp = await fetch('/api/project');
    project = await resp.json();
    document.getElementById('hmiEquipTitle').textContent =
      `${project.equipment.name} [${project.equipment.domain}]`;

    const sel = document.getElementById('hmiRecipeSelect');
    sel.innerHTML = project.recipes.map(r => `<option value="${esc(r.id)}">${esc(r.name)} (${esc(r.id)})</option>`).join('');

    renderManualDrawer();
  }

  function renderManualDrawer() {
    if (!project) return;
    const box = document.getElementById('hmiManualControlsBox');
    const axisRows = project.axes.map(ax => `
      <div class="dev-row">
        <div><strong>${esc(ax.id)}</strong> <span style="color:#8b9bb8;font-size:11px;">${esc(ax.name)}</span></div>
        <div style="display:flex;gap:5px;flex-wrap:wrap;">
          ${ax.positions.map(p => `<button class="btn btn-sm btn-reset" data-m-kind="AxisMoveNamed" data-m-target="${esc(ax.id)}" data-m-arg="${esc(p.id)}">${esc(p.id)} (${p.target})</button>`).join('')}
        </div>
      </div>
    `).join('');

    const devRows = project.devices.map(d => {
      const btns = d.kind === 'DoubleActingCylinder'
        ? `<button class="btn btn-sm" data-m-kind="Cylinder" data-m-target="${esc(d.id)}" data-m-arg="Fwd">전진(Fwd)</button>
           <button class="btn btn-sm" data-m-kind="Cylinder" data-m-target="${esc(d.id)}" data-m-arg="Bwd">후진(Bwd)</button>`
        : `<button class="btn btn-sm" data-m-kind="Vacuum" data-m-target="${esc(d.id)}" data-m-arg="Suction">진공 ON</button>
           <button class="btn btn-sm" data-m-kind="Vacuum" data-m-target="${esc(d.id)}" data-m-arg="Release">진공 파기</button>`;
      return `<div class="dev-row"><strong>${esc(d.name)}</strong><div style="display:flex;gap:5px;">${btns}</div></div>`;
    }).join('');

    box.innerHTML = axisRows + devRows;
    box.querySelectorAll('[data-m-kind]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await apiPost('/api/command/manual', {
          kind: btn.dataset.mKind,
          target: btn.dataset.mTarget,
          argument: btn.dataset.mArg
        });
        showToast(res.message, res.accepted);
      });
    });
  }

  function connectWs() {
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const ws = new WebSocket(`${proto}//${location.host}/ws/telemetry`);
    ws.onmessage = ev => {
      telemetry = JSON.parse(ev.data);
      renderTelemetry();
    };
    ws.onclose = () => setTimeout(connectWs, 1500);
  }

  function renderTelemetry() {
    if (!telemetry) return;

    // If template switched in Studio, reload HMI project metadata automatically
    if (project && telemetry.units && telemetry.units.length !== project.units.length) {
      loadProject();
    }

    document.getElementById('hmiSubInfo').textContent =
      `비상정지: ${telemetry.estopLatched ? '걸림' : '정상'} · 스캔 #${telemetry.scanCount}`;

    const modeChip = document.getElementById('hmiModeChip');
    if (modeChip) {
      const isReal = !!telemetry.realPlantMode;
      modeChip.textContent = isReal ? '🏭 실장비' : '🧪 가상 설비';
      modeChip.className = `mono ${isReal ? 'badge-ok' : 'paused-tag'}`;
      modeChip.title = isReal
        ? '실장비 모드: 실제 PLC/필드버스 입출력으로 운전 중입니다.'
        : '가상 설비 모드: 센서·축 응답은 시뮬레이션 값입니다.';
    }
    const e84Bar = document.getElementById('hmiE84SimBar');
    if (e84Bar) {
      e84Bar.style.display = telemetry.realPlantMode ? 'none' : 'grid';
    }

    // 3-Color Tower Lamp
    const st = telemetry.packMlState;
    const hasAlarm = telemetry.estopLatched || (telemetry.activeAlarms && telemetry.activeAlarms.length > 0) || st === 'Aborted';
    const isRunning = st === 'Execute';
    document.getElementById('lampRed').classList.toggle('lit', hasAlarm);
    document.getElementById('lampGreen').classList.toggle('lit', !hasAlarm && isRunning);
    document.getElementById('lampAmber').classList.toggle('lit', !hasAlarm && !isRunning);

    const targetLot = telemetry.recipeParams?.TargetLotQuantity || 1;
    const pct = Math.min(100, Math.round((telemetry.productionCount / Math.max(1, targetLot)) * 100));
    const lotTarget = telemetry.recipeParams?.TargetLotQuantity || 0;
    document.getElementById('hmiLotText').textContent = lotTarget > 0
      ? `${telemetry.productionCount} / ${lotTarget}개`
      : `${telemetry.productionCount}개 (목표 없음)`;
    document.getElementById('hmiLotBar').style.width = `${pct}%`;

    const guard = window.PackMlGuard;
    const stEl = document.getElementById('hmiPackMlText');
    stEl.textContent = guard ? guard.stateLabel(st) : st;
    stEl.title = `PackML: ${st}`;
    stEl.style.color = { ok: '#4ade80', busy: '#7dd3fc', warn: '#fbbf24', err: '#f87171', stop: '#cbd5e1' }[guard?.stateTone(st)] || '#38bdf8';
    guard?.apply(st);
    const alarm0 = telemetry.activeAlarms?.[0] || null;
    const hintBox = document.getElementById('hmiRunHint');
    if (hintBox && guard) {
      document.getElementById('hmiRunHintText').textContent = guard.hint(st, { estopLatched: telemetry.estopLatched, alarm: alarm0 });
      hintBox.dataset.tone = alarm0 || telemetry.estopLatched ? 'err' : guard.stateTone(st);
    }
    document.getElementById('hmiTactText').textContent = `${(telemetry.lastCycleTimeMs || 0).toFixed(1)} ms`;
    document.getElementById('hmiUphText').textContent = `${(telemetry.estimatedUph || 0).toFixed(0)} UPH`;

    if (telemetry.allRecipes) {
      const sel = document.getElementById('hmiRecipeSelect');
      if (sel) {
        if (sel.options.length !== telemetry.allRecipes.length) {
          sel.innerHTML = telemetry.allRecipes.map(r => `<option value="${esc(r.id)}">${esc(r.name)} (${esc(r.id)})</option>`).join('');
        }
        if (telemetry.activeRecipeId && sel.value !== telemetry.activeRecipeId && document.activeElement !== sel) {
          sel.value = telemetry.activeRecipeId;
        }
      }
    }

    if (telemetry.gemControlState) {
      const gChip = document.getElementById('hmiGemChip');
      if (gChip) {
        const isRem = telemetry.gemControlState === 'OnlineRemote';
        gChip.textContent = isRem ? '🌐 GEM REMOTE' : (telemetry.gemControlState === 'OnlineLocal' ? '🏠 GEM LOCAL' : '⚫ GEM OFFLINE');
        gChip.className = `mono ${isRem ? 'badge-ok' : 'paused-tag'}`;
      }
    }

    const cChip = document.getElementById('hmiCarrierChip');
    if (cChip && telemetry.e84CarrierId !== undefined) {
      const hasCarrier = !!telemetry.e84CarrierPresent;
      const rfidOk = !telemetry.rfidTag || telemetry.rfidTag.verificationStatus === 'VERIFIED_PROCEED';
      const lotInfo = telemetry.rfidTag?.lotId ? ` · ${telemetry.rfidTag.lotId}` : '';
      cChip.textContent = hasCarrier
        ? `${rfidOk ? '📦' : '🚨'} LP1: ${telemetry.e84CarrierId}${lotInfo}`
        : '📭 LP1: EMPTY';
      cChip.className = `mono ${hasCarrier && rfidOk ? 'badge-ok' : (hasCarrier ? 'badge-err' : 'paused-tag')}`;
    }

    if (telemetry.oee) {
      const oChip = document.getElementById('hmiOeeChip');
      if (oChip) {
        oChip.textContent = `📊 OEE ${telemetry.oee.oeePct.toFixed(1)}% (${telemetry.oee.currentE10State})`;
        oChip.className = `mono ${telemetry.oee.oeePct >= 75 ? 'badge-ok' : 'paused-tag'}`;
      }
    }

    if (telemetry.fdcHealth) {
      const h = telemetry.fdcHealth.overallHealthScore;
      const chip = document.getElementById('hmiHealthChip');
      if (chip) {
        chip.textContent = `${h >= 85 ? '💚' : (h >= 70 ? '⚠️' : '🚨')} 설비 건강도 ${h.toFixed(0)}%`;
        chip.className = `mono ${h >= 80 ? 'badge-ok' : 'badge-err'}`;
      }
    }

    const banner = document.getElementById('hmiAlarmBanner');
    if (telemetry.activeAlarms?.length > 0) {
      const a = telemetry.activeAlarms[0];
      const sop = telemetry.oee?.activeSopGuides?.[0];
      const sopHint = sop ? ` | SOP: ${sop.checkSteps.join(' -> ')}` : ` — 조치 가이드: ${a.causeHint}`;
      banner.classList.remove('hidden');
      document.getElementById('hmiAlarmText').textContent =
        `🚨 [알람 #${a.code}] ${a.message}${sopHint}`;
    } else {
      banner.classList.add('hidden');
    }

    document.getElementById('hmiAxisReadout').innerHTML = (telemetry.axes || []).map(ax => `
      <div class="axis-mini">
        <div class="axis-mini-top">
          <span>${esc(ax.id)}</span>
          <span style="color:${ax.isBusy ? '#fbbf24' : '#4ade80'}">${ax.isBusy ? 'MOVING' : 'IN-POS'}</span>
        </div>
        <div class="axis-mini-pos">${ax.actualPos.toFixed(2)} ${esc(ax.unit)}</div>
      </div>
    `).join('');

    const devBox = document.getElementById('hmiDeviceReadout');
    if (devBox) {
      const cylCards = (telemetry.cylinders || []).map(c => {
        const pct = Math.round((c.strokeRatio || 0) * 100);
        const stLbl = c.isFwdSensor ? 'FWD' : (c.isBwdSensor ? 'BWD' : `${pct}%`);
        const stColor = c.isFwdSensor ? '#38bdf8' : (c.isBwdSensor ? '#94a3b8' : '#fbbf24');
        return `
          <div class="device-mini-card">
            <div class="device-mini-top">
              <span>🔧 ${esc(c.id)}</span>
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
              <span>🌀 ${esc(v.id)}</span>
              <span style="color:${on ? '#4ade80' : '#94a3b8'}">${on ? 'VAC ON' : 'VAC OFF'}</span>
            </div>
            <div class="mono" style="font-size:11.5px;color:#cbd5e1;margin-top:3px;">${Number(v.pressureKpa || 0).toFixed(1)} kPa</div>
          </div>`;
      });
      devBox.innerHTML = [...cylCards, ...vacCards].join('');
    }

    document.getElementById('hmiUnitsGrid').innerHTML = telemetry.units.map(u => `
      <div class="axis-mini" style="padding:10px 12px;">
        <div style="font-weight:800;font-size:13px;color:#e2e8f0;">${esc(u.unitName)}</div>
        <div class="mono" style="color:#38bdf8;margin-top:4px;font-size:12.5px;">▶ ${esc(u.activeStateId)} (${esc(u.activeStateName)})</div>
        <div class="mono" style="color:#94a3b8;font-size:11px;margin-top:4px;">경과: ${u.stepElapsedMs}ms | 완료: ${u.completedCycles}회</div>
      </div>
    `).join('');

    if (telemetry.visionLatest) {
      const v = telemetry.visionLatest;
      const stv = telemetry.visionStats || { total: 1, pass: 1, ng: 0 };
      const yPct = ((stv.pass / Math.max(1, stv.total)) * 100).toFixed(1);
      const vdEl = document.getElementById('hmiVisionVerdict');
      if (vdEl) {
        vdEl.textContent = `[${v.inspectionId}] ${v.passed ? '✅ VISION PASS' : '🚨 VISION NG'} — ${v.verdictCode}`;
        vdEl.style.color = v.passed ? '#4ade80' : '#f87171';
      }
      const offEl = document.getElementById('hmiVisionOffsets');
      if (offEl) offEl.textContent = `ΔX: ${v.offsetDxMm.toFixed(3)}mm | ΔY: ${v.offsetDyMm.toFixed(3)}mm | Δθ: ${v.offsetDThetaDeg.toFixed(2)}°`;
      const yldEl = document.getElementById('hmiVisionYield');
      if (yldEl) yldEl.textContent = `ZNCC ${(Math.min(v.primaryScore, v.secondaryScore) * 100).toFixed(1)}% | 수율 ${yPct}% (OK ${stv.pass} / NG ${stv.ng})`;
      if (v.inspectionId !== lastHmiVisionId) {
        lastHmiVisionId = v.inspectionId;
        const img = document.getElementById('hmiVisionImg');
        if (img) img.src = `/api/vision/latest.bmp?id=${encodeURIComponent(v.inspectionId)}&t=${Date.now()}`;
      }
    }
  }

  async function apiPost(url, body) {
    const headers = {
      'Content-Type': 'application/json',
      'X-FB-Role': currentRole
    };
    if (authToken) headers['X-FB-Token'] = authToken;
    const resp = await fetch(url, { method: 'POST', headers, body: JSON.stringify(body) });
    return resp.json();
  }

  function showToast(msg, ok) {
    const el = document.getElementById('hmiToast');
    el.textContent = msg;
    el.className = `toast ${ok ? 'ok' : 'err'}`;
    el.classList.remove('hidden');
  }

  function esc(s) {
    return String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }

  window.addEventListener('DOMContentLoaded', init);
})();
