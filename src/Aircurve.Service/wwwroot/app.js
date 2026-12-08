"use strict";
// aircurve dashboard. Talks to the local service at /api. No build step, no dependencies.

const api = {
  get: (p) => fetch("/api/" + p).then((r) => (r.ok ? r.json() : Promise.reject(r))),
  send: (method, p, body) =>
    fetch("/api/" + p, {
      method,
      headers: { "content-type": "application/json", "X-Aircurve": "1" },
      body: body === undefined ? undefined : JSON.stringify(body),
    }),
};

// ---------- tiny DOM helper ----------
function h(tag, attrs, ...kids) {
  const ns = ["svg", "path", "line", "circle", "g", "text", "polyline", "polygon", "rect", "defs", "linearGradient", "stop", "title"].includes(tag);
  const el = ns ? document.createElementNS("http://www.w3.org/2000/svg", tag) : document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
    else if (k === "class") el.setAttribute("class", v);
    else if (k === "value" && !ns) el.value = v;
    else if (k === "checked") el.checked = !!v;
    else el.setAttribute(k, v === true ? "" : v);
  }
  for (const kid of kids.flat()) if (kid !== null && kid !== undefined && kid !== false) el.append(kid instanceof Node ? kid : String(kid));
  return el;
}
const $ = (id) => document.getElementById(id);
const mount = (...kids) => $("view").replaceChildren(...kids.flat(Infinity).filter((k) => k !== null && k !== undefined && k !== false));
const fmt = (v, d = 0) => (v === null || v === undefined || Number.isNaN(v) ? "–" : Number(v).toFixed(d));

// ---------- state ----------
let state = null;           // live engine state
let hardware = { sensors: [], controls: [], lights: [] };
let saved = null;           // config as the service has it
let draft = null;           // config being edited
let tab = location.hash.slice(1) || "overview";
const trend = {};           // mix name -> recent values
const ui = { curve: null, dragging: null };

const TABS = [
  ["overview", "Overview"], ["curves", "Curves"], ["fans", "Fans"],
  ["lighting", "Lighting"], ["profiles", "Profiles"], ["sensors", "Sensors"], ["settings", "Settings"],
];

const dirty = () => JSON.stringify(draft) !== JSON.stringify(saved);
function changed() { renderSavebar(); }

// ---------- temperature colors (matches the default lighting gradient) ----------
const HEAT = [[35, [47, 107, 255]], [50, [0, 208, 200]], [65, [255, 176, 0]], [80, [255, 42, 26]]];
function heat(t) {
  if (t === null || t === undefined) return "#5b6268";
  if (t <= HEAT[0][0]) return rgb(HEAT[0][1]);
  for (let i = 1; i < HEAT.length; i++) {
    if (t <= HEAT[i][0]) {
      const [t0, a] = HEAT[i - 1], [t1, b] = HEAT[i], f = (t - t0) / (t1 - t0);
      return rgb(a.map((x, j) => x + (b[j] - x) * f));
    }
  }
  return rgb(HEAT[HEAT.length - 1][1]);
}
const rgb = (c) => `rgb(${c.map(Math.round).join(",")})`;

// ---------- loading ----------
async function loadConfig() {
  saved = await api.get("config");
  draft = structuredClone(saved);
  if (!ui.curve || !draft.curves[ui.curve]) ui.curve = Object.keys(draft.curves)[0] || null;
}
async function loadHardware() { hardware = await api.get("hardware"); }

async function poll() {
  try {
    state = await api.get("state");
    for (const [k, v] of Object.entries(state.mixes)) {
      (trend[k] ||= []).push(v);
      if (trend[k].length > 120) trend[k].shift();
    }
    renderHeader();
    renderAlerts();
    if (tab === "overview") renderOverview();
    else updateLive();
  } catch {
    $("alerts").replaceChildren(h("div", { class: "alert hot" }, "Can't reach the Aircurve service. Is it running?"));
  }
}

// ---------- header ----------
function renderTabs() {
  $("tabs").replaceChildren(...TABS.map(([id, label]) =>
    h("button", { "aria-current": tab === id ? "page" : null, onclick: () => go(id) }, label)));
}
function go(id) { tab = id; location.hash = id; renderTabs(); render(); }

function renderHeader() {
  if (!saved || !state) return;
  const names = Object.keys(saved.profiles);
  const manual = state.manualProfile;
  const set = (name) => api.send("POST", "profile", { name }).then(poll);
  $("profiles").replaceChildren(
    h("button", { class: manual ? "" : "on", title: "Switch profiles automatically when a listed app runs", onclick: () => set(null) },
      manual ? "Auto" : `Auto · ${state.activeProfile || "none"}`),
    ...names.map((n) => h("button", { class: (manual === n ? "on " : "") + (state.activeProfile === n ? "live" : ""), onclick: () => set(n) }, n)));
  const hot = state.mixes["CPU or GPU"] ?? Object.values(state.mixes)[0];
  document.querySelector(".brand path").style.stroke = heat(hot);
}

