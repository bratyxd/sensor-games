/**
 * Pure deterministic WallPulse simulation systems.
 * 100% headless-safe: ZERO DOM, PixiJS, Web Audio, or Electron runtime imports.
 */
import { createIdleWallSnapshot, type WallPointSource } from 'brought/wall';
import {
  ALIGN_TARGET_INSET,
  MIN_TWO_POINT_SPAN_MM,
  MOUNT_BOTTOM,
  MOUNT_LEFT,
  MOUNT_RIGHT,
  MOUNT_TOP,
  clamp01,
  defaultCalibration,
  defaultCalibrationForMount,
  ensureOrthonormalCalibration,
  getAlignTarget1,
  getAlignTarget2,
  isSideMount,
  nudgeCalibrationOffset,
  nudgeCalibrationScale,
  nudgeCalibrationTilt,
  sanitizeMountSide,
  setCalibrationMountSide,
  solveCalibrationFromTwoPoints,
  unprojectWallToSensor,
  type MountSide,
  type WallCalibration,
} from './calibration.ts';
import type {
  AlignStep,
  LidarBridgeCommand,
  LidarBridgeEvent,
  SensorHubHostState,
  WallPulseDiagnostics,
  WireWallCalibration,
} from './protocol.ts';
import {
  BG_NO_REV_TIMEOUT_SEC,
  BG_STEP_BACK_DURATION_SEC,
  FEEDBACK_BANNER_DURATION_SEC,
  FINE_TUNE_MOVE_STEP_MM,
  FINE_TUNE_SCALE_FACTOR,
  FINE_TUNE_TILT_STEP_DEG,
  MENU_REPEAT_DELAY_SEC,
  MENU_REPEAT_RATE_SEC,
  MENU_ROW_COUNT,
  RIPPLE_LIFETIME_SEC,
  RIPPLE_POOL_CAPACITY,
  WALLPULSE_VERSION,
  type HitSourceKind,
  type RippleColorKind,
  type SimEvent,
  type StatusBannerKind,
  type WallPulseInputFrame,
  type WallPulseKey,
  type WallPulseState,
} from './state.ts';

export interface CreateWallPulseOptions {
  readonly embeddedInHub?: boolean;
  readonly mountSide?: MountSide;
  readonly mouseTestEnabled?: boolean;
  readonly soundEnabled?: boolean;
  readonly debugOverlay?: boolean;
}

const EMPTY_KEY_SET: ReadonlySet<WallPulseKey> = new Set();

export function createEmptyInputFrame(
  viewportWidth = 1280,
  viewportHeight = 720,
): WallPulseInputFrame {
  return {
    wall: createIdleWallSnapshot(),
    keysPressed: EMPTY_KEY_SET,
    keysDown: EMPTY_KEY_SET,
    uiActions: [],
    viewportWidth,
    viewportHeight,
  };
}

export function createWallPulseState(options: CreateWallPulseOptions = {}): WallPulseState {
  const initialMount = sanitizeMountSide(options.mountSide ?? MOUNT_TOP);
  const initialCal =
    initialMount === MOUNT_TOP
      ? defaultCalibration('AUTO')
      : defaultCalibrationForMount(initialMount, 16 / 9, 'AUTO', false);

  return {
    tick: 0,
    elapsedSec: 0,
    totalHits: 0,
    hitsMouse: 0,
    hitsLidar: 0,
    hitsTuio: 0,
    lastHitU: 0.5,
    lastHitV: 0.5,
    lastHitSource: 'mouse',
    hasLastHit: false,

    ripples: [],
    nextRippleId: 1,

    calibration: initialCal,
    alignBackupCalibration: initialCal,
    bgCapturedBackup: false,
    alignStep: 'none',
    alignMountCursor: initialMount,
    alignHoverMount: null,
    wantCursorVisible: false,
    alignBgStartedCapture: false,
    alignPoint1SxMm: 0,
    alignPoint1SyMm: 0,
    alignPoint2SxMm: 0,
    alignPoint2SyMm: 0,
    hasAlignPoint1: false,
    alignLockProgress: 0,

    standaloneBgActive: false,
    bgCountdownSec: 0,
    bgNoRevTimerSec: 0,
    bgLastObservedProgress: 0,

    statusBannerKind: 'none',
    statusBannerTimerSec: 0,

    menuOpen: false,
    menuCursor: 0,
    hostOverlayOpen: false,

    navRepeatTimerV: 0,
    navRepeatTimerH: 0,
    fineTuneScaleRepeatTimer: 0,
    fineTuneTiltRepeatTimer: 0,

    mouseTestEnabled: options.mouseTestEnabled ?? true,
    debugOverlay: options.debugOverlay ?? false,
    soundEnabled: options.soundEnabled ?? true,
    masterVolume: 1,

    lidarBridgePresent: false,
    lidarConnected: false,
    lidarPort: 'AUTO',
    lidarResolvedPort: null,
    lidarScanHz: 0,
    lidarBgCaptured: false,
    lidarBgCapturing: false,
    lidarBgProgress: 0,
    lidarLastMessage: 'Offline test mode',
    availablePorts: ['AUTO'],
    selectedPortIndex: 0,
    debugDots: [],
    lastDebugDotsRequested: false,

    tuioEnabled: true,
    tuioConnected: false,
    tuioPort: 3333,
    tuioPackets: 0,
    tuioActiveCursors: 0,
    tuioRecentActivityTimerSec: 0,

    embeddedInHub: options.embeddedInHub ?? false,
    quitRequested: false,
    returnToHubRequested: false,

    events: [],
  };
}

function emit(s: WallPulseState, ev: SimEvent): void {
  s.events.push(ev);
}

function emitLidarCmd(s: WallPulseState, payload: LidarBridgeCommand): void {
  emit(s, { kind: 'lidar_cmd', payload });
}

function isChooseMountStep(step: AlignStep): boolean {
  return step === 'choose_mount';
}

function setCursorVisibility(s: WallPulseState, visible: boolean): void {
  if (s.wantCursorVisible !== visible) {
    s.wantCursorVisible = visible;
    emit(s, { kind: 'cursor_visibility', visible });
  }
}

function syncDebugDotsDemand(s: WallPulseState): void {
  const wantDots =
    s.debugOverlay ||
    s.alignStep === 'touch1' ||
    s.alignStep === 'touch2' ||
    s.alignStep === 'fine_tune';
  if (wantDots !== s.lastDebugDotsRequested) {
    s.lastDebugDotsRequested = wantDots;
    emitLidarCmd(s, { cmd: 'set_debug_dots', enabled: wantDots });
    if (!wantDots) {
      s.debugDots = [];
    }
  }
}

function computeAspect(viewportWidth: number, viewportHeight: number): number {
  const w = viewportWidth > 1 && Number.isFinite(viewportWidth) ? viewportWidth : 1280;
  const h = viewportHeight > 1 && Number.isFinite(viewportHeight) ? viewportHeight : 720;
  const raw = w / h;
  if (raw < 0.5) return 0.5;
  if (raw > 3.0) return 3.0;
  return raw;
}

export function mapWallPointSourceToHitSource(source: WallPointSource): HitSourceKind {
  if (source === 'tuio') return 'tuio';
  if (source === 'lidar') return 'lidar';
  return 'mouse';
}

