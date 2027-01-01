import { describe, expect, it } from 'vitest';
import {
  WallInput,
  type TuioFrame,
  type WallMessageEventLike,
  type WallPostMessageTarget,
} from 'brought/wall';
import {
  MOUNT_BOTTOM,
  MOUNT_LEFT,
  MOUNT_RIGHT,
  MOUNT_TOP,
  applyHostState,
  applyLidarBridgeEvent,
  computeWallPulseStateHash,
  createEmptyInputFrame,
  createWallPulseState,
  getAlignTarget1,
  getAlignTarget2,
  getDiagnosticsSnapshot,
  solveCalibrationFromTwoPoints,
  stepWallPulse,
  type WallPulseInputFrame,
  type WallPulseKey,
  type WallPulseState,
  type WallPulseUiAction,
} from '../src/sim/index.ts';

const DT = 1 / 60;

function stepKeys(
  state: WallPulseState,
  keysPressed: readonly WallPulseKey[] = [],
  options: {
    readonly keysDown?: readonly WallPulseKey[];
    readonly uiActions?: readonly WallPulseUiAction[];
    readonly wall?: WallPulseInputFrame['wall'];
    readonly dtSec?: number;
    readonly viewportWidth?: number;
    readonly viewportHeight?: number;
  } = {},
): void {
  const base = createEmptyInputFrame(
    options.viewportWidth ?? 1280,
    options.viewportHeight ?? 720,
  );
  stepWallPulse(
    state,
    {
      ...base,
      wall: options.wall ?? base.wall,
      keysPressed: new Set(keysPressed),
      keysDown: new Set(options.keysDown ?? keysPressed),
      uiActions: options.uiActions ?? [],
    },
    options.dtSec ?? DT,
  );
}

function makeTuio2DCurFrame(
  fseq: number,
  cursors: readonly { readonly sessionId: number; readonly x: number; readonly y: number }[],
): TuioFrame {
  return {
    profile: '/tuio/2Dcur',
    fseq,
    timestamp: fseq * 16,
    source: 'test-tuio',
    cursors: cursors.map((c) => ({
      sessionId: c.sessionId,
      x: c.x,
      y: c.y,
      vx: 0,
      vy: 0,
      accel: 0,
    })),
    objects: [],
    blobs: [],
  };
}