function renderAlerts() {
  const items = state.warnings.map((w) => h("div", { class: "alert " + (w.startsWith("Emergency") ? "hot" : "warn") }, w));
  $("alerts").replaceChildren(...items);
}

// ---------- overview ----------
function spark(values) {
  const w = 240, hgt = 42, v = values.filter((x) => x !== null);
  if (v.length < 2) return h("svg", { viewBox: `0 0 ${w} ${hgt}` });
  const lo = Math.min(...v) - 2, hi = Math.max(...v) + 2;
  const pts = values.map((x, i) => `${(i / (values.length - 1)) * w},${hgt - ((x ?? lo) - lo) / (hi - lo) * hgt}`).join(" ");
  return h("svg", { viewBox: `0 0 ${w} ${hgt}`, preserveAspectRatio: "none" },
    h("polyline", { points: pts, fill: "none", stroke: heat(values[values.length - 1]), "stroke-width": 2, "vector-effect": "non-scaling-stroke" }));
}

function renderOverview() {
  if (!state) return;
  const readouts = h("div", { class: "readouts" }, Object.entries(state.mixes).map(([name, v]) =>
    h("div", { class: "readout" },
      h("span", { class: "heat", style: `background:${heat(v)}` }),
      h("div", { class: "label" }, name),
      h("div", { class: "value" }, fmt(v), h("small", {}, "°C")),
      spark(trend[name] || []))));

  const fans = state.fans.length
    ? h("div", { class: "strips" }, state.fans.map((f) =>
      h("div", { class: "strip" + (f.problem ? " problem" : "") },
        h("div", {}, h("div", { class: "name", title: f.name }, f.name),
          h("div", { class: "sub" }, f.calibrating ? "Calibrating…" : f.problem ?? `${f.curve} · ${fmt(f.temperature)}°C`)),
        h("div", { class: "bar" }, h("i", { style: `width:${Math.max(0, Math.min(100, f.applied))}%` })),
        h("div", { class: "pct" }, fmt(f.applied), "%"),
        h("div", { class: "rpm" }, f.rpm === null ? "" : `${fmt(f.rpm)} rpm`))))
    : h("div", { class: "empty" }, "No fans configured. Add them on the Fans tab.");

  const lights = !state.lightingConnected
    ? h("div", { class: "empty" }, "OpenRGB isn't connected. Start OpenRGB and turn on its SDK server.")
    : state.lights.length
      ? h("div", { class: "lights" }, state.lights.map((l) =>
        h("div", { class: "light" },
          h("span", { class: "dot", style: `background:${l.color};box-shadow:0 0 14px ${l.color}` }),
          h("div", { class: "meta" }, h("div", { title: l.device }, l.device), h("div", { class: "hint", style: "margin:0" }, l.mode, " · ", h("span", { class: "num" }, l.color))))))
      : h("div", { class: "empty" }, "No lighting rule matches any device.");

  mount(
    h("h2", {}, "Temperatures"), readouts,
    h("div", { class: "layout" },
      h("section", {}, h("h2", {}, "Fans and pumps"), fans),
      h("section", {}, h("h2", {}, "Lighting"), lights)));
}

// Cheap live updates on editor tabs (do not rebuild inputs the user is typing in).
function updateLive() {
  if (tab === "curves") drawNowMarker();
  if (tab === "fans") for (const el of document.querySelectorAll("[data-fanlive]")) {
    const f = state.fans.find((x) => x.name === el.dataset.fanlive);
    el.textContent = f ? `${fmt(f.applied)}% · ${f.rpm === null ? "no rpm" : fmt(f.rpm) + " rpm"}` : "not running";
  }
  if (tab === "sensors") for (const el of document.querySelectorAll("[data-sensor]")) {
    const s = state.sensors.find((x) => x.id === el.dataset.sensor);
    el.textContent = s ? fmt(s.value, 1) : "–";
  }
}

// ---------- shared pickers ----------
function sensorOptions(selected) {
  const mixes = Object.keys(draft.mixes);
  const temps = hardware.sensors.filter((s) => s.kind === "temperature");
  return [
    h("optgroup", { label: "Mixes" }, mixes.map((m) => h("option", { value: m, selected: m === selected }, m))),
    h("optgroup", { label: "Sensors" }, temps.map((s) => h("option", { value: s.id, selected: s.id === selected }, `${s.hardware} · ${s.name}`))),
  ];
}
function num(value, set, attrs = {}) {
  return h("input", { type: "number", value, step: "any", ...attrs, oninput: (e) => { const v = parseFloat(e.target.value); if (!Number.isNaN(v)) { set(v); changed(); } } });
}
function text(value, set, attrs = {}) {
  return h("input", { type: "text", value: value ?? "", ...attrs, oninput: (e) => { set(e.target.value); changed(); } });
}
function select(options, value, set) {
  return h("select", { onchange: (e) => { set(e.target.value); changed(); render(); } },
    options.map((o) => (o instanceof Node ? o : h("option", { value: o[0], selected: o[0] === value }, o[1]))));
}
function field(label, input) { return h("label", { class: "f" }, label, input); }
function renameKey(obj, from, to) {
  if (!to || to === from || obj[to]) return false;
  const entries = Object.entries(obj).map(([k, v]) => [k === from ? to : k, v]);
  for (const k of Object.keys(obj)) delete obj[k];
  for (const [k, v] of entries) obj[k] = v;
  return true;
}

