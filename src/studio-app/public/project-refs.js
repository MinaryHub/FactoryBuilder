// 프로젝트 안에서 이름(축·기구·I/O·신호·알람·레시피 항목·스텝…)이 쓰이는 곳을 찾고, 이름을 바꿀 때 함께 고친다.
// 참조가 있는 자리는 slots() 한 곳에만 적는다. 새 필드가 다른 항목의 이름을 가리키면 여기에 추가할 것.
(root => {
  const Expr = root.FBExpr || (typeof require !== 'undefined' ? require('./expression.js') : null);
  const same = (a, b) => String(a ?? '').toLowerCase() === String(b ?? '').toLowerCase();
  const AXIS_PROPS = /^(actualpos|targetpos|actualvel|isbusy|ishomed|intarget)$/i;
  const DEVICE_PROPS = /^(isfwd|isbwd|isvacuumok)$/i;

  /**
   * 참조 자리를 하나씩 돌려준다.
   * { kinds, get, set, where, go }  이름 하나를 담는 자리
   * { expr: true, ... }             조건식·계산식 ('위치 @ 속도'처럼 @로 나뉜 것도 포함)
   * { script: true, ... }           C# 스크립트 (따옴표 안의 이름)
   * scope: 유닛 안에서만 통하는 이름(스텝)일 때 유닛 id, 축 안에서만 통하는 이름(포지션)일 때 축 id
   */
  function* slots(p) {
    const slot = (obj, key, extra) => ({ get: () => obj[key], set: v => { obj[key] = v; }, ...extra });

    for (const [ui, u] of (p.units || []).entries()) {
      yield slot(u, 'initialStateId', { kinds: ['state'], scope: u.id, where: `유닛 ${u.id} 시작 스텝`, go: { unit: ui } });
      for (const s of u.states || []) {
        const at = `${u.id}.${s.id}`;
        const go = { unit: ui, state: s.id };
        const a = s.action || {};
        const act = (key, extra) => slot(a, key, { where: `${at} 동작`, go, ...extra });
        switch (a.command) {
          case 'MoveAxisNamed':
            yield act('argument', { kinds: ['position'], scope: a.target });
            yield act('target', { kinds: ['axis'] });
            break;
          case 'MoveAxisAbs': case 'MoveAxisRel':
            yield act('argument', { expr: true });
            yield act('target', { kinds: ['axis'] });
            break;
          case 'CylinderActuate': case 'VacuumActuate': yield act('target', { kinds: ['device'] }); break;
          case 'SetOutput': yield act('target', { kinds: ['io'] }); break;
          case 'SetAnalog': yield act('target', { kinds: ['io'] }); yield act('argument', { expr: true }); break;
          case 'SetSignal': yield act('target', { kinds: ['signal'] }); break;
          case 'Dwell': case 'JudgePart': yield act('argument', { expr: true }); break;
          case 'DwellRecipeParam': yield act('argument', { kinds: ['recipeParam'] }); break;
          case 'RaiseAlarm': yield act('target', { kinds: ['alarm'], text: true }); break;
        }
        if (a.scriptPreview) yield act('scriptPreview', { script: true, where: `${at} 스크립트` });
        yield slot(s, 'timeoutAlarmCode', { kinds: ['alarm'], where: `${at} 제한시간 알람`, go });
        for (const t of s.transitions || []) {
          yield slot(t, 'toStateId', { kinds: ['state'], scope: u.id, where: `${at} 다음 스텝`, go });
          yield slot(t, 'condition', { expr: true, where: `${at} → ${t.toStateId} 조건`, go });
        }
      }
    }
    for (const r of p.interlocks || []) {
      const go = { tab: 'tab-interlock' };
      yield slot(r, 'targetDeviceOrAxis', { kinds: ['axis', 'device', 'io'], where: `인터락 ${r.id} 대상`, go });
      yield slot(r, 'guardExpression', { expr: true, where: `인터락 ${r.id} 조건`, go });
      yield slot(r, 'alarmCode', { kinds: ['alarm'], where: `인터락 ${r.id} 알람`, go });
    }
    for (const d of p.devices || []) {
      for (const role of Object.keys(d.bindings || {})) yield slot(d.bindings, role, { kinds: ['io'], where: `기구 ${d.id} 배선 (${role})`, go: { section: 'devices' } });
      if (d.timing) yield slot(d.timing, 'timeoutAlarmCode', { kinds: ['alarm'], where: `기구 ${d.id} 제한시간 알람`, go: { section: 'devices' } });
    }
    for (const io of p.ioPoints || []) if (io.driverId) yield slot(io, 'driverId', { kinds: ['driver'], where: `I/O ${io.id}`, go: { tab: 'tab-drivers' } });
    for (const ax of p.axes || []) {
      if (!ax.motion) continue;
      const at = { where: `축 ${ax.id} PLC 연결`, go: { tab: 'tab-drivers' } };
      yield slot(ax.motion, 'driverId', { kinds: ['driver'], ...at });
      for (const f of ['homeStartDo', 'homeDoneDi', 'moveStartDo', 'busyDi', 'stopDo', 'alarmDi']) if (ax.motion[f]) yield slot(ax.motion, f, { kinds: ['io'], ...at });
    }
    for (const f of ['heartbeatDo', 'plcHeartbeatDi']) if (p.equipment?.[f]) yield slot(p.equipment, f, { kinds: ['io'], where: '설비 생존 신호', go: { section: 'equipment' } });
  }

  // 조건식 속 이름이 (kind, id)를 가리키면 새 이름으로 바꾼 글자를 돌려준다
  function exprMappers(p, kind, id, scope, to) {
    const signalNamed = n => (p.handshakeSignals || []).some(s => same(s.id, n));
    const owner = (name, props) => {
      const dot = name.lastIndexOf('.');
      return dot > 0 && same(name.slice(0, dot), id) && props.test(name.slice(dot + 1)) ? `${to}${name.slice(dot)}` : null;
    };
    const none = () => null;
    switch (kind) {
      case 'axis': return [n => owner(n, AXIS_PROPS), (a, pos) => (same(a, id) ? [to, pos] : null)];
      case 'position': return [none, (a, pos) => (same(a, scope) && same(pos, id) ? [a, to] : null)];
      case 'device': return [n => owner(n, DEVICE_PROPS), none];
      // 같은 이름이면 신호가 I/O보다 먼저다 (서버의 해석 순서)
      case 'io': return [n => (same(n, id) && !signalNamed(n) ? to : null), none];
      case 'signal': return [n => (same(n, id) ? to : (/^signal\./i.test(n) && same(n.slice(7), id) ? `${n.slice(0, 7)}${to}` : null)), none];
      case 'recipeParam': return [n => (/^recipe\./i.test(n) && same(n.slice(7), id) ? `${n.slice(0, 7)}${to}` : null), none];
      default: return [none, none];
    }
  }

  const SCRIPT_KINDS = ['axis', 'position', 'device', 'io', 'signal', 'recipeParam'];
  const escapeRe = s => String(s).replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

  function matches(p, s, kind, id, scope) {
    if (s.expr) {
      const [mapName, mapPos] = exprMappers(p, kind, id, scope, '\u0000');
      return String(s.get() ?? '').split('@').some(part =>
        Expr.names(part).some(t => (t.type === 'name' ? mapName(t.text) : mapPos(t.axis, t.pos))));
    }
    if (s.script) return SCRIPT_KINDS.includes(kind) && new RegExp(`"${escapeRe(id)}"`, 'i').test(s.get());
    if (!s.kinds.includes(kind) || !same(s.get(), id)) return false;
    return !(kind === 'state' || kind === 'position') || same(s.scope, scope);
  }

  /** 이 이름이 쓰이는 곳 목록 [{where, go}] */
  function find(p, kind, id, scope) {
    if (id === '' || id === null || id === undefined || (kind === 'alarm' && Number(id) === 0)) return [];
    return [...slots(p)].filter(s => matches(p, s, kind, id, scope)).map(({ where, go }) => ({ where, go }));
  }

  /** 이 이름을 가리키는 곳을 모두 새 이름으로 바꾼다. 항목 자신의 id는 부르는 쪽에서 바꾼다. 바꾼 곳 수를 돌려준다. */
  function rename(p, kind, from, to, scope) {
    const hits = [...slots(p)].filter(s => matches(p, s, kind, from, scope));
    for (const s of hits) {
      if (s.expr) {
        const [mapName, mapPos] = exprMappers(p, kind, from, scope, to);
        s.set(String(s.get()).split('@').map(part => Expr.rename(part, mapName, mapPos)).join('@'));
      } else if (s.script) s.set(s.get().replace(new RegExp(`"${escapeRe(from)}"`, 'gi'), () => `"${to}"`));
      else s.set(kind === 'alarm' && !s.text ? Number(to) : String(to));
    }
    return hits.length;
  }

  const api = { find, rename, same };
  root.FBRefs = api;
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
})(typeof window !== 'undefined' ? window : globalThis);
