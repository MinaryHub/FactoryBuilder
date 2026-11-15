// PackML 운전 버튼 상태 가드: 현재 PackML 상태에서 서버가 허용하는 명령 버튼만 활성화한다.
// 서버 측 전이표(FactoryBuilder.Core/PackMl/PackMlStateMachine.cs TryApplyCommand)와 반드시 일치시킬 것.
// layout-builder-3d/public/packml-guard.js 에 동일 사본이 있다.
(() => {
  const ALLOWED = {
    Stopped: ['Reset'],
    Complete: ['Reset'],
    Idle: ['Start', 'Stop'],
    Starting: ['Stop'],
    Execute: ['Hold', 'Stop'],
    Held: ['Unhold', 'Stop'],
    Aborted: ['Clear']
  };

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
        btn.title = state
          ? `현재 상태(${state})에서는 사용할 수 없습니다`
          : '설비 상태를 수신하지 못해 사용할 수 없습니다';
      }
    });
  }

  // 첫 텔레메트리 수신 전에는 비상정지만 활성화한다.
  apply(null);

  window.PackMlGuard = { apply, allowed: state => (ALLOWED[state] || []).concat('Abort') };
})();
