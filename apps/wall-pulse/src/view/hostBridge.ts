/**
 * SensorHub parent-iframe `postMessage` bridge for WallPulse.
 *
 * - Emits `{ type: 'sensorhub:child-ready', appId: 'wall-pulse', version: '0.2.0' }`.
 * - Receives `{ type: 'sensorhub:host-state', ... }`, `{ type: 'sensorhub:lidar-event', event }`,
 *   `{ type: 'sensorhub:command', command }`.
 * - Sends `{ type: 'sensorhub:lidar-cmd', payload }`, `{ type: 'sensorhub:cursor', visible }`,
 *   `{ type: 'sensorhub:nav', action }`, `{ type: 'sensorhub:diagnostics', ... }`,
 *   `{ type: 'sensorhub:hit-echo', ... }`.
 * - Also degrades cleanly when running standalone in browser/Playwright without a parent Hub.
 */
import {
  WALLPULSE_VERSION,
  applyHostState,
  applyLidarBridgeEvent,
  getDiagnosticsSnapshot,
  type LidarBridgeCommand,
  type LidarBridgeEvent,
  type SensorHubHostState,
  type SensorHubOutgoingMessage,
  type SimEvent,
  type WallPulseState,
  type WallPulseUiAction,
} from '../sim/index.ts';

interface BroughtDesktopCursorLike {
  readonly setCursorVisible?: (visible: boolean) => void;
  readonly quit?: () => void;
}

export interface SensorHubBridge {
  readonly embedded: boolean;
  sendReady(): void;
  sendLidarCmd(payload: LidarBridgeCommand): void;
  sendCursorVisible(visible: boolean): void;
  sendNav(action: 'return-to-hub' | 'quit'): void;
  sendHitEcho(u: number, v: number): void;
  sendDiagnostics(state: WallPulseState): void;
  handleSimEvents(events: readonly SimEvent[], state: WallPulseState): void;
  dispose(): void;
}

function isObjectRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null;
}

export function createSensorHubBridge(options: {
  readonly state: WallPulseState;
  readonly onUiAction: (action: WallPulseUiAction) => void;
  readonly onReset?: () => void;
  readonly onLidarEventsApplied?: () => void;
}): SensorHubBridge {
  const { state, onUiAction, onReset, onLidarEventsApplied } = options;

  let embedded = false;
  try {
    embedded = window.parent !== null && window.parent !== window;
  } catch {
    embedded = true;
  }
  if (!embedded) {
    const params = new URLSearchParams(window.location.search);
    if (params.get('embedded') === '1') {
      embedded = true;
    }
  }
  state.embeddedInHub = embedded;

  const postToHost = (msg: SensorHubOutgoingMessage): void => {
    if (!embedded) return;
    try {
      window.parent.postMessage(msg, '*');
    } catch {
      // Ignore cross-origin / detached parent errors cleanly.
    }
  };

  const getDesktop = (): BroughtDesktopCursorLike | null => {
    const win = window as unknown as { readonly broughtDesktop?: BroughtDesktopCursorLike };
    return win.broughtDesktop ?? null;
  };

  const sendReady = (): void => {
    postToHost({
      type: 'sensorhub:child-ready',
      appId: 'wall-pulse',
      version: WALLPULSE_VERSION,
    });
  };

  const sendLidarCmd = (payload: LidarBridgeCommand): void => {
    postToHost({
      type: 'sensorhub:lidar-cmd',
      payload,
    });
  };

  const sendCursorVisible = (visible: boolean): void => {
    postToHost({
      type: 'sensorhub:cursor',
      visible,
    });
    try {
      getDesktop()?.setCursorVisible?.(visible);
    } catch {
      // Ignore optional desktop bridge errors.
    }
  };

  const sendNav = (action: 'return-to-hub' | 'quit'): void => {
    postToHost({
      type: 'sensorhub:nav',
      action,
    });
    if (action === 'quit' && !embedded) {
      try {
        getDesktop()?.quit?.();
      } catch {
        // Ignore in plain browser mode.
      }
    }
  };

  const sendHitEcho = (u: number, v: number): void => {
    postToHost({
      type: 'sensorhub:hit-echo',
      u,
      v,
      source: 'pointer',
    });
  };

  const sendDiagnostics = (currentState: WallPulseState): void => {
    postToHost({
      type: 'sensorhub:diagnostics',
      appId: 'wall-pulse',
      version: WALLPULSE_VERSION,
      state: getDiagnosticsSnapshot(currentState),
    });
  };

  const onMessage = (event: MessageEvent): void => {
    const data = event.data;
    if (!isObjectRecord(data) || typeof data.type !== 'string') {
      return;
    }

    switch (data.type) {
      case 'sensorhub:host-state': {
        applyHostState(state, data as unknown as SensorHubHostState);
        onLidarEventsApplied?.();
        break;
      }

      case 'sensorhub:lidar-event': {
        if (isObjectRecord(data.event) && typeof data.event.type === 'string') {
          applyLidarBridgeEvent(state, data.event as unknown as LidarBridgeEvent);
          onLidarEventsApplied?.();
        }
        break;
      }

      case 'sensorhub:command': {
        const cmd = data.command;
        if (cmd === 'get-diagnostics') {
          sendDiagnostics(state);
        } else if (cmd === 'start-sync' || cmd === 'align-begin') {
          onUiAction({ kind: 'start_sync' });
        } else if (cmd === 'toggle-menu') {
          onUiAction({ kind: 'toggle_menu' });
        } else if (cmd === 'cancel-or-menu') {
          onUiAction({ kind: 'cancel_or_menu' });
        } else if (cmd === 'reset') {
          onReset?.();
        }
        break;
      }

      default:
        break;
    }
  };

  window.addEventListener('message', onMessage);

  const handleSimEvents = (events: readonly SimEvent[], currentState: WallPulseState): void => {
    for (const ev of events) {
      switch (ev.kind) {
        case 'lidar_cmd':
          sendLidarCmd(ev.payload);
          break;
        case 'cursor_visibility':
          sendCursorVisible(ev.visible);
          break;
        case 'nav_action':
          sendNav(ev.action);
          break;
        case 'wall_hit':
          if (ev.source === 'mouse' && currentState.embeddedInHub) {
            sendHitEcho(ev.u, ev.v);
          }
          break;
        default:
          break;
      }
    }
  };

  const dispose = (): void => {
    window.removeEventListener('message', onMessage);
  };

  return {
    embedded,
    sendReady,
    sendLidarCmd,
    sendCursorVisible,
    sendNav,
    sendHitEcho,
    sendDiagnostics,
    handleSimEvents,
    dispose,
  };
}
