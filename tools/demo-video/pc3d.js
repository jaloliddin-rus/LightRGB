import * as THREE from "three";
import { RoomEnvironment } from "three/addons/environments/RoomEnvironment.js";
import { EffectComposer } from "three/addons/postprocessing/EffectComposer.js";
import { RenderPass } from "three/addons/postprocessing/RenderPass.js";
import { UnrealBloomPass } from "three/addons/postprocessing/UnrealBloomPass.js";
import { OutputPass } from "three/addons/postprocessing/OutputPass.js";
import { parseHex, sampleEffect } from "./timeline.mjs";

function rgbToThreeColor(r, g, b, mult = 1.0) {
  return new THREE.Color((r / 255) * mult, (g / 255) * mult, (b / 255) * mult);
}

function sampleDeviceLed(dev, effect, nx, ny) {
  if (dev.mode === "Off") return [0, 0, 0];
  const bright = Math.pow(Math.max(0, Math.min(100, dev.brightness ?? 100)) / 100, 1.55);
  if (dev.mode === "Static") {
    const [r, g, b] = parseHex(dev.staticColor);
    return [r * bright, g * bright, b * bright];
  }
  const [r, g, b] = sampleEffect(effect, nx, ny, effect.phaseTime);
  return [r * bright, g * bright, b * bright];
}

function createRoundedBoxGeo(w, h, d) {
  return new THREE.BoxGeometry(w, h, d);
}

function buildFan(radius, bladeCount, matFrame, matBlade, matLedList, nxBase, nyBase, axis = "z") {
  const group = new THREE.Group();

  // Outer square housing frame
  const housing = new THREE.Mesh(new THREE.TorusGeometry(radius * 1.08, radius * 0.14, 12, 32), matFrame);
  group.add(housing);

  // Corner mounting tabs
  const cornerDist = radius * 1.08;
  const cornerGeo = new THREE.BoxGeometry(radius * 0.36, radius * 0.36, radius * 0.24);
  for (const sx of [-1, 1]) {
    for (const sy of [-1, 1]) {
      const c = new THREE.Mesh(cornerGeo, matFrame);
      c.position.set(sx * cornerDist * 0.78, sy * cornerDist * 0.78, 0);
      group.add(c);
    }
  }

  // 12-segment outer RGB halo ring
  const segCount = 12;
  const segArc = (Math.PI * 2) / segCount;
  for (let i = 0; i < segCount; i++) {
    const mat = new THREE.MeshStandardMaterial({
      color: 0x05070a,
      emissive: 0x00b4ff,
      emissiveIntensity: 2.0,
      roughness: 0.25,
      metalness: 0.1
    });
    const seg = new THREE.Mesh(
      new THREE.TorusGeometry(radius * 0.94, radius * 0.055, 8, 6, segArc * 0.92),
      mat
    );
    seg.rotation.z = i * segArc;
    group.add(seg);
    matLedList.push({
      mat,
      nx: Math.max(0, Math.min(1, nxBase + Math.cos(i * segArc) * 0.08)),
      ny: Math.max(0, Math.min(1, nyBase + Math.sin(i * segArc) * 0.08))
    });
  }

  // Spinning rotor + hub glow
  const rotor = new THREE.Group();
  const hubMat = new THREE.MeshStandardMaterial({
    color: 0x11151d,
    emissive: 0x00b4ff,
    emissiveIntensity: 1.6,
    roughness: 0.25,
    metalness: 0.2
  });
  const hub = new THREE.Mesh(new THREE.CylinderGeometry(radius * 0.28, radius * 0.28, radius * 0.22, 20), hubMat);
  hub.rotation.x = Math.PI / 2;
  rotor.add(hub);
  matLedList.push({ mat: hubMat, nx: nxBase, ny: nyBase });

  const bladeGeo = new THREE.BoxGeometry(radius * 0.56, radius * 0.22, radius * 0.035);
  for (let i = 0; i < bladeCount; i++) {
    const a = (i / bladeCount) * Math.PI * 2;
    const pivot = new THREE.Group();
    pivot.rotation.z = a;
    const blade = new THREE.Mesh(bladeGeo, matBlade);
    blade.position.set(radius * 0.48, 0, 0);
    blade.rotation.x = 0.45;
    pivot.add(blade);
    rotor.add(pivot);
  }
  group.add(rotor);

  if (axis === "x") group.rotation.y = Math.PI / 2;
  return { group, rotor };
}

