import fs from "node:fs";
import path from "node:path";
import { DURATION, CLICK_EVENTS } from "./timeline.mjs";

const SAMPLE_RATE = 48000;
const CHANNELS = 2;

function writeWav(filePath, left, right) {
  const numSamples = left.length;
  const dataBytes = numSamples * CHANNELS * 2;
  const buffer = Buffer.alloc(44 + dataBytes);

  buffer.write("RIFF", 0);
  buffer.writeUInt32LE(36 + dataBytes, 4);
  buffer.write("WAVE", 8);
  buffer.write("fmt ", 12);
  buffer.writeUInt32LE(16, 16);
  buffer.writeUInt16LE(1, 20); // PCM
  buffer.writeUInt16LE(CHANNELS, 22);
  buffer.writeUInt32LE(SAMPLE_RATE, 24);
  buffer.writeUInt32LE(SAMPLE_RATE * CHANNELS * 2, 28);
  buffer.writeUInt16LE(CHANNELS * 2, 32);
  buffer.writeUInt16LE(16, 34);
  buffer.write("data", 36);
  buffer.writeUInt32LE(dataBytes, 40);

  let offset = 44;
  for (let i = 0; i < numSamples; i++) {
    const sl = Math.max(-1, Math.min(1, left[i]));
    const sr = Math.max(-1, Math.min(1, right[i]));
    buffer.writeInt16LE(Math.round(sl * 32767), offset);
    buffer.writeInt16LE(Math.round(sr * 32767), offset + 2);
    offset += 4;
  }

  fs.mkdirSync(path.dirname(filePath), { recursive: true });
  fs.writeFileSync(filePath, buffer);
}

function addClick(left, right, timeSec) {
  const start = Math.floor(timeSec * SAMPLE_RATE);
  const len = Math.floor(0.065 * SAMPLE_RATE);
  for (let i = 0; i < len && start + i < left.length; i++) {
    const dt = i / SAMPLE_RATE;
    const env = Math.exp(-dt * 95);
    const body = Math.sin(2 * Math.PI * (1600 - dt * 12000) * dt) * 0.24;
    const tick = Math.sin(2 * Math.PI * 3800 * dt) * Math.exp(-dt * 260) * 0.14;
    const s = (body + tick) * env;
    left[start + i] += s * 0.92;
    right[start + i] += s * 1.0;
  }
}

function addWhoosh(left, right, timeSec) {
  const start = Math.floor(timeSec * SAMPLE_RATE);
  const len = Math.floor(0.75 * SAMPLE_RATE);
  let lpL = 0, lpR = 0;
  let seed = Math.floor(timeSec * 9973) + 1337;
  const rand = () => {
    seed = (seed * 1664525 + 1013904223) >>> 0;
    return (seed / 0xFFFFFFFF) * 2 - 1;
  };
  for (let i = 0; i < len && start + i < left.length; i++) {
    const p = i / len;
    const env = Math.sin(Math.PI * p) ** 2 * 0.12;
    const alpha = 0.02 + 0.08 * Math.sin(Math.PI * p);
    lpL += alpha * (rand() - lpL);
    lpR += alpha * (rand() - lpR);
    left[start + i] += lpL * env * (1 - p * 0.35);
    right[start + i] += lpR * env * (0.65 + p * 0.35);
  }
}

function addChime(left, right, timeSec, freqs, decay = 3.2, amp = 0.14) {
  const start = Math.floor(timeSec * SAMPLE_RATE);
  const len = Math.floor(1.4 * SAMPLE_RATE);
  for (let i = 0; i < len && start + i < left.length; i++) {
    const dt = i / SAMPLE_RATE;
    const env = Math.min(1, dt * 80) * Math.exp(-dt * decay);
    let sumL = 0, sumR = 0;
    for (let k = 0; k < freqs.length; k++) {
      const f = freqs[k];
      const delay = k * 0.055;
      if (dt < delay) continue;
      const d = dt - delay;
      const e = Math.min(1, d * 120) * Math.exp(-d * decay);
      sumL += Math.sin(2 * Math.PI * f * d) * e;
      sumR += Math.sin(2 * Math.PI * (f * 1.002) * d) * e;
    }
    left[start + i] += (sumL / freqs.length) * amp * env;
    right[start + i] += (sumR / freqs.length) * amp * env;
  }
}

