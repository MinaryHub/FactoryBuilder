(() => {
  let project = null;
  let telemetry = null;
  let currentRole = 'Operator';
  let authToken = '';
  let lastHmiVisionId = '';
  let projectRevision = null; // 화면이 불러온 프로젝트 내용의 지문. Studio에서 저장하면 달라진다
  let loadingProject = false;
  let jogStep = 1;
  let toastTimer = null;

  function init() {
    bindEvents();
    updateRoleUi();
    // 프로젝트는 첫 텔레메트리가 오면 불러온다 — 서버가 늦게 켜져도 화면이 저절로 살아난다
    FBOps.connect({
      onData: data => { telemetry = data; renderTelemetry(); },
      onStatus: online => {
        document.getElementById('hmiOffline').classList.toggle('hidden', online);
        if (online) return;
        document.getElementById('hmiPackMlText').textContent = '연결 끊김';
        document.getElementById('hmiPackMlText').style.color = '#f87171';
        document.getElementById('hmiRunHintText').textContent = '서버와 연결이 끊겼습니다. 다시 연결하는 중입니다…';
        ['lampRed', 'lampAmber', 'lampGreen'].forEach(id => document.getElementById(id).classList.remove('lit'));
      }
    });
  }

  function bindEvents() {
    FBOps.bindOps({ send: apiPost, toast: showToast });
    document.getElementById('hmiToast').addEventListener('click', e => e.currentTarget.classList.add('hidden'));
    const history = FBHistory.mount(document.getElementById('hmiHistoryView'));
    const overlay = document.getElementById('hmiHistory');
    document.getElementById('hmiHistoryBtn').addEventListener('click', () => { overlay.classList.remove('hidden'); history.show(); });
    document.getElementById('hmiHistoryClose').addEventListener('click', () => overlay.classList.add('hidden'));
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
        if (authToken) await apiPost('/api/auth/logout', {});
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
    if (!res.accepted && !res.unreachable) res = await apiPost('/api/auth/login', { role: 'Engineer', pin });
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
    projectRevision = resp.headers.get('X-FB-Revision') || '';
    document.getElementById('hmiEquipTitle').textContent =
      `${project.equipment.name} [${project.equipment.domain}]`;

    const sel = document.getElementById('hmiRecipeSelect');
    sel.innerHTML = project.recipes.map(r => `<option value="${esc(r.id)}">${esc(r.name)} (${esc(r.id)})</option>`).join('');

    renderManualDrawer();
  }

  function renderManualDrawer() {
    if (!project) return;
    const box = document.getElementById('hmiManualControlsBox');
    const btn = (kind, target, arg, label, cls = '') => `<button class="btn btn-sm ${cls}" data-m-kind="${kind}" data-m-target="${esc(target)}" data-m-arg="${esc(arg)}">${label}</button>`;
    const stepRow = `
      <div class="dev-row jog-steps">
        <div>한 번에 움직일 거리</div>
        <div style="display:flex;gap:5px;">${[0.01, 0.1, 1, 10].map(v => `<button class="btn btn-sm" data-jog-step="${v}" aria-pressed="${v === jogStep}">${v}</button>`).join('')}</div>
      </div>`;
    const axisRows = project.axes.map(ax => `
      <div class="dev-row">
        <div><strong>${esc(ax.id)}</strong> <span style="color:#8b9bb8;font-size:11px;">${esc(ax.name)}</span></div>
        <div style="display:flex;gap:5px;flex-wrap:wrap;justify-content:flex-end;">
          ${btn('AxisHome', ax.id, '', '원점')}
          ${btn('AxisMoveRel', ax.id, '-', '◀ −')}
          ${btn('AxisMoveRel', ax.id, '+', '+ ▶')}
          ${btn('AxisStop', ax.id, '', '멈춤', 'btn-stop')}
          ${ax.positions.map(p => btn('AxisMoveNamed', ax.id, p.id, `${esc(p.id)} (${p.target})`, 'btn-reset')).join('')}
        </div>
      </div>
    `).join('');

    const devRows = project.devices.map(d => {
      const btns = /cylinder/i.test(d.kind)
        ? btn('Cylinder', d.id, 'Fwd', '전진') + btn('Cylinder', d.id, 'Bwd', '후진')
        : btn('Vacuum', d.id, 'Suction', '흡착') + btn('Vacuum', d.id, 'Release', '파기') + btn('Vacuum', d.id, 'Off', '끄기');
      return `<div class="dev-row"><strong>${esc(d.name)}</strong><div style="display:flex;gap:5px;">${btns}</div></div>`;
    }).join('');

    box.innerHTML = stepRow + axisRows + devRows;
    box.querySelectorAll('[data-jog-step]').forEach(b => {
      b.addEventListener('click', () => {
        jogStep = +b.dataset.jogStep;
        box.querySelectorAll('[data-jog-step]').forEach(x => x.setAttribute('aria-pressed', String(x === b)));
      });
    });
    box.querySelectorAll('[data-m-kind]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const res = await apiPost('/api/command/manual', {
          kind: btn.dataset.mKind,
          target: btn.dataset.mTarget,
          argument: btn.dataset.mKind === 'AxisMoveRel' ? `${btn.dataset.mArg === '-' ? '-' : ''}${jogStep}` : btn.dataset.mArg
        });
        showToast(res.message, res.accepted);
      });
    });
  }

  function renderTelemetry() {
    if (!telemetry) return;

    // Studio에서 저장하거나 다른 프로젝트를 열면 이 화면도 새 내용으로 바꾼다
    if (telemetry.projectRevision !== projectRevision && !loadingProject) {
      loadingProject = true;
      loadProject().catch(() => { /* 다음 텔레메트리 때 다시 시도 */ }).finally(() => { loadingProject = false; });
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
    // 실제 설비의 타워램프로 나가는 값과 같은 값을 보여 준다
    const tower = telemetry.signalTower || {};
    document.getElementById('lampRed').classList.toggle('lit', !!tower.red);
    document.getElementById('lampAmber').classList.toggle('lit', !!tower.yellow);
    document.getElementById('lampGreen').classList.toggle('lit', !!tower.green);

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
    FBOps.syncOps(telemetry);
    const alarm0 = telemetry.activeAlarms?.[0] || null;
    const hintBox = document.getElementById('hmiRunHint');
    if (hintBox && guard) {
      document.getElementById('hmiRunHintText').textContent = guard.hint(st, { estopLatched: telemetry.estopLatched, alarm: alarm0, startBlockers: telemetry.startBlockers, cycleStop: telemetry.cycleStopRequested });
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
        const has = telemetry.fdcHealth.hasData !== false;
        chip.textContent = !has ? '설비 건강도 측정 안 함' : `${h >= 85 ? '💚' : (h >= 70 ? '⚠️' : '🚨')} 설비 건강도 ${h.toFixed(0)}%`;
        chip.className = `mono ${!has ? 'paused-tag' : h >= 80 ? 'badge-ok' : 'badge-err'}`;
      }
    }

    const banner = document.getElementById('hmiAlarmBanner');
    if (telemetry.activeAlarms?.length > 0) {
      banner.classList.remove('hidden');
      const sop = telemetry.oee?.activeSopGuides?.[0];
      FBOps.setHtml(document.getElementById('hmiAlarmText'),
        `<ul class="alarm-list">${FBOps.alarmList(telemetry)}</ul>${sop ? `<small>조치 순서: ${sop.checkSteps.map(esc).join(' → ')}</small>` : ''}`);
    } else {
      banner.classList.add('hidden');
    }

    document.getElementById('hmiAxisReadout').innerHTML = (telemetry.axes || []).map(ax => `
      <div class="axis-mini">
        <div class="axis-mini-top">
          <span>${esc(ax.id)}</span>
          <span style="color:${ax.isBusy || !ax.isHomed ? '#fbbf24' : '#4ade80'}">${ax.isBusy ? '이동 중' : ax.isHomed ? '멈춤' : '원점 없음'}</span>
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
            <div class="mono" style="font-size:11.5px;color:#cbd5e1;margin-top:3px;">${v.pressureMeasured === false ? '압력 측정 안 함' : `${Number(v.pressureKpa || 0).toFixed(1)} kPa`}</div>
          </div>`;
      });
      devBox.innerHTML = [...cylCards, ...vacCards].join('');
    }

    document.getElementById('hmiUnitsGrid').innerHTML = telemetry.units.map(u => `
      <div class="axis-mini" style="padding:10px 12px;">
        <div style="font-weight:800;font-size:13px;color:#e2e8f0;">${esc(u.unitName)}</div>
        <div class="mono" style="color:#38bdf8;margin-top:4px;font-size:12.5px;">▶ ${esc(u.activeStateId)} (${esc(u.activeStateName)})</div>
        <div class="mono" style="color:#94a3b8;font-size:11px;margin-top:4px;">경과: ${(u.stepElapsedMs / 1000).toFixed(1)}초 | 완료: ${u.completedCycles}회</div>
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

  const apiPost = (url, body) => FBOps.post(url, body, { 'X-FB-Role': currentRole, ...(authToken ? { 'X-FB-Token': authToken } : {}) });

  function showToast(msg, ok) {
    const el = document.getElementById('hmiToast');
    el.textContent = msg;
    el.className = `toast ${ok ? 'ok' : 'err'}`;
    el.classList.remove('hidden');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.add('hidden'), ok ? 6000 : 15000);
  }

  function esc(s) {
    return String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }

  window.addEventListener('DOMContentLoaded', init);
})();
