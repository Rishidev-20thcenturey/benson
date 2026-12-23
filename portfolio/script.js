// The page is one long painting. Tens of thousands of brush strokes sit on a fixed canvas.
// Scrolling moves them from noise to picture to picture. Plain WebGL2, no libraries.
(() => {
  const ADAPT = true; // drop strokes when the device is slow
  const root = document.documentElement;
  const canvas = document.getElementById('paint');
  const calm = matchMedia('(prefers-reduced-motion: reduce)');
  const narrow = matchMedia('(max-width: 820px)');

  // rect: where the picture sits on screen (x0, y0, x1, y1). focus: what to keep when cropping.
  // shade: how much the background colour covers the left, bottom and whole picture, so text stays readable.
  // sharp: 1 lets the real screenshot appear out of the paint.
  const full = [-0.03, -0.03, 1.03, 1.03];
  const top = [-0.03, -0.03, 1.03, 0.6];
  const right = [0.4, -0.03, 1.03, 1.03];
  const low = [0, 1, 0];
  const scenes = {
    ocean:      { src: 'ray-ocean',     bg: '#0b1f42', rect: full,  focus: [.5, .42], shade: [0, .8, 0] , small: { shade: [0, .9, 0] } },
    noise:      { src: 'ray-ocean',     bg: '#17132c', rect: full,  focus: [.5, .5],  shade: [.55, 0, .1], noise: 1, small: { shade: [.3, 0, .35] } },
    dunes:      { src: 'ray-dunes',     bg: '#451804', rect: right, focus: [.5, .5],  shade: [0, 0, 0], small: { rect: top, shade: low } },
    glacier:    { src: 'ray-glacier',   bg: '#17303a', rect: right, focus: [.5, .5],  shade: [0, 0, 0], small: { rect: top, shade: low } },
    autumn:     { src: 'ray-autumn',    bg: '#520f07', rect: right, focus: [.5, .5],  shade: [0, 0, 0], small: { rect: top, shade: low } },
    watercolor: { src: 'ray-watercolor', bg: '#4e0c36', rect: right, focus: [.5, .5], shade: [0, 0, 0], small: { rect: top, shade: low } },
    companion:  { src: 'companion',     bg: '#2e1730', rect: [-0.03, -0.03, .53, 1.03], focus: [.5, .5], shade: [0, 0, 0], sharp: 1, small: { rect: top, focus: [.5, .45], shade: low } },
    spring:     { src: 'hanami-spring', bg: '#1d2350', rect: [.3, -0.03, 1.03, 1.03], focus: [.56, .45], shade: [.6, 0, 0], sharp: 1, small: { rect: top, focus: [.5, .45], shade: low } },
    maple:      { src: 'hanami-autumn', bg: '#4a1d10', rect: [.3, -0.03, 1.03, 1.03], focus: [.52, .45], shade: [.6, 0, 0], sharp: 1, small: { rect: top, focus: [.5, .45], shade: low } },
    kart:       { src: 'turbo-kart',    bg: '#0f3a2c', rect: [.42, -0.03, 1.03, 1.03], focus: [.47, .5], shade: [0, 0, 0], sharp: 1, small: { rect: top, shade: low } },
    forest:     { src: 'ray-forest',    bg: '#0c2915', rect: full,  focus: [.5, .4],  shade: [.7, .3, .25], small: { shade: [.2, .6, .3] } },
  };
  const rgb = (h) => [1, 3, 5].map((i) => parseInt(h.substr(i, 2), 16) / 255);

  const gl = canvas.getContext('webgl2', { antialias: false, alpha: false, powerPreference: 'high-performance' });
  if (!gl) return copyEmail();

  const shared = `
    float hash(vec2 p) {
      uvec2 q = floatBitsToUint(p) * 1664525u + 1013904223u;
      q.x += q.y * 1664525u; q.y += q.x * 1664525u; q ^= q >> 16u;
      q.x += q.y * 1664525u; q.y += q.x * 1664525u; q ^= q >> 16u;
      return float(q.x >> 8) / 16777216.;
    }
    float soft(vec2 p) {
      vec2 i = floor(p), f = fract(p); f = f * f * (3. - 2. * f);
      return mix(mix(hash(i), hash(i + vec2(1, 0)), f.x), mix(hash(i + vec2(0, 1)), hash(i + 1.), f.x), f.y);
    }
    // 1 inside the picture, falling to 0 along any edge that is visible on screen.
    float inside(vec2 uv, vec4 r, float rough) {
      float d = 1.;
      if (r.x > 0.) d = min(d, uv.x * (r.z - r.x));
      if (r.y > 0.) d = min(d, uv.y * (r.w - r.y));
      if (r.z < 1.) d = min(d, (1. - uv.x) * (r.z - r.x));
      if (r.w < 1.) d = min(d, (1. - uv.y) * (r.w - r.y));
      return smoothstep(0., .05, d - rough * .11);
    }
    vec3 shadeTo(vec3 c, vec3 bg, vec3 s, vec2 p) {
      float k = s.x * (1. - smoothstep(.12, .62, p.x)) + s.y * smoothstep(.36, .92, p.y) + s.z;
      k = max(k, .78 * (1. - smoothstep(.02, .15, p.y)));
      return mix(c, bg, clamp(k, 0., .94));
    }`;

  const strokeVS = `#version 300 es
    precision highp float; precision highp sampler2D;
    layout(location = 0) in vec4 a; // home position, layer, seed
    uniform sampler2D A, B;
    uniform vec4 rectA, rectB, cropA, cropB;
    uniform vec3 bg, shadeA, shadeB;
    uniform vec2 res, ptr, look, quiet;
    uniform float m, time, push, space, hold, calm;
    out vec4 col; out vec3 rot;
    ${shared}
    float lum(vec3 c) { return dot(c, vec3(.3, .59, .11)); }
    vec4 read(sampler2D t, vec4 crop, vec2 uv, float lod) { return textureLod(t, uv * crop.xy + crop.zw, lod); }
    vec3 grain(vec2 p) { return vec3(hash(p), hash(p + 3.1), hash(p + 7.7)); }
    void main() {
      vec3 r = vec3(a.w, hash(a.xy + 1.7), hash(a.yx + 9.2));
      // Strokes leave one after another, sweeping across the picture.
      float wave = mix(r.x, a.x * .6 + (1. - a.y) * .4, .55);
      float k = calm > .5 ? m : smoothstep(0., 1., clamp(m * 1.7 - wave * .7, 0., 1.));
      float mixT = smoothstep(.3, .7, k);
      vec3 cA = read(A, cropA, a.xy, 1.).rgb, cB = read(B, cropB, a.xy, 1.).rgb;
      vec3 c = mix(cA, cB, mixT);
      vec4 rect = mix(rectA, rectB, k);
      float n = clamp(max(mix(quiet.x, quiet.y, k), calm > .5 ? 0. : 4. * k * (1. - k) * .62), 0., 1.);

      // Follow the shapes in the picture, the way a painter would.
      float e = .012;
      vec2 g;
      if (mixT < .5) g = vec2(lum(read(A, cropA, a.xy + vec2(e, 0), 3.).rgb) - lum(read(A, cropA, a.xy - vec2(e, 0), 3.).rgb),
                              lum(read(A, cropA, a.xy + vec2(0, e), 3.).rgb) - lum(read(A, cropA, a.xy - vec2(0, e), 3.).rgb));
      else           g = vec2(lum(read(B, cropB, a.xy + vec2(e, 0), 3.).rgb) - lum(read(B, cropB, a.xy - vec2(e, 0), 3.).rgb),
                              lum(read(B, cropB, a.xy + vec2(0, e), 3.).rgb) - lum(read(B, cropB, a.xy - vec2(0, e), 3.).rgb));
      float flow = soft(a.xy * 5.) * 3.1 - .8;
      float ang = mix(flow, atan(g.y, g.x) + 1.5708, smoothstep(.01, .06, length(g))) + (r.y - .5) * .5;

      vec2 p = mix(rect.xy, rect.zw, a.xy);
      float z = (lum(c) - .4) * 1.4 + a.z * .25;           // bright paint sits closer
      vec2 mid = (rect.xy + rect.zw) * .5;
      p = mid + (p - mid) * (1. + .05 * hold * (1. + z));
      p += look * z * .022 * (1. - calm);
      p += (1. - calm) * .0022 * vec2(sin(time * .7 + a.y * 17. + r.x * 3.), cos(time * .6 + a.x * 15. + r.y * 3.));

      // Noise: every stroke drifts to its own random place with a random colour.
      vec2 far = vec2(r.y, r.z) * 1.24 - .12;
      far += .03 * vec2(sin(time * .22 + r.x * 40.), cos(time * .19 + r.y * 40.)) * (1. - calm);
      far += look * (r.x - .3) * .05;
      vec2 swirl = vec2(soft(a.xy * 3. + 4.) - .5, soft(a.xy * 3. + 11.) - .5);
      p = mix(p, far, n * n * .9) + swirl * n * (1. - n) * .9;
      vec3 speck = mix(bg * 1.5, grain(a.xy * 91.) * vec3(1., .9, 1.1), .75);
      c = mix(c, speck, smoothstep(.15, 1., n) * .92);

      // The pointer parts the top layers and shows the underpainting.
      vec2 asp = vec2(res.x / res.y, 1.), d = (p - ptr) * asp;
      float near = exp(-dot(d, d) / .014) * push * (.12 + a.z);
      p += normalize(d + 1e-4) / asp * near * .11;
      ang += near * 1.5;

      float size = a.z < .25 ? 11. : a.z < .6 ? 3.7 : 2.1;
      size *= mix(.75, 1.3, r.z);
      size = mix(size, 1.1 + 2.2 * r.z * r.z * r.z, smoothstep(.1, .9, n));
      size *= mix(inside(a.xy, rect, r.x), 1., n);
      c *= .9 + .2 * r.y;
      col = vec4(shadeTo(c, bg, mix(shadeA, shadeB, k), p), 1.);
      rot = vec3(cos(ang), sin(ang), r.x * 60.);
      gl_Position = vec4(p.x * 2. - 1., 1. - p.y * 2., 0, 1);
      gl_PointSize = size * space;
      if (size < .05) gl_Position = vec4(3, 3, 0, 1);
    }`;
  const strokeFS = `#version 300 es
    precision highp float;
    in vec4 col; in vec3 rot; out vec4 o;
    ${shared}
    void main() {
      vec2 q = gl_PointCoord * 2. - 1.;
      vec2 s = vec2(q.x * rot.x + q.y * rot.y, -q.x * rot.y + q.y * rot.x);
      if (length(vec2(s.x, s.y * 2.3)) - .25 * abs(s.x) > .96) discard;
      float hair = soft(vec2(s.x * 1.2 + rot.z, s.y * 9. + rot.z)); // bristles
      float edge = length(vec2(s.x, s.y * 2.3)) + (hair - .5) * .5 * abs(s.x);
      float a = 1. - smoothstep(.78, .96, edge);
      if (a < .02) discard;
      o = vec4(col.rgb * (.88 + .24 * hair) + .035 * smoothstep(.1, -.35, s.y), a);
    }`;
  const sharpVS = `#version 300 es
    layout(location = 0) in vec2 a; uniform vec4 rect; uniform float hold; out vec2 uv, p;
    void main() { uv = a; p = mix(rect.xy, rect.zw, a); vec2 c = (rect.xy + rect.zw) * .5; p = c + (p - c) * (1. + .05 * hold);
      gl_Position = vec4(p.x * 2. - 1., 1. - p.y * 2., 0, 1); }`;
  const sharpFS = `#version 300 es
    precision highp float;
    in vec2 uv, p; out vec4 o;
    uniform sampler2D A; uniform vec4 rect, crop; uniform vec3 bg, shade; uniform float amount, push; uniform vec2 ptr, res;
    ${shared}
    void main() {
      float grainy = .65 * soft(uv * vec2(9., 14.)) + .35 * soft(uv * vec2(60., 38.));
      float a = smoothstep(grainy - .06, grainy + .06, amount * 1.2 - .1);
      vec2 d = (p - ptr) * vec2(res.x / res.y, 1.);
      a *= 1. - smoothstep(.25, .6, exp(-dot(d, d) / .02) * push + (grainy - .5) * .3);
      a *= inside(uv, rect, .25 + .75 * soft(uv * vec2(26., 40.)));
      o = vec4(shadeTo(texture(A, uv * crop.xy + crop.zw).rgb, bg, shade, p), a);
    }`;

  function program(vs, fs) {
    const pr = gl.createProgram();
    for (const [type, src] of [[gl.VERTEX_SHADER, vs], [gl.FRAGMENT_SHADER, fs]]) {
      const sh = gl.createShader(type);
      gl.shaderSource(sh, src); gl.compileShader(sh); gl.attachShader(pr, sh);
      if (!gl.getShaderParameter(sh, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(sh));
    }
    gl.linkProgram(pr);
    if (!gl.getProgramParameter(pr, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(pr));
    const u = {};
    for (let i = 0; i < gl.getProgramParameter(pr, gl.ACTIVE_UNIFORMS); i++) {
      const name = gl.getActiveUniform(pr, i).name;
      u[name] = gl.getUniformLocation(pr, name);
    }
    return { pr, u };
  }
  let stroke, sharp;
  try { stroke = program(strokeVS, strokeFS); sharp = program(sharpVS, sharpFS); }
  catch (err) { console.warn('Paint is off:', err.message); return copyEmail(); }

  // Strokes: big underpainting first, fine detail last.
  const MAX = 96000;
  let count = narrow.matches ? 46000 : MAX;
  const layers = [[.07, 0], [.27, .4], [.66, 1]];
  let vao, total;
  function buildStrokes() {
    const data = new Float32Array(count * 4);
    const aspect = innerWidth / innerHeight;
    let i = 0;
    for (const [part, layer] of layers) {
      const cols = Math.round(Math.sqrt(count * part * aspect)), rows = Math.floor(count * part / cols);
      const spots = new Uint32Array(cols * rows).map((_, k) => k);
      for (let k = spots.length - 1; k > 0; k--) { const j = Math.random() * (k + 1) | 0; [spots[k], spots[j]] = [spots[j], spots[k]]; }
      for (const s of spots) {
        data[i++] = (s % cols + Math.random()) / cols;
        data[i++] = ((s / cols | 0) + Math.random()) / rows;
        data[i++] = layer;
        data[i++] = Math.random();
      }
    }
    total = i / 4;
    if (vao) gl.deleteVertexArray(vao);
    vao = gl.createVertexArray(); gl.bindVertexArray(vao);
    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
    gl.bufferData(gl.ARRAY_BUFFER, data.subarray(0, i), gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0); gl.vertexAttribPointer(0, 4, gl.FLOAT, false, 0, 0);
  }
  buildStrokes();
  const quad = gl.createVertexArray(); gl.bindVertexArray(quad);
  gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
  gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([0, 0, 1, 0, 0, 1, 1, 1]), gl.STATIC_DRAW);
  gl.enableVertexAttribArray(0); gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
  gl.enable(gl.BLEND); gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);

  // Pictures. Until one has loaded, its scene is a flat wash of its background colour.
  const pictures = {};
  function picture(src, bg) {
    if (pictures[src]) return pictures[src];
    const pic = pictures[src] = { tex: gl.createTexture(), aspect: 1, ready: null };
    gl.bindTexture(gl.TEXTURE_2D, pic.tex);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, 1, 1, 0, gl.RGBA, gl.UNSIGNED_BYTE, new Uint8Array([...rgb(bg).map((v) => v * 340), 255]));
    const img = new Image();
    img.src = `assets/${src}.webp`;
    pic.ready = img.decode().then(() => {
      pic.aspect = img.width / img.height;
      gl.bindTexture(gl.TEXTURE_2D, pic.tex);
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, img);
      gl.generateMipmap(gl.TEXTURE_2D);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
      wake();
    }).catch(() => {});
    return pic;
  }

  // Turn the page into a list of stops: this scene holds from y0 to y1.
  let stops = [], texts = [];
  let W = 0, H = 0, detail = 1;
  const textTop = {}, textRight = {}; // where each scene's text sits, as a share of the screen
  function measure() {
    W = canvas.clientWidth; H = canvas.clientHeight;
    const dpr = Math.min(devicePixelRatio || 1, 1.5, Math.sqrt(3e6 / (W * H))) * detail;
    const cw = Math.round(W * dpr), ch = Math.round(H * dpr);
    if (canvas.width !== cw || canvas.height !== ch) { canvas.width = cw; canvas.height = ch; }
    stops = []; texts = [];
    for (const sec of document.querySelectorAll('[data-scenes]')) {
      const names = sec.dataset.scenes.split(' ');
      const y = sec.offsetTop, span = Math.max(0, sec.offsetHeight - sec.firstElementChild.offsetHeight);
      const slot = span / (names.length + (names.length - 1) * .8); // holds, with shorter changes between
      const ends = [...sec.querySelectorAll('h2, .lead, .small, .links')].map((el) => {
        const r = document.createRange(); r.selectNodeContents(el); return r.getBoundingClientRect().right;
      });
      for (const name of names) {
        textTop[name] = sec.querySelector('.copy').offsetTop / H;
        textRight[name] = Math.max(0, ...ends) / W;
      }
      texts.push({ el: sec.querySelector('.copy'), y0: y, y1: y + span, pin: sec.firstElementChild.offsetHeight });
      names.forEach((name, i) => stops.push({ name, y0: y + i * slot * 1.8, y1: y + i * slot * 1.8 + slot }));
    }
    wake();
  }
  function scene(name) {
    const s = { ...scenes[name], ...(narrow.matches && scenes[name].small) };
    // The picture always stops where the text starts: beside it on wide screens, above it on phones.
    if (s.rect[0] > 0) s.rect = [Math.max(s.rect[0], textRight[name] - .015), ...s.rect.slice(1)];
    if (s.rect === top) s.rect = [top[0], top[1], top[2], Math.max(.2, textTop[name] - .005)];
    return s;
  }
  function crop(s, pic) {
    const want = ((s.rect[2] - s.rect[0]) * W) / ((s.rect[3] - s.rect[1]) * H);
    const sx = Math.min(1, want / pic.aspect), sy = Math.min(1, pic.aspect / want);
    const at = (size, f) => Math.min(1 - size, Math.max(0, f - size / 2));
    return [sx, sy, at(sx, s.focus[0]), at(sy, s.focus[1])];
  }

  const ptr = { x: .5, y: .5, tx: .5, ty: .5, push: 0 };
  addEventListener('pointermove', (e) => {
    const x = e.clientX / W, y = e.clientY / H;
    if (!calm.matches) ptr.push = Math.min(1, ptr.push + Math.hypot(x - ptr.tx, y - ptr.ty) * 9);
    ptr.tx = x; ptr.ty = y; wake();
  }, { passive: true });

  const steps = [...document.querySelectorAll('[data-go]')];
  steps.forEach((b) => b.addEventListener('click', () => {
    const s = stops.find((x) => x.name === b.dataset.go);
    scrollTo({ top: s.y0 + (s.y1 - s.y0) * .5, behavior: calm.matches ? 'auto' : 'smooth' });
  }));

  const ease = (t) => t * t * (3 - 2 * t);
  const clamp = (v) => Math.min(1, Math.max(0, v));
  const mix = (a, b, t) => a.map((v, i) => v + (b[i] - v) * t);
  let y = scrollY, last = 0, begun = 0, asked = false, now = '', slow = 0, seen = 0, spent = 0;
  const wake = () => { if (!asked && !document.hidden) { asked = true; requestAnimationFrame(frame); } };

  function frame(t) {
    asked = false;
    const dt = Math.min(.05, (t - last) / 1000 || .016);
    if (ADAPT && last && t - last < 400) {
      spent += t - last;
      if (++seen === 45) {
        slow = spent / seen > 25 ? slow + 1 : 0; seen = spent = 0;
        if (slow && detail > .5) { detail *= .8; count = Math.max(18000, count * .7 | 0); buildStrokes(); measure(); }
      }
    }
    last = t;
    const follow = calm.matches ? 1 : 1 - Math.exp(-dt * 9);
    y += (scrollY - y) * follow;
    if (Math.abs(scrollY - y) < .5) y = scrollY;
    ptr.x += (ptr.tx - ptr.x) * (1 - Math.exp(-dt * 12)); ptr.y += (ptr.ty - ptr.y) * (1 - Math.exp(-dt * 12));
    ptr.push *= Math.exp(-dt * 1.6);

    // Text fades through the noise between scenes.
    for (const s of texts) {
      const gone = Math.max((s.y0 - scrollY) / s.pin * 1.7 - .4, (scrollY - s.y1) / s.pin * 2.6);
      s.el.style.opacity = 1 - clamp(gone);
    }

    let i = 0;
    while (i < stops.length - 1 && y > stops[i + 1].y0) i++;
    const a = stops[i], b = stops[Math.min(i + 1, stops.length - 1)];
    const m = a === b ? 0 : clamp((y - a.y1) / (b.y0 - a.y1 || 1));
    const hold = a.y1 > a.y0 ? clamp((y - a.y0) / (a.y1 - a.y0)) : 0;
    const sA = scene(a.name), sB = scene(b.name);
    const pA = picture(sA.src, sA.bg), pB = picture(sB.src, sB.bg);
    const active = m < .5 ? a.name : b.name;
    if (active !== now) {
      now = active;
      steps.forEach((el) => el.dataset.go === now ? el.setAttribute('aria-current', 'true') : el.removeAttribute('aria-current'));
      document.querySelector('meta[name="theme-color"]').content = scenes[now].bg;
    }

    // Opening: the first painting forms out of noise.
    const intro = calm.matches ? 1 : begun ? clamp((t - begun) / 3400) : 0;
    const bg = mix(rgb(sA.bg), rgb(sB.bg), ease(m));
    gl.viewport(0, 0, canvas.width, canvas.height);
    gl.clearColor(...bg, 1); gl.clear(gl.COLOR_BUFFER_BIT);
    gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, pA.tex);
    gl.activeTexture(gl.TEXTURE1); gl.bindTexture(gl.TEXTURE_2D, pB.tex);

    let u = stroke.u;
    gl.useProgram(stroke.pr); gl.bindVertexArray(vao);
    gl.uniform1i(u.A, 0); gl.uniform1i(u.B, 1);
    gl.uniform4fv(u.rectA, sA.rect); gl.uniform4fv(u.rectB, sB.rect);
    gl.uniform4fv(u.cropA, crop(sA, pA)); gl.uniform4fv(u.cropB, crop(sB, pB));
    gl.uniform3fv(u.bg, bg); gl.uniform3fv(u.shadeA, sA.shade); gl.uniform3fv(u.shadeB, sB.shade);
    gl.uniform2f(u.res, W, H); gl.uniform2f(u.ptr, ptr.x, ptr.y);
    gl.uniform2f(u.look, ptr.x - .5, ptr.y - .5);
    gl.uniform2f(u.quiet, Math.max(sA.noise || 0, 1 - ease(intro)), sB.noise || 0);
    gl.uniform1f(u.m, m); gl.uniform1f(u.time, t / 1000 % 3600); gl.uniform1f(u.push, ptr.push);
    gl.uniform1f(u.space, Math.sqrt(canvas.width * canvas.height / total));
    gl.uniform1f(u.hold, calm.matches ? 0 : hold * (1 - ease(m))); gl.uniform1f(u.calm, calm.matches ? 1 : 0);
    gl.drawArrays(gl.POINTS, 0, total);

    // Then the real screenshot comes through the paint.
    const amount = (sA.sharp || 0) * (a.y1 > a.y0 ? ease(clamp((hold + .02) / .42)) : 1) * (1 - ease(clamp(m / .22)));
    if (amount > .01) {
      u = sharp.u;
      gl.useProgram(sharp.pr); gl.bindVertexArray(quad);
      gl.uniform1i(u.A, 0); gl.uniform4fv(u.rect, sA.rect); gl.uniform4fv(u.crop, crop(sA, pA));
      gl.uniform3fv(u.bg, bg); gl.uniform3fv(u.shade, sA.shade);
      gl.uniform1f(u.amount, amount); gl.uniform1f(u.push, ptr.push); gl.uniform1f(u.hold, calm.matches ? 0 : hold);
      gl.uniform2f(u.ptr, ptr.x, ptr.y); gl.uniform2f(u.res, W, H);
      gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
    }
    if (!calm.matches || y !== scrollY) wake();
  }

  root.classList.add('gl');
  measure();
  addEventListener('resize', measure);
  addEventListener('scroll', wake, { passive: true });
  calm.addEventListener('change', wake);
  document.addEventListener('visibilitychange', () => { last = 0; seen = spent = 0; wake(); });
  document.fonts?.ready.then(measure);
  canvas.addEventListener('webglcontextlost', () => root.classList.remove('gl'));
  picture('ray-ocean', scenes.ocean.bg).ready.then(() => {
    begun = performance.now(); last = 0; wake();
    for (const s of Object.values(scenes)) picture(s.src, s.bg);
  });
  copyEmail();

  function copyEmail() {
    const button = document.getElementById('copy');
    const status = document.getElementById('copied');
    if (!navigator.clipboard) return;
    button.hidden = false;
    button.addEventListener('click', async () => {
      try { await navigator.clipboard.writeText('rishirajc406@gmail.com'); status.textContent = 'Copied'; }
      catch { status.textContent = 'Couldn’t copy. Select the address instead.'; }
      setTimeout(() => { status.textContent = ''; }, 3000);
    });
  }
})();
