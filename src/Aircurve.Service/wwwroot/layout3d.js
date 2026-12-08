"use strict";
// The 3D view on the Lighting page: a case you can turn, with every lit part placed where it
// really sits. Positions follow the same rules as the service (LightLayout.cs), so what moves
// across the picture is what moves across the PC. Plain canvas, no libraries.

// Sizes are in case lengths (a mid tower is about 45 cm long), as in LightLayout.cs.
const LAYOUT = { ledsPerFan: 16, fanSpacing: 0.267, fanRadius: 0.105, ledSpacing: 0.027 };
const EXT = { x: 1, y: 1.04, z: 0.49 };
// One case length along an axis, as a share of that axis.
const UNIT = { x: [1 / EXT.x, 0, 0], y: [0, 1 / EXT.y, 0], z: [0, 0, 1 / EXT.z] };
const AXIS = { x: [1, 0, 0], y: [0, 1, 0], z: [0, 0, 1] };

function layoutDefault(dev, nth) {
  const at = (x, y, z, facing, along) => ({ device: dev.name, x, y, z, facing, along, flip: false, count: 0 });
  switch (dev.type) {
    case "Fans": return at(0.5, 0.95 - 0.2 * nth, 0.5, "y", "x");
    case "Cooler": return at(0.42, 0.7, 0.4, "z", "x");
    case "Graphics card": return at(0.42, 0.4, 0.45, "z", "x");
    case "Memory": return at(0.6 + 0.035 * nth, 0.7, 0.3, "z", "y");
    default: return at(0.25, 0.55, 0.12, "z", "x");
  }
}
const layoutRowAxis = (p) => (p.along !== p.facing ? p.along : p.facing === "x" ? "y" : "x");
const layoutThirdAxis = (p) => "xyz".replace(p.facing, "").replace(layoutRowAxis(p), "");

function layoutPositions(part, type, leds) {
  leds = Math.max(1, leds);
  const u = UNIT[layoutRowAxis(part)], out = [];
  if (type === "Fans" && leds >= LAYOUT.ledsPerFan) {
    const v = UNIT[layoutThirdAxis(part)];
    // The row is centered on the fans this group really has; a longer strip carries on past its end.
    const fans = part.count > 0 ? part.count : Math.ceil(leds / LAYOUT.ledsPerFan);
    for (let i = 0; i < leds; i++) {
      let fan = Math.floor(i / LAYOUT.ledsPerFan);
      if (part.flip) fan = fans - 1 - fan;
      const along = (fan - (fans - 1) / 2) * LAYOUT.fanSpacing;
      const a = (2 * Math.PI * (i % LAYOUT.ledsPerFan)) / LAYOUT.ledsPerFan;
      const c = Math.cos(a) * LAYOUT.fanRadius, s = Math.sin(a) * LAYOUT.fanRadius;
      out.push([part.x + u[0] * (along + c) + v[0] * s, part.y + u[1] * (along + c) + v[1] * s, part.z + u[2] * (along + c) + v[2] * s]);
    }
    return out;
  }
  for (let i = 0; i < leds; i++) {
    const along = (i - (leds - 1) / 2) * LAYOUT.ledSpacing * (part.flip ? -1 : 1);
    out.push([part.x + u[0] * along, part.y + u[1] * along, part.z + u[2] * along]);
  }
  return out;
}

function layoutAlong(positions, direction) {
  return positions.map(([x, y, z]) => {
    const d = direction === "bottomToTop" ? y : direction === "backToFront" ? z
      : direction === "fromCenter" ? Math.hypot(x - 0.5, y - 0.5, z - 0.5) / 0.87 : x;
    return Math.max(0, Math.min(1, d));
  });
}

const layoutMatches = (p, dev) => p.device && dev.name.toLowerCase().includes(p.device.toLowerCase());
const isBoardFans = (dev) => dev.type === "Fans" && /through the motherboard/i.test(dev.name);

