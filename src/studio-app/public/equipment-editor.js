// 설비 구성 편집기: 축·기구·I/O·신호·알람·레시피·유닛을 추가·복사·이름 변경·삭제한다.
// 이름을 바꾸면 조건식·인터락·배선·스텝이 함께 바뀌고(project-refs.js), 저장 전에 서버 검증 결과를 바로 보여 준다.
(() => {
  let host = null;
  let section = 'axes';
  let ioFilter = '';
  let openRow = null;      // 사용처를 펼친 행 { section, index, deleting }
  let issues = [];
  let validateTimer = null;
  let validateSeq = 0;
  let refreshTimer = null;

  const $ = id => document.getElementById(id);
  const P = () => host.getProject();
  const esc = v => host.escapeHtml(v ?? '').replace(/'/g, '&#39;');
  const same = (a, b) => FBRefs.same(a, b);
  const NAME_OK = /^[\p{L}_][\p{L}\p{Nd}_]*$/u;

  const BINDINGS = {
    DoubleActingCylinder: [['fwdDo', 'DO', '전진 출력'], ['bwdDo', 'DO', '후진 출력'], ['fwdDi', 'DI', '전진 센서'], ['bwdDi', 'DI', '후진 센서']],
    VacuumPad: [['suctionDo', 'DO', '흡착 출력'], ['blowDo', 'DO', '파기 출력'], ['vacSensorDi', 'DI', '진공 센서'], ['pressureAi', 'AI', '압력 (선택)']]
  };
  const MAX_CHANNEL = { DI: 256, DO: 256, AI: 32, AO: 32 };

  // ---- 표 정의: key는 '점'으로 안쪽 필드를 가리킨다 ----
  const alarmOptions = () => [[0, '없음'], ...(P().alarms || []).map(a => [a.code, `${a.code} ${a.name}`])];
  const col = (key, label, type, extra = {}) => ({ key, label, type, ...extra });
  const SECTIONS = {
    equipment: { label: '설비 기본', path: 'equipment' },
    axes: {
      label: '축', path: 'axes', kind: 'axis', word: '축', identifier: true,
      hint: '포지션(티칭 위치)은 [티칭 · 수동 조작] 화면에서 정합니다. 원점 순서는 작은 번호가 먼저이고, 같은 번호는 함께 움직입니다. 보통 Z축을 먼저 보냅니다.',
      cols: [
        col('axisIndex', '축 번호', 'int', { min: 0, max: 15, tip: '모션 보드·가상 설비의 축 번호 (0~15). 축마다 달라야 합니다.' }),
        col('name', '설명', 'text', { wide: true }), col('unit', '단위', 'text', { short: true, list: ['mm', 'deg', 'um'] }),
        col('softLimitNeg', '최소 위치', 'num'), col('softLimitPos', '최대 위치', 'num'),
        col('maxVelocity', '최대 속도', 'num', { min: 0 }), col('maxAccel', '최대 가속도', 'num', { min: 0 }),
        col('inPositionWindow', '도착 허용 오차', 'num', { min: 0 }), col('homeOrder', '원점 순서', 'int', { min: 0 })
      ]
    },
    devices: {
      label: '실린더·진공', path: 'devices', kind: 'device', word: '기구', identifier: true,
      hint: '기구를 추가하면 필요한 I/O도 빈 채널에 함께 만들어 연결합니다.',
      cols: [
        col('kind', '종류', 'select', { options: () => [['DoubleActingCylinder', '실린더 (양방향)'], ['VacuumPad', '진공 패드']] }),
        col('name', '설명', 'text', { wide: true }), col('bindings', '연결된 I/O', 'bindings'),
        col('timing.timeoutMs', '제한시간(ms)', 'int', { min: 0 }), col('timing.timeoutAlarmCode', '시간 초과 알람', 'select', { options: alarmOptions, num: true }),
        col('timing.simResponseMs', '가상 응답(ms)', 'int', { min: 0, tip: '가상 설비에서 움직이는 데 걸리는 시간' }),
        col('retractBeforeHoming', '원점 전에 후진', 'bool', { tip: '축이 움직이기 전에 실린더를 먼저 후진시키고 센서로 확인합니다. 실린더가 나와 있으면 축과 부딪치는 설비에서 켜세요.', when: d => d.kind === 'DoubleActingCylinder' })
      ]
    },
    io: {
      label: 'I/O', path: 'ioPoints', kind: 'io', word: 'I/O', identifier: true,
      hint: '통신 드라이버와 PLC 주소는 [PLC · 통신] 화면에서 정합니다. 아날로그 값 = 원시값 ÷ 배율 + 오프셋.',
      cols: [
        col('direction', '방향', 'select', { options: () => [['DI', 'DI 입력'], ['DO', 'DO 출력'], ['AI', 'AI 아날로그 입력'], ['AO', 'AO 아날로그 출력']] }),
        col('channel', '채널', 'int', { min: 0 }), col('description', '설명', 'text', { wide: true }),
        col('defaultSimValue', '가상 초기값', 'num', { tip: '가상 설비를 켰을 때의 값. B접점 센서는 1로 둡니다.' }),
        col('scale', '배율', 'num', { when: x => /^A/.test(x.direction) }), col('offset', '오프셋', 'num', { when: x => /^A/.test(x.direction) })
      ]
    },
    signals: {
      label: '유닛 신호', path: 'handshakeSignals', kind: 'signal', word: '신호', identifier: true,
      hint: '유닛끼리 주고받는 ON/OFF 신호입니다. [신호 켜기/끄기] 스텝이 쓰고, 넘어가는 조건에서 읽습니다.',
      cols: [col('description', '설명', 'text', { wide: true }), col('initialValue', '시작할 때 켜짐', 'bool')]
    },
    alarms: {
      label: '알람', path: 'alarms', kind: 'alarm', word: '알람', idKey: 'code',
      hint: '경고는 화면에만 알리고, 중알람은 설비를 멈추며, 비상은 출력을 모두 끕니다.',
      cols: [
        col('name', '이름', 'text'),
        col('severity', '등급', 'select', { options: () => [['Warning', '경고'], ['Heavy', '중알람'], ['CriticalAbort', '비상 (출력 차단)']] }),
        col('message', '작업자에게 보일 내용', 'text', { wide: true }), col('causeHint', '원인·점검 방법', 'text', { wide: true }),
        col('recoveryOptions', '복구 방법', 'recovery')
      ]
    },
    recipes: { label: '레시피', path: 'recipes', kind: 'recipe', word: '레시피' },
    units: {
      label: '유닛', path: 'units', kind: 'unit', word: '유닛',
      hint: '스텝은 [동작 순서] 화면에서 편집합니다. 유닛은 위에 있는 것부터 차례로 처리합니다.',
      cols: [
        col('name', '설명', 'text', { wide: true }),
        col('initialStateId', '시작 스텝', 'select', { options: u => (u.states || []).map(s => [s.id, `${s.id} ${s.name}`]) }),
        col('states', '스텝 수', 'count')
      ]
    }
  };

  const listOf = key => { const p = P(); const k = SECTIONS[key].path; return (p[k] = p[k] || []); };
  const idOf = (key, item) => item[SECTIONS[key].idKey || 'id'];
  const getPath = (o, path) => path.split('.').reduce((x, k) => x?.[k], o);
  const setPath = (o, path, v) => {
    const keys = path.split('.');
    const last = keys.pop();
    keys.reduce((x, k) => (x[k] = x[k] || {}), o)[last] = v;
  };
  const usages = (key, item) => (SECTIONS[key].kind && !['unit', 'recipe'].includes(SECTIONS[key].kind) ? FBRefs.find(P(), SECTIONS[key].kind, idOf(key, item)) : []);

  function uniqueId(list, base, idKey = 'id') {
    const taken = v => list.some(x => same(x[idKey], v));
    if (!taken(base)) return base;
    const stem = base.replace(/_?\d+$/, '') || base;
    for (let n = 2; ; n++) if (!taken(`${stem}_${n}`)) return `${stem}_${n}`;
  }
  function freeChannel(direction, extra = []) {
    const used = new Set([...(P().ioPoints || []), ...extra].filter(x => x.direction === direction).map(x => x.channel));
    for (let n = 0; n < MAX_CHANNEL[direction]; n++) if (!used.has(n)) return n;
    return -1;
  }
  /** 새 I/O를 빈 채널에 만든다. 채널이 없으면 null. */
  function newIo(id, direction, description, defaultSimValue = 0) {
    const channel = freeChannel(direction);
    if (channel < 0) return null;
    const io = { id: uniqueId(P().ioPoints, id), direction, channel, description, defaultSimValue, scale: 1, offset: 0 };
    P().ioPoints.push(io);
    return io;
  }

  // ---- 바꾼 뒤 처리 ----
  function changed(label, { redraw = true, coalesce } = {}) {
    host.markDirty(true, label, coalesce);
    if (redraw) render();
    clearTimeout(refreshTimer);
    refreshTimer = setTimeout(() => host.refreshPanels(), 250);
  }

  function checkName(key, value, list, current) {
    const s = SECTIONS[key];
    if (!value) return `${s.word} 이름을 비울 수 없습니다.`;
    if (list.some(x => x !== current && same(idOf(key, x), value))) return `'${value}' 이름은 이미 있습니다.`;
    if (key === 'alarms') return Number.isInteger(+value) && +value > 0 ? null : '알람 번호는 1 이상의 숫자여야 합니다.';
    if (s.identifier && !NAME_OK.test(value)) return '이름에는 글자·숫자·밑줄(_)만 쓰고, 숫자로 시작하지 마세요. 조건식에서 읽을 수 없습니다.';
    if (s.identifier) {
      const others = Object.keys(SECTIONS).filter(k => SECTIONS[k].identifier && k !== key);
      for (const k of others) if (listOf(k).some(x => same(x.id, value))) return `'${value}'는 ${SECTIONS[k].word} 이름으로 쓰고 있습니다. 조건식에서 구분되지 않으니 다른 이름을 쓰세요.`;
    }
    return null;
  }

  function renameItem(key, index, raw, input) {
    const list = listOf(key);
    const item = list[index];
    const idKey = SECTIONS[key].idKey || 'id';
    const from = item[idKey];
    const value = raw.trim();
    if (String(from) === value) { input.value = from; return; }
    const problem = checkName(key, value, list, item);
    if (problem) { host.showToast(problem, false); input.value = from; return; }
    item[idKey] = idKey === 'code' ? +value : value;
    const kind = SECTIONS[key].kind;
    const n = ['unit', 'recipe'].includes(kind) ? 0 : FBRefs.rename(P(), kind, from, value);
    changed(`${SECTIONS[key].word} 이름 변경 (${from} → ${value})`);
    host.showToast(`${from} → ${value}${n ? ` · 쓰이는 ${n}곳도 함께 바꿨습니다.` : ''}`, true);
  }

  // ---- 추가 · 복사 · 삭제 ----
  const bindNewIo = dev => {
    const made = [];
    for (const [role, dir, label] of BINDINGS[dev.kind]) {
      if (role === 'pressureAi' || dev.bindings[role]) continue;
      const suffix = { fwdDo: 'Fwd', bwdDo: 'Bwd', fwdDi: 'Fwd', bwdDi: 'Bwd', suctionDo: 'Suction', blowDo: 'Blow', vacSensorDi: 'VacOk' }[role];
      const io = newIo(`${dir}_${dev.id.replace(/^(Cyl|Vac)_/i, '')}${suffix}`, dir, `${dev.name || dev.id} ${label}`, role === 'bwdDi' ? 1 : 0);
      if (!io) { host.showToast(`${dir} 채널이 가득 차서 ${label} I/O를 만들지 못했습니다.`, false); continue; }
      dev.bindings[role] = io.id;
      made.push(io.id);
    }
    return made;
  };

  const CREATE = {
    axes: list => {
      const used = new Set(list.map(a => a.axisIndex));
      const axisIndex = [...Array(16).keys()].find(n => !used.has(n));
      if (axisIndex === undefined) return '축은 16개까지 쓸 수 있습니다.';
      return {
        id: uniqueId(list, `Axis_${axisIndex + 1}`), axisIndex, name: '새 축', unit: 'mm', softLimitNeg: -5, softLimitPos: 300, maxVelocity: 500, maxAccel: 3000,
        inPositionWindow: 0.05, homeOrder: 0, positions: [{ id: 'Pos_Ready', target: 0, velocity: 100, description: '대기 위치' }]
      };
    },
    devices: list => {
      const dev = { id: uniqueId(list, 'Cyl_New'), kind: 'DoubleActingCylinder', name: '새 실린더', bindings: {}, timing: { simResponseMs: 150, timeoutMs: 1500, timeoutAlarmCode: list.find(d => d.timing?.timeoutAlarmCode)?.timing.timeoutAlarmCode || P().alarms?.[0]?.code || 0 }, retractBeforeHoming: false };
      const made = bindNewIo(dev);
      if (made.length) host.showToast(`I/O ${made.length}점도 함께 만들었습니다: ${made.join(', ')}`, true);
      return dev;
    },
    io: () => {
      const direction = MAX_CHANNEL[ioFilter] ? ioFilter : 'DI';
      const channel = freeChannel(direction);
      if (channel < 0) return `${direction} 채널이 가득 찼습니다.`;
      return { id: uniqueId(P().ioPoints, `${direction}_New${channel}`), direction, channel, description: '', defaultSimValue: 0, scale: 1, offset: 0 };
    },
    signals: list => ({ id: uniqueId(list, 'HS_New'), description: '', initialValue: false }),
    alarms: list => {
      let code = 9001;
      while (list.some(a => a.code === code)) code++;
      return { code, name: `ALM_USER_${code}`, severity: 'Heavy', message: '새 알람 — 작업자에게 보일 내용을 적으세요.', causeHint: '', recoveryOptions: ['Retry', 'Abort'] };
    },
    units: list => ({
      id: uniqueId(list, 'Unit_New'), name: '새 유닛', initialStateId: 'S00_Wait',
      states: [{ id: 'S00_Wait', name: '대기', nodeType: 'Initial', position: { x: 40, y: 36 }, action: { command: 'None', target: '', argument: '', scriptPreview: '' }, timeoutMs: 0, timeoutAlarmCode: 0, transitions: [] }]
    })
  };

  function addItem(key) {
    const list = listOf(key);
    const item = CREATE[key](list);
    if (typeof item === 'string') return host.showToast(item, false);
    list.push(item);
    changed(`${SECTIONS[key].word} 추가 (${idOf(key, item)})`);
    focusRow(key, list.length - 1);
  }

  function copyItem(key, index) {
    const list = listOf(key);
    const item = JSON.parse(JSON.stringify(list[index]));
    const from = idOf(key, item);
    if (key === 'alarms') { while (list.some(a => a.code === item.code)) item.code++; }
    else item.id = uniqueId(list, `${from}_Copy`);
    if (key === 'axes') {
      const used = new Set(list.map(a => a.axisIndex));
      item.axisIndex = [...Array(16).keys()].find(n => !used.has(n)) ?? -1;
      if (item.axisIndex < 0) return host.showToast('축은 16개까지 쓸 수 있습니다.', false);
      delete item.motion; // PLC 신호·레지스터를 두 축이 함께 쓰면 안 된다
    }
    if (key === 'io') {
      item.channel = freeChannel(item.direction);
      if (item.channel < 0) return host.showToast(`${item.direction} 채널이 가득 찼습니다.`, false);
      delete item.driverId; delete item.address;
    }
    if (key === 'devices') {
      item.bindings = {};
      const made = bindNewIo(item);
      host.showToast(`새 I/O ${made.length}점을 만들어 연결했습니다.`, true);
    }
    list.splice(index + 1, 0, item);
    changed(`${SECTIONS[key].word} 복사 (${from})`);
    focusRow(key, index + 1);
  }

  function deleteItem(key, index, confirmed) {
    const list = listOf(key);
    const item = list[index];
    if (key === 'units' && list.length === 1) return host.showToast('유닛은 하나 이상 있어야 합니다.', false);
    const uses = usages(key, item);
    const steps = key === 'units' ? item.states?.length || 0 : 0;
    if (!confirmed && (uses.length || steps > 1)) { openRow = { section: key, index, deleting: true }; return render(); }
    openRow = null;
    list.splice(index, 1);
    if (key === 'units') host.unitDeleted(index);
    changed(`${SECTIONS[key].word} 삭제 (${idOf(key, item)})`);
    host.showToast(`${idOf(key, item)} 삭제 — [실행 취소]로 되돌릴 수 있습니다.`, true);
  }

  function moveItem(key, index, by) {
    const list = listOf(key);
    const to = index + by;
    if (to < 0 || to >= list.length) return;
    [list[index], list[to]] = [list[to], list[index]];
    if (key === 'units') host.unitsSwapped(index, to);
    changed(`${SECTIONS[key].word} 순서 변경`);
  }

  function setField(key, index, path, el) {
    const item = listOf(key)[index];
    const c = SECTIONS[key].cols.find(x => x.key === path);
    let v = el.type === 'checkbox' ? el.checked : el.value;
    if (c.type === 'int' || c.type === 'num' || c.num) {
      v = c.type === 'int' ? parseInt(el.value, 10) : parseFloat(el.value);
      if (!Number.isFinite(v)) { host.showToast(`${c.label}에는 숫자를 적으세요.`, false); el.value = getPath(item, path) ?? 0; return; }
      if (c.min !== undefined && v < c.min) { host.showToast(`${c.label}은(는) ${c.min} 이상이어야 합니다.`, false); el.value = getPath(item, path) ?? c.min; return; }
      if (c.max !== undefined && v > c.max) { host.showToast(`${c.label}은(는) ${c.max} 이하여야 합니다.`, false); el.value = getPath(item, path) ?? c.max; return; }
    }
    if (getPath(item, path) === v) return;
    if (key === 'units' && path === 'initialStateId') setInitialStep(item, v);
    else setPath(item, path, v);
    let redraw = c.type === 'select';
    if (key === 'io' && path === 'direction') {
      // 방향을 바꾸면 그 방향에서 비어 있는 채널로 옮기고, 방향에 맞지 않는 PLC 주소는 지운다
      if (listOf('io').some(x => x !== item && x.direction === v && x.channel === item.channel)) item.channel = freeChannel(v, [{ ...item, direction: '' }]);
      delete item.address;
    }
    if (key === 'devices' && path === 'kind') {
      const roles = BINDINGS[v].map(b => b[0]);
      item.bindings = Object.fromEntries(Object.entries(item.bindings || {}).filter(([r]) => roles.includes(r)));
      const made = bindNewIo(item);
      if (item.name === '새 실린더' || item.name === '새 진공 패드') item.name = v === 'VacuumPad' ? '새 진공 패드' : '새 실린더';
      if (made.length) host.showToast(`I/O ${made.length}점을 만들어 연결했습니다. 쓰지 않게 된 I/O는 I/O 표에서 지우세요.`, true);
      redraw = true;
    }
    changed(`${SECTIONS[key].word} ${c.label} 변경 (${idOf(key, item)})`, { redraw });
  }

  /** 유닛의 시작 스텝을 바꾼다. 화면에 보이는 스텝 종류도 함께 맞춘다. */
  function setInitialStep(unit, stateId) {
    for (const st of unit.states) {
      if (st.id === stateId) st.nodeType = 'Initial';
      else if (st.nodeType === 'Initial') st.nodeType = (st.action?.command || 'None') === 'None' ? 'Wait' : 'Action';
    }
    unit.initialStateId = stateId;
  }

  // ---- 화면 ----
  const option = (v, label, cur) => `<option value="${esc(v)}" ${String(v) === String(cur ?? '') ? 'selected' : ''}>${esc(label)}</option>`;
  function selectHtml(attrs, options, cur) {
    const known = options.some(([v]) => String(v) === String(cur ?? ''));
    return `<select class="inline-input" ${attrs}>${known ? '' : option(cur ?? '', cur ? `⚠ ${cur} (없음)` : '선택…', cur)}${options.map(([v, l]) => option(v, l, cur)).join('')}</select>`;
  }

  function cellHtml(key, item, index, c) {
    if (c.when && !c.when(item)) return '<td class="eq-na">—</td>';
    const v = getPath(item, c.key);
    const attrs = `data-eq-field="${c.key}" data-i="${index}" aria-label="${esc(idOf(key, item))} ${esc(c.label)}"`;
    switch (c.type) {
      case 'int': case 'num': return `<td><input class="inline-input mono eq-num" type="number" step="any" ${attrs} value="${esc(v ?? 0)}"></td>`;
      case 'bool': return `<td class="eq-center"><input type="checkbox" ${attrs} ${v ? 'checked' : ''}></td>`;
      case 'select': return `<td>${selectHtml(attrs, c.options(item), v)}</td>`;
      case 'count': return `<td class="mono eq-center">${(v || []).length}</td>`;
      case 'bindings':
        return `<td><div class="eq-binds">${(BINDINGS[item.kind] || []).map(([role, dir, label]) => {
          const points = (P().ioPoints || []).filter(x => x.direction === dir).map(x => [x.id, x.id]);
          return `<label><span>${label}</span>${selectHtml(`data-eq-bind="${role}" data-i="${index}" aria-label="${esc(item.id)} ${label}"`, role === 'pressureAi' ? [['', '없음'], ...points] : points, item.bindings?.[role])}</label>`;
        }).join('')}</div></td>`;
      case 'recovery':
        return `<td><div class="eq-recovery">${[['Retry', '재시도'], ['Ignore', '무시'], ['Abort', '중단']].map(([r, l]) =>
          `<label><input type="checkbox" data-eq-recovery="${r}" data-i="${index}" ${(v || []).includes(r) ? 'checked' : ''}>${l}</label>`).join('')}</div></td>`;
      default: return `<td class="${c.wide ? 'eq-wide' : ''}"><input class="inline-input ${c.short ? 'eq-short' : ''}" ${attrs} ${c.list ? `list="eqList_${c.key}"` : ''} value="${esc(v ?? '')}"></td>`;
    }
  }

  function usageRowHtml(key, item, index, span) {
    const uses = usages(key, item);
    const name = esc(idOf(key, item));
    const groups = new Map();
    uses.forEach(u => groups.set(u.where, { ...u, n: (groups.get(u.where)?.n || 0) + 1 }));
    const chips = [...groups.values()].map(u => `<button class="eq-use" data-eq-go="${esc(JSON.stringify(u.go || {}))}">${esc(u.where)}${u.n > 1 ? ` ×${u.n}` : ''}</button>`).join('');
    const text = openRow.deleting
      ? (key === 'units' ? `유닛 <strong>${name}</strong>에는 스텝이 ${item.states.length}개 있습니다. 유닛을 지우면 스텝도 함께 지워집니다.`
        : `<strong>${name}</strong>은(는) ${uses.length}곳에서 쓰고 있습니다. 지우면 그곳을 고칠 때까지 저장하거나 시작할 수 없습니다.`)
      : (uses.length ? `<strong>${name}</strong>이(가) 쓰이는 곳 ${uses.length}군데` : `<strong>${name}</strong>은(는) 아직 쓰이는 곳이 없습니다.`);
    return `<tr class="eq-usage"><td colspan="${span}"><div>${text}</div><div class="eq-uses">${chips}</div>
      <div class="eq-usage-actions">${openRow.deleting ? `<button class="btn btn-sm btn-abort" data-eq-delete-sure="${index}">그래도 삭제</button>` : ''}<button class="btn btn-sm" data-eq-close>닫기</button></div></td></tr>`;
  }

  function tableHtml(key) {
    const s = SECTIONS[key];
    const list = listOf(key);
    const filter = key === 'io' ? ioFilter.toLowerCase() : '';
    const rows = list.map((item, i) => ({ item, i })).filter(({ item }) => !filter || (MAX_CHANNEL[ioFilter] ? item.direction === ioFilter : `${item.id} ${item.description}`.toLowerCase().includes(filter)));
    const span = s.cols.length + 3;
    const bad = new Map();
    issues.forEach(x => {
      if (x.code === 'VAL_HEARTBEAT') return;
      const m = /^([A-Za-z]+)\.([^.]+)/.exec(x.path || '');
      if (m && m[1] === s.path) bad.set(m[2].toLowerCase(), x.severity === 'Error' ? 'err' : (bad.get(m[2].toLowerCase()) || 'warn'));
    });
    const body = rows.map(({ item, i }) => {
      const uses = usages(key, item).length;
      const mark = bad.get(String(idOf(key, item)).toLowerCase());
      const open = openRow?.section === key && openRow.index === i;
      return `<tr data-eq-row="${i}" class="${mark ? `eq-${mark}` : ''}">
        <td><input class="inline-input mono eq-id" data-eq-id="${i}" value="${esc(idOf(key, item))}" ${key === 'alarms' ? 'type="number"' : ''} aria-label="${s.word} 이름"></td>
        ${s.cols.map(c => cellHtml(key, item, i, c)).join('')}
        <td class="eq-center">${key === 'units' ? '' : `<button class="btn btn-sm" data-eq-usage="${i}" title="이 이름이 쓰이는 곳을 봅니다">${uses}곳</button>`}</td>
        <td><div class="eq-actions">${key === 'units' ? `<button class="btn btn-sm" data-eq-move="${i}" data-by="-1" aria-label="위로" ${i ? '' : 'disabled'}>↑</button><button class="btn btn-sm" data-eq-move="${i}" data-by="1" aria-label="아래로" ${i < list.length - 1 ? '' : 'disabled'}>↓</button><button class="btn btn-sm" data-eq-go="${esc(JSON.stringify({ unit: i, state: item.initialStateId }))}">스텝 편집</button>` : ''}
          <button class="btn btn-sm" data-eq-copy="${i}">복사</button><button class="btn btn-sm btn-danger-outline" data-eq-delete="${i}">삭제</button></div></td>
      </tr>${open ? usageRowHtml(key, item, i, span) : ''}`;
    }).join('');
    const lists = s.cols.filter(c => c.list).map(c => `<datalist id="eqList_${c.key}">${c.list.map(x => `<option value="${x}">`).join('')}</datalist>`).join('');
    return `
      <div class="eq-tools">
        <span class="subtext">${s.hint}</span>
        ${key === 'io' ? `<div class="eq-filter">${['', 'DI', 'DO', 'AI', 'AO'].map(d => `<button class="btn btn-sm ${ioFilter === d ? 'btn-reset' : ''}" data-eq-dir="${d}">${d || '전체'}${d ? ` ${list.filter(x => x.direction === d).length}` : ''}</button>`).join('')}<input class="inline-input" id="eqIoSearch" placeholder="이름·설명 찾기" value="${esc(MAX_CHANNEL[ioFilter] ? '' : ioFilter)}"></div>` : ''}
        <button class="btn btn-sm btn-start" data-eq-add>+ ${s.word} 추가</button>
      </div>
      <div class="eq-table-wrap"><table class="data-table eq-table">
        <thead><tr><th>${key === 'alarms' ? '번호' : '이름'}</th>${s.cols.map(c => `<th ${c.tip ? `title="${esc(c.tip)}"` : ''}>${c.label}${c.tip ? ' <span class="eq-tip">?</span>' : ''}</th>`).join('')}<th>쓰이는 곳</th><th></th></tr></thead>
        <tbody>${body || `<tr><td colspan="${span}" class="eq-empty">${filter ? '찾는 이름이 없습니다.' : `${s.word}이(가) 없습니다. [+ ${s.word} 추가]를 누르세요.`}</td></tr>`}</tbody>
      </table></div>${lists}`;
  }

  // 설비 기본 정보
  function equipmentHtml() {
    const e = P().equipment;
    const points = dir => [['', '쓰지 않음'], ...(P().ioPoints || []).filter(x => x.direction === dir).map(x => [x.id, `${x.id} — ${x.description || ''}`])];
    const text = (key, label, hint = '') => `<div class="eq-form-row"><label for="eqE_${key}">${label}</label><input class="inline-input" id="eqE_${key}" data-eq-equip="${key}" value="${esc(e[key] ?? '')}"><span class="subtext">${hint}</span></div>`;
    return `<div class="eq-form">
      ${text('id', '설비 ID', '이력과 상위 시스템에 이 이름으로 남습니다.')}
      ${text('name', '설비 이름')}
      ${text('domain', '분야')}
      <h3>실장비 통신 감시 <small class="h2-tech">Heartbeat</small></h3>
      <div class="eq-form-row"><label for="eqE_heartbeatDo">PC 생존 신호 (출력)</label>${selectHtml('id="eqE_heartbeatDo" data-eq-equip="heartbeatDo"', points('DO'), e.heartbeatDo || '')}<span class="subtext">PC가 0.5초마다 켜고 끕니다. PLC는 이 신호가 멈추면 스스로 설비를 멈추게 만드세요.</span></div>
      <div class="eq-form-row"><label for="eqE_plcHeartbeatDi">PLC 생존 신호 (입력)</label>${selectHtml('id="eqE_plcHeartbeatDi" data-eq-equip="plcHeartbeatDi"', points('DI'), e.plcHeartbeatDi || '')}<span class="subtext">이 신호가 제한 시간 동안 바뀌지 않으면 비상정지합니다.</span></div>
      <div class="eq-form-row"><label for="eqE_plcHeartbeatTimeoutMs">PLC 생존 제한 시간(ms)</label><input class="inline-input mono" type="number" min="100" id="eqE_plcHeartbeatTimeoutMs" data-eq-equip="plcHeartbeatTimeoutMs" value="${esc(e.plcHeartbeatTimeoutMs ?? 3000)}"><span></span></div>
      <h3>프로그램을 끌 때</h3>
      <div class="eq-form-row"><label for="eqE_outputsOnShutdown">실장비 출력</label>${selectHtml('id="eqE_outputsOnShutdown" data-eq-equip="outputsOnShutdown"', [['Off', '모두 끔'], ['Hold', '마지막 상태 유지']], e.outputsOnShutdown || 'Off')}<span class="subtext">꺼지면 떨어지는 물건(진공·클램프)이 있으면 '마지막 상태 유지'를 고르세요. 비상정지 때는 항상 모두 끕니다.</span></div>
    </div>`;
  }

  // 레시피: 레시피가 열, 항목이 행
  function recipesHtml() {
    const recipes = listOf('recipes');
    const keys = [...new Set(recipes.flatMap(r => Object.keys(r.parameters || {})))];
    const active = host.getTelemetry()?.activeRecipeId;
    return `
      <div class="eq-tools"><span class="subtext">스텝과 조건에서 Recipe.항목이름 으로 읽습니다. 빈칸이 있는 레시피로 바꾸면 그 항목은 0으로 읽히니 모두 채우세요.</span>
        <button class="btn btn-sm" data-eq-param-add>+ 항목 추가</button><button class="btn btn-sm btn-start" data-eq-recipe-add>+ 레시피 추가</button></div>
      <div class="eq-table-wrap"><table class="data-table eq-table eq-recipes">
        <thead><tr><th>항목</th>${recipes.map((r, i) => `<th>
          <input class="inline-input mono" data-eq-id="${i}" value="${esc(r.id)}" aria-label="레시피 이름"><input class="inline-input" data-eq-recipe-name="${i}" value="${esc(r.name)}" aria-label="레시피 설명" placeholder="설명">
          <div class="eq-actions">${r.id === active ? '<span class="badge-ok">쓰는 중</span>' : ''}<button class="btn btn-sm" data-eq-copy="${i}">복사</button><button class="btn btn-sm btn-danger-outline" data-eq-delete="${i}" ${recipes.length > 1 ? '' : 'disabled title="레시피는 하나 이상 있어야 합니다"'}>삭제</button></div></th>`).join('')}<th>쓰이는 곳</th><th></th></tr></thead>
        <tbody>${keys.map(k => {
          const uses = FBRefs.find(P(), 'recipeParam', k);
          const open = openRow?.section === 'recipes' && openRow.index === k;
          return `<tr data-eq-param-row="${esc(k)}"><td><input class="inline-input mono" data-eq-param-id="${esc(k)}" value="${esc(k)}" aria-label="항목 이름"></td>
            ${recipes.map((r, i) => `<td><input class="inline-input mono eq-num ${k in r.parameters ? '' : 'eq-missing'}" type="number" step="any" data-eq-param="${esc(k)}" data-i="${i}" value="${esc(r.parameters[k] ?? '')}" placeholder="빈칸" aria-label="${esc(r.id)} ${esc(k)}"></td>`).join('')}
            <td class="eq-center"><button class="btn btn-sm" data-eq-param-usage="${esc(k)}">${uses.length}곳</button></td>
            <td><button class="btn btn-sm btn-danger-outline" data-eq-param-delete="${esc(k)}">삭제</button></td></tr>
            ${open ? `<tr class="eq-usage"><td colspan="${recipes.length + 3}"><div>${uses.length ? `<strong>${esc(k)}</strong>이(가) 쓰이는 곳 ${uses.length}군데${openRow.deleting ? '입니다. 지우면 그곳을 고칠 때까지 시작할 수 없습니다.' : ''}` : `<strong>${esc(k)}</strong>은(는) 아직 쓰이는 곳이 없습니다.`}</div><div class="eq-uses">${uses.map(u => `<button class="eq-use" data-eq-go="${esc(JSON.stringify(u.go || {}))}">${esc(u.where)}</button>`).join('')}</div>
              <div class="eq-usage-actions">${openRow.deleting ? `<button class="btn btn-sm btn-abort" data-eq-param-delete-sure="${esc(k)}">그래도 삭제</button>` : ''}<button class="btn btn-sm" data-eq-close>닫기</button></div></td></tr>` : ''}`;
        }).join('') || `<tr><td colspan="${recipes.length + 3}" class="eq-empty">항목이 없습니다. [+ 항목 추가]를 누르세요.</td></tr>`}</tbody>
      </table></div>`;
  }

  function issuesHtml() {
    const errors = issues.filter(x => x.severity === 'Error');
    const warns = issues.filter(x => x.severity !== 'Error');
    if (!issues.length) return '<div class="validation-box valid">문제가 없습니다. 저장하고 시작할 수 있습니다.</div>';
    const row = x => `<li class="${x.severity === 'Error' ? 'err' : 'warn'}"><button data-eq-issue="${esc(x.path)}">${esc(x.message)}</button><span>${x.blocksSave ? '저장 안 됨' : x.severity === 'Error' ? '시작 안 됨' : '참고'}</span></li>`;
    return `<details class="eq-issues" ${errors.length ? 'open' : ''}><summary>${errors.length ? `<strong class="badge-err">고칠 것 ${errors.length}건</strong>` : '<strong class="badge-ok">오류 없음</strong>'}${warns.length ? ` · 참고 ${warns.length}건` : ''}</summary><ul>${[...errors, ...warns].slice(0, 60).map(row).join('')}</ul></details>`;
  }

  function render() {
    const box = $('equipmentEditor');
    if (!box || !P()) return;
    const focus = box.contains(document.activeElement) ? focusKey(document.activeElement) : null;
    const scroll = box.querySelector('.eq-table-wrap')?.scrollTop || 0;
    const count = k => (k === 'equipment' ? '' : ` <span class="eq-count">${listOf(k).length}</span>`);
    box.innerHTML = `
      <div id="eqIssues">${issuesHtml()}</div>
      <div class="eq-nav" role="tablist">${Object.entries(SECTIONS).map(([k, s]) => `<button role="tab" aria-selected="${k === section}" class="${k === section ? 'active' : ''}" data-eq-section="${k}">${s.label}${count(k)}</button>`).join('')}</div>
      <div class="card eq-body">${section === 'equipment' ? equipmentHtml() : section === 'recipes' ? recipesHtml() : tableHtml(section)}</div>`;
    const wrap = box.querySelector('.eq-table-wrap');
    if (wrap) wrap.scrollTop = scroll;
    if (focus) box.querySelector(focus)?.focus({ preventScroll: true });
  }

  function focusKey(el) {
    if (el.id) return `#${CSS.escape(el.id)}`;
    const attrs = [...el.attributes].filter(a => a.name.startsWith('data-'));
    return attrs.length ? `${el.tagName}${attrs.map(a => `[${a.name}="${CSS.escape(a.value)}"]`).join('')}` : null;
  }
  function focusRow(key, index) {
    const el = $('equipmentEditor').querySelector(`[data-eq-id="${index}"]`);
    el?.scrollIntoView({ block: 'nearest' });
    el?.focus();
    el?.select?.();
  }

  // ---- 저장 전 검증 ----
  function scheduleValidate(delay = 500) {
    clearTimeout(validateTimer);
    validateTimer = setTimeout(async () => {
      const seq = ++validateSeq;
      try {
        const res = await fetch('/api/project/validate', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(P()) });
        const data = await res.json();
        if (seq !== validateSeq) return;
        if (!res.ok) throw new Error(data.message || `HTTP ${res.status}`);
        issues = data.issues || [];
      } catch { if (seq !== validateSeq) return; return host.onIssues(null); }
      host.onIssues(issues);
      const box = $('eqIssues');
      if (box) box.innerHTML = issuesHtml();
      markRows();
    }, delay);
  }
  function markRows() {
    const s = SECTIONS[section];
    const errs = issues.filter(x => (x.path || '').startsWith(`${s.path}.`));
    $('equipmentEditor')?.querySelectorAll('[data-eq-row]').forEach(tr => {
      const id = String(idOf(section, listOf(section)[+tr.dataset.eqRow] || {}));
      const mine = errs.filter(x => same(x.path.split('.')[1], id));
      tr.classList.toggle('eq-err', mine.some(x => x.severity === 'Error'));
      tr.classList.toggle('eq-warn', mine.length > 0 && !mine.some(x => x.severity === 'Error'));
    });
  }

  /** 검증 결과의 경로(units.X.states.Y, axes.X …)가 가리키는 화면으로 간다. */
  function goToPath(path) {
    const parts = String(path || '').split('.');
    if (parts[0] === 'units') {
      const ui = P().units.findIndex(u => same(u.id, parts[1]));
      if (ui < 0) return openSection('units');
      const stId = parts[2] === 'states' ? parts[3] : parts[2];
      return host.gotoState(ui, P().units[ui].states.find(s => same(s.id, stId))?.id || P().units[ui].initialStateId);
    }
    if (parts[0] === 'interlocks') return host.gotoTab('tab-interlock');
    if (parts[0] === 'fieldDrivers' || parts[2] === 'motion') return host.gotoTab('tab-drivers');
    const key = Object.keys(SECTIONS).find(k => SECTIONS[k].path === parts[0]);
    if (!key) return;
    openSection(key);
    if (key !== 'recipes' && key !== 'equipment') focusRow(key, listOf(key).findIndex(x => same(idOf(key, x), parts[1])));
  }
  function openSection(key) {
    section = key;
    ioFilter = '';
    openRow = null;
    host.gotoTab('tab-equipment');
    render();
  }
  function go(target) {
    if (target.unit !== undefined) host.gotoState(target.unit, target.state || P().units[target.unit]?.initialStateId);
    else if (target.section) openSection(target.section);
    else if (target.tab) host.gotoTab(target.tab);
  }

  // ---- 레시피 항목 ----
  function addRecipe() {
    const list = listOf('recipes');
    const base = list[0];
    list.push({ id: uniqueId(list, 'RCP_NEW'), name: '새 레시피', parameters: { ...(base?.parameters || {}) } });
    changed('레시피 추가');
    focusRow('recipes', list.length - 1);
  }
  function addParam() {
    const list = listOf('recipes');
    if (!list.length) return host.showToast('먼저 레시피를 추가하세요.', false);
    const taken = new Set(list.flatMap(r => Object.keys(r.parameters)).map(k => k.toLowerCase()));
    let n = 1;
    while (taken.has(`newparam${n}`)) n++;
    list.forEach(r => { r.parameters[`NewParam${n}`] = 0; });
    changed(`레시피 항목 추가 (NewParam${n})`);
    const el = $('equipmentEditor').querySelector(`[data-eq-param-id="NewParam${n}"]`);
    el?.focus(); el?.select();
  }
  function renameParam(from, raw, input) {
    const to = raw.trim();
    if (to === from) return;
    const taken = listOf('recipes').some(r => Object.keys(r.parameters).some(k => k !== from && same(k, to)));
    const problem = !NAME_OK.test(to) ? '항목 이름에는 글자·숫자·밑줄(_)만 쓰고, 숫자로 시작하지 마세요.' : taken ? `'${to}' 항목은 이미 있습니다.` : null;
    if (problem) { host.showToast(problem, false); input.value = from; return; }
    // 순서를 지키려고 새로 만든다
    listOf('recipes').forEach(r => { r.parameters = Object.fromEntries(Object.entries(r.parameters).map(([k, v]) => [k === from ? to : k, v])); });
    const n = FBRefs.rename(P(), 'recipeParam', from, to);
    changed(`레시피 항목 이름 변경 (${from} → ${to})`);
    host.showToast(`${from} → ${to}${n ? ` · 쓰이는 ${n}곳도 함께 바꿨습니다.` : ''}`, true);
  }
  function deleteParam(k, confirmed) {
    if (!confirmed && FBRefs.find(P(), 'recipeParam', k).length) { openRow = { section: 'recipes', index: k, deleting: true }; return render(); }
    openRow = null;
    listOf('recipes').forEach(r => { delete r.parameters[k]; });
    changed(`레시피 항목 삭제 (${k})`);
  }

  function onChange(e) {
    const el = e.target;
    const d = el.dataset;
    const i = +d.i;
    if (d.eqId !== undefined) renameItem(section, +d.eqId, el.value, el);
    else if (d.eqField) setField(section, i, d.eqField, el);
    else if (d.eqBind) {
      const dev = listOf('devices')[i];
      dev.bindings = dev.bindings || {};
      if (el.value) dev.bindings[d.eqBind] = el.value; else delete dev.bindings[d.eqBind];
      changed(`기구 배선 변경 (${dev.id})`, { redraw: false });
    } else if (d.eqRecovery) {
      const a = listOf('alarms')[i];
      const set = new Set(a.recoveryOptions || []);
      if (el.checked) set.add(d.eqRecovery); else set.delete(d.eqRecovery);
      a.recoveryOptions = ['Retry', 'Ignore', 'Abort'].filter(x => set.has(x));
      changed(`알람 복구 방법 변경 (${a.code})`, { redraw: false });
    } else if (d.eqEquip) {
      const eq = P().equipment;
      let v = el.value.trim();
      if (d.eqEquip === 'plcHeartbeatTimeoutMs') {
        v = parseInt(v, 10);
        if (!(v >= 100)) { host.showToast('PLC 생존 제한 시간은 100ms 이상이어야 합니다.', false); el.value = eq.plcHeartbeatTimeoutMs ?? 3000; return; }
      }
      if ((d.eqEquip === 'id' || d.eqEquip === 'name') && !v) { host.showToast('비울 수 없습니다.', false); el.value = eq[d.eqEquip]; return; }
      if (['heartbeatDo', 'plcHeartbeatDi'].includes(d.eqEquip) && !v) delete eq[d.eqEquip]; else eq[d.eqEquip] = v;
      changed('설비 기본 정보 변경', { redraw: false });
    } else if (d.eqRecipeName !== undefined) {
      listOf('recipes')[+d.eqRecipeName].name = el.value;
      changed('레시피 설명 변경', { redraw: false });
    } else if (d.eqParamId) renameParam(d.eqParamId, el.value, el);
    else if (d.eqParam) {
      const r = listOf('recipes')[i];
      const v = parseFloat(el.value);
      if (!Number.isFinite(v)) { host.showToast('숫자를 적으세요.', false); el.value = r.parameters[d.eqParam] ?? ''; return; }
      r.parameters[d.eqParam] = v;
      el.classList.remove('eq-missing');
      changed(`레시피 값 변경 (${r.id}.${d.eqParam})`, { redraw: false });
    }
  }

  function onClick(e) {
    const el = e.target.closest('button');
    if (!el) return;
    const d = el.dataset;
    if (d.eqSection) { section = d.eqSection; openRow = null; render(); }
    else if ('eqAdd' in d) addItem(section);
    else if (d.eqCopy !== undefined) copyItem(section, +d.eqCopy);
    else if (d.eqDelete !== undefined) deleteItem(section, +d.eqDelete);
    else if (d.eqDeleteSure !== undefined) deleteItem(section, +d.eqDeleteSure, true);
    else if (d.eqMove !== undefined) moveItem(section, +d.eqMove, +d.by);
    else if (d.eqUsage !== undefined) { openRow = openRow?.section === section && openRow.index === +d.eqUsage && !openRow.deleting ? null : { section, index: +d.eqUsage }; render(); }
    else if (d.eqParamUsage) { openRow = openRow?.index === d.eqParamUsage && !openRow.deleting ? null : { section: 'recipes', index: d.eqParamUsage }; render(); }
    else if ('eqClose' in d) { openRow = null; render(); }
    else if (d.eqDir !== undefined) { ioFilter = d.eqDir; openRow = null; render(); }
    else if (d.eqGo) go(JSON.parse(d.eqGo));
    else if (d.eqIssue !== undefined) goToPath(d.eqIssue);
    else if ('eqRecipeAdd' in d) addRecipe();
    else if ('eqParamAdd' in d) addParam();
    else if (d.eqParamDelete) deleteParam(d.eqParamDelete);
    else if (d.eqParamDeleteSure) deleteParam(d.eqParamDeleteSure, true);
  }

  window.FBEquipment = {
    /** h: { getProject, getTelemetry, markDirty, showToast, escapeHtml, refreshPanels, gotoTab, gotoState, unitDeleted, unitsSwapped, onIssues } */
    init(h) {
      host = h;
      const box = $('equipmentEditor');
      box.addEventListener('change', onChange);
      box.addEventListener('click', onClick);
      box.addEventListener('input', e => {
        if (e.target.id !== 'eqIoSearch') return;
        ioFilter = MAX_CHANNEL[e.target.value.trim()] ? '' : e.target.value.trim();
        openRow = null;
        render();
        const s = $('eqIoSearch');
        s.focus(); s.setSelectionRange(s.value.length, s.value.length);
      });
    },
    render,
    /** 프로젝트가 바뀔 때마다 부른다. 잠시 뒤 서버 검증을 다시 한다. */
    projectChanged: scheduleValidate,
    open: openSection,
    goToPath,
    uniqueId,
    setInitialStep,
    NAME_OK
  };
})();
