"use strict";
// The 3D layout view on the Lighting page: a case you can turn, with every lit part placed where
// it really sits. Positions follow the same rules as the service (LightLayout.cs), so what moves
// across the picture is what moves across the PC. Plain canvas, no libraries.

const LAYOUT = { ledsPerFan: 16, fanSpacing: 0.17, fanRadius: 0.07, ledSpacing: 0.022 };
// The case is wider than it is deep; positions stay 0..1 on every axis and are stretched when drawn.
const CASE = { w: 1.3, h: 1.15, d: 0.62 };
const UNIT = { x: [1, 0, 0], y: [0, 1, 0], z: [0, 0, 1] };

function layoutDefault(dev, nth) {
  const at = (x, y, z, facing, along) => ({ device: dev.name, x, y, z, facing, along, flip: false, count: 0 });
  switch (dev.type) {
    case "Fans": return at(0.5, 0.93 - 0.2 * nth, 0.5, "y", "x");
    case "Cooler": return at(0.42, 0.68, 0.55, "z", "x");
    case "Graphics card": return at(0.45, 0.38, 0.6, "z", "x");
    case "Memory": return at(0.6 + 0.04 * nth, 0.68, 0.5, "z", "y");
    default: return at(0.3, 0.55, 0.3, "z", "x");
  }
}
const layoutRowAxis = (p) => (p.along !== p.facing ? p.along : p.facing === "x" ? "y" : "x");

