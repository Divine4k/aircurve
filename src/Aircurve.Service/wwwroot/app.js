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
  for (const kid of kids.flat(Infinity)) if (kid !== null && kid !== undefined && kid !== false) el.append(kid instanceof Node ? kid : String(kid));
  return el;
}
const $ = (id) => document.getElementById(id);
const mount = (...kids) => $("view").replaceChildren(...kids.flat(Infinity).filter((k) => k !== null && k !== undefined && k !== false));
const fmt = (v, d = 0) => (v === null || v === undefined || Number.isNaN(v) ? "–" : Number(v).toFixed(d));

// ---------- state ----------
let state = null;           // live engine state
let update = null;          // update status from the service
let hardware = { sensors: [], controls: [], lights: [] };
let saved = null;           // config as the service has it
let draft = null;           // config being edited
let tab = location.hash.slice(1) || "overview";
const trend = {};           // mix name -> recent values
const ui = { curve: null, dragging: null, filter: "", closed: new Set(), monitorKey: "" };

const TABS = [
  ["overview", "Overview"], ["monitor", "Monitor"], ["curves", "Curves"], ["fans", "Fans"],
  ["lighting", "Lighting"], ["profiles", "Profiles"], ["mixes", "Mixes"], ["settings", "Settings"],
];

const ICONS = {
  overview: "M3 3h6v6H3zM11 3h6v6h-6zM3 11h6v6H3zM11 11h6v6h-6z",
  monitor: "M2 10h4l2-5 4 10 2-5h4",
  curves: "M3 17V3M3 17h14M5 14c5 0 5-8 11-9",
  fans: "M10 8.2c0-4 2-6 4-5s1 4-2 5.4M11.8 10c4 0 6 2 5 4s-4 1-5.4-2M10 11.8c0 4-2 6-4 5s-1-4 2-5.4M8.2 10c-4 0-6-2-5-4s4-1 5.4 2M10 9.2a.8.8 0 1 0 0 1.6.8.8 0 0 0 0-1.6",
  lighting: "M7.2 13.2a5 5 0 1 1 5.6 0V15H7.2zM8 17.5h4",
  profiles: "M3 5h4M11 5h6M3 10h9M16 10h1M3 15h2M9 15h8M9 3.5v3M14 8.5v3M7 13.5v3",
  mixes: "M3 5h4l6 10h4M3 15h4l1.8-3M17 5h-4l-1.8 3",
  settings: "M10 7.2a2.8 2.8 0 1 0 0 5.6 2.8 2.8 0 0 0 0-5.6M10 2v2.2M10 15.8V18M2 10h2.2M15.8 10H18M4.3 4.3l1.6 1.6M14.1 14.1l1.6 1.6M4.3 15.7l1.6-1.6M14.1 5.9l1.6-1.6",
};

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

async function pollUpdate() {
  try {
    const before = update;
    update = await api.get("update");
    // The service came back as a different version: load the new dashboard.
    if (before && before.current !== update.current) { location.reload(); return; }
    renderUpdatePill();
    if (tab === "settings") renderUpdatePanel();
  } catch { /* the service restarts during an update */ }
  setTimeout(pollUpdate, update && (update.state === "downloading" || update.state === "installing") ? 1500 : 15000);
}
function startUpdate() {
  api.send("POST", "update/install").then(async (r) => {
    if (!r.ok) { const b = await r.json().catch(() => ({})); alertBar((b.errors ?? ["The update could not start."]).join(" ")); }
    update = await api.get("update"); renderUpdatePill(); if (tab === "settings") renderUpdatePanel();
    pollUpdateSoon();
  });
}
let soonTimer = null;
function pollUpdateSoon() {
  clearInterval(soonTimer);
  let n = 0;
  soonTimer = setInterval(async () => {
    try {
      const u = await api.get("update");
      if (update && u.current !== update.current) location.reload();
      update = u; renderUpdatePill(); if (tab === "settings") renderUpdatePanel();
      if (u.state === "error" || u.state === "idle") clearInterval(soonTimer);
    } catch { /* restarting */ }
    if (++n > 400) clearInterval(soonTimer);
  }, 1500);
}
function renderUpdatePill() {
  const el = $("updatePill");
  if (!el || !update) return;
  const busy = update.state === "downloading" || update.state === "installing";
  el.hidden = !(update.available || busy);
  el.disabled = busy;
  el.textContent = update.state === "downloading" ? `Downloading ${update.progress}%` : update.state === "installing" ? "Installing…" : `Update to ${update.latest}`;
  el.onclick = startUpdate;
}
function renderUpdatePanel() {
  const panel = $("updatePanel");
  if (!panel || !update) return;
  const busy = update.state === "downloading" || update.state === "installing" || update.state === "checking";
  const line = update.state === "downloading" ? `Downloading the new version… ${update.progress}%`
    : update.state === "installing" ? "Installing. Aircurve restarts by itself in under a minute."
    : update.state === "checking" ? "Checking…"
    : update.available ? `Version ${update.latest} is ready to install.`
    : update.latest ? "You have the newest version." : "Not checked yet.";
  panel.replaceChildren(...[
    h("div", { class: "row" },
      h("div", {}, h("div", {}, "Installed version ", h("strong", { class: "num" }, update.current)),
        h("div", { class: "hint", style: "margin:4px 0 0" }, line)),
      h("span", { style: "margin-left:auto" }),
      h("button", { class: "ghost", disabled: busy, onclick: async () => { update = await (await api.send("POST", "update/check")).json(); renderUpdatePill(); renderUpdatePanel(); } }, "Check for updates"),
      update.available ? h("button", { class: "primary", disabled: busy, onclick: startUpdate }, `Update to ${update.latest}`) : null),
    update.message && update.state !== "installing" ? h("div", { class: "alert " + (update.state === "error" ? "warn" : ""), style: "margin-top:12px" }, update.message) : null,
    update.available && update.notes ? h("div", { class: "hint", style: "margin:12px 0 0;white-space:pre-wrap" }, "What's new: " + update.notes) : null,
  ].filter(Boolean));
}

// The screen reads as often as the service does, so a faster setting really looks faster.
const pollEvery = () => Math.max(250, Math.min(10000, saved?.pollIntervalMs ?? 1000));
const trendLength = () => Math.round(120000 / pollEvery());   // two minutes of history
// A minimized or covered window asks for nothing: the service then drops to its slow, cheap rhythm.
async function pollLoop() {
  if (document.hidden) { setTimeout(pollLoop, 1000); return; }
  await poll(); setTimeout(pollLoop, pollEvery());
}
document.addEventListener("visibilitychange", () => { if (!document.hidden && tab === "lighting") startPreviews(); });

let unreachable = false;
async function poll() {
  try {
    state = await api.get("state");
    // The service was not there when the window opened (or went away and came back): load what was missed.
    if (!draft) { await Promise.all([loadConfig(), loadHardware()]); renderTabs(); render(); }
    if (unreachable) { unreachable = false; $("alerts").replaceChildren(); render(); }
    for (const [k, v] of Object.entries(state.mixes)) {
      (trend[k] ||= []).push(v);
      if (trend[k].length > trendLength()) trend[k].shift();
    }
    renderHeader();
    renderAlerts();
    if (tab === "overview") renderOverview();
    else updateLive();
  } catch {
    unreachable = true;
    $("alerts").replaceChildren(h("div", { class: "alert hot" }, "Aircurve's fan service is not answering. Aircurve is trying to start it again; this page fills in by itself as soon as it is back."));
  }
}

// ---------- header ----------
function renderTabs() {
  $("tabs").replaceChildren(...TABS.map(([id, label]) =>
    h("button", { "aria-current": tab === id ? "page" : null, title: label, onclick: () => go(id) },
      h("svg", { viewBox: "0 0 20 20", "aria-hidden": "true" }, h("path", { d: ICONS[id] })), h("span", {}, label))));
}
function go(id) {
  tab = id; location.hash = id; renderTabs(); render();
  // Parts can show up after the app started, so look again when the Lighting tab opens.
  if (id === "lighting") { usbInfo = null; loadHardware().then(() => { if (tab === "lighting") render(); }).catch(() => {}); }
}

