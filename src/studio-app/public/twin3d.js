// Zero-Dependency 3D Perspective Kinematic Digital Twin Engine
// Unconstrained 360° Quaternion Free-Orbit (Gimbal-Lock-Free Trackball), Pan, Zoom & Interactive XYZ Triad Gizmo
(() => {
  function quatMultiply(a, b) {
    const ax = a[0], ay = a[1], az = a[2], aw = a[3];
    const bx = b[0], by = b[1], bz = b[2], bw = b[3];
    return [
      aw * bx + ax * bw + ay * bz - az * by,
      aw * by - ax * bz + ay * bw + az * bx,
      aw * bz + ax * by - ay * bx + az * bw,
      aw * bw - ax * bx - ay * by - az * bz
    ];
  }

  function quatNormalize(q) {
    const len = Math.hypot(q[0], q[1], q[2], q[3]) || 1;
    return [q[0] / len, q[1] / len, q[2] / len, q[3] / len];
  }

  function quatFromAxisAngle(ux, uy, uz, rad) {
    const half = rad * 0.5;
    const s = Math.sin(half);
    return quatNormalize([ux * s, uy * s, uz * s, Math.cos(half)]);
  }

  // Right-handed Rx(pitch) * Ry(yaw)
  function quatFromPitchYaw(pitch, yaw) {
    const qx = quatFromAxisAngle(1, 0, 0, pitch);
    const qy = quatFromAxisAngle(0, 1, 0, yaw);
    return quatNormalize(quatMultiply(qx, qy));
  }

  function quatToMat3(q) {
    const x = q[0], y = q[1], z = q[2], w = q[3];
    const x2 = x + x, y2 = y + y, z2 = z + z;
    const xx = x * x2, xy = x * y2, xz = x * z2;
    const yy = y * y2, yz = y * z2, zz = z * z2;
    const wx = w * x2, wy = w * y2, wz = w * z2;
    return [
      1 - (yy + zz), xy - wz,       xz + wy,
      xy + wz,       1 - (xx + zz), yz - wx,
      xz - wy,       yz + wx,       1 - (xx + yy)
    ];
  }

  class FactoryTwin3D {
    constructor(canvas) {
      this.canvas = canvas;
      this.ctx = canvas.getContext('2d');
      this.pointers = new Map();
      this.pinchPrevDist = null;
      this.pinchPrevMid = null;
      this.downPos = null;
      this.movedDistance = 0;
      this.dragMode = 'orbit'; // 'orbit' | 'pan'
      this.gizmoHitNodes = [];
      this.lastTelemetry = null;
      this.lastProject = null;
      this.rafPending = false;
      this.resetCamera();
      this.bindEvents();
    }

    resetCamera() {
      // Standard isometric perspective: front-left loader, back-right stage, 26.4° top-down tilt
      this.quat = quatFromPitchYaw(0.46, 0.58);
      this.distance = 640;
      this.panX = 0;
      this.panY = 14;
      this.requestRedraw();
    }

    setPresetView(axisKey) {
      const halfPi = Math.PI * 0.5;
      switch (axisKey) {
        case 'Z':  this.quat = quatFromPitchYaw(0, 0); break;           // Front
        case '-Z': this.quat = quatFromPitchYaw(0, Math.PI); break;     // Back
        case 'X':  this.quat = quatFromPitchYaw(0, -halfPi); break;     // Right
        case '-X': this.quat = quatFromPitchYaw(0, halfPi); break;      // Left
        case 'Y':  this.quat = quatFromPitchYaw(halfPi, 0); break;      // Top
        case '-Y': this.quat = quatFromPitchYaw(-halfPi, 0); break;     // Bottom (Underneath)
        default:   this.quat = quatFromPitchYaw(0.46, 0.58); break;
      }
      this.panX = 0;
      this.panY = 8;
      this.requestRedraw();
    }

    rotateScreenDelta(dx, dy) {
      const mag = Math.hypot(dx, dy);
      if (mag < 1e-6) return;
      // Virtual trackball axis in right-handed view space (+X right, +Y up, +Z out of screen):
      // k = (0, 0, 1) x (dx, -dy, 0) = (dy, dx, 0) — 100% unconstrained 360° orbit with zero gimbal lock
      const ux = dy / mag;
      const uy = dx / mag;
      const angle = mag * 0.0082;
      const dq = quatFromAxisAngle(ux, uy, 0, angle);
      this.quat = quatNormalize(quatMultiply(dq, this.quat));
    }

    requestRedraw() {
      if (this.rafPending || !this.lastTelemetry) return;
      this.rafPending = true;
      requestAnimationFrame(() => {
        this.rafPending = false;
        if (this.lastTelemetry) {
          this.render(this.lastTelemetry, this.lastProject);
        }
      });
    }

    bindEvents() {
      this.canvas.addEventListener('contextmenu', e => e.preventDefault());

      this.canvas.addEventListener('pointerdown', e => {
        this.pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
        this.canvas.setPointerCapture(e.pointerId);

        if (this.pointers.size === 1) {
          this.downPos = { x: e.clientX, y: e.clientY, button: e.button };
          this.movedDistance = 0;
          this.dragMode = (e.button === 2 || e.button === 1 || e.shiftKey) ? 'pan' : 'orbit';
        } else if (this.pointers.size === 2) {
          const pts = Array.from(this.pointers.values());
          this.pinchPrevDist = Math.hypot(pts[1].x - pts[0].x, pts[1].y - pts[0].y);
          this.pinchPrevMid = { x: (pts[0].x + pts[1].x) * 0.5, y: (pts[0].y + pts[1].y) * 0.5 };
        }
      });

      this.canvas.addEventListener('pointermove', e => {
        const prev = this.pointers.get(e.pointerId);
        if (!prev) return;
        const curr = { x: e.clientX, y: e.clientY };
        this.pointers.set(e.pointerId, curr);

        if (this.pointers.size === 1) {
          const dx = curr.x - prev.x;
          const dy = curr.y - prev.y;
          this.movedDistance += Math.hypot(dx, dy);

          if (this.dragMode === 'pan' || e.shiftKey) {
            this.panX += dx;
            this.panY += dy;
          } else {
            this.rotateScreenDelta(dx, dy);
          }
          this.requestRedraw();
        } else if (this.pointers.size === 2) {
          const pts = Array.from(this.pointers.values());
          const dist = Math.hypot(pts[1].x - pts[0].x, pts[1].y - pts[0].y);
          const mid = { x: (pts[0].x + pts[1].x) * 0.5, y: (pts[0].y + pts[1].y) * 0.5 };
          if (this.pinchPrevDist != null) {
            this.distance = Math.max(150, Math.min(1650, this.distance - (dist - this.pinchPrevDist) * 1.4));
          }
          if (this.pinchPrevMid != null) {
            this.panX += mid.x - this.pinchPrevMid.x;
            this.panY += mid.y - this.pinchPrevMid.y;
          }
          this.pinchPrevDist = dist;
          this.pinchPrevMid = mid;
          this.requestRedraw();
        }
      });

      const endPointer = e => {
        if (this.pointers.size === 1 && this.movedDistance < 5 && this.downPos && this.downPos.button === 0) {
          const rect = this.canvas.getBoundingClientRect();
          const cx = e.clientX - rect.left;
          const cy = e.clientY - rect.top;
          // Check top-front-most gizmo axis hit first
          for (let i = this.gizmoHitNodes.length - 1; i >= 0; i--) {
            const g = this.gizmoHitNodes[i];
            if (Math.hypot(cx - g.sx, cy - g.sy) <= g.r + 3) {
              this.setPresetView(g.key);
              break;
            }
          }
        }
        this.pointers.delete(e.pointerId);
        if (this.pointers.size < 2) {
          this.pinchPrevDist = null;
          this.pinchPrevMid = null;
        }
      };

      this.canvas.addEventListener('pointerup', endPointer);
      this.canvas.addEventListener('pointercancel', endPointer);

      this.canvas.addEventListener('dblclick', () => {
        this.resetCamera();
      });

      this.canvas.addEventListener('wheel', e => {
        e.preventDefault();
        this.distance = Math.max(150, Math.min(1650, this.distance + e.deltaY * 0.42));
        this.requestRedraw();
      }, { passive: false });

      if (typeof ResizeObserver !== 'undefined') {
        this.resizeObserver = new ResizeObserver(() => {
          this.requestRedraw();
        });
        this.resizeObserver.observe(this.canvas);
      }
    }

    project(wx, wy, wz, width, height, m) {
      const vx = m[0] * wx + m[1] * wy + m[2] * wz;
      const vy = m[3] * wx + m[4] * wy + m[5] * wz;
      const vz = m[6] * wx + m[7] * wy + m[8] * wz;
      const depth = this.distance - vz;

      const fov = 520;
      const scale = fov / Math.max(35, depth);
      return {
        sx: width * 0.5 + vx * scale + this.panX,
        sy: height * 0.54 - vy * scale + this.panY,
        depth,
        behind: depth < 25,
        scale
      };
    }

    pushBox(polys, cx, cy, cz, sx, sy, sz, colors, rotYDeg = 0) {
      const hx = sx * 0.5;
      const hy = sy * 0.5;
      const hz = sz * 0.5;
      const rad = (rotYDeg * Math.PI) / 180;
      const cr = Math.cos(rad);
      const sr = Math.sin(rad);

      const localVerts = [
        [-hx, -hy, -hz], [hx, -hy, -hz], [hx, hy, -hz], [-hx, hy, -hz],
        [-hx, -hy,  hz], [hx, -hy,  hz], [hx, hy,  hz], [-hx, hy,  hz]
      ];

      const worldVerts = localVerts.map(([lx, ly, lz]) => {
        const rx = lx * cr + lz * sr;
        const rz = -lx * sr + lz * cr;
        return [cx + rx, cy + ly, cz + rz];
      });

      // Strictly outward Counter-Clockwise (CCW) faces for clean 360° backface culling
      const faces = [
        { idx: [7, 6, 2, 3], fill: colors.top, stroke: colors.stroke },                   // +Y top
        { idx: [0, 1, 5, 4], fill: colors.bottom || colors.side, stroke: colors.stroke }, // -Y bottom
        { idx: [4, 5, 6, 7], fill: colors.front, stroke: colors.stroke },                 // +Z front
        { idx: [1, 0, 3, 2], fill: colors.front, stroke: colors.stroke },                 // -Z back
        { idx: [5, 1, 2, 6], fill: colors.side, stroke: colors.stroke },                  // +X right
        { idx: [0, 4, 7, 3], fill: colors.side, stroke: colors.stroke }                   // -X left
      ];

      for (const f of faces) {
        polys.push({
          verts: f.idx.map(i => worldVerts[i]),
          fill: f.fill,
          stroke: f.stroke || 'rgba(148,163,184,0.35)',
          cullBackface: true
        });
      }
    }

    drawOrientationGizmo(ctx, w, m) {
      const gx = w - 42;
      const gy = 44;
      const R = 26;

      ctx.save();
      ctx.beginPath();
      ctx.arc(gx, gy, R + 9, 0, Math.PI * 2);
      ctx.fillStyle = 'rgba(15, 23, 42, 0.72)';
      ctx.fill();
      ctx.strokeStyle = 'rgba(71, 85, 105, 0.55)';
      ctx.lineWidth = 1;
      ctx.stroke();

      const axes = [
        { key: 'X',  dir: [1, 0, 0],  color: '#ef4444', pos: true },
        { key: '-X', dir: [-1, 0, 0], color: '#7f1d1d', pos: false },
        { key: 'Y',  dir: [0, 1, 0],  color: '#22c55e', pos: true },
        { key: '-Y', dir: [0, -1, 0], color: '#14532d', pos: false },
        { key: 'Z',  dir: [0, 0, 1],  color: '#38bdf8', pos: true },
        { key: '-Z', dir: [0, 0, -1], color: '#1e3a8a', pos: false }
      ].map(a => {
        const vx = m[0] * a.dir[0] + m[1] * a.dir[1] + m[2] * a.dir[2];
        const vy = m[3] * a.dir[0] + m[4] * a.dir[1] + m[5] * a.dir[2];
        const vz = m[6] * a.dir[0] + m[7] * a.dir[1] + m[8] * a.dir[2];
        return {
          ...a,
          sx: gx + vx * R,
          sy: gy - vy * R,
          vz,
          r: a.pos ? 7.5 : 5
        };
      }).sort((a, b) => a.vz - b.vz);

      this.gizmoHitNodes = axes;

      for (const a of axes) {
        if (a.pos) {
          ctx.beginPath();
          ctx.moveTo(gx, gy);
          ctx.lineTo(a.sx, a.sy);
          ctx.strokeStyle = a.color;
          ctx.lineWidth = 1.8;
          ctx.stroke();
        }
        ctx.beginPath();
        ctx.arc(a.sx, a.sy, a.r, 0, Math.PI * 2);
        ctx.fillStyle = a.color;
        ctx.fill();
        ctx.strokeStyle = a.pos ? 'rgba(255,255,255,0.65)' : 'rgba(148,163,184,0.4)';
        ctx.lineWidth = 0.8;
        ctx.stroke();

        if (a.pos) {
          ctx.font = '700 8.5px Consolas, sans-serif';
          ctx.fillStyle = '#ffffff';
          ctx.textAlign = 'center';
          ctx.textBaseline = 'middle';
          ctx.fillText(a.key, a.sx, a.sy + 0.5);
        }
      }
      ctx.restore();
    }

    render(telemetry, project) {
      if (!this.canvas || !telemetry) return;
      this.lastTelemetry = telemetry;
      this.lastProject = project;

      const dpr = window.devicePixelRatio || 1;
      const rect = this.canvas.getBoundingClientRect();
      const w = Math.max(300, Math.floor(rect.width));
      const h = Math.max(180, Math.floor(rect.height));
      if (this.canvas.width !== Math.floor(w * dpr) || this.canvas.height !== Math.floor(h * dpr)) {
        this.canvas.width = Math.floor(w * dpr);
        this.canvas.height = Math.floor(h * dpr);
      }

      const m = quatToMat3(this.quat);
      const ctx = this.ctx;
      ctx.save();
      ctx.scale(dpr, dpr);

      // Background gradient
      const bg = ctx.createLinearGradient(0, 0, 0, h);
      bg.addColorStop(0, '#070c16');
      bg.addColorStop(1, '#0d1526');
      ctx.fillStyle = bg;
      ctx.fillRect(0, 0, w, h);

      const domain = project?.equipment?.domain || 'Semiconductor';
      const isBattery = domain === 'SecondaryBattery';

      const axX = telemetry.axes?.find(a => a.id === 'Axis_X') || { actualPos: 0, isBusy: false };
      const axZ = telemetry.axes?.find(a => a.id === 'Axis_Z') || { actualPos: 0, isBusy: false };
      const axT = telemetry.axes?.find(a => a.id === 'Axis_Theta') || { actualPos: 0 };
      const clamp = telemetry.cylinders?.find(c => c.id === 'Cyl_StageClamp') || { strokeRatio: 0 };
      const vac = telemetry.vacuums?.find(v => v.id === 'Vac_HeadNozzle') || { isVacSensor: false, pressureKpa: 0 };
      const partReady = telemetry.handshakeSignals?.find(s => s.id === 'HS_PartReady')?.value;
      const stageBonded = telemetry.handshakeSignals?.find(s => s.id === 'HS_StageBonded')?.value;
      const visionTrig = telemetry.ioStates?.find(io => io.id === 'DO_VisionTrigger')?.value;

      // Draw 3D Floor Reference Grid (Y = -72)
      const floorY = -72;
      ctx.strokeStyle = 'rgba(56, 189, 248, 0.11)';
      ctx.lineWidth = 1;
      for (let gx = -240; gx <= 240; gx += 40) {
        const p1 = this.project(gx, floorY, -130, w, h, m);
        const p2 = this.project(gx, floorY, 130, w, h, m);
        if (!p1.behind || !p2.behind) {
          ctx.beginPath(); ctx.moveTo(p1.sx, p1.sy); ctx.lineTo(p2.sx, p2.sy); ctx.stroke();
        }
      }
      for (let gz = -120; gz <= 120; gz += 40) {
        const p1 = this.project(-240, floorY, gz, w, h, m);
        const p2 = this.project(240, floorY, gz, w, h, m);
        if (!p1.behind || !p2.behind) {
          ctx.beginPath(); ctx.moveTo(p1.sx, p1.sy); ctx.lineTo(p2.sx, p2.sy); ctx.stroke();
        }
      }

      const polys = [];

      // Machine Base Plate
      this.pushBox(polys, 0, -68, 0, 440, 8, 190, {
        top: '#162033', bottom: '#0d1626', front: '#0f172a', side: '#0b1120', stroke: '#334155'
      });

      // Overhead Gantry Columns & Linear X-Beam
      this.pushBox(polys, -205, 5, -55, 18, 146, 22, {
        top: '#334155', front: '#1e293b', side: '#151e2e', stroke: '#475569'
      });
      this.pushBox(polys, 205, 5, -55, 18, 146, 22, {
        top: '#334155', front: '#1e293b', side: '#151e2e', stroke: '#475569'
      });
      this.pushBox(polys, 0, 74, -25, 430, 16, 82, {
        top: '#26354d', bottom: '#172133', front: '#1e293b', side: '#172133', stroke: '#64748b'
      });

      // Inline Conveyor Rails (if SecondaryBattery)
      if (isBattery) {
        this.pushBox(polys, 0, -56, 10, 410, 8, 72, {
          top: '#1e293b', front: '#0f172a', side: '#0f172a', stroke: '#38bdf8'
        });
      }

      // Station 1: Infeed Tray / Cell Feeder (X around -115)
      this.pushBox(polys, -118, -52, 8, 78, 16, 62, {
        top: '#1d4ed8', front: '#1e3a8a', side: '#172554', stroke: '#60a5fa'
      });
      if (partReady) {
        this.pushBox(polys, -118, -40, 8, isBattery ? 34 : 24, isBattery ? 10 : 5, 24, {
          top: '#38bdf8', front: '#0284c7', side: '#0369a1', stroke: '#e0f2fe'
        });
      }

      // Station 2: Upward Align Vision / Cell Scanner (X around -5)
      this.pushBox(polys, -8, -50, 8, 46, 20, 46, {
        top: visionTrig ? '#c084fc' : '#581c87',
        front: '#3b0764',
        side: '#2e1065',
        stroke: '#a855f7'
      });

      // Station 3: Bond Stage / Module Assembly Pallet (X around +126)
      this.pushBox(polys, 126, -52, 8, 88, 16, 68, {
        top: '#15803d', front: '#14532d', side: '#052e16', stroke: '#4ade80'
      });

      // Animated Pneumatic Clamp Jaws (Cyl_StageClamp)
      const jawOffset = 54 - clamp.strokeRatio * 12;
      this.pushBox(polys, 126 - jawOffset, -41, 8, 12, 14, 48, {
        top: '#fb923c', front: '#ea580c', side: '#c2410c', stroke: '#fed7aa'
      });
      this.pushBox(polys, 126 + jawOffset, -41, 8, 12, 14, 48, {
        top: '#fb923c', front: '#ea580c', side: '#c2410c', stroke: '#fed7aa'
      });

      if (stageBonded) {
        this.pushBox(polys, 126, -40, 8, isBattery ? 36 : 26, isBattery ? 10 : 5, 26, {
          top: '#4ade80', front: '#16a34a', side: '#15803d', stroke: '#dcfce7'
        });
      }

      // Moving X-Carriage + Z-Spindle + Theta Chuck + Vacuum Nozzle
      const worldHeadX = -175 + (Math.max(-15, Math.min(420, axX.actualPos)) / 360) * 301;
      const zDrop = (Math.max(-2, Math.min(60, axZ.actualPos)) / 48) * 76;

      // X-Carriage Saddle
      this.pushBox(polys, worldHeadX, 66, 8, 46, 26, 44, {
        top: '#38bdf8', front: '#0284c7', side: '#0369a1', stroke: '#bae6fd'
      });

      // Z-Spindle Column
      const spindleLen = 36 + zDrop;
      this.pushBox(polys, worldHeadX, 53 - spindleLen * 0.5, 8, 14, spindleLen, 14, {
        top: '#94a3b8', front: '#64748b', side: '#475569', stroke: '#cbd5e1'
      });

      // Rotating Theta Block + Vacuum Pad
      const tipY = 53 - spindleLen - 5;
      this.pushBox(polys, worldHeadX, tipY, 8, 28, 9, 28, {
        top: vac.isVacSensor ? '#4ade80' : '#e2e8f0',
        bottom: vac.isVacSensor ? '#22c55e' : '#cbd5e1',
        front: vac.isVacSensor ? '#16a34a' : '#94a3b8',
        side: vac.isVacSensor ? '#15803d' : '#64748b',
        stroke: '#ffffff'
      }, axT.actualPos * 4);

      if (vac.isVacSensor) {
        this.pushBox(polys, worldHeadX, tipY - 8, 8, isBattery ? 34 : 24, isBattery ? 9 : 5, 24, {
          top: '#38bdf8', bottom: '#7dd3fc', front: '#0ea5e9', side: '#0284c7', stroke: '#ffffff'
        }, axT.actualPos * 4);
      }

      // Backface cull & sort all 3D polygons back-to-front (true camera depth)
      const projectedPolys = [];
      for (const p of polys) {
        const pts = p.verts.map(v => this.project(v[0], v[1], v[2], w, h, m));
        if (pts.every(pt => pt.behind)) continue;
        if (p.cullBackface) {
          const cross =
            (pts[1].sx - pts[0].sx) * (pts[2].sy - pts[0].sy) -
            (pts[1].sy - pts[0].sy) * (pts[2].sx - pts[0].sx);
          if (cross >= 0) continue;
        }
        const avgDepth = pts.reduce((acc, q) => acc + q.depth, 0) / pts.length;
        projectedPolys.push({ pts, avgDepth, fill: p.fill, stroke: p.stroke });
      }
      projectedPolys.sort((a, b) => b.avgDepth - a.avgDepth);

      for (const poly of projectedPolys) {
        ctx.beginPath();
        ctx.moveTo(poly.pts[0].sx, poly.pts[0].sy);
        for (let i = 1; i < poly.pts.length; i++) {
          ctx.lineTo(poly.pts[i].sx, poly.pts[i].sy);
        }
        ctx.closePath();
        ctx.fillStyle = poly.fill;
        ctx.fill();
        ctx.strokeStyle = poly.stroke;
        ctx.lineWidth = 0.9;
        ctx.stroke();
      }

      // Double-sided Translucent Safe-Z Interlock Plane (Z = 5.0mm -> Y around +10)
      const safeY = 10;
      const unsafeZone = axZ.actualPos > 5.0;
      const planeCorners = [
        this.project(-200, safeY, -45, w, h, m),
        this.project(200, safeY, -45, w, h, m),
        this.project(200, safeY, 60, w, h, m),
        this.project(-200, safeY, 60, w, h, m)
      ];
      if (!planeCorners.every(c => c.behind)) {
        ctx.beginPath();
        ctx.moveTo(planeCorners[0].sx, planeCorners[0].sy);
        planeCorners.slice(1).forEach(c => ctx.lineTo(c.sx, c.sy));
        ctx.closePath();
        ctx.fillStyle = unsafeZone ? 'rgba(245, 158, 11, 0.13)' : 'rgba(56, 189, 248, 0.04)';
        ctx.fill();
        ctx.setLineDash([5, 4]);
        ctx.strokeStyle = unsafeZone ? 'rgba(251, 191, 36, 0.85)' : 'rgba(245, 158, 11, 0.45)';
        ctx.lineWidth = 1.2;
        ctx.stroke();
        ctx.setLineDash([]);
      }

      // 3D Station Labels
      const lblFeed = this.project(-118, -66, 52, w, h, m);
      const lblVis = this.project(-8, -66, 52, w, h, m);
      const lblStage = this.project(126, -66, 52, w, h, m);
      ctx.font = '600 10px "Segoe UI", sans-serif';
      ctx.textAlign = 'center';
      if (!lblFeed.behind) {
        ctx.fillStyle = '#93c5fd';
        ctx.fillText(isBattery ? 'Cell Feeder' : 'Wafer Loader', lblFeed.sx, lblFeed.sy);
      }
      if (!lblVis.behind) {
        ctx.fillStyle = '#d8b4fe';
        ctx.fillText(isBattery ? 'QR / Vision' : 'Align Vision', lblVis.sx, lblVis.sy);
      }
      if (!lblStage.behind) {
        ctx.fillStyle = '#86efac';
        ctx.fillText(isBattery ? 'Module Pallet' : 'Bond Stage', lblStage.sx, lblStage.sy);
      }

      // Top-Right Interactive 3D XYZ Orientation Gizmo
      this.drawOrientationGizmo(ctx, w, m);

      // HUD Overlay
      ctx.textAlign = 'left';
      ctx.font = '10.5px Consolas, monospace';
      ctx.fillStyle = '#94a3b8';
      ctx.fillText(`3D FREE ORBIT [${domain}] — Drag: 360° Orbit | R-Drag/Shift: Pan | Wheel: Zoom`, 10, 16);
      ctx.fillStyle = '#38bdf8';
      ctx.fillText(
        `X:${axX.actualPos.toFixed(1)}mm  Z:${axZ.actualPos.toFixed(1)}mm  θ:${axT.actualPos.toFixed(2)}°  Vac:${vac.pressureKpa}kPa`,
        10,
        h - 9
      );

      ctx.restore();
    }
  }

  window.FactoryTwin3D = FactoryTwin3D;
})();