// ---------- curves ----------
const G = { w: 640, h: 360, l: 44, r: 16, t: 16, b: 32, tMin: 20, tMax: 100 };
const sx = (t) => G.l + ((t - G.tMin) / (G.tMax - G.tMin)) * (G.w - G.l - G.r);
const sy = (p) => G.t + (1 - p / 100) * (G.h - G.t - G.b);
const ix = (x) => G.tMin + ((x - G.l) / (G.w - G.l - G.r)) * (G.tMax - G.tMin);
const iy = (y) => (1 - (y - G.t) / (G.h - G.t - G.b)) * 100;
const clamp = (v, a, b) => Math.max(a, Math.min(b, v));

function evalCurve(points, t) {
  const p = [...points].sort((a, b) => a.temperature - b.temperature);
  if (!p.length) return 100;
  if (t <= p[0].temperature) return p[0].percent;
  for (let i = 1; i < p.length; i++) if (t <= p[i].temperature) {
    const a = p[i - 1], b = p[i], s = b.temperature - a.temperature;
    return s <= 0 ? b.percent : a.percent + (b.percent - a.percent) * (t - a.temperature) / s;
  }
  return p[p.length - 1].percent;
}

function readSensor(name) {
  if (!state) return null;
  if (name in state.mixes) return state.mixes[name];
  return state.sensors.find((s) => s.id === name)?.value ?? null;
}

function renderCurves() {
  const names = Object.keys(draft.curves);
  const list = h("div", { class: "list" },
    names.map((n) => h("button", { class: n === ui.curve ? "on" : "", onclick: () => { ui.curve = n; render(); } }, n)),
    h("button", { onclick: addCurve }, "+ New curve"));
  const c = draft.curves[ui.curve];
  if (!c) { mount(h("div", { class: "split" }, list, h("div", { class: "empty" }, "No curves yet."))); return; }

  const users = draft.fans.filter((f) => f.curve === ui.curve).map((f) => f.name)
    .concat(Object.entries(draft.profiles).flatMap(([p, pr]) => Object.entries(pr.fanCurves).filter(([, cv]) => cv === ui.curve).map(([f]) => `${f} in ${p}`)));

  const editor = h("div", { class: "panel" },
    h("div", { class: "fields" },
      field("Name", h("input", { type: "text", value: ui.curve, onchange: (e) => renameCurve(ui.curve, e.target.value.trim()) })),
      field("Follows", h("select", { onchange: (e) => { c.sensor = e.target.value; changed(); render(); } }, sensorOptions(c.sensor))),
      field("Hysteresis °C", num(c.hysteresis, (v) => (c.hysteresis = v), { min: 0, max: 15 })),
      field("Speed up %/s", num(c.rampUpPerSecond, (v) => (c.rampUpPerSecond = v), { min: 1, max: 100 })),
      field("Slow down %/s", num(c.rampDownPerSecond, (v) => (c.rampDownPerSecond = v), { min: 1, max: 100 }))),
    h("p", { class: "hint" }, "Drag a point to move it. Click empty space to add one. Double-click a point to remove it. The dashed line is the temperature right now."),
    curveSvg(c),
    h("div", { class: "row", style: "margin-top:14px" },
      h("span", { class: "hint", style: "margin:0" }, users.length ? `Used by ${users.join(", ")}` : "Not used by any fan yet."),
      h("button", { class: "small danger", style: "margin-left:auto", disabled: users.length > 0, title: users.length ? "Move fans to another curve first" : "", onclick: () => { delete draft.curves[ui.curve]; ui.curve = Object.keys(draft.curves)[0]; changed(); render(); } }, "Delete curve")));

  mount(h("div", { class: "split" }, list, editor));
}

