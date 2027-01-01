/**
 * PixiJS v8 WebGPU-first interactive wall canvas stage for WallPulse.
 * Uses Brought's `createBroughtRenderer`, real copied WallPulse PNG textures,
 * pre-allocated pools for ripples, core flashes, additive sparks, 3x3 crosshairs,
 * active 2-point alignment targets, and projected LiDAR scan dots.
 */
import {
  Assets,
  Container,
  Graphics,
  NineSliceSprite,
  Sprite,
  Texture,
  TilingSprite,
  createBroughtRenderer,
  type BroughtRendererHandle,
} from 'brought/render';
import {
  wallToStage,
} from 'brought/wall';
import {
  FLASH_LIFETIME_SEC,
  FLASH_RADIUS_PX,
  HIT_PARTICLE_COUNT,
  RIPPLE_END_RADIUS_PX,
  RIPPLE_POOL_CAPACITY,
  RIPPLE_START_RADIUS_PX,
  getAlignTarget1,
  getAlignTarget2,
  type HitSourceKind,
  type RippleColorKind,
  type SimEvent,
  type WallPulseState,
} from '../sim/index.ts';

const BG_COLOR_HEX = 0x090d16;
const MAX_SPARKS = 256;
const MAX_DEBUG_DOTS = 128;
const CROSSHAIR_COORDS = [0.2, 0.5, 0.8] as const;

// Canonical source & state colors
const COLOR_MOUSE_CYAN = 0x3de0ff;
const COLOR_LIDAR_MINT = 0x33ffc7;
const COLOR_TUIO_MAGENTA = 0xd946ef;
const COLOR_ALIGN_GOLD = 0xffd947;
const COLOR_BORDER_IDLE = 0x38c7f5;
const COLOR_BORDER_AMBER = 0xffbd38;
const COLOR_BORDER_MINT = 0x38fab8;
const COLOR_DOT_FG = 0x40ffa6;
const COLOR_DOT_BG = 0x6b8fb8;
const COLOR_CROSSHAIR = 0x66dcfa;
const COLOR_CROSSHAIR_CENTER = 0x70f8ff;

interface FlashSlot {
  active: boolean;
  u: number;
  v: number;
  ageSec: number;
  lifetimeSec: number;
  maxRadiusPx: number;
  tint: number;
  readonly sprite: Sprite;
}

interface SparkSlot {
  active: boolean;
  x: number;
  y: number;
  vx: number;
  vy: number;
  ageSec: number;
  lifetimeSec: number;
  startSize: number;
  endSize: number;
  tint: number;
  readonly sprite: Sprite;
}

export interface WallPulseStage {
  readonly canvas: HTMLCanvasElement;
  readonly renderer: BroughtRendererHandle;
  handleSimEvents(events: readonly SimEvent[], state: WallPulseState): void;
  syncAndRender(state: WallPulseState, renderDtSec: number): void;
  getViewportSize(): { readonly width: number; readonly height: number };
  dispose(): void;
}

function clamp01(value: number): number {
  if (!Number.isFinite(value)) return 0;
  if (value < 0) return 0;
  if (value > 1) return 1;
  return value;
}

function lerp(a: number, b: number, t: number): number {
  return a + (b - a) * t;
}

function lerpColor(hexA: number, hexB: number, t: number): number {
  const ct = clamp01(t);
  const ar = (hexA >> 16) & 0xff;
  const ag = (hexA >> 8) & 0xff;
  const ab = hexA & 0xff;
  const br = (hexB >> 16) & 0xff;
  const bg = (hexB >> 8) & 0xff;
  const bb = hexB & 0xff;
  const r = Math.round(lerp(ar, br, ct));
  const g = Math.round(lerp(ag, bg, ct));
  const b = Math.round(lerp(ab, bb, ct));
  return (r << 16) | (g << 8) | b;
}

function rippleKindToTint(kind: RippleColorKind): number {
  switch (kind) {
    case 'lidar':
      return COLOR_LIDAR_MINT;
    case 'tuio':
      return COLOR_TUIO_MAGENTA;
    case 'align':
      return COLOR_ALIGN_GOLD;
    default:
      return COLOR_MOUSE_CYAN;
  }
}