export function mapHitSourceToRippleColor(source: HitSourceKind): RippleColorKind {
  if (source === 'tuio') return 'tuio';
  if (source === 'lidar') return 'lidar';
  return 'mouse';
}

function spawnRipple(
  s: WallPulseState,
  u: number,
  v: number,
  colorKind: RippleColorKind,
  lifetimeMul = 1.0,
): void {
  if (s.ripples.length >= RIPPLE_POOL_CAPACITY) {
    let oldestIdx = 0;
    let oldestAge = -1;
    for (let i = 0; i < s.ripples.length; i++) {
      if (s.ripples[i].ageSec > oldestAge) {
        oldestAge = s.ripples[i].ageSec;
        oldestIdx = i;
      }
    }
    s.ripples.splice(oldestIdx, 1);
  }

  s.ripples.push({
    id: s.nextRippleId++,
    u: clamp01(u),
    v: clamp01(v),
    ageSec: 0,
    lifetimeSec: Math.max(0.15, RIPPLE_LIFETIME_SEC * lifetimeMul),
    colorKind,
  });
}

function stepRipples(s: WallPulseState, dtSec: number): void {
  let writeIdx = 0;
  for (let i = 0; i < s.ripples.length; i++) {
    const r = s.ripples[i];
    r.ageSec += dtSec;
    if (r.ageSec < r.lifetimeSec) {
      s.ripples[writeIdx++] = r;
    }
  }
  s.ripples.length = writeIdx;
}

export function applyWallHit(
  s: WallPulseState,
  u: number,
  v: number,
  source: HitSourceKind,
): void {
  const nu = clamp01(u);
  const nv = clamp01(v);

  s.totalHits += 1;
  if (source === 'lidar') s.hitsLidar += 1;
  else if (source === 'tuio') s.hitsTuio += 1;
  else s.hitsMouse += 1;

  s.lastHitU = nu;
  s.lastHitV = nv;
  s.lastHitSource = source;
  s.hasLastHit = true;

  spawnRipple(s, nu, nv, mapHitSourceToRippleColor(source), 1.0);
  emit(s, { kind: 'wall_hit', u: nu, v: nv, source });
}

function processCanvasWallHits(s: WallPulseState, input: WallPulseInputFrame): void {
  for (const pt of input.wall.pressed) {
    const isPointerLike = pt.source === 'pointer' || pt.source === 'touch';
    if (isPointerLike && !s.mouseTestEnabled) {
      continue;
    }
    const hitSource = mapWallPointSourceToHitSource(pt.source);
    applyWallHit(s, pt.x, pt.y, hitSource);
  }
}

function fromWireCalibration(
  wire: WireWallCalibration,
  fallbackComPort: string,
  fallbackBgCaptured: boolean,
): WallCalibration {
  return ensureOrthonormalCalibration({
    schemaVersion: 1,
    mountSide: sanitizeMountSide(wire.mountSide),
    centerXMm: wire.centerXMm,
    centerYMm: wire.centerYMm,
    rightX: wire.rightX,
    rightY: wire.rightY,
    downX: wire.downX,
    downY: wire.downY,
    wallWidthMm: wire.wallWidthMm,
    wallHeightMm: wire.wallHeightMm,
    comPort: wire.comPort ?? fallbackComPort,
    bgCaptured: wire.bgCaptured ?? fallbackBgCaptured,
  });
}

function syncSelectedPortIndex(s: WallPulseState): void {
  const idx = s.availablePorts.findIndex(
    (p) => p.toUpperCase() === s.lidarPort.toUpperCase(),
  );
  s.selectedPortIndex = idx >= 0 ? idx : 0;
}

export function beginAlignmentWizard(s: WallPulseState, screenAspect: number): void {
  s.menuOpen = false;
  s.standaloneBgActive = false;
  s.statusBannerKind = 'none';
  s.statusBannerTimerSec = 0;

  if (s.alignStep === 'none') {
    s.alignBackupCalibration = s.calibration;
    s.bgCapturedBackup = s.lidarBgCaptured;
  }

  s.alignStep = 'choose_mount';
  s.alignMountCursor = sanitizeMountSide(s.calibration.mountSide);
  s.alignHoverMount = null;
  s.alignBgStartedCapture = false;
  s.alignPoint1SxMm = 0;
  s.alignPoint1SyMm = 0;
  s.alignPoint2SxMm = 0;
  s.alignPoint2SyMm = 0;
  s.hasAlignPoint1 = false;
  s.alignLockProgress = 0;
  s.navRepeatTimerV = 0;
  s.navRepeatTimerH = 0;
  s.fineTuneScaleRepeatTimer = 0;
  s.fineTuneTiltRepeatTimer = 0;
  s.bgCountdownSec = 0;
  s.bgNoRevTimerSec = 0;
  s.bgLastObservedProgress = 0;
  s.lidarBgCapturing = false;

  setCursorVisibility(s, true);
  emitLidarCmd(s, { cmd: 'align_begin', aspect: screenAspect });
  emit(s, { kind: 'align_step_changed', step: 'choose_mount' });
  syncDebugDotsDemand(s);
}

export function cancelAlignmentWizard(s: WallPulseState): void {
  if (s.alignStep === 'none') {
    return;
  }

  s.calibration = s.alignBackupCalibration;
  s.lidarBgCaptured = s.bgCapturedBackup;
  s.lidarBgCapturing = false;
  s.alignStep = 'none';
  s.alignHoverMount = null;
  s.alignBgStartedCapture = false;
  s.hasAlignPoint1 = false;
  s.alignLockProgress = 0;
  s.bgCountdownSec = 0;
  s.bgNoRevTimerSec = 0;

  setCursorVisibility(s, false);
  emitLidarCmd(s, { cmd: 'align_cancel' });
  emit(s, { kind: 'align_cancelled' });
  syncDebugDotsDemand(s);
}

function confirmMountChoice(
  s: WallPulseState,
  chosenSide: MountSide,
  screenAspect: number,
): void {
  const side = sanitizeMountSide(chosenSide);
  s.alignMountCursor = side;
  s.alignHoverMount = null;
  setCursorVisibility(s, false);

  const switchingFamily = isSideMount(side) !== isSideMount(s.calibration.mountSide);
  const offlineSideChange = !s.lidarConnected && side !== s.calibration.mountSide;
  const orientDot = isSideMount(side)
    ? s.calibration.centerXMm * s.calibration.rightX + s.calibration.centerYMm * s.calibration.rightY
    : s.calibration.centerXMm * s.calibration.downX + s.calibration.centerYMm * s.calibration.downY;
  const degenerateOrient = Math.abs(orientDot) < 50;

  if (switchingFamily || offlineSideChange || degenerateOrient) {
    s.calibration = defaultCalibrationForMount(
      side,
      screenAspect,
      s.lidarPort,
      s.lidarBgCaptured,
    );
  } else {
    s.calibration = setCalibrationMountSide(s.calibration, side);
  }

  s.alignStep = 'bg_capture';
  s.bgNoRevTimerSec = 0;
  s.bgLastObservedProgress = 0;
  s.lidarBgCapturing = false;
  s.alignBgStartedCapture = false;
  s.bgCountdownSec = s.lidarConnected ? BG_STEP_BACK_DURATION_SEC : 0;

  emitLidarCmd(s, { cmd: 'align_choose_mount', mountSide: side, aspect: screenAspect });
  emit(s, { kind: 'align_step_changed', step: 'bg_capture' });
  syncDebugDotsDemand(s);
}