function curveSvg(c) {
  const svg = h("svg", { class: "curve", viewBox: `0 0 ${G.w} ${G.h}`, id: "curveSvg" });
  const grid = h("g", { class: "grid" }), axis = h("g", { class: "axis" });
  for (let t = G.tMin; t <= G.tMax; t += 10) {
    grid.append(h("line", { x1: sx(t), x2: sx(t), y1: G.t, y2: G.h - G.b }));
    axis.append(h("text", { x: sx(t), y: G.h - 10, "text-anchor": "middle" }, `${t}°`));
  }
  for (let p = 0; p <= 100; p += 20) {
    grid.append(h("line", { x1: G.l, x2: G.w - G.r, y1: sy(p), y2: sy(p) }));
    axis.append(h("text", { x: G.l - 8, y: sy(p) + 4, "text-anchor": "end" }, `${p}%`));
  }
  svg.append(
    h("defs", {}, h("linearGradient", { id: "fillGrad", x1: 0, x2: 0, y1: 0, y2: 1 },
      h("stop", { offset: "0", "stop-color": "#00d0c8", "stop-opacity": ".22" }),
      h("stop", { offset: "1", "stop-color": "#00d0c8", "stop-opacity": "0" }))),
    grid, axis, h("polygon", { class: "area" }), h("polyline", { class: "line" }), h("g", { class: "pts" }), h("g", { class: "now" }));
  svg.addEventListener("pointerdown", (e) => {
    if (e.target.classList.contains("pt")) return;
    const { x, y } = toSvg(svg, e);
    if (x < G.l || x > G.w - G.r || y < G.t || y > G.h - G.b) return;
    c.points.push({ temperature: Math.round(ix(x)), percent: Math.round(clamp(iy(y), 0, 100)) });
    changed(); drawCurve(svg, c);
  });
  drawCurve(svg, c);
  return svg;
}

function toSvg(svg, e) {
  const pt = svg.createSVGPoint(); pt.x = e.clientX; pt.y = e.clientY;
  return pt.matrixTransform(svg.getScreenCTM().inverse());
}

function drawCurve(svg, c) {
  c.points.sort((a, b) => a.temperature - b.temperature);
  const xs = c.points.map((p) => [sx(clamp(p.temperature, G.tMin, G.tMax)), sy(p.percent)]);
  const first = c.points[0], last = c.points[c.points.length - 1];
  const line = first ? [[G.l, sy(first.percent)], ...xs, [G.w - G.r, sy(last.percent)]] : [];
  svg.querySelector(".line").setAttribute("points", line.map((p) => p.join(",")).join(" "));
  svg.querySelector(".area").setAttribute("points", line.length ? [...line, [G.w - G.r, sy(0)], [G.l, sy(0)]].map((p) => p.join(",")).join(" ") : "");
  const g = svg.querySelector(".pts");
  g.replaceChildren(...c.points.map((p, i) => {
    const dot = h("circle", { class: "pt", cx: xs[i][0], cy: xs[i][1], r: 7 },
      h("title", {}, `${p.temperature}°C → ${p.percent}%`));
    dot.addEventListener("pointerdown", (e) => {
      e.stopPropagation(); dot.setPointerCapture(e.pointerId); dot.classList.add("drag"); ui.dragging = p;
    });
    dot.addEventListener("pointermove", (e) => {
      if (ui.dragging !== p) return;
      const { x, y } = toSvg(svg, e);
      p.temperature = Math.round(clamp(ix(x), G.tMin, G.tMax));
      p.percent = Math.round(clamp(iy(y), 0, 100));
      dot.setAttribute("cx", sx(p.temperature)); dot.setAttribute("cy", sy(p.percent));
      drawCurveLineOnly(svg, c); changed();
    });
    dot.addEventListener("pointerup", () => { ui.dragging = null; drawCurve(svg, c); });
    dot.addEventListener("dblclick", () => { if (c.points.length > 1) { c.points.splice(c.points.indexOf(p), 1); changed(); drawCurve(svg, c); } });
    return dot;
  }));
  drawNowMarker();
}
function drawCurveLineOnly(svg, c) {
  const pts = [...c.points].sort((a, b) => a.temperature - b.temperature);
  const line = [[G.l, sy(pts[0].percent)], ...pts.map((p) => [sx(p.temperature), sy(p.percent)]), [G.w - G.r, sy(pts[pts.length - 1].percent)]];
  svg.querySelector(".line").setAttribute("points", line.map((p) => p.join(",")).join(" "));
  svg.querySelector(".area").setAttribute("points", [...line, [G.w - G.r, sy(0)], [G.l, sy(0)]].map((p) => p.join(",")).join(" "));
  drawNowMarker();
}
function drawNowMarker() {
  const svg = $("curveSvg"), c = draft?.curves[ui.curve];
  if (!svg || !c) return;
  const t = readSensor(c.sensor), g = svg.querySelector(".now");
  if (t === null || t === undefined) { g.replaceChildren(); return; }
  const tc = clamp(t, G.tMin, G.tMax), p = evalCurve(c.points, t);
  g.replaceChildren(
    h("line", { x1: sx(tc), x2: sx(tc), y1: G.t, y2: G.h - G.b }),
    h("circle", { cx: sx(tc), cy: sy(p), r: 4 }),
    h("text", { x: Math.min(sx(tc) + 8, G.w - 120), y: G.h - G.b - 10 }, `${fmt(t, 1)}°C → ${fmt(p)}%`));
}