// Fans lit through the motherboard are one strip that every fan group shows. The view still needs
// every group, so the first time they get one placement per hub port with fans on it.
function layoutSeedFans() {
  draft.layout ??= [];
  for (const dev of hardware.lights) {
    if (!isBoardFans(dev) || draft.layout.some((p) => layoutMatches(p, dev))) continue;
    const spots = [
      { x: 0.5, y: 0.95, z: 0.5, facing: "y", along: "x" },   // top
      { x: 0.5, y: 0.06, z: 0.5, facing: "y", along: "x" },   // bottom
      { x: 0.9, y: 0.55, z: 0.5, facing: "x", along: "y" },   // side
      { x: 0.05, y: 0.72, z: 0.5, facing: "x", along: "y" },  // rear
    ];
    const counts = (draft.devices.lianLi.fansPerPort ?? []).filter((n) => n > 0);
    (counts.length ? counts : [3]).slice(0, 4).forEach((count, i) =>
      draft.layout.push({ device: dev.name, ...spots[i], flip: false, count }));
  }
}

// The placement that decides a device's colors: the first saved one, or a default spot.
function layoutPartFor(dev) {
  const saved = (draft.layout ?? []).find((p) => layoutMatches(p, dev));
  if (saved) return saved;
  const nth = hardware.lights.filter((d) => d.type === dev.type && d.index < dev.index).length;
  return layoutDefault(dev, nth);
}

// How far along a sweep each LED of a device sits, for a rule that runs across the build.
function layoutAlongFor(dev, rule) {
  if (!dev || !rule || rule.across !== "build" || !["rainbow", "gradient", "comet"].includes(rule.mode)) return null;
  return layoutAlong(layoutPositions(layoutPartFor(dev), dev.type, Math.max(1, dev.frameLeds ?? 1)), rule.direction ?? "leftToRight");
}

// ---------- patterns: the service draws the canvas, the dashboard only reads colors off it ----------
const sceneCanvases = new Map();   // rule key -> { w, h, data, at, busy }
const sceneKey = (r) => JSON.stringify([r.scene, r.colors, r.speed, r.brightness]);
function sceneCanvas(rule) {
  const key = sceneKey(rule);
  let c = sceneCanvases.get(key);
  if (!c) { c = { at: 0, busy: false }; sceneCanvases.set(key, c); if (sceneCanvases.size > 6) sceneCanvases.delete(sceneCanvases.keys().next().value); }
  const now = performance.now();
  if (!c.busy && now - c.at > 60) {
    c.busy = true; c.at = now;
    api.send("POST", "scene/canvas", { scene: rule.scene, colors: rule.colors ?? [], speed: rule.speed ?? 50, brightness: rule.brightness ?? 100, mode: "scene" })
      .then((r) => (r.ok ? r.json() : null))
      .then((j) => { if (j) { c.w = j.w; c.h = j.h; c.data = Uint8Array.from(atob(j.data), (ch) => ch.charCodeAt(0)); } })
      .catch(() => {}).finally(() => { c.busy = false; });
  }
  return c.data ? c : null;
}
function sceneColor(c, x, y) {
  const i = Math.max(0, Math.min(c.w - 1, Math.floor(x * c.w))), j = Math.max(0, Math.min(c.h - 1, Math.floor(y * c.h)));
  const o = (j * c.w + i) * 3;
  return [c.data[o], c.data[o + 1], c.data[o + 2]];
}

// A still picture of a pattern for the picker, drawn once from the service's canvas.
const sceneThumbs = new Map();
function sceneThumb(id) {
  const el = h("canvas", { class: "thumb", width: 80, height: 52 });
  const draw = (c) => {
    const small = document.createElement("canvas");
    small.width = c.w; small.height = c.h;
    const img = small.getContext("2d").createImageData(c.w, c.h);
    // The canvas has row 0 at the floor; a picture has it at the top.
    for (let j = 0; j < c.h; j++) for (let i = 0; i < c.w; i++) {
      const from = ((c.h - 1 - j) * c.w + i) * 3, to = (j * c.w + i) * 4;
      img.data[to] = c.data[from]; img.data[to + 1] = c.data[from + 1]; img.data[to + 2] = c.data[from + 2]; img.data[to + 3] = 255;
    }
    small.getContext("2d").putImageData(img, 0, 0);
    el.getContext("2d").drawImage(small, 0, 0, el.width, el.height);
  };
  if (sceneThumbs.has(id)) { const c = sceneThumbs.get(id); if (c.data) draw(c); else c.waiting.push(draw); return el; }
  const entry = { waiting: [draw] };
  sceneThumbs.set(id, entry);
  api.send("POST", "scene/canvas", { scene: id, colors: [], speed: 50, brightness: 100, mode: "scene" })
    .then((r) => (r.ok ? r.json() : null))
    .then((j) => { if (!j) { sceneThumbs.delete(id); return; } Object.assign(entry, { w: j.w, h: j.h, data: Uint8Array.from(atob(j.data), (ch) => ch.charCodeAt(0)) }); entry.waiting.forEach((d) => d(entry)); })
    .catch(() => sceneThumbs.delete(id));
  return el;
}

