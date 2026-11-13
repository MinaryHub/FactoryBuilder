// FactoryLayoutBuilder — Multi-Viewport 1:1mm CAD Authoring, Raycast Ghost Placement, Smart Snap & Scale Engine
(function () {
  class LayoutCadRenderer3D {
    constructor(canvas, callbacks = {}) {
      this.canvas = canvas;
      this.ctx = canvas.getContext('2d');
      this.callbacks = callbacks;

      // Multi-viewport layout: 'single' | 'split2' | 'split3'
      this.viewLayout = 'single';

      // Shared camera pivot (focusable with 'F' key)
      this.pivot = { x: 215, y: 35, z: 0 };

      // Per-pane independent camera state
      this.panes = {
        main: {
          id: 'main',
          title: '3D ORBIT (자유궤도)',
          camQuat: this.quatFromEuler(-0.46, -0.58, 0),
          orthoMode: false,
          zoom: 1.05,
          panX: 0,
          panY: 18,
          planeMode: 'xz'
        },
        top: {
          id: 'top',
          title: 'TOP 평면도 (X-Z)',
          camQuat: this.quatFromEuler(-Math.PI / 2, 0, 0),
          orthoMode: true,
          zoom: 0.92,
          panX: 0,
          panY: 0,
          planeMode: 'xz'
        },
        front: {
          id: 'front',
          title: 'FRONT 정면도 (X-Y)',
          camQuat: this.quatFromEuler(0, 0, 0),
          orthoMode: true,
          zoom: 0.95,
          panX: 0,
          panY: 22,
          planeMode: 'xy'
        }
      };

      // CAD Overlays & Authoring Toggles
      this.showSnapGuides = true;
      this.showDims = true;
      this.showTeaching = true;
      this.showSensors = true;
      this.showSafety = true;
      this.showBones = true;
      this.snapStepMm = 5;

      // Selection (primary + multi-selection set of node IDs)
      this.selected = null; // { type: 'node' | 'sensor', id: string }
      this.multiSelectedNodeIds = new Set();

      // Ghost Placement State: { label, sizeMm:{x,y,z}, colorHex, yawDeg, worldPos:{x,y,z}, hostNodeId, hostNodeName }
      this.ghostSpec = null;

      // Active Magnetic Snap Guides during drag/ghost: [{ axis:'x'|'z', value:number, label:string, color:string }]
      this.activeSnapGuides = [];

      // Hit-test caches rebuilt per render (tagged with paneId)
      this.paneRects = [];
      this.hitPolys = [];
      this.gizmoHandles = []; // { paneId, kind:'axis'|'scale'|'planar', axis:'x'|'y'|'z'|'plane', x1,y1,x2,y2 }

      // Pointer / Drag state
      this.dragMode = null; // 'orbit' | 'pan' | 'gizmoAxis' | 'scaleGrip' | 'planarBody'
      this.activePaneId = 'main';
      this.activeGizmoAxis = null;
      this.gizmoAccumMm = 0;
      this.planarStartHit = null;
      this.planarLastSnapped = null;
      this.dragDidMutate = false;
      this.pointerMoved = false;
      this.lastX = 0;
      this.lastY = 0;

      // Scene data
      this.layout = null;
      this.frame = null;
      this.catalog = null;
      this.telemetry = null;

      this.bindEvents();
    }

    // ==================== Quaternion & Matrix Math ====================
    quatMultiply(a, b) {
      return [
        a[0] * b[0] - a[1] * b[1] - a[2] * b[2] - a[3] * b[3],
        a[0] * b[1] + a[1] * b[0] + a[2] * b[3] - a[3] * b[2],
        a[0] * b[2] - a[1] * b[3] + a[2] * b[0] + a[3] * b[1],
        a[0] * b[3] + a[1] * b[2] - a[2] * b[1] + a[3] * b[0]
      ];
    }

    quatNormalize(q) {
      const len = Math.hypot(q[0], q[1], q[2], q[3]) || 1;
      return [q[0] / len, q[1] / len, q[2] / len, q[3] / len];
    }

    quatFromAxisAngle(ax, ay, az, angle) {
      const half = angle * 0.5;
      const s = Math.sin(half);
      return this.quatNormalize([Math.cos(half), ax * s, ay * s, az * s]);
    }

    quatFromEuler(pitchX, yawY, rollZ = 0) {
      const qx = this.quatFromAxisAngle(1, 0, 0, pitchX);
      const qy = this.quatFromAxisAngle(0, 1, 0, yawY);
      const qz = this.quatFromAxisAngle(0, 0, 1, rollZ);
      return this.quatNormalize(this.quatMultiply(qz, this.quatMultiply(qx, qy)));
    }

    quatToMat3(q) {
      const [w, x, y, z] = q;
      const xx = x * x, yy = y * y, zz = z * z;
      const xy = x * y, xz = x * z, yz = y * z;
      const wx = w * x, wy = w * y, wz = w * z;
      return [
        1 - 2 * (yy + zz), 2 * (xy - wz),     2 * (xz + wy),
        2 * (xy + wz),     1 - 2 * (xx + zz), 2 * (yz - wx),
        2 * (xz - wy),     2 * (yz + wx),     1 - 2 * (xx + yy)
      ];
    }

    setSplitLayout(mode) {
      this.viewLayout = mode || 'single';
      this.render();
    }

    setViewPreset(preset) {
      const p = this.panes.main;
      p.panX = 0;
      p.panY = 18;
      if (preset === 'top') {
        p.camQuat = this.quatFromEuler(-Math.PI / 2, 0, 0);
        p.orthoMode = true;
        p.planeMode = 'xz';
        p.title = 'TOP 평면도 (X-Z)';
      } else if (preset === 'front') {
        p.camQuat = this.quatFromEuler(0, 0, 0);
        p.orthoMode = true;
        p.planeMode = 'xy';
        p.title = 'FRONT 정면도 (X-Y)';
      } else if (preset === 'side') {
        p.camQuat = this.quatFromEuler(0, -Math.PI / 2, 0);
        p.orthoMode = true;
        p.planeMode = 'zy';
        p.title = 'SIDE 측면도 (Z-Y)';
      } else {
        p.camQuat = this.quatFromEuler(-0.46, -0.58, 0);
        p.orthoMode = false;
        p.planeMode = 'xz';
        p.zoom = 1.05;
        p.title = '3D ORBIT (자유궤도)';
      }
      this.render();
    }

    focusOnSelection() {
      const c = this.getSelectedWorldCenter();
      if (!c) {
        this.pivot = { x: 215, y: 35, z: 0 };
      } else {
        this.pivot = { x: c.x, y: c.y, z: c.z };
      }
      for (const k of Object.keys(this.panes)) {
        this.panes[k].panX = 0;
        this.panes[k].panY = 0;
      }
      this.render();
    }

    setGhostSpec(spec) {
      this.ghostSpec = spec;
      if (!spec) this.activeSnapGuides = [];
      this.canvas.classList.toggle('ghost-cursor', !!spec);
      this.render();
    }

    computePaneRects(totalW, totalH) {
      if (this.viewLayout === 'split2') {
        const leftW = Math.floor(totalW * 0.48);
        return [
          { ...this.panes.top, x: 0, y: 0, w: leftW, h: totalH },
          { ...this.panes.main, x: leftW, y: 0, w: totalW - leftW, h: totalH }
        ];
      }
      if (this.viewLayout === 'split3') {
        const leftW = Math.floor(totalW * 0.46);
        const topH = Math.floor(totalH * 0.52);
        return [
          { ...this.panes.top, x: 0, y: 0, w: leftW, h: topH },
          { ...this.panes.front, x: 0, y: topH, w: leftW, h: totalH - topH },
          { ...this.panes.main, x: leftW, y: 0, w: totalW - leftW, h: totalH }
        ];
      }
      return [{ ...this.panes.main, x: 0, y: 0, w: totalW, h: totalH }];
    }

    getPaneAt(mx, my) {
      for (const pr of this.paneRects) {
        if (mx >= pr.x && mx <= pr.x + pr.w && my >= pr.y && my <= pr.y + pr.h) {
          return pr;
        }
      }
      return this.paneRects[0] || null;
    }

    // ==================== Exact Forward & Inverse Projection ====================
    projectInPane(wx, wy, wz, pane, m) {
      const cx = wx - this.pivot.x;
      const cy = -(wy - this.pivot.y);
      const cz = wz - this.pivot.z;

      const x1 = m[0] * cx + m[1] * cy + m[2] * cz;
      const y1 = m[3] * cx + m[4] * cy + m[5] * cz;
      const z2 = m[6] * cx + m[7] * cy + m[8] * cz;

      const centerX = pane.x + pane.w * 0.5 + pane.panX;
      const centerY = pane.y + pane.h * 0.5 + pane.panY;

      if (pane.orthoMode) {
        const scale = 1.05 * pane.zoom;
        return {
          sx: centerX + x1 * scale,
          sy: centerY + y1 * scale,
          depth: z2 + 750,
          behind: false
        };
      }

      const fov = 760 * pane.zoom;
      const dist = 760 + z2;
      const safeDist = Math.max(40, dist);
      const scale = fov / safeDist;
      return {
        sx: centerX + x1 * scale,
        sy: centerY + y1 * scale,
        depth: dist,
        behind: dist < 45
      };
    }

    unprojectRay(mx, my, pane) {
      const m = this.quatToMat3(pane.camQuat);
      const px = mx - (pane.x + pane.w * 0.5 + pane.panX);
      const py = my - (pane.y + pane.h * 0.5 + pane.panY);

      if (pane.orthoMode) {
        const scale = 1.05 * pane.zoom;
        const x1 = px / scale;
        const y1 = py / scale;
        return {
          ox: this.pivot.x + m[0] * x1 + m[3] * y1,
          oy: this.pivot.y - (m[1] * x1 + m[4] * y1),
          oz: this.pivot.z + m[2] * x1 + m[5] * y1,
          dx: m[6],
          dy: -m[7],
          dz: m[8]
        };
      }

      const fov = 760 * pane.zoom;
      const rx = px / fov;
      const ry = py / fov;
      return {
        ox: this.pivot.x - 760 * m[6],
        oy: this.pivot.y + 760 * m[7],
        oz: this.pivot.z - 760 * m[8],
        dx: m[0] * rx + m[3] * ry + m[6],
        dy: -(m[1] * rx + m[4] * ry + m[7]),
        dz: m[2] * rx + m[5] * ry + m[8]
      };
    }

    rayIntersectPlane(mx, my, pane, planeMode, refPoint) {
      const ray = this.unprojectRay(mx, my, pane);
      if (planeMode === 'xy') {
        if (Math.abs(ray.dz) < 0.03) return null;
        const t = (refPoint.z - ray.oz) / ray.dz;
        return { x: ray.ox + ray.dx * t, y: ray.oy + ray.dy * t, z: refPoint.z };
      }
      if (planeMode === 'zy') {
        if (Math.abs(ray.dx) < 0.03) return null;
        const t = (refPoint.x - ray.ox) / ray.dx;
        return { x: refPoint.x, y: ray.oy + ray.dy * t, z: ray.oz + ray.dz * t };
      }
      // Default 'xz' horizontal plane at y = refPoint.y
      if (Math.abs(ray.dy) < 0.03) return null;
      const t = (refPoint.y - ray.oy) / ray.dy;
      return { x: ray.ox + ray.dx * t, y: refPoint.y, z: ray.oz + ray.dz * t };
    }

    // ==================== Magnetic Snap & Auto-Surface Stacking ====================
    computeMagneticSnapXZ(rawX, rawZ, bypassMagnetic, excludeIds = new Set()) {
      const guides = [];
      let sx = rawX;
      let sz = rawZ;
      const step = this.snapStepMm || 1;
      const thresholdMm = 6.0;

      if (this.showSnapGuides && !bypassMagnetic) {
        const xCands = [{ val: 0, label: 'X=0 원점', color: '#f87171' }];
        const zCands = [{ val: 0, label: 'Z=0 설비중심선', color: '#60a5fa' }];

        if (this.frame?.nodes) {
          for (const n of this.frame.nodes) {
            if (excludeIds.has(n.id)) continue;
            if (n.kind === 'Station' || n.kind === 'RotaryAxis' || n.kind === 'VisionCamera' || n.kind === 'Conveyor') {
              xCands.push({ val: n.worldCenterMm.x, label: `${n.name} 중심(X=${n.worldCenterMm.x.toFixed(0)})`, color: '#f472b6' });
              zCands.push({ val: n.worldCenterMm.z, label: `${n.name} 중심(Z=${n.worldCenterMm.z.toFixed(0)})`, color: '#f472b6' });
            }
          }
        }

        if (this.catalog?.axes?.length) {
          const axX = this.catalog.axes.find(a => a.id === 'Axis_X') || this.catalog.axes[0];
          const axY = this.catalog.axes.find(a => a.id === 'Axis_Y');
          for (const p of (axX?.positions || [])) {
            xCands.push({ val: p.target, label: `🎯${p.id}(X=${p.target})`, color: '#facc15' });
            const my = axY?.positions?.find(py => py.id === p.id);
            if (my) zCands.push({ val: my.target, label: `🎯${p.id}(Z=${my.target})`, color: '#facc15' });
          }
        }

        let bestDx = thresholdMm + 0.1, hitX = null;
        for (const c of xCands) {
          const d = Math.abs(rawX - c.val);
          if (d <= thresholdMm && d < bestDx) { bestDx = d; hitX = c; }
        }
        if (hitX) {
          sx = hitX.val;
          guides.push({ axis: 'x', value: hitX.val, label: hitX.label, color: hitX.color });
        } else {
          sx = Math.round(rawX / step) * step;
        }

        let bestDz = thresholdMm + 0.1, hitZ = null;
        for (const c of zCands) {
          const d = Math.abs(rawZ - c.val);
          if (d <= thresholdMm && d < bestDz) { bestDz = d; hitZ = c; }
        }
        if (hitZ) {
          sz = hitZ.val;
          guides.push({ axis: 'z', value: hitZ.val, label: hitZ.label, color: hitZ.color });
        } else {
          sz = Math.round(rawZ / step) * step;
        }
      } else {
        sx = Math.round(rawX / step) * step;
        sz = Math.round(rawZ / step) * step;
      }

      return { x: sx, z: sz, guides };
    }

    findSupportSurfaceAtXZ(wx, wz, ghostKind) {
      // Floor default Y = 0mm
      let topY = 0;
      let hostNode = null;

      if (this.frame?.nodes) {
        for (const n of this.frame.nodes) {
          if (n.kind === 'GantryFrame') continue;
          const canSupport =
            n.kind === 'Station' ||
            n.kind === 'RotaryAxis' ||
            n.kind === 'Conveyor' ||
            (ghostKind === 'VacuumTool' && (n.kind === 'LinearAxis' || n.kind === 'RotaryAxis' || n.kind === 'PneumaticCylinder'));
          if (!canSupport) continue;

          const hx = n.sizeMm.x * 0.5 + 2;
          const hz = n.sizeMm.z * 0.5 + 2;
          if (Math.abs(wx - n.worldCenterMm.x) <= hx && Math.abs(wz - n.worldCenterMm.z) <= hz) {
            const candidateTop = n.worldCenterMm.y + n.sizeMm.y * 0.5;
            if (candidateTop >= topY) {
              topY = candidateTop;
              hostNode = n;
            }
          }
        }
      }

      // Stations and Conveyors rest on floor unless placed onto a RotaryAxis turntable
      if ((ghostKind === 'Station' || ghostKind === 'Conveyor') && hostNode && hostNode.kind !== 'RotaryAxis') {
        return { surfaceY: 0, hostNode: null };
      }

      return { surfaceY: topY, hostNode };
    }

    // ==================== Event Handling ====================
    bindEvents() {
      this.canvas.addEventListener('contextmenu', e => e.preventDefault());

      this.canvas.addEventListener('mousedown', e => {
        const rect = this.canvas.getBoundingClientRect();
        const mx = e.clientX - rect.left;
        const my = e.clientY - rect.top;
        this.lastX = e.clientX;
        this.lastY = e.clientY;
        this.pointerMoved = false;
        this.dragDidMutate = false;

        const pane = this.getPaneAt(mx, my);
        if (!pane) return;
        this.activePaneId = pane.id;

        // Right-click cancels Ghost Placement Mode
        if (this.ghostSpec && e.button === 2) {
          if (this.callbacks.onGhostCancel) this.callbacks.onGhostCancel();
          return;
        }

        // Left-click in Ghost Placement Mode places the component/macro!
        if (this.ghostSpec && e.button === 0) {
          this.updateGhostPositionFromMouse(mx, my, pane, e.ctrlKey);
          if (this.ghostSpec.worldPos && this.callbacks.onGhostPlace) {
            this.callbacks.onGhostPlace({
              worldPos: { ...this.ghostSpec.worldPos },
              surfaceY: this.ghostSpec.surfaceY ?? 0,
              hostNodeId: this.ghostSpec.hostNodeId || null,
              keepArmed: e.shiftKey
            });
          }
          return;
        }

        // 1. Check Gizmo Axis / Scale Grip / Center Planar Handle first
        if (e.button === 0 && !e.shiftKey) {
          const hitGizmo = this.pickGizmoHandle(mx, my, pane.id);
          if (hitGizmo) {
            this.gizmoAccumMm = 0;
            this.activeGizmoAxis = hitGizmo.axis;
            if (hitGizmo.kind === 'scale') {
              this.dragMode = 'scaleGrip';
              return;
            }
            if (hitGizmo.kind === 'planar') {
              this.beginPlanarBodyDrag(mx, my, pane);
              return;
            }
            this.dragMode = 'gizmoAxis';
            return;
          }
        }

        // 2. Check if clicking directly on a scene object
        if (e.button === 0) {
          const hitRef = this.findHitObject(mx, my, pane.id);
          if (hitRef) {
            if (e.shiftKey) {
              // Toggle multi-selection
              if (this.callbacks.onSelect) this.callbacks.onSelect(hitRef, true);
              this.render();
              return;
            }

            const alreadySelected =
              (this.selected && this.selected.type === hitRef.type && this.selected.id === hitRef.id) ||
              (hitRef.type === 'node' && this.multiSelectedNodeIds.has(hitRef.id));

            if (!alreadySelected) {
              this.selected = hitRef;
              if (this.callbacks.onSelect) this.callbacks.onSelect(hitRef, false);
              this.render();
            }

            // Allow immediate direct planar drag on any non-BaseFrame object!
            const nodeObj = hitRef.type === 'node' ? this.layout?.nodes?.find(n => n.id === hitRef.id) : null;
            if (!nodeObj || (nodeObj.kind !== 'BaseFrame' && nodeObj.kind !== 'GantryFrame')) {
              this.beginPlanarBodyDrag(mx, my, pane);
              return;
            }
          }
        }

        // 3. Otherwise Pan (right/middle/Shift+drag or ortho Top/Front pane) or 3D Orbit
        if (e.button === 2 || e.button === 1 || e.shiftKey || pane.orthoMode) {
          this.dragMode = 'pan';
        } else {
          this.dragMode = 'orbit';
        }
      });

      window.addEventListener('mousemove', e => {
        const rect = this.canvas.getBoundingClientRect();
        const mx = e.clientX - rect.left;
        const my = e.clientY - rect.top;

        // Live Ghost Cursor tracking even when mouse button is up
        if (this.ghostSpec && !this.dragMode) {
          if (mx >= 0 && my >= 0 && mx <= rect.width && my <= rect.height) {
            const pane = this.getPaneAt(mx, my);
            if (pane) {
              this.updateGhostPositionFromMouse(mx, my, pane, e.ctrlKey);
              this.render();
            }
          }
          return;
        }

        // Hover cursor hint when not dragging
        if (!this.dragMode) {
          if (mx >= 0 && my >= 0 && mx <= rect.width && my <= rect.height) {
            const pane = this.getPaneAt(mx, my);
            const g = pane ? this.pickGizmoHandle(mx, my, pane.id) : null;
            this.canvas.classList.toggle('scale-cursor', g?.kind === 'scale');
            this.canvas.classList.toggle('move-cursor', g?.kind === 'planar' || g?.kind === 'axis');
          }
          return;
        }

        const dx = e.clientX - this.lastX;
        const dy = e.clientY - this.lastY;
        if (Math.abs(dx) + Math.abs(dy) > 2) this.pointerMoved = true;
        this.lastX = e.clientX;
        this.lastY = e.clientY;

        const paneState = this.panes[this.activePaneId] || this.panes.main;
        const activePaneRect = this.paneRects.find(p => p.id === this.activePaneId) || this.paneRects[0];

        if ((this.dragMode === 'gizmoAxis' || this.dragMode === 'scaleGrip') && this.activeGizmoAxis && this.selected) {
          this.handleLinearHandleDrag(dx, dy, this.dragMode === 'scaleGrip');
          return;
        }

        if (this.dragMode === 'planarBody' && this.selected && activePaneRect) {
          this.handlePlanarBodyDrag(mx, my, dy, activePaneRect, e.altKey, e.ctrlKey);
          return;
        }

        if (this.dragMode === 'pan') {
          paneState.panX += dx;
          paneState.panY += dy;
        } else if (this.dragMode === 'orbit') {
          const speed = 0.0075;
          const qYaw = this.quatFromAxisAngle(0, 1, 0, dx * speed);
          const qPitch = this.quatFromAxisAngle(1, 0, 0, dy * speed);
          paneState.camQuat = this.quatNormalize(this.quatMultiply(qPitch, this.quatMultiply(qYaw, paneState.camQuat)));
        }
        this.render();
      });

      window.addEventListener('mouseup', () => {
        if (this.dragDidMutate && this.callbacks.onDragEnd) {
          this.callbacks.onDragEnd();
        }
        this.dragMode = null;
        this.activeGizmoAxis = null;
        this.planarStartHit = null;
        this.planarLastSnapped = null;
        this.dragDidMutate = false;
        this.activeSnapGuides = [];
        this.render();
      });

      this.canvas.addEventListener('wheel', e => {
        e.preventDefault();
        const rect = this.canvas.getBoundingClientRect();
        const pane = this.getPaneAt(e.clientX - rect.left, e.clientY - rect.top);
        const pState = pane ? this.panes[pane.id] : this.panes.main;
        const factor = e.deltaY < 0 ? 1.11 : 0.9;
        pState.zoom = Math.max(0.32, Math.min(4.2, pState.zoom * factor));
        this.render();
      }, { passive: false });

      if (typeof ResizeObserver !== 'undefined') {
        this._ro = new ResizeObserver(() => this.render());
        if (this.canvas.parentElement) this._ro.observe(this.canvas.parentElement);
      }
    }

    updateGhostPositionFromMouse(mx, my, pane, ctrlBypassSnap) {
      if (!this.ghostSpec) return;
      const planeMode = pane.planeMode === 'xy' ? 'xy' : 'xz';
      const hit = this.rayIntersectPlane(mx, my, pane, planeMode, { x: 215, y: 0, z: 0 });
      if (!hit) return;

      const snapRes = this.computeMagneticSnapXZ(hit.x, planeMode === 'xy' ? 0 : hit.z, ctrlBypassSnap);
      this.activeSnapGuides = snapRes.guides;

      const sup = this.findSupportSurfaceAtXZ(snapRes.x, snapRes.z, this.ghostSpec.kind);
      const halfH = (this.ghostSpec.sizeMm?.y || 20) * 0.5;
      const wy = planeMode === 'xy'
        ? Math.max(halfH, Math.round(hit.y / (this.snapStepMm || 1)) * (this.snapStepMm || 1))
        : sup.surfaceY + halfH;

      this.ghostSpec.worldPos = { x: snapRes.x, y: wy, z: snapRes.z };
      this.ghostSpec.surfaceY = sup.surfaceY;
      this.ghostSpec.hostNodeId = sup.hostNode?.id || null;
      this.ghostSpec.hostNodeName = sup.hostNode?.name || null;
    }

    beginPlanarBodyDrag(mx, my, pane) {
      const center = this.getSelectedWorldCenter();
      if (!center) return;
      const hit = this.rayIntersectPlane(mx, my, pane, pane.planeMode || 'xz', center);
      if (!hit) return;
      this.dragMode = 'planarBody';
      this.planarStartHit = {
        offsetX: center.x - hit.x,
        offsetY: center.y - hit.y,
        offsetZ: center.z - hit.z,
        planeRef: { ...center },
        planeMode: pane.planeMode || 'xz'
      };
      this.planarLastSnapped = { ...center };
      this.gizmoAccumMm = 0;
    }

    handlePlanarBodyDrag(mx, my, dyPx, pane, altVertical, ctrlBypassSnap) {
      const step = this.snapStepMm || 1;

      // Alt + Drag adjusts Y height smoothly from any view!
      if (altVertical) {
        const mmPerPx = 1.0 / (1.05 * (pane.zoom || 1));
        this.gizmoAccumMm += (-dyPx) * mmPerPx;
        if (Math.abs(this.gizmoAccumMm) >= step) {
          const snappedDelta = Math.trunc(this.gizmoAccumMm / step) * step;
          this.gizmoAccumMm -= snappedDelta;
          this.ensureDragUndoStarted();
          if (this.callbacks.onPlanarTranslate) {
            this.callbacks.onPlanarTranslate({ dx: 0, dy: snappedDelta, dz: 0 });
          }
        }
        return;
      }

      if (!this.planarStartHit) return;
      const hit = this.rayIntersectPlane(mx, my, pane, this.planarStartHit.planeMode, this.planarStartHit.planeRef);
      if (!hit) return;

      const exclude = new Set(this.multiSelectedNodeIds);
      if (this.selected?.type === 'node') exclude.add(this.selected.id);

      let targetX = this.planarLastSnapped.x;
      let targetY = this.planarLastSnapped.y;
      let targetZ = this.planarLastSnapped.z;

      if (this.planarStartHit.planeMode === 'xy') {
        const rawX = hit.x + this.planarStartHit.offsetX;
        const rawY = hit.y + this.planarStartHit.offsetY;
        const snap = this.computeMagneticSnapXZ(rawX, targetZ, ctrlBypassSnap, exclude);
        this.activeSnapGuides = snap.guides.filter(g => g.axis === 'x');
        targetX = snap.x;
        targetY = Math.round(rawY / step) * step;
      } else if (this.planarStartHit.planeMode === 'zy') {
        const rawZ = hit.z + this.planarStartHit.offsetZ;
        const rawY = hit.y + this.planarStartHit.offsetY;
        const snap = this.computeMagneticSnapXZ(targetX, rawZ, ctrlBypassSnap, exclude);
        this.activeSnapGuides = snap.guides.filter(g => g.axis === 'z');
        targetZ = snap.z;
        targetY = Math.round(rawY / step) * step;
      } else {
        const rawX = hit.x + this.planarStartHit.offsetX;
        const rawZ = hit.z + this.planarStartHit.offsetZ;
        const snap = this.computeMagneticSnapXZ(rawX, rawZ, ctrlBypassSnap, exclude);
        this.activeSnapGuides = snap.guides;
        targetX = snap.x;
        targetZ = snap.z;
      }

      const dX = Math.round((targetX - this.planarLastSnapped.x) * 10) / 10;
      const dY = Math.round((targetY - this.planarLastSnapped.y) * 10) / 10;
      const dZ = Math.round((targetZ - this.planarLastSnapped.z) * 10) / 10;

      if (Math.abs(dX) >= 0.5 || Math.abs(dY) >= 0.5 || Math.abs(dZ) >= 0.5) {
        this.planarLastSnapped = { x: targetX, y: targetY, z: targetZ };
        this.ensureDragUndoStarted();
        if (this.callbacks.onPlanarTranslate) {
          this.callbacks.onPlanarTranslate({ dx: dX, dy: dY, dz: dZ });
        }
      } else {
        this.render();
      }
    }

    ensureDragUndoStarted() {
      if (!this.dragDidMutate) {
        this.dragDidMutate = true;
        if (this.callbacks.onDragStart) this.callbacks.onDragStart();
      }
    }

    handleLinearHandleDrag(dx, dy, isScale) {
      const h = this.gizmoHandles.find(
        g => g.paneId === this.activePaneId &&
             g.kind === (isScale ? 'scale' : 'axis') &&
             g.axis === this.activeGizmoAxis
      );
      if (!h) return;
      const vx = h.x2 - h.x1;
      const vy = h.y2 - h.y1;
      const lenSq = vx * vx + vy * vy;
      if (lenSq < 12) return;

      const projRatio = (dx * vx + dy * vy) / lenSq;
      const deltaMmRaw = projRatio * (h.refLengthMm || 45.0);
      this.gizmoAccumMm = (this.gizmoAccumMm || 0) + deltaMmRaw;

      const step = this.snapStepMm || 1;
      if (Math.abs(this.gizmoAccumMm) >= step) {
        const snapped = Math.trunc(this.gizmoAccumMm / step) * step;
        this.gizmoAccumMm -= snapped;
        this.ensureDragUndoStarted();
        if (isScale) {
          if (this.callbacks.onScaleDimension) {
            this.callbacks.onScaleDimension(this.selected.type, this.selected.id, this.activeGizmoAxis, snapped);
          }
        } else if (this.callbacks.onGizmoTranslate) {
          this.callbacks.onGizmoTranslate(this.selected.type, this.selected.id, this.activeGizmoAxis, snapped);
        }
      }
    }

    pickGizmoHandle(mx, my, paneId) {
      // Check scale & planar grips first (point proximity), then axis lines
      for (const g of this.gizmoHandles) {
        if (g.paneId !== paneId) continue;
        if (g.kind === 'planar' || g.kind === 'scale') {
          if (Math.hypot(mx - g.x2, my - g.y2) <= 9) return g;
        }
      }
      for (const g of this.gizmoHandles) {
        if (g.paneId !== paneId || g.kind !== 'axis') continue;
        const dist = this.distPointToSegment(mx, my, g.x1, g.y1, g.x2, g.y2);
        if (dist <= 9) return g;
      }
      return null;
    }

    findHitObject(mx, my, paneId) {
      for (let i = this.hitPolys.length - 1; i >= 0; i--) {
        const hp = this.hitPolys[i];
        if (hp.paneId !== paneId || !hp.pickRef) continue;
        if (this.pointInPoly(mx, my, hp.pts)) {
          return hp.pickRef;
        }
      }
      return null;
    }

    pointInPoly(px, py, pts) {
      let inside = false;
      for (let i = 0, j = pts.length - 1; i < pts.length; j = i++) {
        const xi = pts[i].sx, yi = pts[i].sy;
        const xj = pts[j].sx, yj = pts[j].sy;
        const intersect = ((yi > py) !== (yj > py)) &&
          (px < ((xj - xi) * (py - yi)) / ((yj - yi) || 1e-6) + xi);
        if (intersect) inside = !inside;
      }
      return inside;
    }

    distPointToSegment(px, py, x1, y1, x2, y2) {
      const l2 = (x2 - x1) ** 2 + (y2 - y1) ** 2;
      if (l2 === 0) return Math.hypot(px - x1, py - y1);
      let t = ((px - x1) * (x2 - x1) + (py - y1) * (y2 - y1)) / l2;
      t = Math.max(0, Math.min(1, t));
      return Math.hypot(px - (x1 + t * (x2 - x1)), py - (y1 + t * (y2 - y1)));
    }

    getSelectedWorldCenter() {
      if (!this.selected) return null;
      if (this.selected.type === 'node' && this.frame?.nodes) {
        const n = this.frame.nodes.find(x => x.id === this.selected.id);
        return n ? { ...n.worldCenterMm, sizeMm: n.sizeMm, yawDeg: n.yawDeg || 0 } : null;
      }
      if (this.selected.type === 'sensor') {
        const liveS = this.frame?.sensors?.find(x => x.sensorId === this.selected.id);
        if (liveS?.worldCenterMm) {
          return { ...liveS.worldCenterMm, sizeMm: liveS.sizeMm, yawDeg: liveS.yawDeg || 0 };
        }
        const s = this.layout?.sensors?.find(x => x.id === this.selected.id);
        return s ? { ...s.centerMm, sizeMm: s.sizeMm, yawDeg: 0 } : null;
      }
      return null;
    }

    // ==================== 3D Geometry & Rendering ====================
    pushBox(polys, cx, cy, cz, sx, sy, sz, baseHex, yawDeg = 0, opts = {}) {
      const hx = sx * 0.5, hy = sy * 0.5, hz = sz * 0.5;
      const rad = (yawDeg * Math.PI) / 180.0;
      const cosT = Math.cos(rad), sinT = Math.sin(rad);

      const corners = [
        [-hx, -hy, -hz], [hx, -hy, -hz], [hx, hy, -hz], [-hx, hy, -hz],
        [-hx, -hy,  hz], [hx, -hy,  hz], [hx, hy,  hz], [-hx, hy,  hz]
      ].map(([lx, ly, lz]) => {
        const rx = lx * cosT - lz * sinT;
        const rz = lx * sinT + lz * cosT;
        return [cx + rx, cy + ly, cz + rz];
      });

      const faces = [
        { idx: [3, 2, 6, 7], shade: 1.18 }, // Top (+Y)
        { idx: [0, 1, 5, 4], shade: 0.65 }, // Bottom (-Y)
        { idx: [4, 5, 6, 7], shade: 0.98 }, // Front (+Z)
        { idx: [1, 0, 3, 2], shade: 0.82 }, // Back (-Z)
        { idx: [5, 1, 2, 6], shade: 0.88 }, // Right (+X)
        { idx: [0, 4, 7, 3], shade: 0.78 }  // Left (-X)
      ];

      for (const f of faces) {
        polys.push({
          verts: f.idx.map(i => corners[i]),
          fill: opts.translucentFill || this.shadeHex(baseHex, f.shade, opts.alpha ?? 1.0),
          stroke: opts.stroke || '#94a3b8',
          lineWidth: opts.lineWidth || 1.0,
          dashed: !!opts.dashed,
          cullBackface: !opts.noCull,
          pickRef: opts.pickRef || null
        });
      }
    }

    shadeHex(hex, factor, alpha = 1.0) {
      const clean = (hex || '#334155').replace('#', '');
      const num = parseInt(clean.length === 6 ? clean : '334155', 16);
      const r = Math.min(255, Math.round(((num >> 16) & 255) * factor));
      const g = Math.min(255, Math.round(((num >> 8) & 255) * factor));
      const b = Math.min(255, Math.round((num & 255) * factor));
      return alpha < 0.999 ? `rgba(${r},${g},${b},${alpha})` : `rgb(${r},${g},${b})`;
    }

    updateScene(layout, frame, catalog, telemetry) {
      this.layout = layout;
      this.frame = frame;
      this.catalog = catalog;
      this.telemetry = telemetry;
      this.render();
    }

    buildScenePolygons() {
      const polys = [];
      const layout = this.layout;
      const frame = this.frame;

      if (frame?.nodes) {
        for (const n of frame.nodes) {
          const isPrimarySel = this.selected?.type === 'node' && this.selected?.id === n.id;
          const isMultiSel = this.multiSelectedNodeIds.has(n.id);
          const isGhostHost = this.ghostSpec?.hostNodeId === n.id;

          let color = n.colorHex || '#334155';
          if (n.isColliding) color = '#dc2626';
          else if (n.kind === 'VacuumTool' && n.isActiveSignal) color = '#16a34a';
          else if (n.kind === 'VisionCamera' && n.isActiveSignal) color = '#a855f7';

          const stroke = n.isColliding
            ? '#fef08a'
            : isGhostHost
              ? '#4ade80'
              : isPrimarySel
                ? '#38bdf8'
                : isMultiSel
                  ? '#c084fc'
                  : 'rgba(148,163,184,0.62)';
          const lw = (isPrimarySel || isMultiSel || isGhostHost || n.isColliding) ? 1.9 : 0.9;

          if (n.collisionRole === 'ClampJaw' && n.symmetricJawCurrentSpanMm > 0.01) {
            const rad = ((n.yawDeg || 0) * Math.PI) / 180.0;
            const ox = Math.cos(rad) * n.symmetricJawCurrentSpanMm;
            const oz = Math.sin(rad) * n.symmetricJawCurrentSpanMm;
            this.pushBox(
              polys,
              n.worldCenterMm.x - ox, n.worldCenterMm.y, n.worldCenterMm.z - oz,
              n.sizeMm.x, n.sizeMm.y, n.sizeMm.z,
              color, n.yawDeg,
              { stroke, lineWidth: lw, pickRef: { type: 'node', id: n.id } }
            );
            this.pushBox(
              polys,
              n.worldCenterMm.x + ox, n.worldCenterMm.y, n.worldCenterMm.z + oz,
              n.sizeMm.x, n.sizeMm.y, n.sizeMm.z,
              color, n.yawDeg,
              { stroke, lineWidth: lw, pickRef: { type: 'node', id: n.id } }
            );
          } else {
            this.pushBox(
              polys,
              n.worldCenterMm.x, n.worldCenterMm.y, n.worldCenterMm.z,
              n.sizeMm.x, n.sizeMm.y, n.sizeMm.z,
              color, n.yawDeg,
              { stroke, lineWidth: lw, pickRef: { type: 'node', id: n.id } }
            );
          }
        }
      }

      // Physical 3D Workpiece
      if (frame?.workpiece) {
        const wp = frame.workpiece;
        const wpColor = wp.state === 'DroppedFault' ? '#ef4444'
          : wp.state === 'PickedByTool' ? '#0ea5e9'
          : wp.state === 'PlacedAtTarget' ? '#22c55e'
          : '#38bdf8';
        this.pushBox(
          polys,
          wp.worldCenterMm.x, wp.worldCenterMm.y, wp.worldCenterMm.z,
          wp.sizeMm.x, wp.sizeMm.y, wp.sizeMm.z,
          wpColor, wp.yawDeg,
          { stroke: '#ffffff', lineWidth: 1.3 }
        );
      }

      // Translucent Virtual Sensor Volumes (using resolved WorldCenterMm & YawDeg!)
      if (this.showSensors && layout?.sensors) {
        for (const s of layout.sensors) {
          if (!s.enabled) continue;
          const liveS = frame?.sensors?.find(x => x.sensorId === s.id);
          const wc = liveS?.worldCenterMm || s.centerMm;
          const syaw = liveS?.yawDeg || 0;
          const trig = liveS?.triggered;
          const isSel = this.selected?.type === 'sensor' && this.selected?.id === s.id;
          this.pushBox(
            polys,
            wc.x, wc.y, wc.z,
            s.sizeMm.x, s.sizeMm.y, s.sizeMm.z,
            trig ? '#22c55e' : '#06b6d4',
            syaw,
            {
              translucentFill: trig ? 'rgba(34,197,94,0.2)' : 'rgba(6,182,212,0.1)',
              stroke: isSel ? '#fde047' : (trig ? '#4ade80' : 'rgba(34,211,238,0.68)'),
              lineWidth: isSel ? 1.9 : 1.1,
              dashed: true,
              noCull: true,
              pickRef: { type: 'sensor', id: s.id }
            }
          );
        }
      }

      // Cursor Ghost Preview Box
      if (this.ghostSpec?.worldPos) {
        const gp = this.ghostSpec.worldPos;
        const gs = this.ghostSpec.sizeMm || { x: 60, y: 20, z: 60 };
        this.pushBox(
          polys,
          gp.x, gp.y, gp.z,
          gs.x, gs.y, gs.z,
          this.ghostSpec.colorHex || '#22d3ee',
          this.ghostSpec.yawDeg || 0,
          {
            translucentFill: 'rgba(34, 211, 238, 0.28)',
            stroke: '#67e8f9',
            lineWidth: 1.8,
            dashed: true,
            noCull: true
          }
        );
      }

      return polys;
    }

    render() {
      const parent = this.canvas.parentElement;
      if (!parent) return;
      const dpr = window.devicePixelRatio || 1;
      const totalW = Math.max(320, parent.clientWidth);
      const totalH = Math.max(220, parent.clientHeight);
      if (this.canvas.width !== Math.floor(totalW * dpr) || this.canvas.height !== Math.floor(totalH * dpr)) {
        this.canvas.width = Math.floor(totalW * dpr);
        this.canvas.height = Math.floor(totalH * dpr);
      }

      const ctx = this.ctx;
      ctx.save();
      ctx.scale(dpr, dpr);

      ctx.fillStyle = '#060a13';
      ctx.fillRect(0, 0, totalW, totalH);

      this.paneRects = this.computePaneRects(totalW, totalH);
      this.hitPolys = [];
      this.gizmoHandles = [];

      const basePolys = this.buildScenePolygons();

      for (const pane of this.paneRects) {
        this.renderSinglePane(ctx, pane, basePolys);
      }

      // Draw split dividers if in multi-viewport mode
      if (this.paneRects.length > 1) {
        ctx.strokeStyle = '#334155';
        ctx.lineWidth = 1.5;
        for (const p of this.paneRects) {
          ctx.strokeRect(p.x + 0.5, p.y + 0.5, p.w - 1, p.h - 1);
        }
      }

      ctx.restore();
    }

    renderSinglePane(ctx, pane, basePolys) {
      ctx.save();
      ctx.beginPath();
      ctx.rect(pane.x, pane.y, pane.w, pane.h);
      ctx.clip();

      const m = this.quatToMat3(pane.camQuat);

      // 1. Millimeter Floor Grid (Y = 0mm)
      this.drawMillimeterGrid(ctx, pane, m);

      // 2. Active Magnetic Smart Snap Guides
      if (this.activeSnapGuides.length > 0) {
        this.drawMagneticGuides(ctx, pane, m);
      }

      // 3. Depth-sort & draw 3D polygons
      const projected = [];
      for (const p of basePolys) {
        const pts = p.verts.map(v => this.projectInPane(v[0], v[1], v[2], pane, m));
        if (pts.every(pt => pt.behind)) continue;
        if (p.cullBackface) {
          const cross =
            (pts[1].sx - pts[0].sx) * (pts[2].sy - pts[0].sy) -
            (pts[1].sy - pts[0].sy) * (pts[2].sx - pts[0].sx);
          if (cross >= 0) continue;
        }
        const avgDepth = pts.reduce((a, q) => a + q.depth, 0) / pts.length;
        projected.push({ ...p, paneId: pane.id, pts, avgDepth });
      }
      projected.sort((a, b) => b.avgDepth - a.avgDepth);
      for (const poly of projected) this.hitPolys.push(poly);

      for (const poly of projected) {
        ctx.beginPath();
        ctx.moveTo(poly.pts[0].sx, poly.pts[0].sy);
        for (let i = 1; i < poly.pts.length; i++) ctx.lineTo(poly.pts[i].sx, poly.pts[i].sy);
        ctx.closePath();
        ctx.fillStyle = poly.fill;
        ctx.fill();
        if (poly.dashed) ctx.setLineDash([4, 3]);
        ctx.strokeStyle = poly.stroke;
        ctx.lineWidth = poly.lineWidth;
        ctx.stroke();
        if (poly.dashed) ctx.setLineDash([]);
      }

      // 4. Safe-Z Reference Plane
      if (this.showSafety && this.layout?.safetyZones) {
        for (const sz of this.layout.safetyZones) {
          if (!sz.enabled) continue;
          const hx = sz.sizeMm.x * 0.5, hz = sz.sizeMm.z * 0.5;
          const py = sz.safeClearanceYmm || sz.centerMm.y;
          const corners = [
            this.projectInPane(sz.centerMm.x - hx, py, sz.centerMm.z - hz, pane, m),
            this.projectInPane(sz.centerMm.x + hx, py, sz.centerMm.z - hz, pane, m),
            this.projectInPane(sz.centerMm.x + hx, py, sz.centerMm.z + hz, pane, m),
            this.projectInPane(sz.centerMm.x - hx, py, sz.centerMm.z + hz, pane, m)
          ];
          if (!corners.every(c => c.behind)) {
            ctx.beginPath();
            ctx.moveTo(corners[0].sx, corners[0].sy);
            corners.slice(1).forEach(c => ctx.lineTo(c.sx, c.sy));
            ctx.closePath();
            ctx.fillStyle = 'rgba(245, 158, 11, 0.055)';
            ctx.fill();
            ctx.setLineDash([6, 4]);
            ctx.strokeStyle = 'rgba(251, 191, 36, 0.72)';
            ctx.lineWidth = 1.15;
            ctx.stroke();
            ctx.setLineDash([]);
          }
        }
      }

      // 5. Kinematic Parent -> Child Bone Vectors (including parented sensors!)
      if (this.showBones && this.frame?.nodes) {
        const map = new Map(this.frame.nodes.map(n => [n.id, n]));
        ctx.setLineDash([3, 3]);
        ctx.strokeStyle = 'rgba(56, 189, 248, 0.65)';
        ctx.lineWidth = 1.2;
        for (const n of this.frame.nodes) {
          if (!n.parentId || !map.has(n.parentId)) continue;
          const p = map.get(n.parentId);
          const a = this.projectInPane(p.worldCenterMm.x, p.worldCenterMm.y, p.worldCenterMm.z, pane, m);
          const b = this.projectInPane(n.worldCenterMm.x, n.worldCenterMm.y, n.worldCenterMm.z, pane, m);
          if (!a.behind && !b.behind) {
            ctx.beginPath(); ctx.moveTo(a.sx, a.sy); ctx.lineTo(b.sx, b.sy); ctx.stroke();
          }
        }
        if (this.frame.sensors) {
          ctx.strokeStyle = 'rgba(34, 211, 238, 0.55)';
          for (const s of this.frame.sensors) {
            if (!s.parentId || !map.has(s.parentId)) continue;
            const p = map.get(s.parentId);
            const a = this.projectInPane(p.worldCenterMm.x, p.worldCenterMm.y, p.worldCenterMm.z, pane, m);
            const b = this.projectInPane(s.worldCenterMm.x, s.worldCenterMm.y, s.worldCenterMm.z, pane, m);
            if (!a.behind && !b.behind) {
              ctx.beginPath(); ctx.moveTo(a.sx, a.sy); ctx.lineTo(b.sx, b.sy); ctx.stroke();
            }
          }
        }
        ctx.setLineDash([]);
      }

      // 6. Station Labels & FactoryBuilder Teaching Crosshairs
      this.drawStationAndTeachingMarkers(ctx, pane, m);

      // 7. Live CAD Pitch / Gap / Vertical Clearance Dimension Callouts
      if (this.showDims && this.selected) {
        this.drawLiveCadDimensions(ctx, pane, m);
      }

      // 8. Ghost Cursor Coordinate & Auto-Parent Callout
      if (this.ghostSpec?.worldPos) {
        const gp = this.ghostSpec.worldPos;
        const pt = this.projectInPane(gp.x, gp.y + (this.ghostSpec.sizeMm?.y || 20) * 0.5 + 12, gp.z, pane, m);
        if (!pt.behind) {
          const hostTxt = this.ghostSpec.hostNodeName ? ` 🔗부모:${this.ghostSpec.hostNodeName}` : ' (바닥 Y=0 밀착)';
          this.drawLabelPill(ctx, pt.sx, pt.sy, `${this.ghostSpec.label} [${gp.x.toFixed(0)}, ${gp.y.toFixed(0)}, ${gp.z.toFixed(0)}mm]${hostTxt}`, '#0e7490', '#ecfeff');
        }
      }

      // 9. Interactive XYZ Gizmo + Center Planar Handle + Amber Scale Grips
      this.drawSelectedGizmoAndScaleGrips(ctx, pane, m);

      // 10. Pane Header Badge & Orientation Triad
      this.drawCornerTriad(ctx, pane, m);
      this.drawPaneHud(ctx, pane);

      ctx.restore();
    }

    drawLabelPill(ctx, sx, sy, text, bg, fg) {
      ctx.font = 'bold 10.5px Consolas, "Segoe UI", monospace';
      const tw = ctx.measureText(text).width + 10;
      ctx.fillStyle = bg;
      ctx.fillRect(sx - tw * 0.5, sy - 12, tw, 17);
      ctx.strokeStyle = 'rgba(255,255,255,0.35)';
      ctx.lineWidth = 1;
      ctx.strokeRect(sx - tw * 0.5, sy - 12, tw, 17);
      ctx.fillStyle = fg;
      ctx.textAlign = 'center';
      ctx.fillText(text, sx, sy);
    }

    drawMillimeterGrid(ctx, pane, m) {
      const step = this.layout?.gridStepMm || 50;
      const minX = -80, maxX = (this.layout?.gridExtentXMm || 560) - 60;
      const halfZ = (this.layout?.gridExtentZMm || 340) * 0.5;

      ctx.lineWidth = 1;
      for (let x = minX; x <= maxX; x += step) {
        const p1 = this.projectInPane(x, 0, -halfZ, pane, m);
        const p2 = this.projectInPane(x, 0, halfZ, pane, m);
        if (!p1.behind && !p2.behind) {
          ctx.strokeStyle = x === 0 ? 'rgba(248, 113, 113, 0.45)' : 'rgba(56, 189, 248, 0.11)';
          ctx.beginPath(); ctx.moveTo(p1.sx, p1.sy); ctx.lineTo(p2.sx, p2.sy); ctx.stroke();
          if (x % 100 === 0) {
            ctx.fillStyle = '#64748b';
            ctx.font = '10px Consolas, monospace';
            ctx.textAlign = 'left';
            ctx.fillText(`${x}`, p2.sx - 8, p2.sy + 11);
          }
        }
      }
      for (let z = -halfZ; z <= halfZ; z += step) {
        const p1 = this.projectInPane(minX, 0, z, pane, m);
        const p2 = this.projectInPane(maxX, 0, z, pane, m);
        if (!p1.behind && !p2.behind) {
          ctx.strokeStyle = z === 0 ? 'rgba(96, 165, 250, 0.38)' : 'rgba(56, 189, 248, 0.11)';
          ctx.beginPath(); ctx.moveTo(p1.sx, p1.sy); ctx.lineTo(p2.sx, p2.sy); ctx.stroke();
        }
      }
    }

    drawMagneticGuides(ctx, pane, m) {
      const minX = -100, maxX = 560, halfZ = 220;
      for (const g of this.activeSnapGuides) {
        const p1 = g.axis === 'x'
          ? this.projectInPane(g.value, 1, -halfZ, pane, m)
          : this.projectInPane(minX, 1, g.value, pane, m);
        const p2 = g.axis === 'x'
          ? this.projectInPane(g.value, 1, halfZ, pane, m)
          : this.projectInPane(maxX, 1, g.value, pane, m);
        if (p1.behind || p2.behind) continue;

        ctx.save();
        ctx.setLineDash([6, 4]);
        ctx.strokeStyle = g.color || '#f472b6';
        ctx.lineWidth = 2.0;
        ctx.beginPath();
        ctx.moveTo(p1.sx, p1.sy);
        ctx.lineTo(p2.sx, p2.sy);
        ctx.stroke();
        ctx.restore();

        const midX = (p1.sx + p2.sx) * 0.5;
        const midY = (p1.sy + p2.sy) * 0.5;
        this.drawLabelPill(ctx, midX, midY - 6, `🧲 ${g.label}`, 'rgba(131, 24, 67, 0.9)', '#fce7f3');
      }
    }

    drawLiveCadDimensions(ctx, pane, m) {
      if (!this.frame?.nodes) return;
      const selInfo = this.getSelectedWorldCenter();
      if (!selInfo) return;

      // 1. Pitch & Edge Gap to nearest neighbor stations along X
      const stations = this.frame.nodes.filter(
        n => (n.kind === 'Station' || n.kind === 'RotaryAxis' || n.kind === 'VisionCamera') &&
             !(this.selected?.type === 'node' && n.id === this.selected.id)
      );

      let leftNeighbor = null, rightNeighbor = null;
      for (const st of stations) {
        const dx = st.worldCenterMm.x - selInfo.x;
        if (dx < -4 && (!leftNeighbor || dx > (leftNeighbor.worldCenterMm.x - selInfo.x))) {
          leftNeighbor = st;
        }
        if (dx > 4 && (!rightNeighbor || dx < (rightNeighbor.worldCenterMm.x - selInfo.x))) {
          rightNeighbor = st;
        }
      }

      const drawDimLine = (ax, ay, az, bx, by, bz, text, color) => {
        const p1 = this.projectInPane(ax, ay, az, pane, m);
        const p2 = this.projectInPane(bx, by, bz, pane, m);
        if (p1.behind || p2.behind) return;
        ctx.save();
        ctx.strokeStyle = color;
        ctx.lineWidth = 1.4;
        ctx.beginPath();
        ctx.moveTo(p1.sx, p1.sy);
        ctx.lineTo(p2.sx, p2.sy);
        ctx.stroke();

        // End ticks
        const ang = Math.atan2(p2.sy - p1.sy, p2.sx - p1.sx) + Math.PI * 0.5;
        const tx = Math.cos(ang) * 5, ty = Math.sin(ang) * 5;
        ctx.beginPath();
        ctx.moveTo(p1.sx - tx, p1.sy - ty); ctx.lineTo(p1.sx + tx, p1.sy + ty);
        ctx.moveTo(p2.sx - tx, p2.sy - ty); ctx.lineTo(p2.sx + tx, p2.sy + ty);
        ctx.stroke();
        ctx.restore();

        this.drawLabelPill(ctx, (p1.sx + p2.sx) * 0.5, (p1.sy + p2.sy) * 0.5 - 4, text, 'rgba(15, 23, 42, 0.9)', color);
      };

      const zDimLine = selInfo.z + ((selInfo.sizeMm?.z || 40) * 0.5 + 22);
      if (leftNeighbor) {
        const pitch = Math.abs(selInfo.x - leftNeighbor.worldCenterMm.x);
        const gap = pitch - ((selInfo.sizeMm?.x || 0) * 0.5 + leftNeighbor.sizeMm.x * 0.5);
        drawDimLine(
          leftNeighbor.worldCenterMm.x, 2, zDimLine,
          selInfo.x, 2, zDimLine,
          `피치 ${pitch.toFixed(0)}mm (간격 ${gap.toFixed(0)}mm)`,
          '#38bdf8'
        );
      }
      if (rightNeighbor) {
        const pitch = Math.abs(rightNeighbor.worldCenterMm.x - selInfo.x);
        const gap = pitch - ((selInfo.sizeMm?.x || 0) * 0.5 + rightNeighbor.sizeMm.x * 0.5);
        drawDimLine(
          selInfo.x, 2, zDimLine,
          rightNeighbor.worldCenterMm.x, 2, zDimLine,
          `피치 ${pitch.toFixed(0)}mm (간격 ${gap.toFixed(0)}mm)`,
          '#38bdf8'
        );
      }

      // 2. Vertical Clearance between Nozzle Tip and Selected Station Top
      const nozzle = this.frame.nodes.find(n => n.kind === 'VacuumTool' || n.collisionRole === 'EndEffector');
      if (nozzle && !(this.selected?.type === 'node' && this.selected.id === nozzle.id)) {
        const nozBottomY = nozzle.worldCenterMm.y - nozzle.sizeMm.y * 0.5;
        const selTopY = selInfo.y + (selInfo.sizeMm?.y || 0) * 0.5;
        const clr = nozBottomY - selTopY;
        drawDimLine(
          selInfo.x, selTopY, selInfo.z,
          selInfo.x, nozBottomY, selInfo.z,
          `↕ 노즐여유 ${clr.toFixed(1)}mm`,
          clr < 5 ? '#f87171' : '#a7f3d0'
        );
      }
    }

    drawStationAndTeachingMarkers(ctx, pane, m) {
      if (this.frame?.nodes) {
        ctx.font = '600 10.5px "Segoe UI", sans-serif';
        ctx.textAlign = 'center';
        for (const n of this.frame.nodes) {
          if (n.kind === 'Station' || n.kind === 'VisionCamera' || n.kind === 'RotaryAxis') {
            const pt = this.projectInPane(n.worldCenterMm.x, n.worldCenterMm.y + n.sizeMm.y * 0.5 + 9, n.worldCenterMm.z, pane, m);
            if (!pt.behind) {
              ctx.fillStyle = n.isColliding ? '#fca5a5' : '#e2e8f0';
              ctx.fillText(`${n.name} [${n.worldCenterMm.x.toFixed(0)}, ${n.worldCenterMm.z.toFixed(0)}]`, pt.sx, pt.sy);
            }
          }
        }
      }

      if (!this.showTeaching || !this.catalog?.axes?.length) return;
      const axX = this.catalog.axes.find(a => a.id === 'Axis_X') || this.catalog.axes[0];
      const axY = this.catalog.axes.find(a => a.id === 'Axis_Y');
      if (!axX?.positions?.length) return;

      for (const pos of axX.positions) {
        const tx = pos.target;
        const matchY = axY?.positions?.find(py => py.id === pos.id);
        const tz = matchY ? matchY.target : 0;
        const ty = 22;
        const p = this.projectInPane(tx, ty, tz, pane, m);
        if (p.behind) continue;

        ctx.strokeStyle = '#facc15';
        ctx.lineWidth = 1.4;
        ctx.beginPath();
        ctx.moveTo(p.sx - 7, p.sy); ctx.lineTo(p.sx + 7, p.sy);
        ctx.moveTo(p.sx, p.sy - 7); ctx.lineTo(p.sx, p.sy + 7);
        ctx.stroke();
        ctx.beginPath();
        ctx.arc(p.sx, p.sy, 4.5, 0, Math.PI * 2);
        ctx.stroke();

        ctx.fillStyle = '#fde047';
        ctx.font = '10px Consolas, monospace';
        ctx.textAlign = 'left';
        ctx.fillText(`🎯${pos.id}(${tx})`, p.sx + 8, p.sy - 4);
      }
    }

    drawSelectedGizmoAndScaleGrips(ctx, pane, m) {
      if (!this.selected) return;
      const info = this.getSelectedWorldCenter();
      if (!info) return;

      const c0 = this.projectInPane(info.x, info.y, info.z, pane, m);
      if (c0.behind) return;

      // 1. Center Planar-Drag Square Handle
      this.gizmoHandles.push({
        paneId: pane.id,
        kind: 'planar',
        axis: 'plane',
        x1: c0.sx,
        y1: c0.sy,
        x2: c0.sx,
        y2: c0.sy
      });
      ctx.fillStyle = 'rgba(34, 211, 238, 0.35)';
      ctx.strokeStyle = '#22d3ee';
      ctx.lineWidth = 1.6;
      ctx.fillRect(c0.sx - 6, c0.sy - 6, 12, 12);
      ctx.strokeRect(c0.sx - 6, c0.sy - 6, 12, 12);

      // 2. Single-Axis Translation Arrows (+X, +Y, +Z)
      const axes = [
        { axis: 'x', dx: 46, dy: 0, dz: 0, color: '#f87171', label: '+X' },
        { axis: 'y', dx: 0, dy: 46, dz: 0, color: '#4ade80', label: '+Y' },
        { axis: 'z', dx: 0, dy: 0, dz: 46, color: '#60a5fa', label: '+Z' }
      ];

      for (const a of axes) {
        const tip = this.projectInPane(info.x + a.dx, info.y + a.dy, info.z + a.dz, pane, m);
        if (tip.behind) continue;
        this.gizmoHandles.push({
          paneId: pane.id,
          kind: 'axis',
          axis: a.axis,
          refLengthMm: 46.0,
          x1: c0.sx,
          y1: c0.sy,
          x2: tip.sx,
          y2: tip.sy
        });

        ctx.strokeStyle = a.color;
        ctx.lineWidth = (this.dragMode === 'gizmoAxis' && this.activeGizmoAxis === a.axis) ? 3.5 : 2.2;
        ctx.beginPath();
        ctx.moveTo(c0.sx, c0.sy);
        ctx.lineTo(tip.sx, tip.sy);
        ctx.stroke();

        ctx.fillStyle = a.color;
        ctx.beginPath();
        ctx.arc(tip.sx, tip.sy, 4.3, 0, Math.PI * 2);
        ctx.fill();
        ctx.font = 'bold 10px Consolas, monospace';
        ctx.textAlign = 'left';
        ctx.fillText(a.label, tip.sx + 5, tip.sy + 3);
      }

      // 3. 3D Box Dimension Scale Grips (■ W, ■ H, ■ D) on bounding box faces
      if (info.sizeMm) {
        const rad = ((info.yawDeg || 0) * Math.PI) / 180.0;
        const cosT = Math.cos(rad), sinT = Math.sin(rad);
        const rxW = (info.sizeMm.x * 0.5 + 10);
        const rzD = (info.sizeMm.z * 0.5 + 10);
        const ryH = (info.sizeMm.y * 0.5 + 10);

        const scaleSpecs = [
          {
            axis: 'x',
            label: `W:${info.sizeMm.x.toFixed(0)}`,
            wx: info.x + rxW * cosT,
            wy: info.y,
            wz: info.z + rxW * sinT,
            len: rxW
          },
          {
            axis: 'y',
            label: `H:${info.sizeMm.y.toFixed(0)}`,
            wx: info.x,
            wy: info.y + ryH,
            wz: info.z,
            len: ryH
          },
          {
            axis: 'z',
            label: `D:${info.sizeMm.z.toFixed(0)}`,
            wx: info.x - rzD * sinT,
            wy: info.y,
            wz: info.z + rzD * cosT,
            len: rzD
          }
        ];

        for (const sg of scaleSpecs) {
          const sp = this.projectInPane(sg.wx, sg.wy, sg.wz, pane, m);
          if (sp.behind) continue;
          this.gizmoHandles.push({
            paneId: pane.id,
            kind: 'scale',
            axis: sg.axis,
            refLengthMm: Math.max(18, sg.len),
            x1: c0.sx,
            y1: c0.sy,
            x2: sp.sx,
            y2: sp.sy
          });

          ctx.fillStyle = (this.dragMode === 'scaleGrip' && this.activeGizmoAxis === sg.axis) ? '#fde047' : '#f59e0b';
          ctx.strokeStyle = '#0f172a';
          ctx.lineWidth = 1.2;
          ctx.fillRect(sp.sx - 4.5, sp.sy - 4.5, 9, 9);
          ctx.strokeRect(sp.sx - 4.5, sp.sy - 4.5, 9, 9);

          ctx.fillStyle = '#fcd34d';
          ctx.font = '9.5px Consolas, monospace';
          ctx.textAlign = 'left';
          ctx.fillText(sg.label, sp.sx + 6, sp.sy - 3);
        }
      }
    }

    drawCornerTriad(ctx, pane, m) {
      const cx = pane.x + pane.w - 34, cy = pane.y + 34, r = 20;
      ctx.fillStyle = 'rgba(15, 23, 42, 0.8)';
      ctx.beginPath(); ctx.arc(cx, cy, 25, 0, Math.PI * 2); ctx.fill();
      ctx.strokeStyle = '#334155'; ctx.lineWidth = 1; ctx.stroke();

      const dirs = [
        { label: 'X', v: [1, 0, 0], c: '#f87171' },
        { label: 'Y', v: [0, -1, 0], c: '#4ade80' },
        { label: 'Z', v: [0, 0, 1], c: '#60a5fa' }
      ];
      for (const d of dirs) {
        const sx = cx + (m[0] * d.v[0] + m[1] * d.v[1] + m[2] * d.v[2]) * r;
        const sy = cy + (m[3] * d.v[0] + m[4] * d.v[1] + m[5] * d.v[2]) * r;
        ctx.strokeStyle = d.c; ctx.lineWidth = 1.8;
        ctx.beginPath(); ctx.moveTo(cx, cy); ctx.lineTo(sx, sy); ctx.stroke();
        ctx.fillStyle = d.c; ctx.font = 'bold 9px Consolas';
        ctx.textAlign = 'left';
        ctx.fillText(d.label, sx - 3, sy + 3);
      }
    }

    drawPaneHud(ctx, pane) {
      ctx.textAlign = 'left';
      ctx.font = 'bold 10.5px Consolas, "Segoe UI", monospace';
      ctx.fillStyle = 'rgba(15, 23, 42, 0.82)';
      const badgeTxt = `[${pane.title}] 스냅:${this.snapStepMm}mm`;
      const bw = ctx.measureText(badgeTxt).width + 12;
      ctx.fillRect(pane.x + 8, pane.y + 7, bw, 18);
      ctx.strokeStyle = '#334155';
      ctx.strokeRect(pane.x + 8, pane.y + 7, bw, 18);
      ctx.fillStyle = pane.orthoMode ? '#7dd3fc' : '#bae6fd';
      ctx.fillText(badgeTxt, pane.x + 14, pane.y + 19);

      if (pane.id === 'main' && this.frame?.workpiece) {
        const wp = this.frame.workpiece;
        ctx.font = '10.5px Consolas, monospace';
        ctx.fillStyle = wp.state === 'DroppedFault' ? '#f87171' : '#38bdf8';
        ctx.fillText(
          `Workpiece: ${wp.state} @ (${wp.worldCenterMm.x.toFixed(1)}, ${wp.worldCenterMm.y.toFixed(1)}, ${wp.worldCenterMm.z.toFixed(1)})mm | 이송완료: ${wp.completedTransfers}회`,
          pane.x + 10,
          pane.y + pane.h - 9
        );
      }
    }
  }

  window.LayoutCadRenderer3D = LayoutCadRenderer3D;
})();