function addCurve() {
  let n = "New curve", i = 2;
  while (draft.curves[n]) n = `New curve ${i++}`;
  const sensor = Object.keys(draft.mixes)[0] || "";
  draft.curves[n] = { sensor, points: [{ temperature: 35, percent: 30 }, { temperature: 60, percent: 50 }, { temperature: 80, percent: 100 }], hysteresis: 2, rampUpPerSecond: 25, rampDownPerSecond: 6 };
  ui.curve = n; changed(); render();
}
function renameCurve(from, to) {
  if (!renameKey(draft.curves, from, to)) { render(); return; }
  for (const f of draft.fans) if (f.curve === from) f.curve = to;
  for (const p of Object.values(draft.profiles)) for (const [k, v] of Object.entries(p.fanCurves)) if (v === from) p.fanCurves[k] = to;
  ui.curve = to; changed(); render();
}

// ---------- fans ----------
function renderFans() {
  const curves = Object.keys(draft.curves).map((c) => [c, c]);
  const controls = hardware.controls.map((c) => [c.id, `${c.name} · ${c.hardware}`]);
  const rpms = [["", "None"], ...hardware.sensors.filter((s) => s.kind === "fanRpm").map((s) => [s.id, `${s.name} · ${s.hardware}`])];
  const known = (id) => controls.some(([v]) => v === id);

  const rows = draft.fans.map((f, i) => {
    const job = calJobs[f.name];
    return h("tr", {},
      h("td", {}, h("input", { type: "checkbox", checked: f.enabled, title: "Controlled by Aircurve", onchange: (e) => { f.enabled = e.target.checked; changed(); } })),
      h("td", {}, h("input", { type: "text", value: f.name, onchange: (e) => renameFan(f, e.target.value.trim()) })),
      h("td", {}, select(known(f.control) ? controls : [[f.control, `${f.control} (not found)`], ...controls], f.control, (v) => (f.control = v))),
      h("td", {}, select(rpms, f.rpmSensor ?? "", (v) => (f.rpmSensor = v || null))),
      h("td", {}, select(curves, f.curve, (v) => (f.curve = v))),
      h("td", {}, num(f.minPercent, (v) => (f.minPercent = v), { min: 0, max: 100 })),
      h("td", {}, num(f.maxPercent, (v) => (f.maxPercent = v), { min: 0, max: 100 })),
      h("td", {}, h("input", { type: "checkbox", checked: f.allowStop, title: "Let the fan stop when the curve is below its minimum", onchange: (e) => { f.allowStop = e.target.checked; changed(); } })),
      h("td", { class: "num", "data-fanlive": f.name, style: "white-space:nowrap;color:var(--muted)" }, "…"),
      h("td", { style: "white-space:nowrap" },
        h("button", { class: "small", disabled: !f.rpmSensor || dirty() || job?.status === "running", title: dirty() ? "Save first" : "Measure where this fan stops and starts", onclick: () => calibrate(f.name) },
          job?.status === "running" ? "Measuring…" : "Calibrate"),
        " ",
        h("button", { class: "small danger", title: "Remove", onclick: () => { draft.fans.splice(i, 1); changed(); render(); } }, "✕")));
  });

  const unused = hardware.controls.filter((c) => !draft.fans.some((f) => f.control === c.id));
  mount(
    h("h2", {}, "Fans and pumps"),
    h("p", { class: "hint" }, "Each row is one fan header or pump. Minimum keeps a fan from stalling. Calibrate measures it for you (about a minute; the fan will speed up and slow down)."),
    h("div", { class: "panel", style: "overflow-x:auto" },
      h("table", { class: "t fantable" },
        h("thead", {}, h("tr", {}, ["On", "Name", "Control", "RPM sensor", "Curve", "Min %", "Max %", "Can stop", "Now", ""].map((x) => h("th", {}, x)))),
        h("tbody", {}, rows))),
    unused.length ? h("div", { class: "row", style: "margin-top:12px" }, h("span", { class: "hint", style: "margin:0" }, "Not added yet:"),
      unused.map((c) => h("button", { class: "small", onclick: () => addFan(c) }, `+ ${c.hardware} · ${c.name}`))) : null,
    Object.values(calJobs).some((j) => j.log.length) ? h("div", { class: "panel", style: "margin-top:16px" },
      h("h2", {}, "Calibration"), Object.values(calJobs).map((j) => h("div", { class: "hint num" }, `${j.fan}: ${j.status}. ${j.log.slice(-3).join(" · ")}`))) : null);
  updateLive();
}
function addFan(c) {
  draft.fans.push({ name: `${c.name} (${c.hardware})`, control: c.id, rpmSensor: c.rpmSensorId, curve: Object.keys(draft.curves)[0] ?? "", minPercent: 20, maxPercent: 100, allowStop: false, startPercent: null, maxRpm: null, enabled: true });
  changed(); render();
}
function renameFan(f, to) {
  if (!to || draft.fans.some((x) => x !== f && x.name === to)) { render(); return; }
  for (const p of Object.values(draft.profiles)) if (f.name in p.fanCurves) { p.fanCurves[to] = p.fanCurves[f.name]; delete p.fanCurves[f.name]; }
  f.name = to; changed();
}

