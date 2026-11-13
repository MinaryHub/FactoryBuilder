// FactoryLayoutBuilder — Hardware WebGL Z-Buffered 3D + 2D Vector CAD Overlay & Turntable Navigation Engine
(function () {
  class LayoutCadRenderer3D {
    constructor(canvas2d, callbacks = {}) {
      this.canvas = canvas2d;
      this.ctx = canvas2d.getContext('2d');
      this.glCanvas = document.getElementById('layoutGlCanvas');
      this.callbacks = callbacks;

      // Multi-viewport layout: 'single' | 'split2' | 'split3'
      this.viewLayout = 'single';

      // Navigation ergonomics: in 3D view, left-drag orbits safely unless on gizmo or body-drag toggle is ON
      this.allow3DBodyDrag = false;
      this.spaceKeyDown = false;

      // Per-pane independent right-handed Turntable CAD camera state
      // Coordinate convention: +X Right, +Y Up (Height), +Z Toward Front Viewer
      this.panes = {
        main: {
          id: 'main',
          title: '3D ORBIT (등각/자유회전)',
          target: { x: 215, y: 24, z: 0 },
          azimuth: 0.56,     // ~32 deg front-right
          elevation: 0.48,   // ~27.5 deg above horizon
          distance: 660,     // mm eye distance in perspective
          orthoZoom: 0.96,
          orthoMode: false,
          planeMode: 'xz'
        },
        top: {
          id: 'top',
          title: 'TOP 평면도 (X-Z)',
          target: { x: 215, y: 10, z: 0 },
          azimuth: 0,
          elevation: Math.PI * 0.5,
          distance: 1600,
          orthoZoom: 0.88,
          orthoMode: true,
          planeMode: 'xz'
        },
        front: {
          id: 'front',
          title: 'FRONT 정면도 (X-Y)',
          target: { x: 215, y: 38, z: 0 },
          azimuth: 0,
          elevation: 0,
          distance: 1600,
          orthoZoom: 0.92,
          orthoMode: true,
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

      // Selection
      this.selected = null; // { type: 'node' | 'sensor', id: string }
      this.multiSelectedNodeIds = new Set();

      // Ghost Placement Preview
      this.ghostSpec = null;
      this.activeSnapGuides = [];

      // Per-frame caches
      this.paneRects = [];
      this.gizmoHandles = [];

      // Pointer / Drag state
      this.dragMode = null; // 'orbit' | 'pan' | 'gizmoAxis' | 'scaleGrip' | 'planarBody'
      this.activePaneId = 'main';
      this.activeGizmoAxis = null;
      this.gizmoAccumMm = 0;
      this.planarStartHit = null;
      this.planarLastSnapped = null;
      this.dragDidMutate = false;
      this.pointerMoved = false;
      this.downX = 0;
      this.downY = 0;
      this.lastX = 0;
      this.lastY = 0;

      // Scene data
      this.layout = null;
      this.frame = null;
      this.catalog = null;
      this.telemetry = null;

      this.glState = this.initWebGL();
      this.bindEvents();
    }

    // ==================== WebGL Hardware Depth-Buffered 3D Setup ====================
    initWebGL() {
      if (!this.glCanvas) return null;
      const gl = this.glCanvas.getContext('webgl', {
        alpha: false,
        depth: true,
        antialias: true,
        preserveDrawingBuffer: false
      });
      if (!gl) return null;

      const vsSrc = `
        attribute vec3 aPos;
        attribute vec3 aNorm;
        uniform mat4 uViewProj;
        uniform mat4 uModel;
        varying vec3 vWorldNorm;
        void main() {
          vec4 wp = uModel * vec4(aPos, 1.0);
          vWorldNorm = mat3(uModel) * aNorm;
          gl_Position = uViewProj * wp;
        }
      `;

      const fsSrc = `
        precision mediump float;
        varying vec3 vWorldNorm;
        uniform vec4 uColor;
        uniform float uLightMode;
        void main() {
          if (uLightMode < 0.5) {
            gl_FragColor = uColor;
            return;
          }
          vec3 n = normalize(vWorldNorm);
          vec3 sun1 = normalize(vec3(0.45, 0.82, 0.52));
          vec3 sun2 = normalize(vec3(-0.55, 0.35, -0.45));
          float d1 = max(dot(n, sun1), 0.0);
          float d2 = max(dot(n, sun2), 0.0);
          float hemi = 0.52 + 0.14 * n.y;
          float shade = clamp(hemi + 0.42 * d1 + 0.14 * d2, 0.32, 1.22);
          gl_FragColor = vec4(clamp(uColor.rgb * shade, 0.0, 1.0), uColor.a);
        }
      `;

      const compile = (type, src) => {
        const sh = gl.createShader(type);
        gl.shaderSource(sh, src);
        gl.compileShader(sh);
        if (!gl.getShaderParameter(sh, gl.COMPILE_STATUS)) {
          gl.deleteShader(sh);
          return null;
        }
        return sh;
      };

      const vs = compile(gl.VERTEX_SHADER, vsSrc);
      const fs = compile(gl.FRAGMENT_SHADER, fsSrc);
      if (!vs || !fs) return null;

      const prog = gl.createProgram();
      gl.attachShader(prog, vs);
      gl.attachShader(prog, fs);
      gl.linkProgram(prog);
      if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) return null;

      // Unit cube [-0.5 .. +0.5]^3 (36 vertices: x,y,z, nx,ny,nz)
      const p = 0.5;
      const cubeVerts = new Float32Array([
        // Top (+Y)
        -p, p,-p, 0,1,0,  -p, p, p, 0,1,0,   p, p, p, 0,1,0,
        -p, p,-p, 0,1,0,   p, p, p, 0,1,0,   p, p,-p, 0,1,0,
        // Bottom (-Y)
        -p,-p,-p, 0,-1,0,  p,-p,-p, 0,-1,0,  p,-p, p, 0,-1,0,
        -p,-p,-p, 0,-1,0,  p,-p, p, 0,-1,0, -p,-p, p, 0,-1,0,
        // Front (+Z)
        -p,-p, p, 0,0,1,   p,-p, p, 0,0,1,   p, p, p, 0,0,1,
        -p,-p, p, 0,0,1,   p, p, p, 0,0,1,  -p, p, p, 0,0,1,
        // Back (-Z)
         p,-p,-p, 0,0,-1, -p,-p,-p, 0,0,-1, -p, p,-p, 0,0,-1,
         p,-p,-p, 0,0,-1, -p, p,-p, 0,0,-1,  p, p,-p, 0,0,-1,
        // Right (+X)
         p,-p, p, 1,0,0,   p,-p,-p, 1,0,0,   p, p,-p, 1,0,0,
         p,-p, p, 1,0,0,   p, p,-p, 1,0,0,   p, p, p, 1,0,0,
        // Left (-X)
        -p,-p,-p,-1,0,0,  -p,-p, p,-1,0,0,  -p, p, p,-1,0,0,
        -p,-p,-p,-1,0,0,  -p, p, p,-1,0,0,  -p, p,-p,-1,0,0
      ]);
      const cubeVbo = gl.createBuffer();
      gl.bindBuffer(gl.ARRAY_BUFFER, cubeVbo);
      gl.bufferData(gl.ARRAY_BUFFER, cubeVerts, gl.STATIC_DRAW);

      // 12 edges of unit cube (24 vertices: x,y,z, 0,1,0)
      const edgeCoords = [
        [-p,-p,-p],[ p,-p,-p], [ p,-p,-p],[ p,-p, p], [ p,-p, p],[-p,-p, p], [-p,-p, p],[-p,-p,-p],
        [-p, p,-p],[ p, p,-p], [ p, p,-p],[ p, p, p], [ p, p, p],[-p, p, p], [-p, p, p],[-p, p,-p],
        [-p,-p,-p],[-p, p,-p], [ p,-p,-p],[ p, p,-p], [ p,-p, p],[ p, p, p], [-p,-p, p],[-p, p, p]
      ];
      const edgeData = new Float32Array(edgeCoords.length * 6);
      edgeCoords.forEach((c, i) => {
        edgeData[i * 6] = c[0]; edgeData[i * 6 + 1] = c[1]; edgeData[i * 6 + 2] = c[2];
        edgeData[i * 6 + 4] = 1;
      });
      const edgeVbo = gl.createBuffer();
      gl.bindBuffer(gl.ARRAY_BUFFER, edgeVbo);
      gl.bufferData(gl.ARRAY_BUFFER, edgeData, gl.STATIC_DRAW);

      const dynLineVbo = gl.createBuffer();

      return {
        gl,
        prog,
        aPos: gl.getAttribLocation(prog, 'aPos'),
        aNorm: gl.getAttribLocation(prog, 'aNorm'),
        uViewProj: gl.getUniformLocation(prog, 'uViewProj'),
        uModel: gl.getUniformLocation(prog, 'uModel'),
        uColor: gl.getUniformLocation(prog, 'uColor'),
        uLightMode: gl.getUniformLocation(prog, 'uLightMode'),
        cubeVbo,
        edgeVbo,
        dynLineVbo,
        identityMat: new Float32Array([1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1])
      };
    }

    hexToRgb01(hex) {
      const clean = (hex || '#334155').replace('#', '');
      const num = parseInt(clean.length === 6 ? clean : '334155', 16);
      return [
        ((num >> 16) & 255) / 255,
        ((num >> 8) & 255) / 255,
        (num & 255) / 255
      ];
    }

    buildBoxModelMatrix(cx, cy, cz, sx, sy, sz, yawDeg = 0) {
      const rad = ((yawDeg || 0) * Math.PI) / 180.0;
      const c = Math.cos(rad), s = Math.sin(rad);
      // Column-major: T(cx,cy,cz) * Ry_lh_match(yaw) * S(sx,sy,sz)
      // Matches world formula: wx = cx + lx*cos - lz*sin, wy = cy + ly, wz = cz + lx*sin + lz*cos
      return new Float32Array([
         sx * c,   0,  sx * s,  0,
         0,       sy,  0,       0,
        -sz * s,   0,  sz * c,  0,
         cx,      cy,  cz,      1
      ]);
    }

    // ==================== Right-Handed Analytical Turntable Camera ====================
    getCameraBasis(pane) {
      const ca = Math.cos(pane.azimuth), sa = Math.sin(pane.azimuth);
      const ce = Math.cos(pane.elevation), se = Math.sin(pane.elevation);
      const right = { x: ca,       y: 0,  z: -sa };
      const up    = { x: -sa * se, y: ce, z: -ca * se };
      const back  = { x: sa * ce,  y: se, z: ca * ce }; // Target -> Eye unit vector
      const dist  = pane.orthoMode ? 2200 : pane.distance;
      const eye   = {
        x: pane.target.x + back.x * dist,
        y: pane.target.y + back.y * dist,
        z: pane.target.z + back.z * dist
      };
      return { right, up, back, eye, dist };
    }

    multiplyMat4(a, b) {
      const out = new Float32Array(16);
      for (let col = 0; col < 4; col++) {
        const b0 = b[col * 4], b1 = b[col * 4 + 1], b2 = b[col * 4 + 2], b3 = b[col * 4 + 3];
        out[col * 4]     = a[0] * b0 + a[4] * b1 + a[8]  * b2 + a[12] * b3;
        out[col * 4 + 1] = a[1] * b0 + a[5] * b1 + a[9]  * b2 + a[13] * b3;
        out[col * 4 + 2] = a[2] * b0 + a[6] * b1 + a[10] * b2 + a[14] * b3;
        out[col * 4 + 3] = a[3] * b0 + a[7] * b1 + a[11] * b2 + a[15] * b3;
      }
      return out;
    }

    buildPaneMatrices(pane) {
      const basis = this.getCameraBasis(pane);
      const { right, up, back, eye } = basis;

      const tx = -(right.x * eye.x + right.y * eye.y + right.z * eye.z);
      const ty = -(up.x * eye.x + up.y * eye.y + up.z * eye.z);
      const tz = -(back.x * eye.x + back.y * eye.y + back.z * eye.z);

      const view = new Float32Array([
        right.x, up.x, back.x, 0,
        right.y, up.y, back.y, 0,
        right.z, up.z, back.z, 0,
        tx,      ty,   tz,     1
      ]);

      const proj = new Float32Array(16);
      const w = Math.max(1, pane.w), h = Math.max(1, pane.h);
      const aspect = w / h;
      let focalPx = 500;
      let near = 12.0;

      if (pane.orthoMode) {
        const pxPerMm = 1.12 * pane.orthoZoom;
        const halfW = (w * 0.5) / pxPerMm;
        const halfH = (h * 0.5) / pxPerMm;
        near = 10.0;
        const far = 9000.0;
        proj[0] = 1.0 / halfW;
        proj[5] = 1.0 / halfH;
        proj[10] = -2.0 / (far - near);
        proj[14] = -(far + near) / (far - near);
        proj[15] = 1.0;
        focalPx = pxPerMm;
      } else {
        const fovY = (38.0 * Math.PI) / 180.0;
        const f = 1.0 / Math.tan(fovY * 0.5);
        near = 12.0;
        const far = 14000.0;
        const nf = 1.0 / (near - far);
        proj[0] = f / aspect;
        proj[5] = f;
        proj[10] = (far + near) * nf;
        proj[11] = -1.0;
        proj[14] = (2.0 * far * near) * nf;
        focalPx = (h * 0.5) * f;
      }

      const viewProj = this.multiplyMat4(proj, view);
      return { basis, view, proj, viewProj, focalPx, near };
    }

    projectInPane(wx, wy, wz, pane, vp) {
      const cx = vp[0] * wx + vp[4] * wy + vp[8]  * wz + vp[12];
      const cy = vp[1] * wx + vp[5] * wy + vp[9]  * wz + vp[13];
      const cz = vp[2] * wx + vp[6] * wy + vp[10] * wz + vp[14];
      const cw = vp[3] * wx + vp[7] * wy + vp[11] * wz + vp[15];

      if (cw <= 0.001 || cz < -cw) {
        return { sx: 0, sy: 0, depth: cw, behind: true };
      }
      const invW = 1.0 / cw;
      const ndcX = cx * invW;
      const ndcY = cy * invW;
      return {
        sx: pane.x + (ndcX * 0.5 + 0.5) * pane.w,
        sy: pane.y + (0.5 - ndcY * 0.5) * pane.h,
        depth: pane.orthoMode ? (cz * invW) : cw,
        behind: false
      };
    }

    projectSegmentClipped(ax, ay, az, bx, by, bz, pane, mats) {
      const { basis, viewProj, near } = mats;
      const { eye, back } = basis;
      // Signed distance in front of eye along forward (-back)
      const da = -((ax - eye.x) * back.x + (ay - eye.y) * back.y + (az - eye.z) * back.z);
      const db = -((bx - eye.x) * back.x + (by - eye.y) * back.y + (bz - eye.z) * back.z);

      if (da < near && db < near) return null;

      let p1x = ax, p1y = ay, p1z = az;
      let p2x = bx, p2y = by, p2z = bz;

      if (da < near) {
        const t = (near - da) / ((db - da) || 1e-6);
        p1x = ax + (bx - ax) * t;
        p1y = ay + (by - ay) * t;
        p1z = az + (bz - az) * t;
      } else if (db < near) {
        const t = (near - db) / ((da - db) || 1e-6);
        p2x = bx + (ax - bx) * t;
        p2y = by + (ay - by) * t;
        p2z = bz + (az - bz) * t;
      }

      const s1 = this.projectInPane(p1x, p1y, p1z, pane, viewProj);
      const s2 = this.projectInPane(p2x, p2y, p2z, pane, viewProj);
      if (s1.behind || s2.behind) return null;
      return { x1: s1.sx, y1: s1.sy, x2: s2.sx, y2: s2.sy };
    }

    // ==================== Exact Unproject Ray & 3D Ray-OBB Hit Testing ====================
    unprojectRay(mx, my, pane) {
      const mats = this.buildPaneMatrices(pane);
      const { right, up, back, eye } = mats.basis;

      const px = mx - (pane.x + pane.w * 0.5);
      const py = (pane.y + pane.h * 0.5) - my; // +Y up

      if (pane.orthoMode) {
        const pxPerMm = mats.focalPx; // 1.12 * orthoZoom
        const u = px / pxPerMm;
        const v = py / pxPerMm;
        return {
          ox: eye.x + right.x * u + up.x * v,
          oy: eye.y + right.y * u + up.y * v,
          oz: eye.z + right.z * u + up.z * v,
          dx: -back.x,
          dy: -back.y,
          dz: -back.z
        };
      }

      const nx = px / mats.focalPx;
      const ny = py / mats.focalPx;
      const rdx = -back.x + right.x * nx + up.x * ny;
      const rdy = -back.y + right.y * nx + up.y * ny;
      const rdz = -back.z + right.z * nx + up.z * ny;
      const len = Math.hypot(rdx, rdy, rdz) || 1;
      return {
        ox: eye.x,
        oy: eye.y,
        oz: eye.z,
        dx: rdx / len,
        dy: rdy / len,
        dz: rdz / len
      };
    }

    rayIntersectOBB(ray, cx, cy, cz, sx, sy, sz, yawDeg = 0) {
      const rad = -((yawDeg || 0) * Math.PI) / 180.0;
      const c = Math.cos(rad), s = Math.sin(rad);

      const relX = ray.ox - cx, relY = ray.oy - cy, relZ = ray.oz - cz;
      const lox = relX * c - relZ * s;
      const loy = relY;
      const loz = relX * s + relZ * c;

      const ldx = ray.dx * c - ray.dz * s;
      const ldy = ray.dy;
      const ldz = ray.dx * s + ray.dz * c;

      const hx = sx * 0.5, hy = sy * 0.5, hz = sz * 0.5;
      let tMin = -Infinity, tMax = Infinity;

      const slabs = [
        [lox, ldx, hx],
        [loy, ldy, hy],
        [loz, ldz, hz]
      ];
      for (const [o, d, h] of slabs) {
        if (Math.abs(d) < 1e-6) {
          if (o < -h || o > h) return null;
        } else {
          let t1 = (-h - o) / d;
          let t2 = (h - o) / d;
          if (t1 > t2) { const tmp = t1; t1 = t2; t2 = tmp; }
          if (t1 > tMin) tMin = t1;
          if (t2 < tMax) tMax = t2;
          if (tMin > tMax) return null;
        }
      }
      if (tMax < 0) return null;
      return tMin >= 0 ? tMin : tMax;
    }

    findHitObject(mx, my, pane) {
      const ray = this.unprojectRay(mx, my, pane);
      let bestHit = null;
      let bestT = Infinity;
      let baseFrameHit = null;
      let baseFrameT = Infinity;

      if (this.frame?.nodes) {
        for (const n of this.frame.nodes) {
          if (n.collisionRole === 'ClampJaw' && n.symmetricJawCurrentSpanMm > 0.01) {
            const rad = ((n.yawDeg || 0) * Math.PI) / 180.0;
            const ox = Math.cos(rad) * n.symmetricJawCurrentSpanMm;
            const oz = Math.sin(rad) * n.symmetricJawCurrentSpanMm;
            for (const sgn of [-1, 1]) {
              const t = this.rayIntersectOBB(
                ray,
                n.worldCenterMm.x + sgn * ox, n.worldCenterMm.y, n.worldCenterMm.z + sgn * oz,
                n.sizeMm.x, n.sizeMm.y, n.sizeMm.z, n.yawDeg
              );
              if (t !== null && t < bestT) {
                bestT = t;
                bestHit = { type: 'node', id: n.id };
              }
            }
            continue;
          }

          const t = this.rayIntersectOBB(
            ray,
            n.worldCenterMm.x, n.worldCenterMm.y, n.worldCenterMm.z,
            n.sizeMm.x, n.sizeMm.y, n.sizeMm.z, n.yawDeg
          );
          if (t !== null) {
            // Prefer stations/axes/parts over BaseFrame so clicking never gets swallowed by the table
            if (n.kind === 'BaseFrame') {
              if (t < baseFrameT) { baseFrameT = t; baseFrameHit = { type: 'node', id: n.id }; }
            } else if (t < bestT) {
              bestT = t;
              bestHit = { type: 'node', id: n.id };
            }
          }
        }
      }

      if (this.showSensors && this.layout?.sensors) {
        for (const s of this.layout.sensors) {
          if (!s.enabled) continue;
          const liveS = this.frame?.sensors?.find(x => x.sensorId === s.id);
          const wc = liveS?.worldCenterMm || s.centerMm;
          const syaw = liveS?.yawDeg || 0;
          const t = this.rayIntersectOBB(ray, wc.x, wc.y, wc.z, s.sizeMm.x, s.sizeMm.y, s.sizeMm.z, syaw);
          if (t !== null && t < bestT) {
            bestT = t;
            bestHit = { type: 'sensor', id: s.id };
          }
        }
      }

      return bestHit || baseFrameHit;
    }

    rayIntersectPlane(mx, my, pane, planeMode, refPoint) {
      const ray = this.unprojectRay(mx, my, pane);
      if (planeMode === 'xy') {
        if (Math.abs(ray.dz) < 0.025) return null;
        const t = (refPoint.z - ray.oz) / ray.dz;
        if (t < 0) return null;
        return { x: ray.ox + ray.dx * t, y: ray.oy + ray.dy * t, z: refPoint.z };
      }
      if (planeMode === 'zy') {
        if (Math.abs(ray.dx) < 0.025) return null;
        const t = (refPoint.x - ray.ox) / ray.dx;
        if (t < 0) return null;
        return { x: refPoint.x, y: ray.oy + ray.dy * t, z: ray.oz + ray.dz * t };
      }
      // Horizontal XZ plane at y = refPoint.y
      if (Math.abs(ray.dy) < 0.025) return null;
      const t = (refPoint.y - ray.oy) / ray.dy;
      if (t < 0) return null;
      return { x: ray.ox + ray.dx * t, y: refPoint.y, z: ray.oz + ray.dz * t };
    }

    // ==================== Camera Presets, Fit-All & Zoom-to-Cursor ====================
    setSplitLayout(mode) {
      this.viewLayout = mode || 'single';
      this.render();
    }

    setViewPreset(preset) {
      const p = this.panes.main;
      if (preset === 'top') {
        p.azimuth = 0;
        p.elevation = Math.PI * 0.5;
        p.orthoMode = true;
        p.planeMode = 'xz';
        p.title = 'TOP 평면도 (X-Z)';
      } else if (preset === 'front') {
        p.azimuth = 0;
        p.elevation = 0;
        p.orthoMode = true;
        p.planeMode = 'xy';
        p.title = 'FRONT 정면도 (X-Y)';
      } else if (preset === 'side') {
        p.azimuth = Math.PI * 0.5;
        p.elevation = 0;
        p.orthoMode = true;
        p.planeMode = 'zy';
        p.title = 'SIDE 우측면도 (Z-Y)';
      } else {
        p.azimuth = 0.56;
        p.elevation = 0.48;
        p.orthoMode = false;
        p.planeMode = 'xz';
        p.title = '3D ORBIT (등각/자유회전)';
      }
      this.render();
    }

    toggleMainProjection() {
      const p = this.panes.main;
      p.orthoMode = !p.orthoMode;
      this.render();
      return p.orthoMode;
    }

    fitAll() {
      let minX = 0, maxX = 430, minY = -16, maxY = 120, minZ = -140, maxZ = 140;
      const nodes = this.frame?.nodes || [];
      if (nodes.length > 0) {
        minX = Infinity; maxX = -Infinity;
        minY = Infinity; maxY = -Infinity;
        minZ = Infinity; maxZ = -Infinity;
        for (const n of nodes) {
          const hx = n.sizeMm.x * 0.5, hy = n.sizeMm.y * 0.5, hz = n.sizeMm.z * 0.5;
          minX = Math.min(minX, n.worldCenterMm.x - hx);
          maxX = Math.max(maxX, n.worldCenterMm.x + hx);
          minY = Math.min(minY, n.worldCenterMm.y - hy);
          maxY = Math.max(maxY, n.worldCenterMm.y + hy);
          minZ = Math.min(minZ, n.worldCenterMm.z - hz);
          maxZ = Math.max(maxZ, n.worldCenterMm.z + hz);
        }
      }

      const cx = (minX + maxX) * 0.5;
      const cy = (minY + maxY) * 0.5;
      const cz = (minZ + maxZ) * 0.5;
      const span = Math.max(180, maxX - minX, maxZ - minZ, (maxY - minY) * 1.6);

      this.panes.main.target = { x: cx, y: cy, z: cz };
      this.panes.main.distance = Math.max(260, Math.min(2800, span * 1.32));
      this.panes.main.orthoZoom = Math.max(0.28, Math.min(3.5, 480 / span));

      this.panes.top.target = { x: cx, y: 0, z: cz };
      this.panes.top.orthoZoom = Math.max(0.28, Math.min(3.5, 430 / span));

      this.panes.front.target = { x: cx, y: cy, z: cz };
      this.panes.front.orthoZoom = Math.max(0.28, Math.min(3.5, 430 / span));

      this.render();
    }

    focusOnSelection() {
      const c = this.getSelectedWorldCenter();
      if (!c) {
        this.fitAll();
        return;
      }
      for (const k of Object.keys(this.panes)) {
        this.panes[k].target = { x: c.x, y: c.y, z: c.z };
      }
      if (!this.panes.main.orthoMode && c.sizeMm) {
        const s = Math.max(c.sizeMm.x, c.sizeMm.y, c.sizeMm.z);
        this.panes.main.distance = Math.max(240, Math.min(950, s * 4.5));
      }
      this.render();
    }

    zoomStep(paneId, factor) {
      const p = this.panes[paneId] || this.panes.main;
      if (p.orthoMode) {
        p.orthoZoom = Math.max(0.18, Math.min(8.5, p.orthoZoom * factor));
      } else {
        p.distance = Math.max(85, Math.min(3800, p.distance / factor));
      }
      this.render();
    }

    zoomAtCursor(mx, my, paneRect, factor) {
      const pState = this.panes[paneRect.id] || this.panes.main;
      const planeMode = paneRect.planeMode || 'xz';
      const refPt = { ...pState.target };
      const before = this.rayIntersectPlane(mx, my, paneRect, planeMode, refPt);

      if (pState.orthoMode) {
        pState.orthoZoom = Math.max(0.18, Math.min(8.5, pState.orthoZoom * factor));
      } else {
        pState.distance = Math.max(85, Math.min(3800, pState.distance / factor));
      }

      // Sync temporary paneRect state to compute post-zoom intersection
      const updatedRect = { ...paneRect, distance: pState.distance, orthoZoom: pState.orthoZoom };
      const after = before ? this.rayIntersectPlane(mx, my, updatedRect, planeMode, refPt) : null;
      if (before && after) {
        const maxShift = 250;
        const sx = Math.max(-maxShift, Math.min(maxShift, before.x - after.x));
        const sy = Math.max(-maxShift, Math.min(maxShift, before.y - after.y));
        const sz = Math.max(-maxShift, Math.min(maxShift, before.z - after.z));
        pState.target.x += sx;
        pState.target.y += sy;
        pState.target.z += sz;
      }
      this.render();
    }

    panPaneByPixels(paneId, dxPx, dyPx, paneRect) {
      const pState = this.panes[paneId] || this.panes.main;
      const mats = this.buildPaneMatrices({ ...paneRect, ...pState });
      const { right, up } = mats.basis;
      const mmPerPx = pState.orthoMode
        ? 1.0 / mats.focalPx
        : pState.distance / mats.focalPx;

      pState.target.x += (-dxPx * right.x + dyPx * up.x) * mmPerPx;
      pState.target.y += (-dxPx * right.y + dyPx * up.y) * mmPerPx;
      pState.target.z += (-dxPx * right.z + dyPx * up.z) * mmPerPx;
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

      if ((ghostKind === 'Station' || ghostKind === 'Conveyor') && hostNode && hostNode.kind !== 'RotaryAxis') {
        return { surfaceY: 0, hostNode: null };
      }

      return { surfaceY: topY, hostNode };
    }

    // ==================== Mouse & Keyboard Navigation Events ====================
    bindEvents() {
      this.canvas.addEventListener('contextmenu', e => e.preventDefault());

      window.addEventListener('keydown', e => {
        if (e.code === 'Space' && !['INPUT', 'SELECT', 'TEXTAREA'].includes(document.activeElement?.tagName)) {
          this.spaceKeyDown = true;
          this.canvas.classList.add('pan-cursor');
        }
      });
      window.addEventListener('keyup', e => {
        if (e.code === 'Space') {
          this.spaceKeyDown = false;
          this.canvas.classList.remove('pan-cursor');
        }
      });

      this.canvas.addEventListener('dblclick', e => {
        const rect = this.canvas.getBoundingClientRect();
        const mx = e.clientX - rect.left;
        const my = e.clientY - rect.top;
        const pane = this.getPaneAt(mx, my);
        if (!pane) return;
        const hit = this.findHitObject(mx, my, pane);
        if (hit && !(hit.type === 'node' && this.layout?.nodes?.find(n => n.id === hit.id)?.kind === 'BaseFrame')) {
          this.selected = hit;
          if (this.callbacks.onSelect) this.callbacks.onSelect(hit, false);
          this.focusOnSelection();
        } else {
          this.fitAll();
        }
      });

      this.canvas.addEventListener('mousedown', e => {
        const rect = this.canvas.getBoundingClientRect();
        const mx = e.clientX - rect.left;
        const my = e.clientY - rect.top;
        this.downX = e.clientX;
        this.downY = e.clientY;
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

        // Left-click in Ghost Placement Mode places the component/macro
        if (this.ghostSpec && e.button === 0 && !this.spaceKeyDown) {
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

        // Dedicated Pan triggers: Right-click (2), Middle-click (1), or Space + Left-click
        if (e.button === 2 || e.button === 1 || this.spaceKeyDown) {
          this.dragMode = 'pan';
          return;
        }

        // 1. Check Gizmo Center Pad (`✥`), Axis Arrows (`+X/+Y/+Z`), and Scale Grips (`■ W/H/D`)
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

        // 2. Direct body drag ONLY when:
        //    (a) dragging an ALREADY-selected object in a 2D Ortho pane (Top/Front/Side), OR
        //    (b) `allow3DBodyDrag` is explicitly enabled and dragging an ALREADY-selected non-BaseFrame object!
        //    Otherwise Left-Drag ALWAYS navigates cleanly (Orbit in 3D, Pan in 2D) and click-release selects!
        if (e.button === 0 && !e.shiftKey && (pane.orthoMode || this.allow3DBodyDrag)) {
          const hitRef = this.findHitObject(mx, my, pane);
          const isAlreadySelected = hitRef && (
            (this.selected && this.selected.type === hitRef.type && this.selected.id === hitRef.id) ||
            (hitRef.type === 'node' && this.multiSelectedNodeIds.has(hitRef.id))
          );
          if (isAlreadySelected) {
            const nodeObj = hitRef.type === 'node' ? this.layout?.nodes?.find(n => n.id === hitRef.id) : null;
            if (!nodeObj || (nodeObj.kind !== 'BaseFrame' && nodeObj.kind !== 'GantryFrame')) {
              this.beginPlanarBodyDrag(mx, my, pane);
              return;
            }
          }
        }

        // 3. Default Left-Drag: Orbit in 3D pane, Pan in 2D Ortho panes!
        this.dragMode = (pane.id === 'main' && !pane.orthoMode) || (pane.id === 'main' && pane.title.includes('ORBIT'))
          ? 'orbit'
          : (pane.orthoMode ? 'pan' : 'orbit');
      });

      window.addEventListener('mousemove', e => {
        const rect = this.canvas.getBoundingClientRect();
        const mx = e.clientX - rect.left;
        const my = e.clientY - rect.top;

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
        if (Math.hypot(e.clientX - this.downX, e.clientY - this.downY) > 4) {
          this.pointerMoved = true;
        }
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

        if (this.dragMode === 'pan' && activePaneRect) {
          this.panPaneByPixels(this.activePaneId, dx, dy, activePaneRect);
        } else if (this.dragMode === 'orbit') {
          const orbitSpeed = 0.0068;
          // Reverse azimuth drag sign smoothly when inverted upside-down (`cos(el) < 0`) so turntable stays natural across 360 deg!
          const upSign = Math.cos(paneState.elevation) >= 0 ? 1 : -1;
          paneState.azimuth -= dx * orbitSpeed * upSign;
          paneState.elevation += dy * orbitSpeed;
          paneState.title = paneState.orthoMode ? '3D ORBIT (직교투영)' : '3D ORBIT (원근투영)';
        }
        this.render();
      });

      window.addEventListener('mouseup', e => {
        // Click without drag selects scene object cleanly!
        if ((this.dragMode === 'orbit' || this.dragMode === 'pan') && !this.pointerMoved && e.button === 0 && !this.spaceKeyDown) {
          const rect = this.canvas.getBoundingClientRect();
          const mx = e.clientX - rect.left;
          const my = e.clientY - rect.top;
          if (mx >= 0 && my >= 0 && mx <= rect.width && my <= rect.height) {
            const pane = this.getPaneAt(mx, my);
            if (pane) {
              const hit = this.findHitObject(mx, my, pane);
              if (hit) {
                this.selected = hit;
                if (this.callbacks.onSelect) this.callbacks.onSelect(hit, e.shiftKey);
              }
            }
          }
        }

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
        const mx = e.clientX - rect.left;
        const my = e.clientY - rect.top;
        const pane = this.getPaneAt(mx, my);
        if (!pane) return;
        const factor = e.deltaY < 0 ? 1.13 : 0.885;
        this.zoomAtCursor(mx, my, pane, factor);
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
      const pState = this.panes[pane.id] || this.panes.main;

      if (altVertical) {
        const mats = this.buildPaneMatrices({ ...pane, ...pState });
        const mmPerPx = pState.orthoMode ? 1.0 / mats.focalPx : pState.distance / mats.focalPx;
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
      const deltaMmRaw = projRatio * (h.refLengthMm || 46.0);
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
      for (const g of this.gizmoHandles) {
        if (g.paneId !== paneId) continue;
        if (g.kind === 'planar') {
          if (Math.abs(mx - g.x2) <= 10 && Math.abs(my - g.y2) <= 10) return g;
        } else if (g.kind === 'scale') {
          if (Math.hypot(mx - g.x2, my - g.y2) <= 9.5) return g;
        }
      }
      for (const g of this.gizmoHandles) {
        if (g.paneId !== paneId || g.kind !== 'axis') continue;
        const dist = this.distPointToSegment(mx, my, g.x1, g.y1, g.x2, g.y2);
        if (dist <= 9) return g;
      }
      return null;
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

    // ==================== Collect 3D Drawables ====================
    collect3DBoxes() {
      const opaque = [];
      const translucent = [];
      const layout = this.layout;
      const frame = this.frame;

      if (frame?.nodes) {
        for (const n of frame.nodes) {
          const isPrimarySel = this.selected?.type === 'node' && this.selected?.id === n.id;
          const isMultiSel = this.multiSelectedNodeIds.has(n.id);
          const isGhostHost = this.ghostSpec?.hostNodeId === n.id;

          let fillHex = n.colorHex || '#334155';
          if (n.isColliding) fillHex = '#dc2626';
          else if (n.kind === 'VacuumTool' && n.isActiveSignal) fillHex = '#16a34a';
          else if (n.kind === 'VisionCamera' && n.isActiveSignal) fillHex = '#a855f7';

          const edgeRgba = n.isColliding
            ? [0.99, 0.94, 0.54, 1.0]
            : isGhostHost
              ? [0.29, 0.87, 0.50, 1.0]
              : isPrimarySel
                ? [0.22, 0.74, 0.97, 1.0]
                : isMultiSel
                  ? [0.75, 0.52, 0.99, 1.0]
                  : [0.58, 0.64, 0.72, 0.65];

          const rgb = this.hexToRgb01(fillHex);

          if (n.collisionRole === 'ClampJaw' && n.symmetricJawCurrentSpanMm > 0.01) {
            const rad = ((n.yawDeg || 0) * Math.PI) / 180.0;
            const ox = Math.cos(rad) * n.symmetricJawCurrentSpanMm;
            const oz = Math.sin(rad) * n.symmetricJawCurrentSpanMm;
            for (const sgn of [-1, 1]) {
              opaque.push({
                cx: n.worldCenterMm.x + sgn * ox,
                cy: n.worldCenterMm.y,
                cz: n.worldCenterMm.z + sgn * oz,
                sx: n.sizeMm.x, sy: n.sizeMm.y, sz: n.sizeMm.z,
                yawDeg: n.yawDeg || 0,
                rgba: [rgb[0], rgb[1], rgb[2], 1.0],
                edgeRgba
              });
            }
          } else {
            opaque.push({
              cx: n.worldCenterMm.x,
              cy: n.worldCenterMm.y,
              cz: n.worldCenterMm.z,
              sx: n.sizeMm.x, sy: n.sizeMm.y, sz: n.sizeMm.z,
              yawDeg: n.yawDeg || 0,
              rgba: [rgb[0], rgb[1], rgb[2], 1.0],
              edgeRgba
            });
          }
        }
      }

      if (frame?.workpiece) {
        const wp = frame.workpiece;
        const wpHex = wp.state === 'DroppedFault' ? '#ef4444'
          : wp.state === 'PickedByTool' ? '#0ea5e9'
          : wp.state === 'PlacedAtTarget' ? '#22c55e'
          : '#38bdf8';
        const rgb = this.hexToRgb01(wpHex);
        opaque.push({
          cx: wp.worldCenterMm.x,
          cy: wp.worldCenterMm.y,
          cz: wp.worldCenterMm.z,
          sx: wp.sizeMm.x, sy: wp.sizeMm.y, sz: wp.sizeMm.z,
          yawDeg: wp.yawDeg || 0,
          rgba: [rgb[0], rgb[1], rgb[2], 1.0],
          edgeRgba: [1.0, 1.0, 1.0, 0.95]
        });
      }

      if (this.showSafety && layout?.safetyZones) {
        for (const sz of layout.safetyZones) {
          if (!sz.enabled) continue;
          const py = sz.safeClearanceYmm || sz.centerMm.y;
          translucent.push({
            cx: sz.centerMm.x,
            cy: py,
            cz: sz.centerMm.z,
            sx: sz.sizeMm.x, sy: 0.4, sz: sz.sizeMm.z,
            yawDeg: 0,
            rgba: [0.96, 0.62, 0.04, 0.08],
            edgeRgba: [0.98, 0.75, 0.14, 0.75],
            unlit: true
          });
        }
      }

      if (this.showSensors && layout?.sensors) {
        for (const s of layout.sensors) {
          if (!s.enabled) continue;
          const liveS = frame?.sensors?.find(x => x.sensorId === s.id);
          const wc = liveS?.worldCenterMm || s.centerMm;
          const syaw = liveS?.yawDeg || 0;
          const trig = liveS?.triggered;
          const isSel = this.selected?.type === 'sensor' && this.selected?.id === s.id;
          translucent.push({
            cx: wc.x, cy: wc.y, cz: wc.z,
            sx: s.sizeMm.x, sy: s.sizeMm.y, sz: s.sizeMm.z,
            yawDeg: syaw,
            rgba: trig ? [0.13, 0.77, 0.37, 0.22] : [0.02, 0.71, 0.83, 0.12],
            edgeRgba: isSel ? [0.99, 0.88, 0.28, 1.0] : (trig ? [0.29, 0.87, 0.50, 0.9] : [0.13, 0.83, 0.93, 0.68]),
            unlit: true
          });
        }
      }

      if (this.ghostSpec?.worldPos) {
        const gp = this.ghostSpec.worldPos;
        const gs = this.ghostSpec.sizeMm || { x: 60, y: 20, z: 60 };
        translucent.push({
          cx: gp.x, cy: gp.y, cz: gp.z,
          sx: gs.x, sy: gs.y, sz: gs.z,
          yawDeg: this.ghostSpec.yawDeg || 0,
          rgba: [0.13, 0.83, 0.93, 0.30],
          edgeRgba: [0.40, 0.91, 0.98, 1.0],
          unlit: true
        });
      }

      return { opaque, translucent };
    }

    // ==================== WebGL Multi-Pane Render Pass ====================
    renderWebGL(totalW, totalH, dpr, boxes, paneMats) {
      if (!this.glState) return;
      const { gl, prog, aPos, aNorm, uViewProj, uModel, uColor, uLightMode, cubeVbo, edgeVbo, dynLineVbo, identityMat } = this.glState;

      const pw = Math.floor(totalW * dpr);
      const ph = Math.floor(totalH * dpr);
      if (this.glCanvas.width !== pw || this.glCanvas.height !== ph) {
        this.glCanvas.width = pw;
        this.glCanvas.height = ph;
      }

      gl.disable(gl.SCISSOR_TEST);
      gl.viewport(0, 0, pw, ph);
      gl.clearColor(0.024, 0.039, 0.075, 1.0); // #060a13
      gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);

      gl.useProgram(prog);
      gl.enable(gl.DEPTH_TEST);
      gl.depthFunc(gl.LEQUAL);
      gl.enable(gl.SCISSOR_TEST);

      // Build floor grid vertices once per frame (Y = 0.2mm so it sits cleanly above Y=0 BaseFrame top!)
      const step = this.layout?.gridStepMm || 50;
      const minX = -100, maxX = Math.max(540, (this.layout?.gridExtentXMm || 560) - 40);
      const halfZ = Math.max(180, (this.layout?.gridExtentZMm || 340) * 0.5);
      const gridLines = [];
      const axisLinesX = [];
      const axisLinesZ = [];

      for (let x = minX; x <= maxX; x += step) {
        const arr = x === 0 ? axisLinesX : gridLines;
        arr.push(x, 0.22, -halfZ, 0,1,0,  x, 0.22, halfZ, 0,1,0);
      }
      for (let z = -halfZ; z <= halfZ; z += step) {
        const arr = z === 0 ? axisLinesZ : gridLines;
        arr.push(minX, 0.22, z, 0,1,0,  maxX, 0.22, z, 0,1,0);
      }

      const drawBoxList = (list, writeDepth) => {
        gl.depthMask(writeDepth);
        for (const b of list) {
          const model = this.buildBoxModelMatrix(b.cx, b.cy, b.cz, b.sx, b.sy, b.sz, b.yawDeg);
          gl.uniformMatrix4fv(uModel, false, model);

          // Solid faces (offset slightly backward so crisp wireframe edges never z-fight)
          gl.enable(gl.POLYGON_OFFSET_FILL);
          gl.polygonOffset(1.0, 1.0);
          gl.bindBuffer(gl.ARRAY_BUFFER, cubeVbo);
          gl.enableVertexAttribArray(aPos);
          gl.vertexAttribPointer(aPos, 3, gl.FLOAT, false, 24, 0);
          gl.enableVertexAttribArray(aNorm);
          gl.vertexAttribPointer(aNorm, 3, gl.FLOAT, false, 24, 12);
          gl.uniform1f(uLightMode, b.unlit ? 0.0 : 1.0);
          gl.uniform4fv(uColor, b.rgba);
          gl.drawArrays(gl.TRIANGLES, 0, 36);
          gl.disable(gl.POLYGON_OFFSET_FILL);

          // Crisp wireframe edges
          gl.bindBuffer(gl.ARRAY_BUFFER, edgeVbo);
          gl.vertexAttribPointer(aPos, 3, gl.FLOAT, false, 24, 0);
          gl.vertexAttribPointer(aNorm, 3, gl.FLOAT, false, 24, 12);
          gl.uniform1f(uLightMode, 0.0);
          gl.uniform4fv(uColor, b.edgeRgba);
          gl.drawArrays(gl.LINES, 0, 24);
        }
      };

      const drawRawLines = (vertsArray, rgba) => {
        if (!vertsArray.length) return;
        const f32 = new Float32Array(vertsArray);
        gl.bindBuffer(gl.ARRAY_BUFFER, dynLineVbo);
        gl.bufferData(gl.ARRAY_BUFFER, f32, gl.STREAM_DRAW);
        gl.enableVertexAttribArray(aPos);
        gl.vertexAttribPointer(aPos, 3, gl.FLOAT, false, 24, 0);
        gl.enableVertexAttribArray(aNorm);
        gl.vertexAttribPointer(aNorm, 3, gl.FLOAT, false, 24, 12);
        gl.uniformMatrix4fv(uModel, false, identityMat);
        gl.uniform1f(uLightMode, 0.0);
        gl.uniform4fv(uColor, rgba);
        gl.drawArrays(gl.LINES, 0, f32.length / 6);
      };

      for (const pane of this.paneRects) {
        const mats = paneMats.get(pane.id);
        const gx = Math.floor(pane.x * dpr);
        const gy = Math.floor((totalH - (pane.y + pane.h)) * dpr);
        const gw = Math.max(1, Math.floor(pane.w * dpr));
        const gh = Math.max(1, Math.floor(pane.h * dpr));

        gl.viewport(gx, gy, gw, gh);
        gl.scissor(gx, gy, gw, gh);
        gl.uniformMatrix4fv(uViewProj, false, mats.viewProj);

        // Pass 1: Opaque 3D solids with full 24-bit per-pixel Z-buffer
        gl.disable(gl.BLEND);
        drawBoxList(boxes.opaque, true);

        // Pass 2: Depth-tested floor grid lines
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
        gl.depthMask(false);
        drawRawLines(gridLines, [0.22, 0.74, 0.97, 0.14]);
        drawRawLines(axisLinesX, [0.97, 0.44, 0.44, 0.55]);
        drawRawLines(axisLinesZ, [0.38, 0.65, 0.98, 0.48]);

        // Pass 3: Translucent volumes sorted back-to-front relative to camera eye
        const eye = mats.basis.eye;
        const sortedTrans = [...boxes.translucent].sort((a, b) => {
          const da = (a.cx - eye.x) ** 2 + (a.cy - eye.y) ** 2 + (a.cz - eye.z) ** 2;
          const db = (b.cx - eye.x) ** 2 + (b.cy - eye.y) ** 2 + (b.cz - eye.z) ** 2;
          return db - da;
        });
        drawBoxList(sortedTrans, false);
        gl.depthMask(true);
      }

      gl.disable(gl.SCISSOR_TEST);
    }

    // ==================== Master Render Entry ====================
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
      const totalW = Math.max(320, parent.clientWidth);
      const totalH = Math.max(220, parent.clientHeight);
      if (this.canvas.width !== Math.floor(totalW * dpr) || this.canvas.height !== Math.floor(totalH * dpr)) {
        this.canvas.width = Math.floor(totalW * dpr);
        this.canvas.height = Math.floor(totalH * dpr);
      }

      this.paneRects = this.computePaneRects(totalW, totalH);
      this.gizmoHandles = [];

      const paneMats = new Map();
      for (const pane of this.paneRects) {
        paneMats.set(pane.id, this.buildPaneMatrices(pane));
      }

      const boxes = this.collect3DBoxes();

      // 1. Hardware Z-Buffered 3D WebGL Pass
      if (this.glState) {
        this.renderWebGL(totalW, totalH, dpr, boxes, paneMats);
      }

      // 2. Synchronized 2D Vector/Text/Gizmo Overlay Pass
      const ctx = this.ctx;
      ctx.save();
      ctx.scale(dpr, dpr);
      ctx.clearRect(0, 0, totalW, totalH);

      if (!this.glState) {
        ctx.fillStyle = '#060a13';
        ctx.fillRect(0, 0, totalW, totalH);
      }

      for (const pane of this.paneRects) {
        this.renderOverlayPane(ctx, pane, paneMats.get(pane.id));
      }

      if (this.paneRects.length > 1) {
        ctx.strokeStyle = '#38bdf8';
        ctx.lineWidth = 1.2;
        for (const p of this.paneRects) {
          ctx.strokeRect(p.x + 0.5, p.y + 0.5, p.w - 1, p.h - 1);
        }
      }

      ctx.restore();
    }

    renderOverlayPane(ctx, pane, mats) {
      ctx.save();
      ctx.beginPath();
      ctx.rect(pane.x, pane.y, pane.w, pane.h);
      ctx.clip();

      const vp = mats.viewProj;

      // 1. Grid Millimeter Ruler Numbers along front Z edge
      const halfZ = Math.max(180, (this.layout?.gridExtentZMm || 340) * 0.5);
      const maxX = Math.max(540, (this.layout?.gridExtentXMm || 560) - 40);
      ctx.fillStyle = '#64748b';
      ctx.font = '10px Consolas, monospace';
      ctx.textAlign = 'center';
      for (let x = -100; x <= maxX; x += 100) {
        const pt = this.projectInPane(x, 0, halfZ + 10, pane, vp);
        if (!pt.behind) ctx.fillText(`${x}mm`, pt.sx, pt.sy);
      }

      // 2. Active Magnetic Smart Snap Guides
      if (this.activeSnapGuides.length > 0) {
        for (const g of this.activeSnapGuides) {
          const seg = g.axis === 'x'
            ? this.projectSegmentClipped(g.value, 1, -240, g.value, 1, 240, pane, mats)
            : this.projectSegmentClipped(-120, 1, g.value, 580, 1, g.value, pane, mats);
          if (!seg) continue;
          ctx.save();
          ctx.setLineDash([6, 4]);
          ctx.strokeStyle = g.color || '#f472b6';
          ctx.lineWidth = 2.0;
          ctx.beginPath();
          ctx.moveTo(seg.x1, seg.y1);
          ctx.lineTo(seg.x2, seg.y2);
          ctx.stroke();
          ctx.restore();

          this.drawLabelPill(ctx, (seg.x1 + seg.x2) * 0.5, (seg.y1 + seg.y2) * 0.5 - 6, `🧲 ${g.label}`, 'rgba(131, 24, 67, 0.92)', '#fce7f3');
        }
      }

      // 3. Kinematic Parent -> Child Bone Vectors
      if (this.showBones && this.frame?.nodes) {
        const map = new Map(this.frame.nodes.map(n => [n.id, n]));
        ctx.setLineDash([3, 3]);
        ctx.strokeStyle = 'rgba(56, 189, 248, 0.7)';
        ctx.lineWidth = 1.2;
        for (const n of this.frame.nodes) {
          if (!n.parentId || !map.has(n.parentId)) continue;
          const p = map.get(n.parentId);
          const seg = this.projectSegmentClipped(
            p.worldCenterMm.x, p.worldCenterMm.y, p.worldCenterMm.z,
            n.worldCenterMm.x, n.worldCenterMm.y, n.worldCenterMm.z,
            pane, mats
          );
          if (seg) {
            ctx.beginPath(); ctx.moveTo(seg.x1, seg.y1); ctx.lineTo(seg.x2, seg.y2); ctx.stroke();
          }
        }
        if (this.frame.sensors) {
          ctx.strokeStyle = 'rgba(34, 211, 238, 0.6)';
          for (const s of this.frame.sensors) {
            if (!s.parentId || !map.has(s.parentId)) continue;
            const p = map.get(s.parentId);
            const seg = this.projectSegmentClipped(
              p.worldCenterMm.x, p.worldCenterMm.y, p.worldCenterMm.z,
              s.worldCenterMm.x, s.worldCenterMm.y, s.worldCenterMm.z,
              pane, mats
            );
            if (seg) {
              ctx.beginPath(); ctx.moveTo(seg.x1, seg.y1); ctx.lineTo(seg.x2, seg.y2); ctx.stroke();
            }
          }
        }
        ctx.setLineDash([]);
      }

      // 4. Station Labels & FactoryBuilder Teaching Crosshairs
      this.drawStationAndTeachingMarkers(ctx, pane, vp);

      // 5. Live CAD Pitch & Vertical Clearance Dimensions
      if (this.showDims && this.selected) {
        this.drawLiveCadDimensions(ctx, pane, mats);
      }

      // 6. Ghost Cursor Coordinate & Auto-Parent Callout
      if (this.ghostSpec?.worldPos) {
        const gp = this.ghostSpec.worldPos;
        const pt = this.projectInPane(gp.x, gp.y + (this.ghostSpec.sizeMm?.y || 20) * 0.5 + 12, gp.z, pane, vp);
        if (!pt.behind) {
          const hostTxt = this.ghostSpec.hostNodeName ? ` 🔗부모:${this.ghostSpec.hostNodeName}` : ' (바닥 Y=0 밀착)';
          this.drawLabelPill(ctx, pt.sx, pt.sy, `${this.ghostSpec.label} [${gp.x.toFixed(0)}, ${gp.y.toFixed(0)}, ${gp.z.toFixed(0)}mm]${hostTxt}`, '#0e7490', '#ecfeff');
        }
      }

      // 7. Interactive Center Move Pad (`✥`) + XYZ Arrows + Scale Grips
      this.drawSelectedGizmoAndScaleGrips(ctx, pane, mats);

      // 8. Corner Orientation Triad & Pane Header Badge
      this.drawCornerTriad(ctx, pane, mats.basis);
      this.drawPaneHud(ctx, pane);

      ctx.restore();
    }

    drawLabelPill(ctx, sx, sy, text, bg, fg) {
      ctx.font = 'bold 10.5px Consolas, "Segoe UI", monospace';
      const tw = ctx.measureText(text).width + 10;
      ctx.fillStyle = bg;
      ctx.fillRect(sx - tw * 0.5, sy - 12, tw, 17);
      ctx.strokeStyle = 'rgba(255,255,255,0.32)';
      ctx.lineWidth = 1;
      ctx.strokeRect(sx - tw * 0.5, sy - 12, tw, 17);
      ctx.fillStyle = fg;
      ctx.textAlign = 'center';
      ctx.fillText(text, sx, sy);
    }

    drawStationAndTeachingMarkers(ctx, pane, vp) {
      if (this.frame?.nodes) {
        ctx.font = '600 10.5px "Segoe UI", sans-serif';
        ctx.textAlign = 'center';
        for (const n of this.frame.nodes) {
          if (n.kind === 'Station' || n.kind === 'VisionCamera' || n.kind === 'RotaryAxis') {
            const pt = this.projectInPane(n.worldCenterMm.x, n.worldCenterMm.y + n.sizeMm.y * 0.5 + 9, n.worldCenterMm.z, pane, vp);
            if (!pt.behind) {
              ctx.fillStyle = 'rgba(7, 11, 20, 0.72)';
              const txt = `${n.name} [${n.worldCenterMm.x.toFixed(0)}, ${n.worldCenterMm.z.toFixed(0)}]`;
              const w = ctx.measureText(txt).width + 6;
              ctx.fillRect(pt.sx - w * 0.5, pt.sy - 10, w, 14);
              ctx.fillStyle = n.isColliding ? '#fca5a5' : '#f1f5f9';
              ctx.fillText(txt, pt.sx, pt.sy);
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
        const p = this.projectInPane(tx, ty, tz, pane, vp);
        if (p.behind) continue;

        ctx.strokeStyle = '#facc15';
        ctx.lineWidth = 1.5;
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

    drawLiveCadDimensions(ctx, pane, mats) {
      if (!this.frame?.nodes) return;
      const selInfo = this.getSelectedWorldCenter();
      if (!selInfo) return;

      const stations = this.frame.nodes.filter(
        n => (n.kind === 'Station' || n.kind === 'RotaryAxis' || n.kind === 'VisionCamera') &&
             !(this.selected?.type === 'node' && n.id === this.selected.id)
      );

      let leftNeighbor = null, rightNeighbor = null;
      for (const st of stations) {
        const dx = st.worldCenterMm.x - selInfo.x;
        if (dx < -4 && (!leftNeighbor || dx > (leftNeighbor.worldCenterMm.x - selInfo.x))) leftNeighbor = st;
        if (dx > 4 && (!rightNeighbor || dx < (rightNeighbor.worldCenterMm.x - selInfo.x))) rightNeighbor = st;
      }

      const drawDimLine = (ax, ay, az, bx, by, bz, text, color) => {
        const seg = this.projectSegmentClipped(ax, ay, az, bx, by, bz, pane, mats);
        if (!seg) return;
        ctx.save();
        ctx.strokeStyle = color;
        ctx.lineWidth = 1.4;
        ctx.beginPath();
        ctx.moveTo(seg.x1, seg.y1);
        ctx.lineTo(seg.x2, seg.y2);
        ctx.stroke();

        const ang = Math.atan2(seg.y2 - seg.y1, seg.x2 - seg.x1) + Math.PI * 0.5;
        const tx = Math.cos(ang) * 5, ty = Math.sin(ang) * 5;
        ctx.beginPath();
        ctx.moveTo(seg.x1 - tx, seg.y1 - ty); ctx.lineTo(seg.x1 + tx, seg.y1 + ty);
        ctx.moveTo(seg.x2 - tx, seg.y2 - ty); ctx.lineTo(seg.x2 + tx, seg.y2 + ty);
        ctx.stroke();
        ctx.restore();

        this.drawLabelPill(ctx, (seg.x1 + seg.x2) * 0.5, (seg.y1 + seg.y2) * 0.5 - 4, text, 'rgba(15, 23, 42, 0.92)', color);
      };

      const zDimLine = selInfo.z + ((selInfo.sizeMm?.z || 40) * 0.5 + 24);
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

    drawSelectedGizmoAndScaleGrips(ctx, pane, mats) {
      if (!this.selected) return;
      const info = this.getSelectedWorldCenter();
      if (!info) return;

      const vp = mats.viewProj;
      const c0 = this.projectInPane(info.x, info.y, info.z, pane, vp);
      if (c0.behind) return;

      // 1. Single-Axis Translation Arrows (+X, +Y, +Z)
      const axes = [
        { axis: 'x', dx: 48, dy: 0, dz: 0, color: '#f87171', label: '+X' },
        { axis: 'y', dx: 0, dy: 48, dz: 0, color: '#4ade80', label: '+Y' },
        { axis: 'z', dx: 0, dy: 0, dz: 48, color: '#60a5fa', label: '+Z' }
      ];

      for (const a of axes) {
        const seg = this.projectSegmentClipped(info.x, info.y, info.z, info.x + a.dx, info.y + a.dy, info.z + a.dz, pane, mats);
        if (!seg) continue;
        this.gizmoHandles.push({
          paneId: pane.id,
          kind: 'axis',
          axis: a.axis,
          refLengthMm: 48.0,
          x1: seg.x1,
          y1: seg.y1,
          x2: seg.x2,
          y2: seg.y2
        });

        ctx.strokeStyle = a.color;
        ctx.lineWidth = (this.dragMode === 'gizmoAxis' && this.activeGizmoAxis === a.axis) ? 3.6 : 2.3;
        ctx.beginPath();
        ctx.moveTo(seg.x1, seg.y1);
        ctx.lineTo(seg.x2, seg.y2);
        ctx.stroke();

        ctx.fillStyle = a.color;
        ctx.beginPath();
        ctx.arc(seg.x2, seg.y2, 4.6, 0, Math.PI * 2);
        ctx.fill();
        ctx.font = 'bold 10px Consolas, monospace';
        ctx.textAlign = 'left';
        ctx.fillText(a.label, seg.x2 + 6, seg.y2 + 3);
      }

      // 2. Prominent Center Planar-Drag Pad (`✥`)
      this.gizmoHandles.push({
        paneId: pane.id,
        kind: 'planar',
        axis: 'plane',
        x1: c0.sx,
        y1: c0.sy,
        x2: c0.sx,
        y2: c0.sy
      });
      ctx.fillStyle = this.dragMode === 'planarBody' ? 'rgba(34, 211, 238, 0.85)' : 'rgba(14, 116, 144, 0.82)';
      ctx.strokeStyle = '#67e8f9';
      ctx.lineWidth = 1.8;
      ctx.fillRect(c0.sx - 8, c0.sy - 8, 16, 16);
      ctx.strokeRect(c0.sx - 8, c0.sy - 8, 16, 16);
      ctx.fillStyle = '#ecfeff';
      ctx.font = 'bold 11px sans-serif';
      ctx.textAlign = 'center';
      ctx.fillText('✥', c0.sx, c0.sy + 4);

      // 3. 3D Box Dimension Scale Grips (■ W, ■ H, ■ D)
      if (info.sizeMm) {
        const rad = ((info.yawDeg || 0) * Math.PI) / 180.0;
        const cosT = Math.cos(rad), sinT = Math.sin(rad);
        const rxW = info.sizeMm.x * 0.5 + 11;
        const rzD = info.sizeMm.z * 0.5 + 11;
        const ryH = info.sizeMm.y * 0.5 + 11;

        const scaleSpecs = [
          { axis: 'x', label: `W:${info.sizeMm.x.toFixed(0)}`, wx: info.x + rxW * cosT, wy: info.y, wz: info.z + rxW * sinT, len: rxW },
          { axis: 'y', label: `H:${info.sizeMm.y.toFixed(0)}`, wx: info.x, wy: info.y + ryH, wz: info.z, len: ryH },
          { axis: 'z', label: `D:${info.sizeMm.z.toFixed(0)}`, wx: info.x - rzD * sinT, wy: info.y, wz: info.z + rzD * cosT, len: rzD }
        ];

        for (const sg of scaleSpecs) {
          const sp = this.projectInPane(sg.wx, sg.wy, sg.wz, pane, vp);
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

    drawCornerTriad(ctx, pane, basis) {
      const cx = pane.x + pane.w - 34, cy = pane.y + 34, r = 20;
      ctx.fillStyle = 'rgba(15, 23, 42, 0.85)';
      ctx.beginPath(); ctx.arc(cx, cy, 25, 0, Math.PI * 2); ctx.fill();
      ctx.strokeStyle = '#334155'; ctx.lineWidth = 1; ctx.stroke();

      const { right, up } = basis;
      const dirs = [
        { label: 'X', v: [1, 0, 0], c: '#f87171' },
        { label: 'Y', v: [0, 1, 0], c: '#4ade80' },
        { label: 'Z', v: [0, 0, 1], c: '#60a5fa' }
      ];
      for (const d of dirs) {
        const vx = d.v[0] * right.x + d.v[1] * right.y + d.v[2] * right.z;
        const vy = d.v[0] * up.x + d.v[1] * up.y + d.v[2] * up.z;
        const sx = cx + vx * r;
        const sy = cy - vy * r;
        ctx.strokeStyle = d.c; ctx.lineWidth = 1.9;
        ctx.beginPath(); ctx.moveTo(cx, cy); ctx.lineTo(sx, sy); ctx.stroke();
        ctx.fillStyle = d.c; ctx.font = 'bold 9.5px Consolas';
        ctx.textAlign = 'left';
        ctx.fillText(d.label, sx - 3, sy + 3);
      }
    }

    drawPaneHud(ctx, pane) {
      ctx.textAlign = 'left';
      ctx.font = 'bold 10.5px Consolas, "Segoe UI", monospace';
      ctx.fillStyle = 'rgba(15, 23, 42, 0.85)';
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
