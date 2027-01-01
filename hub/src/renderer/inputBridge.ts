import { WallInput, type WallInputDevice, type WallPoint, type WallPointSource } from 'brought/wall';
import type {
  HubSettings,
  LidarBridgeEvent,
  LidarHitItem,
  LidarSidecarState,
  TuioBridgeStatus,
  TuioFrame,
} from '../shared/types.js';

export type DebugHitSource = 'lidar' | 'tuio' | 'pointer';

export interface UnifiedWallHit {
  readonly u: number;
  readonly v: number;
  readonly source: DebugHitSource;
}

function clamp01(v: number): number {
  if (!Number.isFinite(v)) return 0;
  if (v < 0) return 0;
  if (v > 1) return 1;
  return v;
}

/**
 * Builds the exact `postMessage` envelope consumed by `WallInput.attachPostMessage()`
 * in `brought/wall` for an atomic TUIO 1.1 frame.
 */
export function createTuioPostMessage(frame: TuioFrame): {
  readonly type: 'brought:tuio-frame';
  readonly source: 'tuio';
  readonly frame: TuioFrame;
} {
  return {
    type: 'brought:tuio-frame',
    source: 'tuio',
    frame,
  };
}

/**
 * Builds the exact `postMessage` envelope consumed by `WallInput.attachPostMessage()`
 * in `brought/wall` for a batch of RPLIDAR hits (converting `{ u, v }` -> `{ x, y }`).
 */
export function createLidarHitsPostMessage(hits: readonly LidarHitItem[]): {
  readonly type: 'brought:wall-frame';
  readonly source: 'lidar';
  readonly hits: readonly { readonly x: number; readonly y: number; readonly source: WallPointSource }[];
} {
  return {
    type: 'brought:wall-frame',
    source: 'lidar',
    hits: hits.map((h) => ({
      x: clamp01(h.u),
      y: clamp01(h.v),
      source: h.source === 'mouse' ? 'pointer' : 'lidar',
    })),
  };
}

/**
 * Builds a single-hit `postMessage` envelope for `WallInput.attachPostMessage()`.
 */
export function createSingleHitPostMessage(
  u: number,
  v: number,
  source: WallPointSource = 'pointer',
): {
  readonly type: 'brought:wall-frame';
  readonly source: WallPointSource;
  readonly hit: { readonly x: number; readonly y: number; readonly source: WallPointSource };
} {
  return {
    type: 'brought:wall-frame',
    source,
    hit: {
      x: clamp01(u),
      y: clamp01(v),
      source,
    },
  };
}

/**
 * Builds the `sensorhub:host-state` message sent from SensorHub to embedded games and WallPulse.
 * Sends both nested `tuioStatus` and flat TUIO fields, plus both `debugOverlay` and
 * `debugOverlayEnabled`, so every consumer stays in sync.
 */
export function createHostStateMessage(params: {
  readonly overlayOpen: boolean;
  readonly settings: HubSettings;
  readonly cursorVisible: boolean;
  readonly tuioStatus: TuioBridgeStatus;
  readonly lidarState: LidarSidecarState;
}): Record<string, unknown> {
  const tuioEnabled = Boolean(params.tuioStatus.enabled);
  const tuioConnected = Boolean(params.tuioStatus.enabled && params.tuioStatus.listening);
  const tuioPort = params.tuioStatus.udpPort ?? params.settings.tuioPort;
  const tuioPackets = Math.max(0, Math.round(params.tuioStatus.packetsReceived));
  const tuioActiveCursors = Math.max(0, Math.round(params.tuioStatus.activeCursors));

  return {
    type: 'sensorhub:host-state',
    overlayOpen: params.overlayOpen,
    soundEnabled: params.settings.soundEnabled,
    masterVolume: params.settings.masterVolume,
    mouseTestEnabled: params.settings.mouseTestClickEnabled,
    kidsMode: params.settings.kidsMode,
    debugOverlay: params.settings.debugOverlayEnabled,
    debugOverlayEnabled: params.settings.debugOverlayEnabled,
    showCrosshairs: params.settings.showCrosshairs,
    cursorVisible: params.cursorVisible,
    tuioEnabled,
    tuioConnected,
    tuioPort,
    tuioPackets,
    tuioActiveCursors,
    tuioStatus: params.tuioStatus,
    lidarStatus: params.lidarState.status,
    calibration: params.lidarState.calibration,
    ports: params.lidarState.ports,
  };
}