function advanceToTouchPoint1(s: WallPulseState, sendSkipBgCmd: boolean): void {
  s.alignStep = 'touch1';
  s.alignPoint1SxMm = 0;
  s.alignPoint1SyMm = 0;
  s.alignPoint2SxMm = 0;
  s.alignPoint2SyMm = 0;
  s.hasAlignPoint1 = false;
  s.alignLockProgress = 0;
  s.lidarBgCapturing = false;
  s.alignBgStartedCapture = false;
  s.bgCountdownSec = 0;

  setCursorVisibility(s, false);
  if (sendSkipBgCmd) {
    emitLidarCmd(s, { cmd: 'align_skip_bg' });
  }
  emit(s, { kind: 'align_step_changed', step: 'touch1' });
  syncDebugDotsDemand(s);
}

function lockPoint1Local(
  s: WallPulseState,
  u: number,
  v: number,
  screenAspect: number,
  sendOfflineClick: boolean,
): void {
  const sensorPt = unprojectWallToSensor(s.calibration, u, v);
  s.alignPoint1SxMm = sensorPt.sxMm;
  s.alignPoint1SyMm = sensorPt.syMm;
  s.hasAlignPoint1 = true;
  s.alignLockProgress = 0;
  s.alignStep = 'touch2';

  const t1 = getAlignTarget1(s.calibration.mountSide);
  spawnRipple(s, t1.u, t1.v, 'align', 0.9);
  if (sendOfflineClick) {
    emitLidarCmd(s, { cmd: 'align_offline_click', u, v, aspect: screenAspect });
  }
  emit(s, { kind: 'align_point_locked', u: t1.u, v: t1.v, pointIndex: 1 });
  emit(s, { kind: 'align_step_changed', step: 'touch2' });
  syncDebugDotsDemand(s);
}

function lockPoint2AndSolveLocal(
  s: WallPulseState,
  u: number,
  v: number,
  screenAspect: number,
  sendOfflineClick: boolean,
): boolean {
  const sensorPt = unprojectWallToSensor(s.calibration, u, v);
  const d1x = sensorPt.sxMm - s.alignPoint1SxMm;
  const d1y = sensorPt.syMm - s.alignPoint1SyMm;
  const minSpanSq = MIN_TWO_POINT_SPAN_MM * MIN_TWO_POINT_SPAN_MM;
  if (s.hasAlignPoint1 && d1x * d1x + d1y * d1y < minSpanSq) {
    return false;
  }

  s.alignPoint2SxMm = sensorPt.sxMm;
  s.alignPoint2SyMm = sensorPt.syMm;
  s.alignLockProgress = 0;

  s.calibration = solveCalibrationFromTwoPoints(
    s.alignPoint1SxMm,
    s.alignPoint1SyMm,
    s.alignPoint2SxMm,
    s.alignPoint2SyMm,
    s.calibration.mountSide,
    screenAspect,
    s.lidarPort,
    s.lidarBgCaptured,
    ALIGN_TARGET_INSET,
  );
  s.alignStep = 'fine_tune';

  const t2 = getAlignTarget2(s.calibration.mountSide);
  spawnRipple(s, t2.u, t2.v, 'align', 1.0);
  if (sendOfflineClick) {
    emitLidarCmd(s, { cmd: 'align_offline_click', u, v, aspect: screenAspect });
  }
  emit(s, { kind: 'align_point_locked', u: t2.u, v: t2.v, pointIndex: 2 });
  emit(s, {
    kind: 'align_solved',
    widthMm: Math.round(s.calibration.wallWidthMm),
    heightMm: Math.round(s.calibration.wallHeightMm),
  });
  emit(s, { kind: 'align_step_changed', step: 'fine_tune' });
  syncDebugDotsDemand(s);
  return true;
}

function saveAlignment(s: WallPulseState): void {
  s.calibration = ensureOrthonormalCalibration(s.calibration);
  s.alignBackupCalibration = s.calibration;
  s.bgCapturedBackup = s.lidarBgCaptured;
  s.alignStep = 'none';
  s.hasAlignPoint1 = false;
  s.alignLockProgress = 0;
  s.statusBannerKind = 'align_saved';
  s.statusBannerTimerSec = FEEDBACK_BANNER_DURATION_SEC;

  setCursorVisibility(s, false);
  emitLidarCmd(s, { cmd: 'align_save' });
  emit(s, {
    kind: 'align_saved',
    widthMm: Math.round(s.calibration.wallWidthMm),
    heightMm: Math.round(s.calibration.wallHeightMm),
    mountSide: s.calibration.mountSide,
  });
  syncDebugDotsDemand(s);
}

export function beginStandaloneBackgroundCapture(s: WallPulseState): boolean {
  if (!s.lidarConnected) {
    s.statusBannerKind = 'no_lidar';
    s.statusBannerTimerSec = FEEDBACK_BANNER_DURATION_SEC;
    emit(s, { kind: 'bg_capture_failed', reason: 'no_lidar' });
    return false;
  }

  s.menuOpen = false;
  s.bgCapturedBackup = s.lidarBgCaptured;
  s.lidarBgCapturing = false;
  s.standaloneBgActive = true;
  s.bgCountdownSec = BG_STEP_BACK_DURATION_SEC;
  s.bgNoRevTimerSec = 0;
  s.bgLastObservedProgress = 0;
  s.statusBannerKind = 'none';
  s.statusBannerTimerSec = 0;
  emit(s, { kind: 'menu_toggle', open: false });
  return true;
}

export function cancelStandaloneBackgroundCapture(
  s: WallPulseState,
  bannerKind: StatusBannerKind,
): void {
  if (!s.standaloneBgActive) {
    return;
  }

  s.lidarBgCaptured = s.bgCapturedBackup;
  s.lidarBgCapturing = false;
  s.standaloneBgActive = false;
  s.bgCountdownSec = 0;
  s.bgNoRevTimerSec = 0;
  s.statusBannerKind = bannerKind;
  s.statusBannerTimerSec = FEEDBACK_BANNER_DURATION_SEC;

  emitLidarCmd(s, { cmd: 'cancel_bg_capture' });
  if (bannerKind === 'bg_timeout') {
    emit(s, { kind: 'bg_capture_failed', reason: 'bg_timeout' });
  } else {
    emit(s, { kind: 'bg_capture_cancelled' });
  }
}

function pollAxisRepeat(
  negPressed: boolean,
  posPressed: boolean,
  negDown: boolean,
  posDown: boolean,
  timer: number,
  dtSec: number,
): { readonly dir: number; readonly nextTimer: number } {
  if (negPressed) {
    return { dir: -1, nextTimer: MENU_REPEAT_DELAY_SEC };
  }
  if (posPressed) {
    return { dir: 1, nextTimer: MENU_REPEAT_DELAY_SEC };
  }
  if (negDown || posDown) {
    const next = timer - dtSec;
    if (next <= 0) {
      return { dir: negDown ? -1 : 1, nextTimer: MENU_REPEAT_RATE_SEC };
    }
    return { dir: 0, nextTimer: next };
  }
  return { dir: 0, nextTimer: 0 };
}