let calJobs = {};
async function calibrate(name) {
  const r = await api.send("POST", "calibrate/" + encodeURIComponent(name));
  if (!r.ok) { alertBar("Calibration could not start."); return; }
  watchCalibration();
}
async function watchCalibration() {
  const jobs = await api.get("calibrate");
  calJobs = Object.fromEntries(jobs.map((j) => [j.fan, j]));
  if (tab === "fans") renderFans();
  if (jobs.some((j) => j.status === "running")) setTimeout(watchCalibration, 1500);
  else if (jobs.some((j) => j.status === "done") && !dirty()) { await loadConfig(); render(); }
}

// ---------- lighting ----------
function gradientCss(stops) {
  const s = [...stops].sort((a, b) => a.temperature - b.temperature);
  if (!s.length) return "transparent";
  const lo = s[0].temperature, hi = s[s.length - 1].temperature || lo + 1;
  return `linear-gradient(90deg, ${s.map((x) => `${x.color} ${((x.temperature - lo) / Math.max(1, hi - lo)) * 100}%`).join(", ")})`;
}
function ruleEditor(rules, i) {
  const r = rules[i];
  const devices = [["*", "All devices"], ...hardware.lights.map((d) => [d.name, d.name])];
  if (!devices.some(([v]) => v === r.device)) devices.push([r.device, `${r.device} (name contains)`]);
  const body = [];
  if (r.mode === "static") body.push(field("Color", h("input", { type: "color", value: r.color, oninput: (e) => { r.color = e.target.value; changed(); } })));
  if (r.mode === "temperature") {
    body.push(field("Follows", h("select", { onchange: (e) => { r.sensor = e.target.value; changed(); } }, sensorOptions(r.sensor))));
    body.push(h("div", { style: "flex-basis:100%" },
      h("div", { class: "stops" },
        r.gradient.map((s, j) => h("span", { class: "stop" },
          num(s.temperature, (v) => { s.temperature = v; }, { min: 0, max: 120 }), "°C",
          h("input", { type: "color", value: s.color, oninput: (e) => { s.color = e.target.value; changed(); e.target.closest(".card").querySelector(".swatchbar").style.background = gradientCss(r.gradient); } }),
          h("button", { class: "small danger", disabled: r.gradient.length <= 1, onclick: () => { r.gradient.splice(j, 1); changed(); render(); } }, "✕"))),
        h("button", { class: "small", onclick: () => { const last = r.gradient[r.gradient.length - 1]; r.gradient.push({ temperature: (last?.temperature ?? 40) + 10, color: last?.color ?? "#ffffff" }); changed(); render(); } }, "+ Stop")),
      h("div", { class: "swatchbar", style: `background:${gradientCss(r.gradient)}` })));
  }
  return h("div", { class: "card" },
    h("div", { class: "head" },
      h("strong", {}, `Rule ${i + 1}`),
      h("button", { class: "small", disabled: i === 0, title: "Move up", onclick: () => { [rules[i - 1], rules[i]] = [rules[i], rules[i - 1]]; changed(); render(); } }, "↑"),
      h("button", { class: "small danger", style: "margin-left:auto", onclick: () => { rules.splice(i, 1); changed(); render(); } }, "Remove")),
    h("div", { class: "fields" },
      field("Device", select(devices, r.device, (v) => (r.device = v))),
      field("Mode", select([["temperature", "Follow temperature"], ["static", "Single color"], ["off", "Off"]], r.mode, (v) => {
        r.mode = v;
        if (v === "temperature" && !r.gradient.length) r.gradient = [{ temperature: 35, color: "#2f6bff" }, { temperature: 80, color: "#ff2a1a" }];
        if (v === "temperature" && !r.sensor) r.sensor = Object.keys(draft.mixes)[0] ?? "";
      })),
      body));
}
function rulesSection(rules) {
  return [
    rules.map((_, i) => ruleEditor(rules, i)),
    h("button", { class: "ghost", onclick: () => { rules.push({ device: "*", mode: "static", color: "#2f6bff", sensor: null, gradient: [] }); changed(); render(); } }, "+ Add rule"),
  ];
}
function renderLighting() {
  const devs = hardware.lights.length
    ? h("div", { class: "row" }, hardware.lights.map((d) => h("span", { class: "tag" }, `${d.name} · ${d.ledCount} LEDs`)))
    : h("div", { class: "empty" }, "No devices. Start OpenRGB, turn on its SDK server (Settings → SDK Server → Start Server), then reload this page.");
  mount(
    h("h2", {}, "Devices from OpenRGB"), devs,
    h("h2", {}, "Rules"),
    h("p", { class: "hint" }, "For each device the first rule that matches wins. Put specific devices above “All devices”. A profile can replace these rules on the Profiles tab."),
    rulesSection(draft.lighting));
}

