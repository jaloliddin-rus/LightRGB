export const DURATION = 42.0;

export const CLICK_EVENTS = [
  { time: 5.0, type: "whoosh" },
  { time: 7.4, type: "click" },
  { time: 8.2, type: "click" },
  { time: 9.0, type: "click" },
  { time: 13.0, type: "click" },
  { time: 13.5, type: "click" },
  { time: 14.5, type: "click" },
  { time: 14.9, type: "click" },
  { time: 17.6, type: "click" },
  { time: 19.8, type: "click" },
  { time: 21.0, type: "click" },
  { time: 24.2, type: "click" },
  { time: 26.0, type: "click" },
  { time: 29.6, type: "click" },
  { time: 32.4, type: "click" },
  { time: 33.5, type: "poweroff" },
  { time: 36.0, type: "poweron" },
  { time: 38.0, type: "whoosh" }
];

function clamp(v, lo = 0, hi = 1) {
  return Math.max(lo, Math.min(hi, v));
}

function lerp(a, b, t) {
  return a + (b - a) * t;
}

function smoothstep(edge0, edge1, x) {
  const t = clamp((x - edge0) / (edge1 - edge0), 0, 1);
  return t * t * (3 - 2 * t);
}

function easeInOutCubic(t) {
  t = clamp(t, 0, 1);
  return t < 0.5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2;
}

