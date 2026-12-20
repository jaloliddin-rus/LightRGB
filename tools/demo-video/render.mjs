import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";
import ffmpegPath from "ffmpeg-static";
import { DURATION } from "./timeline.mjs";
import { generateAudio } from "./generate-audio.mjs";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const previewDir = path.join(__dirname, "preview");
const outputMp4 = path.resolve(__dirname, "../../dist/lightrgb-showcase.mp4");
const audioWav = path.join(previewDir, "audio.wav");

const MIME = {
  ".html": "text/html; charset=utf-8",
  ".js": "text/javascript; charset=utf-8",
  ".mjs": "text/javascript; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".json": "application/json; charset=utf-8",
  ".svg": "image/svg+xml",
  ".png": "image/png"
};

function startStaticServer() {
  return new Promise((resolve) => {
    const server = http.createServer((req, res) => {
      const cleanUrl = (req.url || "/").split("?")[0];
      const rel = cleanUrl === "/" ? "scene.html" : cleanUrl.replace(/^\/+/, "");
      const filePath = path.join(__dirname, rel);
      if (!filePath.startsWith(__dirname) || !fs.existsSync(filePath)) {
        res.writeHead(404);
        res.end("Not found");
        return;
      }
      const ext = path.extname(filePath).toLowerCase();
      res.writeHead(200, { "Content-Type": MIME[ext] || "application/octet-stream" });
      fs.createReadStream(filePath).pipe(res);
    });
    server.listen(0, "127.0.0.1", () => {
      const { port } = server.address();
      resolve({ server, url: `http://127.0.0.1:${port}/scene.html` });
    });
  });
}

async function launchBrowserWithWebGL(url) {
  const attempts = [
    ["--enable-webgl", "--ignore-gpu-blocklist", "--use-gl=angle"],
    ["--enable-webgl", "--ignore-gpu-blocklist", "--use-gl=angle", "--use-angle=swiftshader", "--enable-unsafe-swiftshader"]
  ];

  let lastErr = null;
  for (const args of attempts) {
    let browser = null;
    try {
      browser = await chromium.launch({ headless: true, args });
      const page = await browser.newPage({ viewport: { width: 1920, height: 1080 }, deviceScaleFactor: 1 });
      const errors = [];
      page.on("pageerror", (e) => errors.push(e.message));
      page.on("console", (msg) => {
        if (msg.type() === "error") errors.push(msg.text());
      });
      await page.goto(url, { waitUntil: "networkidle" });
      await page.waitForFunction(() => window.__sceneReady === true, { timeout: 25000 });
      if (errors.length > 0) {
        console.warn("Page console messages:", errors.join(" | "));
      }
      return { browser, page };
    } catch (err) {
      lastErr = err;
      if (browser) await browser.close().catch(() => {});
    }
  }
  throw lastErr || new Error("Failed to launch Chromium with WebGL");
}

function parseFpsArg() {
  const idx = process.argv.indexOf("--fps");
  if (idx >= 0 && process.argv[idx + 1]) {
    const val = Number(process.argv[idx + 1]);
    if (val === 30 || val === 60) return val;
  }
  return null;
}

async function main() {
  fs.mkdirSync(previewDir, { recursive: true });
  fs.mkdirSync(path.dirname(outputMp4), { recursive: true });

  console.log("1. Generating procedural stereo audio (48 kHz WAV)...");
  generateAudio(audioWav);

  console.log("2. Starting local scene server...");
  const { server, url } = await startStaticServer();

  let browser = null;
  try {
    console.log("3. Launching headless Chromium + Three.js WebGL...");
    const launched = await launchBrowserWithWebGL(url);
    browser = launched.browser;
    const page = launched.page;

    // Benchmark 5 frames to choose 60 fps vs 30 fps
    const forcedFps = parseFpsArg();
    const benchStart = Date.now();
    for (let i = 0; i < 5; i++) {
      await page.evaluate((t) => window.renderAtTime(t), 2.5 + i * 0.1);
      await page.screenshot({ type: "png", animations: "allow" });
    }
    const msPerFrame = (Date.now() - benchStart) / 5;
    const fps = forcedFps ?? (msPerFrame < 95 ? 60 : 30);
    const totalFrames = Math.round(DURATION * fps);
    console.log(`   Benchmark: ${msPerFrame.toFixed(1)} ms/frame -> encoding at ${fps} fps (${totalFrames} frames)`);

    // Save 5 review keyframes
    const keyframes = [
      { name: "intro.png", t: 2.5 },
      { name: "effects.png", t: 9.0 },
      { name: "per-device.png", t: 26.5 },
      { name: "schedules-off.png", t: 34.5 },
      { name: "outro.png", t: 40.5 }
    ];
    for (const kf of keyframes) {
      await page.evaluate((time) => window.renderAtTime(time), kf.t);
      const buf = await page.screenshot({ type: "png" });
      fs.writeFileSync(path.join(previewDir, kf.name), buf);
    }
    console.log("4. Saved 5 review keyframes in tools/demo-video/preview/");

    // Spawn ffmpeg
    console.log(`5. Encoding ${outputMp4} via ffmpeg-static...`);
    const ffmpegArgs = [
      "-y",
      "-f", "image2pipe",
      "-vcodec", "png",
      "-framerate", String(fps),
      "-i", "pipe:0",
      "-i", audioWav,
      "-c:v", "libx264",
      "-pix_fmt", "yuv420p",
      "-crf", "18",
      "-preset", "medium",
      "-movflags", "+faststart",
      "-c:a", "aac",
      "-b:a", "192k",
      "-shortest",
      outputMp4
    ];

    const ff = spawn(ffmpegPath, ffmpegArgs, { stdio: ["pipe", "ignore", "pipe"] });
    let ffErr = "";
    ff.stderr.on("data", (chunk) => { ffErr += chunk.toString(); });

    const renderStart = Date.now();
    for (let i = 0; i < totalFrames; i++) {
      const t = i / fps;
      await page.evaluate((time) => window.renderAtTime(time), t);
      const frameBuf = await page.screenshot({ type: "png" });
      if (!ff.stdin.write(frameBuf)) {
        await once(ff.stdin, "drain");
      }
      if (i > 0 && i % (fps * 6) === 0) {
        const pct = ((i / totalFrames) * 100).toFixed(0);
        const elapsed = ((Date.now() - renderStart) / 1000).toFixed(1);
        console.log(`   Progress: ${i}/${totalFrames} (${pct}%) in ${elapsed}s`);
      }
    }

    ff.stdin.end();
    const [exitCode] = await once(ff, "close");
    if (exitCode !== 0) {
      throw new Error(`ffmpeg exited with code ${exitCode}:\n${ffErr.slice(-2000)}`);
    }

    const totalSec = ((Date.now() - renderStart) / 1000).toFixed(1);
    const sizeMb = (fs.statSync(outputMp4).size / (1024 * 1024)).toFixed(2);
    console.log(`DONE! ${outputMp4} | ${fps} fps | ${totalFrames} frames | ${sizeMb} MB | ${totalSec}s`);
  } finally {
    if (browser) await browser.close().catch(() => {});
    server.close();
  }
}

main().catch((err) => {
  console.error("Render failed:", err);
  process.exit(1);
});
