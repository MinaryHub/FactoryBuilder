// FactoryLayoutBuilder — Hardware WebGL Z-Buffered Procedural 3D Component Meshes + 2D CAD Overlay & Turntable Engine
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

      // Per-pane independent right-handed Turntable CAD camera state (+X Right, +Y Up, +Z Front)
      this.panes = {
        main: {
          id: 'main',
          title: '3D ORBIT (등각/자유회전)',
          target: { x: 215, y: 24, z: 0 },
          azimuth: 0.56,
          elevation: 0.48,
          distance: 660,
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
      this.hovered = null; // { type, id } — 라벨은 선택/호버/충돌 부품에만 표시
      this.mouseScreen = null; // { x, y } 캔버스 좌표 — 티칭점 라벨 근접 표시용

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

    // ==================== WebGL Hardware Depth-Buffered 3D Setup & Primitive VBOs ====================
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
        uniform mat3 uNormMat;
        varying vec3 vWorldNorm;
        void main() {
          vec4 wp = uModel * vec4(aPos, 1.0);
          vWorldNorm = uNormMat * aNorm;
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
          vec3 sun1 = normalize(vec3(0.42, 0.84, 0.50));
          vec3 sun2 = normalize(vec3(-0.58, 0.32, -0.42));
          float d1 = max(dot(n, sun1), 0.0);
          float d2 = max(dot(n, sun2), 0.0);
          float hemi = 0.50 + 0.16 * n.y;
          float shade = clamp(hemi + 0.44 * d1 + 0.16 * d2, 0.30, 1.25);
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

      const uploadBuf = arr => {
        const b = gl.createBuffer();
        gl.bindBuffer(gl.ARRAY_BUFFER, b);
        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(arr), gl.STATIC_DRAW);
        return { buf: b, count: arr.length / 6 };
      };

      // 1. Unit Box [-0.5 .. +0.5]^3
      const p = 0.5;
      const boxMesh = uploadBuf([
        -p, p,-p, 0,1,0,  -p, p, p, 0,1,0,   p, p, p, 0,1,0,  -p, p,-p, 0,1,0,   p, p, p, 0,1,0,   p, p,-p, 0,1,0,
        -p,-p,-p, 0,-1,0,  p,-p,-p, 0,-1,0,  p,-p, p, 0,-1,0, -p,-p,-p, 0,-1,0,  p,-p, p, 0,-1,0, -p,-p, p, 0,-1,0,
        -p,-p, p, 0,0,1,   p,-p, p, 0,0,1,   p, p, p, 0,0,1,  -p,-p, p, 0,0,1,   p, p, p, 0,0,1,  -p, p, p, 0,0,1,
         p,-p,-p, 0,0,-1, -p,-p,-p, 0,0,-1, -p, p,-p, 0,0,-1,  p,-p,-p, 0,0,-1, -p, p,-p, 0,0,-1,  p, p,-p, 0,0,-1,
         p,-p, p, 1,0,0,   p,-p,-p, 1,0,0,   p, p,-p, 1,0,0,   p,-p, p, 1,0,0,   p, p,-p, 1,0,0,   p, p, p, 1,0,0,
        -p,-p,-p,-1,0,0,  -p,-p, p,-1,0,0,  -p, p, p,-1,0,0,  -p,-p,-p,-1,0,0,  -p, p, p,-1,0,0,  -p, p,-p,-1,0,0
      ]);

      const boxEdgePts = [
        [-p,-p,-p],[ p,-p,-p], [ p,-p,-p],[ p,-p, p], [ p,-p, p],[-p,-p, p], [-p,-p, p],[-p,-p,-p],
        [-p, p,-p],[ p, p,-p], [ p, p,-p],[ p, p, p], [ p, p, p],[-p, p, p], [-p, p, p],[-p, p,-p],
        [-p,-p,-p],[-p, p,-p], [ p,-p,-p],[ p, p,-p], [ p,-p, p],[ p, p, p], [-p,-p, p],[-p, p, p]
      ];
      const boxEdgeArr = [];
      for (const c of boxEdgePts) boxEdgeArr.push(c[0], c[1], c[2], 0, 1, 0);
      const boxEdges = uploadBuf(boxEdgeArr);

      // Helper to build Tapered Cylinder / Frustum along Y (rTop at +0.5, rBot at -0.5)
      const buildRadialPrimitive = (segs, rTop, rBot) => {
        const tris = [];
        const edges = [];
        const slope = rBot - rTop;
        const nLen = Math.hypot(1.0, slope) || 1;
        const ny = slope / nLen;
        const nr = 1.0 / nLen;

        for (let i = 0; i < segs; i++) {
          const a0 = (i / segs) * Math.PI * 2;
          const a1 = ((i + 1) / segs) * Math.PI * 2;
          const c0 = Math.cos(a0), s0 = Math.sin(a0);
          const c1 = Math.cos(a1), s1 = Math.sin(a1);

          const x0t = rTop * c0, z0t = rTop * s0;
          const x1t = rTop * c1, z1t = rTop * s1;
          const x0b = rBot * c0, z0b = rBot * s0;
          const x1b = rBot * c1, z1b = rBot * s1;

          const nx0 = c0 * nr, nz0 = s0 * nr;
          const nx1 = c1 * nr, nz1 = s1 * nr;

          // Side quad
          tris.push(
            x0b, -0.5, z0b, nx0, ny, nz0,
            x0t,  0.5, z0t, nx0, ny, nz0,
            x1t,  0.5, z1t, nx1, ny, nz1,
            x0b, -0.5, z0b, nx0, ny, nz0,
            x1t,  0.5, z1t, nx1, ny, nz1,
            x1b, -0.5, z1b, nx1, ny, nz1
          );
          // Top cap (+Y)
          tris.push(0, 0.5, 0, 0,1,0,  x1t, 0.5, z1t, 0,1,0,  x0t, 0.5, z0t, 0,1,0);
          // Bottom cap (-Y)
          tris.push(0,-0.5, 0, 0,-1,0, x0b,-0.5, z0b, 0,-1,0, x1b,-0.5, z1b, 0,-1,0);

          // Top & Bottom circular rim edges
          edges.push(x0t, 0.5, z0t, 0,1,0,  x1t, 0.5, z1t, 0,1,0);
          edges.push(x0b,-0.5, z0b, 0,1,0,  x1b,-0.5, z1b, 0,1,0);
          // 4 clean quadrant seam lines
          if (i % Math.max(1, Math.floor(segs / 4)) === 0) {
            edges.push(x0b, -0.5, z0b, 0,1,0,  x0t, 0.5, z0t, 0,1,0);
          }
        }
        return { mesh: uploadBuf(tris), edges: uploadBuf(edges) };
      };

      // 2. Unit Smooth Cylinder (24 segments)
      const cylPrim = buildRadialPrimitive(24, 0.5, 0.5);
      // 3. Unit Suction Cup / Lens Frustum (20 segments, flares toward -Y)
      const frustumPrim = buildRadialPrimitive(20, 0.22, 0.5);

      const dynLineVbo = gl.createBuffer();

      return {
        gl,
        prog,
        aPos: gl.getAttribLocation(prog, 'aPos'),
        aNorm: gl.getAttribLocation(prog, 'aNorm'),
        uViewProj: gl.getUniformLocation(prog, 'uViewProj'),
        uModel: gl.getUniformLocation(prog, 'uModel'),
        uNormMat: gl.getUniformLocation(prog, 'uNormMat'),
        uColor: gl.getUniformLocation(prog, 'uColor'),
        uLightMode: gl.getUniformLocation(prog, 'uLightMode'),
        prims: {
          box: { mesh: boxMesh, edges: boxEdges },
          cyl: cylPrim,
          frustum: frustumPrim
        },
        dynLineVbo,
        identityMat4: new Float32Array([1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1]),
        identityMat3: new Float32Array([1,0,0, 0,1,0, 0,0,1])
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

    tintRgb(rgb, factor) {
      return [
        Math.min(1, Math.max(0, rgb[0] * factor)),
        Math.min(1, Math.max(0, rgb[1] * factor)),
        Math.min(1, Math.max(0, rgb[2] * factor))
      ];
    }

    buildPrimitiveTransform(cx, cy, cz, sx, sy, sz, yawDeg = 0, orient = 'y') {
      const rad = ((yawDeg || 0) * Math.PI) / 180.0;
      const c = Math.cos(rad), s = Math.sin(rad);

      // Unit primitive local axes before yaw rotation (right-handed, det > 0)
      let ax, ay, az;
      let nx, ny, nz;
      if (orient === 'x') {
        // Map primitive +Y axis -> local +X
        ax = [0, -sy, 0]; ay = [sx, 0, 0]; az = [0, 0, sz];
        nx = [0, -1, 0];  ny = [1, 0, 0];  nz = [0, 0, 1];
      } else if (orient === 'z') {
        // Map primitive +Y axis -> local +Z
        ax = [sx, 0, 0]; ay = [0, 0, sz]; az = [0, -sy, 0];
        nx = [1, 0, 0];  ny = [0, 0, 1];  nz = [0, -1, 0];
      } else if (orient === 'y_inv') {
        // Flip upside-down (e.g. upward-flaring lens bezel)
        ax = [-sx, 0, 0]; ay = [0, -sy, 0]; az = [0, 0, sz];
        nx = [-1, 0, 0];  ny = [0, -1, 0];  nz = [0, 0, 1];
      } else {
        ax = [sx, 0, 0]; ay = [0, sy, 0]; az = [0, 0, sz];
        nx = [1, 0, 0];  ny = [0, 1, 0];  nz = [0, 0, 1];
      }

      const rotY = v => [v[0] * c - v[2] * s, v[1], v[0] * s + v[2] * c];
      const m0 = rotY(ax), m1 = rotY(ay), m2 = rotY(az);
      const r0 = rotY(nx), r1 = rotY(ny), r2 = rotY(nz);

      return {
        model: new Float32Array([
          m0[0], m0[1], m0[2], 0,
          m1[0], m1[1], m1[2], 0,
          m2[0], m2[1], m2[2], 0,
          cx,    cy,    cz,    1
        ]),
        normMat: new Float32Array([
          r0[0], r0[1], r0[2],
          r1[0], r1[1], r1[2],
          r2[0], r2[1], r2[2]
        ])
      };
    }

    // ==================== Procedural 3D CAD Component Modeling ====================
    // Generates recognizable industrial 3D sub-parts strictly bounded by (cx,cy,cz), [sx,sy,sz], yawDeg
    emitComponentParts(outList, desc) {
      const {
        kind, collisionRole, stationRole, motionAxisVec,
        cx, cy, cz, sx, sy, sz, yawDeg = 0,
        baseRgb, alpha = 1.0, edgeRgba, isActiveSignal = false, isSelectedOrSpecial = false
      } = desc;

      const rad = (yawDeg * Math.PI) / 180.0;
      const cosY = Math.cos(rad), sinY = Math.sin(rad);

      const addLocal = (shape, ox, oy, oz, px, py, pz, rgb, opts = {}) => {
        if (px <= 0.2 || py <= 0.2 || pz <= 0.2) return;
        const wx = cx + ox * cosY - oz * sinY;
        const wy = cy + oy;
        const wz = cz + ox * sinY + oz * cosY;
        outList.push({
          shape: shape || 'box',
          orient: opts.orient || 'y',
          cx: wx, cy: wy, cz: wz,
          sx: px, sy: py, sz: pz,
          yawDeg: yawDeg + (opts.subYaw || 0),
          rgba: [rgb[0], rgb[1], rgb[2], opts.alpha ?? alpha],
          edgeRgba: opts.edgeRgba || edgeRgba,
          unlit: !!opts.unlit,
          edgesOnly: !!opts.edgesOnly
        });
      };

      const steelLight = [0.78, 0.83, 0.89];
      const steelMid   = [0.45, 0.53, 0.64];
      const steelDark  = [0.14, 0.19, 0.28];
      const chrome     = [0.91, 0.95, 0.98];
      const brass      = [0.88, 0.66, 0.18];
      const subEdge    = isSelectedOrSpecial ? edgeRgba : [0.35, 0.43, 0.54, 0.58 * alpha];

      // 1. BaseFrame: Granite/Steel Machine Bed + Perimeter Trim + 4 Corner Leveling Legs
      if (kind === 'BaseFrame') {
        const topH = sy * 0.62;
        const legH = sy * 0.38;
        addLocal('box', 0, sy * 0.19, 0, sx, topH, sz, baseRgb, { edgeRgba });
        // Brushed aluminum mounting border strips
        const trimT = Math.min(8, sx * 0.025);
        addLocal('box', 0, sy * 0.50,  sz * 0.48, sx * 0.98, 1.4, trimT, steelMid, { edgeRgba: subEdge });
        addLocal('box', 0, sy * 0.50, -sz * 0.48, sx * 0.98, 1.4, trimT, steelMid, { edgeRgba: subEdge });
        if (legH >= 3) {
          const lx = sx * 0.43, lz = sz * 0.41;
          const lw = Math.min(34, sx * 0.09), ld = Math.min(34, sz * 0.12);
          for (const sxSgn of [-1, 1]) {
            for (const szSgn of [-1, 1]) {
              addLocal('box', sxSgn * lx, -sy * 0.31, szSgn * lz, lw, legH, ld, steelDark, { edgeRgba: subEdge });
              addLocal('cyl', sxSgn * lx, -sy * 0.48, szSgn * lz, lw * 0.7, Math.max(1.5, legH * 0.22), ld * 0.7, brass, { edgeRgba: subEdge });
            }
          }
        }
        return;
      }

      // 2. GantryFrame: Vertical Column w/ Flange OR Overhead Bridge Beam w/ Twin LM Rails
      if (kind === 'GantryFrame') {
        if (sy > sx * 1.2 && sy > sz * 1.2) {
          // Vertical Support Column
          const flgH = Math.min(7, sy * 0.06);
          addLocal('box', 0, -sy * 0.5 + flgH * 0.5, 0, sx * 1.28, flgH, sz * 1.28, steelDark, { edgeRgba });
          addLocal('box', 0, 0, 0, sx * 0.88, sy - flgH * 2, sz * 0.88, baseRgb, { edgeRgba });
          addLocal('box', 0,  sy * 0.5 - flgH * 0.5, 0, sx * 1.12, flgH, sz * 1.12, steelMid, { edgeRgba });
          // T-slot vertical accent groove
          addLocal('box', 0, 0, sz * 0.45, sx * 0.24, sy * 0.82, 1.5, steelDark, { edgeRgba: subEdge });
        } else {
          // Overhead Horizontal Bridge Beam + Twin Linear Guide Rails
          const alongX = sx >= sz;
          addLocal('box', 0, sy * 0.10, 0, sx * 0.98, sy * 0.76, sz * 0.88, baseRgb, { edgeRgba });
          if (alongX) {
            const endW = Math.min(8, sx * 0.03);
            addLocal('box', -sx * 0.49, sy * 0.08, 0, endW, sy * 0.84, sz * 0.94, steelDark, { edgeRgba: subEdge });
            addLocal('box',  sx * 0.49, sy * 0.08, 0, endW, sy * 0.84, sz * 0.94, steelDark, { edgeRgba: subEdge });
            // Twin silver LM Guide Rails + central magnet track
            const railH = Math.max(2.5, sy * 0.18);
            const railZ = sz * 0.28;
            addLocal('box', 0, -sy * 0.34, -railZ, sx * 0.96, railH, Math.min(6, sz * 0.09), steelLight, { edgeRgba: subEdge });
            addLocal('box', 0, -sy * 0.34,  railZ, sx * 0.96, railH, Math.min(6, sz * 0.09), steelLight, { edgeRgba: subEdge });
            addLocal('box', 0,  sy * 0.49,  0,     sx * 0.94, 1.5,   Math.min(14, sz * 0.22), steelDark, { edgeRgba: subEdge });
          } else {
            const railH = Math.max(2.5, sy * 0.18);
            const railX = sx * 0.28;
            addLocal('box', -railX, -sy * 0.34, 0, Math.min(6, sx * 0.09), railH, sz * 0.96, steelLight, { edgeRgba: subEdge });
            addLocal('box',  railX, -sy * 0.34, 0, Math.min(6, sx * 0.09), railH, sz * 0.96, steelLight, { edgeRgba: subEdge });
          }
        }
        return;
      }

      // 3. RotaryAxis: Circular Index Turntable OR Compact Theta Chuck Spindle
      if (kind === 'RotaryAxis') {
        const isLargeTable = Math.max(sx, sz) >= 55;
        if (isLargeTable) {
          const baseH = sy * 0.38;
          const dialH = sy * 0.56;
          addLocal('cyl', 0, -sy * 0.5 + baseH * 0.5, 0, sx * 0.72, baseH, sz * 0.72, steelDark, { edgeRgba: subEdge });
          addLocal('cyl', 0,  sy * 0.5 - dialH * 0.5, 0, sx, dialH, sz, baseRgb, { edgeRgba });
          // Center precision spindle hub
          addLocal('cyl', 0,  sy * 0.5 + 1.5, 0, sx * 0.18, 3.0, sz * 0.18, chrome, { edgeRgba: subEdge });
          // Radial 0-deg orientation marker bar so turntable angle is unmistakable
          addLocal('box', sx * 0.31, sy * 0.5 + 0.8, 0, sx * 0.28, 1.6, Math.max(3, sz * 0.035), brass, { edgeRgba: subEdge });
        } else {
          // Compact Theta Rotary Spindle Head
          addLocal('cyl', 0, 0, 0, sx, sy, sz, baseRgb, { edgeRgba });
          addLocal('cyl', 0, sy * 0.32, 0, sx * 0.58, sy * 0.38, sz * 0.58, steelDark, { edgeRgba: subEdge });
          addLocal('box', sx * 0.28, -sy * 0.35, 0, sx * 0.38, Math.max(1.5, sy * 0.25), Math.max(2.5, sz * 0.14), brass, { edgeRgba: subEdge });
        }
        return;
      }

      // 4. VacuumTool: Manifold Flange + Hollow Nozzle Stem + Conical Silicone Suction Cup
      if (kind === 'VacuumTool') {
        const topH = Math.max(1.8, sy * 0.34);
        const stemH = Math.max(1.8, sy * 0.34);
        const cupH = Math.max(2.0, sy * 0.38);
        const cupRgb = isActiveSignal ? [0.13, 0.82, 0.38] : [0.22, 0.72, 0.95];

        addLocal('box', 0, sy * 0.5 - topH * 0.5, 0, sx * 0.84, topH, sz * 0.84, steelMid, { edgeRgba });
        // Blue pneumatic push-in air fitting on side
        addLocal('cyl', sx * 0.34, sy * 0.5 - topH * 0.4, 0, Math.min(5, sx * 0.24), Math.min(5, sx * 0.26), Math.min(5, sz * 0.24), [0.06, 0.62, 0.92], { orient: 'x', edgeRgba: subEdge });
        // Chrome nozzle collet stem
        addLocal('cyl', 0, 0, 0, sx * 0.36, stemH, sz * 0.36, chrome, { edgeRgba: subEdge });
        // Flared bellows suction cup at exact bottom (-sy*0.5)
        addLocal('frustum', 0, -sy * 0.5 + cupH * 0.5, 0, sx * 0.88, cupH, sz * 0.88, cupRgb, { edgeRgba });
        return;
      }

      // 5. VisionCamera: Industrial Camera Body + C-Mount Lens Barrel + LED Ring Light
      if (kind === 'VisionCamera') {
        const lookUp = stationRole === 'VisionAlign' || cy <= 36;
        const dir = lookUp ? 1 : -1;
        const bodyH = sy * 0.58;
        const lensH = sy * 0.34;
        const ringH = Math.max(2.2, sy * 0.14);
        const ringRgb = isActiveSignal ? [0.96, 0.88, 0.25] : [0.76, 0.38, 0.98];

        // Anodized camera body + dark cooling fin band
        addLocal('box', 0, -dir * (sy * 0.5 - bodyH * 0.5), 0, sx * 0.78, bodyH, sz * 0.78, baseRgb, { edgeRgba });
        addLocal('box', 0, -dir * (sy * 0.18), 0, sx * 0.82, bodyH * 0.25, sz * 0.82, steelDark, { edgeRgba: subEdge });
        // Cylindrical C-mount lens barrel
        const barrelD = Math.min(sx, sz) * 0.50;
        addLocal('cyl', 0, dir * (sy * 0.5 - lensH * 0.5), 0, barrelD, lensH, barrelD, steelDark, { edgeRgba: subEdge });
        // Coaxial / LED Ring Light collar around lens tip
        const ringD = Math.min(sx, sz) * 0.84;
        addLocal('cyl', 0, dir * (sy * 0.5 - ringH * 0.5), 0, ringD, ringH, ringD, ringRgb, { edgeRgba });
        // Cyan coated optical glass lens center
        addLocal('cyl', 0, dir * (sy * 0.5 + 0.3), 0, barrelD * 0.66, 0.8, barrelD * 0.66, [0.22, 0.82, 0.98], { edgeRgba: subEdge });
        return;
      }

      // 6. LinearAxis: Vertical Z-Spindle w/ Servo Motor OR Horizontal Saddle/Actuator w/ LM Rails & Ballscrew
      if (kind === 'LinearAxis') {
        const vx = Math.abs(motionAxisVec?.x || 0);
        const vy = Math.abs(motionAxisVec?.y || 0);
        const vz = Math.abs(motionAxisVec?.z || 0);
        const isVertical = vy > 0.5 || (sy > sx * 1.25 && sy > sz * 1.25);

        if (isVertical) {
          // Vertical Z-Axis Slide + Twin LM Rails + Ballscrew + Top Servo Motor
          const motorH = Math.min(10, sy * 0.24);
          const bodyH = sy - motorH;
          addLocal('box', 0, -motorH * 0.5, -sz * 0.20, sx * 0.90, bodyH, sz * 0.44, baseRgb, { edgeRgba });
          // Moving front spindle carrier block
          addLocal('box', 0, -motorH * 0.55, sz * 0.18, sx * 0.84, bodyH * 0.68, sz * 0.42, steelMid, { edgeRgba: subEdge });
          // Twin vertical LM rails + central ballscrew
          const railW = Math.max(2, sx * 0.12);
          addLocal('box', -sx * 0.32, -motorH * 0.5, 0, railW, bodyH * 0.94, railW, steelLight, { edgeRgba: subEdge });
          addLocal('box',  sx * 0.32, -motorH * 0.5, 0, railW, bodyH * 0.94, railW, steelLight, { edgeRgba: subEdge });
          addLocal('cyl', 0, -motorH * 0.45, 0, Math.max(3, sx * 0.20), bodyH * 0.92, Math.max(3, sz * 0.20), chrome, { edgeRgba: subEdge });
          // Top Black AC Servo Motor + Coupling
          addLocal('box', 0, sy * 0.5 - motorH * 0.5, 0, sx * 0.76, motorH, sz * 0.76, steelDark, { edgeRgba });
          addLocal('cyl', 0, sy * 0.5 - motorH, 0, sx * 0.42, Math.max(2, motorH * 0.32), sz * 0.42, chrome, { edgeRgba: subEdge });
        } else {
          // Horizontal X or Y Servo Saddle / Linear Actuator
          const alongZ = (vz > vx) || (sz > sx * 1.35);
          addLocal('box', 0, -sy * 0.06, 0, sx * 0.94, sy * 0.68, sz * 0.92, baseRgb, { edgeRgba });
          if (!alongZ) {
            // Rides along X: twin LM bearing blocks + ballscrew nut + top servo/cable box
            const blkH = sy * 0.28;
            addLocal('box', 0, sy * 0.34, -sz * 0.30, sx * 0.88, blkH, sz * 0.22, steelLight, { edgeRgba: subEdge });
            addLocal('box', 0, sy * 0.34,  sz * 0.30, sx * 0.88, blkH, sz * 0.22, steelLight, { edgeRgba: subEdge });
            addLocal('cyl', 0, sy * 0.26, 0, sx * 1.02, Math.max(4, sy * 0.26), Math.max(4, sy * 0.26), chrome, { orient: 'x', edgeRgba: subEdge });
            addLocal('box', -sx * 0.22, sy * 0.38, 0, sx * 0.38, sy * 0.24, sz * 0.38, steelDark, { edgeRgba: subEdge });
          } else {
            // Rides along Z: twin LM rails along Z + ballscrew + rear motor block
            const blkH = sy * 0.26;
            addLocal('box', -sx * 0.32, sy * 0.32, 0, sx * 0.16, blkH, sz * 0.94, steelLight, { edgeRgba: subEdge });
            addLocal('box',  sx * 0.32, sy * 0.32, 0, sx * 0.16, blkH, sz * 0.94, steelLight, { edgeRgba: subEdge });
            addLocal('cyl', 0, sy * 0.28, 0, Math.max(4, sy * 0.26), Math.max(4, sy * 0.26), sz * 0.96, chrome, { orient: 'z', edgeRgba: subEdge });
            addLocal('box', 0, sy * 0.22, -sz * 0.42, sx * 0.56, sy * 0.52, Math.min(20, sz * 0.16), steelDark, { edgeRgba: subEdge });
          }
        }
        return;
      }

      // 7. PneumaticCylinder: L-Finger Clamp Jaw OR SMC Barrel + Chrome Piston Rod + Pusher Pad
      if (kind === 'PneumaticCylinder') {
        if (collisionRole === 'ClampJaw') {
          // Machined L-Clamp Finger + Inner Urethane Grip Pad
          const jawDir = desc.jawSideSign || 0; // -1 left jaw, +1 right jaw
          addLocal('box', 0, -sy * 0.12, 0, sx, sy * 0.76, sz * 0.92, baseRgb, { edgeRgba });
          if (jawDir !== 0) {
            // Inward gripping lip + bright gold urethane contact pad
            addLocal('box', -jawDir * sx * 0.28, sy * 0.34, 0, sx * 0.95, sy * 0.32, sz * 0.88, steelLight, { edgeRgba: subEdge });
            addLocal('box', -jawDir * sx * 0.52, 0, 0, Math.max(2, sx * 0.22), sy * 0.65, sz * 0.76, brass, { edgeRgba: subEdge });
          } else {
            addLocal('box', 0, sy * 0.36, 0, sx * 0.85, sy * 0.26, sz * 0.85, steelLight, { edgeRgba: subEdge });
          }
          return;
        }

        // Standard Linear Pneumatic Cylinder oriented along dominant stroke / dimension
        const vx = motionAxisVec?.x || 0, vy = motionAxisVec?.y || 0, vz = motionAxisVec?.z || 0;
        const absX = Math.abs(vx), absY = Math.abs(vy), absZ = Math.abs(vz);
        let orient = 'x';
        let dirSgn = 1;
        if (absY > absX && absY > absZ) { orient = 'y'; dirSgn = vy >= 0 ? 1 : -1; }
        else if (absZ > absX && absZ >= absY) { orient = 'z'; dirSgn = vz >= 0 ? 1 : -1; }
        else if (absX > 0) { orient = 'x'; dirSgn = vx >= 0 ? 1 : -1; }
        else if (sz > sx && sz > sy) { orient = 'z'; }
        else if (sy > sx && sy > sz) { orient = 'y'; }

        if (orient === 'y') {
          const bodyL = sy * 0.64, rodL = sy * 0.32, padL = Math.max(2, sy * 0.10);
          addLocal('box', 0, -dirSgn * (sy * 0.5 - bodyL * 0.5), 0, sx * 0.88, bodyL, sz * 0.88, steelLight, { edgeRgba });
          addLocal('box', 0, -dirSgn * (sy * 0.5 - bodyL * 0.92), 0, sx * 0.92, bodyL * 0.18, sz * 0.92, baseRgb, { edgeRgba: subEdge });
          addLocal('cyl', 0,  dirSgn * (sy * 0.5 - padL - rodL * 0.5), 0, Math.min(sx, sz) * 0.36, rodL, Math.min(sx, sz) * 0.36, chrome, { orient: 'y', edgeRgba: subEdge });
          addLocal('box', 0,  dirSgn * (sy * 0.5 - padL * 0.5), 0, sx * 0.92, padL, sz * 0.92, baseRgb, { edgeRgba });
        } else if (orient === 'z') {
          const bodyL = sz * 0.64, rodL = sz * 0.32, padL = Math.max(2, sz * 0.10);
          addLocal('box', 0, 0, -dirSgn * (sz * 0.5 - bodyL * 0.5), sx * 0.88, sy * 0.88, bodyL, steelLight, { edgeRgba });
          addLocal('box', 0, 0, -dirSgn * (sz * 0.5 - bodyL * 0.92), sx * 0.92, sy * 0.92, bodyL * 0.18, baseRgb, { edgeRgba: subEdge });
          const rodD = Math.min(sx, sy) * 0.38;
          addLocal('cyl', 0, 0,  dirSgn * (sz * 0.5 - padL - rodL * 0.5), rodD, rodD, rodL, chrome, { orient: 'z', edgeRgba: subEdge });
          addLocal('box', 0, 0,  dirSgn * (sz * 0.5 - padL * 0.5), sx * 0.94, sy * 0.94, padL, baseRgb, { edgeRgba });
        } else {
          const bodyL = sx * 0.64, rodL = sx * 0.32, padL = Math.max(2, sx * 0.10);
          addLocal('box', -dirSgn * (sx * 0.5 - bodyL * 0.5), 0, 0, bodyL, sy * 0.88, sz * 0.88, steelLight, { edgeRgba });
          addLocal('box', -dirSgn * (sx * 0.5 - bodyL * 0.92), 0, 0, bodyL * 0.18, sy * 0.92, sz * 0.92, baseRgb, { edgeRgba: subEdge });
          const rodD = Math.min(sy, sz) * 0.38;
          addLocal('cyl',  dirSgn * (sx * 0.5 - padL - rodL * 0.5), 0, 0, rodL, rodD, rodD, chrome, { orient: 'x', edgeRgba: subEdge });
          addLocal('box',  dirSgn * (sx * 0.5 - padL * 0.5), 0, 0, padL, sy * 0.94, sz * 0.94, baseRgb, { edgeRgba });
        }
        return;
      }

      // 8. Conveyor: Side Frames + End Drive Rollers + Green/Slate Belt + Belt Slats + Guide Rails
      if (kind === 'Conveyor') {
        const alongX = sx >= sz;
        const beltRgb = [0.09, 0.22, 0.20];
        const slatRgb = [0.18, 0.58, 0.52];

        if (alongX) {
          const rollerD = sy * 0.92;
          const frameW = Math.min(5, sz * 0.08);
          // Front & Back aluminum side channels
          addLocal('box', 0, 0, -sz * 0.5 + frameW * 0.5, sx * 0.94, sy * 0.84, frameW, steelMid, { edgeRgba });
          addLocal('box', 0, 0,  sz * 0.5 - frameW * 0.5, sx * 0.94, sy * 0.84, frameW, steelMid, { edgeRgba });
          // Left & Right cylindrical end rollers
          addLocal('cyl', -sx * 0.5 + rollerD * 0.5, 0, 0, rollerD, rollerD, sz * 0.92, chrome, { orient: 'z', edgeRgba: subEdge });
          addLocal('cyl',  sx * 0.5 - rollerD * 0.5, 0, 0, rollerD, rollerD, sz * 0.92, chrome, { orient: 'z', edgeRgba: subEdge });
          // Center belt bed
          addLocal('box', 0, sy * 0.08, 0, sx - rollerD, sy * 0.78, sz - frameW * 2.2, beltRgb, { edgeRgba: subEdge });
          // Raised side guide rails
          const guideH = Math.max(3, sy * 0.38);
          addLocal('box', 0, sy * 0.5 + guideH * 0.4, -sz * 0.44, sx * 0.90, guideH, 2.2, steelLight, { edgeRgba: subEdge });
          addLocal('box', 0, sy * 0.5 + guideH * 0.4,  sz * 0.44, sx * 0.90, guideH, 2.2, steelLight, { edgeRgba: subEdge });
          // Belt slat bars every ~45mm
          const slats = Math.max(2, Math.min(9, Math.floor((sx - 30) / 45)));
          for (let i = 0; i < slats; i++) {
            const lx = -sx * 0.38 + ((sx * 0.76) / Math.max(1, slats - 1)) * i;
            addLocal('box', lx, sy * 0.49, 0, 3.0, 0.9, (sz - frameW * 3) * 0.85, slatRgb, { edgeRgba: subEdge });
          }
        } else {
          const rollerD = sy * 0.92;
          const frameW = Math.min(5, sx * 0.08);
          addLocal('box', -sx * 0.5 + frameW * 0.5, 0, 0, frameW, sy * 0.84, sz * 0.94, steelMid, { edgeRgba });
          addLocal('box',  sx * 0.5 - frameW * 0.5, 0, 0, frameW, sy * 0.84, sz * 0.94, steelMid, { edgeRgba });
          addLocal('cyl', 0, 0, -sz * 0.5 + rollerD * 0.5, sx * 0.92, rollerD, rollerD, chrome, { orient: 'x', edgeRgba: subEdge });
          addLocal('cyl', 0, 0,  sz * 0.5 - rollerD * 0.5, sx * 0.92, rollerD, rollerD, chrome, { orient: 'x', edgeRgba: subEdge });
          addLocal('box', 0, sy * 0.08, 0, sx - frameW * 2.2, sy * 0.78, sz - rollerD, beltRgb, { edgeRgba: subEdge });
        }
        return;
      }

      // 9. Station: Machined Base + Anodized Top Jig Plate + Recessed Nest Cavity + 4 Locating Pins
      if (kind === 'Station') {
        const baseH = sy * 0.74;
        const plateH = sy * 0.24;
        addLocal('box', 0, -sy * 0.5 + baseH * 0.5, 0, sx * 0.96, baseH, sz * 0.96, baseRgb, { edgeRgba });
        addLocal('box', 0,  sy * 0.5 - plateH * 0.5, 0, sx, plateH, sz, this.tintRgb(baseRgb, 1.28), { edgeRgba });

        // Recessed center workpiece nest / heating anvil
        const nestRgb = stationRole === 'ProcessStage' ? [0.68, 0.40, 0.12] : steelDark;
        addLocal('box', 0, sy * 0.5 + 0.35, 0, sx * 0.62, 0.9, sz * 0.62, nestRgb, { edgeRgba: subEdge });

        // 4 corner precision locating guide pins
        const pinD = Math.max(2.6, Math.min(5.0, Math.min(sx, sz) * 0.075));
        const pinH = Math.max(2.5, Math.min(5.5, sy * 0.26));
        const pxOff = sx * 0.36, pzOff = sz * 0.36;
        for (const xs of [-1, 1]) {
          for (const zs of [-1, 1]) {
            addLocal('cyl', xs * pxOff, sy * 0.5 + pinH * 0.45, zs * pzOff, pinD, pinH, pinD, chrome, { edgeRgba: subEdge });
          }
        }
        return;
      }

      // Default Fallback Box
      addLocal('box', 0, 0, 0, sx, sy, sz, baseRgb, { edgeRgba });
    }

    // ==================== Collect All 3D Primitives ====================
    collect3DPrimitives() {
      const opaque = [];
      const translucent = [];
      const layout = this.layout;
      const frame = this.frame;
      const specById = new Map((layout?.nodes || []).map(s => [s.id, s]));

      if (frame?.nodes) {
        for (const n of frame.nodes) {
          const spec = specById.get(n.id);
          const isPrimarySel = this.selected?.type === 'node' && this.selected?.id === n.id;
          const isMultiSel = this.multiSelectedNodeIds.has(n.id);
          const isGhostHost = this.ghostSpec?.hostNodeId === n.id;
          const isSpecial = isPrimarySel || isMultiSel || isGhostHost || n.isColliding;

          let fillHex = n.colorHex || '#334155';
          if (n.isColliding) fillHex = '#dc2626';

          const edgeRgba = n.isColliding
            ? [0.99, 0.94, 0.54, 1.0]
            : isGhostHost
              ? [0.29, 0.87, 0.50, 1.0]
              : isPrimarySel
                ? [0.22, 0.74, 0.97, 1.0]
                : isMultiSel
                  ? [0.75, 0.52, 0.99, 1.0]
                  : [0.52, 0.60, 0.70, 0.62];

          const baseRgb = this.hexToRgb01(fillHex);

          if (n.collisionRole === 'ClampJaw' && n.symmetricJawCurrentSpanMm > 0.01) {
            const rad = ((n.yawDeg || 0) * Math.PI) / 180.0;
            const ox = Math.cos(rad) * n.symmetricJawCurrentSpanMm;
            const oz = Math.sin(rad) * n.symmetricJawCurrentSpanMm;
            for (const sgn of [-1, 1]) {
              this.emitComponentParts(opaque, {
                kind: n.kind,
                collisionRole: n.collisionRole,
                stationRole: n.stationRole,
                motionAxisVec: spec?.motion?.axisVector,
                jawSideSign: sgn,
                cx: n.worldCenterMm.x + sgn * ox,
                cy: n.worldCenterMm.y,
                cz: n.worldCenterMm.z + sgn * oz,
                sx: n.sizeMm.x, sy: n.sizeMm.y, sz: n.sizeMm.z,
                yawDeg: n.yawDeg || 0,
                baseRgb,
                edgeRgba,
                isActiveSignal: !!n.isActiveSignal,
                isSelectedOrSpecial: isSpecial
              });
            }
          } else {
            this.emitComponentParts(opaque, {
              kind: n.kind,
              collisionRole: n.collisionRole,
              stationRole: n.stationRole,
              motionAxisVec: spec?.motion?.axisVector,
              cx: n.worldCenterMm.x,
              cy: n.worldCenterMm.y,
              cz: n.worldCenterMm.z,
              sx: n.sizeMm.x, sy: n.sizeMm.y, sz: n.sizeMm.z,
              yawDeg: n.yawDeg || 0,
              baseRgb,
              edgeRgba,
              isActiveSignal: !!n.isActiveSignal,
              isSelectedOrSpecial: isSpecial
            });

            // Show crisp 1:1mm AABB wireframe cage around selected or colliding node!
            if (isPrimarySel || n.isColliding) {
              opaque.push({
                shape: 'box',
                orient: 'y',
                cx: n.worldCenterMm.x,
                cy: n.worldCenterMm.y,
                cz: n.worldCenterMm.z,
                sx: n.sizeMm.x + 0.6,
                sy: n.sizeMm.y + 0.6,
                sz: n.sizeMm.z + 0.6,
                yawDeg: n.yawDeg || 0,
                rgba: [0, 0, 0, 0],
                edgeRgba,
                edgesOnly: true
              });
            }
          }
        }
      }

      // Physical 3D Workpiece (Layered Substrate + Active Die/Cell + Pin-1 Fiducial)
      if (frame?.workpiece) {
        const wp = frame.workpiece;
        const wpHex = wp.state === 'DroppedFault' ? '#ef4444'
          : wp.state === 'PickedByTool' ? '#0ea5e9'
          : wp.state === 'PlacedAtTarget' ? '#22c55e'
          : '#38bdf8';
        const rgb = this.hexToRgb01(wpHex);
        const wc = wp.worldCenterMm, ws = wp.sizeMm, wyaw = wp.yawDeg || 0;
        const rad = (wyaw * Math.PI) / 180.0;
        const c = Math.cos(rad), s = Math.sin(rad);

        opaque.push({
          shape: 'box', orient: 'y',
          cx: wc.x, cy: wc.y - ws.y * 0.16, cz: wc.z,
          sx: ws.x, sy: ws.y * 0.68, sz: ws.z,
          yawDeg: wyaw, rgba: [rgb[0], rgb[1], rgb[2], 1.0], edgeRgba: [1, 1, 1, 0.95]
        });
        opaque.push({
          shape: 'box', orient: 'y',
          cx: wc.x, cy: wc.y + ws.y * 0.34, cz: wc.z,
          sx: ws.x * 0.78, sy: ws.y * 0.32, sz: ws.z * 0.78,
          yawDeg: wyaw, rgba: [0.88, 0.93, 0.98, 1.0], edgeRgba: [0.4, 0.5, 0.6, 0.8]
        });
        // Gold corner orientation mark
        const fx = ws.x * 0.28, fz = ws.z * 0.28;
        opaque.push({
          shape: 'cyl', orient: 'y',
          cx: wc.x + fx * c - fz * s, cy: wc.y + ws.y * 0.52, cz: wc.z + fx * s + fz * c,
          sx: Math.max(2.5, ws.x * 0.12), sy: 0.8, sz: Math.max(2.5, ws.z * 0.12),
          yawDeg: wyaw, rgba: [0.98, 0.78, 0.15, 1.0], edgeRgba: [0.98, 0.78, 0.15, 1.0]
        });
      }

      // Safe-Z Plane
      if (this.showSafety && layout?.safetyZones) {
        for (const sz of layout.safetyZones) {
          if (!sz.enabled) continue;
          const py = sz.safeClearanceYmm || sz.centerMm.y;
          translucent.push({
            shape: 'box', orient: 'y',
            cx: sz.centerMm.x, cy: py, cz: sz.centerMm.z,
            sx: sz.sizeMm.x, sy: 0.4, sz: sz.sizeMm.z,
            yawDeg: 0,
            rgba: [0.96, 0.62, 0.04, 0.08],
            edgeRgba: [0.98, 0.75, 0.14, 0.75],
            unlit: true
          });
        }
      }

      // Virtual Photo-Sensors: Translucent Detection Zone + Emitter/Receiver Heads + Laser Beam!
      if (this.showSensors && layout?.sensors) {
        for (const s of layout.sensors) {
          if (!s.enabled) continue;
          const liveS = frame?.sensors?.find(x => x.sensorId === s.id);
          const wc = liveS?.worldCenterMm || s.centerMm;
          const syaw = liveS?.yawDeg || 0;
          const trig = !!liveS?.triggered;
          const isSel = this.selected?.type === 'sensor' && this.selected?.id === s.id;

          const rad = (syaw * Math.PI) / 180.0;
          const cosT = Math.cos(rad), sinT = Math.sin(rad);
          const halfSpanZ = s.sizeMm.z * 0.5;
          const beamRgb = trig ? [0.25, 0.95, 0.48] : [0.98, 0.24, 0.38];

          // Miniature Emitter & Receiver optical sensor heads at ±Z edges
          for (const sgn of [-1, 1]) {
            const oz = sgn * (halfSpanZ - 2.2);
            opaque.push({
              shape: 'box', orient: 'y',
              cx: wc.x - oz * sinT, cy: wc.y, cz: wc.z + oz * cosT,
              sx: 5.5, sy: Math.min(11, s.sizeMm.y * 0.72), sz: 4.4,
              yawDeg: syaw,
              rgba: [0.12, 0.17, 0.26, 1.0],
              edgeRgba: isSel ? [0.99, 0.88, 0.28, 1.0] : [0.45, 0.55, 0.68, 0.85]
            });
          }
          // Glowing optical laser beam across the sensing gap
          translucent.push({
            shape: 'cyl', orient: 'z',
            cx: wc.x, cy: wc.y, cz: wc.z,
            sx: 1.6, sy: 1.6, sz: Math.max(4, s.sizeMm.z - 8),
            yawDeg: syaw,
            rgba: [beamRgb[0], beamRgb[1], beamRgb[2], 0.88],
            edgeRgba: [beamRgb[0], beamRgb[1], beamRgb[2], 0.0],
            unlit: true
          });
          // Translucent detection AABB zone
          translucent.push({
            shape: 'box', orient: 'y',
            cx: wc.x, cy: wc.y, cz: wc.z,
            sx: s.sizeMm.x, sy: s.sizeMm.y, sz: s.sizeMm.z,
            yawDeg: syaw,
            rgba: trig ? [0.13, 0.77, 0.37, 0.16] : [0.02, 0.71, 0.83, 0.08],
            edgeRgba: isSel ? [0.99, 0.88, 0.28, 1.0] : (trig ? [0.29, 0.87, 0.50, 0.85] : [0.13, 0.83, 0.93, 0.55]),
            unlit: true
          });
        }
      }

      // Cursor Ghost Placement Preview (Renders actual 3D component silhouette in translucent cyan!)
      if (this.ghostSpec?.worldPos) {
        const gp = this.ghostSpec.worldPos;
        const gs = this.ghostSpec.sizeMm || { x: 60, y: 20, z: 60 };
        if (this.ghostSpec.kind && this.ghostSpec.kind !== 'Sensor') {
          this.emitComponentParts(translucent, {
            kind: this.ghostSpec.kind,
            collisionRole: 'None',
            stationRole: 'None',
            motionAxisVec: { x: 1, y: 0, z: 0 },
            cx: gp.x, cy: gp.y, cz: gp.z,
            sx: gs.x, sy: gs.y, sz: gs.z,
            yawDeg: this.ghostSpec.yawDeg || 0,
            baseRgb: [0.14, 0.82, 0.94],
            alpha: 0.42,
            edgeRgba: [0.45, 0.93, 0.99, 0.95],
            isSelectedOrSpecial: true
          });
        } else {
          translucent.push({
            shape: 'box', orient: 'y',
            cx: gp.x, cy: gp.y, cz: gp.z,
            sx: gs.x, sy: gs.y, sz: gs.z,
            yawDeg: this.ghostSpec.yawDeg || 0,
            rgba: [0.13, 0.83, 0.93, 0.30],
            edgeRgba: [0.40, 0.91, 0.98, 1.0],
            unlit: true
          });
        }
      }

      return { opaque, translucent };
    }

    // ==================== Right-Handed Analytical Turntable Camera ====================
    getCameraBasis(pane) {
      const ca = Math.cos(pane.azimuth), sa = Math.sin(pane.azimuth);
      const ce = Math.cos(pane.elevation), se = Math.sin(pane.elevation);
      const right = { x: ca,       y: 0,  z: -sa };
      const up    = { x: -sa * se, y: ce, z: -ca * se };
      const back  = { x: sa * ce,  y: se, z: ca * ce };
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
      const py = (pane.y + pane.h * 0.5) - my;

      if (pane.orthoMode) {
        const pxPerMm = mats.focalPx;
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

      const updatedRect = { ...paneRect, distance: pState.distance, orthoZoom: pState.orthoZoom };
      const after = before ? this.rayIntersectPlane(mx, my, updatedRect, planeMode, refPt) : null;
      if (before && after) {
        const maxShift = 250;
        pState.target.x += Math.max(-maxShift, Math.min(maxShift, before.x - after.x));
        pState.target.y += Math.max(-maxShift, Math.min(maxShift, before.y - after.y));
        pState.target.z += Math.max(-maxShift, Math.min(maxShift, before.z - after.z));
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

        if (this.ghostSpec && e.button === 2) {
          if (this.callbacks.onGhostCancel) this.callbacks.onGhostCancel();
          return;
        }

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

        if (e.button === 2 || e.button === 1 || this.spaceKeyDown) {
          this.dragMode = 'pan';
          return;
        }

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
          const inside = mx >= 0 && my >= 0 && mx <= rect.width && my <= rect.height;
          let hov = null;
          if (inside) {
            const pane = this.getPaneAt(mx, my);
            const g = pane ? this.pickGizmoHandle(mx, my, pane.id) : null;
            this.canvas.classList.toggle('scale-cursor', g?.kind === 'scale');
            this.canvas.classList.toggle('move-cursor', g?.kind === 'planar' || g?.kind === 'axis');
            hov = pane ? this.findHitObject(mx, my, pane) : null;
          }
          const prevMouse = this.mouseScreen;
          this.mouseScreen = inside ? { x: mx, y: my } : null;
          const hovChanged = (hov?.type !== this.hovered?.type) || (hov?.id !== this.hovered?.id);
          this.hovered = hov;
          // 호버 대상이 바뀌거나, 티칭점 근접 라벨 갱신을 위해 캔버스 안/밖 전환 시 다시 그림
          if (hovChanged || (!!prevMouse !== !!this.mouseScreen) || (inside && this.showTeaching)) this.render();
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
          const upSign = Math.cos(paneState.elevation) >= 0 ? 1 : -1;
          paneState.azimuth -= dx * orbitSpeed * upSign;
          paneState.elevation += dy * orbitSpeed;
          paneState.title = paneState.orthoMode ? '3D ORBIT (직교투영)' : '3D ORBIT (원근투영)';
        }
        this.render();
      });

      window.addEventListener('mouseup', e => {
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

    // ==================== WebGL Multi-Pane Render Pass ====================
    renderWebGL(totalW, totalH, dpr, primLists, paneMats) {
      if (!this.glState) return;
      const { gl, prog, aPos, aNorm, uViewProj, uModel, uNormMat, uColor, uLightMode, prims, dynLineVbo, identityMat4, identityMat3 } = this.glState;

      const pw = Math.floor(totalW * dpr);
      const ph = Math.floor(totalH * dpr);
      if (this.glCanvas.width !== pw || this.glCanvas.height !== ph) {
        this.glCanvas.width = pw;
        this.glCanvas.height = ph;
      }

      gl.disable(gl.SCISSOR_TEST);
      gl.viewport(0, 0, pw, ph);
      gl.clearColor(0.024, 0.039, 0.075, 1.0);
      gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);

      gl.useProgram(prog);
      gl.enable(gl.DEPTH_TEST);
      gl.depthFunc(gl.LEQUAL);
      gl.enable(gl.SCISSOR_TEST);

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

      const drawPrimitiveList = (list, writeDepth) => {
        gl.depthMask(writeDepth);
        for (const item of list) {
          const geom = prims[item.shape] || prims.box;
          const tf = this.buildPrimitiveTransform(item.cx, item.cy, item.cz, item.sx, item.sy, item.sz, item.yawDeg, item.orient);
          gl.uniformMatrix4fv(uModel, false, tf.model);
          gl.uniformMatrix3fv(uNormMat, false, tf.normMat);

          if (!item.edgesOnly) {
            gl.enable(gl.POLYGON_OFFSET_FILL);
            gl.polygonOffset(1.0, 1.0);
            gl.bindBuffer(gl.ARRAY_BUFFER, geom.mesh.buf);
            gl.enableVertexAttribArray(aPos);
            gl.vertexAttribPointer(aPos, 3, gl.FLOAT, false, 24, 0);
            gl.enableVertexAttribArray(aNorm);
            gl.vertexAttribPointer(aNorm, 3, gl.FLOAT, false, 24, 12);
            gl.uniform1f(uLightMode, item.unlit ? 0.0 : 1.0);
            gl.uniform4fv(uColor, item.rgba);
            gl.drawArrays(gl.TRIANGLES, 0, geom.mesh.count);
            gl.disable(gl.POLYGON_OFFSET_FILL);
          }

          if (item.edgeRgba && item.edgeRgba[3] > 0.02) {
            gl.bindBuffer(gl.ARRAY_BUFFER, geom.edges.buf);
            gl.enableVertexAttribArray(aPos);
            gl.vertexAttribPointer(aPos, 3, gl.FLOAT, false, 24, 0);
            gl.enableVertexAttribArray(aNorm);
            gl.vertexAttribPointer(aNorm, 3, gl.FLOAT, false, 24, 12);
            gl.uniform1f(uLightMode, 0.0);
            gl.uniform4fv(uColor, item.edgeRgba);
            gl.drawArrays(gl.LINES, 0, geom.edges.count);
          }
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
        gl.uniformMatrix4fv(uModel, false, identityMat4);
        gl.uniformMatrix3fv(uNormMat, false, identityMat3);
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

        gl.disable(gl.BLEND);
        drawPrimitiveList(primLists.opaque, true);

        gl.enable(gl.BLEND);
        gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
        gl.depthMask(false);
        drawRawLines(gridLines, [0.22, 0.74, 0.97, 0.14]);
        drawRawLines(axisLinesX, [0.97, 0.44, 0.44, 0.55]);
        drawRawLines(axisLinesZ, [0.38, 0.65, 0.98, 0.48]);

        const eye = mats.basis.eye;
        const sortedTrans = [...primLists.translucent].sort((a, b) => {
          const da = (a.cx - eye.x) ** 2 + (a.cy - eye.y) ** 2 + (a.cz - eye.z) ** 2;
          const db = (b.cx - eye.x) ** 2 + (b.cy - eye.y) ** 2 + (b.cz - eye.z) ** 2;
          return db - da;
        });
        drawPrimitiveList(sortedTrans, false);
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

      const primLists = this.collect3DPrimitives();

      if (this.glState) {
        this.renderWebGL(totalW, totalH, dpr, primLists, paneMats);
      }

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

      const halfZ = Math.max(180, (this.layout?.gridExtentZMm || 340) * 0.5);
      const maxX = Math.max(540, (this.layout?.gridExtentXMm || 560) - 40);
      ctx.fillStyle = '#64748b';
      ctx.font = '10px Consolas, monospace';
      ctx.textAlign = 'center';
      for (let x = -100; x <= maxX; x += 100) {
        const pt = this.projectInPane(x, 0, halfZ + 10, pane, vp);
        if (!pt.behind) ctx.fillText(`${x}mm`, pt.sx, pt.sy);
      }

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

      this.drawStationAndTeachingMarkers(ctx, pane, vp);

      if (this.showDims && this.selected) {
        this.drawLiveCadDimensions(ctx, pane, mats);
      }

      if (this.ghostSpec?.worldPos) {
        const gp = this.ghostSpec.worldPos;
        const pt = this.projectInPane(gp.x, gp.y + (this.ghostSpec.sizeMm?.y || 20) * 0.5 + 12, gp.z, pane, vp);
        if (!pt.behind) {
          const hostTxt = this.ghostSpec.hostNodeName ? ` 🔗부모:${this.ghostSpec.hostNodeName}` : ' (바닥 Y=0 밀착)';
          this.drawLabelPill(ctx, pt.sx, pt.sy, `${this.ghostSpec.label} [${gp.x.toFixed(0)}, ${gp.y.toFixed(0)}, ${gp.z.toFixed(0)}mm]${hostTxt}`, '#0e7490', '#ecfeff');
        }
      }

      this.drawSelectedGizmoAndScaleGrips(ctx, pane, mats);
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
        const isSel = id => (this.selected?.type === 'node' && this.selected.id === id) || this.multiSelectedNodeIds.has(id);
        const isHov = id => this.hovered?.type === 'node' && this.hovered.id === id;
        for (const n of this.frame.nodes) {
          // 라벨 겹침 방지: 선택·호버·충돌 중인 부품만 이름을 표시한다
          if (!(isSel(n.id) || isHov(n.id) || n.isColliding)) continue;
          if (n.kind === 'BaseFrame' && !isSel(n.id)) continue;
          {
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

        // 티칭점 이름은 마우스가 가까이 있거나 부품을 드래그 중일 때만 표시
        const near = this.mouseScreen && Math.hypot(this.mouseScreen.x - p.sx, this.mouseScreen.y - p.sy) < 36;
        if (!near && !this.dragMode) continue;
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