export function parseHex(hex) {
  const clean = String(hex || "#009BDE").replace(/^#/, "").trim();
  if (clean.length === 6) {
    const r = parseInt(clean.slice(0, 2), 16);
    const g = parseInt(clean.slice(2, 4), 16);
    const b = parseInt(clean.slice(4, 6), 16);
    if (!Number.isNaN(r) && !Number.isNaN(g) && !Number.isNaN(b)) {
      return [r, g, b];
    }
  }
  return [0, 155, 222];
}

export function hsvToRgb(h, s, v) {
  let hh = ((h % 1) + 1) % 1 * 6;
  const sector = Math.floor(hh);
  const f = hh - sector;
  const p = v * (1 - s);
  const q = v * (1 - s * f);
  const t = v * (1 - s * (1 - f));
  let r, g, b;
  switch (sector) {
    case 0: r = v; g = t; b = p; break;
    case 1: r = q; g = v; b = p; break;
    case 2: r = p; g = v; b = t; break;
    case 3: r = p; g = q; b = v; break;
    case 4: r = t; g = p; b = v; break;
    default: r = v; g = p; b = q; break;
  }
  return [Math.round(r * 255), Math.round(g * 255), Math.round(b * 255)];
}

export function sampleEffect(effect, nx, ny, phaseTime) {
  const name = effect.effectName || "Rainbow Wave";
  const dir = effect.direction || "right";
  const coord =
    dir === "left" ? 1 - nx :
    dir === "up" ? 1 - ny :
    dir === "down" ? ny :
    dir === "radial" ? Math.hypot(nx - 0.5, ny - 0.5) * 1.414 :
    nx;

  const [r1, g1, b1] = parseHex(effect.primaryColor);
  const [r2, g2, b2] = parseHex(effect.secondaryColor);
  const bright = clamp((effect.brightness ?? 100) / 100, 0, 1);

  let r = 0, g = 0, b = 0;
  switch (name) {
    case "Off":
      r = g = b = 0;
      break;
    case "Solid Color":
      r = r1; g = g1; b = b1;
      break;
    case "Breathing": {
      const phase = 0.5 - 0.5 * Math.cos(phaseTime * 2.2);
      const mix = Math.floor(phaseTime * 2.2 / (2 * Math.PI)) % 2 === 0 ? 0 : 1;
      r = (r1 + (r2 - r1) * mix) * phase;
      g = (g1 + (g2 - g1) * mix) * phase;
      b = (b1 + (b2 - b1) * mix) * phase;
      break;
    }
    case "Neon Shift": {
      const u = coord * 0.85 - phaseTime * 0.25;
      const wave = 0.5 + 0.5 * Math.sin(u * Math.PI * 2);
      r = r1 + (r2 - r1) * wave;
      g = g1 + (g2 - g1) * wave;
      b = b1 + (b2 - b1) * wave;
      break;
    }
    case "Side To Side": {
      const center = 0.5 + 0.45 * Math.sin(phaseTime * 2.0);
      const glow = Math.pow(clamp(1 - Math.abs(nx - center) * 4.0, 0, 1), 2);
      r = r2 * 0.15 + r1 * glow;
      g = g2 * 0.15 + g1 * glow;
      b = b2 * 0.15 + b1 * glow;
      break;
    }
    default: {
      const hue = ((coord - phaseTime * 0.25) % 1 + 1) % 1;
      [r, g, b] = hsvToRgb(hue, 1, 1);
      break;
    }
  }

  return [
    clamp(Math.round(r * bright), 0, 255),
    clamp(Math.round(g * bright), 0, 255),
    clamp(Math.round(b * bright), 0, 255)
  ];
}

// Integrated phase so changing speed ramps smoothly with zero backward jump.
function integratePhase(t) {
  const t1 = 9.0, t2 = 11.2, t3 = 13.5;
  const s0 = 1.0, s1 = 2.4, s2 = 1.4;
  if (t <= t1) return t * s0;
  const p1 = t1 * s0;
  if (t <= t2) {
    const dt = t - t1;
    const dur = t2 - t1;
    const slope = (s1 - s0) / dur;
    return p1 + s0 * dt + 0.5 * slope * dt * dt;
  }
  const p2 = p1 + 0.5 * (s0 + s1) * (t2 - t1);
  if (t <= t3) return p2 + (t - t2) * s1;
  const p3 = p2 + (t3 - t2) * s1;
  return p3 + (t - t3) * s2;
}

// Waypoints mapped to real DOM selectors inside scene.html (null = hidden/rest)
const CURSOR_WAYPOINTS = [
  { t: 6.2, selector: "#effectName", offset: [0, 0] },
  { t: 7.4, selector: "#effectName", offset: [0, 0] },
  { t: 8.2, selector: "#effectName", offset: [0, 0] },
  { t: 9.0, selector: "#speed", sliderRatio: 0.184 },
  { t: 11.2, selector: "#speed", sliderRatio: 0.469 },
  { t: 13.0, selector: "#effectName", offset: [0, 0] },
  { t: 13.5, selector: "#effectName", offset: [0, 0] },
  { t: 14.5, selector: "#primaryColor", offset: [0, 0] },
  { t: 14.9, selector: "#primaryColor", offset: [0, 0] },
  { t: 17.6, selector: "#btn-mobo-Off", offset: [0, 0] },
  { t: 19.8, selector: "#swatch-gpu-sky", offset: [0, 0] },
  { t: 21.0, selector: "#bright-gpu", sliderRatio: 1.0 },
  { t: 22.8, selector: "#bright-gpu", sliderRatio: 0.5 },
  { t: 24.2, selector: "#btn-ram-Static", offset: [0, 0] },
  { t: 26.0, selector: "#btn-kb-Static", offset: [0, 0] },
  { t: 29.6, selector: "#btnAddSched", offset: [0, 0] },
  { t: 30.8, selector: "#schedName", offset: [0, 0] },
  { t: 32.4, selector: "#btnSaveSched", offset: [0, 0] },
  { t: 33.5, selector: "#run-night-off", offset: [0, 0] },
  { t: 36.0, selector: "#run-morning", offset: [0, 0] },
  { t: 37.6, selector: "#run-morning", offset: [0, 0] }
];

function evaluateCursor(t) {
  if (t < 6.1 || t > 38.0) {
    return { visible: false, from: null, to: null, frac: 0, clickPulse: 0 };
  }
  let prev = CURSOR_WAYPOINTS[0];
  let next = CURSOR_WAYPOINTS[CURSOR_WAYPOINTS.length - 1];
  for (let i = 0; i < CURSOR_WAYPOINTS.length - 1; i++) {
    if (t >= CURSOR_WAYPOINTS[i].t && t <= CURSOR_WAYPOINTS[i + 1].t) {
      prev = CURSOR_WAYPOINTS[i];
      next = CURSOR_WAYPOINTS[i + 1];
      break;
    }
  }
  const span = Math.max(0.001, next.t - prev.t);
  const isDrag =
    (prev.selector === "#speed" && next.selector === "#speed") ||
    (prev.selector === "#bright-gpu" && next.selector === "#bright-gpu");
  const rawFrac = (t - prev.t) / span;
  const frac = isDrag ? easeInOutCubic(rawFrac) : easeInOutCubic(clamp((rawFrac - 0.15) / 0.72, 0, 1));

  let clickPulse = 0;
  for (const ev of CLICK_EVENTS) {
    if (ev.type === "whoosh") continue;
    const dt = t - ev.time;
    if (dt >= 0 && dt <= 0.42) {
      clickPulse = Math.max(clickPulse, 1 - dt / 0.42);
    }
  }

  return { visible: true, from: prev, to: next, frac, clickPulse };
}

function getCallout(t) {
  const segments = [
    { start: 6.4, end: 8.8, text: "Global Effects — Neon Shift" },
    { start: 8.9, end: 12.2, text: "Real-Time Speed Control (2.4x)" },
    { start: 12.6, end: 16.3, text: "Breathing Mode + Custom Color" },
    { start: 16.8, end: 19.3, text: "Per-Device Control — Motherboard Off" },
    { start: 19.4, end: 21.0, text: "Sapphire GPU — Static Sky Blue" },
    { start: 21.0, end: 23.6, text: "Per-Device Brightness (50%)" },
    { start: 23.7, end: 25.5, text: "Aura RAM — Static Ice Cyan" },
    { start: 25.6, end: 27.9, text: "All Static — 0.0% CPU Idle" },
    { start: 28.2, end: 33.1, text: "v0.2.0 — Add Lighting Schedule" },
    { start: 33.3, end: 35.7, text: "23:00 — Night Off Schedule" },
    { start: 35.8, end: 37.9, text: "08:00 — Morning Blue (Mobo Stays Off)" }
  ];
  for (const s of segments) {
    if (t >= s.start && t <= s.end) {
      const fadeIn = smoothstep(s.start, s.start + 0.25, t);
      const fadeOut = 1 - smoothstep(s.end - 0.25, s.end, t);
      return { text: s.text, opacity: fadeIn * fadeOut };
    }
  }
  return { text: "", opacity: 0 };
}

export function evaluateTimeline(tRaw) {
  const t = clamp(tRaw, 0, DURATION);

  const splitIn = easeInOutCubic(clamp((t - 5.0) / 1.2, 0, 1));
  const splitOut = easeInOutCubic(clamp((t - 38.0) / 1.2, 0, 1));
  const layoutMix = splitIn * (1 - splitOut);

  const introOpacity = smoothstep(0.15, 0.85, t) * (1 - smoothstep(4.0, 4.9, t));
  const outroOpacity = smoothstep(38.9, 39.7, t);

  // Effect state
  let effectName = "Rainbow Wave";
  if (t >= 8.2 && t < 13.5) effectName = "Neon Shift";
  else if (t >= 13.5) effectName = "Breathing";

  let speed = 1.0;
  if (t >= 9.0 && t <= 11.2) speed = lerp(1.0, 2.4, (t - 9.0) / 2.2);
  else if (t > 11.2 && t < 13.5) speed = 2.4;
  else if (t >= 13.5) speed = 1.4;

  const primaryColor = t >= 14.9 ? "#2DE08B" : "#009BDE";
  const secondaryColor = "#FF2A85";
  const phaseTime = integratePhase(t);

  // Device states
  const moboOff = t >= 17.6;
  const gpuStatic = t >= 19.8;
  const gpuBright = t < 21.0 ? 100 : t <= 22.8 ? Math.round(lerp(100, 50, easeInOutCubic((t - 21.0) / 1.8))) : 50;
  const ramStatic = t >= 24.2;
  const kbStatic = t >= 26.0;

  const nightOffActive = t >= 33.5 && t < 36.0;

  const mobo = {
    mode: moboOff || nightOffActive ? "Off" : "Animated",
    staticColor: "#00FFFF",
    brightness: 100,
    syncBrightness: true,
    isIdle: moboOff || nightOffActive,
    frames: moboOff ? 4 : Math.round(12 + t * 19.5)
  };

  const gpu = {
    mode: nightOffActive ? "Off" : (gpuStatic ? "Static" : "Animated"),
    staticColor: "#009BFF",
    brightness: gpuBright,
    syncBrightness: t < 21.0,
    isIdle: nightOffActive || gpuStatic,
    frames: gpuStatic ? 3 : Math.round(12 + t * 19.5)
  };

  const ram = {
    mode: nightOffActive ? "Off" : (ramStatic ? "Static" : "Animated"),
    staticColor: "#00BEFF",
    brightness: 100,
    syncBrightness: true,
    isIdle: nightOffActive || ramStatic,
    frames: ramStatic ? 3 : Math.round(12 + t * 19.5)
  };

  const keyboard = {
    mode: nightOffActive ? "Off" : (kbStatic ? "Static" : "Animated"),
    staticColor: "#0073FF",
    brightness: 100,
    syncBrightness: true,
    isIdle: nightOffActive || kbStatic,
    frames: kbStatic ? 3 : Math.round(12 + t * 19.5)
  };

  const animatedCount = [mobo, gpu, ram, keyboard].filter(d => d.mode === "Animated").length;
  const cpuPercent = animatedCount === 0 ? 0.0 : Number((0.15 * animatedCount).toFixed(1));
  const ramMb = animatedCount === 0 ? 45.8 : 46.2;

  // Schedules form & scroll (keep device cards + schedules filling the pane neatly)
  const scrollIn = easeInOutCubic(clamp((t - 28.0) / 1.2, 0, 1));
  const uiScrollY = Math.round(scrollIn * 115);

  const formOpen = t >= 29.6 && t < 32.4;
  const typeProgress = clamp((t - 30.2) / 0.9, 0, 1);
  const fullName = "Night Off";
  const typedName = formOpen ? fullName.slice(0, Math.round(fullName.length * typeProgress)) : "";
  const typedTime = t >= 31.1 ? "23:00" : "22:00";

  const savedNightOff = t >= 32.4;

  // Clock flash badge during schedule run
  let clockBadge = { text: "", opacity: 0 };
  if (t >= 33.4 && t <= 35.8) {
    const fi = smoothstep(33.4, 33.6, t);
    const fo = 1 - smoothstep(35.3, 35.8, t);
    clockBadge = { text: "23:00", sub: "Night Off", opacity: fi * fo };
  } else if (t >= 35.9 && t <= 37.9) {
    const fi = smoothstep(35.9, 36.1, t);
    const fo = 1 - smoothstep(37.4, 37.9, t);
    clockBadge = { text: "08:00", sub: "Morning Blue", opacity: fi * fo };
  }

  // Highlighted button during clicks
  let activeHighlight = null;
  if (t >= 7.35 && t <= 8.35) activeHighlight = "#effectName";
  else if (t >= 12.95 && t <= 13.65) activeHighlight = "#effectName";
  else if (t >= 14.45 && t <= 15.0) activeHighlight = "#primaryColor";
  else if (t >= 17.55 && t <= 17.85) activeHighlight = "#btn-mobo-Off";
  else if (t >= 19.75 && t <= 20.05) activeHighlight = "#swatch-gpu-sky";
  else if (t >= 24.15 && t <= 24.45) activeHighlight = "#btn-ram-Static";
  else if (t >= 25.95 && t <= 26.25) activeHighlight = "#btn-kb-Static";
  else if (t >= 29.55 && t <= 29.85) activeHighlight = "#btnAddSched";
  else if (t >= 32.35 && t <= 32.65) activeHighlight = "#btnSaveSched";
  else if (t >= 33.45 && t <= 33.75) activeHighlight = "#run-night-off";
  else if (t >= 35.95 && t <= 36.25) activeHighlight = "#run-morning";

  // Smooth 3D camera orbit
  const introAngle = lerp(-0.55, -0.22, easeInOutCubic(clamp(t / 5.5, 0, 1)));
  const demoAngle = -0.22 + Math.sin((t - 5.5) * 0.22) * 0.08;
  const outroAngle = lerp(demoAngle, -0.42, splitOut);
  const angle = t < 5.5 ? introAngle : (t > 38.0 ? outroAngle : demoAngle);

  const dist = lerp(8.9, 10.6, layoutMix);
  const elev = lerp(2.6, 2.75, layoutMix);

  return {
    t,
    layoutMix,
    introOpacity,
    outroOpacity,
    callout: getCallout(t),
    clockBadge,
    camera: { angle, dist, elev },
    uiScrollY,
    cursor: evaluateCursor(t),
    activeHighlight,
    effect: {
      effectName,
      speed: Number(speed.toFixed(1)),
      brightness: 100,
      direction: "right",
      primaryColor,
      secondaryColor,
      phaseTime
    },
    devices: { mobo, gpu, ram, keyboard },
    cpuPercent,
    ramMb,
    schedulesForm: {
      open: formOpen,
      name: typedName,
      time: typedTime,
      action: "TurnOff",
      allDevices: true,
      savedNightOff,
      lastTriggered: nightOffActive ? "Last: Night Off at 23:00" : (t >= 36.0 ? "Last: Morning Blue at 08:00" : "Next: Morning Blue at 08:00")
    }
  };
}
