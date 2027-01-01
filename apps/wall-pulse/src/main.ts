/**
 * WallPulse browser & SensorHub iframe entrypoint powered by Brought Engine.
 *
 * Composes:
 * - `brought/wall` (`WallInput.create`, `attachPostMessage`, optional `attachTuioWebSocket`,
 *   optional `attachTuioBridge`, runtime-toggleable `attachPointerFallback`)
 * - `brought` (`FixedLoop.start`, `BrowserTickSource`, `createBroughtClock`)
 * - `brought/render` (`createBroughtRenderer`, PixiJS v8)
 * - `brought/audio` (`createBroughtAudioService({ disableAutoPause: true })`)
 * - Headless `src/sim/` (`createWallPulseState`, `stepWallPulse`)
 */
import { BrowserTickSource, FixedLoop, createBroughtClock } from 'brought';
import { WallInput, type TuioFrame } from 'brought/wall';
import {
  createWallPulseState,
  getDiagnosticsSnapshot,
  stepWallPulse,
  type SimEvent,
  type WallPulseKey,
  type WallPulseUiAction,
} from './sim/index.ts';
import {
  createSensorHubBridge,
  createWallPulseAudio,
  createWallPulseHud,
  createWallPulseStage,
} from './view/index.ts';

const CLOCK = createBroughtClock(60, 'WallPulse/Time');
const FIXED_DT_SEC = 1 / 60;

const CODE_TO_KEY: Readonly<Record<string, WallPulseKey>> = {
  KeyO: 'KeyO',
  Escape: 'Escape',
  Enter: 'Enter',
  NumpadEnter: 'Enter',
  Space: 'Space',
  Backspace: 'Backspace',
  Digit1: 'Digit1',
  Numpad1: 'Digit1',
  Digit2: 'Digit2',
  Numpad2: 'Digit2',
  Digit3: 'Digit3',
  Numpad3: 'Digit3',
  Digit4: 'Digit4',
  Numpad4: 'Digit4',
  KeyT: 'KeyT',
  KeyB: 'KeyB',
  KeyL: 'KeyL',
  KeyR: 'KeyR',
  KeyW: 'KeyW',
  KeyA: 'KeyA',
  KeyS: 'KeyS',
  KeyD: 'KeyD',
  KeyQ: 'KeyQ',
  KeyE: 'KeyE',
  ArrowUp: 'ArrowUp',
  ArrowDown: 'ArrowDown',
  ArrowLeft: 'ArrowLeft',
  ArrowRight: 'ArrowRight',
};

const PREVENT_DEFAULT_CODES = new Set([
  'Enter',
  'NumpadEnter',
  'Space',
  'ArrowUp',
  'ArrowDown',
  'ArrowLeft',
  'ArrowRight',
  'Backspace',
]);

interface DesktopTuioBridgeLike {
  readonly tuio?: {
    readonly onFrame: (cb: (frame: TuioFrame) => void) => () => void;
  };
}