// ---------- profiles ----------
function renderProfiles() {
  const curves = Object.keys(draft.curves);
  const cards = Object.entries(draft.profiles).map(([name, p]) => h("div", { class: "card" },
    h("div", { class: "head" },
      h("input", { type: "text", value: name, onchange: (e) => { const to = e.target.value.trim(); if (renameKey(draft.profiles, name, to) && draft.defaultProfile === name) draft.defaultProfile = to; changed(); render(); } }),
      h("label", { class: "row" }, h("input", { type: "radio", name: "def", checked: draft.defaultProfile === name, onchange: () => { draft.defaultProfile = name; changed(); } }), "Default"),
      h("button", { class: "small danger", style: "margin-left:auto", disabled: draft.defaultProfile === name, onclick: () => { delete draft.profiles[name]; changed(); render(); } }, "Delete")),
    h("div", { class: "fields" },
      field("Turns on when these apps run (comma separated, e.g. cs2, Cyberpunk2077)",
        h("input", { type: "text", style: "width:420px", value: p.processes.join(", "), oninput: (e) => { p.processes = e.target.value.split(",").map((s) => s.trim()).filter(Boolean); changed(); } })),
      field("Priority (higher wins)", num(p.priority, (v) => (p.priority = v)))),
    h("table", { class: "t" },
      h("thead", {}, h("tr", {}, h("th", {}, "Fan"), h("th", {}, "Curve in this profile"))),
      h("tbody", {}, draft.fans.map((f) => h("tr", {},
        h("td", {}, f.name),
        h("td", {}, select([["", `Fan's own (${f.curve})`], ...curves.map((c) => [c, c])], p.fanCurves[f.name] ?? "", (v) => { if (v) p.fanCurves[f.name] = v; else delete p.fanCurves[f.name]; })))))),
    h("div", { style: "margin-top:12px" },
      p.lighting
        ? [h("div", { class: "row" }, h("span", { class: "hint", style: "margin:0" }, "This profile has its own lighting."), h("button", { class: "small", onclick: () => { p.lighting = null; changed(); render(); } }, "Use global lighting")), h("div", { style: "margin-top:10px" }, rulesSection(p.lighting))]
        : h("button", { class: "small", onclick: () => { p.lighting = structuredClone(draft.lighting); changed(); render(); } }, "Give this profile its own lighting"))));
  mount(
    h("h2", {}, "Profiles"),
    h("p", { class: "hint" }, "Auto mode uses the highest-priority profile whose app is running, otherwise the default. Pick a profile in the top bar to lock it."),
    cards,
    h("button", { class: "ghost", onclick: () => { let n = "New profile", i = 2; while (draft.profiles[n]) n = `New profile ${i++}`; draft.profiles[n] = { fanCurves: {}, processes: [], priority: 0, lighting: null }; changed(); render(); } }, "+ Add profile"));
}

// ---------- sensors & mixes ----------
function renderSensors() {
  const temps = hardware.sensors.filter((s) => s.kind === "temperature");
  const mixCards = Object.entries(draft.mixes).map(([name, m]) => h("div", { class: "card" },
    h("div", { class: "head" },
      h("input", { type: "text", value: name, onchange: (e) => renameMix(name, e.target.value.trim()) }),
      select([["max", "Hottest of"], ["average", "Average of"], ["min", "Coolest of"]], m.mode, (v) => (m.mode = v)),
      h("button", { class: "small danger", style: "margin-left:auto", onclick: () => { delete draft.mixes[name]; changed(); render(); } }, "Delete")),
    h("div", { class: "row" }, temps.map((s) => h("label", { class: "row tag" },
      h("input", { type: "checkbox", checked: m.sources.includes(s.id), onchange: (e) => { m.sources = e.target.checked ? [...m.sources, s.id] : m.sources.filter((x) => x !== s.id); changed(); } }),
      `${s.hardware} · ${s.name}`)))));
  const kinds = { temperature: "°C", fanRpm: "rpm", control: "%", load: "%" };
  mount(
    h("h2", {}, "Mixes"),
    h("p", { class: "hint" }, "A mix combines sensors into one value that curves and lighting can follow. If any sensor in a mix stops reporting, fans using it go to 100%."),
    mixCards,
    h("button", { class: "ghost", onclick: () => { let n = "New mix", i = 2; while (draft.mixes[n]) n = `New mix ${i++}`; draft.mixes[n] = { sources: [], mode: "max" }; changed(); render(); } }, "+ Add mix"),
    h("h2", {}, "Everything Aircurve can see"),
    h("div", { class: "panel", style: "overflow-x:auto" }, h("table", { class: "t" },
      h("thead", {}, h("tr", {}, ["Hardware", "Sensor", "Value", "Id"].map((x) => h("th", {}, x)))),
      h("tbody", {}, hardware.sensors.map((s) => h("tr", {},
        h("td", {}, s.hardware), h("td", {}, s.name),
        h("td", { class: "num", style: "white-space:nowrap" }, h("span", { "data-sensor": s.id }, fmt(s.value, 1)), " ", kinds[s.kind] ?? ""),
        h("td", { class: "num hint", style: "margin:0;font-size:11px" }, s.id)))))));
}
function renameMix(from, to) {
  if (!renameKey(draft.mixes, from, to)) { render(); return; }
  for (const c of Object.values(draft.curves)) if (c.sensor === from) c.sensor = to;
  const rules = [...draft.lighting, ...Object.values(draft.profiles).flatMap((p) => p.lighting ?? [])];
  for (const r of rules) if (r.sensor === from) r.sensor = to;
  draft.emergencySensors = draft.emergencySensors.map((s) => (s === from ? to : s));
  changed(); render();
}