// The picker above the 3D view: click a pattern and the whole PC shows it.
function scenePicker(current, choose) {
  return h("div", { class: "scenes" }, SCENES.map(([id, label]) =>
    h("button", { class: "scene" + (current?.mode === "scene" && current.scene === id ? " on" : ""), onclick: () => choose(id) }, sceneThumb(id), h("span", {}, label))));
}

// Where a group of fans can be mounted, so nobody has to work out facing and direction by hand.
const FAN_MOUNTS = [
  ["top", "On the top", { x: 0.5, y: 0.95, z: 0.5, facing: "y", along: "x" }],
  ["bottom", "On the bottom", { x: 0.5, y: 0.06, z: 0.5, facing: "y", along: "x" }],
  ["beside", "Beside the motherboard, facing the glass", { x: 0.9, y: 0.55, z: 0.2, facing: "z", along: "y" }],
  ["front", "At the front or side, blowing sideways", { x: 0.94, y: 0.55, z: 0.5, facing: "x", along: "y" }],
  ["rear", "At the rear", { x: 0.05, y: 0.75, z: 0.5, facing: "x", along: "y" }],
];
const fanMount = (part) => FAN_MOUNTS.find(([, , m]) => m.facing === part.facing && m.along === layoutRowAxis(part) && Math.abs(m.x - part.x) < 0.2 && Math.abs(m.y - part.y) < 0.2 && Math.abs(m.z - part.z) < 0.25)?.[0] ?? "custom";

// Fan groups of a device, for the Parts list: each can be found, counted, added and removed there too.
function fanGroupList(dev) {
  const groups = layoutItems().filter((i) => i.dev === dev);
  const show = (item) => { layoutKeep(item); view3d.selected = item.part; view3d.items = layoutItems(); layoutControls(); view3d.canvas?.scrollIntoView({ behavior: "smooth", block: "center" }); };
  const ports = draft.devices.lianLi.fansPerPort.map((n, i) => (n > 0 ? i : -1)).filter((i) => i >= 0);
  return h("div", { class: "groups" },
    groups.map((item, g) => h("div", { class: "group" },
      h("strong", {}, `Fan group ${g + 1}`),
      h("span", { class: "hint", style: "margin:0" }, ports[g] !== undefined ? `hub port ${ports[g] + 1}` : ""),
      h("label", { class: "hint", style: "margin:0 0 0 auto;display:flex;align-items:center;gap:6px" }, "Fans",
        h("input", { type: "number", min: 1, max: 6, style: "width:56px", value: Math.ceil(item.leds / 16), onchange: (e) => {
          layoutKeep(item);
          item.part.count = Math.max(1, Math.min(6, Math.round(+e.target.value) || 1));
          if (isBoardFans(dev) && ports[g] !== undefined) draft.devices.lianLi.fansPerPort[ports[g]] = item.part.count;
          changed(); render();
        } })),
      h("select", { title: "Where this group is mounted", onchange: (e) => {
        const mount = FAN_MOUNTS.find(([id]) => id === e.target.value);
        if (mount) { layoutKeep(item); Object.assign(item.part, mount[2]); changed(); render(); }
      } }, [...FAN_MOUNTS.map(([id, label]) => [id, label]), ["custom", "Placed by hand"]].map(([id, label]) => h("option", { value: id, selected: fanMount(item.part) === id, disabled: id === "custom" }, label))),
      h("button", { class: "small", onclick: () => show(item) }, "Show in 3D"),
      groups.length > 1 ? h("button", { class: "small danger", title: "Remove this group", onclick: () => { layoutKeep(item); draft.layout.splice(draft.layout.indexOf(item.part), 1); if (view3d.selected === item.part) view3d.selected = null; changed(); render(); } }, "✕") : null)),
    h("button", { class: "small", onclick: () => {
      const last = groups[groups.length - 1];
      layoutKeep(last);
      const used = groups.map((i) => fanMount(i.part)), free = FAN_MOUNTS.find(([id]) => !used.includes(id)) ?? FAN_MOUNTS[0];
      draft.layout.splice(draft.layout.indexOf(last.part) + 1, 0, { device: dev.name, ...free[2], flip: false, count: 3 });
      changed(); render();
    } }, "+ Fan group"));
}

