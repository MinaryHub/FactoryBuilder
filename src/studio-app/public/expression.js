// 전이 조건·인터락 조건식 해석기 (화면용).
// 문법은 서버의 FactoryBuilder.Core/Safety/EquipmentExpression.cs 와 같다. 한쪽을 바꾸면 다른 쪽도 바꿀 것.
(root => {
  const COMPARE = ['<=', '>=', '==', '!=', '<', '>'];
  const isNameStart = c => /[\p{L}_]/u.test(c);
  const isNamePart = c => /[\p{L}\p{Nd}_.]/u.test(c);
  const isDigit = c => c >= '0' && c <= '9';

  class SyntaxProblem extends Error {
    constructor(message, pos) { super(message); this.pos = pos; }
  }

  // 토큰은 원문에서의 위치(start~end)를 갖는다. 이름을 바꿀 때 나머지 글자는 그대로 두기 위해서다.
  function tokenize(s) {
    const out = [];
    let i = 0;
    while (i < s.length) {
      const c = s[i];
      if (/\s/.test(c)) { i++; continue; }
      if (c === '(' || c === ')') { out.push({ type: c, start: i, end: ++i, text: c }); continue; }
      const two = s.slice(i, i + 2);
      if (['&&', '||', '==', '!=', '<=', '>='].includes(two)) { out.push({ type: 'op', text: two, start: i, end: i += 2 }); continue; }
      if (c === '&' || c === '|') throw new SyntaxProblem(`'${c}' 하나만 썼습니다. '${c}${c}'로 쓰세요.`, i);
      if (c === '=') throw new SyntaxProblem("'='는 쓸 수 없습니다. 같은지 비교하려면 '=='로 쓰세요.", i);
      if ('!<>+-*/'.includes(c)) { out.push({ type: 'op', text: c, start: i, end: ++i }); continue; }
      if (isDigit(c) || (c === '.' && isDigit(s[i + 1] || ''))) {
        const m = /^[\d.]+(?:[eE][+-]?\d+)?/.exec(s.slice(i))[0];
        const next = s[i + m.length] || '';
        if (next && isNameStart(next)) throw new SyntaxProblem(`이름은 숫자로 시작할 수 없습니다: '${m}${next}…'`, i);
        if (!Number.isFinite(Number(m))) throw new SyntaxProblem(`숫자 '${m}'를 읽을 수 없습니다.`, i);
        out.push({ type: 'num', text: m, value: Number(m), start: i, end: i += m.length });
        continue;
      }
      if (isNameStart(c)) {
        const start = i;
        while (i < s.length && isNamePart(s[i])) i++;
        const name = s.slice(start, i);
        if (/\.inpos$/i.test(name)) {
          let j = i;
          while (/\s/.test(s[j] || '')) j++;
          if (s[j] === '(') {
            const close = s.indexOf(')', j);
            if (close < 0) throw new SyntaxProblem(`'${name}(' 뒤에 닫는 괄호가 없습니다.`, j);
            const inner = s.slice(j + 1, close);
            const pos = inner.trim();
            if (!pos) throw new SyntaxProblem(`'${name}( )' 안에 포지션 이름을 적으세요.`, j);
            const posStart = j + 1 + inner.indexOf(pos);
            out.push({ type: 'inpos', axis: name.slice(0, -6), pos, posStart, posEnd: posStart + pos.length, start, end: i = close + 1, text: s.slice(start, close + 1) });
            continue;
          }
        }
        if (name.endsWith('.')) throw new SyntaxProblem(`'${name}' 뒤에 항목 이름이 없습니다.`, start);
        const word = { AND: '&&', OR: '||', NOT: '!' }[name.toUpperCase()];
        out.push(word ? { type: 'op', text: word, start, end: i } : { type: 'name', text: name, start, end: i });
        continue;
      }
      throw new SyntaxProblem(`'${c}'는 조건식에 쓸 수 없는 글자입니다.`, i);
    }
    out.push({ type: 'end', text: '', start: s.length, end: s.length });
    return out;
  }

  function parseTokens(tokens) {
    let i = 0;
    let depth = 0;
    const cur = () => tokens[i];
    const op = (...list) => (cur().type === 'op' && list.includes(cur().text) ? tokens[i++].text : null);
    const deeper = () => { if (++depth > 64) throw new SyntaxProblem('괄호가 너무 깊습니다.', cur().start); };

    function or() {
      deeper();
      let node = and();
      while (op('||')) node = { t: 'bin', op: '||', l: node, r: and() };
      depth--;
      return node;
    }
    function and() {
      let node = comparison();
      while (op('&&')) node = { t: 'bin', op: '&&', l: node, r: comparison() };
      return node;
    }
    function comparison() {
      // '!'는 비교 전체를 뒤집는다: !A == 0 은 !(A == 0)
      if (op('!')) { deeper(); const x = comparison(); depth--; return { t: 'not', x }; }
      const l = sum();
      const o = op(...COMPARE);
      if (!o) return l;
      const r = sum();
      if (cur().type === 'op' && COMPARE.includes(cur().text)) throw new SyntaxProblem('비교를 연달아 쓸 수 없습니다. 예: A > 1 && A < 5', cur().start);
      return { t: 'bin', op: o, l, r };
    }
    function sum() {
      let node = product();
      for (let o; (o = op('+', '-'));) node = { t: 'bin', op: o, l: node, r: product() };
      return node;
    }
    function product() {
      let node = factor();
      for (let o; (o = op('*', '/'));) node = { t: 'bin', op: o, l: node, r: factor() };
      return node;
    }
    function factor() {
      const k = cur();
      switch (k.type) {
        case 'num': i++; return { t: 'num', v: k.value, text: k.text };
        case 'name': i++; return { t: 'name', name: k.text };
        case 'inpos': i++; return { t: 'inpos', axis: k.axis, pos: k.pos };
        case '(': {
          i++;
          const inner = or();
          if (cur().type !== ')') throw new SyntaxProblem("닫는 괄호 ')'가 없습니다.", k.start);
          i++;
          return inner;
        }
        case 'op':
          if (k.text === '-') { i++; deeper(); const x = factor(); depth--; return x.t === 'num' ? { t: 'num', v: -x.v, text: `-${x.text}` } : { t: 'neg', x }; }
          break;
        case 'end': throw new SyntaxProblem('식이 끝까지 적히지 않았습니다.', k.start);
      }
      throw new SyntaxProblem(`'${k.text}' 자리에 신호·축 이름이나 숫자가 와야 합니다.`, k.start);
    }

    const node = or();
    if (cur().type === ')') throw new SyntaxProblem("짝이 맞지 않는 ')'가 있습니다.", cur().start);
    if (cur().type !== 'end') throw new SyntaxProblem(`'${cur().text}' 앞에 && 또는 || 가 빠졌습니다.`, cur().start);
    return node;
  }

  /** @returns {{root: object|null, error: string|null, pos: number}} 빈 식은 root=null, error=null */
  function parse(text) {
    const s = String(text ?? '');
    if (!s.trim()) return { root: null, error: null, pos: 0 };
    try { return { root: parseTokens(tokenize(s)), error: null, pos: 0 }; }
    catch (e) {
      if (!(e instanceof SyntaxProblem)) throw e;
      return { root: null, error: e.message, pos: e.pos };
    }
  }

  // ---- 쉬운 말 ----
  const PROPS = { ACTUALPOS: '현재 위치', TARGETPOS: '목표 위치', ACTUALVEL: '속도' };
  const FLAGS = {
    ISFWD: ['전진 완료', '전진 아님'], ISBWD: ['후진 완료', '후진 아님'], ISVACUUMOK: ['흡착 확인', '흡착 안 됨'],
    ISBUSY: ['이동 중', '멈춤'], ISHOMED: ['원점 잡힘', '원점 없음'], INTARGET: ['이동 끝 (목표 도착)', '목표 도착 전']
  };

  function word(node) {
    switch (node.t) {
      case 'num': return node.text;
      case 'neg': return `-${word(node.x)}`;
      case 'inpos': return `${node.axis}가 ${node.pos}에 있음`;
      case 'bin': return ['+', '-', '*', '/'].includes(node.op) ? `(${word(node.l)} ${node.op} ${word(node.r)})` : `(${say(node, false)})`;
      case 'not': return `(${say(node, false)})`;
      default: {
        const n = node.name;
        if (/^StepElapsedMs$/i.test(n)) return '스텝 경과 시간(ms)';
        if (/^Recipe\./i.test(n)) return `레시피 ${n.slice(7)}`;
        if (/^Signal\./i.test(n)) return n.slice(7);
        const dot = n.lastIndexOf('.');
        const prop = dot > 0 ? PROPS[n.slice(dot + 1).toUpperCase()] : null;
        return prop ? `${n.slice(0, dot)} ${prop}` : n;
      }
    }
  }

  function say(node, not) {
    switch (node.t) {
      case 'not': return say(node.x, !not);
      case 'num': return (Math.abs(node.v) >= 0.5) !== not ? '항상 (바로 넘어감)' : '넘어가지 않음';
      case 'inpos': return `${node.axis} → ${node.pos} ${not ? '아님' : '도착'}`;
      case 'name': {
        const n = node.name;
        if (/^true$/i.test(n)) return not ? '넘어가지 않음' : '항상 (바로 넘어감)';
        if (/^false$/i.test(n)) return not ? '항상 (바로 넘어감)' : '넘어가지 않음';
        if (/^StepDwellCompleted$/i.test(n)) return not ? '스텝 동작·대기가 끝나기 전' : '스텝 동작·대기 시간이 끝나면';
        if (/^CustomHookCompleted$/i.test(n)) return not ? '사용자 함수가 끝나기 전' : '사용자 함수가 끝나면';
        const dot = n.lastIndexOf('.');
        const flag = dot > 0 ? FLAGS[n.slice(dot + 1).toUpperCase()] : null;
        return flag ? `${n.slice(0, dot)} ${flag[not ? 1 : 0]}` : `${word(node)} ${not ? '꺼짐' : '켜짐'}`;
      }
      case 'bin': {
        if (node.op === '&&' || node.op === '||') {
          // 부정이면 드모르간: 그리고 ↔ 또는
          const isOr = (node.op === '||') !== not;
          const side = x => {
            const inner = x.t === 'not' ? x.x : x;
            const flipped = x.t === 'not' ? !not : not;
            const mixes = !isOr && inner.t === 'bin' && ((inner.op === '||' && !flipped) || (inner.op === '&&' && flipped));
            return mixes ? `(${say(x, not)})` : say(x, not);
          };
          return `${side(node.l)}  ${isOr ? '또는' : '그리고'}  ${side(node.r)}`;
        }
        if (COMPARE.includes(node.op)) {
          let o = node.op;
          if (not) o = { '==': '!=', '!=': '==', '<': '>=', '<=': '>', '>': '<=', '>=': '<' }[o];
          const flag = node.r.t === 'num' && (node.r.v === 0 || node.r.v === 1) && ['name', 'inpos'].includes(node.l.t) && (o === '==' || o === '!=');
          const numeric = node.l.t === 'name' && /\.(ActualPos|TargetPos|ActualVel)$|^Recipe\.|^StepElapsedMs$/i.test(node.l.name);
          if (flag && !numeric) return say(node.l, (node.r.v === 1) !== (o === '=='));
          return `${word(node.l)} ${word(node.r)} ${{ '<=': '이하', '>=': '이상', '==': '같음', '!=': '다름', '<': '미만', '>': '초과' }[o]}`;
        }
        return `${word(node)} ${not ? '이 0' : '이 0이 아님'}`;
      }
      default: return `${word(node)}`;
    }
  }

  function describe(text) {
    const r = parse(text);
    if (r.error) return `⚠ ${r.pos + 1}번째 글자: ${r.error}`;
    return r.root ? say(r.root, false) : '조건 없음 → 바로 넘어갑니다';
  }

  /** 식에 나오는 이름 토큰: {type:'name', text} 또는 {type:'inpos', axis, pos}. 문법이 틀린 식이면 빈 목록. */
  function names(text) {
    try { return tokenize(String(text ?? '')).filter(t => t.type === 'name' || t.type === 'inpos'); }
    catch { return []; }
  }

  /**
   * 식 안의 이름만 바꾼다. 띄어쓰기·괄호는 그대로 둔다.
   * mapName(name) → 새 이름 또는 null, mapInPos(axis, pos) → [새 축, 새 포지션] 또는 null
   */
  function rename(text, mapName, mapInPos) {
    const s = String(text ?? '');
    let out = s;
    for (const t of names(s).reverse()) {
      if (t.type === 'name') {
        const n = mapName?.(t.text);
        if (n && n !== t.text) out = out.slice(0, t.start) + n + out.slice(t.end);
      } else {
        const n = mapInPos?.(t.axis, t.pos);
        if (!n) continue;
        out = out.slice(0, t.posStart) + n[1] + out.slice(t.posEnd);
        out = out.slice(0, t.start) + n[0] + out.slice(t.start + t.axis.length);
      }
    }
    return out;
  }

  // ---- 식 합치기 · 빼기 ----
  const PRECEDENCE = { '||': 1, '&&': 2, '+': 5, '-': 5, '*': 6, '/': 6 };
  const level = n => (n.t === 'bin' ? PRECEDENCE[n.op] || 4 : n.t === 'not' ? 4 : 9);
  function toText(n) {
    const wrap = (x, need) => (need ? `(${toText(x)})` : toText(x));
    switch (n.t) {
      case 'num': return n.text;
      case 'name': return n.name;
      case 'inpos': return `${n.axis}.InPos(${n.pos})`;
      case 'neg': return `-${wrap(n.x, level(n.x) < 9)}`;
      case 'not': return `!${wrap(n.x, n.x.t === 'bin')}`;
      default: {
        const p = level(n);
        const logical = n.op === '&&' || n.op === '||';
        return `${wrap(n.l, level(n.l) < p || (p === 4 && level(n.l) === 4))} ${n.op} ${wrap(n.r, level(n.r) < p || (level(n.r) === p && !logical))}`;
      }
    }
  }
  const terms = n => (n.t === 'bin' && n.op === '&&' ? [...terms(n.l), ...terms(n.r)] : [n]);

  /** 지금 식에 조건을 하나 붙인다. op '&&'일 때 'A || B'는 괄호로 묶어 뜻을 지킨다. */
  function join(text, clause, op = '&&') {
    const cur = String(text ?? '').trim();
    if (!cur || /^true$/i.test(cur) || /^true$/i.test(clause)) return clause;
    const root = parse(cur).root;
    const needs = op === '&&' && root?.t === 'bin' && root.op === '||';
    return `${needs ? `(${cur})` : cur} ${op} ${clause}`;
  }

  /** '그리고'로 묶인 조건 가운데 이 이름만 보는 조건을 뺀다. 다른 조건과 섞여 있어 뺄 수 없으면 null. */
  function dropTerm(text, name) {
    const root = parse(text).root;
    if (!root) return null;
    const low = String(name).toLowerCase();
    const uses = n => (n.t === 'name' ? n.name.toLowerCase().replace(/^signal\./, '') === low : [n.x, n.l, n.r].some(k => k && uses(k)));
    const simple = n => (n.t === 'name' ? uses(n) : n.t === 'not' ? simple(n.x) : n.t === 'bin' && COMPARE.includes(n.op) && simple(n.l) && (n.r.t === 'num' || (n.r.t === 'name' && /^(true|false)$/i.test(n.r.name))));
    const all = terms(root);
    if (all.some(t => uses(t) && !simple(t))) return null;
    const rest = all.filter(t => !uses(t));
    return rest.length ? rest.map(t => (rest.length > 1 && t.t === 'bin' && t.op === '||' ? `(${toText(t)})` : toText(t))).join(' && ') : 'true';
  }

  const api = { parse, describe, names, rename, join, dropTerm, toText };
  root.FBExpr = api;
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
})(typeof window !== 'undefined' ? window : globalThis);