// ---------- settings ----------
function renderSettings() {
  const raw = h("textarea", { spellcheck: "false" }, JSON.stringify(draft, null, 2));
  mount(
    h("h2", {}, "Safety"),
    h("div", { class: "panel" },
      h("div", { class: "fields" },
        field("Emergency at °C", num(draft.emergencyTemperature, (v) => (draft.emergencyTemperature = v), { min: 50, max: 110 })),
        field("Update every (ms)", num(draft.pollIntervalMs, (v) => (draft.pollIntervalMs = v), { min: 250, max: 10000, step: 250 }))),
      h("p", { class: "hint" }, "When any of these reach the emergency temperature, every fan goes to 100% until they are 5°C below it."),
      h("div", { class: "row" }, Object.keys(draft.mixes).map((m) => h("label", { class: "row tag" },
        h("input", { type: "checkbox", checked: draft.emergencySensors.includes(m), onchange: (e) => { draft.emergencySensors = e.target.checked ? [...draft.emergencySensors, m] : draft.emergencySensors.filter((x) => x !== m); changed(); } }), m)))),
    h("h2", {}, "OpenRGB"),
    h("div", { class: "panel" }, h("div", { class: "fields" },
      field("Enabled", h("input", { type: "checkbox", checked: draft.openRgb.enabled, onchange: (e) => { draft.openRgb.enabled = e.target.checked; changed(); } })),
      field("Host", text(draft.openRgb.host, (v) => (draft.openRgb.host = v))),
      field("Port", num(draft.openRgb.port, (v) => (draft.openRgb.port = v))))),
    h("h2", {}, "Config file"),
    h("p", { class: "hint" }, "The whole config as JSON, for copying or bulk edits."),
    raw,
    h("div", { class: "row", style: "margin-top:10px" },
      h("button", { class: "ghost", onclick: () => { try { draft = JSON.parse(raw.value); changed(); alertBar("Loaded into the editor. Save to apply."); } catch (e) { alertBar("That isn't valid JSON: " + e.message); } } }, "Use this JSON"),
      h("button", { class: "ghost", onclick: () => { const a = h("a", { href: URL.createObjectURL(new Blob([JSON.stringify(draft, null, 2)], { type: "application/json" })), download: "aircurve-config.json" }); a.click(); } }, "Download")));
}

// ---------- save bar ----------
function renderSavebar(msg, isError) {
  const bar = $("savebar");
  bar.hidden = !dirty() && !msg;
  bar.classList.toggle("error", !!isError);
  $("saveMsg").textContent = msg ?? "Unsaved changes";
  $("save").hidden = !dirty();
  $("discard").hidden = !dirty();
}
function alertBar(msg) { renderSavebar(msg, true); setTimeout(() => renderSavebar(), 5000); }
$("discard").onclick = () => { draft = structuredClone(saved); render(); renderSavebar(); };
$("save").onclick = async () => {
  const r = await api.send("PUT", "config", draft);
  if (r.ok) { await loadConfig(); render(); renderSavebar("Saved. The fans follow the new settings now."); setTimeout(() => renderSavebar(), 2500); }
  else {
    const body = await r.json().catch(() => ({}));
    renderSavebar((body.errors ?? ["Save failed."]).join(" "), true);
  }
};
window.addEventListener("beforeunload", (e) => { if (draft && dirty()) e.preventDefault(); });

// ---------- boot ----------
function render() {
  if (!draft) return;
  ({ overview: renderOverview, curves: renderCurves, fans: renderFans, lighting: renderLighting, profiles: renderProfiles, sensors: renderSensors, settings: renderSettings }[tab] ?? renderOverview)();
  renderSavebar();
}
window.addEventListener("hashchange", () => { const t = location.hash.slice(1); if (t && t !== tab) go(t); });

(async () => {
  renderTabs();
  await Promise.all([loadConfig(), loadHardware()]).catch(() => {});
  await poll();
  render();
  watchCalibration().catch(() => {});
  setInterval(poll, 1000);
})();
