import {
  Container,
  Graphics,
  NineSliceSprite,
  Sprite,
  Text,
  TextStyle,
  TilingSprite,
  createBroughtRenderer,
  type BroughtRendererHandle,
  type Texture,
} from 'brought/render';
import type { BroughtGameConfig } from 'brought';
import {
  KIDS_BTN,
  MAX_TARGET_SLOTS,
  PLAY_BTN,
  REPLAY_BTN,
  SIM_HZ,
  VIRTUAL_HEIGHT,
  clampNumber,
  computeVisualTargetDiameterPx,
  computeWallButtonSizePx,
  type TargetKind,
  type TargetPopRenderSnapshot,
  type TargetPopSimEventPayload,
} from '../sim/index.ts';
import type { TargetPopTextures } from './assets.ts';

const COLOR_CORAL = 0xff5c7a;
const COLOR_CYAN = 0x2ef0ff;
const COLOR_GOLD = 0xffd638;
const COLOR_MISS_BLUE = 0x8ac2fa;
const COLOR_FRAME_CYAN = 0x47dbff;
const COLOR_FRAME_RED = 0xff6e54;
const COLOR_FRAME_GOLD = 0xffd140;
const COLOR_WHITE = 0xffffff;
const COLOR_ICE = 0xd6f0ff;
const COLOR_NAVY_OUTLINE = 0x070d24;

const MAX_RINGS = 24;
const MAX_FLASHES = 16;
const MAX_SPARKS = 64;
const MAX_POPUPS = 12;
const TAU = Math.PI * 2;

interface SplashRingItem {
  readonly sprite: Sprite;
  u: number;
  v: number;
  ageSec: number;
  lifetimeSec: number;
  maxDiamPx: number;
  color: number;
  baseAlpha: number;
  active: boolean;
}

interface FlashItem {
  readonly sprite: Sprite;
  u: number;
  v: number;
  ageSec: number;
  lifetimeSec: number;
  maxDiamPx: number;
  color: number;
  active: boolean;
}

interface SparkItem {
  readonly sprite: Sprite;
  x: number;
  y: number;
  vx: number;
  vy: number;
  sizePx: number;
  ageSec: number;
  lifetimeSec: number;
  color: number;
  active: boolean;
}

interface ScorePopupItem {
  readonly text: Text;
  startX: number;
  startY: number;
  ageSec: number;
  lifetimeSec: number;
  active: boolean;
}

export interface TargetPopSceneHandle {
  readonly renderer: BroughtRendererHandle;
  readonly canvas: HTMLCanvasElement;
  handleEvent(event: TargetPopSimEventPayload): void;
  update(snapshot: TargetPopRenderSnapshot, dtSec: number): void;
  renderFrame(): void;
  dispose(): void;
}

function lerpChannel(a: number, b: number, t: number): number {
  return Math.round(a + (b - a) * t);
}

function lerpRgb(c1: number, c2: number, t: number): number {
  const k = clampNumber(t, 0, 1);
  const r = lerpChannel((c1 >> 16) & 0xff, (c2 >> 16) & 0xff, k);
  const g = lerpChannel((c1 >> 8) & 0xff, (c2 >> 8) & 0xff, k);
  const b = lerpChannel(c1 & 0xff, c2 & 0xff, k);
  return (r << 16) | (g << 8) | b;
}

function createHudTextStyle(
  fontSize: number,
  fill: number,
  align: 'left' | 'center' | 'right' = 'center',
): TextStyle {
  return new TextStyle({
    fontFamily: '"Segoe UI", "Inter", system-ui, -apple-system, sans-serif',
    fontSize,
    fontWeight: '800',
    fill,
    align,
    stroke: {
      color: COLOR_NAVY_OUTLINE,
      width: Math.max(3, Math.round(fontSize * 0.14)),
      join: 'round',
    },
    dropShadow: {
      color: 0x040714,
      alpha: 0.65,
      blur: 4,
      distance: 2,
      angle: Math.PI / 2,
    },
  });
}

function targetTextureForKind(textures: TargetPopTextures, kind: TargetKind): Texture {
  if (kind === 'gold') {
    return textures.targetGold;
  }
  if (kind === 'cyan') {
    return textures.targetCyan;
  }
  return textures.targetCoral;
}

function colorForKind(kind: TargetKind): number {
  if (kind === 'gold') {
    return COLOR_GOLD;
  }
  if (kind === 'cyan') {
    return COLOR_CYAN;
  }
  return COLOR_CORAL;
}