function setMountCursor(s: WallPulseState, side: MountSide): void {
  const sanitized = sanitizeMountSide(side);
  if (s.alignMountCursor !== sanitized) {
    s.alignMountCursor = sanitized;
    emit(s, { kind: 'menu_move', cursor: sanitized });
  }
}

function getFirstPointerPress(input: WallPulseInputFrame): { readonly x: number; readonly y: number } | null {
  for (const pt of input.wall.pressed) {
    if (pt.source === 'pointer' || pt.source === 'touch') {
      return { x: pt.x, y: pt.y };
    }
  }
  return null;
}

function processAlignmentWizard(
  s: WallPulseState,
  input: WallPulseInputFrame,
  screenAspect: number,
  dtSec: number,
): void {
  const { keysPressed, keysDown, uiActions } = input;

  for (const act of uiActions) {
    if (act.kind === 'align_cancel' || act.kind === 'cancel_or_menu') {
      cancelAlignmentWizard(s);
      return;
    }
    if (act.kind === 'mount_hover' && s.alignStep === 'choose_mount') {
      s.alignHoverMount = act.mountSide;
    }
  }

  if (keysPressed.has('Escape')) {
    cancelAlignmentWizard(s);
    return;
  }

  const confirm = keysPressed.has('Enter') || keysPressed.has('Space');

  switch (s.alignStep) {
    case 'choose_mount': {
      if (keysPressed.has('Backspace')) {
        cancelAlignmentWizard(s);
        return;
      }

      for (const act of uiActions) {
        if (act.kind === 'mount_click') {
          confirmMountChoice(s, act.mountSide, screenAspect);
          return;
        }
      }

      if (keysPressed.has('Digit1') || keysPressed.has('KeyT')) {
        confirmMountChoice(s, MOUNT_TOP, screenAspect);
        return;
      }
      if (keysPressed.has('Digit2') || keysPressed.has('KeyB')) {
        confirmMountChoice(s, MOUNT_BOTTOM, screenAspect);
        return;
      }
      if (keysPressed.has('Digit3') || keysPressed.has('KeyL')) {
        confirmMountChoice(s, MOUNT_LEFT, screenAspect);
        return;
      }
      if (keysPressed.has('Digit4') || keysPressed.has('KeyR')) {
        confirmMountChoice(s, MOUNT_RIGHT, screenAspect);
        return;
      }

      if (keysPressed.has('ArrowUp') || keysPressed.has('KeyW')) {
        setMountCursor(s, MOUNT_TOP);
      } else if (keysPressed.has('ArrowDown') || keysPressed.has('KeyS')) {
        setMountCursor(s, MOUNT_BOTTOM);
      } else if (keysPressed.has('ArrowLeft') || keysPressed.has('KeyA')) {
        setMountCursor(s, MOUNT_LEFT);
      } else if (keysPressed.has('ArrowRight') || keysPressed.has('KeyD')) {
        setMountCursor(s, MOUNT_RIGHT);
      }

      if (confirm) {
        confirmMountChoice(s, s.alignMountCursor, screenAspect);
      }
      return;
    }

    case 'bg_capture': {
      const goBack =
        keysPressed.has('Backspace') ||
        uiActions.some((a) => a.kind === 'bg_back');
      if (goBack) {
        s.lidarBgCaptured = s.bgCapturedBackup;
        s.lidarBgCapturing = false;
        s.alignStep = 'choose_mount';
        s.alignHoverMount = null;
        s.bgCountdownSec = 0;
        s.alignBgStartedCapture = false;
        setCursorVisibility(s, true);
        emitLidarCmd(s, { cmd: 'align_begin', aspect: screenAspect });
        emit(s, { kind: 'align_step_changed', step: 'choose_mount' });
        syncDebugDotsDemand(s);
        return;
      }

      const startNowClick = uiActions.some((a) => a.kind === 'bg_start_now');
      const skipClick = uiActions.some((a) => a.kind === 'bg_skip');
      const offlineClick = uiActions.some((a) => a.kind === 'bg_offline_continue');

      // Live LiDAR 3s step-back countdown
      if (s.bgCountdownSec > 0) {
        if (confirm || startNowClick) {
          s.bgCountdownSec = 0;
        } else {
          s.bgCountdownSec -= dtSec;
        }

        if (s.bgCountdownSec <= 0) {
          s.bgCountdownSec = 0;
          s.alignBgStartedCapture = true;
          s.lidarBgCapturing = true;
          s.lidarBgProgress = 0;
          s.bgNoRevTimerSec = 0;
          s.bgLastObservedProgress = 0;
          emitLidarCmd(s, { cmd: 'align_start_bg' });
          emit(s, { kind: 'bg_capture_start' });
        }
        return;
      }

      // Live LiDAR actively recording 20-rev baseline
      if (s.alignBgStartedCapture) {
        if (!s.lidarBgCapturing || confirm || skipClick) {
          s.lidarBgCapturing = false;
          advanceToTouchPoint1(s, confirm || skipClick);
        }
        return;
      }

      // Offline test mode: if LiDAR just came online, kick off 3s countdown
      if (s.lidarConnected) {
        s.bgCountdownSec = BG_STEP_BACK_DURATION_SEC;
        return;
      }

      const pointerPress = s.mouseTestEnabled ? getFirstPointerPress(input) : null;
      if (confirm || offlineClick || pointerPress !== null) {
        advanceToTouchPoint1(s, true);
      }
      return;
    }

    case 'touch1': {
      const retry =
        keysPressed.has('KeyR') ||
        keysPressed.has('Backspace') ||
        uiActions.some((a) => a.kind === 'align_retry_pt1');
      if (retry) {
        s.alignLockProgress = 0;
        emitLidarCmd(s, { cmd: 'align_retry_pt1' });
        emit(s, { kind: 'menu_move', cursor: 1 });
        return;
      }

      const t1 = getAlignTarget1(s.calibration.mountSide);
      const pointerPress =
        s.mouseTestEnabled && !s.lidarConnected ? getFirstPointerPress(input) : null;

      if (pointerPress !== null) {
        lockPoint1Local(s, pointerPress.x, pointerPress.y, screenAspect, true);
      } else if (confirm) {
        lockPoint1Local(s, t1.u, t1.v, screenAspect, true);
      }
      return;
    }

    case 'touch2': {
      const retry =
        keysPressed.has('KeyR') ||
        keysPressed.has('Backspace') ||
        uiActions.some((a) => a.kind === 'align_retry_pt1');
      if (retry) {
        s.alignStep = 'touch1';
        s.hasAlignPoint1 = false;
        s.alignLockProgress = 0;
        emitLidarCmd(s, { cmd: 'align_retry_pt1' });
        emit(s, { kind: 'align_step_changed', step: 'touch1' });
        return;
      }

      const t2 = getAlignTarget2(s.calibration.mountSide);
      const pointerPress =
        s.mouseTestEnabled && !s.lidarConnected ? getFirstPointerPress(input) : null;

      if (pointerPress !== null) {
        lockPoint2AndSolveLocal(s, pointerPress.x, pointerPress.y, screenAspect, true);
      } else if (confirm) {
        lockPoint2AndSolveLocal(s, t2.u, t2.v, screenAspect, true);
      }
      return;
    }

    case 'fine_tune': {
      const retouch =
        keysPressed.has('Backspace') ||
        uiActions.some((a) => a.kind === 'align_retouch');
      if (retouch) {
        s.alignStep = 'touch1';
        s.hasAlignPoint1 = false;
        s.alignLockProgress = 0;
        emitLidarCmd(s, { cmd: 'align_retouch' });
        emit(s, { kind: 'align_step_changed', step: 'touch1' });
        return;
      }

      const saveDone =
        keysPressed.has('Enter') ||
        uiActions.some((a) => a.kind === 'align_save');
      if (saveDone) {
        saveAlignment(s);
        return;
      }

      // Live ripples from ALL sources (LiDAR + TUIO + Mouse) inside FineTune!
      processCanvasWallHits(s, input);

      const moveH = pollAxisRepeat(
        keysPressed.has('ArrowLeft'),
        keysPressed.has('ArrowRight'),
        keysDown.has('ArrowLeft'),
        keysDown.has('ArrowRight'),
        s.navRepeatTimerH,
        dtSec,
      );
      s.navRepeatTimerH = moveH.nextTimer;

      const moveV = pollAxisRepeat(
        keysPressed.has('ArrowUp'),
        keysPressed.has('ArrowDown'),
        keysDown.has('ArrowUp'),
        keysDown.has('ArrowDown'),
        s.navRepeatTimerV,
        dtSec,
      );
      s.navRepeatTimerV = moveV.nextTimer;

      if (moveH.dir !== 0 || moveV.dir !== 0) {
        const dxMm = moveH.dir * FINE_TUNE_MOVE_STEP_MM;
        const dyMm = moveV.dir * FINE_TUNE_MOVE_STEP_MM;
        s.calibration = nudgeCalibrationOffset(s.calibration, dxMm, dyMm);
        emitLidarCmd(s, { cmd: 'align_nudge', dxMm, dyMm, aspect: screenAspect });
        emit(s, { kind: 'menu_move', cursor: 0 });
      }

      const scaleStep = pollAxisRepeat(
        keysPressed.has('KeyS'),
        keysPressed.has('KeyW'),
        keysDown.has('KeyS'),
        keysDown.has('KeyW'),
        s.fineTuneScaleRepeatTimer,
        dtSec,
      );
      s.fineTuneScaleRepeatTimer = scaleStep.nextTimer;
      if (scaleStep.dir !== 0) {
        const scaleMul =
          scaleStep.dir > 0 ? FINE_TUNE_SCALE_FACTOR : 1 / FINE_TUNE_SCALE_FACTOR;
        s.calibration = nudgeCalibrationScale(s.calibration, scaleMul, screenAspect);
        emitLidarCmd(s, { cmd: 'align_nudge', scaleMul, aspect: screenAspect });
        emit(s, { kind: 'menu_move', cursor: Math.round(s.calibration.wallWidthMm) });
      }

      const tiltStep = pollAxisRepeat(
        keysPressed.has('KeyQ'),
        keysPressed.has('KeyE'),
        keysDown.has('KeyQ'),
        keysDown.has('KeyE'),
        s.fineTuneTiltRepeatTimer,
        dtSec,
      );
      s.fineTuneTiltRepeatTimer = tiltStep.nextTimer;
      if (tiltStep.dir !== 0) {
        const tiltDeg = tiltStep.dir * FINE_TUNE_TILT_STEP_DEG;
        s.calibration = nudgeCalibrationTilt(s.calibration, tiltDeg);
        emitLidarCmd(s, { cmd: 'align_nudge', tiltDeg, aspect: screenAspect });
        emit(s, { kind: 'menu_move', cursor: tiltStep.dir });
      }

      const resetPressed =
        keysPressed.has('KeyR') ||
        uiActions.some((a) => a.kind === 'align_reset');
      if (resetPressed) {
        const mount = s.calibration.mountSide;
        s.calibration = defaultCalibrationForMount(
          mount,
          screenAspect,
          s.lidarPort,
          s.lidarBgCaptured,
        );
        emitLidarCmd(s, { cmd: 'align_reset_mount', aspect: screenAspect });
        emit(s, { kind: 'menu_adjust', row: mount });
      }
      return;
    }

    case 'none':
      return;
  }
}