export function createPcScene(canvas) {
  const width = 1920;
  const height = 1080;

  const renderer = new THREE.WebGLRenderer({
    canvas,
    antialias: true,
    powerPreference: "high-performance",
    preserveDrawingBuffer: true
  });
  renderer.setSize(width, height, false);
  renderer.setPixelRatio(1);
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure = 1.08;
  renderer.shadowMap.enabled = true;
  renderer.shadowMap.type = THREE.PCFSoftShadowMap;

  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0x070a11);
  scene.fog = new THREE.FogExp2(0x070a11, 0.036);

  // Subtle PMREM studio reflections
  const pmrem = new THREE.PMREMGenerator(renderer);
  const envTex = pmrem.fromScene(new RoomEnvironment(), 0.04).texture;
  scene.environment = envTex;
  scene.environmentIntensity = 0.35;

  const camera = new THREE.PerspectiveCamera(34, width / height, 0.1, 60);

  // Post-processing with tasteful RGB bloom (higher threshold preserves rich color saturation)
  const composer = new EffectComposer(renderer);
  composer.addPass(new RenderPass(scene, camera));
  const bloomPass = new UnrealBloomPass(new THREE.Vector2(width, height), 0.48, 0.38, 0.55);
  composer.addPass(bloomPass);
  composer.addPass(new OutputPass());

  // Studio key & rim lights
  scene.add(new THREE.AmbientLight(0x2a3550, 0.65));

  const keyLight = new THREE.DirectionalLight(0xdce7ff, 1.5);
  keyLight.position.set(5, 8, 6);
  keyLight.castShadow = true;
  keyLight.shadow.mapSize.set(1024, 1024);
  keyLight.shadow.camera.near = 1;
  keyLight.shadow.camera.far = 25;
  keyLight.shadow.camera.left = -6;
  keyLight.shadow.camera.right = 6;
  keyLight.shadow.camera.top = 6;
  keyLight.shadow.camera.bottom = -6;
  scene.add(keyLight);

  const rimLight = new THREE.DirectionalLight(0x5590ff, 0.7);
  rimLight.position.set(-6, 4, -5);
  scene.add(rimLight);

  // Dynamic bounce lights driven by active RGB devices
  const moboBounce = new THREE.PointLight(0x00b4ff, 4.0, 5.5, 1.7);
  moboBounce.position.set(0.35, 1.55, 0.4);
  scene.add(moboBounce);

  const gpuBounce = new THREE.PointLight(0x009bff, 3.2, 4.5, 1.6);
  gpuBounce.position.set(0.25, 0.9, 0.65);
  scene.add(gpuBounce);

  const ramBounce = new THREE.PointLight(0x00beff, 2.4, 3.5, 1.8);
  ramBounce.position.set(0.6, 1.95, 0.35);
  scene.add(ramBounce);

  const kbBounce = new THREE.PointLight(0x0073ff, 2.6, 4.5, 1.7);
  kbBounce.position.set(-0.62, 0.45, 2.05);
  scene.add(kbBounce);

  // Dark matte-satin desk surface
  const deskMat = new THREE.MeshStandardMaterial({
    color: 0x0d1119,
    roughness: 0.42,
    metalness: 0.32
  });
  const desk = new THREE.Mesh(new THREE.PlaneGeometry(36, 26), deskMat);
  desk.rotation.x = -Math.PI / 2;
  desk.receiveShadow = true;
  scene.add(desk);

  // Subtle desk mat under keyboard
  const matPad = new THREE.Mesh(
    createRoundedBoxGeo(4.6, 0.025, 2.0),
    new THREE.MeshStandardMaterial({ color: 0x121826, roughness: 0.88, metalness: 0.05 })
  );
  matPad.position.set(-0.35, 0.012, 1.95);
  matPad.receiveShadow = true;
  scene.add(matPad);

  // Shared materials
  const matChassis = new THREE.MeshStandardMaterial({ color: 0x141923, roughness: 0.42, metalness: 0.68 });
  const matChassisTrim = new THREE.MeshStandardMaterial({ color: 0x202736, roughness: 0.32, metalness: 0.8 });
  const matPcb = new THREE.MeshStandardMaterial({ color: 0x10141b, roughness: 0.68, metalness: 0.25 });
  const matHeatsink = new THREE.MeshStandardMaterial({ color: 0x2a3140, roughness: 0.32, metalness: 0.78 });
  const matGpuWhite = new THREE.MeshStandardMaterial({ color: 0xdce4ee, roughness: 0.34, metalness: 0.25 });
  const matGpuDark = new THREE.MeshStandardMaterial({ color: 0x262e3d, roughness: 0.4, metalness: 0.6 });
  const matFanBlade = new THREE.MeshStandardMaterial({ color: 0xbac7dc, roughness: 0.32, metalness: 0.1, transparent: true, opacity: 0.82 });

  const moboLeds = [];
  const gpuLeds = [];
  const ramLeds = [];
  const kbLeds = [];
  const fanRotors = [];

  // ============ PC TOWER ============
  const pc = new THREE.Group();
  pc.position.set(0.42, 0, -0.2);
  pc.rotation.y = -0.18;
  scene.add(pc);

  const cw = 3.1, ch = 3.15, cd = 1.55;

  // Feet
  const footGeo = new THREE.CylinderGeometry(0.14, 0.16, 0.12, 16);
  for (const fx of [-1.25, 1.25]) {
    for (const fz of [-0.55, 0.55]) {
      const foot = new THREE.Mesh(footGeo, matChassisTrim);
      foot.position.set(fx, 0.06, fz);
      foot.castShadow = true;
      pc.add(foot);
    }
  }

  // Case bottom, top, back panel, front pillars
  const bottomPlate = new THREE.Mesh(createRoundedBoxGeo(cw, 0.09, cd), matChassis);
  bottomPlate.position.set(0, 0.165, 0);
  bottomPlate.castShadow = true;
  bottomPlate.receiveShadow = true;
  pc.add(bottomPlate);

  const topPlate = new THREE.Mesh(createRoundedBoxGeo(cw, 0.09, cd), matChassis);
  topPlate.position.set(0, 0.12 + ch - 0.045, 0);
  topPlate.castShadow = true;
  pc.add(topPlate);

  // Back side solid panel (negative Z)
  const backWall = new THREE.Mesh(createRoundedBoxGeo(cw, ch - 0.18, 0.06), matChassis);
  backWall.position.set(0, 0.12 + ch / 2, -cd / 2 + 0.03);
  backWall.castShadow = true;
  pc.add(backWall);

  // Rear vertical metal wall (negative X)
  const rearWall = new THREE.Mesh(createRoundedBoxGeo(0.08, ch - 0.18, cd), matChassis);
  rearWall.position.set(-cw / 2 + 0.04, 0.12 + ch / 2, 0);
  pc.add(rearWall);

  // Front mesh frame (positive X)
  const frontTopBar = new THREE.Mesh(createRoundedBoxGeo(0.08, 0.25, cd), matChassisTrim);
  frontTopBar.position.set(cw / 2 - 0.04, 0.12 + ch - 0.18, 0);
  pc.add(frontTopBar);
  const frontBotBar = new THREE.Mesh(createRoundedBoxGeo(0.08, 0.35, cd), matChassisTrim);
  frontBotBar.position.set(cw / 2 - 0.04, 0.12 + 0.22, 0);
  pc.add(frontBotBar);
  const frontSide1 = new THREE.Mesh(createRoundedBoxGeo(0.08, ch - 0.18, 0.1), matChassisTrim);
  frontSide1.position.set(cw / 2 - 0.04, 0.12 + ch / 2, -cd / 2 + 0.05);
  pc.add(frontSide1);
  const frontSide2 = new THREE.Mesh(createRoundedBoxGeo(0.08, ch - 0.18, 0.1), matChassisTrim);
  frontSide2.position.set(cw / 2 - 0.04, 0.12 + ch / 2, cd / 2 - 0.05);
  pc.add(frontSide2);

  // PSU shroud
  const shroud = new THREE.Mesh(createRoundedBoxGeo(cw - 0.16, 0.62, cd - 0.12), matChassisTrim);
  shroud.position.set(0, 0.52, -0.01);
  pc.add(shroud);

  // Case front-glass edge strip (subtle dark glass)
  const glassMat = new THREE.MeshPhysicalMaterial({
    color: 0xaad0ff,
    transparent: true,
    opacity: 0.075,
    roughness: 0.06,
    metalness: 0.1,
    reflectivity: 0.7,
    depthWrite: false
  });
  const glassPanel = new THREE.Mesh(new THREE.PlaneGeometry(cw - 0.14, ch - 0.2), glassMat);
  glassPanel.position.set(0, 0.12 + ch / 2, cd / 2 - 0.01);
  pc.add(glassPanel);

  // Glass border trim
  const trimTop = new THREE.Mesh(new THREE.BoxGeometry(cw, 0.05, 0.04), matChassisTrim);
  trimTop.position.set(0, 0.12 + ch - 0.08, cd / 2);
  pc.add(trimTop);
  const trimBot = new THREE.Mesh(new THREE.BoxGeometry(cw, 0.05, 0.04), matChassisTrim);
  trimBot.position.set(0, 0.19, cd / 2);
  pc.add(trimBot);

  // ============ MOTHERBOARD (ASRock) ============
  const mobo = new THREE.Mesh(new THREE.BoxGeometry(1.95, 2.08, 0.05), matPcb);
  mobo.position.set(-0.32, 1.9, -cd / 2 + 0.14);
  pc.add(mobo);

  // VRM heatsinks + I/O armor
  const vrmLeft = new THREE.Mesh(new THREE.BoxGeometry(0.32, 0.92, 0.22), matHeatsink);
  vrmLeft.position.set(-1.08, 2.38, -cd / 2 + 0.26);
  pc.add(vrmLeft);

  const vrmTop = new THREE.Mesh(new THREE.BoxGeometry(0.9, 0.24, 0.18), matHeatsink);
  vrmTop.position.set(-0.42, 2.75, -cd / 2 + 0.24);
  pc.add(vrmTop);

  // Motherboard I/O RGB accent strip
  const moboStripMat = new THREE.MeshStandardMaterial({
    color: 0x05070a, emissive: 0x00b4ff, emissiveIntensity: 2.2, roughness: 0.2
  });
  const moboStrip = new THREE.Mesh(new THREE.BoxGeometry(0.06, 0.72, 0.04), moboStripMat);
  moboStrip.position.set(-0.98, 2.38, -cd / 2 + 0.39);
  pc.add(moboStrip);
  moboLeds.push({ mat: moboStripMat, nx: 0.12, ny: 0.35 });

  // Chipset heatsink + RGB triangle/bar
  const chipset = new THREE.Mesh(new THREE.BoxGeometry(0.56, 0.44, 0.1), matHeatsink);
  chipset.position.set(0.28, 1.12, -cd / 2 + 0.21);
  pc.add(chipset);

  const chipsetLedMat = new THREE.MeshStandardMaterial({
    color: 0x05070a, emissive: 0x00b4ff, emissiveIntensity: 2.0, roughness: 0.2
  });
  const chipsetLed = new THREE.Mesh(new THREE.BoxGeometry(0.38, 0.045, 0.03), chipsetLedMat);
  chipsetLed.position.set(0.28, 1.24, -cd / 2 + 0.27);
  pc.add(chipsetLed);
  moboLeds.push({ mat: chipsetLedMat, nx: 0.55, ny: 0.65 });

  // AIO pump block + glowing infinity ring
  const aioBlock = new THREE.Mesh(new THREE.CylinderGeometry(0.26, 0.28, 0.26, 28), matChassisTrim);
  aioBlock.rotation.x = Math.PI / 2;
  aioBlock.position.set(-0.38, 2.22, -cd / 2 + 0.31);
  pc.add(aioBlock);

  const aioRingMat = new THREE.MeshStandardMaterial({
    color: 0x080c12, emissive: 0x00b4ff, emissiveIntensity: 2.4, roughness: 0.18
  });
  const aioRing = new THREE.Mesh(new THREE.TorusGeometry(0.18, 0.025, 12, 32), aioRingMat);
  aioRing.position.set(-0.38, 2.22, -cd / 2 + 0.45);
  pc.add(aioRing);
  moboLeds.push({ mat: aioRingMat, nx: 0.35, ny: 0.32 });

  // ============ 4x SPINNING RGB CASE FANS ============
  // 3 front intake fans
  const frontY = [1.18, 1.98, 2.78];
  for (let i = 0; i < 3; i++) {
    const f = buildFan(0.34, 7, matChassisTrim, matFanBlade, moboLeds, 0.88, 0.8 - i * 0.28, "x");
    f.group.position.set(cw / 2 - 0.19, frontY[i], 0.02);
    pc.add(f.group);
    fanRotors.push(f.rotor);
  }
  // 1 rear exhaust fan
  const rearFan = buildFan(0.32, 7, matChassisTrim, matFanBlade, moboLeds, 0.08, 0.3, "x");
  rearFan.group.position.set(-cw / 2 + 0.19, 2.4, -0.08);
  pc.add(rearFan.group);
  fanRotors.push(rearFan.rotor);

  // ============ 2x AURA DDR5 RGB RAM STICKS ============
  for (let s = 0; s < 2; s++) {
    const rx = 0.08 + s * 0.16;
    const stickBody = new THREE.Mesh(new THREE.BoxGeometry(0.065, 0.86, 0.22), matHeatsink);
    stickBody.position.set(rx, 2.24, -cd / 2 + 0.31);
    pc.add(stickBody);

    // 8-segment acrylic diffuser bar along vertical stick
    for (let k = 0; k < 8; k++) {
      const mat = new THREE.MeshStandardMaterial({
        color: 0x101822, emissive: 0x00beff, emissiveIntensity: 2.3, roughness: 0.18
      });
      const seg = new THREE.Mesh(new THREE.BoxGeometry(0.072, 0.092, 0.065), mat);
      seg.position.set(rx, 1.88 + k * 0.102, -cd / 2 + 0.43);
      pc.add(seg);
      ramLeds.push({ mat, nx: 0.56 + s * 0.07, ny: 0.15 + (k / 7) * 0.4 });
    }
  }

  // ============ SAPPHIRE RADEON RX 9070 XT PURE GPU (WHITE) ============
  const gpu = new THREE.Group();
  gpu.position.set(-0.22, 1.24, -0.06);
  pc.add(gpu);

  const gpuBody = new THREE.Mesh(new THREE.BoxGeometry(2.05, 0.34, 0.72), matGpuWhite);
  gpuBody.castShadow = true;
  gpu.add(gpuBody);

  // Top metallic backplate
  const backplate = new THREE.Mesh(new THREE.BoxGeometry(2.07, 0.035, 0.74), matGpuDark);
  backplate.position.set(0, 0.185, 0);
  gpu.add(backplate);

  // Subtle side cooling fin accent
  const gpuSlot = new THREE.Mesh(new THREE.BoxGeometry(1.92, 0.12, 0.03), matGpuDark);
  gpuSlot.position.set(0, -0.08, 0.355);
  gpu.add(gpuSlot);

  // Multi-segment Nitro Glow V3 horizontal LED bar across GPU side
  const gpuSegCount = 12;
  const barWidth = 1.62;
  for (let i = 0; i < gpuSegCount; i++) {
    const mat = new THREE.MeshStandardMaterial({
      color: 0x161d28, emissive: 0x009bff, emissiveIntensity: 2.5, roughness: 0.18
    });
    const seg = new THREE.Mesh(new THREE.BoxGeometry(barWidth / gpuSegCount - 0.012, 0.055, 0.04), mat);
    seg.position.set(-barWidth / 2 + (i + 0.5) * (barWidth / gpuSegCount), 0.065, 0.365);
    gpu.add(seg);
    gpuLeds.push({ mat, nx: 0.15 + (i / (gpuSegCount - 1)) * 0.55, ny: 0.62 });
  }

  // ============ 75% MONSGEEK MECHANICAL KEYBOARD ============
  const kb = new THREE.Group();
  kb.position.set(-0.62, 0.08, 1.95);
  kb.rotation.set(0.08, 0.22, 0);
  scene.add(kb);

  const kbW = 3.15, kbD = 1.28, kbH = 0.14;
  const kbCase = new THREE.Mesh(createRoundedBoxGeo(kbW, kbH, kbD), matChassisTrim);
  kbCase.castShadow = true;
  kbCase.receiveShadow = true;
  kb.add(kbCase);

  // Glowing side accent strip along front edge of keyboard chassis
  const kbStripMat = new THREE.MeshStandardMaterial({
    color: 0x0a0d12, emissive: 0x0073ff, emissiveIntensity: 1.8, roughness: 0.2
  });
  const kbStrip = new THREE.Mesh(new THREE.BoxGeometry(kbW - 0.2, 0.025, 0.02), kbStripMat);
  kbStrip.position.set(0, 0.01, kbD / 2 + 0.005);
  kb.add(kbStrip);
  kbLeds.push({ mat: kbStripMat, nx: 0.5, ny: 0.85 });

  // Metallic volume knob (top right)
  const knob = new THREE.Mesh(new THREE.CylinderGeometry(0.075, 0.08, 0.09, 20), matHeatsink);
  knob.position.set(kbW / 2 - 0.18, kbH / 2 + 0.04, -kbD / 2 + 0.18);
  kb.add(knob);

  // 5 staggered rows of keycaps with per-key RGB underglow plate
  const keyRows = [
    { z: -0.44, count: 14, wScale: 1.0 },
    { z: -0.22, count: 15, wScale: 0.94 },
    { z: 0.0,   count: 14, wScale: 1.0 },
    { z: 0.22,  count: 13, wScale: 1.06 },
    { z: 0.44,  count: 9,  wScale: 1.0, spacebar: true }
  ];
  const matKeycap = new THREE.MeshStandardMaterial({ color: 0x161b25, roughness: 0.48, metalness: 0.15 });

  for (let r = 0; r < keyRows.length; r++) {
    const row = keyRows[r];
    const startX = -1.36;
    const totalSpan = 2.66;
    if (row.spacebar) {
      const layout = [0.22, 0.22, 0.22, 1.1, 0.22, 0.22, 0.22, 0.22];
      let cx = startX;
      for (const kw of layout) {
        const capW = kw * 0.92;
        const cap = new THREE.Mesh(new THREE.BoxGeometry(capW, 0.065, 0.16), matKeycap);
        cap.position.set(cx + kw / 2, kbH / 2 + 0.055, row.z);
        kb.add(cap);

        const lmat = new THREE.MeshStandardMaterial({
          color: 0x0b1018, emissive: 0x0073ff, emissiveIntensity: 1.9, roughness: 0.22
        });
        const under = new THREE.Mesh(new THREE.BoxGeometry(capW * 1.04, 0.022, 0.175), lmat);
        under.position.set(cx + kw / 2, kbH / 2 + 0.015, row.z);
        kb.add(under);
        kbLeds.push({ mat: lmat, nx: (cx - startX) / totalSpan, ny: 0.72 + r * 0.06 });
        cx += kw + 0.03;
      }
    } else {
      const step = totalSpan / row.count;
      for (let c = 0; c < row.count; c++) {
        const kx = startX + (c + 0.5) * step;
        const capW = step * 0.82;
        const cap = new THREE.Mesh(new THREE.BoxGeometry(capW, 0.065, 0.16), matKeycap);
        cap.position.set(kx, kbH / 2 + 0.055, row.z);
        kb.add(cap);

        const lmat = new THREE.MeshStandardMaterial({
          color: 0x0b1018, emissive: 0x0073ff, emissiveIntensity: 1.9, roughness: 0.22
        });
        const under = new THREE.Mesh(new THREE.BoxGeometry(capW * 1.08, 0.022, 0.175), lmat);
        under.position.set(kx, kbH / 2 + 0.015, row.z);
        kb.add(under);
        kbLeds.push({ mat: lmat, nx: c / Math.max(1, row.count - 1), ny: 0.7 + r * 0.06 });
      }
    }
  }

  function applyLedGroup(group, devState, effect, intensity) {
    let avgR = 0, avgG = 0, avgB = 0;
    for (const item of group) {
      const [r, g, b] = sampleDeviceLed(devState, effect, item.nx, item.ny);
      avgR += r; avgG += g; avgB += b;
      const isOff = r < 1 && g < 1 && b < 1;
      item.mat.emissive.copy(rgbToThreeColor(r, g, b));
      item.mat.emissiveIntensity = isOff ? 0.0 : intensity;
      item.mat.color.setRGB(
        isOff ? 0.07 : 0.08 + (r / 255) * 0.18,
        isOff ? 0.09 : 0.09 + (g / 255) * 0.18,
        isOff ? 0.12 : 0.12 + (b / 255) * 0.18
      );
    }
    const n = Math.max(1, group.length);
    return [avgR / n, avgG / n, avgB / n];
  }

  function update(state, t) {
    // Rotate fans smoothly
    for (let i = 0; i < fanRotors.length; i++) {
      fanRotors[i].rotation.z = -(t * 5.2 + i * 0.9);
    }

    // Update all RGB LEDs synchronously with UI state (rich saturation)
    const [mr, mg, mb] = applyLedGroup(moboLeds, state.devices.mobo, state.effect, 1.75);
    const [gr, gg, gb] = applyLedGroup(gpuLeds, state.devices.gpu, state.effect, 1.95);
    const [rr, rg, rb] = applyLedGroup(ramLeds, state.devices.ram, state.effect, 1.85);
    const [kr, kg, kb_] = applyLedGroup(kbLeds, state.devices.keyboard, state.effect, 1.7);

    // Update dynamic bounce point lights
    moboBounce.color.copy(rgbToThreeColor(mr, mg, mb));
    moboBounce.intensity = ((mr + mg + mb) / (3 * 255)) * 4.5;

    gpuBounce.color.copy(rgbToThreeColor(gr, gg, gb));
    gpuBounce.intensity = ((gr + gg + gb) / (3 * 255)) * 3.8;

    ramBounce.color.copy(rgbToThreeColor(rr, rg, rb));
    ramBounce.intensity = ((rr + rg + rb) / (3 * 255)) * 3.0;

    kbBounce.color.copy(rgbToThreeColor(kr, kg, kb_));
    kbBounce.intensity = ((kr + kg + kb_) / (3 * 255)) * 3.2;

    // Subtle bloom adaptation when lights are off
    const totalGlow = moboBounce.intensity + gpuBounce.intensity + ramBounce.intensity + kbBounce.intensity;
    bloomPass.strength = 0.2 + Math.min(0.36, totalGlow * 0.025);

    // Camera framing + split-screen shift via setViewOffset (no perspective warp)
    const { angle, dist, elev } = state.camera;
    const lookX = -0.1;
    const lookY = 0.85 + 0.35 * state.layoutMix;
    const lookZ = 0.45;
    camera.position.set(
      lookX + Math.sin(angle) * dist,
      elev,
      lookZ + Math.cos(angle) * dist
    );
    camera.lookAt(lookX, lookY, lookZ);

    const offsetX = -480 * state.layoutMix;
    camera.setViewOffset(width, height, offsetX, 0, width, height);
    camera.updateProjectionMatrix();

    composer.render();
  }

  return { update };
}