// The colors a device shows right now for a rule: one per LED.
function layoutFrame(dev, rule, seconds) {
  const n = Math.max(1, dev?.frameLeds ?? 1);
  if (!rule) return [[40, 44, 48]];
  if (rule.mode === "scene") {
    const c = sceneCanvas(rule);
    if (!c || !dev) return [[20, 22, 24]];
    return layoutPositions(layoutPartFor(dev), dev.type, n).map(([x, y]) => sceneColor(c, x, y));
  }
  return renderEffect(rule, seconds, n, layoutAlongFor(dev, rule));
}

// ---------- the view ----------
const view3d = { yaw: -0.5, pitch: 0.22, selected: null, canvas: null, controls: null, items: [], ruleFor: null, drag: null, backdrop: null };

// Everything drawn: one item per device, plus one per extra group that mirrors a device.
function layoutItems() {
  layoutSeedFans();
  const items = [];
  for (const dev of hardware.lights) {
    const saved = (draft.layout ?? []).filter((p) => layoutMatches(p, dev));
    const all = Math.max(1, dev.frameLeds ?? 1);
    const shown = (part) => (dev.type === "Fans" && part.count > 0 ? Math.min(all, part.count * LAYOUT.ledsPerFan) : all);
    const first = saved[0] ?? layoutPartFor(dev);
    items.push({ dev, part: first, saved: !!saved[0], leds: shown(first), copy: false });
    for (const part of saved.slice(1)) items.push({ dev, part, saved: true, copy: true, leds: shown(part) });
  }
  return items;
}

// A point on a part: a along its row, b across it, c toward the way it faces (all in case lengths).
function partPoint(part, a, b, c) {
  const u = UNIT[layoutRowAxis(part)], v = UNIT[layoutThirdAxis(part)], w = UNIT[part.facing];
  return [part.x + u[0] * a + v[0] * b + w[0] * c, part.y + u[1] * a + v[1] * b + w[1] * c, part.z + u[2] * a + v[2] * b + w[2] * c];
}

// Real sizes, as half lengths in case lengths: along the row, across, and toward the facing side.
function partSolids(item) {
  const { dev, leds } = item;
  if (dev.type === "Fans") {
    const fans = Math.max(1, Math.ceil(leds / LAYOUT.ledsPerFan));
    return Array.from({ length: fans }, (_, f) => ({ at: [(f - (fans - 1) / 2) * LAYOUT.fanSpacing, 0, 0], half: [0.131, 0.131, 0.028], color: [50, 56, 64], fan: true }));
  }
  if (dev.type === "Cooler") return [{ at: [0, 0, 0], half: [0.085, 0.085, 0.055], color: [46, 52, 60], ring: 0.062 }];
  if (dev.type === "Graphics card") return [{ at: [0, 0, 0], half: [0.34, 0.06, 0.15], color: [48, 54, 62] }];
  if (dev.type === "Memory") return [{ at: [0, 0, 0], half: [0.148, 0.009, 0.05], color: [52, 58, 66] }];
  return [{ at: [0, 0, 0], half: [0.07, 0.035, 0.01], color: [48, 54, 62] }];
}

// Lights to draw for a part. One-color parts get a few dots where the part really glows.
function layoutDots(item) {
  const { dev, part, leds } = item;
  if (dev.type === "Fans") return layoutPositions(part, dev.type, leds);
  if (leds > 1) return Array.from({ length: leds }, (_, i) => partPoint(part, (i - (leds - 1) / 2) * LAYOUT.ledSpacing * (part.flip ? -1 : 1), 0, 0.052));
  if (dev.type === "Cooler") return Array.from({ length: 18 }, (_, i) => partPoint(part, Math.cos((i / 18) * 2 * Math.PI) * 0.062, Math.sin((i / 18) * 2 * Math.PI) * 0.062, 0.057));
  if (dev.type === "Graphics card") return Array.from({ length: 16 }, (_, i) => partPoint(part, (i - 7.5) * 0.04, 0.02, 0.152));
  return [partPoint(part, -0.04, 0, 0.012), partPoint(part, 0, 0, 0.012), partPoint(part, 0.04, 0, 0.012)];
}