function processStandaloneBgCapture(
  s: WallPulseState,
  input: WallPulseInputFrame,
  dtSec: number,
): void {
  const { keysPressed, uiActions } = input;
  const cancel =
    keysPressed.has('Escape') ||
    keysPressed.has('Backspace') ||
    uiActions.some((a) => a.kind === 'align_cancel' || a.kind === 'cancel_or_menu');
  if (cancel) {
    cancelStandaloneBackgroundCapture(s, 'bg_cancelled');
    return;
  }

  const confirm =
    keysPressed.has('Enter') ||
    keysPressed.has('Space') ||
    uiActions.some((a) => a.kind === 'bg_start_now');

  if (s.bgCountdownSec > 0) {
    if (confirm) {
      s.bgCountdownSec = 0;
    } else {
      s.bgCountdownSec -= dtSec;
    }

    if (s.bgCountdownSec <= 0) {
      s.bgCountdownSec = 0;
      s.lidarBgCapturing = true;
      s.lidarBgProgress = 0;
      s.bgNoRevTimerSec = 0;
      s.bgLastObservedProgress = 0;
      emitLidarCmd(s, { cmd: 'start_bg_capture' });
      emit(s, { kind: 'bg_capture_start' });
    }
    return;
  }

  if (!s.lidarBgCapturing) {
    s.standaloneBgActive = false;
    s.bgNoRevTimerSec = 0;
    return;
  }

  if (s.lidarBgProgress !== s.bgLastObservedProgress) {
    s.bgLastObservedProgress = s.lidarBgProgress;
    s.bgNoRevTimerSec = 0;
  } else {
    s.bgNoRevTimerSec += dtSec;
    if (s.bgNoRevTimerSec >= BG_NO_REV_TIMEOUT_SEC) {
      cancelStandaloneBackgroundCapture(s, 'bg_timeout');
    }
  }
}

function applyMenuAdjust(
  s: WallPulseState,
  row: number,
  delta: number,
  screenAspect: number,
): void {
  switch (row) {
    case 2: {
      const nextMount = sanitizeMountSide((s.calibration.mountSide + (delta >= 0 ? 1 : 3)) & 3);
      s.calibration = setCalibrationMountSide(s.calibration, nextMount);
      emitLidarCmd(s, { cmd: 'set_mount_side', mountSide: nextMount, aspect: screenAspect });
      emit(s, { kind: 'menu_adjust', row: 2 });
      break;
    }
    case 4: {
      s.debugOverlay = !s.debugOverlay;
      syncDebugDotsDemand(s);
      emit(s, { kind: 'menu_adjust', row: 4 });
      break;
    }
    case 5: {
      s.mouseTestEnabled = !s.mouseTestEnabled;
      emit(s, { kind: 'menu_adjust', row: 5 });
      break;
    }
    case 6: {
      const count = Math.max(1, s.availablePorts.length);
      s.selectedPortIndex = (s.selectedPortIndex + delta + count) % count;
      const nextPort = s.availablePorts[s.selectedPortIndex] ?? 'AUTO';
      s.lidarPort = nextPort;
      s.calibration = { ...s.calibration, comPort: nextPort };
      emitLidarCmd(s, { cmd: 'set_port', port: nextPort });
      emit(s, { kind: 'menu_adjust', row: 6 });
      break;
    }
    case 7: {
      s.soundEnabled = !s.soundEnabled;
      emit(s, { kind: 'menu_adjust', row: 7 });
      break;
    }
    default:
      break;
  }
}