function layoutPositions(part, type, leds) {
  leds = Math.max(1, leds);
  const row = layoutRowAxis(part), u = UNIT[row], out = [];
  if (type === "Fans" && leds >= LAYOUT.ledsPerFan) {
    const v = UNIT["xyz".replace(part.facing, "").replace(row, "")];
    const fans = Math.ceil(leds / LAYOUT.ledsPerFan);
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

// The placement that decides a device's colors: the first saved one, or a default spot.
function layoutPartFor(dev) {
  const saved = (draft.layout ?? []).find((p) => layoutMatches(p, dev));
  if (saved) return saved;
  const nth = hardware.lights.filter((d) => d.type === dev.type && d.index < dev.index).length;
  return layoutDefault(dev, nth);
}

// How far along a sweep each LED of a device sits, for a rule that runs across the build.
function layoutAlongFor(dev, rule) {
  if (!rule || rule.across !== "build" || !["rainbow", "gradient", "comet"].includes(rule.mode)) return null;
  return layoutAlong(layoutPositions(layoutPartFor(dev), dev.type, Math.max(1, dev.frameLeds ?? 1)), rule.direction ?? "leftToRight");
}

// ---------- the view ----------
const view3d = { yaw: -0.55, pitch: 0.28, selected: null, canvas: null, controls: null, items: [], ruleFor: null, drag: null };

// Everything drawn: one item per device, plus one per extra group that mirrors a device.
function layoutItems() {
  const items = [];
  for (const dev of hardware.lights) {
    const saved = (draft.layout ?? []).filter((p) => layoutMatches(p, dev));
    const leds = Math.max(1, dev.frameLeds ?? 1);
    items.push({ dev, part: saved[0] ?? layoutPartFor(dev), saved: !!saved[0], leds, copy: false });
    for (const part of saved.slice(1))
      items.push({ dev, part, saved: true, copy: true, leds: dev.type === "Fans" && part.count > 0 ? Math.min(leds, part.count * LAYOUT.ledsPerFan) : leds });
  }
  return items;
}

// Lights to draw for a part. One-color parts get a few dots in the shape of the part.
function layoutDots(item) {
  const { dev, part, leds } = item;
  if (leds > 1) return layoutPositions(part, dev.type, leds);
  const row = UNIT[layoutRowAxis(part)], third = UNIT["xyz".replace(part.facing, "").replace(layoutRowAxis(part), "")];
  const at = (a, b) => [part.x + row[0] * a + third[0] * b, part.y + row[1] * a + third[1] * b, part.z + row[2] * a + third[2] * b];
  if (dev.type === "Cooler") return Array.from({ length: 14 }, (_, i) => at(Math.cos((i / 14) * 2 * Math.PI) * 0.065, Math.sin((i / 14) * 2 * Math.PI) * 0.065));
  if (dev.type === "Graphics card") return Array.from({ length: 12 }, (_, i) => at((i - 5.5) * 0.035, 0));
  if (dev.type === "Memory") return Array.from({ length: 8 }, (_, i) => at((i - 3.5) * 0.022, 0));
  return [at(-0.03, 0), at(0, 0), at(0.03, 0)];
}

function project(p, cv) {
  const x = (p[0] - 0.5) * CASE.w, y = (p[1] - 0.5) * CASE.h, z = (p[2] - 0.5) * CASE.d;
  const cy = Math.cos(view3d.yaw), sy = Math.sin(view3d.yaw), cp = Math.cos(view3d.pitch), sp = Math.sin(view3d.pitch);
  const x1 = x * cy + z * sy, z1 = -x * sy + z * cy;
  const y2 = y * cp - z1 * sp, z2 = y * sp + z1 * cp;
  const s = 3.4 / (3.4 - z2), scale = Math.min(cv.w / 2.1, cv.h / 1.75);
  return [cv.w / 2 + x1 * s * scale, cv.h / 2 - y2 * s * scale, z2, s * scale];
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
  const line = (a, b) => { const [x1, y1] = P(a), [x2, y2] = P(b); g.beginPath(); g.moveTo(x1, y1); g.lineTo(x2, y2); g.stroke(); };
  const poly = (points, close) => { g.beginPath(); points.forEach((p, i) => { const [x, y] = P(p); if (i) g.lineTo(x, y); else g.moveTo(x, y); }); if (close) g.closePath(); };

  // The case: floor, edges, and the glass side a little brighter.
  g.lineWidth = 1;
  poly([[0, 0, 0], [1, 0, 0], [1, 0, 1], [0, 0, 1]], true); g.fillStyle = "rgba(255,255,255,0.035)"; g.fill();
  g.strokeStyle = "rgba(255,255,255,0.13)";
  for (const a of [0, 1]) for (const b of [0, 1]) { line([0, a, b], [1, a, b]); line([a, 0, b], [a, 1, b]); line([a, b, 0], [a, b, 1]); }
  poly([[0, 0, 1], [1, 0, 1], [1, 1, 1], [0, 1, 1]], true); g.strokeStyle = "rgba(0,208,200,0.35)"; g.stroke();
  const [gx, gy] = P([0.5, 0, 1]);
  g.fillStyle = "rgba(138,145,151,0.9)"; g.font = "11px system-ui, sans-serif"; g.textAlign = "center";
  g.fillText("glass side", gx, gy + 14);

  const items = (view3d.items = layoutItems());
  const dots = [];
  const frames = new Map();
  for (const item of items) {
    const { dev, part } = item, sel = view3d.selected === part;
    // Colors come from the device's main placement; mirrored groups show the same lights.
    if (!frames.has(dev.index)) {
      const rule = view3d.ruleFor?.(dev);
      frames.set(dev.index, rule ? renderEffect(rule, seconds, Math.max(1, dev.frameLeds ?? 1), layoutAlongFor(dev, rule)) : [[40, 44, 48]]);
    }
    const frame = frames.get(dev.index);
    // Outline of the part.
    g.strokeStyle = sel ? "rgba(0,208,200,0.95)" : "rgba(255,255,255,0.22)";
    g.lineWidth = sel ? 1.6 : 1;
    const row = UNIT[layoutRowAxis(part)], third = UNIT["xyz".replace(part.facing, "").replace(layoutRowAxis(part), "")];
    const at = (a, b) => [part.x + row[0] * a + third[0] * b, part.y + row[1] * a + third[1] * b, part.z + row[2] * a + third[2] * b];
    const circle = (cx, r) => { poly(Array.from({ length: 28 }, (_, i) => at(cx + Math.cos((i / 28) * 2 * Math.PI) * r, Math.sin((i / 28) * 2 * Math.PI) * r)), true); g.stroke(); };
    const box = (a, b) => { poly([at(-a, -b), at(a, -b), at(a, b), at(-a, b)], true); g.stroke(); };
    if (dev.type === "Fans") {
      const fans = Math.max(1, Math.ceil(item.leds / LAYOUT.ledsPerFan));
      for (let f = 0; f < fans; f++) { const cx = (f - (fans - 1) / 2) * LAYOUT.fanSpacing; circle(cx, 0.082); circle(cx, 0.025); }
    } else if (dev.type === "Cooler") { circle(0, 0.085); circle(0, 0.04); }
    else if (dev.type === "Graphics card") box(0.24, 0.045);
    else if (dev.type === "Memory") box(0.1, 0.012);
    else box(0.06, 0.03);

    layoutDots(item).forEach((p, i) => {
      const c = frame[frame.length === 1 ? 0 : i % frame.length] ?? [0, 0, 0];
      const [x, y, z, s] = P(p);
      dots.push({ x, y, z, s, c });
    });
    const [lx, ly] = P([part.x, part.y, part.z]);
    item.screen = [lx, ly];
    if (sel) { g.fillStyle = "rgba(230,232,234,0.95)"; g.font = "12px system-ui, sans-serif"; g.textAlign = "center"; g.fillText(item.copy ? `${dev.name} (mirrored group)` : dev.name, lx, ly - 0.11 * P([part.x, part.y, part.z])[3] - 6); }
  }
  // Far lights first; glow adds up like real light.
  dots.sort((a, b) => a.z - b.z);
  g.globalCompositeOperation = "lighter";
  for (const d of dots) {
    const r = d.s * 0.03, [cr, cg, cb] = d.c;
    const glow = g.createRadialGradient(d.x, d.y, 0, d.x, d.y, r);
    glow.addColorStop(0, `rgba(${cr},${cg},${cb},0.55)`); glow.addColorStop(1, `rgba(${cr},${cg},${cb},0)`);
    g.fillStyle = glow; g.beginPath(); g.arc(d.x, d.y, r, 0, 2 * Math.PI); g.fill();
    g.fillStyle = `rgb(${cr},${cg},${cb})`; g.beginPath(); g.arc(d.x, d.y, Math.max(1.4, d.s * 0.0075), 0, 2 * Math.PI); g.fill();
  }
  g.globalCompositeOperation = "source-over";
}

// A part that was only at its default spot becomes a saved placement the first time it is changed.
function layoutKeep(item) {
  draft.layout ??= [];
  if (!item.saved) {
    // Keep the order of devices of one kind, so later defaults don't shift.
    draft.layout.push(item.part);
    item.saved = true;
  }
  return item.part;
}

function layoutControls() {
  const box = view3d.controls;
  if (!box) return;
  const item = view3d.items.find((i) => i.part === view3d.selected);
  if (!item) {
    box.replaceChildren(h("div", { class: "hint", style: "margin:0" }, "Drag the case to turn it. Click a part to select it, then drag it to where it sits in your PC."),
      (draft.layout ?? []).length ? h("button", { class: "small", style: "margin-top:10px", onclick: () => { draft.layout = []; view3d.selected = null; changed(); layoutControls(); } }, "Reset the layout") : null);
    return;
  }
  const { dev, part } = item;
  const set = (fn) => { layoutKeep(item); fn(); changed(); layoutControls(); };
  const pick = (options, value, apply) => h("select", { onchange: (e) => set(() => apply(e.target.value)) }, options.map(([v, l]) => h("option", { value: v, selected: v === value }, l)));
  const slide = (label, key) => field(label, h("input", { type: "range", min: 0, max: 100, value: Math.round(part[key] * 100), oninput: (e) => { layoutKeep(item); part[key] = +e.target.value / 100; changed(); } }));
  const rows = dev.type === "Fans" || item.leds > 1;
  box.replaceChildren(
    h("div", { class: "head", style: "margin-bottom:10px" }, h("strong", {}, item.copy ? `${dev.name} (mirrored group)` : dev.name),
      h("button", { class: "small", style: "margin-left:auto", onclick: () => { view3d.selected = null; layoutControls(); } }, "Done")),
    h("div", { class: "fields" },
      slide("Left to right", "x"), slide("Height", "y"), slide("Depth (toward the glass)", "z"),
      field("Faces", pick([["z", "The glass side"], ["y", "Up or down"], ["x", "Left or right"]], part.facing, (v) => (part.facing = v))),
      rows ? field(dev.type === "Fans" ? "Row of fans runs" : "Lights run", pick([["x", "Left to right"], ["y", "Up and down"], ["z", "Front to back"]].filter(([v]) => v !== part.facing), layoutRowAxis(part), (v) => (part.along = v))) : null,
      rows ? field("Starts at the other end", h("input", { type: "checkbox", checked: part.flip, onchange: (e) => set(() => (part.flip = e.target.checked)) })) : null,
      item.copy && dev.type === "Fans" ? field("Fans in this group", h("input", { type: "number", min: 1, max: 6, value: part.count || Math.ceil(item.leds / 16), onchange: (e) => set(() => (part.count = Math.max(1, Math.min(6, Math.round(+e.target.value) || 1)))) })) : null),
    h("div", { style: "display:flex;gap:8px;flex-wrap:wrap;margin-top:12px" },
      dev.type === "Fans" ? h("button", { class: "small", title: "For more fan groups that show the same lights", onclick: () => {
        layoutKeep(item);
        const copy = { ...part, y: Math.max(0.05, part.y - 0.25), count: Math.ceil(item.leds / 16) };
        // Right behind the group it mirrors, so it is never mistaken for the main one.
        draft.layout.splice(draft.layout.indexOf(part) + 1, 0, copy);
        view3d.selected = copy; changed(); layoutControls();
      } }, "Add a fan group that mirrors this one") : null,
      item.copy ? h("button", { class: "small danger", onclick: () => { draft.layout.splice(draft.layout.indexOf(part), 1); view3d.selected = null; changed(); layoutControls(); } }, "Remove this group") : null));
}

// The card for the Lighting page. ruleFor(dev) gives the effect a device currently shows.
function layoutCard(ruleFor) {
  view3d.ruleFor = ruleFor;
  const canvas = (view3d.canvas = h("canvas", { class: "layout3d" }));
  view3d.controls = h("div", { class: "layoutctl" });
  canvas.addEventListener("pointerdown", (e) => {
    const r = canvas.getBoundingClientRect(), x = e.clientX - r.left, y = e.clientY - r.top;
    let hit = null, best = 38;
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
      view3d.pitch = Math.max(-0.2, Math.min(1.3, view3d.pitch + dy * 0.008));
      return;
    }
    // Move the part in the plane facing the viewer: turn the mouse movement back into case directions.
    const part = layoutKeep(d.item);
    const s = project([part.x, part.y, part.z], { w: canvas.clientWidth, h: canvas.clientHeight })[3];
    const mx = dx / s, my = -dy / s;
    const cy = Math.cos(view3d.yaw), sy = Math.sin(view3d.yaw), cp = Math.cos(view3d.pitch), sp = Math.sin(view3d.pitch);
    const y = my * cp, z1 = -my * sp;
    const clamp = (v) => Math.max(0, Math.min(1, v));
    part.x = clamp(part.x + (mx * cy - z1 * sy) / CASE.w);
    part.y = clamp(part.y + y / CASE.h);
    part.z = clamp(part.z + (mx * sy + z1 * cy) / CASE.d);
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
