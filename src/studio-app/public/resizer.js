// Interactive Mouse-Draggable Splitters & Viewport Resizer Engine for FactoryBuilder Studio
// Supports:
//  - Left <-> Right column splitters across all split-grid / hal-grid / camera-split panes
//  - FSM Canvas <-> Right-Side Node Inspector drawer width splitter
//  - Top <-> Bottom Digital Twin <-> Fault Injection height splitter
//  - Bottom height-resize handles on internal canvases, code viewers, consoles & scroll tables
//  - Double-click any splitter/handle to restore its default size, plus global 1-click Reset
(() => {
  const STORAGE_PREFIX = 'fb_pane_layout_v1:';
  const resetCallbacks = [];
  let rafNotifyId = 0;

  function loadSaved(key) {
    try {
      return localStorage.getItem(STORAGE_PREFIX + key);
    } catch {
      return null;
    }
  }

  function saveValue(key, val) {
    try {
      if (val === null || val === undefined || val === '') {
        localStorage.removeItem(STORAGE_PREFIX + key);
      } else {
        localStorage.setItem(STORAGE_PREFIX + key, String(val));
      }
    } catch {
      // Ignore storage quota errors
    }
  }

  function clearAllSaved() {
    try {
      const toRemove = [];
      for (let i = 0; i < localStorage.length; i++) {
        const k = localStorage.key(i);
        if (k && k.startsWith(STORAGE_PREFIX)) toRemove.push(k);
      }
      toRemove.forEach(k => localStorage.removeItem(k));
    } catch {
      // Ignore storage errors
    }
  }

  function notifyPaneResized(finalCommit = false) {
    if (finalCommit) {
      if (rafNotifyId) {
        cancelAnimationFrame(rafNotifyId);
        rafNotifyId = 0;
      }
      window.dispatchEvent(new CustomEvent('fb:pane-resized', { detail: { final: true } }));
      return;
    }
    if (rafNotifyId) return;
    rafNotifyId = requestAnimationFrame(() => {
      rafNotifyId = 0;
      window.dispatchEvent(new CustomEvent('fb:pane-resized', { detail: { final: false } }));
    });
  }

  function beginDragState(axis) {
    document.body.classList.add('fb-resizing', axis === 'col' ? 'fb-resizing-col' : 'fb-resizing-row');
  }

  function endDragState() {
    document.body.classList.remove('fb-resizing', 'fb-resizing-col', 'fb-resizing-row');
  }

  // 1. Left <-> Right Column Splitters
  function enhanceColumnSplit(grid, key, defaultLeftPct, minColPx = 220) {
    if (!grid || grid.dataset.fbSplitEnhanced === '1') return;
    const directChildren = Array.from(grid.children);
    if (directChildren.length < 2) return;

    grid.dataset.fbSplitEnhanced = '1';
    grid.style.removeProperty('grid-template-columns');
    grid.style.removeProperty('gap');
    grid.classList.add('fb-resizable-grid');
    grid.style.setProperty('--fb-col-min', `${minColPx}px`);

    const savedPct = parseFloat(loadSaved(key));
    const initialPct = Number.isFinite(savedPct) && savedPct >= 14 && savedPct <= 86
      ? savedPct
      : defaultLeftPct;
    grid.style.setProperty('--fb-left-pct', `${initialPct.toFixed(2)}%`);

    const splitter = document.createElement('div');
    splitter.className = 'fb-splitter fb-splitter-col';
    splitter.setAttribute('role', 'separator');
    splitter.setAttribute('aria-orientation', 'vertical');
    splitter.title = '드래그: 좌·우 창 폭 조절 | 더블클릭: 기본 비율 복원';
    splitter.innerHTML = '<span class="fb-splitter-grip"></span>';

    directChildren[0].insertAdjacentElement('afterend', splitter);

    let dragging = false;

    splitter.addEventListener('pointerdown', ev => {
      if (ev.button !== 0) return;
      ev.preventDefault();
      ev.stopPropagation();
      dragging = true;
      splitter.classList.add('active');
      splitter.setPointerCapture(ev.pointerId);
      beginDragState('col');
    });

    splitter.addEventListener('pointermove', ev => {
      if (!dragging) return;
      const rect = grid.getBoundingClientRect();
      if (rect.width < minColPx * 2 + 24) return;
      const minPct = Math.max(14, (minColPx / rect.width) * 100);
      const maxPct = Math.min(86, 100 - minPct);
      const rawPct = ((ev.clientX - rect.left - 5) / rect.width) * 100;
      const clamped = Math.max(minPct, Math.min(maxPct, rawPct));
      grid.style.setProperty('--fb-left-pct', `${clamped.toFixed(2)}%`);
      notifyPaneResized(false);
    });

    const stopDrag = ev => {
      if (!dragging) return;
      dragging = false;
      splitter.classList.remove('active');
      if (ev?.pointerId !== undefined && splitter.hasPointerCapture(ev.pointerId)) {
        splitter.releasePointerCapture(ev.pointerId);
      }
      endDragState();
      const cur = parseFloat(grid.style.getPropertyValue('--fb-left-pct'));
      if (Number.isFinite(cur)) saveValue(key, cur.toFixed(2));
      notifyPaneResized(true);
    };

    splitter.addEventListener('pointerup', stopDrag);
    splitter.addEventListener('pointercancel', stopDrag);

    const resetFn = () => {
      grid.style.setProperty('--fb-left-pct', `${defaultLeftPct.toFixed(2)}%`);
      saveValue(key, null);
    };

    splitter.addEventListener('dblclick', ev => {
      ev.preventDefault();
      resetFn();
      notifyPaneResized(true);
    });

    resetCallbacks.push(resetFn);
  }

  // 2. Tab 1 FSM Canvas <-> Right-Side Node Inspector Drawer Splitter
  function enhanceFsmWorkbenchSplitter() {
    const workbench = document.querySelector('.fsm-workbench');
    const canvasWrap = document.getElementById('fsmCanvasWrap');
    const inspector = document.getElementById('nodeInspector');
    if (!workbench || !canvasWrap || !inspector || workbench.dataset.fbWbEnhanced === '1') return;

    workbench.dataset.fbWbEnhanced = '1';
    workbench.classList.add('fb-resizable-workbench');

    const splitter = document.createElement('div');
    splitter.className = 'fb-splitter fb-splitter-col fb-inspector-splitter';
    splitter.id = 'fsmInspectorSplitter';
    splitter.setAttribute('role', 'separator');
    splitter.setAttribute('aria-orientation', 'vertical');
    splitter.title = '드래그: 시퀀스 캔버스 ⇄ 노드 편집창 폭 조절 | 더블클릭: 기본폭 복원';
    splitter.innerHTML = '<span class="fb-splitter-grip"></span>';

    workbench.insertBefore(splitter, inspector);

    const savedW = parseInt(loadSaved('inspector:width'), 10);
    if (Number.isFinite(savedW) && savedW >= 240 && savedW <= 900) {
      inspector.style.width = `${savedW}px`;
    }

    const syncVisibility = () => {
      const collapsed = inspector.classList.contains('collapsed');
      splitter.classList.toggle('hidden', collapsed);
    };
    syncVisibility();

    const obs = new MutationObserver(syncVisibility);
    obs.observe(inspector, { attributes: true, attributeFilter: ['class'] });

    let dragging = false;

    splitter.addEventListener('pointerdown', ev => {
      if (ev.button !== 0) return;
      ev.preventDefault();
      ev.stopPropagation();
      dragging = true;
      splitter.classList.add('active');
      splitter.setPointerCapture(ev.pointerId);
      beginDragState('col');
    });

    splitter.addEventListener('pointermove', ev => {
      if (!dragging) return;
      const wbRect = workbench.getBoundingClientRect();
      const maxW = Math.max(280, Math.floor(wbRect.width - 260));
      const nextW = Math.round(Math.max(240, Math.min(maxW, wbRect.right - ev.clientX - 5)));
      inspector.style.width = `${nextW}px`;
      notifyPaneResized(false);
    });

    const stopDrag = ev => {
      if (!dragging) return;
      dragging = false;
      splitter.classList.remove('active');
      if (ev?.pointerId !== undefined && splitter.hasPointerCapture(ev.pointerId)) {
        splitter.releasePointerCapture(ev.pointerId);
      }
      endDragState();
      const curW = parseInt(inspector.style.width, 10);
      if (Number.isFinite(curW)) saveValue('inspector:width', curW);
      notifyPaneResized(true);
    };

    splitter.addEventListener('pointerup', stopDrag);
    splitter.addEventListener('pointercancel', stopDrag);

    const resetFn = () => {
      inspector.style.width = '';
      saveValue('inspector:width', null);
    };

    splitter.addEventListener('dblclick', ev => {
      ev.preventDefault();
      resetFn();
      notifyPaneResized(true);
    });

    resetCallbacks.push(resetFn);
  }

  // 3. Tab 1 Right Column: Digital Twin (Top) <-> Fault Injection (Bottom) Splitter
  function enhanceTwinRightColumnSplitter() {
    const rightCol = document.querySelector('#tab-twin .right-column');
    const twinPanel = rightCol?.querySelector('.twin-panel');
    const faultPanel = rightCol?.querySelector('.fault-panel');
    const twin3d = document.getElementById('twin3dCanvas');
    const twin2d = document.getElementById('twinSvg');
    if (!rightCol || !twinPanel || !faultPanel || (!twin3d && !twin2d)) return;
    if (rightCol.dataset.fbRowEnhanced === '1') return;

    rightCol.dataset.fbRowEnhanced = '1';
    rightCol.classList.add('fb-resizable-col-stack');

    const splitter = document.createElement('div');
    splitter.className = 'fb-splitter fb-splitter-row';
    splitter.setAttribute('role', 'separator');
    splitter.setAttribute('aria-orientation', 'horizontal');
    splitter.title = '드래그: 3D 디지털 트윈 ⇅ 결함 주입 창 높이 조절 | 더블클릭: 기본 높이(215px) 복원';
    splitter.innerHTML = '<span class="fb-splitter-grip-h"></span>';

    twinPanel.insertAdjacentElement('afterend', splitter);

    const applyTwinHeight = px => {
      const val = px ? `${px}px` : '';
      if (twin3d) twin3d.style.height = val;
      if (twin2d) twin2d.style.height = val;
    };

    const savedH = parseInt(loadSaved('height:twin-viewport'), 10);
    if (Number.isFinite(savedH) && savedH >= 130 && savedH <= 850) {
      applyTwinHeight(savedH);
    }

    let dragging = false;
    let startY = 0;
    let startH = 215;

    splitter.addEventListener('pointerdown', ev => {
      if (ev.button !== 0) return;
      ev.preventDefault();
      ev.stopPropagation();
      dragging = true;
      const activeEl = (twin3d && !twin3d.classList.contains('hidden')) ? twin3d : twin2d;
      startY = ev.clientY;
      startH = activeEl?.getBoundingClientRect().height || 215;
      splitter.classList.add('active');
      splitter.setPointerCapture(ev.pointerId);
      beginDragState('row');
    });

    splitter.addEventListener('pointermove', ev => {
      if (!dragging) return;
      const nextH = Math.round(Math.max(135, Math.min(820, startH + (ev.clientY - startY))));
      applyTwinHeight(nextH);
      notifyPaneResized(false);
    });

    const stopDrag = ev => {
      if (!dragging) return;
      dragging = false;
      splitter.classList.remove('active');
      if (ev?.pointerId !== undefined && splitter.hasPointerCapture(ev.pointerId)) {
        splitter.releasePointerCapture(ev.pointerId);
      }
      endDragState();
      const curH = parseInt(twin3d?.style.height || twin2d?.style.height || '', 10);
      if (Number.isFinite(curH)) saveValue('height:twin-viewport', curH);
      notifyPaneResized(true);
    };

    splitter.addEventListener('pointerup', stopDrag);
    splitter.addEventListener('pointercancel', stopDrag);

    const resetFn = () => {
      applyTwinHeight(null);
      saveValue('height:twin-viewport', null);
    };

    splitter.addEventListener('dblclick', ev => {
      ev.preventDefault();
      resetFn();
      notifyPaneResized(true);
    });

    resetCallbacks.push(resetFn);
  }

  // 4. Universal Bottom Height-Resize Handles for Internal Canvases, Code Viewers, Consoles & Scroll Boxes
  function attachBottomHeightHandle(targetEl, key, minH = 120, maxH = 1100) {
    if (!targetEl || targetEl.dataset.fbHeightEnhanced === '1') return;
    targetEl.dataset.fbHeightEnhanced = '1';

    const origInline = {
      height: targetEl.style.height || '',
      maxHeight: targetEl.style.maxHeight || '',
      minHeight: targetEl.style.minHeight || '',
      flex: targetEl.style.flex || ''
    };

    const applyHeight = px => {
      if (!px) {
        targetEl.style.height = origInline.height;
        targetEl.style.maxHeight = origInline.maxHeight;
        targetEl.style.minHeight = origInline.minHeight;
        targetEl.style.flex = origInline.flex;
      } else {
        targetEl.style.height = `${px}px`;
        targetEl.style.maxHeight = `${px}px`;
        targetEl.style.minHeight = `${Math.min(minH, px)}px`;
        targetEl.style.flex = '0 0 auto';
      }
    };

    const savedH = parseInt(loadSaved(key), 10);
    if (Number.isFinite(savedH) && savedH >= minH && savedH <= maxH) {
      applyHeight(savedH);
    }

    const handle = document.createElement('div');
    handle.className = 'fb-splitter fb-splitter-row fb-height-resizer';
    handle.setAttribute('role', 'separator');
    handle.setAttribute('aria-orientation', 'horizontal');
    handle.title = '드래그: 이 영역 세로 높이 조절 | 더블클릭: 기본 높이 복원';
    handle.innerHTML = '<span class="fb-splitter-grip-h"></span>';

    targetEl.insertAdjacentElement('afterend', handle);

    let dragging = false;
    let startY = 0;
    let startH = 200;

    handle.addEventListener('pointerdown', ev => {
      if (ev.button !== 0) return;
      ev.preventDefault();
      ev.stopPropagation();
      dragging = true;
      startY = ev.clientY;
      startH = targetEl.getBoundingClientRect().height || minH;
      handle.classList.add('active');
      handle.setPointerCapture(ev.pointerId);
      beginDragState('row');
    });

    handle.addEventListener('pointermove', ev => {
      if (!dragging) return;
      const nextH = Math.round(Math.max(minH, Math.min(maxH, startH + (ev.clientY - startY))));
      applyHeight(nextH);
      notifyPaneResized(false);
    });

    const stopDrag = ev => {
      if (!dragging) return;
      dragging = false;
      handle.classList.remove('active');
      if (ev?.pointerId !== undefined && handle.hasPointerCapture(ev.pointerId)) {
        handle.releasePointerCapture(ev.pointerId);
      }
      endDragState();
      const curH = parseInt(targetEl.style.height || '', 10);
      if (Number.isFinite(curH)) saveValue(key, curH);
      notifyPaneResized(true);
    };

    handle.addEventListener('pointerup', stopDrag);
    handle.addEventListener('pointercancel', stopDrag);

    const resetFn = () => {
      applyHeight(null);
      saveValue(key, null);
    };

    handle.addEventListener('dblclick', ev => {
      ev.preventDefault();
      resetFn();
      notifyPaneResized(true);
    });

    resetCallbacks.push(resetFn);
  }

  function enhanceAllHeightTargets() {
    const specs = [
      { sel: '.fsm-workbench', key: 'h:fsm-workbench', min: 320, max: 1400 },
      { sel: '#axesConfigContainer', key: 'h:axes-config', min: 150, max: 1100 },
      { sel: '#ioMatrixContainer', key: 'h:io-matrix', min: 110, max: 900 },
      { sel: '#ladderRungsContainer', key: 'h:ladder-rungs', min: 110, max: 900 },
      { sel: '#codeViewerContent', key: 'h:code-viewer', min: 160, max: 1200 },
      { sel: '#semanticDiffTable', wrap: 'div', key: 'h:sem-diff-tbl', min: 90, max: 750 },
      { sel: '#unifiedDiffViewer', key: 'h:uni-diff', min: 120, max: 950 },
      { sel: '#driverCardsContainer', key: 'h:drv-cards', min: 160, max: 1100 },
      { sel: '#etherCatBrowserBox', key: 'h:ec-box', min: 180, max: 1100 },
      { sel: '#secsGemConsole', key: 'h:gem-console', min: 160, max: 1100 },
      { sel: '#opcUaBrowserBox', key: 'h:opc-box', min: 180, max: 1100 },
      { sel: '#indNetBrowserBox', key: 'h:ind-box', min: 180, max: 1100 },
      { sel: '#auditHistoryTable', wrap: '.audit-scroll', key: 'h:audit-tbl', min: 160, max: 1100 },
      { sel: '#eventLogConsole', key: 'h:event-log', min: 160, max: 1100 },
      { sel: '#fatResultsTable', wrap: '.audit-scroll', key: 'h:fat-tbl', min: 160, max: 1100 },
      { sel: '#oscilloscopeCanvas', key: 'h:scope-canvas', min: 170, max: 950 },
      { sel: '#stepBottleneckContainer', key: 'h:bottleneck', min: 160, max: 1100 },
      { sel: '#visionArchiveTable', wrap: '.audit-scroll', key: 'h:vis-arch', min: 110, max: 800 },
      { sel: '#calPointsTable', wrap: '.audit-scroll', key: 'h:cal-pts', min: 120, max: 850 },
      { sel: '#spcChartCanvas', key: 'h:spc-canvas', min: 160, max: 850 },
      { sel: '#bangDbLotsTable', wrap: '.audit-scroll', key: 'h:bang-lots', min: 100, max: 750 },
      { sel: '#fdcAnomaliesTable', wrap: '.audit-scroll', key: 'h:fdc-anom', min: 120, max: 850 },
      { sel: '#sopChecklistContainer', key: 'h:sop-list', min: 120, max: 850 },
      { sel: '#e84WaveformCanvas', key: 'h:e84-wave', min: 120, max: 750 },
      { sel: '#e84LogList', wrap: '.audit-scroll', key: 'h:e84-log', min: 80, max: 600 },
      { sel: '#fleetEventList', wrap: '.audit-scroll', key: 'h:fleet-log', min: 80, max: 600 },
      { sel: '#genealogyTable', wrap: '.audit-scroll', key: 'h:gen-tbl', min: 100, max: 750 },
      { sel: '#r2rTrendCanvas', key: 'h:r2r-canvas', min: 110, max: 700 },
      { sel: '#blackboxTwinCanvas', key: 'h:bb-twin', min: 160, max: 850 },
      { sel: '#scurveChartCanvas', key: 'h:scurve-canvas', min: 170, max: 950 }
    ];

    for (const sp of specs) {
      const base = document.querySelector(sp.sel);
      if (!base) continue;
      const target = sp.wrap
        ? (sp.wrap === 'div' ? base.parentElement : base.closest(sp.wrap))
        : base;
      if (target) {
        attachBottomHeightHandle(target, sp.key, sp.min, sp.max);
      }
    }
  }

  function resetAllPaneLayouts() {
    clearAllSaved();
    resetCallbacks.forEach(fn => fn());
    notifyPaneResized(true);
  }

  function initPaneResizers() {
    // Enhance all .split-grid containers with their natural initial ratios
    document.querySelectorAll('main.workspace .split-grid').forEach((grid, idx) => {
      const tabPanel = grid.closest('.tab-panel');
      const tabId = tabPanel?.id || `grid-${idx}`;
      let defPct = 60.0; // 1.5fr / (1.5fr + 1fr)
      if (grid.classList.contains('twin-tab-grid')) {
        defPct = 67.4;   // 1.82fr / (1.82fr + 0.88fr)
      } else if (tabId === 'tab-trace-apc') {
        defPct = 53.3;   // 1.12fr / (1.12fr + 0.98fr)
      } else if (tabId === 'tab-rt-scurve') {
        defPct = 53.5;   // 1.15fr / (1.15fr + 1fr)
      }
      enhanceColumnSplit(grid, `split:${tabId}`, defPct, 230);
    });

    // Enhance Tab 2 Hardware Top Split (.hal-grid)
    const halGrid = document.querySelector('#tab-hal .hal-grid');
    if (halGrid) {
      enhanceColumnSplit(halGrid, 'split:tab-hal', 53.5, 240);
    }

    // Enhance Tab 8 Internal Vision Camera Viewport Split
    const visionCamSplit = document.getElementById('visionCameraSplit');
    if (visionCamSplit) {
      enhanceColumnSplit(visionCamSplit, 'split:vision-cam', 35.0, 175);
    }

    // Enhance Tab 1 FSM Canvas <-> Side Node Inspector Drawer
    enhanceFsmWorkbenchSplitter();

    // Enhance Tab 1 Right Column Digital Twin <-> Fault Injection
    enhanceTwinRightColumnSplitter();

    // Enhance Internal Charts, Viewports, Code Viewers & Scroll Tables
    enhanceAllHeightTargets();

    // Global 1-click Reset Button in Tabbar
    document.getElementById('resetPaneLayoutBtn')?.addEventListener('click', () => {
      resetAllPaneLayouts();
      const toast = document.getElementById('manualFeedbackToast');
      if (toast) {
        toast.textContent = '📐 모든 내부 창의 가로·세로 크기가 기본 비율로 초기화되었습니다.';
        toast.className = 'toast ok';
        toast.classList.remove('hidden');
        setTimeout(() => toast.classList.add('hidden'), 2600);
      }
    });
  }

  if (document.readyState === 'loading') {
    window.addEventListener('DOMContentLoaded', initPaneResizers);
  } else {
    initPaneResizers();
  }
})();
