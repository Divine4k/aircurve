"use strict";
// Where each light of a part sits, for the Patterns effect: every part at the usual spot for its kind.
// Positions follow the same rules as the service (LightLayout.cs).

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

// Every part sits at the usual spot for its kind, as in the service.
function layoutPartFor(dev) {
  const nth = hardware.lights.filter((d) => d.type === dev.type && d.index < dev.index).length;
  return layoutDefault(dev, nth);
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

// The colors a device shows right now for a rule: one per LED.
function layoutFrame(dev, rule, seconds) {
  const n = Math.max(1, dev?.frameLeds ?? 1);
  if (!rule) return [[40, 44, 48]];
  if (rule.mode === "scene") {
    const c = sceneCanvas(rule);
    if (!c || !dev) return [[20, 22, 24]];
    return layoutPositions(layoutPartFor(dev), dev.type, n).map(([x, y]) => sceneColor(c, x, y));
  }
  return renderEffect(rule, seconds, n);
}