function camera() {
  return { cy: Math.cos(view3d.yaw), sy: Math.sin(view3d.yaw), cp: Math.cos(view3d.pitch), sp: Math.sin(view3d.pitch) };
}
function project(p, cv) {
  const k = 1.22, x = (p[0] - 0.5) * EXT.x * k, y = (p[1] - 0.5) * EXT.y * k, z = (p[2] - 0.5) * EXT.z * k;
  const { cy, sy, cp, sp } = camera();
  const x1 = x * cy + z * sy, z1 = -x * sy + z * cy;
  const y2 = y * cp - z1 * sp, z2 = y * sp + z1 * cp;
  const s = 3.4 / (3.4 - z2), scale = Math.min(cv.w / 2.05, cv.h / 1.72);
  return [cv.w / 2 + x1 * s * scale, cv.h / 2 - y2 * s * scale, z2, s * scale * k];
}
// How much a surface pointing along a case direction faces the viewer (above 0: visible).
function facingViewer(n) {
  const { cy, sy, cp, sp } = camera();
  const z1 = -n[0] * sy + n[2] * cy;
  return n[1] * sp + z1 * cp;
}

function paintLayout(seconds) {
  const canvas = view3d.canvas;
  if (!canvas || !canvas.isConnected) return;
  const dpr = window.devicePixelRatio || 1, w = canvas.clientWidth, hgt = canvas.clientHeight;
  if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(hgt * dpr)) { canvas.width = Math.round(w * dpr); canvas.height = Math.round(hgt * dpr); }
  const g = canvas.getContext("2d"), cv = { w, h: hgt };
  g.setTransform(dpr, 0, 0, dpr, 0, 0);
  g.clearRect(0, 0, w, hgt);
  const P = (p) => project(p, cv);
  const path = (points) => { g.beginPath(); points.forEach((p, i) => { const [x, y] = P(p); if (i) g.lineTo(x, y); else g.moveTo(x, y); }); g.closePath(); };
  // Layers keep the order right: the case's inside walls, then the pattern on the far wall, then the parts.
  const faces = [];
  let layer = 0;
  const face = (pts, color, alpha, normal, stroke) => {
    const lit = normal ? facingViewer(normal) : 1;
    if (normal && lit <= 0) return;
    const shade = normal ? 0.62 + 0.38 * lit + (normal[1] > 0 ? 0.12 : 0) : 1;
    faces.push({ pts, layer, z: pts.reduce((sum, p) => sum + P(p)[2], 0) / pts.length, fill: `rgba(${color.map((c) => Math.round(Math.min(255, c * shade))).join(",")},${alpha})`, stroke });
  };

  // The case: steel panels on five sides, open toward the glass.
  const panel = [19, 22, 25];
  face([[0, 0, 0], [1, 0, 0], [1, 0, 1], [0, 0, 1]], panel, 0.95, [0, 1, 0], "rgba(255,255,255,0.08)");
  face([[0, 1, 0], [1, 1, 0], [1, 1, 1], [0, 1, 1]], panel, 0.5, [0, -1, 0], "rgba(255,255,255,0.08)");
  face([[0, 0, 0], [0, 1, 0], [0, 1, 1], [0, 0, 1]], panel, 0.6, [1, 0, 0], "rgba(255,255,255,0.08)");
  face([[1, 0, 0], [1, 1, 0], [1, 1, 1], [1, 0, 1]], panel, 0.6, [-1, 0, 0], "rgba(255,255,255,0.08)");
  face([[0, 0, 0], [1, 0, 0], [1, 1, 0], [0, 1, 0]], [15, 17, 20], 0.97, [0, 0, 1], "rgba(255,255,255,0.08)");
  // The motherboard on the far wall, for a sense of where things go.
  // A pattern is shown on the far wall, like a screen the parts copy their colors from.
  const whole = view3d.backdrop?.();
  const screen = whole?.mode === "scene" ? sceneCanvas(whole) : null;
  if (!screen) face([[0.1, 0.2, 0.03], [0.78, 0.2, 0.03], [0.78, 0.94, 0.03], [0.1, 0.94, 0.03]], [24, 28, 33], 1, [0, 0, 1], "rgba(255,255,255,0.07)");
  if (screen && facingViewer([0, 0, 1]) > 0) {
    const step = 2;
    for (let j = 0; j < screen.h; j += step) for (let i = 0; i < screen.w; i += step) {
      const [r, gr, b] = sceneColor(screen, (i + 1) / screen.w, (j + 1) / screen.h);
      const x0 = i / screen.w, x1 = Math.min(1, (i + step) / screen.w), y0 = j / screen.h, y1 = Math.min(1, (j + step) / screen.h);
      // Just in front of the wall it is painted on, behind everything else.
      faces.push({ pts: [[x0, y0, 0.01], [x1, y0, 0.01], [x1, y1, 0.01], [x0, y1, 0.01]], layer: 1, z: 0, fill: `rgba(${r},${gr},${b},0.8)` });
    }
  }

  layer = 2;
  const items = (view3d.items = layoutItems());
  const dots = [], outlines = [], frames = new Map();
  for (const item of items) {
    const { dev, part } = item, sel = view3d.selected === part;
    // Colors come from the device's main placement; mirrored groups show the same lights.
    if (!frames.has(dev.index)) frames.set(dev.index, layoutFrame(dev, view3d.ruleFor?.(dev), seconds));
    const frame = frames.get(dev.index);
    const edge = sel ? "rgba(0,208,200,0.95)" : "rgba(255,255,255,0.14)";
    const axes = [layoutRowAxis(part), layoutThirdAxis(part), part.facing];
    for (const solid of partSolids(item)) {
      const [a0, b0, c0] = solid.at, [ha, hb, hc] = solid.half;
      const corner = (sa, sb, sc) => partPoint(part, a0 + sa * ha, b0 + sb * hb, c0 + sc * hc);
      // Six sides of a box: for each direction, the four corners on that side.
      for (let d = 0; d < 3; d++) for (const side of [-1, 1]) {
        const o = [0, 1, 2].filter((k) => k !== d);
        const pts = [[-1, -1], [1, -1], [1, 1], [-1, 1]].map(([m, n]) => { const s = [0, 0, 0]; s[d] = side; s[o[0]] = m; s[o[1]] = n; return corner(...s); });
        face(pts, solid.color, 0.96, AXIS[axes[d]].map((v) => v * side), edge);
      }
      const ring = (r, c) => Array.from({ length: 30 }, (_, i) => partPoint(part, a0 + Math.cos((i / 30) * 2 * Math.PI) * r, b0 + Math.sin((i / 30) * 2 * Math.PI) * r, c));
      if (solid.fan) for (const c of [-0.029, 0.029]) { outlines.push({ pts: ring(0.118, c), color: "rgba(255,255,255,0.16)" }); outlines.push({ pts: ring(0.04, c), color: "rgba(255,255,255,0.22)" }); }
      if (solid.ring) outlines.push({ pts: ring(solid.ring, hc + 0.001), color: "rgba(255,255,255,0.2)" });
    }
    layoutDots(item).forEach((p, i) => {
      const c = frame[frame.length === 1 ? 0 : i % frame.length] ?? [0, 0, 0];
      const [x, y, z, s] = P(p);
      dots.push({ x, y, z, s, c });
    });
    const [lx, ly, , ls] = P([part.x, part.y, part.z]);
    item.screen = [lx, ly];
    item.label = sel ? [lx, ly - ls * 0.16] : null;
  }

  // Far surfaces first, so near ones cover them.
  faces.sort((a, b) => a.layer - b.layer || a.z - b.z);
  g.lineWidth = 1;
  for (const f of faces) { path(f.pts); g.fillStyle = f.fill; g.fill(); if (f.stroke) { g.strokeStyle = f.stroke; g.stroke(); } }
  for (const o of outlines) { path(o.pts); g.strokeStyle = o.color; g.stroke(); }
  path([[0, 0, 1], [1, 0, 1], [1, 1, 1], [0, 1, 1]]); g.strokeStyle = "rgba(0,208,200,0.4)"; g.stroke();
  g.fillStyle = "rgba(0,208,200,0.03)"; g.fill();
  const [gx, gy] = P([0.5, 0, 1]);
  g.fillStyle = "rgba(138,145,151,0.9)"; g.font = "11px system-ui, sans-serif"; g.textAlign = "center";
  g.fillText("glass side", gx, gy + 15);

  // Lights last; their glow adds up like real light.
  dots.sort((a, b) => a.z - b.z);
  g.globalCompositeOperation = "lighter";
  for (const d of dots) {
    const r = d.s * 0.045, [cr, cg, cb] = d.c;
    const glow = g.createRadialGradient(d.x, d.y, 0, d.x, d.y, r);
    glow.addColorStop(0, `rgba(${cr},${cg},${cb},0.5)`); glow.addColorStop(1, `rgba(${cr},${cg},${cb},0)`);
    g.fillStyle = glow; g.beginPath(); g.arc(d.x, d.y, r, 0, 2 * Math.PI); g.fill();
    g.fillStyle = `rgb(${cr},${cg},${cb})`; g.beginPath(); g.arc(d.x, d.y, Math.max(1.3, d.s * 0.009), 0, 2 * Math.PI); g.fill();
  }
  g.globalCompositeOperation = "source-over";
  for (const item of items) if (item.label) {
    g.fillStyle = "rgba(230,232,234,0.95)"; g.font = "12px system-ui, sans-serif"; g.textAlign = "center";
    g.fillText(layoutName(item), item.label[0], item.label[1]);
  }
}