export function generateAudio(outputPath) {
  const totalSamples = Math.floor(DURATION * SAMPLE_RATE);
  const left = new Float32Array(totalSamples);
  const right = new Float32Array(totalSamples);

  // Dark ambient chord progression: Am9 -> Fmaj7 -> Cmaj9 -> G6
  const chords = [
    [110.0, 164.81, 196.0, 246.94],
    [87.31, 130.81, 164.81, 220.0],
    [130.81, 196.0, 246.94, 293.66],
    [98.0, 146.83, 196.0, 246.94]
  ];
  const arpNotes = [
    [220.0, 261.63, 329.63, 493.88],
    [174.61, 220.0, 261.63, 329.63],
    [261.63, 329.63, 392.0, 587.33],
    [196.0, 246.94, 293.66, 392.0]
  ];

  let lpL = 0, lpR = 0;
  for (let i = 0; i < totalSamples; i++) {
    const t = i / SAMPLE_RATE;

    // Smooth master fade-in / fade-out
    const fadeIn = Math.min(1, t / 1.4);
    const fadeOut = Math.min(1, (DURATION - t) / 1.8);
    // Subtle dip during Night Off blackout (33.5..36.0s)
    let nightDip = 1.0;
    if (t >= 33.4 && t <= 36.1) {
      const dipIn = Math.min(1, (t - 33.4) / 0.35);
      const dipOut = Math.min(1, (36.1 - t) / 0.35);
      nightDip = 1.0 - 0.58 * Math.min(dipIn, dipOut);
    }

    const chordPos = (t / 7.0) % chords.length;
    const cIdx = Math.floor(chordPos);
    const nIdx = (cIdx + 1) % chords.length;
    const cFrac = chordPos - cIdx;
    const blend = cFrac > 0.78 ? (cFrac - 0.78) / 0.22 : 0;

    let padL = 0, padR = 0;
    for (let k = 0; k < 4; k++) {
      const fA = chords[cIdx][k];
      const fB = chords[nIdx][k];
      const wA = Math.sin(2 * Math.PI * (fA * 0.997) * t) + Math.sin(2 * Math.PI * (fA * 1.003) * t);
      const wB = Math.sin(2 * Math.PI * (fB * 0.997) * t) + Math.sin(2 * Math.PI * (fB * 1.003) * t);
      const tone = (wA * (1 - blend) + wB * blend) * 0.5;
      const pan = (k / 3) * 0.6 + 0.2;
      padL += tone * (1 - pan * 0.45);
      padR += tone * (0.55 + pan * 0.45);
    }

    const breathe = 0.78 + 0.22 * Math.sin(2 * Math.PI * 0.14 * t);
    let sampleL = (padL / 4) * 0.21 * breathe;
    let sampleR = (padR / 4) * 0.21 * breathe;

    // Gentle arpeggio pulse during active demo
    if (t >= 4.8 && t <= 38.5) {
      const arpEnv = Math.min(1, (t - 4.8) / 1.0) * Math.min(1, (38.5 - t) / 1.0);
      const stepDur = 0.4375; // ~137 BPM eighth-note pulse feel
      const step = Math.floor(t / stepDur);
      const stepLocal = t - step * stepDur;
      const noteFreq = arpNotes[cIdx][step % 4];
      const pluck = Math.min(1, stepLocal * 90) * Math.exp(-stepLocal * 8.5);
      const pL = Math.sin(2 * Math.PI * noteFreq * stepLocal) * pluck * 0.048 * arpEnv;
      const pR = Math.sin(2 * Math.PI * noteFreq * 1.0015 * stepLocal) * pluck * 0.048 * arpEnv;
      if (step % 2 === 0) {
        sampleL += pL;
        sampleR += pR * 0.65;
      } else {
        sampleL += pL * 0.65;
        sampleR += pR;
      }
    }

    // Soft low-pass filter on music bed
    const alpha = 0.065;
    lpL += alpha * (sampleL - lpL);
    lpR += alpha * (sampleR - lpR);

    const g = fadeIn * fadeOut * nightDip;
    left[i] = lpL * g;
    right[i] = lpR * g;
  }

  // Layer exact UI sound effects
  for (const ev of CLICK_EVENTS) {
    if (ev.type === "click") addClick(left, right, ev.time);
    else if (ev.type === "whoosh") addWhoosh(left, right, ev.time);
    else if (ev.type === "poweroff") addChime(left, right, ev.time, [523.25, 392.0, 261.63], 2.8, 0.16);
    else if (ev.type === "poweron") addChime(left, right, ev.time, [261.63, 392.0, 523.25, 659.25], 2.6, 0.16);
  }

  // Soft limiter + normalize to -1.5 dBFS
  let peak = 0;
  for (let i = 0; i < totalSamples; i++) {
    left[i] = Math.tanh(left[i] * 1.15);
    right[i] = Math.tanh(right[i] * 1.15);
    peak = Math.max(peak, Math.abs(left[i]), Math.abs(right[i]));
  }
  const targetPeak = Math.pow(10, -1.5 / 20);
  const scale = peak > 0.001 ? targetPeak / peak : 1;
  for (let i = 0; i < totalSamples; i++) {
    left[i] *= scale;
    right[i] *= scale;
  }

  writeWav(outputPath, left, right);
  return outputPath;
}

if (import.meta.url === `file:///${process.argv[1].replace(/\\/g, "/")}`) {
  const out = path.resolve("preview/audio.wav");
  generateAudio(out);
  console.log(`Generated ${out}`);
}
