// FactoryLayoutBuilder — 1:1 Millimeter 3D CAD/HIL Viewport & Interactive XYZ Gizmo Engine
(function () {
  class LayoutCadRenderer3D {
    constructor(canvas, callbacks = {}) {
      this.canvas = canvas;
      this.ctx = canvas.getContext('2d');
      this.callbacks = callbacks;

      // Camera target centered around typical 210mm X, 35mm Y, 0mm Z workspace
      this.camQuat = this.quatFromEuler(-0.46, -0.58, 0);
      this.zoom = 1.05;
      this.panX = 0;
      this.panY = 18;
      this.orthoMode = false;

      // Overlays
      this.showTeaching = true;
      this.showSensors = true;
      this.showSafety = true;
      this.showBones = true;
      this.snapStepMm = 5;

      // Selection & Hit-test cache
      this.selected = null; // { type: 'node' | 'sensor', id: string }
      this.hitPolys = [];
      this.gizmoHandles = [];

      // Drag state
      this.dragMode = null; // 'orbit' | 'pan' | 'gizmo'
      this.activeGizmoAxis = null; // 'x' | 'y' | 'z'
      this.gizmoAccumPx = 0;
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

    setViewPreset(preset) {
      this.panX = 0;
      this.panY = 18;
      if (preset === 'top') {
        this.camQuat = this.quatFromEuler(-Math.PI / 2, 0, 0);
        this.orthoMode = true;
      } else if (preset === 'front') {
        this.camQuat = this.quatFromEuler(0, 0, 0);
        this.orthoMode = true;
      } else if (preset === 'side') {
        this.camQuat = this.quatFromEuler(0, -Math.PI / 2, 0);
        this.orthoMode = true;
      } else {
        this.camQuat = this.quatFromEuler(-0.46, -0.58, 0);
        this.orthoMode = false;
        this.zoom = 1.05;
      }
      this.render();
    }

    bindEvents() {
      this.canvas.addEventListener('contextmenu', e => e.preventDefault());

      this.canvas.addEventListener('mousedown', e => {
        const rect = this.canvas.getBoundingClientRect();
        const mx = e.clientX - rect.left;
        const my = e.clientY - rect.top;
        this.lastX = e.clientX;
        this.lastY = e.clientY;
        this.pointerMoved = false;

        if (e.button === 0 && !e.shiftKey) {
          const hitGizmo = this.pickGizmoAxis(mx, my);
          if (hitGizmo) {
            this.dragMode = 'gizmo';
            this.activeGizmoAxis = hitGizmo;
            return;
          }
        }

        if (e.button === 2 || e.button === 1 || e.shiftKey) {
          this.dragMode = 'pan';
        } else {
          this.dragMode = 'orbit';
        }
      });

      window.addEventListener('mousemove', e => {
        if (!this.dragMode) return;
        const dx = e.clientX - this.lastX;
        const dy = e.clientY - this.lastY;
        if (Math.abs(dx) + Math.abs(dy) > 2) this.pointerMoved = true;
        this.lastX = e.clientX;
        this.lastY = e.clientY;

        if (this.dragMode === 'gizmo' && this.activeGizmoAxis && this.selected) {
          this.handleGizmoDrag(dx, dy);
          return;
        }

        if (this.dragMode === 'pan') {
          this.panX += dx;
          this.panY += dy;
        } else if (this.dragMode === 'orbit') {
          const speed = 0.0075;
          const qYaw = this.quatFromAxisAngle(0, 1, 0, dx * speed);
          const qPitch = this.quatFromAxisAngle(1, 0, 0, dy * speed);
          this.camQuat = this.quatNormalize(this.quatMultiply(qPitch, this.quatMultiply(qYaw, this.camQuat)));
        }
        this.render();
      });

      window.addEventListener('mouseup', e => {
        if (this.dragMode === 'orbit' && !this.pointerMoved && e.button === 0) {
          const rect = this.canvas.getBoundingClientRect();
          this.pickSceneObject(e.clientX - rect.left, e.clientY - rect.top);
        }
        this.dragMode = null;
        this.activeGizmoAxis = null;
      });

      this.canvas.addEventListener('wheel', e => {
        e.preventDefault();
        const factor = e.deltaY < 0 ? 1.1 : 0.91;
        this.zoom = Math.max(0.35, Math.min(3.8, this.zoom * factor));
        this.render();
      }, { passive: false });

      if (typeof ResizeObserver !== 'undefined') {
        this._ro = new ResizeObserver(() => this.render());
        if (this.canvas.parentElement) this._ro.observe(this.canvas.parentElement);
      }
    }

    handleGizmoDrag(dx, dy) {
      const h = this.gizmoHandles.find(g => g.axis === this.activeGizmoAxis);
      if (!h) return;
      const vx = h.x2 - h.x1;
      const vy = h.y2 - h.y1;
      const lenSq = vx * vx + vy * vy;
      if (lenSq < 16) return;

      // h represents +45mm in 3D space
      const projRatio = (dx * vx + dy * vy) / lenSq;
      const deltaMmRaw = projRatio * 45.0;
      this.gizmoAccumPx = (this.gizmoAccumPx || 0) + deltaMmRaw;

      const step = this.snapStepMm || 1;
      if (Math.abs(this.gizmoAccumPx) >= step) {
        const snapped = Math.trunc(this.gizmoAccumPx / step) * step;
        this.gizmoAccumPx -= snapped;
        if (this.callbacks.onGizmoTranslate) {
          this.callbacks.onGizmoTranslate(this.selected.type, this.selected.id, this.activeGizmoAxis, snapped);
        }
      }
    }

    pickGizmoAxis(mx, my) {
      for (const g of this.gizmoHandles) {
        const dist = this.distPointToSegment(mx, my, g.x1, g.y1, g.x2, g.y2);
        if (dist <= 9) return g.axis;
      }
      return null;
    }

    pickSceneObject(mx, my) {
      // Iterate front-to-back (reverse of back-to-front draw order)
      for (let i = this.hitPolys.length - 1; i >= 0; i--) {
        const hp = this.hitPolys[i];
        if (!hp.pickRef) continue;
        if (this.pointInPoly(mx, my, hp.pts)) {
          this.selected = hp.pickRef;
          if (this.callbacks.onSelect) this.callbacks.onSelect(this.selected);
          this.render();
          return;
        }
      }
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

    project(wx, wy, wz, w, h, m) {
      // Center camera pivot around X=215mm, Y=35mm, Z=0mm
      const cx = wx - 215;
      const cy = -(wy - 35); // Screen Y goes down, Engineering Y goes UP
      const cz = wz;

      const x1 = m[0] * cx + m[1] * cy + m[2] * cz;
      const y1 = m[3] * cx + m[4] * cy + m[5] * cz;
      const z2 = m[6] * cx + m[7] * cy + m[8] * cz;

      if (this.orthoMode) {
        const scale = 1.05 * this.zoom;
        return {
          sx: w * 0.5 + this.panX + x1 * scale,
          sy: h * 0.5 + this.panY + y1 * scale,
          depth: z2 + 750,
          behind: false
        };
      }

      const fov = 760 * this.zoom;
      const dist = 760 + z2;
      const safeDist = Math.max(40, dist);
      const scale = fov / safeDist;
      return {
        sx: w * 0.5 + this.panX + x1 * scale,
        sy: h * 0.5 + this.panY + y1 * scale,
        depth: dist,
        behind: dist < 45
      };
    }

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

    render() {
      const parent = this.canvas.parentElement;
      if (!parent) return;
      const dpr = window.devicePixelRatio || 1;
      const w = Math.max(320, parent.clientWidth);
      const h = Math.max(240, parent.clientHeight);
      if (this.canvas.width !== Math.floor(w * dpr) || this.canvas.height !== Math.floor(h * dpr)) {
        this.canvas.width = Math.floor(w * dpr);
        this.canvas.height = Math.floor(h * dpr);
      }

      const ctx = this.ctx;
      ctx.save();
      ctx.scale(dpr, dpr);

      // Background
      ctx.fillStyle = '#060a13';
      ctx.fillRect(0, 0, w, h);

      const m = this.quatToMat3(this.camQuat);

      // 1. Millimeter Engineering Floor Grid (Y = 0mm)
      this.drawMillimeterGrid(ctx, w, h, m);

      const polys = [];
      const layout = this.layout;
      const frame = this.frame;

      if (frame && frame.nodes) {
        for (const n of frame.nodes) {
          const isSel = this.selected?.type === 'node' && this.selected?.id === n.id;
          let color = n.colorHex || '#334155';
          if (n.isColliding) color = '#dc2626';
          else if (n.kind === 'VacuumTool' && n.isActiveSignal) color = '#16a34a';
          else if (n.kind === 'VisionCamera' && n.isActiveSignal) color = '#a855f7';

          const stroke = n.isColliding ? '#fef08a' : (isSel ? '#38bdf8' : 'rgba(148,163,184,0.65)');
          const lw = isSel || n.isColliding ? 1.8 : 0.9;

          if (n.collisionRole === 'ClampJaw' && n.symmetricJawCurrentSpanMm > 0.01) {
            this.pushBox(
              polys,
              n.worldCenterMm.x - n.symmetricJawCurrentSpanMm,
              n.worldCenterMm.y,
              n.worldCenterMm.z,
              n.sizeMm.x, n.sizeMm.y, n.sizeMm.z,
              color, n.yawDeg,
              { stroke, lineWidth: lw, pickRef: { type: 'node', id: n.id } }
            );
            this.pushBox(
              polys,
              n.worldCenterMm.x + n.symmetricJawCurrentSpanMm,
              n.worldCenterMm.y,
              n.worldCenterMm.z,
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

      // 2. Physical 3D Workpiece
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

      // 3. Translucent Virtual Sensor Volumes
      if (this.showSensors && layout?.sensors) {
        for (const s of layout.sensors) {
          if (!s.enabled) continue;
          const liveS = frame?.sensors?.find(x => x.sensorId === s.id);
          const trig = liveS?.triggered;
          const isSel = this.selected?.type === 'sensor' && this.selected?.id === s.id;
          this.pushBox(
            polys,
            s.centerMm.x, s.centerMm.y, s.centerMm.z,
            s.sizeMm.x, s.sizeMm.y, s.sizeMm.z,
            trig ? '#22c55e' : '#06b6d4',
            0,
            {
              translucentFill: trig ? 'rgba(34,197,94,0.18)' : 'rgba(6,182,212,0.09)',
              stroke: isSel ? '#fde047' : (trig ? '#4ade80' : 'rgba(34,211,238,0.65)'),
              lineWidth: isSel ? 1.8 : 1.1,
              dashed: true,
              noCull: true,
              pickRef: { type: 'sensor', id: s.id }
            }
          );
        }
      }

      // 4. Depth-sort & draw polygons
      const projected = [];
      for (const p of polys) {
        const pts = p.verts.map(v => this.project(v[0], v[1], v[2], w, h, m));
        if (pts.every(pt => pt.behind)) continue;
        if (p.cullBackface) {
          const cross =
            (pts[1].sx - pts[0].sx) * (pts[2].sy - pts[0].sy) -
            (pts[1].sy - pts[0].sy) * (pts[2].sx - pts[0].sx);
          if (cross >= 0) continue;
        }
        const avgDepth = pts.reduce((a, q) => a + q.depth, 0) / pts.length;
        projected.push({ ...p, pts, avgDepth });
      }
      projected.sort((a, b) => b.avgDepth - a.avgDepth);
      this.hitPolys = projected;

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

      // 5. Safe-Z Interlock Reference Plane
      if (this.showSafety && layout?.safetyZones) {
        for (const sz of layout.safetyZones) {
          if (!sz.enabled) continue;
          const hx = sz.sizeMm.x * 0.5, hz = sz.sizeMm.z * 0.5;
          const py = sz.safeClearanceYmm || sz.centerMm.y;
          const corners = [
            this.project(sz.centerMm.x - hx, py, sz.centerMm.z - hz, w, h, m),
            this.project(sz.centerMm.x + hx, py, sz.centerMm.z - hz, w, h, m),
            this.project(sz.centerMm.x + hx, py, sz.centerMm.z + hz, w, h, m),
            this.project(sz.centerMm.x - hx, py, sz.centerMm.z + hz, w, h, m)
          ];
          if (!corners.every(c => c.behind)) {
            ctx.beginPath();
            ctx.moveTo(corners[0].sx, corners[0].sy);
            corners.slice(1).forEach(c => ctx.lineTo(c.sx, c.sy));
            ctx.closePath();
            ctx.fillStyle = 'rgba(245, 158, 11, 0.06)';
            ctx.fill();
            ctx.setLineDash([6, 4]);
            ctx.strokeStyle = 'rgba(251, 191, 36, 0.75)';
            ctx.lineWidth = 1.2;
            ctx.stroke();
            ctx.setLineDash([]);
          }
        }
      }

      // 6. Kinematic Parent -> Child Bone Vectors
      if (this.showBones && frame?.nodes) {
        const map = new Map(frame.nodes.map(n => [n.id, n]));
        ctx.setLineDash([3, 3]);
        ctx.strokeStyle = 'rgba(56, 189, 248, 0.65)';
        ctx.lineWidth = 1.2;
        for (const n of frame.nodes) {
          if (!n.parentId || !map.has(n.parentId)) continue;
          const p = map.get(n.parentId);
          const a = this.project(p.worldCenterMm.x, p.worldCenterMm.y, p.worldCenterMm.z, w, h, m);
          const b = this.project(n.worldCenterMm.x, n.worldCenterMm.y, n.worldCenterMm.z, w, h, m);
          if (!a.behind && !b.behind) {
            ctx.beginPath(); ctx.moveTo(a.sx, a.sy); ctx.lineTo(b.sx, b.sy); ctx.stroke();
          }
        }
        ctx.setLineDash([]);
      }

      // 7. Station Labels & FactoryBuilder Teaching Crosshairs
      this.drawStationAndTeachingMarkers(ctx, w, h, m);

      // 8. Interactive XYZ Translation Gizmo on Selected Node / Sensor
      this.drawSelectedGizmo(ctx, w, h, m);

      // 9. Top-Right 3D Axis Orientation Triad & HUD
      this.drawCornerTriad(ctx, w, m);
      this.drawHud(ctx, w, h);

      ctx.restore();
    }

    drawMillimeterGrid(ctx, w, h, m) {
      const step = this.layout?.gridStepMm || 50;
      const minX = -60, maxX = (this.layout?.gridExtentXMm || 540) - 60;
      const halfZ = (this.layout?.gridExtentZMm || 320) * 0.5;

      ctx.lineWidth = 1;
      for (let x = minX; x <= maxX; x += step) {
        const p1 = this.project(x, 0, -halfZ, w, h, m);
        const p2 = this.project(x, 0, halfZ, w, h, m);
        if (!p1.behind && !p2.behind) {
          ctx.strokeStyle = x === 0 ? 'rgba(248, 113, 113, 0.45)' : 'rgba(56, 189, 248, 0.12)';
          ctx.beginPath(); ctx.moveTo(p1.sx, p1.sy); ctx.lineTo(p2.sx, p2.sy); ctx.stroke();
          if (x % 100 === 0) {
            ctx.fillStyle = '#64748b';
            ctx.font = '10px Consolas, monospace';
            ctx.fillText(`${x}mm`, p2.sx - 12, p2.sy + 11);
          }
        }
      }
      for (let z = -halfZ; z <= halfZ; z += step) {
        const p1 = this.project(minX, 0, z, w, h, m);
        const p2 = this.project(maxX, 0, z, w, h, m);
        if (!p1.behind && !p2.behind) {
          ctx.strokeStyle = z === 0 ? 'rgba(96, 165, 250, 0.35)' : 'rgba(56, 189, 248, 0.12)';
          ctx.beginPath(); ctx.moveTo(p1.sx, p1.sy); ctx.lineTo(p2.sx, p2.sy); ctx.stroke();
        }
      }
    }

    drawStationAndTeachingMarkers(ctx, w, h, m) {
      if (this.frame?.nodes) {
        ctx.font = '600 10.5px "Segoe UI", sans-serif';
        ctx.textAlign = 'center';
        for (const n of this.frame.nodes) {
          if (n.kind === 'Station' || n.kind === 'VisionCamera') {
            const pt = this.project(n.worldCenterMm.x, n.worldCenterMm.y + n.sizeMm.y * 0.5 + 10, n.worldCenterMm.z, w, h, m);
            if (!pt.behind) {
              ctx.fillStyle = n.isColliding ? '#fca5a5' : '#e2e8f0';
              ctx.fillText(`${n.name} [${n.worldCenterMm.x.toFixed(0)}, ${n.worldCenterMm.z.toFixed(0)}]`, pt.sx, pt.sy);
            }
          }
        }
      }

      // Draw FactoryBuilder Taught Coordinates Crosshairs so coordinate mismatch is immediately visible!
      if (!this.showTeaching || !this.catalog?.axes?.length) return;
      const axX = this.catalog.axes.find(a => a.id === 'Axis_X') || this.catalog.axes[0];
      const axY = this.catalog.axes.find(a => a.id === 'Axis_Y');
      if (!axX?.positions?.length) return;

      for (const pos of axX.positions) {
        const tx = pos.target;
        const matchY = axY?.positions?.find(py => py.id === pos.id);
        const tz = matchY ? matchY.target : 0;
        const ty = 22;
        const p = this.project(tx, ty, tz, w, h, m);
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
        ctx.fillText(`🎯${pos.id}(${tx}mm)`, p.sx + 8, p.sy - 4);
      }
    }

    drawSelectedGizmo(ctx, w, h, m) {
      this.gizmoHandles = [];
      if (!this.selected) return;

      let center = null;
      if (this.selected.type === 'node' && this.frame?.nodes) {
        const n = this.frame.nodes.find(x => x.id === this.selected.id);
        if (n) center = n.worldCenterMm;
      } else if (this.selected.type === 'sensor' && this.layout?.sensors) {
        const s = this.layout.sensors.find(x => x.id === this.selected.id);
        if (s) center = s.centerMm;
      }
      if (!center) return;

      const c0 = this.project(center.x, center.y, center.z, w, h, m);
      if (c0.behind) return;

      const axes = [
        { axis: 'x', dx: 45, dy: 0, dz: 0, color: '#f87171', label: '+X' },
        { axis: 'y', dx: 0, dy: 45, dz: 0, color: '#4ade80', label: '+Y' },
        { axis: 'z', dx: 0, dy: 0, dz: 45, color: '#60a5fa', label: '+Z' }
      ];

      for (const a of axes) {
        const tip = this.project(center.x + a.dx, center.y + a.dy, center.z + a.dz, w, h, m);
        if (tip.behind) continue;
        this.gizmoHandles.push({ axis: a.axis, x1: c0.sx, y1: c0.sy, x2: tip.sx, y2: tip.sy });

        ctx.strokeStyle = a.color;
        ctx.lineWidth = this.activeGizmoAxis === a.axis ? 3.5 : 2.3;
        ctx.beginPath();
        ctx.moveTo(c0.sx, c0.sy);
        ctx.lineTo(tip.sx, tip.sy);
        ctx.stroke();

        ctx.fillStyle = a.color;
        ctx.beginPath();
        ctx.arc(tip.sx, tip.sy, 4.5, 0, Math.PI * 2);
        ctx.fill();
        ctx.font = 'bold 10px Consolas, monospace';
        ctx.fillText(a.label, tip.sx + 5, tip.sy + 3);
      }
    }

    drawCornerTriad(ctx, w, m) {
      const cx = w - 42, cy = 42, r = 24;
      ctx.fillStyle = 'rgba(15, 23, 42, 0.8)';
      ctx.beginPath(); ctx.arc(cx, cy, 30, 0, Math.PI * 2); ctx.fill();
      ctx.strokeStyle = '#334155'; ctx.lineWidth = 1; ctx.stroke();

      const dirs = [
        { label: 'X', v: [1, 0, 0], c: '#f87171' },
        { label: 'Y', v: [0, -1, 0], c: '#4ade80' },
        { label: 'Z', v: [0, 0, 1], c: '#60a5fa' }
      ];
      for (const d of dirs) {
        const sx = cx + (m[0] * d.v[0] + m[1] * d.v[1] + m[2] * d.v[2]) * r;
        const sy = cy + (m[3] * d.v[0] + m[4] * d.v[1] + m[5] * d.v[2]) * r;
        ctx.strokeStyle = d.c; ctx.lineWidth = 2;
        ctx.beginPath(); ctx.moveTo(cx, cy); ctx.lineTo(sx, sy); ctx.stroke();
        ctx.fillStyle = d.c; ctx.font = 'bold 9.5px Consolas';
        ctx.fillText(d.label, sx - 3, sy + 3);
      }
    }

    drawHud(ctx, w, h) {
      ctx.textAlign = 'left';
      ctx.font = '11px Consolas, monospace';
      ctx.fillStyle = '#94a3b8';
      const projTxt = this.orthoMode ? 'ORTHOGRAPHIC (직교 도면)' : 'PERSPECTIVE (3D 자유궤도)';
      ctx.fillText(`[${projTxt}] 단위: 1:1 mm | 좌클릭: 부품선택·궤도회전 | 기즈모 화살표 드래그: 치수 이동(스냅 ${this.snapStepMm}mm) | 우클릭: 이동`, 10, 18);

      if (this.frame?.workpiece) {
        const wp = this.frame.workpiece;
        ctx.fillStyle = wp.state === 'DroppedFault' ? '#f87171' : '#38bdf8';
        ctx.fillText(
          `Workpiece: ${wp.state} @ (${wp.worldCenterMm.x.toFixed(1)}, ${wp.worldCenterMm.y.toFixed(1)}, ${wp.worldCenterMm.z.toFixed(1)})mm | 이송완료: ${wp.completedTransfers}회`,
          10,
          h - 10
        );
      }
    }
  }

  window.LayoutCadRenderer3D = LayoutCadRenderer3D;
})();