function applyMenuActivate(s: WallPulseState, row: number, screenAspect: number): void {
  switch (row) {
    case 0:
      s.menuOpen = false;
      emit(s, { kind: 'menu_toggle', open: false });
      break;
    case 1:
      beginAlignmentWizard(s, screenAspect);
      break;
    case 2:
    case 4:
    case 5:
    case 7:
      applyMenuAdjust(s, row, 1, screenAspect);
      break;
    case 3:
      beginStandaloneBackgroundCapture(s);
      break;
    case 6: {
      // If multiple ports exist and clicked/activated, cycle; otherwise trigger reconnect
      if (s.availablePorts.length > 1) {
        applyMenuAdjust(s, 6, 1, screenAspect);
      } else {
        emitLidarCmd(s, { cmd: 'set_port', port: s.lidarPort });
        emit(s, { kind: 'menu_adjust', row: 6 });
      }
      break;
    }
    case 8: {
      s.menuOpen = false;
      if (s.embeddedInHub) {
        s.returnToHubRequested = true;
        emit(s, { kind: 'nav_action', action: 'return-to-hub' });
      } else {
        s.quitRequested = true;
        emit(s, { kind: 'nav_action', action: 'quit' });
      }
      break;
    }
    default:
      break;
  }
}

function processMenuInput(
  s: WallPulseState,
  input: WallPulseInputFrame,
  screenAspect: number,
  dtSec: number,
): void {
  const { keysPressed, keysDown, uiActions } = input;

  for (const act of uiActions) {
    if (act.kind === 'close_menu') {
      s.menuOpen = false;
      emit(s, { kind: 'menu_toggle', open: false });
      return;
    }
    if (act.kind === 'menu_row_hover' && act.row >= 0 && act.row < MENU_ROW_COUNT) {
      if (s.menuCursor !== act.row) {
        s.menuCursor = act.row;
        emit(s, { kind: 'menu_move', cursor: act.row });
      }
    }
    if (act.kind === 'menu_row_adjust' && act.row >= 0 && act.row < MENU_ROW_COUNT) {
      s.menuCursor = act.row;
      applyMenuAdjust(s, act.row, act.delta, screenAspect);
      return;
    }
    if (act.kind === 'menu_row_click' && act.row >= 0 && act.row < MENU_ROW_COUNT) {
      s.menuCursor = act.row;
      applyMenuActivate(s, act.row, screenAspect);
      return;
    }
  }

  if (keysPressed.has('Backspace')) {
    s.menuOpen = false;
    emit(s, { kind: 'menu_toggle', open: false });
    return;
  }

  const moveV = pollAxisRepeat(
    keysPressed.has('ArrowUp') || keysPressed.has('KeyW'),
    keysPressed.has('ArrowDown') || keysPressed.has('KeyS'),
    keysDown.has('ArrowUp') || keysDown.has('KeyW'),
    keysDown.has('ArrowDown') || keysDown.has('KeyS'),
    s.navRepeatTimerV,
    dtSec,
  );
  s.navRepeatTimerV = moveV.nextTimer;

  if (moveV.dir !== 0) {
    s.menuCursor = (s.menuCursor + moveV.dir + MENU_ROW_COUNT) % MENU_ROW_COUNT;
    emit(s, { kind: 'menu_move', cursor: s.menuCursor });
  }

  const moveH = pollAxisRepeat(
    keysPressed.has('ArrowLeft') || keysPressed.has('KeyA'),
    keysPressed.has('ArrowRight') || keysPressed.has('KeyD'),
    keysDown.has('ArrowLeft') || keysDown.has('KeyA'),
    keysDown.has('ArrowRight') || keysDown.has('KeyD'),
    s.navRepeatTimerH,
    dtSec,
  );
  s.navRepeatTimerH = moveH.nextTimer;

  const activate = keysPressed.has('Enter') || keysPressed.has('Space');
  if (moveH.dir !== 0) {
    applyMenuAdjust(s, s.menuCursor, moveH.dir, screenAspect);
  } else if (activate) {
    applyMenuActivate(s, s.menuCursor, screenAspect);
  }
}

/**
 * Advances WallPulse simulation by one fixed step (`dtSec`).
 * Clears `state.events` at the start of the tick so callers can drain exact per-tick events.
 */
export function stepWallPulse(
  s: WallPulseState,
  input: WallPulseInputFrame,
  dtSec: number,
): void {
  const safeDt = Number.isFinite(dtSec) && dtSec > 0 ? Math.min(dtSec, 0.25) : 0;
  s.events.length = 0;
  s.tick += 1;
  s.elapsedSec += safeDt;

  const screenAspect = computeAspect(input.viewportWidth, input.viewportHeight);

  // Track TUIO liveness from WallSnapshot contacts
  let sawTuio = false;
  let activeTuio = 0;
  for (const pt of input.wall.points) {
    if (pt.source === 'tuio') {
      sawTuio = true;
      activeTuio += 1;
    }
  }
  for (const pt of input.wall.pressed) {
    if (pt.source === 'tuio') {
      sawTuio = true;
    }
  }
  if (sawTuio) {
    s.tuioConnected = true;
    s.tuioPackets += 1;
    s.tuioActiveCursors = activeTuio;
    s.tuioRecentActivityTimerSec = 6.0;
  } else if (s.tuioRecentActivityTimerSec > 0) {
    s.tuioRecentActivityTimerSec = Math.max(0, s.tuioRecentActivityTimerSec - safeDt);
    s.tuioActiveCursors = 0;
  }

  // Step 3s confirmation banner timer
  if (s.statusBannerTimerSec > 0) {
    s.statusBannerTimerSec = Math.max(0, s.statusBannerTimerSec - safeDt);
    if (s.statusBannerTimerSec <= 0) {
      s.statusBannerKind = 'none';
    }
  }

  // When SensorHub's own Staff ESC overlay is open above us, pause wall hit intake
  if (s.hostOverlayOpen) {
    stepRipples(s, safeDt);
    return;
  }

  // 1. Guided 4-Step Syncing Wizard has top priority
  if (s.alignStep !== 'none') {
    processAlignmentWizard(s, input, screenAspect, safeDt);
    setCursorVisibility(s, isChooseMountStep(s.alignStep) || s.menuOpen);
    stepRipples(s, safeDt);
    return;
  }

  // 2. Standalone Background Capture
  if (s.standaloneBgActive) {
    setCursorVisibility(s, false);
    processStandaloneBgCapture(s, input, safeDt);
    stepRipples(s, safeDt);
    return;
  }

  // 3. O-key (or top-right sync pill click) launches 4-Step Syncing Wizard from idle OR ESC menu
  const startSyncTriggered =
    input.keysPressed.has('KeyO') ||
    input.uiActions.some((a) => a.kind === 'start_sync');
  if (startSyncTriggered) {
    beginAlignmentWizard(s, screenAspect);
    stepRipples(s, safeDt);
    return;
  }

  // 4. ESC / toggle_menu / cancel_or_menu toggles 9-row menu (also clickable via top-left [ESC] MENU chip)
  const toggleMenuAction = input.uiActions.some(
    (a) => a.kind === 'toggle_menu' || a.kind === 'cancel_or_menu',
  );
  const openMenuClick = !s.menuOpen && input.uiActions.some((a) => a.kind === 'open_menu');
  if (input.keysPressed.has('Escape') || toggleMenuAction || openMenuClick) {
    if (!s.menuOpen) {
      s.menuOpen = true;
      s.menuCursor = 0;
      s.navRepeatTimerV = 0;
      s.navRepeatTimerH = 0;
      emitLidarCmd(s, { cmd: 'list_ports' });
      emit(s, { kind: 'menu_toggle', open: true });
    } else {
      s.menuOpen = false;
      emit(s, { kind: 'menu_toggle', open: false });
    }
  } else if (s.menuOpen) {
    processMenuInput(s, input, screenAspect, safeDt);
  } else {
    processCanvasWallHits(s, input);
  }

  setCursorVisibility(s, isChooseMountStep(s.alignStep) || s.menuOpen);
  stepRipples(s, safeDt);
}

