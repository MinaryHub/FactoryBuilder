// Zero-Dependency 3D Perspective Kinematic Digital Twin Engine (Phase 4 v1.0)
(() => {
  class FactoryTwin3D {
    constructor(canvas) {
      this.canvas = canvas;
      this.ctx = canvas.getContext('2d');
      this.resetCamera();
      this.dragging = false;
      this.lastX = 0;
      this.lastY = 0;
      this.bindEvents();
    }

    resetCamera() {
      this.yaw = -0.58;
      this.pitch = 0.46;
      this.distance = 640;
      this.panX = 0;
      this.panY = 14;
    }

    bindEvents() {
      this.canvas.addEventListener('pointerdown', e => {
        this.dragging = true;
        this.lastX = e.clientX;
        this.lastY = e.clientY;
        this.canvas.setPointerCapture(e.pointerId);
      });

      this.canvas.addEventListener('pointermove', e => {
        if (!this.dragging) return;
        const dx = e.clientX - this.lastX;
        const dy = e.clientY - this.lastY;
        this.lastX = e.clientX;
        this.lastY = e.clientY;
        this.yaw += dx * 0.008;
        this.pitch = Math.max(0.12, Math.min(1.25, this.pitch + dy * 0.007));
      });

      const endDrag = () => { this.dragging = false; };
      this.canvas.addEventListener('pointerup', endDrag);
      this.canvas.addEventListener('pointercancel', endDrag);

      this.canvas.addEventListener('wheel', e => {
        e.preventDefault();
        this.distance = Math.max(360, Math.min(980, this.distance + e.deltaY * 0.35));
      }, { passive: false });
    }

    project(wx, wy, wz, width, height) {
      const cy = Math.cos(this.yaw);
      const sy = Math.sin(this.yaw);
      const cp = Math.cos(this.pitch);
      const sp = Math.sin(this.pitch);

      // Rotate around Y (yaw), then X (pitch)
      const x1 = wx * cy - wz * sy;
      const z1 = wx * sy + wz * cy;
      const y2 = wy * cp - z1 * sp;
      const z2 = wy * sp + z1 * cp + this.distance;

      const fov = 520;
      const scale = fov / Math.max(80, z2);
      return {
        sx: width * 0.5 + x1 * scale + this.panX,
        sy: height * 0.54 - y2 * scale + this.panY,
        depth: z2,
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
        const rx = lx * cr - lz * sr;
        const rz = lx * sr + lz * cr;
        return [cx + rx, cy + ly, cz + rz];
      });

      const faces = [
        { idx: [3, 2, 6, 7], fill: colors.top, stroke: colors.stroke },    // +Y top
        { idx: [0, 1, 5, 4], fill: colors.side, stroke: colors.stroke },   // -Y bottom
        { idx: [4, 5, 6, 7], fill: colors.front, stroke: colors.stroke },  // +Z front
        { idx: [1, 0, 3, 2], fill: colors.front, stroke: colors.stroke },  // -Z back
        { idx: [5, 1, 2, 6], fill: colors.side, stroke: colors.stroke },   // +X right
        { idx: [0, 4, 7, 3], fill: colors.side, stroke: colors.stroke }    // -X left
      ];

      for (const f of faces) {
        polys.push({
          verts: f.idx.map(i => worldVerts[i]),
          fill: f.fill,
          stroke: f.stroke || 'rgba(148,163,184,0.35)'
        });
      }
    }

    render(telemetry, project) {
      if (!this.canvas || !telemetry) return;

      const dpr = window.devicePixelRatio || 1;
      const rect = this.canvas.getBoundingClientRect();
      const w = Math.max(300, Math.floor(rect.width));
      const h = Math.max(180, Math.floor(rect.height));
      if (this.canvas.width !== Math.floor(w * dpr) || this.canvas.height !== Math.floor(h * dpr)) {
        this.canvas.width = Math.floor(w * dpr);
        this.canvas.height = Math.floor(h * dpr);
      }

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
        const p1 = this.project(gx, floorY, -130, w, h);
        const p2 = this.project(gx, floorY, 130, w, h);
        ctx.beginPath(); ctx.moveTo(p1.sx, p1.sy); ctx.lineTo(p2.sx, p2.sy); ctx.stroke();
      }
      for (let gz = -120; gz <= 120; gz += 40) {
        const p1 = this.project(-240, floorY, gz, w, h);
        const p2 = this.project(240, floorY, gz, w, h);
        ctx.beginPath(); ctx.moveTo(p1.sx, p1.sy); ctx.lineTo(p2.sx, p2.sy); ctx.stroke();
      }

      const polys = [];

      // Machine Base Plate
      this.pushBox(polys, 0, -68, 0, 440, 8, 190, {
        top: '#162033', front: '#0f172a', side: '#0b1120', stroke: '#334155'
      });

      // Overhead Gantry Columns & Linear X-Beam
      this.pushBox(polys, -205, 5, -55, 18, 146, 22, {
        top: '#334155', front: '#1e293b', side: '#151e2e', stroke: '#475569'
      });
      this.pushBox(polys, 205, 5, -55, 18, 146, 22, {
        top: '#334155', front: '#1e293b', side: '#151e2e', stroke: '#475569'
      });
      this.pushBox(polys, 0, 74, -25, 430, 16, 82, {
        top: '#26354d', front: '#1e293b', side: '#172133', stroke: '#64748b'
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
        this.pushBox(polys, -118, -40, 8, isBattery ? 34 : 24, isBattery ? 10 : 5, isBattery ? 24 : 24, {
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
      // Map Axis_X (0..380mm) -> World X (-175..+145)
      const worldHeadX = -175 + (Math.max(-15, Math.min(420, axX.actualPos)) / 360) * 301;
      // Map Axis_Z (0..50mm) -> downward drop (0..78 units)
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
        front: vac.isVacSensor ? '#16a34a' : '#94a3b8',
        side: vac.isVacSensor ? '#15803d' : '#64748b',
        stroke: '#ffffff'
      }, axT.actualPos * 4);

      if (vac.isVacSensor) {
        this.pushBox(polys, worldHeadX, tipY - 8, 8, isBattery ? 34 : 24, isBattery ? 9 : 5, 24, {
          top: '#38bdf8', front: '#0ea5e9', side: '#0284c7', stroke: '#ffffff'
        }, axT.actualPos * 4);
      }

      // Sort all 3D polygons back-to-front (Painter's Algorithm)
      const projectedPolys = polys.map(p => {
        const pts = p.verts.map(v => this.project(v[0], v[1], v[2], w, h));
        const avgDepth = pts.reduce((acc, q) => acc + q.depth, 0) / pts.length;
        return { pts, avgDepth, fill: p.fill, stroke: p.stroke };
      });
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

      // Translucent Safe-Z Interlock Plane (Z = 5.0mm -> Y around +5)
      const safeY = 10;
      const unsafeZone = axZ.actualPos > 5.0;
      const planeCorners = [
        this.project(-200, safeY, -45, w, h),
        this.project(200, safeY, -45, w, h),
        this.project(200, safeY, 60, w, h),
        this.project(-200, safeY, 60, w, h)
      ];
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

      // 3D Station Labels
      const lblFeed = this.project(-118, -66, 52, w, h);
      const lblVis = this.project(-8, -66, 52, w, h);
      const lblStage = this.project(126, -66, 52, w, h);
      ctx.font = '600 10px "Segoe UI", sans-serif';
      ctx.textAlign = 'center';
      ctx.fillStyle = '#93c5fd';
      ctx.fillText(isBattery ? 'Cell Feeder' : 'Wafer Loader', lblFeed.sx, lblFeed.sy);
      ctx.fillStyle = '#d8b4fe';
      ctx.fillText(isBattery ? 'QR / Vision' : 'Align Vision', lblVis.sx, lblVis.sy);
      ctx.fillStyle = '#86efac';
      ctx.fillText(isBattery ? 'Module Pallet' : 'Bond Stage', lblStage.sx, lblStage.sy);

      // HUD Overlay
      ctx.textAlign = 'left';
      ctx.font = '10.5px Consolas, monospace';
      ctx.fillStyle = '#94a3b8';
      ctx.fillText(`3D KINEMATIC TWIN [${domain}] — Drag: Orbit | Wheel: Zoom`, 10, 16);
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