function layoutName(item) {
  if (!isBoardFans(item.dev)) return item.copy ? `${item.dev.name} (mirrored group)` : item.dev.name;
  const group = view3d.items.filter((i) => i.dev === item.dev).indexOf(item) + 1;
  return `Fan group ${group}`;
}

// A part that was only at its default spot becomes a saved placement the first time it is touched.
function layoutKeep(item) {
  draft.layout ??= [];
  if (!item.saved) { draft.layout.push(item.part); item.saved = true; }
  return item.part;
}

function layoutControls() {
  const box = view3d.controls;
  if (!box) return;
  const item = view3d.items.find((i) => i.part === view3d.selected);
  if (!item) {
    box.replaceChildren(h("div", { class: "hint", style: "margin:0" }, "Drag the case to turn it. Click a part to select it, then drag it to where it sits in your PC."),
      h("button", { class: "small", style: "margin-top:10px", onclick: () => { draft.layout = []; view3d.selected = null; changed(); layoutControls(); } }, "Reset the layout"));
    return;
  }
  const { dev, part } = item;
  const set = (fn) => { layoutKeep(item); fn(); changed(); layoutControls(); };
  const pick = (options, value, apply) => h("select", { onchange: (e) => set(() => apply(e.target.value)) }, options.map(([v, l]) => h("option", { value: v, selected: v === value }, l)));
  const slide = (label, key) => field(label, h("input", { type: "range", min: 0, max: 100, value: Math.round(part[key] * 100), oninput: (e) => { layoutKeep(item); part[key] = +e.target.value / 100; changed(); } }));
  const fans = dev.type === "Fans", rows = fans || dev.type === "Memory" || dev.type === "Graphics card";
  const groups = view3d.items.filter((i) => i.dev === dev);
  box.replaceChildren(
    h("div", { class: "head", style: "margin-bottom:10px" }, h("strong", {}, layoutName(item)),
      h("button", { class: "small", style: "margin-left:auto", onclick: () => { view3d.selected = null; layoutControls(); } }, "Done")),
    h("div", { class: "fields" },
      slide("Left to right", "x"), slide("Height", "y"), slide("Depth (toward the glass)", "z"),
      fans ? field("Mounted", pick([...FAN_MOUNTS.map(([id, label]) => [id, label]), ["custom", "Placed by hand"]], fanMount(part), (v) => { const m = FAN_MOUNTS.find(([id]) => id === v); if (m) Object.assign(part, m[2]); })) : null,
      field(fans ? "Fans face" : "Lit side faces", pick([["z", "You (the glass side)"], ["y", "Up or down"], ["x", "Left or right"]], part.facing, (v) => (part.facing = v))),
      rows ? field(fans ? "Row of fans runs" : "Long side runs", pick([["x", "Left to right"], ["y", "Up and down"], ["z", "Front to back"]].filter(([v]) => v !== part.facing), layoutRowAxis(part), (v) => (part.along = v))) : null,
      rows ? field("Starts at the other end", h("input", { type: "checkbox", checked: part.flip, onchange: (e) => set(() => (part.flip = e.target.checked)) })) : null,
      fans ? field("Fans in this group", h("input", { type: "number", min: 1, max: 6, value: Math.ceil(item.leds / 16), onchange: (e) => set(() => {
        part.count = Math.max(1, Math.min(6, Math.round(+e.target.value) || 1));
        // For fans lit through the motherboard the groups are the hub's ports, so keep Settings in step.
        const ports = draft.devices.lianLi.fansPerPort.map((n, i) => (n > 0 ? i : -1)).filter((i) => i >= 0), port = ports[groups.indexOf(item)];
        if (isBoardFans(dev) && port !== undefined) draft.devices.lianLi.fansPerPort[port] = part.count;
      }) })) : null),
    h("div", { style: "display:flex;gap:8px;flex-wrap:wrap;margin-top:12px" },
      fans ? h("button", { class: "small", title: "Another group of fans that shows the same lights", onclick: () => {
        layoutKeep(item);
        const copy = { ...part, y: part.y > 0.5 ? part.y - 0.3 : part.y + 0.3, count: Math.ceil(item.leds / 16) };
        draft.layout.splice(draft.layout.indexOf(groups[groups.length - 1].part) + 1, 0, copy);
        view3d.selected = copy; changed(); view3d.items = layoutItems(); layoutControls();
      } }, "Add a fan group") : null,
      fans && groups.length > 1 ? h("button", { class: "small danger", onclick: () => { layoutKeep(item); draft.layout.splice(draft.layout.indexOf(part), 1); view3d.selected = null; changed(); view3d.items = layoutItems(); layoutControls(); } }, "Remove this group") : null),
    isBoardFans(dev) ? h("div", { class: "hint", style: "margin:12px 0 0" }, "Every fan group shows the same lights, because the hub has one lighting cable. The first group decides the colors; the others copy it fan for fan.") : null);
}

