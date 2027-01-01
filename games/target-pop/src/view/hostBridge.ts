import type { WallInputDevice } from 'brought/wall';
import {
  GAME_ID,
  GAME_VERSION,
  clampNumber,
  formatDiagnosticsText,
  type MutableHostFlagsHandle,
  type TargetPopRenderSnapshot,
} from '../sim/index.ts';
import type { TargetPopAudioHandle } from './audio.ts';

export interface SensorHubBridgeOptions {
  readonly wallInput: WallInputDevice;
  readonly canvas: HTMLCanvasElement;
  readonly hostFlags: MutableHostFlagsHandle;
  readonly audio: TargetPopAudioHandle;
  readonly getSnapshot: () => TargetPopRenderSnapshot;
  readonly onReset: () => void;
}

export interface SensorHubBridgeHandle {
  readonly isEmbedded: boolean;
  dispose(): void;
}

export function attachSensorHubBridge(
  options: SensorHubBridgeOptions,
): SensorHubBridgeHandle {
  const { wallInput, canvas, hostFlags, audio, getSnapshot, onReset } = options;
  const isEmbedded = typeof window !== 'undefined' && window.parent !== window;

  const postToParent = (payload: Record<string, unknown>): void => {
    if (!isEmbedded) {
      return;
    }
    try {
      window.parent.postMessage(payload, '*');
    } catch {
      // Ignore cross-window teardown errors.
    }
  };

  // Pointer fallback: enabled by default standalone; controlled by SensorHub's mouseTestEnabled when embedded.
  const pointerHandle = wallInput.attachPointerFallback(canvas, {
    enabled: !isEmbedded,
    blurTarget: window,
  });

  // In-iframe pointer click echo so SensorHub's debug ring overlay reflects mouse test clicks.
  const onCanvasPointerDown = (event: PointerEvent): void => {
    if (!isEmbedded || !pointerHandle.isEnabled()) {
      return;
    }
    const pointerType = event.pointerType || 'mouse';
    if (pointerType === 'mouse' && event.button !== 0) {
      return;
    }
    const rect = canvas.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) {
      return;
    }
    const u = clampNumber((event.clientX - rect.left) / rect.width, 0, 1);
    const v = clampNumber((event.clientY - rect.top) / rect.height, 0, 1);
    postToParent({
      type: 'sensorhub:hit-echo',
      u,
      v,
      source: pointerType === 'touch' ? 'touch' : 'pointer',
    });
  };
  canvas.addEventListener('pointerdown', onCanvasPointerDown, { passive: true });

  const onMessage = (event: MessageEvent): void => {
    const raw = event.data;
    if (typeof raw !== 'object' || raw === null) {
      return;
    }
    const msg = raw as Record<string, unknown>;
    const type = msg.type;

    if (type === 'sensorhub:host-state') {
      if (typeof msg.overlayOpen === 'boolean') {
        hostFlags.setOverlayOpen(msg.overlayOpen);
      }
      if (typeof msg.kidsMode === 'boolean') {
        hostFlags.setKidsMode(msg.kidsMode);
      }
      if (typeof msg.soundEnabled === 'boolean') {
        audio.setSoundEnabled(msg.soundEnabled);
      }
      if (typeof msg.masterVolume === 'number' && Number.isFinite(msg.masterVolume)) {
        audio.setMasterVolume(msg.masterVolume);
      }
      if (typeof msg.mouseTestEnabled === 'boolean' && isEmbedded) {
        wallInput.setPointerFallbackEnabled(msg.mouseTestEnabled);
      }
      return;
    }

    if (type === 'sensorhub:command') {
      if (msg.command === 'reset') {
        onReset();
        return;
      }
      if (msg.command === 'get-diagnostics') {
        const snap = getSnapshot();
        postToParent({
          type: 'sensorhub:diagnostics',
          appId: GAME_ID,
          state: formatDiagnosticsText(snap),
          summary: {
            phase: snap.phase,
            score: snap.score,
            bestScore: snap.bestScore,
            hits: snap.hits,
            combo: snap.combo,
            bestCombo: snap.bestCombo,
            kidsMode: snap.effectiveKidsMode,
            activeTargets: snap.activeTargets,
            timeRemaining: Number(snap.timeRemainingSec.toFixed(2)),
          },
        });
      }
    }
  };

  window.addEventListener('message', onMessage);

  // Notify SensorHub host that Target Pop is mounted and ready to receive state & wall frames.
  postToParent({
    type: 'sensorhub:child-ready',
    appId: GAME_ID,
    version: GAME_VERSION,
  });

  const dispose = (): void => {
    window.removeEventListener('message', onMessage);
    canvas.removeEventListener('pointerdown', onCanvasPointerDown);
    pointerHandle.detach();
  };

  return {
    isEmbedded,
    dispose,
  };
}
