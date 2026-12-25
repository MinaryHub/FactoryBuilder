// 앱 안의 확인·입력 창과 펼침 메뉴. 브라우저 기본 창(confirm/prompt) 대신 쓴다.
// - FBDialog.confirm({...}) → true/false (alt 버튼을 두면 'alt'도),  FBDialog.prompt({...}) → 문자열 또는 null(취소)
// - 메뉴: <button data-menu="아이디"> 를 누르면 그 아이디의 .menu 가 열리고, 바깥을 누르거나 Esc를 누르면 닫힌다.
(() => {
  const esc = s => String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

  function open({ title, message = '', ok = '확인', cancel = '취소', danger = false, alt = '', field = null }) {
    return new Promise(resolve => {
      const d = document.createElement('dialog');
      d.className = 'fb-dialog';
      const input = !field ? ''
        : field.multiline ? `<textarea class="fb-dialog-input" rows="3" maxlength="500" placeholder="${esc(field.placeholder)}">${esc(field.value)}</textarea>`
        : `<input class="fb-dialog-input" type="${field.type || 'text'}" ${field.type === 'password' ? 'autocomplete="off" inputmode="numeric"' : ''} placeholder="${esc(field.placeholder)}" value="${esc(field.value)}" />`;
      d.innerHTML = `<form method="dialog">
        <h2>${esc(title)}</h2>
        ${message ? `<p>${esc(message).replace(/\n/g, '<br>')}</p>` : ''}
        ${field ? `<label><span>${esc(field.label)}</span>${input}</label>` : ''}
        <div class="fb-dialog-actions">
          <button type="button" class="btn" data-dlg-cancel>${esc(cancel)}</button>
          ${alt ? `<button type="button" class="btn btn-danger-outline" data-dlg-alt>${esc(alt)}</button>` : ''}
          <button type="submit" class="btn ${danger ? 'btn-danger' : 'btn-primary'}" data-dlg-ok>${esc(ok)}</button>
        </div>
      </form>`;
      const box = d.querySelector('.fb-dialog-input');
      let answer = field ? null : false;
      d.querySelector('form').addEventListener('submit', () => { answer = field ? box.value : true; });
      d.querySelector('[data-dlg-cancel]').addEventListener('click', () => d.close());
      d.querySelector('[data-dlg-alt]')?.addEventListener('click', () => { answer = 'alt'; d.close(); });
      d.addEventListener('close', () => { d.remove(); resolve(answer); });
      // 창이 떠 있는 동안 화면 단축키(저장·실행 취소)가 뒤에서 실행되지 않게 한다
      d.addEventListener('keydown', e => e.stopPropagation());
      document.body.appendChild(d);
      d.showModal();
      if (box) { box.focus(); box.select(); }
      // 되돌릴 수 없는 일은 Enter를 습관적으로 눌러도 실행되지 않게 [취소]에 초점을 둔다
      else d.querySelector(danger ? '[data-dlg-cancel]' : '[data-dlg-ok]').focus();
    });
  }

  function closeMenus(except = null) {
    document.querySelectorAll('.menu:not([hidden])').forEach(m => {
      if (m === except) return;
      m.hidden = true;
      document.querySelector(`[data-menu="${m.id}"]`)?.setAttribute('aria-expanded', 'false');
    });
  }

  document.addEventListener('click', e => {
    const btn = e.target.closest('[data-menu]');
    if (btn) {
      const menu = document.getElementById(btn.dataset.menu);
      closeMenus(menu);
      menu.hidden = !menu.hidden;
      btn.setAttribute('aria-expanded', String(!menu.hidden));
      if (!menu.hidden) {
        menu.dispatchEvent(new CustomEvent('menu-open'));
        // 키보드로 열었을 때만 첫 항목으로 옮긴다 (마우스로 열면 클릭 좌표가 있다)
        if (e.detail === 0) menu.querySelector('button, a')?.focus();
      }
      return;
    }
    // 메뉴 항목을 누르면 닫는다. 켜고 끄는 항목(data-menu-keep)은 바뀐 상태가 보이게 열어 둔다.
    if (!e.target.closest('.menu') || e.target.closest('.menu button:not([data-menu-keep]), .menu a')) closeMenus();
  });
  document.addEventListener('keydown', e => {
    const menu = document.querySelector('.menu:not([hidden])');
    if (!menu) return;
    if (e.key === 'Escape') {
      closeMenus();
      document.querySelector(`[data-menu="${menu.id}"]`)?.focus();
    } else if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      const items = [...menu.querySelectorAll('button, a')].filter(x => x.offsetParent);
      const at = items.indexOf(document.activeElement);
      items[(at + (e.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length]?.focus();
      e.preventDefault();
    }
  });

  window.FBDialog = { confirm: o => open(o), prompt: o => open({ ...o, field: { label: '', value: '', placeholder: '', ...o.field } }) };
})();
