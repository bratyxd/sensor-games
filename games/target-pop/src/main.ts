import {
  Debug,
  Events,
  FixedLoop,
  Inspector,
  defineGameConfig,
  getDesktopBridge,
  type BroughtGameConfig,
} from 'brought';
import { BrowserHostClock, BrowserTickSource, Keyboard } from '@typeonce/ritmo-browser';
import { WallInput, type WallPointSource } from 'brought/wall';
import gameConfigJson from '../brought.config.json';
import {
  HostCommand,
  InspectTargetPop,
  STEP,
  SimEvent,
  createMutableHostFlags,
  makeTargetPopSimulation,
  targetPopKeyBindings,
  update,
  type TargetPopRenderSnapshot,
} from './sim/index.ts';
import {
  attachSensorHubBridge,
  createTargetPopAudio,
  createTargetPopScene,
  loadTargetPopTextures,
  loadTargetPopTuning,
} from './view/index.ts';

interface TargetPopDebugHook {
  getSnapshot(): TargetPopRenderSnapshot;
  pushHit(u: number, v: number, source?: WallPointSource): void;
  setHostFlags(flags: { overlayOpen?: boolean; kidsMode?: boolean }): void;
  reset(): void;
}

declare global {
  interface Window {
    __targetPopDebug?: TargetPopDebugHook;
  }
}

async function bootstrap(): Promise<void> {
  const container = document.getElementById('app');
  if (!container) {
    throw new Error('Missing #app root element');
  }

  const config = defineGameConfig(gameConfigJson as unknown as BroughtGameConfig);

  const [textures, tuning] = await Promise.all([
    loadTargetPopTextures(),
    loadTargetPopTuning(),
  ]);

  const audio = createTargetPopAudio();
  void audio.preload();

  const scene = await createTargetPopScene(container, config, textures);

  const wallInput = WallInput.create({
    clampCoords: true,
    defaultSource: 'lidar',
  });

  // 1. SensorHub iframe postMessage frames (`brought:wall-frame` / `brought:tuio-frame`)
  wallInput.attachPostMessage(window);

  // 2. Optional standalone Electron desktop TUIO bridge
  const desktopBridge = getDesktopBridge();
  if (desktopBridge?.tuio) {
    wallInput.attachTuioBridge(desktopBridge.tuio);
  }

  // 3. Optional TUIO WebSocket relay via `?tuioWs=ws://127.0.0.1:3334`
  const params = new URLSearchParams(window.location.search);
  const tuioWsUrl = params.get('tuioWs');
  if (tuioWsUrl) {
    wallInput.attachTuioWebSocket(tuioWsUrl);
  }

  const keyboard = Keyboard.actions(window, targetPopKeyBindings);
  const hostFlags = createMutableHostFlags({
    overlayOpen: false,
    kidsMode: params.get('kidsMode') === '1',
  });

  const runtime = makeTargetPopSimulation({
    wall: wallInput,
    keyboard,
    hostFlags,
    tuning,
    debug: import.meta.env.DEV
      ? Debug.enable({ hostClock: BrowserHostClock.make(window) })
      : undefined,
  });

  const simEventReader = Events.reader(runtime, SimEvent);

  const getSnapshot = (): TargetPopRenderSnapshot =>
    Inspector.run(runtime, InspectTargetPop);

  const sendReset = (): void => {
    Events.send(runtime, HostCommand, { kind: 'reset' });
  };

  const bridge = attachSensorHubBridge({
    wallInput,
    canvas: scene.canvas,
    hostFlags,
    audio,
    getSnapshot,
    onReset: sendReset,
  });

  window.__targetPopDebug = {
    getSnapshot,
    pushHit: (u, v, source = 'sim') => {
      wallInput.pushHit(u, v, source);
    },
    setHostFlags: (flags) => {
      if (flags.overlayOpen !== undefined) {
        hostFlags.setOverlayOpen(flags.overlayOpen);
      }
      if (flags.kidsMode !== undefined) {
        hostFlags.setKidsMode(flags.kidsMode);
      }
    },
    reset: sendReset,
  };

  // Render initial Title frame cleanly before loop ticks.
  scene.update(getSnapshot(), 1 / 60);
  scene.renderFrame();

  const started = FixedLoop.start({
    source: BrowserTickSource.make(window),
    step: STEP,
    maxFrameSeconds: 0.25,
    maxStepsPerFrame: 5,
    update: () => {
      const result = runtime.tick(update);
      if (result.ok) {
        for (const { value } of simEventReader.take()) {
          scene.handleEvent(value);
          audio.playEvent(value);
        }
      }
      return result;
    },
    render: (frame) => {
      scene.update(getSnapshot(), frame.elapsedSeconds);
      scene.renderFrame();
    },
    onFailure: (failure) => {
      console.error('Target Pop simulation tick failed:', failure);
    },
  });

  if (!started.ok) {
    throw new Error(
      `Failed to start Target Pop fixed-step loop: ${JSON.stringify(started.error)}`,
    );
  }

  const loop = started.value;

  window.addEventListener('beforeunload', () => {
    loop.stop();
    simEventReader.close();
    bridge.dispose();
    keyboard.dispose();
    wallInput.dispose();
    audio.dispose();
    scene.dispose();
  });
}

void bootstrap();