/**
 * Applies an incoming `LidarBridge.exe` NDJSON event forwarded by SensorHub (`sensorhub:lidar-event`).
 * Appends any triggered UI/audio side-effect events to `state.events` (caller should drain!).
 */
export function applyLidarBridgeEvent(
  s: WallPulseState,
  event: LidarBridgeEvent,
): void {
  s.lidarBridgePresent = true;

  switch (event.type) {
    case 'ready': {
      s.calibration = fromWireCalibration(
        event.calibration,
        s.lidarPort,
        s.lidarBgCaptured,
      );
      s.lidarPort = s.calibration.comPort;
      s.lidarBgCaptured = s.calibration.bgCaptured;
      if (Array.isArray(event.ports) && event.ports.length > 0) {
        s.availablePorts = [...event.ports];
      }
      syncSelectedPortIndex(s);
      if (s.alignStep === 'none') {
        s.alignBackupCalibration = s.calibration;
        s.bgCapturedBackup = s.lidarBgCaptured;
      }
      break;
    }

    case 'ports': {
      if (Array.isArray(event.ports) && event.ports.length > 0) {
        s.availablePorts = [...event.ports];
        syncSelectedPortIndex(s);
      }
      break;
    }

    case 'status': {
      s.lidarConnected = Boolean(event.connected);
      s.lidarPort = event.port || 'AUTO';
      s.lidarResolvedPort = event.resolvedPort ?? null;
      s.lidarScanHz = Number.isFinite(event.scanHz) ? event.scanHz : 0;
      s.lidarBgCaptured = Boolean(event.bgCaptured);
      s.lidarBgCapturing = Boolean(event.bgCapturing);
      s.lidarBgProgress = clamp01(event.bgProgress);
      s.alignLockProgress = clamp01(event.alignLockProgress);
      s.lidarLastMessage = event.lastMessage ?? '';
      syncSelectedPortIndex(s);
      break;
    }

    case 'debug_dots': {
      s.debugDots = Array.isArray(event.dots)
        ? event.dots.map((d) => ({
            u: Number.isFinite(d.u) ? d.u : 0,
            v: Number.isFinite(d.v) ? d.v : 0,
            fg: Boolean(d.fg),
          }))
        : [];
      break;
    }

    case 'calibration': {
      s.calibration = fromWireCalibration(
        event.calibration,
        s.lidarPort,
        s.lidarBgCaptured,
      );
      s.lidarPort = s.calibration.comPort;
      s.lidarBgCaptured = s.calibration.bgCaptured;
      if (event.saved && s.alignStep === 'none') {
        s.alignBackupCalibration = s.calibration;
        s.bgCapturedBackup = s.lidarBgCaptured;
      }
      break;
    }

    case 'align_event': {
      if (event.calibration) {
        s.calibration = fromWireCalibration(
          event.calibration,
          s.lidarPort,
          s.lidarBgCaptured,
        );
        s.lidarBgCaptured = s.calibration.bgCaptured;
      }

      switch (event.event) {
        case 'bg_complete': {
          s.lidarBgCaptured = true;
          s.lidarBgCapturing = false;
          s.lidarBgProgress = 1;
          if (s.alignStep === 'bg_capture') {
            s.alignStep = 'touch1';
            s.alignBgStartedCapture = false;
            s.hasAlignPoint1 = false;
            s.alignLockProgress = 0;
            emit(s, { kind: 'bg_capture_complete' });
            emit(s, { kind: 'align_step_changed', step: 'touch1' });
            syncDebugDotsDemand(s);
          } else if (s.standaloneBgActive || s.alignStep === 'none') {
            s.standaloneBgActive = false;
            s.bgCountdownSec = 0;
            s.statusBannerKind = 'bg_complete';
            s.statusBannerTimerSec = FEEDBACK_BANNER_DURATION_SEC;
            emit(s, { kind: 'bg_capture_complete' });
          }
          break;
        }

        case 'bg_timeout': {
          s.lidarBgCapturing = false;
          s.standaloneBgActive = false;
          s.bgCountdownSec = 0;
          s.statusBannerKind = 'bg_timeout';
          s.statusBannerTimerSec = FEEDBACK_BANNER_DURATION_SEC;
          emit(s, { kind: 'bg_capture_failed', reason: 'bg_timeout' });
          break;
        }

        case 'pt1_locked': {
          // Idempotent if local offline click already transitioned to touch2
          if (s.alignStep === 'touch1') {
            s.alignStep = 'touch2';
            s.hasAlignPoint1 = true;
            s.alignLockProgress = 0;
            const t1 = getAlignTarget1(s.calibration.mountSide);
            spawnRipple(s, t1.u, t1.v, 'align', 0.9);
            emit(s, { kind: 'align_point_locked', u: t1.u, v: t1.v, pointIndex: 1 });
            emit(s, { kind: 'align_step_changed', step: 'touch2' });
            syncDebugDotsDemand(s);
          }
          break;
        }

        case 'pt2_solved': {
          if (s.alignStep === 'touch2' || s.alignStep === 'touch1') {
            s.alignStep = 'fine_tune';
            s.alignLockProgress = 0;
            const t2 = getAlignTarget2(s.calibration.mountSide);
            spawnRipple(s, t2.u, t2.v, 'align', 1.0);
            emit(s, { kind: 'align_point_locked', u: t2.u, v: t2.v, pointIndex: 2 });
            emit(s, {
              kind: 'align_solved',
              widthMm: Math.round(s.calibration.wallWidthMm),
              heightMm: Math.round(s.calibration.wallHeightMm),
            });
            emit(s, { kind: 'align_step_changed', step: 'fine_tune' });
            syncDebugDotsDemand(s);
          }
          break;
        }

        case 'saved': {
          if (s.alignStep !== 'none') {
            s.alignStep = 'none';
            s.alignBackupCalibration = s.calibration;
            s.bgCapturedBackup = s.lidarBgCaptured;
            s.statusBannerKind = 'align_saved';
            s.statusBannerTimerSec = FEEDBACK_BANNER_DURATION_SEC;
            setCursorVisibility(s, false);
            emit(s, {
              kind: 'align_saved',
              widthMm: Math.round(s.calibration.wallWidthMm),
              heightMm: Math.round(s.calibration.wallHeightMm),
              mountSide: s.calibration.mountSide,
            });
            syncDebugDotsDemand(s);
          }
          break;
        }

        case 'cancelled': {
          if (s.alignStep !== 'none') {
            s.alignStep = 'none';
            s.lidarBgCapturing = false;
            setCursorVisibility(s, false);
            emit(s, { kind: 'align_cancelled' });
            syncDebugDotsDemand(s);
          } else if (s.standaloneBgActive) {
            s.standaloneBgActive = false;
            s.lidarBgCapturing = false;
            s.statusBannerKind = 'bg_cancelled';
            s.statusBannerTimerSec = FEEDBACK_BANNER_DURATION_SEC;
            emit(s, { kind: 'bg_capture_cancelled' });
          }
          break;
        }
      }
      break;
    }

    case 'hits':
      // Note: Live wall hits arrive cleanly via `WallInput.attachPostMessage(window)`
      // (`brought:wall-frame`). Ignoring `hits` here guarantees zero duplicate ripples.
      break;
  }
}