async function bootstrap(): Promise<void> {
  const canvasHost = document.getElementById('canvas-host');
  const hudRoot = document.getElementById('hud-root');
  if (!canvasHost || !hudRoot) {
    throw new Error('Missing #canvas-host or #hud-root mount elements.');
  }

  const state = createWallPulseState();
  const stage = await createWallPulseStage(canvasHost);
  const audio = createWallPulseAudio();
  void audio.preload();

  const wallInput = WallInput.create({ defaultSource: 'lidar' });
  wallInput.attachPostMessage(window);

  // Optional direct TUIO WebSocket relay via `?tuioWs=ws://127.0.0.1:3334`
  const params = new URLSearchParams(window.location.search);
  const tuioWsUrl = params.get('tuioWs');
  if (tuioWsUrl) {
    wallInput.attachTuioWebSocket(tuioWsUrl, { source: 'tuio', reconnect: true });
  }

  // Optional direct Electron desktop TUIO bridge when launched standalone in Electron
  const desktopBridge = (window as unknown as { readonly broughtDesktop?: DesktopTuioBridgeLike })
    .broughtDesktop;
  if (desktopBridge?.tuio?.onFrame) {
    wallInput.attachTuioBridge(desktopBridge.tuio);
  }

  const pointerFallback = wallInput.attachPointerFallback(stage.canvas, {
    enabled: state.mouseTestEnabled,
    blurTarget: window,
  });

  const keysDown = new Set<WallPulseKey>();
  const keysPressedQueue: WallPulseKey[] = [];
  const uiActionsQueue: WallPulseUiAction[] = [];

  const enqueueUiAction = (action: WallPulseUiAction): void => {
    uiActionsQueue.push(action);
  };

  const dispatchSideEffects = (events: readonly SimEvent[]): void => {
    if (events.length === 0) return;

    stage.handleSimEvents(events, state);
    bridge.handleSimEvents(events, state);

    for (const ev of events) {
      switch (ev.kind) {
        case 'wall_hit':
          audio.playHitPop(ev.u);
          break;
        case 'align_point_locked':
        case 'align_step_changed':
        case 'align_cancelled':
        case 'bg_capture_start':
        case 'bg_capture_cancelled':
        case 'bg_capture_failed':
        case 'menu_toggle':
        case 'menu_adjust':
          audio.playUiConfirm();
          break;
        case 'menu_move':
          audio.playUiMove();
          break;
        case 'align_solved':
        case 'align_saved':
        case 'bg_capture_complete':
          audio.playCalibrateDone();
          break;
        default:
          break;
      }
    }
  };

  const bridge = createSensorHubBridge({
    state,
    onUiAction: enqueueUiAction,
    onReset: () => {
      state.totalHits = 0;
      state.hitsMouse = 0;
      state.hitsLidar = 0;
      state.hitsTuio = 0;
      state.ripples.length = 0;
      state.hasLastHit = false;
    },
    onLidarEventsApplied: () => {
      if (state.events.length > 0) {
        const drained = state.events.splice(0, state.events.length);
        dispatchSideEffects(drained);
      }
    },
  });

  const hud = createWallPulseHud(hudRoot, enqueueUiAction);

  const resolveKeyboardEventKey = (event: KeyboardEvent): WallPulseKey | undefined => {
    const byCode = CODE_TO_KEY[event.code];
    if (byCode) return byCode;
    if (event.key === 'o' || event.key === 'O') return 'KeyO';
    if (event.key === 'Escape') return 'Escape';
    return undefined;
  };

  const onKeyDown = (event: KeyboardEvent): void => {
    const mapped = resolveKeyboardEventKey(event);
    if (!mapped) return;

    if (PREVENT_DEFAULT_CODES.has(event.code)) {
      event.preventDefault();
    }

    if (!event.repeat) {
      keysPressedQueue.push(mapped);
    }
    keysDown.add(mapped);
  };

  const onKeyUp = (event: KeyboardEvent): void => {
    const mapped = resolveKeyboardEventKey(event);
    if (!mapped) return;
    keysDown.delete(mapped);
  };

  const onBlur = (): void => {
    keysDown.clear();
  };

  window.addEventListener('keydown', onKeyDown);
  window.addEventListener('keyup', onKeyUp);
  window.addEventListener('blur', onBlur);

  // Notify SensorHub host that WallPulse is mounted and ready
  bridge.sendReady();

  let lastRenderTimeMs = performance.now();

  const started = FixedLoop.start({
    source: BrowserTickSource.make(window),
    step: CLOCK.step,
    maxFrameSeconds: 0.25,
    maxStepsPerFrame: 5,
    update: () => {
      const allowPointer =
        state.mouseTestEnabled &&
        !state.menuOpen &&
        !state.hostOverlayOpen &&
        state.alignStep !== 'choose_mount';
      pointerFallback.setEnabled(allowPointer);

      const wallSnapshot = wallInput.snapshot();
      const { width, height } = stage.getViewportSize();

      const pressedSnapshot = new Set<WallPulseKey>();
      if (keysPressedQueue.length > 0) {
        const spillover: WallPulseKey[] = [];
        for (const key of keysPressedQueue) {
          if (pressedSnapshot.has(key)) {
            spillover.push(key);
          } else {
            pressedSnapshot.add(key);
          }
        }
        keysPressedQueue.length = 0;
        for (const key of spillover) {
          keysPressedQueue.push(key);
        }
      }
      const actionsSnapshot = uiActionsQueue.splice(0, uiActionsQueue.length);

      stepWallPulse(
        state,
        {
          wall: wallSnapshot,
          keysPressed: pressedSnapshot,
          keysDown,
          uiActions: actionsSnapshot,
          viewportWidth: width,
          viewportHeight: height,
        },
        FIXED_DT_SEC,
      );

      audio.syncSettings(state.soundEnabled, state.masterVolume);

      if (state.events.length > 0) {
        const drained = state.events.splice(0, state.events.length);
        dispatchSideEffects(drained);
      }

      return { ok: true as const, value: undefined };
    },
    render: () => {
      const nowMs = performance.now();
      const dtSec = Math.min(0.1, Math.max(0.001, (nowMs - lastRenderTimeMs) / 1000));
      lastRenderTimeMs = nowMs;

      stage.syncAndRender(state, dtSec);
      hud.sync(state);
    },
    onFailure: (failure) => {
      console.error('[WallPulse] Simulation tick failed:', failure);
    },
  });

  if (!started.ok) {
    throw new Error(`Failed to start WallPulse fixed-step loop: ${JSON.stringify(started.error)}`);
  }
  const loop = started.value;

  // Expose lightweight read-only diagnostic hook for debugging/inspection
  (window as unknown as Record<string, unknown>).__WALLPULSE_DIAGNOSTICS__ = () =>
    getDiagnosticsSnapshot(state);

  // Initial paint immediately on load
  stage.syncAndRender(state, FIXED_DT_SEC);
  hud.sync(state);

  window.addEventListener('beforeunload', () => {
    loop.stop();
    window.removeEventListener('keydown', onKeyDown);
    window.removeEventListener('keyup', onKeyUp);
    window.removeEventListener('blur', onBlur);
    bridge.dispose();
    hud.dispose();
    wallInput.dispose();
    audio.dispose();
    stage.dispose();
  });
}

void bootstrap();
