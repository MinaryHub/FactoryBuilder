// PackML 운전 버튼 상태 가드 + 쉬운 말 안내.
// - 현재 PackML 상태에서 서버가 허용하는 명령 버튼만 활성화한다.
//   서버 측 전이표(FactoryBuilder.Core/PackMl/PackMlStateMachine.cs TryApplyCommand)와 반드시 일치시킬 것.
// - 상태·명령을 현장 용어(한국어)로 바꾸고, 지금 무엇을 누르면 되는지 한 줄 안내를 만든다.
(() => {
  const ALLOWED = {
    Stopped: ['Reset'],
    Complete: ['Reset'],
    Resetting: ['Stop'], // 실장비 원점 복귀를 기다리는 동안 [정지]로 취소할 수 있다
    Idle: ['Start', 'Stop'],
    Starting: ['Stop'],
    Execute: ['Hold', 'Stop'],
    Held: ['Unhold', 'Stop'],
    Aborted: ['Clear']
  };

  // 명령 버튼 표시 이름 (괄호 안 영문은 PackML 표준 명령)
  const COMMANDS = {
    Reset: '원점 초기화',
    Start: '자동 시작',
    Hold: '일시정지',
    Unhold: '운전 재개',
    Stop: '정지',
    Clear: '알람 해제',
    Abort: '비상정지'
  };

  // tone: ok(초록) / busy(파랑) / warn(노랑) / stop(회색) / err(빨강)
  const STATES = {
    Stopped:   { label: '정지됨',       tone: 'stop', hint: '[원점 초기화]를 눌러 설비를 시작 위치로 보내세요.' },
    Resetting: { label: '원점 복귀 중', tone: 'busy', hint: '축이 원점을 찾고 실린더가 시작 위치로 가는 중입니다. 취소하려면 [정지].' },
    Idle:      { label: '운전 준비 완료', tone: 'ok', hint: '[자동 시작]을 누르면 생산을 시작합니다.' },
    Starting:  { label: '시작 중',      tone: 'busy', hint: '자동 운전으로 들어가는 중입니다.' },
    Execute:   { label: '자동 운전 중', tone: 'ok',   hint: '생산 중입니다. 잠시 멈추려면 [일시정지], 끝내려면 [정지].' },
    Holding:   { label: '멈추는 중',    tone: 'warn', hint: '현재 동작을 마치고 멈추는 중입니다.' },
    Held:      { label: '일시정지됨',   tone: 'warn', hint: '점검이 끝나면 [운전 재개]로 멈춘 곳부터 이어서 생산합니다.' },
    Unholding: { label: '재개 중',      tone: 'busy', hint: '멈춘 곳부터 다시 시작하는 중입니다.' },
    Completing:{ label: '마무리 중',    tone: 'busy', hint: '목표 수량을 채워 마무리 중입니다.' },
    Complete:  { label: '생산 완료',    tone: 'ok',   hint: '목표 수량을 다 만들었습니다. 다음 생산은 [원점 초기화]부터.' },
    Aborting:  { label: '비상정지 중',  tone: 'err',  hint: '모든 출력을 끊는 중입니다.' },
    Aborted:   { label: '비상정지됨',   tone: 'err',  hint: '원인을 없앤 뒤 [알람 해제] → [원점 초기화] 순서로 복구하세요.' },
    Clearing:  { label: '알람 해제 중', tone: 'busy', hint: '알람을 지우는 중입니다.' }
  };

  const stateLabel = state => STATES[state]?.label || state || '연결 대기';
  const commandLabel = cmd => COMMANDS[cmd] || cmd;

  // 지금 할 일 한 줄. 비상정지 래치·알람이 있으면 그것을 먼저 안내한다.
  function hint(state, { estopLatched = false, alarm = null, startBlockers = [], cycleStop = false } = {}) {
    if (!state) return '설비와 연결하는 중입니다…';
    if (estopLatched && state !== 'Aborted') {
      return '비상정지 스위치나 안전문이 걸려 있습니다. 원인을 해제한 뒤 진행하세요.';
    }
    if (alarm && state === 'Held') {
      return `알람 ${alarm.code}: ${alarm.causeHint || alarm.message || '원인을 확인하세요'} → 조치 후 [운전 재개]`;
    }
    // 고칠 것이 남아 있으면 [자동 시작]을 눌러도 거부된다. 누르기 전에 알려 준다.
    if (startBlockers?.length && ['Stopped', 'Idle', 'Complete'].includes(state)) {
      return `아직 자동 운전을 시작할 수 없습니다: ${startBlockers[0]}${startBlockers.length > 1 ? ` (외 ${startBlockers.length - 1}건)` : ''}`;
    }
    if (cycleStop && state === 'Execute') return '지금 만드는 제품이 끝나면 일시정지합니다.';
    return STATES[state]?.hint || '';
  }

  // Abort(비상정지)는 어떤 상태에서도, 연결 상태와 무관하게 절대 비활성화하지 않는다.
  function apply(state, root = document) {
    const allowed = ALLOWED[state] || [];
    root.querySelectorAll('[data-packml]').forEach(btn => {
      const cmd = btn.dataset.packml;
      if (cmd === 'Abort') {
        btn.disabled = false;
        return;
      }
      const ok = allowed.includes(cmd);
      btn.disabled = !ok;
      btn.classList.toggle('packml-unavailable', !ok);
      if (ok) {
        btn.removeAttribute('title');
      } else {
        const can = allowed.map(commandLabel).join(', ');
        btn.title = state
          ? `지금(${stateLabel(state)})은 누를 수 없습니다.${can ? ` 지금 가능한 버튼: ${can}` : ''}`
          : '설비 상태를 받지 못해 누를 수 없습니다';
      }
    });
  }

  // 첫 텔레메트리 수신 전에는 비상정지만 활성화한다.
  apply(null);

  window.PackMlGuard = {
    apply,
    allowed: state => (ALLOWED[state] || []).concat('Abort'),
    stateLabel,
    stateTone: state => STATES[state]?.tone || 'stop',
    commandLabel,
    hint
  };
})();