export async function createTargetPopScene(
  container: HTMLElement,
  config: BroughtGameConfig,
  textures: TargetPopTextures,
): Promise<TargetPopSceneHandle> {
  const renderer = await createBroughtRenderer({
    ...config.renderer,
    mount: container,
    resizeTo: container,
    enable3D: false,
  });

  // Virtual-height root containers scaled uniformly by screenHeight / 720
  const bgRoot = new Container({ label: 'tp-bg-root' });
  const worldRoot = new Container({ label: 'tp-world-root' });
  const hudRoot = new Container({ label: 'tp-hud-root' });
  renderer.background2d.addChild(bgRoot);
  renderer.world2d.addChild(worldRoot);
  renderer.hudLayer.addChild(hudRoot);

  // ── 1. Backdrop Grid & Reactive Perimeter Frame ────────────────────────
  const backdrop = new TilingSprite({
    texture: textures.bgGrid,
    width: 1280,
    height: VIRTUAL_HEIGHT,
  });
  bgRoot.addChild(backdrop);

  const wallFrame = new NineSliceSprite({
    texture: textures.wallFrame,
    leftWidth: 18,
    topHeight: 18,
    rightWidth: 18,
    bottomHeight: 18,
    width: 1264,
    height: VIRTUAL_HEIGHT - 16,
  });
  wallFrame.position.set(8, 8);
  bgRoot.addChild(wallFrame);

  // Additive neon border accent so reactive Gold (combo>=3) & Coral-Red (<=10s) glow vividly
  const wallFrameAccent = new Graphics();
  wallFrameAccent.blendMode = 'add';
  bgRoot.addChild(wallFrameAccent);

  // ── 2. Pooled Target Sprites (8 slots) ─────────────────────────────────
  const targetSprites: Sprite[] = [];
  const targetLastKinds: Array<TargetKind | null> = [];
  for (let i = 0; i < MAX_TARGET_SLOTS; i++) {
    const sp = new Sprite({ texture: textures.targetCoral });
    sp.anchor.set(0.5, 0.5);
    sp.visible = false;
    worldRoot.addChild(sp);
    targetSprites.push(sp);
    targetLastKinds.push(null);
  }

  // ── 3. Pooled Impact Splash Rings, Flashes, Sparks & Score Popups ──────
  const rings: SplashRingItem[] = [];
  for (let i = 0; i < MAX_RINGS; i++) {
    const sprite = new Sprite({ texture: textures.splashRing });
    sprite.anchor.set(0.5, 0.5);
    sprite.blendMode = 'add';
    sprite.visible = false;
    worldRoot.addChild(sprite);
    rings.push({
      sprite,
      u: 0.5,
      v: 0.5,
      ageSec: 0,
      lifetimeSec: 0.4,
      maxDiamPx: 200,
      color: COLOR_CORAL,
      baseAlpha: 1,
      active: false,
    });
  }

  const flashes: FlashItem[] = [];
  for (let i = 0; i < MAX_FLASHES; i++) {
    const sprite = new Sprite({ texture: textures.impactFlash });
    sprite.anchor.set(0.5, 0.5);
    sprite.blendMode = 'add';
    sprite.visible = false;
    worldRoot.addChild(sprite);
    flashes.push({
      sprite,
      u: 0.5,
      v: 0.5,
      ageSec: 0,
      lifetimeSec: 0.18,
      maxDiamPx: 120,
      color: COLOR_WHITE,
      active: false,
    });
  }

  const sparks: SparkItem[] = [];
  for (let i = 0; i < MAX_SPARKS; i++) {
    const sprite = new Sprite({ texture: textures.sparkDot });
    sprite.anchor.set(0.5, 0.5);
    sprite.blendMode = 'add';
    sprite.visible = false;
    worldRoot.addChild(sprite);
    sparks.push({
      sprite,
      x: 0,
      y: 0,
      vx: 0,
      vy: 0,
      sizePx: 20,
      ageSec: 0,
      lifetimeSec: 0.32,
      color: COLOR_WHITE,
      active: false,
    });
  }

  const popups: ScorePopupItem[] = [];
  for (let i = 0; i < MAX_POPUPS; i++) {
    const text = new Text({
      text: '+100',
      style: createHudTextStyle(30, COLOR_WHITE, 'center'),
    });
    text.anchor.set(0.5, 0.5);
    text.visible = false;
    worldRoot.addChild(text);
    popups.push({
      text,
      startX: 0,
      startY: 0,
      ageSec: 0,
      lifetimeSec: 0.65,
      active: false,
    });
  }

  // ── 4. Top-Center Playing HUD Pill ─────────────────────────────────────
  const playingHudGroup = new Container({ label: 'tp-playing-hud' });
  playingHudGroup.visible = false;
  hudRoot.addChild(playingHudGroup);

  const hudPill = new NineSliceSprite({
    texture: textures.panelHud,
    leftWidth: 22,
    topHeight: 22,
    rightWidth: 22,
    bottomHeight: 22,
    width: 620,
    height: 66,
  });
  playingHudGroup.addChild(hudPill);

  const hudScoreText = new Text({
    text: 'SCORE 0',
    style: createHudTextStyle(28, COLOR_WHITE, 'left'),
  });
  hudScoreText.anchor.set(0, 0.5);
  playingHudGroup.addChild(hudScoreText);

  const hudTimerText = new Text({
    text: '60s',
    style: createHudTextStyle(34, COLOR_CYAN, 'center'),
  });
  hudTimerText.anchor.set(0.5, 0.5);
  playingHudGroup.addChild(hudTimerText);

  const hudStar = new Sprite({ texture: textures.iconStar });
  hudStar.anchor.set(0.5, 0.5);
  hudStar.width = 32;
  hudStar.height = 32;
  hudStar.visible = false;
  playingHudGroup.addChild(hudStar);

  const hudComboText = new Text({
    text: 'x1',
    style: createHudTextStyle(27, COLOR_CYAN, 'right'),
  });
  hudComboText.anchor.set(1, 0.5);
  playingHudGroup.addChild(hudComboText);

  // ── 5. Title Screen UI ─────────────────────────────────────────────────
  const titleGroup = new Container({ label: 'tp-title-ui' });
  hudRoot.addChild(titleGroup);

  const titleCard = new NineSliceSprite({
    texture: textures.panelHud,
    leftWidth: 22,
    topHeight: 22,
    rightWidth: 22,
    bottomHeight: 22,
    width: 700,
    height: 176,
  });
  titleGroup.addChild(titleCard);

  const titleHeader = new Text({
    text: 'TARGET POP!',
    style: createHudTextStyle(62, COLOR_GOLD, 'center'),
  });
  titleHeader.anchor.set(0.5, 0.5);
  titleGroup.addChild(titleHeader);

  const titleSub = new Text({
    text: 'THROW SOFT BALLS AT GLOWING BULLSEYES  •  60s ROUND',
    style: createHudTextStyle(20, COLOR_ICE, 'center'),
  });
  titleSub.anchor.set(0.5, 0.5);
  titleGroup.addChild(titleSub);

  const playBtnBg = new NineSliceSprite({
    texture: textures.buttonPlay,
    leftWidth: 24,
    topHeight: 24,
    rightWidth: 24,
    bottomHeight: 24,
    width: 440,
    height: 136,
  });
  titleGroup.addChild(playBtnBg);

  const playBtnLabel = new Text({
    text: 'THROW TO PLAY',
    style: createHudTextStyle(38, COLOR_WHITE, 'center'),
  });
  playBtnLabel.anchor.set(0.5, 0.5);
  titleGroup.addChild(playBtnLabel);

  const kidsBtnBg = new NineSliceSprite({
    texture: textures.panelHud,
    leftWidth: 22,
    topHeight: 22,
    rightWidth: 22,
    bottomHeight: 22,
    width: 400,
    height: 92,
  });
  titleGroup.addChild(kidsBtnBg);

  const kidsBtnLabel = new Text({
    text: 'KIDS MODE: OFF',
    style: createHudTextStyle(25, COLOR_WHITE, 'center'),
  });
  kidsBtnLabel.anchor.set(0.5, 0.5);
  titleGroup.addChild(kidsBtnLabel);

  // ── 6. RoundOver Summary UI ────────────────────────────────────────────
  const overGroup = new Container({ label: 'tp-over-ui' });
  overGroup.visible = false;
  hudRoot.addChild(overGroup);

  const overCard = new NineSliceSprite({
    texture: textures.panelHud,
    leftWidth: 22,
    topHeight: 22,
    rightWidth: 22,
    bottomHeight: 22,
    width: 700,
    height: 290,
  });
  overGroup.addChild(overCard);

  const overTitle = new Text({
    text: 'ROUND COMPLETE!',
    style: createHudTextStyle(50, COLOR_GOLD, 'center'),
  });
  overTitle.anchor.set(0.5, 0.5);
  overGroup.addChild(overTitle);

  const overStatsPrimary = new Text({
    text: 'SCORE 0   |   BEST 0',
    style: createHudTextStyle(32, COLOR_WHITE, 'center'),
  });
  overStatsPrimary.anchor.set(0.5, 0.5);
  overGroup.addChild(overStatsPrimary);

  const overStatsSecondary = new Text({
    text: 'HITS 0   |   ACC 0%   |   MAX COMBO 0',
    style: createHudTextStyle(24, COLOR_ICE, 'center'),
  });
  overStatsSecondary.anchor.set(0.5, 0.5);
  overGroup.addChild(overStatsSecondary);

  const replayBtnBg = new NineSliceSprite({
    texture: textures.buttonPlay,
    leftWidth: 24,
    topHeight: 24,
    rightWidth: 24,
    bottomHeight: 24,
    width: 450,
    height: 136,
  });
  overGroup.addChild(replayBtnBg);

  const replayBtnLabel = new Text({
    text: 'PLAY AGAIN',
    style: createHudTextStyle(40, COLOR_WHITE, 'center'),
  });
  replayBtnLabel.anchor.set(0.5, 0.5);
  overGroup.addChild(replayBtnLabel);

  // ── Visual State & Deterministic Spark RNG ─────────────────────────────
  let virtualW = 1280;
  let visualClock = 0;
  let borderFlashTimer = 0;
  let ringCursor = 0;
  let flashCursor = 0;
  let sparkCursor = 0;
  let popupCursor = 0;
  let visualRngState = 0x91e10da5;
  let lastScoreShown = -1;
  let lastSecondsShown = -1;
  let lastComboShown = -1;
  let lastMultShown = -1;
  let lastKidsShown: boolean | null = null;
  let lastPhaseShown: string | null = null;
  let lastFrameAccentColor = -1;
  let lastFrameAccentAlpha = -1;
  let lastFrameAccentW = -1;
  let disposed = false;

  const nextVisualFloat = (): number => {
    // Simple deterministic xorshift32 for purely visual spark spread
    let x = visualRngState | 0;
    x ^= x << 13;
    x ^= x >>> 17;
    x ^= x << 5;
    visualRngState = x >>> 0;
    return visualRngState / 0x100000000;
  };

  const nextVisualRange = (min: number, max: number): number =>
    min + nextVisualFloat() * (max - min);

  const syncViewportScale = (): void => {
    const screenW = Math.max(1, renderer.app.screen.width);
    const screenH = Math.max(1, renderer.app.screen.height);
    const aspect = screenW / screenH;
    virtualW = VIRTUAL_HEIGHT * aspect;
    const scale = screenH / VIRTUAL_HEIGHT;

    bgRoot.scale.set(scale);
    worldRoot.scale.set(scale);
    hudRoot.scale.set(scale);

    backdrop.width = virtualW;
    backdrop.height = VIRTUAL_HEIGHT;
    wallFrame.position.set(8, 8);
    wallFrame.width = Math.max(64, virtualW - 16);
    wallFrame.height = VIRTUAL_HEIGHT - 16;
  };
  syncViewportScale();
  renderer.app.renderer.on('resize', syncViewportScale);

  const spawnRing = (
    u: number,
    v: number,
    isHit: boolean,
    maxDiamPx: number,
    lifetimeSec: number,
    color: number,
    baseAlpha: number,
  ): void => {
    const item = rings[ringCursor % MAX_RINGS]!;
    ringCursor += 1;
    item.u = u;
    item.v = v;
    item.ageSec = 0;
    item.lifetimeSec = lifetimeSec;
    item.maxDiamPx = maxDiamPx;
    item.color = color;
    item.baseAlpha = baseAlpha;
    item.active = true;
    item.sprite.texture = isHit ? textures.splashRing : textures.missRipple;
    item.sprite.tint = color;
    item.sprite.visible = true;
  };

  const spawnFlash = (
    u: number,
    v: number,
    maxDiamPx: number,
    lifetimeSec: number,
    color: number,
  ): void => {
    const item = flashes[flashCursor % MAX_FLASHES]!;
    flashCursor += 1;
    item.u = u;
    item.v = v;
    item.ageSec = 0;
    item.lifetimeSec = lifetimeSec;
    item.maxDiamPx = maxDiamPx;
    item.color = color;
    item.active = true;
    item.sprite.tint = color;
    item.sprite.visible = true;
  };

  const spawnSparks = (u: number, v: number, count: number, color: number): void => {
    const cx = u * virtualW;
    const cy = v * VIRTUAL_HEIGHT;
    for (let i = 0; i < count; i++) {
      const item = sparks[sparkCursor % MAX_SPARKS]!;
      sparkCursor += 1;
      const angle = i * (TAU / count) + nextVisualRange(-0.22, 0.22);
      const speed = nextVisualRange(170, 360);
      item.x = cx;
      item.y = cy;
      item.vx = Math.cos(angle) * speed;
      item.vy = Math.sin(angle) * speed;
      item.sizePx = nextVisualRange(16, 28);
      item.ageSec = 0;
      item.lifetimeSec = nextVisualRange(0.26, 0.42);
      item.color = color;
      item.active = true;
      item.sprite.tint = color;
      item.sprite.visible = true;
    }
  };

  const spawnScorePopup = (
    u: number,
    v: number,
    points: number,
    multiplier: number,
    isGold: boolean,
    color: number,
  ): void => {
    const item = popups[popupCursor % MAX_POPUPS]!;
    popupCursor += 1;
    item.startX = u * virtualW;
    item.startY = v * VIRTUAL_HEIGHT - 12;
    item.ageSec = 0;
    item.lifetimeSec = isGold ? 0.85 : 0.65;
    item.active = true;

    const prefix = isGold ? 'GOLD +' : '+';
    const multSuffix = multiplier > 1 ? ` x${multiplier}` : '';
    item.text.text = `${prefix}${points}${multSuffix}`;
    item.text.style.fill = isGold ? COLOR_GOLD : lerpRgb(color, COLOR_WHITE, 0.45);
    item.text.position.set(item.startX, item.startY);
    item.text.alpha = 1;
    item.text.visible = true;
  };

  const handleEvent = (event: TargetPopSimEventPayload): void => {
    switch (event.kind) {
      case 'targetHit': {
        const col = colorForKind(event.targetKind);
        const isGold = event.targetKind === 'gold';
        spawnRing(
          event.u,
          event.v,
          true,
          isGold ? 260 : 210,
          isGold ? 0.5 : 0.42,
          col,
          1.0,
        );
        spawnFlash(event.u, event.v, isGold ? 160 : 120, 0.18, col);
        spawnSparks(event.u, event.v, isGold ? 14 : 10, col);
        spawnScorePopup(event.u, event.v, event.points, event.multiplier, isGold, col);
        borderFlashTimer = isGold ? 0.22 : 0.12;
        break;
      }
      case 'wallMiss': {
        spawnRing(event.u, event.v, false, 118, 0.34, COLOR_MISS_BLUE, 0.65);
        break;
      }
      case 'roundStarted':
      case 'roundEnded': {
        borderFlashTimer = 0.22;
        break;
      }
      case 'kidsModeToggled': {
        spawnRing(event.u, event.v, true, 150, 0.34, COLOR_CYAN, 0.9);
        break;
      }
      case 'comboMilestone': {
        borderFlashTimer = 0.18;
        break;
      }
      case 'countdownTick':
      case 'targetSpawned':
      case 'targetExpired':
        break;
    }
  };

  const redrawFrameAccent = (color: number, alpha: number): void => {
    const quantizedAlpha = Math.round(alpha * 50) / 50;
    if (
      color === lastFrameAccentColor &&
      quantizedAlpha === lastFrameAccentAlpha &&
      Math.abs(virtualW - lastFrameAccentW) < 0.5
    ) {
      return;
    }
    lastFrameAccentColor = color;
    lastFrameAccentAlpha = quantizedAlpha;
    lastFrameAccentW = virtualW;

    wallFrameAccent.clear();
    if (quantizedAlpha <= 0.01) {
      return;
    }
    wallFrameAccent
      .roundRect(10, 10, Math.max(60, virtualW - 20), VIRTUAL_HEIGHT - 20, 18)
      .stroke({ color, width: 6, alpha: quantizedAlpha });
  };

  const update = (snap: TargetPopRenderSnapshot, dtSec: number): void => {
    if (disposed) {
      return;
    }

    const dt = dtSec > 0 && dtSec < 0.25 ? dtSec : 1 / SIM_HZ;
    if (!snap.overlayOpen) {
      visualClock += dt;
      if (borderFlashTimer > 0) {
        borderFlashTimer = Math.max(0, borderFlashTimer - dt);
      }
    }

    // ── 1. Reactive Perimeter Frame ─────────────────────────────────────
    const isUrgent = snap.phase === 'Playing' && snap.timeRemainingSec <= 10;
    const isHotCombo = snap.phase === 'Playing' && snap.multiplier >= 3;
    const flashRatio = clampNumber(borderFlashTimer / 0.22, 0, 1);

    let frameColor = COLOR_FRAME_CYAN;
    let frameAlpha = 0.72;
    let accentAlpha = 0;

    if (isUrgent) {
      frameColor = COLOR_FRAME_RED;
      const urgentPulse = 0.5 + 0.5 * Math.sin(visualClock * 9.5);
      frameAlpha = 0.55;
      accentAlpha = 0.55 + urgentPulse * 0.35;
    } else if (isHotCombo) {
      frameColor = COLOR_FRAME_GOLD;
      frameAlpha = 0.65;
      accentAlpha = 0.55;
    }

    if (flashRatio > 0) {
      frameColor = lerpRgb(frameColor, COLOR_WHITE, flashRatio * 0.6);
      accentAlpha = Math.max(accentAlpha, flashRatio * 0.75);
      frameAlpha = Math.min(1, frameAlpha + flashRatio * 0.25);
    }

    wallFrame.tint = isUrgent || isHotCombo ? frameColor : lerpRgb(COLOR_WHITE, COLOR_WHITE, 0);
    wallFrame.alpha = frameAlpha;
    redrawFrameAccent(frameColor, accentAlpha);

    // ── 2. Active Targets ───────────────────────────────────────────────
    const isPlaying = snap.phase === 'Playing';
    const seenSlots = new Uint8Array(MAX_TARGET_SLOTS);

    if (isPlaying) {
      for (let i = 0; i < snap.targets.length; i++) {
        const t = snap.targets[i]!;
        const slot = t.slotIndex;
        if (slot < 0 || slot >= MAX_TARGET_SLOTS) {
          continue;
        }
        seenSlots[slot] = 1;
        const sp = targetSprites[slot]!;

        if (targetLastKinds[slot] !== t.kind) {
          targetLastKinds[slot] = t.kind;
          sp.texture = targetTextureForKind(textures, t.kind);
        }

        const ageSec = t.ageSteps / SIM_HZ;
        const lifeSec = Math.max(0.25, t.lifetimeSteps / SIM_HZ);
        const remSec = Math.max(0, lifeSec - ageSec);

        const popT = clampNumber(ageSec / 0.18, 0, 1);
        const invPop = 1 - popT;
        const spawnScale = 0.25 + 0.75 * (1 - invPop * invPop * invPop);
        const pulseAmp = t.kind === 'gold' ? 0.065 : 0.035;
        const pulse = 1 + pulseAmp * Math.sin(visualClock * 5.2 + slot * 1.1);
        const expireFade = remSec < 0.85 ? 0.45 + 0.55 * (remSec / 0.85) : 1;

        const diam = computeVisualTargetDiameterPx(
          t.radiusU,
          virtualW,
          VIRTUAL_HEIGHT,
          spawnScale * pulse,
        );
        sp.position.set(t.u * virtualW, t.v * VIRTUAL_HEIGHT);
        sp.width = diam;
        sp.height = diam;
        sp.alpha = expireFade;
        sp.visible = true;
      }
    }

    for (let s = 0; s < MAX_TARGET_SLOTS; s++) {
      if (seenSlots[s] === 0) {
        targetSprites[s]!.visible = false;
      }
    }

    // ── 3. Step & Render Impact Effects ─────────────────────────────────
    const effectDt = snap.overlayOpen ? 0 : dt;

    for (let i = 0; i < MAX_RINGS; i++) {
      const r = rings[i]!;
      if (!r.active) {
        continue;
      }
      r.ageSec += effectDt;
      if (r.ageSec >= r.lifetimeSec) {
        r.active = false;
        r.sprite.visible = false;
        continue;
      }
      const t = clampNumber(r.ageSec / r.lifetimeSec, 0, 1);
      const inv = 1 - t;
      const ease = 1 - inv * inv * inv; // OutCubic
      const diam = 32 + (r.maxDiamPx - 32) * ease;
      r.sprite.position.set(r.u * virtualW, r.v * VIRTUAL_HEIGHT);
      r.sprite.width = diam;
      r.sprite.height = diam;
      r.sprite.alpha = r.baseAlpha * inv;
      r.sprite.visible = true;
    }

    for (let i = 0; i < MAX_FLASHES; i++) {
      const f = flashes[i]!;
      if (!f.active) {
        continue;
      }
      f.ageSec += effectDt;
      if (f.ageSec >= f.lifetimeSec) {
        f.active = false;
        f.sprite.visible = false;
        continue;
      }
      const t = clampNumber(f.ageSec / f.lifetimeSec, 0, 1);
      const inv = 1 - t;
      const diam = f.maxDiamPx * (0.55 + 0.65 * t);
      f.sprite.position.set(f.u * virtualW, f.v * VIRTUAL_HEIGHT);
      f.sprite.width = diam;
      f.sprite.height = diam;
      f.sprite.alpha = 0.92 * inv * inv;
      f.sprite.visible = true;
    }

    const drag = clampNumber(1 - effectDt * 4.5, 0, 1);
    for (let i = 0; i < MAX_SPARKS; i++) {
      const sp = sparks[i]!;
      if (!sp.active) {
        continue;
      }
      sp.ageSec += effectDt;
      if (sp.ageSec >= sp.lifetimeSec) {
        sp.active = false;
        sp.sprite.visible = false;
        continue;
      }
      sp.x += sp.vx * effectDt;
      sp.y += sp.vy * effectDt;
      sp.vx *= drag;
      // Gravity pulls downward in PixiJS Y-down screen space
      sp.vy = (sp.vy + 280 * effectDt) * drag;

      const inv = 1 - clampNumber(sp.ageSec / sp.lifetimeSec, 0, 1);
      const sz = sp.sizePx * (0.35 + 0.65 * inv);
      sp.sprite.position.set(sp.x, sp.y);
      sp.sprite.width = sz;
      sp.sprite.height = sz;
      sp.sprite.alpha = inv;
      sp.sprite.visible = true;
    }

    for (let i = 0; i < MAX_POPUPS; i++) {
      const p = popups[i]!;
      if (!p.active) {
        continue;
      }
      p.ageSec += effectDt;
      if (p.ageSec >= p.lifetimeSec) {
        p.active = false;
        p.text.visible = false;
        continue;
      }
      const t = clampNumber(p.ageSec / p.lifetimeSec, 0, 1);
      const inv = 1 - t;
      const rise = 62 * (1 - inv * inv * inv);
      p.text.position.set(p.startX, p.startY - rise);
      p.text.alpha = inv;
      p.text.visible = true;
    }

    // ── 4. Sync Playing HUD, Title Screen & RoundOver Screen ────────────
    const isTitle = snap.phase === 'Title';
    const isOver = snap.phase === 'RoundOver';
    const cx = virtualW * 0.5;

    playingHudGroup.visible = isPlaying;
    if (isPlaying) {
      const hudY = 44;
      const pillW = Math.min(620, virtualW - 220);
      const pillH = 66;
      hudPill.position.set(cx - pillW * 0.5, hudY - pillH * 0.5);
      hudPill.width = pillW;
      hudPill.height = pillH;

      const sideInset = Math.min(278, pillW * 0.44);
      hudScoreText.position.set(cx - sideInset, hudY);
      hudTimerText.position.set(cx, hudY);
      hudStar.position.set(cx + sideInset * 0.46, hudY);
      hudComboText.position.set(cx + sideInset, hudY);

      hudStar.visible = snap.combo >= 2;
      if (hudStar.visible) {
        const starPulse = 1 + 0.08 * Math.sin(visualClock * 6.0);
        hudStar.width = 32 * starPulse;
        hudStar.height = 32 * starPulse;
      }

      if (snap.score !== lastScoreShown) {
        hudScoreText.text = `SCORE ${snap.score}`;
        lastScoreShown = snap.score;
      }

      const secs = Math.max(0, Math.ceil(snap.timeRemainingSec));
      if (secs !== lastSecondsShown) {
        hudTimerText.text = `${secs}s`;
        hudTimerText.style.fill = secs <= 10 ? COLOR_CORAL : COLOR_CYAN;
        lastSecondsShown = secs;
      }

      if (snap.combo !== lastComboShown || snap.multiplier !== lastMultShown) {
        hudComboText.text =
          snap.combo > 0 ? `x${snap.multiplier} (${snap.combo})` : `x${snap.multiplier}`;
        hudComboText.style.fill = snap.multiplier >= 3 ? COLOR_GOLD : COLOR_CYAN;
        lastComboShown = snap.combo;
        lastMultShown = snap.multiplier;
      }
    }

    titleGroup.visible = isTitle;
    if (isTitle) {
      const cardW = Math.min(720, virtualW - 96);
      const cardH = 176;
      const cardY = VIRTUAL_HEIGHT * 0.27;
      titleCard.position.set(cx - cardW * 0.5, cardY - cardH * 0.5);
      titleCard.width = cardW;
      titleCard.height = cardH;
      titleHeader.position.set(cx, cardY - 26);
      titleSub.position.set(cx, cardY + 38);

      const btnPulse = 1 + 0.025 * Math.sin(visualClock * 3.8);
      const playX = PLAY_BTN.u * virtualW;
      const playY = PLAY_BTN.v * VIRTUAL_HEIGHT;
      const playSize = computeWallButtonSizePx(PLAY_BTN, virtualW, VIRTUAL_HEIGHT, 440, 136);
      const pw = playSize.width * btnPulse;
      const ph = playSize.height * btnPulse;
      playBtnBg.position.set(playX - pw * 0.5, playY - ph * 0.5);
      playBtnBg.width = pw;
      playBtnBg.height = ph;
      playBtnLabel.position.set(playX, playY);

      const kidsX = KIDS_BTN.u * virtualW;
      const kidsY = KIDS_BTN.v * VIRTUAL_HEIGHT;
      const kidsSize = computeWallButtonSizePx(KIDS_BTN, virtualW, VIRTUAL_HEIGHT, 420, 92);
      kidsBtnBg.position.set(kidsX - kidsSize.width * 0.5, kidsY - kidsSize.height * 0.5);
      kidsBtnBg.width = kidsSize.width;
      kidsBtnBg.height = kidsSize.height;
      kidsBtnLabel.position.set(kidsX, kidsY);

      if (snap.effectiveKidsMode !== lastKidsShown) {
        kidsBtnLabel.text = snap.effectiveKidsMode
          ? 'KIDS MODE: ON (LOWER 75%)'
          : 'KIDS MODE: OFF';
        kidsBtnLabel.style.fill = snap.effectiveKidsMode ? COLOR_GOLD : COLOR_WHITE;
        kidsBtnBg.tint = snap.effectiveKidsMode ? 0xffe484 : COLOR_WHITE;
        lastKidsShown = snap.effectiveKidsMode;
      }
    }

    overGroup.visible = isOver;
    if (isOver) {
      const cardW = Math.min(720, virtualW - 96);
      const cardH = 280;
      const cardY = VIRTUAL_HEIGHT * 0.37;
      overCard.position.set(cx - cardW * 0.5, cardY - cardH * 0.5);
      overCard.width = cardW;
      overCard.height = cardH;
      overTitle.position.set(cx, cardY - 76);
      overStatsPrimary.position.set(cx, cardY + 2);
      overStatsSecondary.position.set(cx, cardY + 64);

      const repPulse = 1 + 0.025 * Math.sin(visualClock * 3.8);
      const repX = REPLAY_BTN.u * virtualW;
      const repY = REPLAY_BTN.v * VIRTUAL_HEIGHT;
      const repSize = computeWallButtonSizePx(REPLAY_BTN, virtualW, VIRTUAL_HEIGHT, 450, 136);
      const rw = repSize.width * repPulse;
      const rh = repSize.height * repPulse;
      replayBtnBg.position.set(repX - rw * 0.5, repY - rh * 0.5);
      replayBtnBg.width = rw;
      replayBtnBg.height = rh;
      replayBtnLabel.position.set(repX, repY);

      if (lastPhaseShown !== 'RoundOver') {
        const totalThrows = snap.hits + snap.misses;
        const accPct = totalThrows > 0 ? Math.round((snap.hits * 100) / totalThrows) : 0;
        overStatsPrimary.text = `SCORE ${snap.score}   |   BEST ${snap.bestScore}`;
        overStatsSecondary.text = `HITS ${snap.hits}   |   ACC ${accPct}%   |   MAX COMBO ${snap.bestCombo}`;
      }
    }

    lastPhaseShown = snap.phase;
  };

  const renderFrame = (): void => {
    if (!disposed) {
      renderer.renderFrame();
    }
  };

  const dispose = (): void => {
    if (disposed) {
      return;
    }
    disposed = true;
    renderer.app.renderer.off('resize', syncViewportScale);
    renderer.dispose();
  };

  return {
    renderer,
    canvas: renderer.app.canvas,
    handleEvent,
    update,
    renderFrame,
    dispose,
  };
}