function hitSourceToTint(source: HitSourceKind): number {
  switch (source) {
    case 'lidar':
      return COLOR_LIDAR_MINT;
    case 'tuio':
      return COLOR_TUIO_MAGENTA;
    default:
      return COLOR_MOUSE_CYAN;
  }
}

async function safeLoadTexture(url: string): Promise<Texture> {
  try {
    const tex = await Assets.load<Texture>(url);
    return tex ?? Texture.WHITE;
  } catch {
    return Texture.WHITE;
  }
}

export async function createWallPulseStage(mount: HTMLElement): Promise<WallPulseStage> {
  const renderer = await createBroughtRenderer({
    mount,
    resizeTo: mount,
    backgroundColor: BG_COLOR_HEX,
    antialias: true,
    autoDensity: true,
    autoStart: false,
    preference: ['webgpu', 'webgl'],
    webgpuRequiredOnDesktop: false,
    requireWebGpu: false,
  });

  const [
    gridTex,
    frameTex,
    ringTex,
    flashTex,
    sparkTex,
    crosshairTex,
    dotTex,
  ] = await Promise.all([
    safeLoadTexture('./assets/textures/wall_grid.png'),
    safeLoadTexture('./assets/textures/wall_frame.png'),
    safeLoadTexture('./assets/textures/ripple_ring.png'),
    safeLoadTexture('./assets/textures/core_flash.png'),
    safeLoadTexture('./assets/textures/spark_dot.png'),
    safeLoadTexture('./assets/textures/crosshair.png'),
    safeLoadTexture('./assets/textures/debug_dot.png'),
  ]);

  // ── Background layer: tiled dark neon grid + subtle ambient glow + reactive perimeter frame
  const bgGrid = new TilingSprite({
    texture: gridTex,
    width: renderer.app.screen.width,
    height: renderer.app.screen.height,
  });
  bgGrid.alpha = 0.94;
  renderer.background2d.addChild(bgGrid);

  const ambientBackdrop = new Graphics();
  renderer.background2d.addChild(ambientBackdrop);

  const borderFrame = new NineSliceSprite({
    texture: frameTex,
    leftWidth: 20,
    topHeight: 20,
    rightWidth: 20,
    bottomHeight: 20,
    width: Math.max(64, renderer.app.screen.width - 28),
    height: Math.max(64, renderer.app.screen.height - 28),
  });
  borderFrame.blendMode = 'add';
  borderFrame.tint = COLOR_BORDER_IDLE;
  borderFrame.alpha = 0.48;
  renderer.background2d.addChild(borderFrame);

  // ── World 2D layers: ripples -> flashes -> sparks -> calibration/debug overlay
  const rippleLayer = new Container({ label: 'wallpulse-ripples' });
  const flashLayer = new Container({ label: 'wallpulse-flashes' });
  const sparkLayer = new Container({ label: 'wallpulse-sparks' });
  const overlayLayer = new Container({ label: 'wallpulse-calib-overlay' });

  renderer.world2d.addChild(rippleLayer, flashLayer, sparkLayer, overlayLayer);

  // Pre-allocate ripple sprite pool
  const rippleSprites: Sprite[] = [];
  for (let i = 0; i < RIPPLE_POOL_CAPACITY; i++) {
    const sp = new Sprite(ringTex);
    sp.anchor.set(0.5);
    sp.blendMode = 'add';
    sp.visible = false;
    rippleLayer.addChild(sp);
    rippleSprites.push(sp);
  }

  // Pre-allocate core flash pool
  const flashPool: FlashSlot[] = [];
  for (let i = 0; i < RIPPLE_POOL_CAPACITY; i++) {
    const sp = new Sprite(flashTex);
    sp.anchor.set(0.5);
    sp.blendMode = 'add';
    sp.visible = false;
    flashLayer.addChild(sp);
    flashPool.push({
      active: false,
      u: 0.5,
      v: 0.5,
      ageSec: 0,
      lifetimeSec: FLASH_LIFETIME_SEC,
      maxRadiusPx: FLASH_RADIUS_PX,
      tint: COLOR_MOUSE_CYAN,
      sprite: sp,
    });
  }

  // Pre-allocate additive spark particle pool
  const sparkPool: SparkSlot[] = [];
  for (let i = 0; i < MAX_SPARKS; i++) {
    const sp = new Sprite(sparkTex);
    sp.anchor.set(0.5);
    sp.blendMode = 'add';
    sp.visible = false;
    sparkLayer.addChild(sp);
    sparkPool.push({
      active: false,
      x: 0,
      y: 0,
      vx: 0,
      vy: 0,
      ageSec: 0,
      lifetimeSec: 0.32,
      startSize: 12,
      endSize: 2,
      tint: COLOR_MOUSE_CYAN,
      sprite: sp,
    });
  }

  // Debug & Alignment overlay sprites
  const debugRoiFrame = new NineSliceSprite({
    texture: frameTex,
    leftWidth: 20,
    topHeight: 20,
    rightWidth: 20,
    bottomHeight: 20,
    width: 1264,
    height: 704,
  });
  debugRoiFrame.blendMode = 'add';
  debugRoiFrame.visible = false;
  overlayLayer.addChild(debugRoiFrame);

  const crosshairSprites: Sprite[] = [];
  for (let i = 0; i < 9; i++) {
    const sp = new Sprite(crosshairTex);
    sp.anchor.set(0.5);
    sp.blendMode = 'add';
    sp.visible = false;
    overlayLayer.addChild(sp);
    crosshairSprites.push(sp);
  }

  const debugDotSprites: Sprite[] = [];
  for (let i = 0; i < MAX_DEBUG_DOTS; i++) {
    const sp = new Sprite(dotTex);
    sp.anchor.set(0.5);
    sp.visible = false;
    overlayLayer.addChild(sp);
    debugDotSprites.push(sp);
  }

  const lastHitReticle = new Sprite(crosshairTex);
  lastHitReticle.anchor.set(0.5);
  lastHitReticle.blendMode = 'add';
  lastHitReticle.tint = COLOR_TUIO_MAGENTA;
  lastHitReticle.alpha = 0.92;
  lastHitReticle.visible = false;
  overlayLayer.addChild(lastHitReticle);

  const alignLockedMarker = new Sprite(crosshairTex);
  alignLockedMarker.anchor.set(0.5);
  alignLockedMarker.blendMode = 'add';
  alignLockedMarker.tint = COLOR_LIDAR_MINT;
  alignLockedMarker.alpha = 0.95;
  alignLockedMarker.visible = false;
  overlayLayer.addChild(alignLockedMarker);

  const alignLockedRing = new Sprite(ringTex);
  alignLockedRing.anchor.set(0.5);
  alignLockedRing.blendMode = 'add';
  alignLockedRing.tint = COLOR_LIDAR_MINT;
  alignLockedRing.alpha = 0.62;
  alignLockedRing.visible = false;
  overlayLayer.addChild(alignLockedRing);

  const alignTargetSprite = new Sprite(crosshairTex);
  alignTargetSprite.anchor.set(0.5);
  alignTargetSprite.blendMode = 'add';
  alignTargetSprite.tint = COLOR_ALIGN_GOLD;
  alignTargetSprite.visible = false;
  overlayLayer.addChild(alignTargetSprite);

  const alignLockRing = new Sprite(ringTex);
  alignLockRing.anchor.set(0.5);
  alignLockRing.blendMode = 'add';
  alignLockRing.tint = COLOR_ALIGN_GOLD;
  alignLockRing.visible = false;
  overlayLayer.addChild(alignLockRing);

  // Presentation-only animation timers & deterministic visual spark PRNG
  let visualTimeSec = 0;
  let borderPulseTimer = 0;
  let borderPulseTint = COLOR_MOUSE_CYAN;
  let sparkRngState = 0x51a7c3d9;
  let lastAmbientW = 0;
  let lastAmbientH = 0;

  const nextVisualRand = (): number => {
    sparkRngState = (Math.imul(sparkRngState, 1664525) + 1013904223) >>> 0;
    return sparkRngState / 4294967296;
  };

  const getViewportSize = (): { readonly width: number; readonly height: number } => ({
    width: Math.max(1, renderer.app.screen.width),
    height: Math.max(1, renderer.app.screen.height),
  });

  const spawnFlash = (
    u: number,
    v: number,
    lifeSec: number,
    maxRadiusPx: number,
    tint: number,
  ): void => {
    let chosen = flashPool[0];
    let oldestAge = -1;
    for (const slot of flashPool) {
      if (!slot.active) {
        chosen = slot;
        break;
      }
      if (slot.ageSec > oldestAge) {
        oldestAge = slot.ageSec;
        chosen = slot;
      }
    }
    chosen.active = true;
    chosen.u = u;
    chosen.v = v;
    chosen.ageSec = 0;
    chosen.lifetimeSec = Math.max(0.05, lifeSec);
    chosen.maxRadiusPx = maxRadiusPx;
    chosen.tint = tint;
  };

  const spawnSparks = (
    u: number,
    v: number,
    tint: number,
    count: number,
  ): void => {
    const { width, height } = getViewportSize();
    const scale = Math.min(width, height) / 720;
    const origin = wallToStage({ x: u, y: v }, width, height);

    for (let k = 0; k < count; k++) {
      let chosen = sparkPool[0];
      let oldestAge = -1;
      for (const slot of sparkPool) {
        if (!slot.active) {
          chosen = slot;
          break;
        }
        if (slot.ageSec > oldestAge) {
          oldestAge = slot.ageSec;
          chosen = slot;
        }
      }

      const angle = (k / count) * Math.PI * 2 + (nextVisualRand() - 0.5) * 0.45;
      const speed = lerp(90, 240, nextVisualRand()) * scale;
      const jitter = 6 * scale;
      chosen.active = true;
      chosen.x = origin.x + (nextVisualRand() - 0.5) * jitter;
      chosen.y = origin.y + (nextVisualRand() - 0.5) * jitter;
      chosen.vx = Math.cos(angle) * speed;
      chosen.vy = Math.sin(angle) * speed;
      chosen.ageSec = 0;
      chosen.lifetimeSec = lerp(0.22, 0.42, nextVisualRand());
      chosen.startSize = lerp(8, 16, nextVisualRand()) * scale;
      chosen.endSize = lerp(1.5, 3.5, nextVisualRand()) * scale;
      chosen.tint = tint;
    }
  };

  const redrawAmbient = (width: number, height: number): void => {
    if (width === lastAmbientW && height === lastAmbientH) {
      return;
    }
    lastAmbientW = width;
    lastAmbientH = height;
    ambientBackdrop.clear();
    // Subtle multi-ring ambient sheen without hard circular edges
    const maxR = Math.max(width, height) * 0.65;
    ambientBackdrop
      .circle(width * 0.5, height * 0.5, maxR)
      .fill({ color: 0x0e2038, alpha: 0.09 });
    ambientBackdrop
      .circle(width * 0.5, height * 0.5, maxR * 0.62)
      .fill({ color: 0x102846, alpha: 0.08 });
    ambientBackdrop
      .rect(0, 0, width, 2)
      .fill({ color: 0x38ddf8, alpha: 0.14 });
    ambientBackdrop
      .rect(0, height - 2, width, 2)
      .fill({ color: 0x38ddf8, alpha: 0.14 });
  };

  const handleSimEvents = (events: readonly SimEvent[], _state: WallPulseState): void => {
    for (const ev of events) {
      switch (ev.kind) {
        case 'wall_hit': {
          const tint = hitSourceToTint(ev.source);
          spawnFlash(ev.u, ev.v, FLASH_LIFETIME_SEC, FLASH_RADIUS_PX, tint);
          spawnSparks(ev.u, ev.v, tint, HIT_PARTICLE_COUNT);
          borderPulseTimer = 0.28;
          borderPulseTint = tint;
          break;
        }
        case 'align_point_locked': {
          spawnFlash(
            ev.u,
            ev.v,
            FLASH_LIFETIME_SEC * 1.15,
            FLASH_RADIUS_PX * 1.15,
            COLOR_ALIGN_GOLD,
          );
          spawnSparks(ev.u, ev.v, COLOR_ALIGN_GOLD, HIT_PARTICLE_COUNT);
          borderPulseTimer = 0.3;
          borderPulseTint = COLOR_ALIGN_GOLD;
          break;
        }
        case 'align_solved':
        case 'align_saved':
        case 'bg_capture_complete': {
          borderPulseTimer = 0.42;
          borderPulseTint = COLOR_BORDER_MINT;
          break;
        }
        default:
          break;
      }
    }
  };

  const syncAndRender = (state: WallPulseState, renderDtSec: number): void => {
    const dt = Number.isFinite(renderDtSec) && renderDtSec > 0 ? Math.min(renderDtSec, 0.1) : 1 / 60;
    visualTimeSec += dt;

    const { width, height } = getViewportSize();
    const scale = height / 720;

    // 1. Background tiled grid (96px virtual cells matching WallPulse)
    bgGrid.width = width;
    bgGrid.height = height;
    const gridTexSize = Math.max(1, gridTex.width);
    const cellScale = (96 * scale) / gridTexSize;
    bgGrid.tileScale.set(cellScale, cellScale);
    redrawAmbient(width, height);

    // 2. Reactive perimeter frame
    const inset = Math.round(14 * scale);
    borderFrame.x = inset;
    borderFrame.y = inset;
    borderFrame.width = Math.max(64, width - inset * 2);
    borderFrame.height = Math.max(64, height - inset * 2);

    let baseBorderTint = COLOR_BORDER_IDLE;
    let baseBorderAlpha = 0.46;

    if (
      state.lidarBgCapturing ||
      state.bgCountdownSec > 0 ||
      state.standaloneBgActive ||
      state.alignStep === 'choose_mount' ||
      state.alignStep === 'bg_capture' ||
      state.alignStep === 'touch1' ||
      state.alignStep === 'touch2'
    ) {
      baseBorderTint = COLOR_BORDER_AMBER;
      baseBorderAlpha = 0.78;
    } else if (state.alignStep === 'fine_tune') {
      baseBorderTint = COLOR_BORDER_MINT;
      baseBorderAlpha = 0.78;
    } else if (borderPulseTimer > 0) {
      borderPulseTimer = Math.max(0, borderPulseTimer - dt);
      const pt = clamp01(borderPulseTimer / 0.32);
      baseBorderTint = lerpColor(COLOR_BORDER_IDLE, borderPulseTint, pt);
      baseBorderAlpha = lerp(0.46, 0.88, pt);
    }

    borderFrame.tint = baseBorderTint;
    borderFrame.alpha = baseBorderAlpha;

    // 3. Expanding OutCubic Ripple Pool
    const startDiam = RIPPLE_START_RADIUS_PX * 2 * scale;
    const endDiam = RIPPLE_END_RADIUS_PX * 2 * scale;
    for (let i = 0; i < RIPPLE_POOL_CAPACITY; i++) {
      const sp = rippleSprites[i];
      if (i >= state.ripples.length) {
        sp.visible = false;
        continue;
      }
      const r = state.ripples[i];
      const life = Math.max(0.05, r.lifetimeSec);
      const t = clamp01(r.ageSec / life);
      const inv = 1 - t;
      const easeOutCubic = 1 - inv * inv * inv;
      const sizeMul = r.colorKind === 'align' ? 1.15 : 1.0;
      const diam = lerp(startDiam, endDiam * sizeMul, easeOutCubic);
      const pos = wallToStage({ x: r.u, y: r.v }, width, height);

      sp.x = pos.x;
      sp.y = pos.y;
      sp.width = diam;
      sp.height = diam;
      sp.tint = rippleKindToTint(r.colorKind);
      sp.alpha = 0.96 * inv * (0.65 + 0.35 * inv);
      sp.visible = true;
    }

    // 4. Core Impact Flashes
    for (const slot of flashPool) {
      if (!slot.active) {
        slot.sprite.visible = false;
        continue;
      }
      slot.ageSec += dt;
      if (slot.ageSec >= slot.lifetimeSec) {
        slot.active = false;
        slot.sprite.visible = false;
        continue;
      }
      const t = clamp01(slot.ageSec / slot.lifetimeSec);
      const inv = 1 - t;
      const easeOutCubic = 1 - inv * inv * inv;
      const diam = slot.maxRadiusPx * 2 * scale * lerp(0.55, 1.15, easeOutCubic);
      const pos = wallToStage({ x: slot.u, y: slot.v }, width, height);

      slot.sprite.x = pos.x;
      slot.sprite.y = pos.y;
      slot.sprite.width = diam;
      slot.sprite.height = diam;
      slot.sprite.tint = slot.tint;
      slot.sprite.alpha = 0.9 * inv * inv;
      slot.sprite.visible = true;
    }

    // 5. Radial Additive Sparks
    const dragFactor = Math.exp(-3.2 * dt);
    for (const slot of sparkPool) {
      if (!slot.active) {
        slot.sprite.visible = false;
        continue;
      }
      slot.ageSec += dt;
      if (slot.ageSec >= slot.lifetimeSec) {
        slot.active = false;
        slot.sprite.visible = false;
        continue;
      }
      slot.vx *= dragFactor;
      slot.vy *= dragFactor;
      slot.x += slot.vx * dt;
      slot.y += slot.vy * dt;

      const t = clamp01(slot.ageSec / slot.lifetimeSec);
      const sz = lerp(slot.startSize, slot.endSize, t);
      slot.sprite.x = slot.x;
      slot.sprite.y = slot.y;
      slot.sprite.width = sz;
      slot.sprite.height = sz;
      slot.sprite.tint = slot.tint;
      slot.sprite.alpha = (1 - t) * 0.95;
      slot.sprite.visible = true;
    }

    // 6. Calibration & Debug Overlay (hidden during Step 1 ChooseMount modal)
    const alignCanvasActive =
      state.alignStep !== 'none' && state.alignStep !== 'choose_mount';
    const showOverlay =
      (state.debugOverlay && state.alignStep !== 'choose_mount') || alignCanvasActive;

    if (!showOverlay) {
      debugRoiFrame.visible = false;
      lastHitReticle.visible = false;
      alignTargetSprite.visible = false;
      alignLockRing.visible = false;
      alignLockedMarker.visible = false;
      alignLockedRing.visible = false;
      for (const sp of crosshairSprites) sp.visible = false;
      for (const sp of debugDotSprites) sp.visible = false;
    } else {
      const roiInset = Math.round(4 * scale);
      debugRoiFrame.x = roiInset;
      debugRoiFrame.y = roiInset;
      debugRoiFrame.width = Math.max(64, width - roiInset * 2);
      debugRoiFrame.height = Math.max(64, height - roiInset * 2);
      const amberRoi =
        state.lidarBgCapturing ||
        state.bgCountdownSec > 0 ||
        state.standaloneBgActive ||
        state.alignStep === 'bg_capture' ||
        state.alignStep === 'touch1' ||
        state.alignStep === 'touch2';
      debugRoiFrame.tint = amberRoi ? COLOR_BORDER_AMBER : COLOR_BORDER_MINT;
      debugRoiFrame.alpha = amberRoi ? 0.78 : 0.65;
      debugRoiFrame.visible = true;

      // 3x3 calibration crosshair grid
      const touchingTarget =
        state.alignStep === 'touch1' || state.alignStep === 'touch2';
      let cIdx = 0;
      for (let gy = 0; gy < 3; gy++) {
        for (let gx = 0; gx < 3; gx++) {
          const sp = crosshairSprites[cIdx++];
          const pos = wallToStage(
            { x: CROSSHAIR_COORDS[gx], y: CROSSHAIR_COORDS[gy] },
            width,
            height,
          );
          const isCenter = gx === 1 && gy === 1;
          const sz = (isCenter ? 62 : 44) * scale;
          const alpha = touchingTarget
            ? isCenter
              ? 0.48
              : 0.32
            : isCenter
              ? 0.88
              : 0.62;
          sp.x = pos.x;
          sp.y = pos.y;
          sp.width = sz;
          sp.height = sz;
          sp.tint = isCenter ? COLOR_CROSSHAIR_CENTER : COLOR_CROSSHAIR;
          sp.alpha = alpha;
          sp.visible = true;
        }
      }

      // Step 3 target crosshair + contracting teal steady-lock ring
      if (touchingTarget) {
        const target =
          state.alignStep === 'touch1'
            ? getAlignTarget1(state.calibration.mountSide)
            : getAlignTarget2(state.calibration.mountSide);
        const pos = wallToStage({ x: target.u, y: target.v }, width, height);
        const breath = 1 + 0.05 * Math.sin(visualTimeSec * 3.4);
        const targetSize = 132 * scale * breath;
        const lockProgress = clamp01(state.alignLockProgress);

        alignTargetSprite.x = pos.x;
        alignTargetSprite.y = pos.y;
        alignTargetSprite.width = targetSize;
        alignTargetSprite.height = targetSize;
        alignTargetSprite.tint =
          lockProgress > 0
            ? lerpColor(COLOR_ALIGN_GOLD, COLOR_LIDAR_MINT, lockProgress)
            : COLOR_ALIGN_GOLD;
        alignTargetSprite.alpha = 0.98;
        alignTargetSprite.visible = true;

        const ringSize =
          lockProgress > 0
            ? lerp(192, 92, lockProgress) * scale
            : (166 + 8 * Math.sin(visualTimeSec * 2.6)) * scale;
        alignLockRing.x = pos.x;
        alignLockRing.y = pos.y;
        alignLockRing.width = ringSize;
        alignLockRing.height = ringSize;
        alignLockRing.tint = lockProgress > 0 ? COLOR_LIDAR_MINT : COLOR_ALIGN_GOLD;
        alignLockRing.alpha = lockProgress > 0 ? 0.95 : 0.58;
        alignLockRing.visible = true;

        if (state.alignStep === 'touch2') {
          const t1 = getAlignTarget1(state.calibration.mountSide);
          const p1 = wallToStage({ x: t1.u, y: t1.v }, width, height);
          alignLockedMarker.x = p1.x;
          alignLockedMarker.y = p1.y;
          alignLockedMarker.width = 78 * scale;
          alignLockedMarker.height = 78 * scale;
          alignLockedMarker.visible = true;

          alignLockedRing.x = p1.x;
          alignLockedRing.y = p1.y;
          alignLockedRing.width = 98 * scale;
          alignLockedRing.height = 98 * scale;
          alignLockedRing.visible = true;
        } else {
          alignLockedMarker.visible = false;
          alignLockedRing.visible = false;
        }
      } else {
        alignTargetSprite.visible = false;
        alignLockRing.visible = false;
        alignLockedMarker.visible = false;
        alignLockedRing.visible = false;
      }

      // Live projected LiDAR dots (foreground green / background slate)
      for (let i = 0; i < MAX_DEBUG_DOTS; i++) {
        const sp = debugDotSprites[i];
        if (i >= state.debugDots.length) {
          sp.visible = false;
          continue;
        }
        const dot = state.debugDots[i];
        if (dot.u < -0.05 || dot.u > 1.05 || dot.v < -0.05 || dot.v > 1.05) {
          sp.visible = false;
          continue;
        }
        const pos = wallToStage({ x: dot.u, y: dot.v }, width, height);
        const dotSize = (dot.fg ? 10 : 6) * scale;
        sp.x = pos.x;
        sp.y = pos.y;
        sp.width = dotSize;
        sp.height = dotSize;
        sp.tint = dot.fg ? COLOR_DOT_FG : COLOR_DOT_BG;
        sp.alpha = dot.fg ? 0.95 : 0.48;
        sp.visible = true;
      }

      // Last-hit reticle (Debug mode & FineTune)
      const showLastHit =
        state.hasLastHit &&
        (state.alignStep === 'none' || state.alignStep === 'fine_tune');
      if (showLastHit) {
        const pos = wallToStage(
          { x: state.lastHitU, y: state.lastHitV },
          width,
          height,
        );
        lastHitReticle.x = pos.x;
        lastHitReticle.y = pos.y;
        lastHitReticle.width = 38 * scale;
        lastHitReticle.height = 38 * scale;
        lastHitReticle.tint = hitSourceToTint(state.lastHitSource);
        lastHitReticle.visible = true;
      } else {
        lastHitReticle.visible = false;
      }
    }

    renderer.renderFrame();
  };

  const dispose = (): void => {
    renderer.dispose();
  };

  return {
    canvas: renderer.app.canvas,
    renderer,
    handleSimEvents,
    syncAndRender,
    getViewportSize,
    dispose,
  };
}