export function createLidarEventMessage(event: LidarBridgeEvent): {
  readonly type: 'sensorhub:lidar-event';
  readonly event: LidarBridgeEvent;
} {
  return {
    type: 'sensorhub:lidar-event',
    event,
  };
}

export type SensorHubChildCommand =
  | 'get-diagnostics'
  | 'reset'
  | 'start-sync'
  | 'toggle-menu'
  | 'cancel-or-menu';

export function createCommandMessage(command: SensorHubChildCommand): {
  readonly type: 'sensorhub:command';
  readonly command: SensorHubChildCommand;
} {
  return {
    type: 'sensorhub:command',
    command,
  };
}

/**
 * Decides whether a TUIO status update should be forwarded to an active embedded child
 * via `sensorhub:host-state`. State transitions push immediately; ongoing packet count
 * updates are throttled cleanly.
 */
export function shouldPushTuioStatusToChild(
  prev: TuioBridgeStatus,
  next: TuioBridgeStatus,
  lastSentAtMs: number,
  nowMs: number,
  minIntervalMs = 500,
): boolean {
  if (
    prev.enabled !== next.enabled ||
    prev.listening !== next.listening ||
    prev.udpPort !== next.udpPort ||
    prev.activeCursors !== next.activeCursors ||
    (prev.packetsReceived > 0) !== (next.packetsReceived > 0)
  ) {
    return true;
  }
  if (prev.packetsReceived !== next.packetsReceived && nowMs - lastSentAtMs >= minIntervalMs) {
    return true;
  }
  return false;
}

/**
 * Maps parent-level fallback keys in WallPulse mode to `sensorhub:command` names so
 * `O` and `Escape` never silently drop even if the parent Hub document temporarily held focus.
 */
export function resolveWallPulseFallbackCommand(
  code: string,
  key: string,
): 'start-sync' | 'cancel-or-menu' | null {
  if (code === 'KeyO' || key === 'o' || key === 'O') {
    return 'start-sync';
  }
  if (code === 'Escape' || key === 'Escape') {
    return 'cancel-or-menu';
  }
  return null;
}

function mapWallSourceToDebug(source: WallPointSource): DebugHitSource {
  if (source === 'tuio') return 'tuio';
  if (source === 'lidar') return 'lidar';
  return 'pointer';
}

/**
 * Unified SensorHub wall input router built on `WallInput.create()` from `brought/wall`.
 * Tracks TUIO session diffs so only fresh `down` impacts trigger Launcher UI buttons or debug rings,
 * while simultaneously handling RPLIDAR and Mouse Test hits through one consistent pipeline.
 */
export class HubInputUnifier {
  private readonly wall: WallInputDevice;

  constructor() {
    this.wall = WallInput.create({ clampCoords: true, defaultSource: 'lidar' });
  }

  public ingestTuioFrame(frame: TuioFrame): UnifiedWallHit[] {
    this.wall.pushTuioFrame(frame, 'tuio');
    return this.drainPressed();
  }

  public ingestLidarHits(hits: readonly LidarHitItem[]): UnifiedWallHit[] {
    for (const h of hits) {
      this.wall.pushHit(h.u, h.v, h.source === 'mouse' ? 'pointer' : 'lidar');
    }
    return this.drainPressed();
  }

  public ingestMouseHit(u: number, v: number): UnifiedWallHit[] {
    this.wall.pushHit(u, v, 'pointer');
    return this.drainPressed();
  }

  private drainPressed(): UnifiedWallHit[] {
    const snap = this.wall.snapshot();
    return snap.pressed.map((pt: WallPoint) => ({
      u: pt.x,
      v: pt.y,
      source: mapWallSourceToDebug(pt.source),
    }));
  }

  public clear(): void {
    this.wall.clear();
    this.wall.snapshot();
  }

  public dispose(): void {
    this.wall.dispose();
  }
}

export interface HitTargetRect {
  readonly id: string;
  readonly left: number;
  readonly top: number;
  readonly right: number;
  readonly bottom: number;
}

/**
 * Pure normalized `(u, v)` -> viewport rect hit-test helper for Launcher wall-hittable buttons/cards.
 */
export function findHitTargetAtNormalized(
  u: number,
  v: number,
  viewportWidth: number,
  viewportHeight: number,
  targets: readonly HitTargetRect[],
): string | null {
  if (viewportWidth <= 0 || viewportHeight <= 0) {
    return null;
  }
  const px = clamp01(u) * viewportWidth;
  const py = clamp01(v) * viewportHeight;
  for (const target of targets) {
    if (px >= target.left && px <= target.right && py >= target.top && py <= target.bottom) {
      return target.id;
    }
  }
  return null;
}