// The card for the Lighting page. ruleFor(dev) gives the effect a device shows; backdrop() the whole-PC effect.
function layoutCard(ruleFor, backdrop) {
  view3d.ruleFor = ruleFor;
  view3d.backdrop = backdrop;
  const canvas = (view3d.canvas = h("canvas", { class: "layout3d" }));
  view3d.controls = h("div", { class: "layoutctl" });
  canvas.addEventListener("pointerdown", (e) => {
    const r = canvas.getBoundingClientRect(), x = e.clientX - r.left, y = e.clientY - r.top;
    let hit = null, best = 44;
    for (const item of view3d.items) {
      const d = Math.hypot(item.screen[0] - x, item.screen[1] - y);
      if (d < best) { best = d; hit = item; }
    }
    view3d.drag = { x: e.clientX, y: e.clientY, item: hit, moved: false };
    if (hit) { layoutKeep(hit); if (view3d.selected !== hit.part) { view3d.selected = hit.part; layoutControls(); } }
    canvas.setPointerCapture(e.pointerId);
  });
  canvas.addEventListener("pointermove", (e) => {
    const d = view3d.drag;
    if (!d) return;
    const dx = e.clientX - d.x, dy = e.clientY - d.y;
    if (!d.moved && Math.hypot(dx, dy) < 3) return;
    d.moved = true; d.x = e.clientX; d.y = e.clientY;
    if (!d.item) {
      view3d.yaw += dx * 0.008;
      view3d.pitch = Math.max(-0.25, Math.min(1.3, view3d.pitch + dy * 0.008));
      return;
    }
    // Move the part in the plane facing the viewer: turn the mouse movement back into case directions.
    const part = layoutKeep(d.item);
    const s = project([part.x, part.y, part.z], { w: canvas.clientWidth, h: canvas.clientHeight })[3];
    const mx = dx / s, my = -dy / s;
    const { cy, sy, cp, sp } = camera();
    const z1 = -my * sp;
    const clamp = (v) => Math.max(0, Math.min(1, v));
    part.x = clamp(part.x + (mx * cy - z1 * sy) / EXT.x);
    part.y = clamp(part.y + (my * cp) / EXT.y);
    part.z = clamp(part.z + (mx * sy + z1 * cy) / EXT.z);
    changed();
  });
  const end = () => { const d = view3d.drag; view3d.drag = null; if (d?.item && d.moved) layoutControls(); };
  canvas.addEventListener("pointerup", end);
  canvas.addEventListener("pointercancel", end);
  view3d.items = layoutItems();
  if (view3d.selected && !view3d.items.some((i) => i.part === view3d.selected)) view3d.selected = null;
  layoutControls();
  return h("div", { class: "card layoutcard" }, canvas, view3d.controls);
}