const lockProfile = (name) => api.send("POST", "profile", { name }).then(poll).then(() => { if (tab === "profiles") render(); });
// Why the running profile is running, as a sentence.
function profileWhy() {
  const r = state.profileReason ?? "default";
  if (r === "manual") return "locked by you until you pick Automatic";
  if (r === "load") return "switched on automatically because the PC is working hard";
  if (r.startsWith("app:")) return `switched on automatically because ${r.slice(4)} is open`;
  return "automatic: your everyday profile, since none of the listed apps is open";
}
function renderHeader() {
  if (!saved || !state) return;
  const names = Object.keys(saved.profiles);
  const manual = state.manualProfile;
  $("profileNow").replaceChildren("Profile ", h("strong", {}, state.activeProfile || "none"), ` · ${profileWhy()}`);
  $("profiles").replaceChildren(
    h("button", { class: manual ? "" : "on", title: "Let Aircurve pick: a profile whose app is open, otherwise your everyday profile", onclick: () => lockProfile(null) }, "Automatic"),
    ...names.map((n) => h("button", { class: (manual === n ? "on " : "") + (state.activeProfile === n ? "live" : ""), title: `Use ${n} until you pick something else`, onclick: () => lockProfile(n) }, n)));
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

let ovKey = "";
function renderOverview() {
  if (!state) return;
  const key = JSON.stringify([Object.keys(state.mixes), state.fans.map((f) => [f.name, f.manual, f.calibrating]),
    state.lights.map((l) => l.device), state.lightingConnected, saved?.lightingEnabled]);
  if (key !== ovKey || !$("ov")) { buildOverview(); ovKey = key; }
  updateOverview();
}

// Built once and then updated in place, so a slider keeps its grip while numbers change under it.
function buildOverview() {
  const temps = Object.keys(state.mixes).map((name) =>
    h("div", { class: "tile", "data-mix": name },
      h("div", { class: "label" }, name),
      h("div", { class: "value num" }, h("span", { "data-v": "" }), h("small", {}, "°C")),
      h("div", { "data-spark": "" })));

  const fans = state.fans.map((f) => {
    const cfg = saved?.fans.find((x) => x.name === f.name);
    const mode = (label, manual) => h("button", { class: f.manual === manual ? "on" : "", disabled: f.calibrating,
      title: manual ? "Hold a fixed speed you choose" : "Follow the curve", onclick: () => {
        if (f.manual !== manual) setManual(f.name, manual, manual ? Math.round(liveFan(f.name)?.applied ?? cfg?.manualPercent ?? 50) : cfg?.manualPercent ?? 50);
      } }, label);
    return h("div", { class: "fan", "data-fan": f.name },
      h("div", { class: "fan-head" },
        h("button", { class: "name rename", title: "Click to rename", onclick: (e) => {
          const input = h("input", { type: "text", class: "name-edit", value: f.name, maxlength: 60, "aria-label": "Fan name" });
          let done = false;
          const finish = (keep) => { if (done) return; done = true; const to = input.value.trim(); if (keep && to && to !== f.name) renameFanNow(f.name, to); else { ovKey = ""; renderOverview(); } };
          input.addEventListener("keydown", (ev) => { if (ev.key === "Enter") finish(true); if (ev.key === "Escape") finish(false); });
          input.addEventListener("blur", () => finish(true));
          e.currentTarget.replaceWith(input); input.focus(); input.select();
        } }, h("span", {}, f.name), h("span", { class: "pen", "aria-hidden": "true" }, "✎")),
        h("div", { class: "seg" }, mode("Auto", false), mode("Manual", true))),
      h("div", { class: "fan-read" },
        h("span", { class: "big num" }, h("span", { "data-pct": "" }), h("small", {}, "%")),
        h("span", { class: "rpm num", "data-rpm": "" })),
      f.manual
        ? h("input", { type: "range", min: 0, max: 100, step: 1, value: cfg?.manualPercent ?? f.applied, "aria-label": `${f.name} speed`,
          oninput: (e) => slideManual(f.name, +e.target.value) })
        : h("div", { class: "bar" }, h("i", { "data-bar": "" })),
      h("div", { class: "sub", "data-sub": "" }));
  });

  const lights = !state.lightingConnected
    ? h("div", { class: "hint", style: "margin:0" }, saved?.lightingEnabled === false ? "Lighting is turned off in Settings." : "No lighting devices found yet. Close L-Connect and NZXT CAM if they are open.")
    : state.lights.length
      ? h("div", { class: "chips" }, state.lights.map((l) =>
        h("div", { class: "chip", "data-light": l.index },
          h("span", { class: "dot" }), h("span", { class: "chip-name", title: l.device }, l.device), h("span", { class: "chip-mode", "data-mode": "" }))))
      : h("div", { class: "hint", style: "margin:0" }, "No lighting rule matches any device.");

  mount(h("div", { id: "ov" },
    h("h2", {}, "Temperatures"),
    temps.length ? h("div", { class: "tiles" }, temps) : h("div", { class: "empty" }, "No temperature mixes yet. Add them on the Mixes tab."),
    h("h2", {}, "Fans and pumps"),
    fans.length ? h("div", { class: "fans" }, fans) : h("div", { class: "empty" }, "No fans are switched on. Turn them on in the Fans tab."),
    h("h2", {}, "Lighting"), lights));
}

const liveFan = (name) => state?.fans.find((x) => x.name === name);

function updateOverview() {
  for (const el of document.querySelectorAll("[data-mix]")) {
    const v = state.mixes[el.dataset.mix];
    el.style.setProperty("--heat", heat(v));
    el.querySelector("[data-v]").textContent = fmt(v);
    el.querySelector("[data-spark]").replaceChildren(spark(trend[el.dataset.mix] || []));
  }
  for (const el of document.querySelectorAll("[data-fan]")) {
    const f = liveFan(el.dataset.fan);
    if (!f) continue;
    el.classList.toggle("problem", !!f.problem);
    el.querySelector("[data-pct]").textContent = fmt(f.applied);
    el.querySelector("[data-rpm]").textContent = f.rpm === null ? "" : `${fmt(f.rpm)} rpm`;
    const bar = el.querySelector("[data-bar]");
    if (bar) bar.style.width = `${Math.max(0, Math.min(100, f.applied))}%`;
    el.querySelector("[data-sub]").textContent = f.calibrating ? "Calibrating…"
      : f.problem ? f.problem
      : f.manual ? (state.emergency ? "Manual, overridden by the emergency limit" : "Fixed speed" + (f.temperature === null ? "" : ` · ${fmt(f.temperature)}°C`))
      : `${f.curve} curve · ${fmt(f.temperature)}°C`;
  }
  for (const el of document.querySelectorAll("[data-light]")) {
    const l = state.lights.find((x) => String(x.index) === el.dataset.light);
    if (!l) continue;
    const dot = el.querySelector(".dot");
    dot.style.background = l.color; dot.style.boxShadow = `0 0 12px ${l.color}`;
    el.querySelector("[data-mode]").textContent = l.mode;
  }
}

// Manual speed is applied at once, without the Save bar.
async function setManual(name, manual, percent) {
  const r = await api.send("POST", "fans/manual", { name, manual, percent });
  if (!r.ok) { alertBar("Could not change that fan."); return; }
  for (const cfg of [saved, draft]) {
    const f = cfg?.fans.find((x) => x.name === name);
    if (f) { f.manual = manual; f.manualPercent = percent; }
  }
  await poll();
}
// A new name is applied at once too. Profiles follow it.
async function renameFanNow(name, to) {
  const r = await api.send("POST", "fans/rename", { name, to });
  if (!r.ok) {
    const why = await r.json().catch(() => null);
    alertBar(why?.errors?.[0] ?? "Could not rename that fan.");
  } else for (const cfg of [saved, draft]) {
    const f = cfg?.fans.find((x) => x.name === name);
    if (!f) continue;
    for (const p of Object.values(cfg.profiles)) if (name in p.fanCurves) { p.fanCurves[to] = p.fanCurves[name]; delete p.fanCurves[name]; }
    f.name = to;
  }
  ovKey = "";
  await poll();
}
const slideTimers = {};
function slideManual(name, percent) {
  clearTimeout(slideTimers[name]);
  slideTimers[name] = setTimeout(() => setManual(name, true, percent), 120);
}

// Cheap live updates on editor tabs (do not rebuild inputs the user is typing in).
function updateLive() {
  if (tab === "settings" && $("usage")) api.get("usage").then((u) => { const el = $("usage"); if (el) el.textContent = `${fmt(u.cpuPercent, 1)} % of the processor · ${fmt(u.memoryMb)} MB of memory`; }).catch(() => {});
  if (tab === "curves") {
    // The grouping follows the running profile; rebuild it when that changes, unless something is being typed.
    if (!ui.curveOpen && curveUse && curveUse !== curveUseKey() && !["INPUT", "SELECT"].includes(document.activeElement?.tagName)) render();
    drawNowMarker(); updateCurveCards();
  }
  if (tab === "fans") for (const el of document.querySelectorAll("[data-fanlive]")) {
    const f = state.fans.find((x) => x.name === el.dataset.fanlive);
    el.textContent = f ? `${fmt(f.applied)}% · ${f.rpm === null ? "no rpm" : fmt(f.rpm) + " rpm"}` : "not running";
  }
  if (tab === "monitor") updateMonitor();
  if (tab === "lighting") for (const el of document.querySelectorAll("[data-lightinfo]")) el.textContent = lightInfo(+el.dataset.lightinfo);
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

// What a curve asks for right now, without hysteresis: { t: temperature, p: percent }, or null with no reading.
// A mix curve reports the temperature of the curve that decides it.
function curveNow(name, depth = 0) {
  const c = draft.curves[name];
  if (!c || depth > 1) return null;
  if (c.combine?.length) {
    const parts = c.combine.map((m) => curveNow(m, depth + 1));
    if (parts.some((x) => !x)) return null;
    const by = [...parts].sort((a, b) => a.p - b.p);
    if (c.function === "min") return by[0];
    if (c.function === "average") return { t: by[by.length - 1].t, p: parts.reduce((sum, x) => sum + x.p, 0) / parts.length };
    return by[by.length - 1];
  }
  const t = readSensor(c.sensor);
  return t === null || t === undefined ? null : { t, p: evalCurve(c.points, t) };
}
const curveUsers = (name) => draft.fans.filter((f) => f.curve === name).map((f) => f.name)
  .concat(Object.entries(draft.profiles).flatMap(([p, pr]) => Object.entries(pr.fanCurves).filter(([, cv]) => cv === name).map(([f]) => `${f} in ${p}`)))
  .concat(Object.entries(draft.curves).filter(([, cv]) => cv.combine?.includes(name)).map(([n]) => `the mix curve ${n}`));

// Small picture of a curve for its card: 20 to 100 °C across, 0 to 100 % up.
const MINI = { w: 240, h: 84 };
const mx = (t) => ((clamp(t, G.tMin, G.tMax) - G.tMin) / (G.tMax - G.tMin)) * MINI.w;
const my = (p) => 4 + (1 - p / 100) * (MINI.h - 8);
function miniCurve(c) {
  const pts = [...c.points].sort((a, b) => a.temperature - b.temperature);
  const line = pts.length ? [[0, my(pts[0].percent)], ...pts.map((p) => [mx(p.temperature), my(p.percent)]), [MINI.w, my(pts[pts.length - 1].percent)]] : [];
  const str = (a) => a.map((p) => p.map((v) => v.toFixed(1)).join(",")).join(" ");
  return h("svg", { class: "mini", viewBox: `0 0 ${MINI.w} ${MINI.h}`, preserveAspectRatio: "none" },
    h("polygon", { class: "area", points: line.length ? str([...line, [MINI.w, MINI.h], [0, MINI.h]]) : "" }),
    h("polyline", { class: "line", points: str(line) }),
    h("line", { class: "nowline", y1: 0, y2: MINI.h }));
}

// Which curves are doing something this moment: curve -> the fans it drives, and for a curve inside a mix,
// the mix curves it feeds. Fans on a fixed manual speed follow no curve.
function curvesInUse() {
  const drives = {}, feeds = {};
  for (const f of state?.fans ?? []) if (!f.manual && draft.curves[f.curve]) (drives[f.curve] ??= []).push(f.name);
  for (const name of Object.keys(drives)) for (const m of draft.curves[name].combine ?? []) if (draft.curves[m]) (feeds[m] ??= []).push(name);
  return { drives, feeds };
}
const curveUseKey = () => JSON.stringify([state?.activeProfile, (state?.fans ?? []).map((f) => [f.name, f.curve, f.manual])]);
// The profiles (and "everyday" fan settings) that would put a curve to work, for cards that are idle now.
function curveProfiles(name) {
  const direct = (n) => Object.entries(draft.profiles).filter(([, p]) => Object.values(p.fanCurves).includes(n)).map(([p]) => p);
  const mixes = Object.entries(draft.curves).filter(([, c]) => c.combine?.includes(name)).map(([n]) => n);
  return [...new Set([...direct(name), ...mixes.flatMap(direct)])];
}
let curveCards = [], curveUse = "";   // live parts of each card: { name, pct, temp, svg, dot }
function updateCurveCards() {
  for (const card of curveCards) {
    const now = curveNow(card.name);
    card.pct.textContent = now ? `${fmt(now.p, now.p < 10 ? 1 : 0)} %` : "– %";
    if (card.temp) card.temp.textContent = now ? `${fmt(now.t, 1)} °C` : "no reading";
    if (card.svg) {
      const l = card.svg.querySelector(".nowline");
      l.style.display = card.dot.style.display = now ? "" : "none";
      if (now) {
        l.setAttribute("x1", mx(now.t)); l.setAttribute("x2", mx(now.t));
        card.dot.style.left = `${(mx(now.t) / MINI.w) * 100}%`; card.dot.style.top = `${(my(now.p) / MINI.h) * 100}%`;
      }
    }
  }
}

function curveCard(name, use) {
  const c = draft.curves[name];
  const driving = use.drives[name] ?? [], feeding = use.feeds[name] ?? [], active = driving.length + feeding.length > 0;
  const profiles = active ? [] : curveProfiles(name);
  c.combine ??= []; c.function ??= "max";
  const mix = c.combine.length > 0 || c.mix;
  const users = curveUsers(name);
  const pct = h("span", { class: "big num" }), live = { name, pct };
  const open = () => { ui.curve = name; ui.curveOpen = true; render(); };
  const body = [];
  if (mix) {
    const free = Object.keys(draft.curves).filter((n) => n !== name && !draft.curves[n].combine?.length && !draft.curves[n].mix && !c.combine.includes(n));
    body.push(
      field("Takes the", select([["max", "Highest of these curves"], ["min", "Lowest of these curves"], ["average", "Average of these curves"]], c.function, (v) => { c.function = v; updateCurveCards(); })),
      h("div", { class: "members" }, c.combine.map((m) => h("div", { class: "member" }, h("span", {}, m),
        h("button", { class: "small danger", title: "Take this curve out of the mix", onclick: () => { c.combine.splice(c.combine.indexOf(m), 1); changed(); render(); } }, "✕"))),
        c.combine.length ? null : h("div", { class: "hint", style: "margin:0" }, "Add at least one curve.")),
      free.length ? h("select", { onchange: (e) => { if (e.target.value) { c.combine.push(e.target.value); changed(); render(); } } },
        h("option", { value: "" }, "+ Add a curve"), free.map((n) => h("option", { value: n }, n))) : null);
  } else {
    live.temp = h("span", { class: "num" });
    live.svg = miniCurve(c);
    live.dot = h("i", { class: "nowdot" });
    body.push(
      field("Follows", h("select", { onchange: (e) => { c.sensor = e.target.value; changed(); updateCurveCards(); } }, sensorOptions(c.sensor))),
      h("div", { class: "minibox", title: "Open the editor", onclick: open }, live.svg, live.dot));
  }
  curveCards.push(live);
  return h("div", { class: `card ccard${mix ? " mixcard" : ""}${active ? " live" : ""}` },
    h("div", { class: "head" },
      h("span", { class: "ckind", title: mix ? "Mix curve" : "Curve" }, mix ? "⤨" : "◢"),
      h("strong", { style: "min-width:0;overflow-wrap:anywhere" }, name),
      h("button", { class: "small", style: "margin-left:auto", onclick: open }, "Edit")),
    body,
    h("div", { class: "cread" }, pct, live.temp ?? h("span", { class: "hint", style: "margin:0" }, "right now")),
    active
      ? h("div", { class: "cuse" },
        driving.length ? h("div", {}, h("span", { class: "badge run" }, "Driving now"), " ", driving.join(", ")) : null,
        feeding.length ? h("div", {}, h("span", { class: "badge day" }, "Part of"), " ", feeding.join(", ")) : null)
      : h("div", { class: "hint", style: "margin:6px 0 0", title: users.join(", ") },
        profiles.length ? `Idle now. Used in ${profiles.join(", ")}.` : users.length ? "Idle now." : "Not used by any fan."));
}

function renderCurves() {
  curveCards = [];
  for (const c of Object.values(draft.curves)) { c.combine ??= []; c.function ??= "max"; c.mix = !!c.mix || c.combine.length > 0; }
  const c = draft.curves[ui.curve];
  if (!ui.curveOpen || !c) {
    ui.curveOpen = false;
    const names = Object.keys(draft.curves);
    mount(
      h("div", { class: "row", style: "margin:0 0 14px;gap:8px;flex-wrap:wrap" },
        h("span", { class: "hint", style: "margin:0;flex:1 1 320px" }, "Every curve follows its own temperature. A mix curve combines other curves, for example a fan that listens to both the graphics card and the cooler. Fans pick their curves on the Fans and Profiles pages."),
        h("button", { class: "small", onclick: () => addCurve(false) }, "+ Curve"),
        h("button", { class: "small", onclick: () => addCurve(true) }, "+ Mix curve"),
        h("button", { class: "small", title: "Puts back the recommended Cooler, GPU, Case and Pump curves and the Silent, Balanced and Gaming profiles. Curves you added yourself are kept.", onclick: () => resetCurves() }, "↺ Recommended setup")),
      ...(() => {
        if (!names.length) return [h("div", { class: "empty" }, "No curves yet.")];
        const use = curvesInUse();
        curveUse = curveUseKey();
        const on = names.filter((n) => use.drives[n] || use.feeds[n]), off = names.filter((n) => !on.includes(n));
        // The curves that fans follow directly come first, then the ones they are mixed from.
        on.sort((a, b) => !!use.drives[b] - !!use.drives[a]);
        return [
          h("h2", {}, "In use right now", state?.activeProfile ? h("span", { class: "h2note" }, ` · ${state.activeProfile} profile`) : null),
          on.length ? h("div", { class: "cgrid" }, on.map((n) => curveCard(n, use))) : h("div", { class: "empty" }, "No fan is following a curve right now."),
          off.length ? h("h2", {}, "Idle", h("span", { class: "h2note" }, " · used by other profiles, or not at all")) : null,
          off.length ? h("div", { class: "cgrid idle" }, off.map((n) => curveCard(n, use))) : null,
        ];
      })());
    updateCurveCards();
    return;
  }

  const mix = c.combine.length > 0 || c.mix;
  const users = curveUsers(ui.curve);
  const tuned = TUNED_CURVE.test(ui.curve);
  const pct = h("span", { class: "num" });
  curveCards.push({ name: ui.curve, pct });
  const editor = h("div", { class: "panel" },
    h("div", { class: "row", style: "margin:0 0 14px" },
      h("button", { class: "small", onclick: () => { ui.curveOpen = false; render(); } }, "← All curves"),
      h("span", { class: "hint", style: "margin:0 0 0 auto" }, "Asks for ", pct, " right now")),
    h("div", { class: "fields" },
      field("Name", h("input", { type: "text", value: ui.curve, onchange: (e) => renameCurve(ui.curve, e.target.value.trim()) })),
      mix ? field("Takes the", select([["max", "Highest of its curves"], ["min", "Lowest of its curves"], ["average", "Average of its curves"]], c.function, (v) => (c.function = v)))
        : field("Follows", h("select", { onchange: (e) => { c.sensor = e.target.value; changed(); render(); } }, sensorOptions(c.sensor))),
      mix ? null : field("Hysteresis °C", num(c.hysteresis, (v) => (c.hysteresis = v), { min: 0, max: 15 })),
      mix ? null : h("label", { class: "f", title: "The curve looks at the average temperature over this many seconds, so a short spike does not rev the fans. 0 follows the reading directly." }, "Smoothing s", num(c.smoothSeconds ?? 0, (v) => (c.smoothSeconds = v), { min: 0, max: 120 })),
      field("Speed up %/s", num(c.rampUpPerSecond, (v) => (c.rampUpPerSecond = v), { min: 1, max: 100 })),
      field("Slow down %/s", num(c.rampDownPerSecond, (v) => (c.rampDownPerSecond = v), { min: 1, max: 100 }))),
    mix ? h("div", {},
        h("p", { class: "hint" }, "A mix curve has no line of its own. It asks each curve below what it wants and takes the highest, lowest or average."),
        h("div", { class: "members", style: "max-width:420px" }, c.combine.map((m) => h("div", { class: "member" },
          h("span", {}, m), h("span", { class: "num", style: "margin-left:auto;color:var(--muted)" }, (() => { const n = curveNow(m); return n ? `${fmt(n.t, 1)} °C → ${fmt(n.p)} %` : "no reading"; })()),
          h("button", { class: "small", onclick: () => { ui.curve = m; render(); } }, "Edit"),
          h("button", { class: "small danger", onclick: () => { c.combine.splice(c.combine.indexOf(m), 1); changed(); render(); } }, "✕")))),
        (() => {
          const free = Object.keys(draft.curves).filter((n) => n !== ui.curve && !draft.curves[n].combine?.length && !draft.curves[n].mix && !c.combine.includes(n));
          return free.length ? h("select", { style: "margin-top:10px", onchange: (e) => { if (e.target.value) { c.combine.push(e.target.value); changed(); render(); } } },
            h("option", { value: "" }, "+ Add a curve"), free.map((n) => h("option", { value: n }, n))) : null;
        })())
      : [h("p", { class: "hint" }, "Drag a point to move it. Click empty space to add one. Double-click a point to remove it. The dashed line is the temperature right now."), curveSvg(c)],
    h("div", { class: "row", style: "margin-top:14px" },
      h("span", { class: "hint", style: "margin:0" }, users.length ? `Used by ${users.join(", ")}` : "Not used by any fan yet."),
      h("button", { class: "small", style: "margin-left:auto", disabled: !tuned, title: tuned ? "Put this curve back to the recommended one" : "Only the curves Aircurve created have a default", onclick: () => resetCurves(ui.curve) }, "↺ Reset this curve"),
      h("button", { class: "small danger", disabled: users.length > 0, title: users.length ? "Move fans to another curve first" : "", onclick: () => { delete draft.curves[ui.curve]; ui.curveOpen = false; changed(); render(); } }, "Delete curve")));
  mount(editor);
  updateCurveCards();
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

const TUNED_CURVE = /^(Cooler|GPU|Case|Pump) (Silent|Balanced|Gaming)$/;
// Copies the recommended curves (and, for a full reset, which fan uses which) into the draft.
// Nothing reaches the fans until Save is pressed.
async function resetCurves(only) {
  let defaults;
  try { defaults = await api.get("defaults"); } catch { alertBar("Could not load the recommended setup."); return; }
  const sensorOk = (id) => id in draft.mixes || hardware.sensors.some((x) => x.id === id);
  for (const [name, curve] of Object.entries(defaults.curves)) {
    if (only && name !== only) continue;
    // Keep the sensor you chose if the recommended one doesn't exist in your setup.
    if (!curve.combine?.length && !sensorOk(curve.sensor)) { if (draft.curves[name]) curve.sensor = draft.curves[name].sensor; else continue; }
    draft.curves[name] = curve;
  }
  if (!only) {
    // Fans are matched by the header or port they are on, since you may have renamed them.
    const mine = (theirs) => draft.fans.find((f) => f.control === defaults.fans.find((d) => d.name === theirs)?.control);
    for (const d of defaults.fans) { const f = mine(d.name); if (f && draft.curves[d.curve]) f.curve = d.curve; }
    for (const mode of ["Silent", "Balanced", "Gaming"]) {
      const from = defaults.profiles[mode];
      if (!from) continue;
      draft.profiles[mode] ??= { fanCurves: {}, processes: [], priority: from.priority, autoSensor: null, autoAbove: 60, lighting: null };
      if (!draft.profiles[mode].autoSensor && from.autoSensor) { draft.profiles[mode].autoSensor = from.autoSensor; draft.profiles[mode].autoAbove = from.autoAbove; }
      for (const [fan, curve] of Object.entries(from.fanCurves)) { const f = mine(fan); if (f && draft.curves[curve]) draft.profiles[mode].fanCurves[f.name] = curve; }
    }
  }
  changed(); render();
  if (dirty()) renderSavebar(only ? `${only} is back to the recommended curve. Save to apply it.` : "The recommended curves and profiles are loaded. Save to apply them.");
  else { renderSavebar(only ? `${only} already is the recommended curve.` : "This already is the recommended setup."); setTimeout(() => renderSavebar(), 2500); }
}
function addCurve(mix) {
  const stem = mix ? "New mix curve" : "New curve";
  let n = stem, i = 2;
  while (draft.curves[n]) n = `${stem} ${i++}`;
  const sensor = Object.keys(draft.mixes)[0] || "";
  draft.curves[n] = mix
    ? { sensor: "", points: [], hysteresis: 2, rampUpPerSecond: 8, rampDownPerSecond: 3, smoothSeconds: 0, combine: [], function: "max", mix: true }
    : { sensor, points: [{ temperature: 35, percent: 30 }, { temperature: 60, percent: 50 }, { temperature: 80, percent: 100 }], hysteresis: 2, rampUpPerSecond: 25, rampDownPerSecond: 6, smoothSeconds: 0, combine: [], function: "max", mix: false };
  ui.curve = n; ui.curveOpen = !mix; changed(); render();
}
function renameCurve(from, to) {
  if (!renameKey(draft.curves, from, to)) { render(); return; }
  for (const f of draft.fans) if (f.curve === from) f.curve = to;
  for (const p of Object.values(draft.profiles)) for (const [k, v] of Object.entries(p.fanCurves)) if (v === from) p.fanCurves[k] = to;
  for (const c of Object.values(draft.curves)) if (c.combine?.includes(from)) c.combine[c.combine.indexOf(from)] = to;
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
// ----- effects (the same maths the service runs, so the preview is true to the hardware) -----
const EFFECTS = [
  ["static", "Single color"], ["breathing", "Breathing"], ["spectrum", "Color cycle"], ["rainbow", "Rainbow wave"],
  ["gradient", "Flowing gradient"], ["colorShift", "Color shift"], ["wave", "Wave"], ["pulse", "Heartbeat"], ["comet", "Comet"],
  ["rainbowComet", "Rainbow comet"], ["meteorRain", "Meteor rain"], ["spinner", "Spinner"], ["chase", "Chase"], ["bounce", "Bounce"],
  ["wipe", "Color wipe"], ["twinkle", "Twinkle"], ["confetti", "Confetti"], ["fire", "Fire"], ["candle", "Candle"], ["aurora", "Aurora"],
  ["lightning", "Lightning"], ["police", "Police"], ["strobe", "Strobe"], ["scene", "Patterns"], ["temperature", "Follow temperature"], ["off", "Off"],
];
// Which controls each effect needs. LightEffects.UsesColor / UsesPalette in the service say the same.
const USES_COLOR = new Set(["static", "breathing", "comet", "pulse", "strobe", "wave", "chase", "bounce", "spinner", "twinkle", "lightning", "candle", "meteorRain"]);
const USES_PALETTE = new Set(["gradient", "colorShift", "wipe", "aurora", "police"]);
const HAS_DIRECTION = new Set(["rainbow", "gradient", "comet", "wave", "chase", "spinner", "meteorRain", "rainbowComet"]);
const DEFAULT_PALETTE = { aurora: ["#00ff88", "#00c8ff", "#7a3cff"], police: ["#ff0000", "#0030ff"], wipe: ["#ff2a6d", "#2f6bff", "#00d0c8"] };
// Animated patterns the whole PC mimics. The service draws them (LightScenes.cs); this is only the menu.
const SCENES = [["plasma", "Plasma"], ["aurora", "Aurora"], ["fire", "Fire"], ["ripples", "Ripples"], ["swirl", "Swirl"],
  ["lava", "Lava lamp"], ["rain", "Rain"], ["scanner", "Scanner"], ["stars", "Starlight"], ["bands", "Color bands"]];
const MOVING = new Set(EFFECTS.map(([id]) => id).filter((id) => !["static", "temperature", "off"].includes(id)));
const frac = (v) => v - Math.floor(v);
const hexRgb = (hex) => { const v = parseInt((hex || "#000000").slice(1), 16) || 0; return [(v >> 16) & 255, (v >> 8) & 255, v & 255]; };
const mixRgb = (a, b, t) => a.map((x, i) => x + (b[i] - x) * Math.max(0, Math.min(1, t)));
function hue(hv) {
  const x = frac(hv) * 6, f = x - Math.floor(x);
  return [[255, f * 255, 0], [(1 - f) * 255, 255, 0], [0, 255, f * 255], [0, (1 - f) * 255, 255], [f * 255, 0, 255], [255, 0, (1 - f) * 255]][Math.floor(x) % 6];
}
function effectPeriod(mode, speed) {
  const [slow, fast] = { breathing: [9, 1.2], spectrum: [40, 3], comet: [5, 0.6], rainbowComet: [5, 0.6], pulse: [2.4, 0.7], strobe: [1.5, 0.25],
    colorShift: [30, 2], wave: [6, 0.5], chase: [6, 0.5], spinner: [6, 0.5], bounce: [5, 0.7], wipe: [12, 1.5], police: [2, 0.5], meteorRain: [8, 1.2] }[mode] ?? [16, 1.5];
  return slow * Math.pow(fast / slow, Math.max(0, Math.min(100, speed ?? 50)) / 100);
}
function temperatureRgb(rule) {
  const stops = [...(rule.gradient ?? [])].sort((x, y) => x.temperature - y.temperature);
  if (!stops.length) return [0, 0, 0];
  const t = state?.mixes[rule.sensor] ?? state?.sensors.find((x) => x.id === rule.sensor)?.value ?? Infinity;
  if (t <= stops[0].temperature) return hexRgb(stops[0].color);
  for (let i = 1; i < stops.length; i++) if (t <= stops[i].temperature) {
    const a = stops[i - 1], b2 = stops[i], span = b2.temperature - a.temperature;
    return mixRgb(hexRgb(a.color), hexRgb(b2.color), span <= 0 ? 1 : (t - a.temperature) / span);
  }
  return hexRgb(stops[stops.length - 1].color);
}
// The same repeatable "random" numbers and smooth noise as LightEffects.Hash / Noise in the service.
function fxHash(a, b) {
  let x = (Math.imul(a, 374761393) + Math.imul(b, 668265263)) | 0;
  x = Math.imul(x ^ (x >>> 13), 1274126177);
  return ((x ^ (x >>> 16)) >>> 0) / 4294967296;
}
function fxNoise(x, y) {
  const xi = Math.floor(x), yi = Math.floor(y);
  let fx = x - xi, fy = y - yi;
  fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
  const top = fxHash(xi, yi) + (fxHash(xi + 1, yi) - fxHash(xi, yi)) * fx;
  const bottom = fxHash(xi, yi + 1) + (fxHash(xi + 1, yi + 1) - fxHash(xi, yi + 1)) * fx;
  return top + (bottom - top) * fy;
}
const clamp01 = (v) => Math.max(0, Math.min(1, v));
const fxBeat = (phase, start) => { const x = (phase - start) / 0.14; return x >= 0 && x <= 1 ? Math.pow(Math.sin(Math.PI * x), 2) : 0; };
// A point on a palette that loops back to its first color.
function palSample(pal, position) {
  if (pal.length === 1) return pal[0];
  const x = position * pal.length, k = Math.floor(x) % pal.length;
  return mixRgb(pal[k], pal[(k + 1) % pal.length], x - Math.floor(x));
}
function renderEffect(rule, seconds, n) {
  let phase = frac(seconds / effectPeriod(rule.mode, rule.speed));
  if (rule.reverse) phase = 1 - phase;
  const base = hexRgb(rule.color), out = [];
  const pal = (rule.colors?.length ? rule.colors : [rule.color]).map(hexRgb);
  const random = (seconds % 4096) * 0.4 * Math.pow(10, Math.max(0, Math.min(100, rule.speed ?? 50)) / 100);
  const dim = (k) => base.map((x) => x * k);
  for (let i = 0; i < n; i++) {
    let c;
    switch (rule.mode) {
      case "off": c = [0, 0, 0]; break;
      case "temperature": c = temperatureRgb(rule); break;
      case "breathing": c = base.map((x) => x * (0.06 + 0.94 * (0.5 - 0.5 * Math.cos(phase * 2 * Math.PI)))); break;
      case "spectrum": c = hue(phase); break;
      case "rainbow": c = hue(i / n + phase); break;
      case "gradient": {
        const x = frac(i / n + phase) * pal.length, k = Math.floor(x) % pal.length;
        c = pal.length === 1 ? pal[0] : mixRgb(pal[k], pal[(k + 1) % pal.length], x - Math.floor(x)); break;
      }
      case "comet": {
        if (n === 1) { c = base.map((x) => x * Math.pow(1 - phase, 2)); break; }
        const head = phase * n, tail = Math.max(2, n / 3);
        const behind = (rule.reverse ? frac((i - head) / n) : frac((head - i) / n)) * n;
        c = base.map((x) => x * (behind < tail ? Math.pow(1 - behind / tail, 2) : 0)); break;
      }
      case "pulse": c = dim(0.05 + 0.95 * Math.max(fxBeat(phase, 0), 0.7 * fxBeat(phase, 0.18))); break;
      case "strobe": c = phase < 0.12 ? base : [0, 0, 0]; break;
      case "colorShift": c = palSample(pal, phase); break;
      case "wave": c = dim(0.08 + 0.92 * (0.5 + 0.5 * Math.cos(2 * Math.PI * ((i / n) * (n >= 12 ? 2 : 1) - phase)))); break;
      case "chase": {
        const x = frac((i / n) * Math.max(1, Math.round(n / 8)) - phase);
        c = dim(clamp01((0.25 - Math.abs(x - 0.25)) / 0.08)); break;
      }
      case "bounce": {
        const there = phase < 0.5 ? phase * 2 : 2 - phase * 2;
        if (n === 1) { c = dim(0.1 + 0.9 * there); break; }
        c = dim(Math.pow(Math.max(0, 1 - Math.abs(i - there * (n - 1)) / Math.max(1.5, n / 8)), 2)); break;
      }
      case "spinner": c = dim(Math.pow(frac((i / n) * Math.max(1, Math.round(n / 8)) - phase), 3)); break;
      case "wipe": {
        const at = phase * pal.length, k = Math.min(pal.length - 1, Math.floor(at));
        c = (i + 0.5) / n <= at - k ? pal[k] : pal[(k + pal.length - 1) % pal.length]; break;
      }
      case "twinkle": case "confetti": {
        const confetti = rule.mode === "confetti", at = random + fxHash(i, 1) * 8, beat = Math.floor(at);
        const spark = fxHash(i, beat) < (confetti ? 0.4 : 0.3) ? Math.pow(Math.sin(Math.PI * (at - beat)), 2) : 0;
        c = confetti ? hue(fxHash(beat, i + 77)).map((x) => x * spark) : dim(0.12 + 0.88 * spark); break;
      }
      case "fire": {
        const heat = 0.25 + 0.75 * (0.65 * fxNoise(i * 0.35, random * 1.6) + 0.35 * fxNoise(i * 0.9 + 40, random * 3.1));
        c = [255 * Math.min(1, heat * 1.5), 255 * clamp01((heat - 0.35) * 1.4) * 0.85, 255 * clamp01((heat - 0.8) * 2) * 0.4]; break;
      }
      case "aurora": {
        const where = (fxNoise(i * 0.12, random * 0.35) * (pal.length - 1)) / pal.length, k = 0.3 + 0.7 * fxNoise(i * 0.2 + 50, random * 0.5);
        c = palSample(pal, where).map((x) => x * k); break;
      }
      case "lightning": {
        const storm = random * 0.6, slot = Math.floor(storm), into = storm - slot;
        const flash = fxHash(slot, 9) < 0.45 && into < 0.5 ? (fxHash(slot, 100 + Math.floor(into * 16)) > 0.4 ? 1 : 0.25) * (1 - into * 2) : 0;
        c = mixRgb(base, [255, 255, 255], 0.6).map((x) => x * (0.04 + 0.96 * flash)); break;
      }
      case "police": {
        const leftTurn = phase < 0.5, into = frac(phase * 2), on = into < 0.3 || (into > 0.45 && into < 0.75);
        const isLeft = n === 1 ? leftTurn : i < n / 2;
        c = on && isLeft === leftTurn ? (isLeft ? pal[0] : pal[pal.length > 1 ? 1 : 0]) : [0, 0, 0]; break;
      }
      case "candle": c = dim(0.35 + 0.65 * (0.7 * fxNoise(3.3, random * 2.2) + 0.3 * fxNoise(i * 0.5 + 9, random * 3.5))); break;
      case "meteorRain": {
        let level = 0;
        for (let m = 0; m < 3; m++) {
          const behind = frac(phase * (m + 1) + m * 0.37 - (n === 1 ? 0 : i / n));
          if (behind < 0.2) level = Math.max(level, Math.pow(1 - behind / 0.2, 2) * (1 - 0.25 * m));
        }
        c = dim(level); break;
      }
      case "rainbowComet": {
        if (n === 1) { c = hue(phase).map((x) => x * Math.pow(1 - phase, 2)); break; }
        const behind = frac(phase - i / n);
        c = hue(i / n + phase).map((x) => x * (behind < 0.4 ? Math.pow(1 - behind / 0.4, 2) : 0)); break;
      }
      default: c = base;
    }
    const k = rule.mode === "off" ? 1 : Math.max(0, Math.min(100, rule.brightness ?? 100)) / 100;
    out.push(c.map((x) => Math.round(x * k)));
  }
  return out;
}

function normalizeRule(r) {
  r.across = "part"; r.direction ??= "leftToRight"; r.scene ??= "plasma";
  r.colors ??= []; r.speed ??= 50; r.brightness ??= 100; r.reverse ??= false; r.gradient ??= []; r.color ??= "#2f6bff";
  return r;
}
const newRule = (device) => normalizeRule({ device, mode: "static", color: "#2f6bff", sensor: null, gradient: [] });

// The controls for one effect. Used for the whole PC, for one device, and inside profiles.
function effectEditor(r) {
  normalizeRule(r);
  const color = (get, set) => h("input", { type: "color", value: get(), oninput: (e) => { set(e.target.value); changed(); } });
  const slider = (label, key) => field(label, h("input", { type: "range", min: 0, max: 100, value: r[key], oninput: (e) => { r[key] = +e.target.value; changed(); } }));
  const body = [];
  if (USES_COLOR.has(r.mode)) body.push(field("Color", color(() => r.color, (v) => (r.color = v))));
  if (USES_PALETTE.has(r.mode)) body.push(field("Colors", h("div", { class: "stops" },
    r.colors.map((c, j) => h("span", { class: "stop" }, color(() => r.colors[j], (v) => (r.colors[j] = v)),
      h("button", { class: "small danger", disabled: r.colors.length <= 2, title: "Remove this color", onclick: () => { r.colors.splice(j, 1); changed(); render(); } }, "✕"))),
    h("button", { class: "small", disabled: r.colors.length >= 8, onclick: () => { r.colors.push("#ffffff"); changed(); render(); } }, "+ Color"))));
  if (r.mode === "scene") {
    body.push(h("div", { style: "flex-basis:100%" },
      h("div", { class: "hint", style: "margin:0 0 8px" }, "A moving picture behind your PC. Every light shows the color of the picture at the spot where it sits, with each part at the usual spot for its kind."),
      h("div", { class: "fxpick" }, SCENES.map(([id, label]) => h("button", { class: r.scene === id ? "on" : "", onclick: () => { r.scene = id; changed(); render(); } }, label)))));
    body.push(field(r.colors.length ? "Colors" : "Colors: rainbow", h("div", { class: "stops" },
      r.colors.map((c, j) => h("span", { class: "stop" }, color(() => r.colors[j], (v) => (r.colors[j] = v)),
        h("button", { class: "small danger", title: "Remove this color", onclick: () => { r.colors.splice(j, 1); changed(); render(); } }, "✕"))),
      h("button", { class: "small", disabled: r.colors.length >= 8, onclick: () => { r.colors.push(["#2f6bff", "#00d0c8", "#b14cff", "#ff2a6d"][r.colors.length % 4]); changed(); render(); } }, "+ Color"),
      r.colors.length ? h("button", { class: "small", onclick: () => { r.colors = []; changed(); render(); } }, "Use the rainbow") : null)));
  }
  if (r.mode === "temperature") {
    body.push(field("Follows", h("select", { onchange: (e) => { r.sensor = e.target.value; changed(); } }, sensorOptions(r.sensor))));
    body.push(h("div", { style: "flex-basis:100%" },
      h("div", { class: "stops" },
        r.gradient.map((st, j) => h("span", { class: "stop" },
          num(st.temperature, (v) => { st.temperature = v; }, { min: 0, max: 120 }), "°C",
          h("input", { type: "color", value: st.color, oninput: (e) => { st.color = e.target.value; changed(); e.target.closest(".fx").querySelector(".swatchbar").style.background = gradientCss(r.gradient); } }),
          h("button", { class: "small danger", disabled: r.gradient.length <= 1, onclick: () => { r.gradient.splice(j, 1); changed(); render(); } }, "✕"))),
        h("button", { class: "small", onclick: () => { const last = r.gradient[r.gradient.length - 1]; r.gradient.push({ temperature: (last?.temperature ?? 40) + 10, color: last?.color ?? "#ffffff" }); changed(); render(); } }, "+ Stop")),
      h("div", { class: "swatchbar", style: `background:${gradientCss(r.gradient)}` })));
  }
  if (MOVING.has(r.mode)) body.push(slider("Speed", "speed"));
  if (r.mode !== "off") body.push(slider("Brightness", "brightness"));
  if (HAS_DIRECTION.has(r.mode))
    body.push(field("Direction", select([["false", "Forward"], ["true", "Backward"]], String(r.reverse), (v) => (r.reverse = v === "true"))));
  return h("div", { class: "fx" },
    h("div", { class: "fxpick" }, EFFECTS.map(([id, label]) => h("button", { class: r.mode === id ? "on" : "", onclick: () => {
      r.mode = id;
      if (id === "temperature" && !r.gradient.length) r.gradient = [{ temperature: 35, color: "#2f6bff" }, { temperature: 50, color: "#00d0c8" }, { temperature: 65, color: "#ffb000" }, { temperature: 80, color: "#ff2a1a" }];
      if (id === "temperature" && !r.sensor) r.sensor = Object.keys(draft.mixes)[0] ?? "";
      if (USES_PALETTE.has(id) && (r.colors.length < 2 || id === "police")) r.colors = [...(DEFAULT_PALETTE[id] ?? ["#2f6bff", "#00d0c8", "#b14cff"])];
      changed(); render();
    } }, label))),
    body.length ? h("div", { class: "fields", style: "margin:14px 0 0" }, body) : null);
}

// Rule list with free device matching, kept for profiles that carry their own lighting.
function ruleEditor(rules, i) {
  const r = rules[i];
  const devices = [["*", "All devices"], ...hardware.lights.map((d) => [d.name, d.name])];
  if (!devices.some(([v]) => v === r.device)) devices.push([r.device, `${r.device} (name contains)`]);
  return h("div", { class: "card" },
    h("div", { class: "head" },
      field("Applies to", select(devices, r.device, (v) => (r.device = v))),
      h("button", { class: "small", disabled: i === 0, title: "Move up (the first match wins)", onclick: () => { [rules[i - 1], rules[i]] = [rules[i], rules[i - 1]]; changed(); render(); } }, "↑"),
      h("button", { class: "small danger", style: "margin-left:auto", onclick: () => { rules.splice(i, 1); changed(); render(); } }, "Remove")),
    effectEditor(r));
}
function rulesSection(rules) {
  return [
    rules.map((_, i) => ruleEditor(rules, i)),
    h("button", { class: "ghost", onclick: () => { rules.push(newRule("*")); changed(); render(); } }, "+ Add rule"),
  ];
}

// ----- live preview: fans as rings of LEDs, everything else as a strip -----
let previews = [];   // { rule: () => rule, leds: [elements], n }
function ledPreview(dev, getRule) {
  const n = Math.max(1, dev.frameLeds ?? 1), shown = Math.max(n, dev.type === "Fans" ? 16 : 1), leds = [];
  let art;
  if (dev.type === "Fans") {
    const fans = Math.max(1, Math.round(shown / 16)), per = shown / fans;
    art = h("svg", { class: "rings", viewBox: `0 0 ${fans * 76} 76`, style: `max-width:${fans * 92}px` },
      Array.from({ length: fans }, (_, f) => h("g", { transform: `translate(${f * 76 + 38} 38)` },
        h("circle", { r: 33, class: "ring-body" }), h("circle", { r: 11, class: "ring-hub" }),
        Array.from({ length: per }, (_, i) => {
          const a = (i / per) * 2 * Math.PI - Math.PI / 2;
          const led = h("circle", { cx: Math.cos(a) * 27, cy: Math.sin(a) * 27, r: 3.6 });
          leds.push(led); return led;
        }))));
  } else if (dev.type === "Cooler") {
    art = h("svg", { class: "rings", viewBox: "0 0 76 76", style: "max-width:92px" },
      h("circle", { cx: 38, cy: 38, r: 33, class: "ring-body" }),
      (() => { const ring = h("circle", { cx: 38, cy: 38, r: 25, fill: "none", "stroke-width": 6 }); leds.push(ring); return ring; })(),
      (() => { const logo = h("circle", { cx: 38, cy: 38, r: 7 }); leds.push(logo); return logo; })());
  } else {
    art = h("div", { class: "ledbar" }, Array.from({ length: n }, () => { const el = h("i", {}); leds.push(el); return el; }));
  }
  previews.push({ rule: getRule, leds, n, single: n === 1, dev });
  return art;
}
// Fans lit through the motherboard are one strip that every fan group on the hub shows. Each group is
// drawn with as many fans as it really has, and the count can be set right here.
const isBoardFans = (dev) => dev.type === "Fans" && /through the motherboard/i.test(dev.name);
function fanGroupsPreview(dev, getRule) {
  const ll = draft.devices.lianLi;
  return h("div", { class: "groups" }, [0, 1, 2, 3].map((p) => {
    const fans = Math.max(0, Math.min(6, ll.fansPerPort[p] ?? 0)), leds = [];
    const fan = draft.fans.find((f) => /lianli/i.test(f.control) && f.control.endsWith(`/control/${p}`));
    if (fans) previews.push({ rule: getRule, leds, n: fans * 16, single: false, dev });
    return h("div", { class: "group" },
      h("div", { class: "gname" }, h("strong", {}, fan?.name ?? `Fan group ${p + 1}`), h("span", { class: "hint", style: "margin:0" }, `Hub port ${p + 1}`)),
      fans
        ? h("svg", { class: "rings", viewBox: `0 0 ${fans * 76} 76`, style: `width:${fans * 62}px;max-width:100%` },
          Array.from({ length: fans }, (_, f) => h("g", { transform: `translate(${f * 76 + 38} 38)` },
            h("circle", { r: 33, class: "ring-body" }), h("circle", { r: 11, class: "ring-hub" }),
            Array.from({ length: 16 }, (_, i) => {
              const a = (i / 16) * 2 * Math.PI - Math.PI / 2;
              const led = h("circle", { cx: Math.cos(a) * 27, cy: Math.sin(a) * 27, r: 3.6 });
              leds.push(led); return led;
            }))))
        : h("span", { class: "hint", style: "margin:0;flex:1" }, "No fans on this port"),
      h("label", { class: "gcount" }, "Fans",
        h("input", { type: "number", min: 0, max: 6, step: 1, value: fans, onchange: (e) => {
          ll.fansPerPort[p] = Math.max(0, Math.min(6, Math.round(+e.target.value || 0))); changed();
          // Redrawn a moment later: taking a focused box off the page can fire this again in the middle of drawing.
          setTimeout(render, 0);
        } })));
  }));
}
let painting = false;
function startPreviews() { if (!painting) { painting = true; requestAnimationFrame(paintPreviews); } }
function paintPreviews() {
  if (tab !== "lighting" || document.hidden) { painting = false; return; }
  const seconds = Date.now() / 1000;
  for (const p of previews) {
    const rule = p.rule();
    const frame = rule ? layoutFrame(p.dev, rule, seconds) : [[30, 34, 38]];
    p.leds.forEach((el, i) => {
      const c = frame[p.single ? 0 : i % frame.length] ?? [0, 0, 0], css = `rgb(${c.join(",")})`;
      if (el instanceof SVGElement) { if (el.getAttribute("fill") === "none") el.style.stroke = css; else el.style.fill = css; el.style.filter = `drop-shadow(0 0 3px ${css})`; }
      else el.style.background = css;
    });
  }
  requestAnimationFrame(paintPreviews);
}

// How the saved effect reaches this part: run by the part itself, or sent color by color.
function lightInfo(index) {
  const l = state?.lights.find((x) => x.index === index);
  if (!l) return "";
  if (l.onDevice) return "The fan hub plays this effect itself, which is what makes it smooth. It keeps its own time, so it can drift from other parts.";
  if (MOVING.has(l.mode)) return /lian li uni hub/i.test(l.device)
    ? "The hub has no built-in version of this effect, so Aircurve sends it color by color. This hub can only take that slowly, so it looks steppy."
    : "Drawn by Aircurve, in step with the other parts it draws.";
  return "";
}

let usbInfo = null;
function renderLighting() {
  previews = [];
  draft.lighting.forEach(normalizeRule);
  let everything = draft.lighting.find((r) => r.device === "*");
  const ownRule = (d) => draft.lighting.find((r) => r.device !== "*" && d.name.toLowerCase().includes(r.device.toLowerCase()));
  const effective = (d) => draft.lighting.find((r) => r.device === "*" || d.name.toLowerCase().includes(r.device.toLowerCase()));

  const all = h("div", { class: "card" },
    h("div", { class: "head" }, h("strong", {}, "Whole PC"), h("span", { class: "hint", style: "margin:0" }, "Every part shows this unless it has its own effect below.")),
    everything ? effectEditor(everything)
      : h("button", { class: "ghost", onclick: () => { draft.lighting.push(newRule("*")); changed(); render(); } }, "Set an effect for the whole PC"));

  // Where the fans' colors travel: over the hub's USB (its built-in effects only look smooth),
  // or through a motherboard RGB header that the hub copies (any effect, drawn by Aircurve).
  const ll = draft.devices.lianLi;
  const route = (on) => { ll.lightsThroughMotherboard = on; changed(); render(); };
  const fanRoute = h("div", { class: "card" },
    h("div", { class: "head", style: "align-items:center" },
      h("div", { style: "min-width:0" }, h("strong", {}, "Fan lights"),
        h("div", { class: "hint", style: "margin:2px 0 0" }, ll.lightsThroughMotherboard
          ? "Aircurve sends the fans' colors through the motherboard and the hub copies them. Needs the hub's lighting cable plugged into a JRAINBOW header on the motherboard. All fan groups show the same pattern."
          : "The hub lights the fans. Its built-in effects are smooth; anything else looks steppy.")),
      h("div", { class: "seg", style: "margin-left:auto" },
        h("button", { class: ll.lightsThroughMotherboard ? "" : "on", onclick: () => route(false) }, "From the hub"),
        h("button", { class: ll.lightsThroughMotherboard ? "on" : "", onclick: () => route(true) }, "Through the motherboard"))),
    ll.lightsThroughMotherboard ? h("div", { class: "fields", style: "margin-top:12px" },
      field("Motherboard header the hub's cable is on", select(
        [["0", "Not sure (send to all three)"], ["1", "JRAINBOW1"], ["2", "JRAINBOW2"], ["3", "JRAINBOW3"]],
        String(draft.devices.msiHeader ?? 0), (v) => { draft.devices.msiHeader = +v; }))) : null);

  const cards = hardware.lights.map((d) => {
    const own = ownRule(d);
    const setOwn = (on) => {
      if (on && !own) draft.lighting.unshift({ ...structuredClone(normalizeRule(everything ?? newRule("*"))), device: d.name });
      if (!on && own) draft.lighting.splice(draft.lighting.indexOf(own), 1);
      changed(); render();
    };
    return h("div", { class: "card dev" },
      h("div", { class: "head" },
        h("div", { style: "min-width:0" }, h("strong", {}, d.name),
          h("div", { class: "hint", style: "margin:2px 0 0" }, d.frameLeds > 1 ? `${d.ledCount} LEDs, each with its own color` : "One color for the whole part")),
        h("div", { class: "seg", style: "margin-left:auto" },
          h("button", { class: own ? "" : "on", onclick: () => setOwn(false) }, "Same as whole PC"),
          h("button", { class: own ? "on" : "", onclick: () => setOwn(true) }, "Own effect"))),
      isBoardFans(d) ? fanGroupsPreview(d, () => effective(d)) : ledPreview(d, () => effective(d)),
      isBoardFans(d) ? h("div", { class: "hint", style: "margin:-2px 0 10px" }, "All groups share one lighting cable, so each shows the same lights, fan for fan.") : null,
      h("div", { class: "hint", style: "margin:-6px 0 10px", "data-lightinfo": d.index }, lightInfo(d.index)),
      own ? effectEditor(own) : null);
  });

  // Parts that should have lights but aren't showing up, each with the reason.
  const missing = [];
  const has = (word) => hardware.lights.some((d) => d.name.toLowerCase().includes(word));
  if (!has("lian li")) missing.push(["Lian Li fans", usbInfo?.hubStatus ?? "The fan hub hasn't been found yet."]);
  if (!has("kraken")) missing.push(["NZXT Kraken", draft.devices.krakenLighting ? "Not found. NZXT CAM must be closed." : "Turned off in Settings."]);
  if (!has("msi") && !has("motherboard")) missing.push(["Motherboard lights and RGB headers",
    draft.devices.msiLighting ? "Turned on. It appears here after you save, if the board answers." : "Turned off, so the board keeps its own default lighting.",
    draft.devices.msiLighting ? null : h("button", { class: "small", onclick: () => { draft.devices.msiLighting = true; changed(); render(); } }, "Turn on")]);
  if (!has("graphics card")) missing.push(["Graphics card", draft.devices.gpuLighting === false ? "Turned off in Settings." : usbInfo?.gpuStatus ?? "Looking for an MSI GeForce card…"]);
  if (!has("corsair")) missing.push(["Memory (RAM)", draft.devices.ramLighting === false ? "Turned off in Settings." : usbInfo?.ramStatus ?? "Looking for Corsair RGB memory…"]);

  mount(...[
    draft.lightingEnabled ? null : h("div", { class: "alert warn", style: "margin:0 0 16px" }, "Lighting is turned off in Settings, so nothing here is sent to the hardware."),
    h("h2", {}, "Effect"), all, fanRoute,
    h("h2", {}, "Parts"),
    cards.length ? h("div", { class: "devgrid" }, cards) : h("div", { class: "empty" }, "No lighting parts found yet. Aircurve keeps looking every few seconds."),
    h("h2", {}, "Not lit by Aircurve yet"),
    h("div", { class: "panel" }, h("table", { class: "t" }, h("tbody", {}, missing.map(([name, why, action]) =>
      h("tr", {}, h("td", { style: "white-space:nowrap;font-weight:600" }, name), h("td", { style: "color:var(--muted)" }, why), h("td", { style: "text-align:right" }, action ?? "")))))),
  ].filter(Boolean));
  startPreviews();
  if (!usbInfo) api.get("devices").then((d) => { usbInfo = d; if (tab === "lighting") render(); }).catch(() => {});
}

// ---------- profiles ----------
function renderProfiles() {
  const curves = Object.keys(draft.curves);
  const isPump = (f) => f.curve.toLowerCase().includes("pump");
  const running = state?.activeProfile, locked = state?.manualProfile;
  const cards = Object.entries(draft.profiles).map(([name, p]) => {
    const curveOf = (f) => p.fanCurves[f.name] ?? f.curve;
    // One pick for all case fans and one for the pumps; "mixed" shows when they differ per fan.
    const group = (label, fans) => {
      if (!fans.length) return null;
      const used = [...new Set(fans.map(curveOf))];
      return field(label, select([...(used.length > 1 ? [["", "Different per fan"]] : []), ...curves.map((c) => [c, c])], used.length > 1 ? "" : used[0],
        (v) => { if (v) for (const f of fans) p.fanCurves[f.name] = v; }));
    };
    const isRunning = running === name, isDay = draft.defaultProfile === name, exists = saved.profiles[name] !== undefined;
    return h("div", { class: "card pcard" + (isRunning ? " running" : "") },
      h("div", { class: "head" },
        h("input", { type: "text", value: name, "aria-label": "Profile name", onchange: (e) => { const to = e.target.value.trim(); if (renameKey(draft.profiles, name, to) && draft.defaultProfile === name) draft.defaultProfile = to; changed(); render(); } }),
        isRunning ? h("span", { class: "badge run" }, "Running now") : null,
        isDay ? h("span", { class: "badge day", title: "Used whenever none of the listed apps is open" }, "Everyday profile") : null,
        h("span", { style: "margin-left:auto" }),
        locked === name
          ? h("button", { class: "small", onclick: () => lockProfile(null) }, "Back to automatic")
          : h("button", { class: "small", disabled: !exists, title: exists ? "Switch to this profile right now and stay on it" : "Save first", onclick: () => lockProfile(name) }, "Use now"),
        isDay ? null : h("button", { class: "small", title: "Use this profile whenever none of the listed apps is open", onclick: () => { draft.defaultProfile = name; changed(); render(); } }, "Make everyday profile"),
        h("button", { class: "small danger", disabled: isDay, title: isDay ? "Pick another everyday profile first" : "", onclick: () => { delete draft.profiles[name]; changed(); render(); } }, "Delete")),
      h("div", { class: "fields", style: "margin-bottom:0" },
        group("Fans follow", draft.fans.filter((f) => !isPump(f))),
        group("Pumps follow", draft.fans.filter(isPump)),
        field("Switch to it automatically while these apps are open (comma separated, e.g. cs2, Cyberpunk2077)",
          h("input", { type: "text", style: "width:420px", value: p.processes.join(", "), placeholder: "none", oninput: (e) => { p.processes = e.target.value.split(",").map((x) => x.trim()).filter(Boolean); changed(); } }))),
      h("div", { class: "fields", style: "margin:12px 0 4px" },
        field("Also switch to it by itself while this stays busy", h("select", { onchange: (e) => { p.autoSensor = e.target.value || null; changed(); render(); } },
          h("option", { value: "", selected: !p.autoSensor }, "Never"),
          hardware.sensors.filter((x) => x.kind === "load" && /^(GPU Core|CPU Total)$/.test(x.name) || x.id === p.autoSensor)
            .map((x) => h("option", { value: x.id, selected: x.id === p.autoSensor }, `${x.hardware} · ${x.name} load`)))),
        p.autoSensor ? field("Busy means above %", num(p.autoAbove ?? 60, (v) => (p.autoAbove = v), { min: 5, max: 100 })) : null,
        p.autoSensor ? h("span", { class: "hint", style: "margin:0;align-self:end;max-width:360px" }, "It switches on after 15 seconds of that, and back about a minute and a half after things calm down.") : null),
      h("details", { class: "more" },
        h("summary", {}, "More: a different curve per fan, priority, own lighting"),
        h("table", { class: "t", style: "max-width:640px" },
          h("thead", {}, h("tr", {}, h("th", {}, "Fan"), h("th", {}, "Curve in this profile"))),
          h("tbody", {}, draft.fans.map((f) => h("tr", {},
            h("td", {}, f.name),
            h("td", {}, select([["", `Fan's own (${f.curve})`], ...curves.map((c) => [c, c])], p.fanCurves[f.name] ?? "", (v) => { if (v) p.fanCurves[f.name] = v; else delete p.fanCurves[f.name]; })))))),
        h("div", { class: "fields", style: "margin:14px 0 0" },
          field("Priority: if apps from two profiles are open, the higher number wins", num(p.priority, (v) => (p.priority = v)))),
        h("div", { style: "margin-top:4px" },
          p.lighting
            ? [h("div", { class: "row" }, h("span", { class: "hint", style: "margin:0" }, "This profile has its own lighting."), h("button", { class: "small", onclick: () => { p.lighting = null; changed(); render(); } }, "Use the normal lighting")), h("div", { style: "margin-top:10px" }, rulesSection(p.lighting))]
            : h("button", { class: "small", onclick: () => { p.lighting = structuredClone(draft.lighting); changed(); render(); } }, "Give this profile its own lighting"))));
  });
  mount(
    h("h2", {}, "Profiles"),
    h("div", { class: "panel", style: "margin-bottom:16px" },
      h("div", {}, "Running now: ", h("strong", {}, running || "none"), state ? ` · ${profileWhy()}` : ""),
      h("p", { class: "hint", style: "margin:8px 0 0" }, "A profile says which curve the fans follow. On Automatic, Aircurve uses the profile whose app is open, and otherwise your everyday profile. “Use now” or the buttons at the top right lock one profile until you choose Automatic again. Switching is instant; changes you make to a profile here apply after Save.")),
    cards,
    h("button", { class: "ghost", onclick: () => { let n = "New profile", i = 2; while (draft.profiles[n]) n = `New profile ${i++}`; draft.profiles[n] = { fanCurves: {}, processes: [], priority: 0, autoSensor: null, autoAbove: 60, lighting: null }; changed(); render(); } }, "+ Add profile"));
}

// ---------- sensors & mixes ----------
function renderMixes() {
  const temps = hardware.sensors.filter((s) => s.kind === "temperature");
  const mixCards = Object.entries(draft.mixes).map(([name, m]) => h("div", { class: "card" },
    h("div", { class: "head" },
      h("input", { type: "text", value: name, onchange: (e) => renameMix(name, e.target.value.trim()) }),
      select([["max", "Hottest of"], ["average", "Average of"], ["min", "Coolest of"]], m.mode, (v) => (m.mode = v)),
      h("span", { class: "num", style: "color:var(--muted)" }, state && name in state.mixes ? `${fmt(state.mixes[name], 1)} °C` : ""),
      h("button", { class: "small danger", style: "margin-left:auto", onclick: () => { delete draft.mixes[name]; changed(); render(); } }, "Delete")),
    h("div", { class: "row" }, temps.map((s) => h("label", { class: "row tag" },
      h("input", { type: "checkbox", checked: m.sources.includes(s.id), onchange: (e) => { m.sources = e.target.checked ? [...m.sources, s.id] : m.sources.filter((x) => x !== s.id); changed(); } }),
      `${s.hardware} · ${s.name}`)))));
  mount(
    h("h2", {}, "Mixes"),
    h("p", { class: "hint" }, "A mix combines temperature sensors into one value that curves and lighting can follow. If any sensor in a mix stops reporting, fans using it go to 100%."),
    mixCards,
    h("button", { class: "ghost", onclick: () => { let n = "New mix", i = 2; while (draft.mixes[n]) n = `New mix ${i++}`; draft.mixes[n] = { sources: [], mode: "max" }; changed(); render(); } }, "+ Add mix"));
}

// ---------- monitor (every reading, with lowest and highest seen) ----------
const KIND_ORDER = ["temperature", "fanRpm", "control", "load", "power", "voltage", "current", "clock", "data"];
const KIND_LABEL = { temperature: "Temperatures", fanRpm: "Fans", control: "Fan control", load: "Load", power: "Power", voltage: "Voltages", current: "Currents", clock: "Clocks", data: "Data" };
const DIGITS = { temperature: 1, fanRpm: 0, control: 0, load: 1, power: 1, voltage: 3, current: 2, clock: 0, data: 1 };
const cell = (s, v) => (v === null || v === undefined ? "–" : `${fmt(v, DIGITS[s.kind] ?? 1)} ${s.unit}`);

function renderMonitor() {
  if (!state) return;
  const q = ui.filter.trim().toLowerCase();
  const shown = state.sensors.filter((s) => !q || `${s.hardware} ${s.name} ${KIND_LABEL[s.kind] ?? ""}`.toLowerCase().includes(q));
  ui.monitorKey = shown.map((s) => s.id).join("|") + "#" + [...ui.closed].join("|");
  const groups = new Map();
  for (const s of shown) {
    if (!groups.has(s.hardware)) groups.set(s.hardware, []);
    groups.get(s.hardware).push(s);
  }
  const cards = [...groups].map(([hw, list]) => {
    const open = !ui.closed.has(hw);
    const hottest = Math.max(...list.filter((s) => s.kind === "temperature" && s.value !== null).map((s) => s.value), -Infinity);
    const body = open ? h("table", { class: "t mon" },
      KIND_ORDER.filter((k) => list.some((s) => s.kind === k)).map((k) => [
        h("tr", { class: "kind" }, h("th", {}, KIND_LABEL[k]), h("th", {}, "Now"), h("th", {}, "Lowest"), h("th", {}, "Highest")),
        list.filter((s) => s.kind === k).map((s) => h("tr", { "data-mon": s.id, title: s.id },
          h("td", {}, s.name),
          h("td", { class: "num now", style: s.kind === "temperature" ? `color:${heat(s.value)}` : null }, cell(s, s.value)),
          h("td", { class: "num lo" }, cell(s, s.min)),
          h("td", { class: "num hi" }, cell(s, s.max)))),
      ])) : null;
    return h("div", { class: "card mon-card" },
      h("button", { class: "mon-head", "aria-expanded": String(open), onclick: () => { open ? ui.closed.add(hw) : ui.closed.delete(hw); renderMonitor(); } },
        h("span", { class: "chev" }, open ? "▾" : "▸"),
        h("strong", {}, hw),
        h("span", { class: "tag" }, `${list.length} readings`),
        Number.isFinite(hottest) ? h("span", { class: "num", "data-hot": hw, style: `margin-left:auto;color:${heat(hottest)}` }, `${fmt(hottest)} °C`) : null),
      body);
  });
  const search = h("input", { type: "search", id: "monFilter", placeholder: "Filter, e.g. gpu or voltage", value: ui.filter, style: "width:260px",
    oninput: (e) => { ui.filter = e.target.value; renderMonitor(); const f = $("monFilter"); f.focus(); f.setSelectionRange(f.value.length, f.value.length); } });
  mount(
    h("div", { class: "row", style: "margin-bottom:16px" },
      h("h2", { style: "margin:0" }, "Everything in this PC"),
      h("span", { class: "hint", style: "margin:0" }, `${shown.length} readings`),
      h("span", { style: "margin-left:auto" }), search,
      h("button", { class: "ghost", title: "Start the lowest and highest values again from now", onclick: () => api.send("POST", "monitor/reset").then(poll) }, "Reset lowest/highest")),
    cards.length ? h("div", { class: "mon-grid" }, cards) : h("div", { class: "empty" }, "Nothing matches that filter."));
}
function updateMonitor() {
  const q = ui.filter.trim().toLowerCase();
  const shown = state.sensors.filter((s) => !q || `${s.hardware} ${s.name} ${KIND_LABEL[s.kind] ?? ""}`.toLowerCase().includes(q));
  // A sensor appeared or went away: draw the page again. Otherwise only change the numbers.
  if (shown.map((s) => s.id).join("|") + "#" + [...ui.closed].join("|") !== ui.monitorKey) { renderMonitor(); return; }
  const byId = new Map(shown.map((s) => [s.id, s]));
  for (const row of document.querySelectorAll("[data-mon]")) {
    const s = byId.get(row.dataset.mon);
    if (!s) continue;
    const now = row.querySelector(".now");
    now.textContent = cell(s, s.value);
    if (s.kind === "temperature") now.style.color = heat(s.value);
    row.querySelector(".lo").textContent = cell(s, s.min);
    row.querySelector(".hi").textContent = cell(s, s.max);
  }
  for (const el of document.querySelectorAll("[data-hot]")) {
    const t = Math.max(...shown.filter((s) => s.hardware === el.dataset.hot && s.kind === "temperature" && s.value !== null).map((s) => s.value), -Infinity);
    if (Number.isFinite(t)) { el.textContent = `${fmt(t)} °C`; el.style.color = heat(t); }
  }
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
let autostart = null;   // { available, enabled }, asked once
function renderSettings() {
  const ll = draft.devices.lianLi;
  const raw = h("textarea", { spellcheck: "false" }, JSON.stringify(draft, null, 2));
  if (!autostart) api.get("autostart").then((a) => { autostart = a; if (tab === "settings") render(); }).catch(() => {});
  mount(
    h("h2", {}, "Startup"),
    h("div", { class: "panel" },
      h("label", { class: "row", style: "gap:10px;cursor:pointer" },
        h("input", { type: "checkbox", checked: !!autostart?.enabled, disabled: !autostart?.available, onchange: async (e) => {
          const want = e.target.checked;
          const r = await api.send("POST", "autostart", { enabled: want });
          if (r.ok) autostart = await r.json(); else alertBar("Could not change the startup setting.");
          render();
        } }),
        h("strong", {}, "Start Aircurve with Windows")),
      h("p", { class: "hint", style: "margin:8px 0 0" }, autostart && !autostart.available
        ? "Not available here: the Aircurve window program was not found next to the service."
        : "Aircurve then starts quietly in the tray next to the clock, without opening its window. Your fans are controlled either way: that part is a Windows service and runs even before you sign in. This setting applies at once.")),
    h("h2", {}, "How light Aircurve runs"),
    h("div", { class: "panel" },
      h("div", { class: "num", id: "usage" }, "Measuring…"),
      h("p", { class: "hint", style: "margin:8px 0 0" }, "The background service that controls your fans, measured right now. Looking at this page costs a little itself, so the numbers are lower with the window closed. A moving light effect costs more than a still color.")),
    h("h2", {}, "Safety"),
    h("div", { class: "panel" },
      h("div", { class: "fields" },
        field("Emergency at °C", num(draft.emergencyTemperature, (v) => (draft.emergencyTemperature = v), { min: 50, max: 110 })),
        field("Read sensors", select([[250, "4 times a second"], [500, "Twice a second"], [1000, "Every second"], [2000, "Every 2 seconds"], [5000, "Every 5 seconds"]]
          .concat([250, 500, 1000, 2000, 5000].includes(draft.pollIntervalMs) ? [] : [[draft.pollIntervalMs, `Every ${draft.pollIntervalMs} ms`]])
          .map(([v, l]) => [String(v), l]), String(draft.pollIntervalMs), (v) => (draft.pollIntervalMs = +v)))),
      h("p", { class: "hint" }, "Fast readings only matter while you look at them. With the window closed or minimized Aircurve reads every 2 seconds at most, and drives and memory sticks every 15 seconds, to stay light."),
      h("p", { class: "hint" }, "When any of these reach the emergency temperature, every fan goes to 100% until they are 5°C below it."),
      h("div", { class: "row" }, Object.keys(draft.mixes).map((m) => h("label", { class: "row tag" },
        h("input", { type: "checkbox", checked: draft.emergencySensors.includes(m), onchange: (e) => { draft.emergencySensors = e.target.checked ? [...draft.emergencySensors, m] : draft.emergencySensors.filter((x) => x !== m); changed(); } }), m)))),
    h("h2", {}, "Lian Li UNI HUB"),
    h("div", { class: "panel" },
      h("p", { class: "hint" }, "Aircurve talks to the hub over USB. Set how many fans are chained on each port (0 for an empty port). A port set to follow the motherboard takes its speed from the hub's motherboard cable, not from Aircurve."),
      h("label", { class: "row", style: "margin-bottom:14px" },
        h("input", { type: "checkbox", checked: ll.enabled, onchange: (e) => { ll.enabled = e.target.checked; changed(); } }), "Control the hub from Aircurve"),
      h("table", { class: "t", style: "max-width:520px" },
        h("thead", {}, h("tr", {}, h("th", {}, "Port"), h("th", {}, "Fans on it"), h("th", {}, "Follows motherboard"))),
        h("tbody", {}, [0, 1, 2, 3].map((p) => h("tr", {},
          h("td", {}, `Port ${p + 1}`),
          h("td", {}, num(ll.fansPerPort[p], (v) => (ll.fansPerPort[p] = Math.max(0, Math.min(6, Math.round(v)))), { min: 0, max: 6, step: 1 })),
          h("td", {}, h("input", { type: "checkbox", checked: ll.followMotherboard[p], onchange: (e) => { ll.followMotherboard[p] = e.target.checked; changed(); } }))))))),
    h("h2", {}, "Lighting"),
    h("div", { class: "panel" }, h("div", { class: "fields" },
      field("Lighting on", h("input", { type: "checkbox", checked: draft.lightingEnabled, onchange: (e) => { draft.lightingEnabled = e.target.checked; changed(); } })),
      field("NZXT Kraken ring and logo", h("input", { type: "checkbox", checked: draft.devices.krakenLighting, onchange: (e) => { draft.devices.krakenLighting = e.target.checked; changed(); } })),
      field("MSI motherboard LEDs and RGB headers", h("input", { type: "checkbox", checked: draft.devices.msiLighting, onchange: (e) => { draft.devices.msiLighting = e.target.checked; changed(); } })),
      field("MSI graphics card", h("input", { type: "checkbox", checked: draft.devices.gpuLighting !== false, onchange: (e) => { draft.devices.gpuLighting = e.target.checked; changed(); } })),
      field("Corsair RGB memory", h("input", { type: "checkbox", checked: draft.devices.ramLighting !== false, onchange: (e) => { draft.devices.ramLighting = e.target.checked; changed(); } }))),
      h("p", { class: "hint", style: "margin-bottom:0" }, "MSI lighting is off to start with because it writes to the motherboard's lighting chip. Aircurve only changes colors and never saves them to the board, so a restart brings back what was there.")),
    h("h2", {}, "Updates"),
    h("div", { class: "panel" },
      h("div", { id: "updatePanel" }),
      h("div", { class: "fields", style: "margin:16px 0 0" },
        field("Check automatically", h("input", { type: "checkbox", checked: draft.updates.checkAutomatically, onchange: (e) => { draft.updates.checkAutomatically = e.target.checked; changed(); } })),
        field("GitHub token (only while the repository is private)", h("input", { type: "password", style: "width:340px", autocomplete: "off", value: draft.updates.token, oninput: (e) => { draft.updates.token = e.target.value.trim(); changed(); } })))),
    h("h2", {}, "USB devices Aircurve found"),
    h("div", { class: "panel", id: "usbPanel" }, h("span", { class: "hint" }, "Looking…")),
    h("h2", {}, "Config file"),
    h("p", { class: "hint" }, "The whole config as JSON, for copying or bulk edits."),
    raw,
    h("div", { class: "row", style: "margin-top:10px" },
      h("button", { class: "ghost", onclick: () => { try { draft = JSON.parse(raw.value); changed(); alertBar("Loaded into the editor. Save to apply."); } catch (e) { alertBar("That isn't valid JSON: " + e.message); } } }, "Use this JSON"),
      h("button", { class: "ghost", onclick: () => { const a = h("a", { href: URL.createObjectURL(new Blob([JSON.stringify(draft, null, 2)], { type: "application/json" })), download: "aircurve-config.json" }); a.click(); } }, "Download")));
  loadUsb();
  renderUpdatePanel();
}

async function loadUsb() {
  const panel = $("usbPanel");
  if (!panel) return;
  try {
    const info = await api.get("devices");
    const hex = (n) => n.toString(16).toUpperCase().padStart(4, "0");
    const known = new Set(info.drivers.flatMap((d) => d.found.map((f) => f.path)));
    const strangers = info.lianLiHid.filter((f) => !known.has(f.path));
    const row = (driver, f) => h("tr", {}, h("td", {}, driver), h("td", {}, f.product),
      h("td", { class: "num" }, `${hex(f.vendorId)}:${hex(f.productId)}`),
      h("td", { class: "num" }, `${f.maxOutputLength} / ${f.maxInputLength} / ${f.maxFeatureLength}`),
      h("td", { class: "num" }, f.reportIds.map((x) => x.toString(16).toUpperCase()).join(" ") || "–"));
    panel.replaceChildren(...[
      info.hubStatus ? h("p", { style: "margin:0 0 12px" }, h("b", {}, "Lian Li hub: "), info.hubStatus) : null,
      h("table", { class: "t" },
        h("thead", {}, h("tr", {}, ["Driver", "Device", "USB id", "Report sizes (out / in / feature)", "Report ids"].map((x) => h("th", {}, x)))),
        h("tbody", {}, info.drivers.map((d) => d.found.length
          ? d.found.map((f) => row(d.driver, f))
          : h("tr", {}, h("td", {}, d.driver), h("td", { colspan: 4, style: "color:var(--muted)" }, "Not found"))),
          strangers.map((f) => row("Lian Li (not recognised)", f)))),
      h("p", { class: "hint", style: "margin:14px 0 6px" }, "Lian Li devices Windows knows about, including ones that aren't usable as they are:"),
      info.lianLiUsb.length
        ? h("table", { class: "t" },
          h("thead", {}, h("tr", {}, ["USB id", "Name", "Windows driver", "Plugged in"].map((x) => h("th", {}, x)))),
          h("tbody", {}, info.lianLiUsb.map((u) => h("tr", {}, h("td", { class: "num" }, u.id), h("td", {}, u.name),
            h("td", {}, u.driver), h("td", {}, u.connected ? "Yes" : "No")))))
        : h("span", { class: "hint" }, "None. Windows has never seen a Lian Li USB device on this PC, so the hub's USB cable is probably not connected to a motherboard USB 2.0 header.")].filter(Boolean));
  } catch { panel.replaceChildren(h("span", { class: "hint" }, "Could not list USB devices.")); }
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
  ({ overview: renderOverview, curves: renderCurves, fans: renderFans, lighting: renderLighting, profiles: renderProfiles, monitor: renderMonitor, mixes: renderMixes, settings: renderSettings }[tab] ?? renderOverview)();
  renderSavebar();
}
window.addEventListener("hashchange", () => { const t = location.hash.slice(1); if (t && t !== tab) go(t); });

(async () => {
  renderTabs();
  await Promise.all([loadConfig(), loadHardware()]).catch(() => {});
  await poll();
  render();
  watchCalibration().catch(() => {});
  pollUpdate();
  setTimeout(pollLoop, pollEvery());
})();