describe('WallPulse headless simulation', () => {
  it('launches 4-step syncing wizard on O key, controls cursor strictly in Step 1, and supports all 4 mount sides', () => {
    const cases: readonly { key: WallPulseKey; expected: 0 | 1 | 2 | 3 }[] = [
      { key: 'Digit1', expected: MOUNT_TOP },
      { key: 'Digit2', expected: MOUNT_BOTTOM },
      { key: 'Digit3', expected: MOUNT_LEFT },
      { key: 'Digit4', expected: MOUNT_RIGHT },
      { key: 'KeyT', expected: MOUNT_TOP },
      { key: 'KeyB', expected: MOUNT_BOTTOM },
      { key: 'KeyL', expected: MOUNT_LEFT },
      { key: 'KeyR', expected: MOUNT_RIGHT },
    ];

    for (const tc of cases) {
      const s = createWallPulseState();
      expect(s.wantCursorVisible).toBe(false);

      stepKeys(s, ['KeyO']);
      expect(s.alignStep).toBe('choose_mount');
      expect(s.wantCursorVisible).toBe(true);
      expect(s.events).toContainEqual({ kind: 'cursor_visibility', visible: true });
      expect(
        s.events.some((e) => e.kind === 'lidar_cmd' && e.payload.cmd === 'align_begin'),
      ).toBe(true);

      stepKeys(s, [tc.key]);
      expect(s.alignStep).toBe('bg_capture');
      expect(s.calibration.mountSide).toBe(tc.expected);
      expect(s.wantCursorVisible).toBe(false);
      expect(s.events).toContainEqual({ kind: 'cursor_visibility', visible: false });
      expect(
        s.events.some(
          (e) =>
            e.kind === 'lidar_cmd' &&
            e.payload.cmd === 'align_choose_mount' &&
            e.payload.mountSide === tc.expected,
        ),
      ).toBe(true);
    }

    // Directional arrows + Enter & UI button click
    const s2 = createWallPulseState();
    stepKeys(s2, ['KeyO']);
    stepKeys(s2, ['ArrowLeft']);
    expect(s2.alignMountCursor).toBe(MOUNT_LEFT);
    stepKeys(s2, ['ArrowRight']);
    expect(s2.alignMountCursor).toBe(MOUNT_RIGHT);
    stepKeys(s2, ['Enter']);
    expect(s2.alignStep).toBe('bg_capture');
    expect(s2.calibration.mountSide).toBe(MOUNT_RIGHT);
    expect(s2.wantCursorVisible).toBe(false);

    const s3 = createWallPulseState();
    stepKeys(s3, ['KeyO']);
    stepKeys(s3, [], { uiActions: [{ kind: 'mount_click', mountSide: MOUNT_BOTTOM }] });
    expect(s3.alignStep).toBe('bg_capture');
    expect(s3.calibration.mountSide).toBe(MOUNT_BOTTOM);
    expect(s3.wantCursorVisible).toBe(false);
  });

  it('uses horizontal targets for Top/Bottom and vertical targets for Left/Right and solves orthonormal bases', () => {
    expect(getAlignTarget1(MOUNT_TOP)).toEqual({ u: 0.2, v: 0.5 });
    expect(getAlignTarget2(MOUNT_TOP)).toEqual({ u: 0.8, v: 0.5 });
    expect(getAlignTarget1(MOUNT_BOTTOM)).toEqual({ u: 0.2, v: 0.5 });
    expect(getAlignTarget2(MOUNT_BOTTOM)).toEqual({ u: 0.8, v: 0.5 });

    expect(getAlignTarget1(MOUNT_LEFT)).toEqual({ u: 0.5, v: 0.2 });
    expect(getAlignTarget2(MOUNT_LEFT)).toEqual({ u: 0.5, v: 0.8 });
    expect(getAlignTarget1(MOUNT_RIGHT)).toEqual({ u: 0.5, v: 0.2 });
    expect(getAlignTarget2(MOUNT_RIGHT)).toEqual({ u: 0.5, v: 0.8 });

    // Left mount: sensor at origin is left of wall center -> Center · Right > 0
    const leftSolved = solveCalibrationFromTwoPoints(1500, 600, 1500, -600, MOUNT_LEFT, 16 / 9);
    const rLen = Math.hypot(leftSolved.rightX, leftSolved.rightY);
    const dLen = Math.hypot(leftSolved.downX, leftSolved.downY);
    const dotRD = leftSolved.rightX * leftSolved.downX + leftSolved.rightY * leftSolved.downY;
    const centerDotRight =
      leftSolved.centerXMm * leftSolved.rightX + leftSolved.centerYMm * leftSolved.rightY;

    expect(rLen).toBeCloseTo(1, 5);
    expect(dLen).toBeCloseTo(1, 5);
    expect(dotRD).toBeCloseTo(0, 5);
    expect(centerDotRight).toBeGreaterThan(0);
    expect(leftSolved.wallHeightMm).toBeCloseTo(2000, 1);
    expect(leftSolved.wallWidthMm).toBeCloseTo(2000 * (16 / 9), 1);
  });

  it('completes full offline Step 1 -> 2 -> 3 -> 4 -> FineTune nudges -> Save with 3s confirmation banner', () => {
    const s = createWallPulseState();

    // Step 1: O -> choose Left mount
    stepKeys(s, ['KeyO']);
    expect(s.alignStep).toBe('choose_mount');
    stepKeys(s, ['Digit3']);
    expect(s.alignStep).toBe('bg_capture');
    expect(s.calibration.mountSide).toBe(MOUNT_LEFT);

    // Step 2: Backspace returns to Step 1 with cursor visible, then pick Left again
    stepKeys(s, ['Backspace']);
    expect(s.alignStep).toBe('choose_mount');
    expect(s.wantCursorVisible).toBe(true);
    stepKeys(s, ['Digit3']);
    expect(s.alignStep).toBe('bg_capture');
    expect(s.wantCursorVisible).toBe(false);

    // Step 2 Offline Test Mode -> Enter advances to Step 3 TouchPoint1
    stepKeys(s, ['Enter']);
    expect(s.alignStep).toBe('touch1');

    // Step 3: Lock Target 1 (Top: 50%, 20%) via offline click
    const click1 = WallInput.scripted([
      { frame: 0, hits: [{ x: 0.5, y: 0.2, source: 'pointer' }] },
    ]);
    stepKeys(s, [], { wall: click1.snapshot() });
    expect(s.alignStep).toBe('touch2');
    expect(s.ripples.some((r) => r.colorKind === 'align')).toBe(true);

    // Retry Target 1 with R key
    stepKeys(s, ['KeyR']);
    expect(s.alignStep).toBe('touch1');

    // Lock Target 1 via Enter, retry via Backspace on Touch2, then lock both cleanly
    stepKeys(s, ['Enter']);
    expect(s.alignStep).toBe('touch2');
    stepKeys(s, ['Backspace']);
    expect(s.alignStep).toBe('touch1');

    stepKeys(s, ['Enter']);
    expect(s.alignStep).toBe('touch2');
    const click2 = WallInput.scripted([
      { frame: 0, hits: [{ x: 0.5, y: 0.8, source: 'pointer' }] },
    ]);
    stepKeys(s, [], { wall: click2.snapshot() });
    expect(s.alignStep).toBe('fine_tune');

    // Step 4 FineTune: Arrows Move, W/S Scale, Q/E Tilt, R Reset, live ripples
    const cxBefore = s.calibration.centerXMm;
    stepKeys(s, ['ArrowRight']);
    expect(s.calibration.centerXMm).not.toBe(cxBefore);
    expect(
      s.events.some((e) => e.kind === 'lidar_cmd' && e.payload.cmd === 'align_nudge'),
    ).toBe(true);

    const wBefore = s.calibration.wallWidthMm;
    stepKeys(s, ['KeyW']);
    expect(s.calibration.wallWidthMm).toBeGreaterThan(wBefore);
    stepKeys(s, ['KeyS']);
    expect(s.calibration.wallWidthMm).toBeCloseTo(wBefore, 1);

    const rxBefore = s.calibration.rightX;
    const ryBefore = s.calibration.rightY;
    stepKeys(s, ['KeyE']);
    expect(s.calibration.rightX !== rxBefore || s.calibration.rightY !== ryBefore).toBe(true);

    // Backspace in FineTune re-touches 2 points, then advance back to FineTune
    stepKeys(s, ['Backspace']);
    expect(s.alignStep).toBe('touch1');
    stepKeys(s, ['Enter']);
    stepKeys(s, ['Enter']);
    expect(s.alignStep).toBe('fine_tune');

    // Reset with R
    stepKeys(s, ['KeyR']);
    expect(
      s.events.some((e) => e.kind === 'lidar_cmd' && e.payload.cmd === 'align_reset_mount'),
    ).toBe(true);

    // Save & Done with Enter
    stepKeys(s, ['Enter']);
    expect(s.alignStep).toBe('none');
    expect(s.statusBannerKind).toBe('align_saved');
    expect(s.statusBannerTimerSec).toBeCloseTo(3.0, 2);
    expect(
      s.events.some((e) => e.kind === 'lidar_cmd' && e.payload.cmd === 'align_save'),
    ).toBe(true);
    expect(s.events.some((e) => e.kind === 'align_saved')).toBe(true);
  });

  it('reverts calibration and BG backup cleanly when ESC cancels during syncing', () => {
    const s = createWallPulseState({ mountSide: MOUNT_TOP });
    s.lidarBgCaptured = true;
    const originalCal = { ...s.calibration };

    stepKeys(s, ['KeyO']);
    stepKeys(s, ['Digit3']); // Switch to Left
    expect(s.calibration.mountSide).toBe(MOUNT_LEFT);
    stepKeys(s, ['Enter']); // Step 2 -> Touch1
    stepKeys(s, ['Enter']); // Touch1 -> Touch2
    stepKeys(s, ['Enter']); // Touch2 -> FineTune
    stepKeys(s, ['KeyW']); // Scale up

    stepKeys(s, ['Escape']);
    expect(s.alignStep).toBe('none');
    expect(s.wantCursorVisible).toBe(false);
    expect(s.calibration.mountSide).toBe(MOUNT_TOP);
    expect(s.calibration.wallWidthMm).toBe(originalCal.wallWidthMm);
    expect(s.calibration.centerYMm).toBe(originalCal.centerYMm);
    expect(s.lidarBgCaptured).toBe(true);
    expect(
      s.events.some((e) => e.kind === 'lidar_cmd' && e.payload.cmd === 'align_cancel'),
    ).toBe(true);
  });

  it('drives live LiDAR Step 2 countdown, 20-rev capture, steady-lock ring, and sidecar align_events', () => {
    const s = createWallPulseState();
    applyLidarBridgeEvent(s, {
      type: 'status',
      connected: true,
      port: 'AUTO',
      resolvedPort: 'COM4',
      baud: 256000,
      scanHz: 10.2,
      bgCaptured: false,
      bgProgress: 0,
      bgCapturing: false,
      mountSide: 0,
      wallWidthMm: 3000,
      wallHeightMm: 2000,
      alignStep: 'none',
      alignLockProgress: 0,
      lastMessage: 'Streaming on COM4',
    });

    stepKeys(s, ['KeyO']);
    stepKeys(s, ['Digit1']);
    expect(s.alignStep).toBe('bg_capture');
    expect(s.bgCountdownSec).toBeCloseTo(3.0, 2);

    // Enter during countdown starts BG capture immediately
    stepKeys(s, ['Enter']);
    expect(s.bgCountdownSec).toBe(0);
    expect(s.alignBgStartedCapture).toBe(true);
    expect(
      s.events.some((e) => e.kind === 'lidar_cmd' && e.payload.cmd === 'align_start_bg'),
    ).toBe(true);

    // Sidecar completes 20-rev baseline -> auto-advances to touch1
    s.events.length = 0;
    applyLidarBridgeEvent(s, {
      type: 'align_event',
      event: 'bg_complete',
      step: 'touch1',
      calibration: { ...s.calibration, bgCaptured: true },
      message: 'Background captured',
    });
    expect(s.alignStep).toBe('touch1');
    expect(s.lidarBgCaptured).toBe(true);

    // Steady lock progress updates
    applyLidarBridgeEvent(s, {
      type: 'status',
      connected: true,
      port: 'AUTO',
      resolvedPort: 'COM4',
      baud: 256000,
      scanHz: 10.2,
      bgCaptured: true,
      bgProgress: 1,
      bgCapturing: false,
      mountSide: 0,
      wallWidthMm: 3000,
      wallHeightMm: 2000,
      alignStep: 'touch1',
      alignLockProgress: 0.7,
      lastMessage: 'Holding steady',
    });
    expect(s.alignLockProgress).toBeCloseTo(0.7, 3);

    // Sidecar locks Pt1 -> Pt2 -> FineTune
    applyLidarBridgeEvent(s, {
      type: 'align_event',
      event: 'pt1_locked',
      step: 'touch2',
      calibration: { ...s.calibration, bgCaptured: true },
      message: 'Point 1 locked',
    });
    expect(s.alignStep).toBe('touch2');

    applyLidarBridgeEvent(s, {
      type: 'align_event',
      event: 'pt2_solved',
      step: 'fine_tune',
      calibration: { ...s.calibration, wallWidthMm: 3200, wallHeightMm: 1800, bgCaptured: true },
      message: 'Solved',
    });
    expect(s.alignStep).toBe('fine_tune');
    expect(s.calibration.wallWidthMm).toBe(3200);
  });

  it('processes simultaneous multi-ball hits from TUIO + RPLIDAR + Mouse in one tick with distinct source colors', () => {
    const s = createWallPulseState();
    const device = WallInput.create({ defaultSource: 'lidar' });

    // Simultaneous hits from all 3 sources in the SAME 60 Hz tick window!
    device.pushHit(0.25, 0.4, 'lidar');
    device.pushTuioFrame(makeTuio2DCurFrame(1, [{ sessionId: 42, x: 0.55, y: 0.6 }]), 'tuio');
    device.pushHit(0.8, 0.3, 'pointer');

    stepKeys(s, [], { wall: device.snapshot() });

    expect(s.totalHits).toBe(3);
    expect(s.hitsLidar).toBe(1);
    expect(s.hitsTuio).toBe(1);
    expect(s.hitsMouse).toBe(1);
    expect(s.tuioConnected).toBe(true);
    expect(s.ripples.map((r) => r.colorKind)).toEqual(['lidar', 'tuio', 'mouse']);

    // Disabling mouseTestEnabled blocks pointer hits while keeping LiDAR & TUIO active
    s.mouseTestEnabled = false;
    device.pushHit(0.4, 0.5, 'pointer');
    device.pushHit(0.6, 0.5, 'lidar');
    device.pushTuioFrame(
      makeTuio2DCurFrame(2, [
        { sessionId: 42, x: 0.55, y: 0.6 },
        { sessionId: 43, x: 0.75, y: 0.75 },
      ]),
      'tuio',
    );
    stepKeys(s, [], { wall: device.snapshot() });
    expect(s.hitsMouse).toBe(1);
    expect(s.hitsLidar).toBe(2);
    expect(s.hitsTuio).toBe(2);

    // Host overlay open freezes canvas hits
    applyHostState(s, { overlayOpen: true });
    device.pushHit(0.5, 0.5, 'lidar');
    stepKeys(s, [], { wall: device.snapshot() });
    expect(s.hitsLidar).toBe(2);
  });

  it('supports all 9 rows of the ESC menu via keyboard and mouse actions', () => {
    const s = createWallPulseState({ embeddedInHub: true });
    applyLidarBridgeEvent(s, {
      type: 'ports',
      ports: ['AUTO', 'COM3', 'COM7'],
    });

    // Open menu via ESC -> cursor becomes visible for clicking 9-row menu
    stepKeys(s, ['Escape']);
    expect(s.menuOpen).toBe(true);
    expect(s.menuCursor).toBe(0);
    expect(s.wantCursorVisible).toBe(true);
    expect(s.events).toContainEqual({ kind: 'cursor_visibility', visible: true });

    // Staying in menu does not oscillate cursor visibility
    stepKeys(s, []);
    expect(s.wantCursorVisible).toBe(true);
    expect(s.events.some((e) => e.kind === 'cursor_visibility')).toBe(false);

    // Row 0: Resume -> cursor hides again
    stepKeys(s, ['Enter']);
    expect(s.menuOpen).toBe(false);
    expect(s.wantCursorVisible).toBe(false);
    expect(s.events).toContainEqual({ kind: 'cursor_visibility', visible: false });

    // Reopen and exercise rows 2..8
    stepKeys(s, ['Escape']);

    // Row 2: Mount Side cycle
    stepKeys(s, ['ArrowDown']);
    stepKeys(s, ['ArrowDown']);
    expect(s.menuCursor).toBe(2);
    stepKeys(s, ['ArrowRight']);
    expect(s.calibration.mountSide).toBe(MOUNT_BOTTOM);

    // Row 3: Capture Background offline -> No LiDAR banner
    stepKeys(s, ['ArrowDown']);
    expect(s.menuCursor).toBe(3);
    stepKeys(s, ['Enter']);
    expect(s.statusBannerKind).toBe('no_lidar');

    // Row 4: Debug & Crosshairs
    stepKeys(s, [], { uiActions: [{ kind: 'menu_row_click', row: 4 }] });
    expect(s.debugOverlay).toBe(true);
    expect(
      s.events.some(
        (e) => e.kind === 'lidar_cmd' && e.payload.cmd === 'set_debug_dots' && e.payload.enabled,
      ),
    ).toBe(true);

    // Row 5: Mouse Test Click toggle
    stepKeys(s, [], { uiActions: [{ kind: 'menu_row_click', row: 5 }] });
    expect(s.mouseTestEnabled).toBe(false);

    // Row 6: LiDAR Port cycle AUTO -> COM3
    stepKeys(s, [], { uiActions: [{ kind: 'menu_row_click', row: 6 }] });
    expect(s.lidarPort).toBe('COM3');
    expect(
      s.events.some(
        (e) => e.kind === 'lidar_cmd' && e.payload.cmd === 'set_port' && e.payload.port === 'COM3',
      ),
    ).toBe(true);

    // Row 7: Sound toggle
    stepKeys(s, [], { uiActions: [{ kind: 'menu_row_click', row: 7 }] });
    expect(s.soundEnabled).toBe(false);

    // Row 8: Return to Hub when embedded
    stepKeys(s, [], { uiActions: [{ kind: 'menu_row_click', row: 8 }] });
    expect(s.menuOpen).toBe(false);
    expect(s.returnToHubRequested).toBe(true);
    expect(s.events).toContainEqual({ kind: 'nav_action', action: 'return-to-hub' });

    // Row 1: Sync / Align Wall from menu
    stepKeys(s, ['Escape']);
    stepKeys(s, [], { uiActions: [{ kind: 'menu_row_click', row: 1 }] });
    expect(s.menuOpen).toBe(false);
    expect(s.alignStep).toBe('choose_mount');
  });

  it('consumes Brought WallInput postMessage envelopes and produces deterministic state hashes', () => {
    const runScenario = (): number => {
      const listeners: Array<(event: WallMessageEventLike) => void> = [];
      const mockWin: WallPostMessageTarget = {
        addEventListener(_type, listener) {
          listeners.push(listener);
        },
        removeEventListener(_type, listener) {
          const i = listeners.indexOf(listener);
          if (i >= 0) listeners.splice(i, 1);
        },
      };

      const input = WallInput.create({ defaultSource: 'lidar' });
      const detach = input.attachPostMessage(mockWin);
      const s = createWallPulseState();

      // Send exact Brought postMessage envelopes (LiDAR hit + TUIO frame)
      for (const fn of listeners) {
        fn({
          data: {
            type: 'brought:wall-frame',
            source: 'lidar',
            hits: [{ x: 0.35, y: 0.45, source: 'lidar' }],
          },
        });
        fn({
          data: {
            type: 'brought:tuio-frame',
            source: 'tuio',
            frame: makeTuio2DCurFrame(10, [{ sessionId: 9, x: 0.7, y: 0.6 }]),
          },
        });
      }

      stepKeys(s, [], { wall: input.snapshot() });
      for (let i = 0; i < 15; i++) {
        stepKeys(s, [], { wall: input.snapshot() });
      }

      const diag = getDiagnosticsSnapshot(s);
      expect(diag.totalHits).toBe(2);
      expect(diag.hitsBySource.lidar).toBe(1);
      expect(diag.hitsBySource.tuio).toBe(1);

      detach();
      input.dispose();
      return computeWallPulseStateHash(s);
    };

    const hashA = runScenario();
    const hashB = runScenario();
    expect(hashA).toBe(hashB);
  });

  it('handles start_sync, toggle_menu, and cancel_or_menu commands with matching cursor visibility', () => {
    const s = createWallPulseState();
    expect(s.menuOpen).toBe(false);
    expect(s.wantCursorVisible).toBe(false);

    // cancel_or_menu from idle opens 9-row ESC menu and shows OS cursor
    stepKeys(s, [], { uiActions: [{ kind: 'cancel_or_menu' }] });
    expect(s.menuOpen).toBe(true);
    expect(s.wantCursorVisible).toBe(true);
    expect(s.events).toContainEqual({ kind: 'cursor_visibility', visible: true });

    // cancel_or_menu again closes menu and hides OS cursor
    stepKeys(s, [], { uiActions: [{ kind: 'cancel_or_menu' }] });
    expect(s.menuOpen).toBe(false);
    expect(s.wantCursorVisible).toBe(false);
    expect(s.events).toContainEqual({ kind: 'cursor_visibility', visible: false });

    // toggle_menu opens and closes menu cleanly
    stepKeys(s, [], { uiActions: [{ kind: 'toggle_menu' }] });
    expect(s.menuOpen).toBe(true);
    expect(s.wantCursorVisible).toBe(true);
    stepKeys(s, [], { uiActions: [{ kind: 'toggle_menu' }] });
    expect(s.menuOpen).toBe(false);
    expect(s.wantCursorVisible).toBe(false);

    // start_sync launches Step 1 ChooseMount, then cancel_or_menu cancels wizard (does NOT open menu)
    stepKeys(s, [], { uiActions: [{ kind: 'start_sync' }] });
    expect(s.alignStep).toBe('choose_mount');
    expect(s.wantCursorVisible).toBe(true);

    stepKeys(s, [], { uiActions: [{ kind: 'cancel_or_menu' }] });
    expect(s.alignStep).toBe('none');
    expect(s.menuOpen).toBe(false);
    expect(s.wantCursorVisible).toBe(false);
    expect(s.events).toContainEqual({ kind: 'align_cancelled' });

    // cancel_or_menu also cancels active standalone background capture
    applyLidarBridgeEvent(s, {
      type: 'status',
      connected: true,
      port: 'AUTO',
      resolvedPort: 'COM4',
      baud: 256000,
      scanHz: 10,
      bgCaptured: false,
      bgProgress: 0,
      bgCapturing: false,
      mountSide: 0,
      wallWidthMm: 3000,
      wallHeightMm: 2000,
      alignStep: 'none',
      alignLockProgress: 0,
      lastMessage: 'OK',
    });
    stepKeys(s, ['Escape']);
    stepKeys(s, [], { uiActions: [{ kind: 'menu_row_click', row: 3 }] });
    expect(s.standaloneBgActive).toBe(true);

    stepKeys(s, [], { uiActions: [{ kind: 'cancel_or_menu' }] });
    expect(s.standaloneBgActive).toBe(false);
    expect(s.menuOpen).toBe(false);
    expect(s.events).toContainEqual({ kind: 'bg_capture_cancelled' });
  });

  it('syncs both flat and nested SensorHub host-state schemas (debugOverlayEnabled + tuioStatus)', () => {
    const s = createWallPulseState();

    // Nested Hub schema (`debugOverlayEnabled` + `tuioStatus`)
    applyHostState(s, {
      debugOverlayEnabled: true,
      tuioStatus: {
        enabled: true,
        listening: true,
        udpPort: 4123,
        packetsReceived: 27,
        activeCursors: 3,
      },
    });
    expect(s.debugOverlay).toBe(true);
    expect(s.tuioEnabled).toBe(true);
    expect(s.tuioConnected).toBe(true);
    expect(s.tuioPort).toBe(4123);
    expect(s.tuioPackets).toBe(27);
    expect(s.tuioActiveCursors).toBe(3);
    expect(
      s.events.some(
        (e) => e.kind === 'lidar_cmd' && e.payload.cmd === 'set_debug_dots' && e.payload.enabled,
      ),
    ).toBe(true);

    // Flat schema (`debugOverlay` + flat TUIO fields)
    s.events.length = 0;
    applyHostState(s, {
      debugOverlay: false,
      tuioEnabled: false,
      tuioConnected: false,
      tuioPort: 3333,
      tuioPackets: 0,
      tuioActiveCursors: 0,
    });
    expect(s.debugOverlay).toBe(false);
    expect(s.tuioEnabled).toBe(false);
    expect(s.tuioConnected).toBe(false);
    expect(s.tuioPort).toBe(3333);
    expect(s.tuioPackets).toBe(0);
    expect(s.tuioActiveCursors).toBe(0);
    expect(
      s.events.some(
        (e) => e.kind === 'lidar_cmd' && e.payload.cmd === 'set_debug_dots' && !e.payload.enabled,
      ),
    ).toBe(true);
  });
});