export function applyHostState(
  s: WallPulseState,
  hostState: SensorHubHostState,
): void {
  if (typeof hostState.embedded === 'boolean') {
    s.embeddedInHub = hostState.embedded;
  }
  if (typeof hostState.overlayOpen === 'boolean') {
    s.hostOverlayOpen = hostState.overlayOpen;
  }
  if (typeof hostState.soundEnabled === 'boolean') {
    s.soundEnabled = hostState.soundEnabled;
  }
  if (typeof hostState.masterVolume === 'number' && Number.isFinite(hostState.masterVolume)) {
    s.masterVolume = clamp01(hostState.masterVolume);
  }
  if (typeof hostState.mouseTestEnabled === 'boolean') {
    s.mouseTestEnabled = hostState.mouseTestEnabled;
  }

  const nextDebug =
    typeof hostState.debugOverlay === 'boolean'
      ? hostState.debugOverlay
      : typeof hostState.debugOverlayEnabled === 'boolean'
        ? hostState.debugOverlayEnabled
        : undefined;
  if (typeof nextDebug === 'boolean') {
    s.debugOverlay = nextDebug;
    syncDebugDotsDemand(s);
  }

  const nestedTuio =
    hostState.tuioStatus && typeof hostState.tuioStatus === 'object'
      ? hostState.tuioStatus
      : null;

  const nextTuioEnabled =
    typeof hostState.tuioEnabled === 'boolean'
      ? hostState.tuioEnabled
      : typeof nestedTuio?.enabled === 'boolean'
        ? nestedTuio.enabled
        : undefined;
  if (typeof nextTuioEnabled === 'boolean') {
    s.tuioEnabled = nextTuioEnabled;
  }

  const nextTuioConnected =
    typeof hostState.tuioConnected === 'boolean'
      ? hostState.tuioConnected
      : typeof nestedTuio?.listening === 'boolean'
        ? Boolean(nestedTuio.listening && (nestedTuio.enabled ?? s.tuioEnabled))
        : undefined;
  if (typeof nextTuioConnected === 'boolean') {
    s.tuioConnected = nextTuioConnected;
  }

  const nextTuioPort =
    typeof hostState.tuioPort === 'number' && Number.isFinite(hostState.tuioPort)
      ? hostState.tuioPort
      : typeof nestedTuio?.udpPort === 'number' && Number.isFinite(nestedTuio.udpPort)
        ? nestedTuio.udpPort
        : undefined;
  if (typeof nextTuioPort === 'number') {
    s.tuioPort = Math.max(1, Math.round(nextTuioPort));
  }

  const nextTuioPackets =
    typeof hostState.tuioPackets === 'number' && Number.isFinite(hostState.tuioPackets)
      ? hostState.tuioPackets
      : typeof nestedTuio?.packetsReceived === 'number' &&
          Number.isFinite(nestedTuio.packetsReceived)
        ? nestedTuio.packetsReceived
        : undefined;
  if (typeof nextTuioPackets === 'number') {
    s.tuioPackets = Math.max(0, Math.round(nextTuioPackets));
  }

  const nextTuioActiveCursors =
    typeof hostState.tuioActiveCursors === 'number' && Number.isFinite(hostState.tuioActiveCursors)
      ? hostState.tuioActiveCursors
      : typeof nestedTuio?.activeCursors === 'number' && Number.isFinite(nestedTuio.activeCursors)
        ? nestedTuio.activeCursors
        : undefined;
  if (typeof nextTuioActiveCursors === 'number') {
    s.tuioActiveCursors = Math.max(0, Math.round(nextTuioActiveCursors));
  }
}

export function getDiagnosticsSnapshot(s: WallPulseState): WallPulseDiagnostics {
  return {
    appId: 'wall-pulse',
    version: WALLPULSE_VERSION,
    tick: s.tick,
    totalHits: s.totalHits,
    hitsBySource: {
      mouse: s.hitsMouse,
      lidar: s.hitsLidar,
      tuio: s.hitsTuio,
    },
    activeRipples: s.ripples.length,
    alignStep: s.alignStep,
    mountSide: s.calibration.mountSide,
    menuOpen: s.menuOpen,
    wantCursorVisible: s.wantCursorVisible,
    lidarConnected: s.lidarConnected,
    lidarPort: s.lidarPort,
    lidarBgCaptured: s.lidarBgCaptured,
    tuioConnected: s.tuioConnected,
    tuioPackets: s.tuioPackets,
    debugOverlay: s.debugOverlay,
    mouseTestEnabled: s.mouseTestEnabled,
    soundEnabled: s.soundEnabled,
    calibration: s.calibration,
  };
}

/**
 * Deterministic FNV-1a 32-bit state hash for headless determinism testing.
 */
export function computeWallPulseStateHash(s: WallPulseState): number {
  let h = 2166136261 >>> 0;
  const mixInt = (n: number): void => {
    h ^= n | 0;
    h = Math.imul(h, 16777619) >>> 0;
  };
  const mixNum = (n: number): void => {
    mixInt(Math.round(n * 10000));
  };

  mixInt(s.tick);
  mixInt(s.totalHits);
  mixInt(s.hitsMouse);
  mixInt(s.hitsLidar);
  mixInt(s.hitsTuio);
  mixInt(s.menuOpen ? 1 : 0);
  mixInt(s.menuCursor);
  mixInt(s.wantCursorVisible ? 1 : 0);
  mixInt(s.alignMountCursor);
  mixInt(s.calibration.mountSide);
  mixNum(s.calibration.centerXMm);
  mixNum(s.calibration.centerYMm);
  mixNum(s.calibration.rightX);
  mixNum(s.calibration.rightY);
  mixNum(s.calibration.downX);
  mixNum(s.calibration.downY);
  mixNum(s.calibration.wallWidthMm);
  mixNum(s.calibration.wallHeightMm);

  for (let i = 0; i < s.alignStep.length; i++) {
    mixInt(s.alignStep.charCodeAt(i));
  }

  mixInt(s.ripples.length);
  for (const r of s.ripples) {
    mixInt(r.id);
    mixNum(r.u);
    mixNum(r.v);
    mixNum(r.ageSec);
    mixInt(r.colorKind.charCodeAt(0));
  }

  return h >>> 0;
}
