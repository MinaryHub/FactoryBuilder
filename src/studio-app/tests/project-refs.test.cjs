// 이름 바꾸기와 조건식 편집 검사. 실행: node --test src/studio-app/tests/*.test.cjs
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const root = path.join(__dirname, '..', '..', '..');
const FBExpr = require('../public/expression.js');
const FBRefs = require('../public/project-refs.js');
const load = t => JSON.parse(fs.readFileSync(path.join(root, 'templates', t, 'project.json'), 'utf8'));

for (const template of fs.readdirSync(path.join(root, 'templates')).filter(t => fs.existsSync(path.join(root, 'templates', t, 'project.json')))) {
  test(`${template}: 이름을 바꾸면 쓰이는 곳이 모두 따라간다`, () => {
    const p = load(template);
    const rename = (kind, item, key, to, scope) => {
      const from = item[key];
      const uses = FBRefs.find(p, kind, from, scope).length;
      item[key] = to;
      assert.equal(FBRefs.rename(p, kind, String(from), String(to), scope), uses, `${kind} ${from}`);
      assert.equal(FBRefs.find(p, kind, from, scope).length, 0, `${kind} ${from}이(가) 남아 있음`);
      assert.equal(FBRefs.find(p, kind, to, scope).length, uses, `${kind} ${to}`);
    };
    for (const a of p.axes) {
      for (const pos of a.positions) rename('position', pos, 'id', `${pos.id}_n`, a.id);
      rename('axis', a, 'id', `${a.id}_n`);
    }
    for (const d of p.devices) rename('device', d, 'id', `${d.id}_n`);
    for (const io of p.ioPoints) rename('io', io, 'id', `N${io.id}`);
    for (const s of p.handshakeSignals) rename('signal', s, 'id', `${s.id}_n`);
    for (const a of p.alarms) rename('alarm', a, 'code', a.code + 50000);
    for (const u of p.units) for (const s of u.states) rename('state', s, 'id', `${s.id}_n`, u.id);
    // 코드가 읽는 자리에는 옛 이름이 없어야 한다 (사람이 읽는 설명은 바꾸지 않는다)
    const code = JSON.stringify(p, (k, v) => (['name', 'description', 'message', 'causeHint', 'label', 'scriptPreview'].includes(k) ? undefined : v));
    for (const old of [...load(template).axes, ...load(template).devices, ...load(template).ioPoints, ...load(template).handshakeSignals].map(x => x.id)) {
      assert.ok(!new RegExp(`(?<![A-Za-z0-9_])${old}(?![A-Za-z0-9_])`).test(code), `${old}이(가) 남아 있음`);
    }
  });
}

test('조건 붙이기: 또는(||)이 든 식에 그리고(&&)로 붙여도 뜻이 바뀌지 않는다', () => {
  assert.match(FBExpr.join('A || B', 'C', '&&'), /^\(A \|\| B\) && C$/);
  assert.equal(FBExpr.join('', 'C', '&&'), 'C');
});

test('조건 빼기: 이름이 비슷한 신호는 남긴다', () => {
  const left = FBExpr.dropTerm('HS_Part == 1 && HS_PartReady == 1', 'HS_Part');
  assert.ok(/HS_PartReady/.test(left) && !/HS_Part\b/.test(left), left);
});
