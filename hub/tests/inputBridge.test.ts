import { WallInput, type TuioFrame, type WallMessageEventLike } from 'brought/wall';
import { describe, expect, it } from 'vitest';
import { parseLidarNdjsonLine } from '../src/main/lidarSidecar.js';
import {
  createCommandMessage,
  createHostStateMessage,
  createLidarHitsPostMessage,
  createSingleHitPostMessage,
  createTuioPostMessage,
  findHitTargetAtNormalized,
  HubInputUnifier,
  resolveWallPulseFallbackCommand,
  shouldPushTuioStatusToChild,
} from '../src/renderer/inputBridge.js';
import type { HubSettings, LidarSidecarState, TuioBridgeStatus } from '../src/shared/types.js';

function createMockWindowTarget() {
  const listeners = new Set<(event: WallMessageEventLike) => void>();
  return {
    addEventListener(_type: 'message', listener: (event: WallMessageEventLike) => void) {
      listeners.add(listener);
    },
    removeEventListener(_type: 'message', listener: (event: WallMessageEventLike) => void) {
      listeners.delete(listener);
    },
    dispatch(data: unknown) {
      for (const listener of listeners) {
        listener({ data, origin: 'brought://hub' });
      }
    },
  };
}

describe('TUIO + RPLIDAR + Mouse unification & WallInput.attachPostMessage() interop', () => {
  it('delivers TUIO, RPLIDAR, and Mouse envelopes byte-for-byte into brought/wall WallInput.attachPostMessage()', () => {
    const mockWin = createMockWindowTarget();
    const childWall = WallInput.create({ clampCoords: true });
    childWall.attachPostMessage(mockWin);

    // 1. Forward TUIO 1.1 frame from SensorHub -> child iframe
    const tuioFrame: TuioFrame = {
      profile: '/tuio/2Dcur',
      fseq: 101,
      source: 'tuio-sim',
      timestamp: 1000,
      cursors: [
        { sessionId: 7, x: 0.25, y: 0.6, vx: 0, vy: 0, accel: 0 },
        { sessionId: 8, x: 0.75, y: 0.4, vx: 0, vy: 0, accel: 0 },
      ],
      objects: [],
      blobs: [],
    };
    mockWin.dispatch(createTuioPostMessage(tuioFrame));

    // 2. Forward RPLIDAR multi-ball hits in the exact same tick window
    mockWin.dispatch(
      createLidarHitsPostMessage([
        { id: 1, u: 0.5, v: 0.5, source: 'lidar', timestampMs: 1001 },
        { id: 2, u: 0.82, v: 0.31, source: 'synthetic', timestampMs: 1002 },
      ]),
    );

    // 3. Forward single Mouse Test Click hit
    mockWin.dispatch(createSingleHitPostMessage(0.15, 0.85, 'pointer'));

    const snap = childWall.snapshot();
    expect(snap.used).toBe(true);
    expect(snap.fseq).toBe(101);
    expect(snap.pressed).toHaveLength(5);

    const sources = snap.pressed.map((p) => p.source);
    expect(sources).toEqual(['tuio', 'tuio', 'lidar', 'lidar', 'pointer']);
    expect(snap.pressed[2]).toMatchObject({ x: 0.5, y: 0.5, phase: 'down', source: 'lidar' });
    expect(snap.pressed[4]).toMatchObject({ x: 0.15, y: 0.85, phase: 'down', source: 'pointer' });

    // Sub-frame hits (lidar + pointer) also emit released edges cleanly without being dropped
    expect(snap.released).toHaveLength(3);
    expect(snap.activeCount).toBe(2); // the 2 active TUIO cursors remain active

    childWall.dispose();
  });

  it('HubInputUnifier deduplicates held TUIO sessions and emits only fresh down impacts', () => {
    const unifier = new HubInputUnifier();

    const frame1: TuioFrame = {
      profile: '/tuio/2Dcur',
      fseq: 1,
      source: null,
      timestamp: 10,
      cursors: [{ sessionId: 42, x: 0.3, y: 0.7, vx: 0, vy: 0, accel: 0 }],
      objects: [],
      blobs: [],
    };
    const frame2: TuioFrame = {
      ...frame1,
      fseq: 2,
      cursors: [{ sessionId: 42, x: 0.31, y: 0.7, vx: 0.1, vy: 0, accel: 0 }],
    };

    expect(unifier.ingestTuioFrame(frame1)).toEqual([{ u: 0.3, v: 0.7, source: 'tuio' }]);
    // Moving an already-held cursor must NOT re-trigger a Launcher button click!
    expect(unifier.ingestTuioFrame(frame2)).toEqual([]);

    const lidarHits = unifier.ingestLidarHits([
      { id: 10, u: 0.6, v: 0.4, source: 'lidar', timestampMs: 20 },
    ]);
    expect(lidarHits).toEqual([{ u: 0.6, v: 0.4, source: 'lidar' }]);

    unifier.dispose();
  });

  it('parses LidarBridge.exe NDJSON stdout lines per contract #70', () => {
    const hitsEv = parseLidarNdjsonLine(
      '{"type":"hits","hits":[{"id":1,"u":0.35,"v":0.65,"source":"lidar","timestampMs":12345}]}',
    );
    expect(hitsEv?.type).toBe('hits');
    if (hitsEv?.type === 'hits') {
      expect(hitsEv.hits[0]).toMatchObject({ id: 1, u: 0.35, v: 0.65, source: 'lidar' });
    }

    const statusEv = parseLidarNdjsonLine(
      '{"type":"status","connected":true,"port":"AUTO","resolvedPort":"COM4","baud":256000,"scanHz":10.2,"bgCaptured":true,"bgProgress":1,"bgCapturing":false,"mountSide":2,"wallWidthMm":3000,"wallHeightMm":2000,"alignStep":"none","alignLockProgress":0,"lastMessage":"OK"}',
    );
    expect(statusEv?.type).toBe('status');

    expect(parseLidarNdjsonLine('not json')).toBeNull();
    expect(parseLidarNdjsonLine('{"type":"unknown"}')).toBeNull();
  });

  it('maps normalized wall hits to Launcher card hit targets accurately', () => {
    const targets = [
      { id: 'play:target-pop', left: 100, top: 200, right: 420, bottom: 500 },
      { id: 'wallpulse', left: 800, top: 20, right: 1050, bottom: 70 },
    ];

    expect(findHitTargetAtNormalized(0.2, 0.5, 1280, 720, targets)).toBe('play:target-pop');
    expect(findHitTargetAtNormalized(0.7, 0.05, 1280, 720, targets)).toBe('wallpulse');
    expect(findHitTargetAtNormalized(0.95, 0.95, 1280, 720, targets)).toBeNull();
  });

  it('builds sensorhub:host-state with both debugOverlay aliases and both flat + nested TUIO fields', () => {
    const settings: HubSettings = {
      schemaVersion: 1,
      mouseCursorVisible: false,
      mouseTestClickEnabled: true,
      kidsMode: false,
      soundEnabled: true,
      masterVolume: 0.85,
      tuioEnabled: true,
      tuioPort: 3333,
      tuioWsRelayEnabled: false,
      tuioWsPort: 3334,
      lidarPort: 'AUTO',
      debugOverlayEnabled: true,
      showCrosshairs: true,
      displayIndex: -1,
      borderlessFullscreen: true,
      catalogUrl: '',
      feedbackEndpointUrl: '',
      feedbackAppId: 'sensorhub',
    };
    const tuioStatus: TuioBridgeStatus = {
      enabled: true,
      listening: true,
      udpPort: 3333,
      udpHost: '0.0.0.0',
      wsPort: null,
      packetsReceived: 12,
      framesEmitted: 12,
      activeCursors: 2,
      lastFrameAt: 123456,
    };
    const lidarState: LidarSidecarState = {
      available: true,
      running: true,
      disabled: false,
      binaryPath: null,
      status: null,
      calibration: null,
      ports: ['AUTO'],
      lastError: null,
    };

    const msg = createHostStateMessage({
      overlayOpen: false,
      settings,
      cursorVisible: false,
      tuioStatus,
      lidarState,
    });

    expect(msg).toMatchObject({
      type: 'sensorhub:host-state',
      debugOverlay: true,
      debugOverlayEnabled: true,
      tuioEnabled: true,
      tuioConnected: true,
      tuioPort: 3333,
      tuioPackets: 12,
      tuioActiveCursors: 2,
      tuioStatus,
    });

    const disabledMsg = createHostStateMessage({
      overlayOpen: false,
      settings: { ...settings, debugOverlayEnabled: false, tuioEnabled: false, tuioPort: 4444 },
      cursorVisible: true,
      tuioStatus: { ...tuioStatus, enabled: false, listening: false, udpPort: null, packetsReceived: 0, activeCursors: 0 },
      lidarState,
    });
    expect(disabledMsg).toMatchObject({
      debugOverlay: false,
      debugOverlayEnabled: false,
      tuioEnabled: false,
      tuioConnected: false,
      tuioPort: 4444,
      tuioPackets: 0,
      tuioActiveCursors: 0,
    });
  });

  it('pushes TUIO status to child on transitions and throttles steady packet increments', () => {
    const base: TuioBridgeStatus = {
      enabled: true,
      listening: true,
      udpPort: 3333,
      udpHost: '0.0.0.0',
      wsPort: null,
      packetsReceived: 0,
      framesEmitted: 0,
      activeCursors: 0,
      lastFrameAt: null,
    };

    // Unchanged status -> do not push
    expect(shouldPushTuioStatusToChild(base, { ...base }, 1000, 1200, 500)).toBe(false);
    // 0 -> >0 packets transition -> push immediately even within throttle window
    expect(
      shouldPushTuioStatusToChild(base, { ...base, packetsReceived: 1 }, 1000, 1050, 500),
    ).toBe(true);
    // Listening / port / activeCursors / enabled transitions -> push immediately
    expect(shouldPushTuioStatusToChild(base, { ...base, listening: false }, 1000, 1050, 500)).toBe(true);
    expect(shouldPushTuioStatusToChild(base, { ...base, udpPort: 4000 }, 1000, 1050, 500)).toBe(true);
    expect(shouldPushTuioStatusToChild(base, { ...base, activeCursors: 1 }, 1000, 1050, 500)).toBe(true);
    expect(shouldPushTuioStatusToChild(base, { ...base, enabled: false }, 1000, 1050, 500)).toBe(true);

    // Ongoing packet count change -> throttled until minIntervalMs elapses
    const active = { ...base, packetsReceived: 5 };
    expect(
      shouldPushTuioStatusToChild(active, { ...active, packetsReceived: 6 }, 1000, 1200, 500),
    ).toBe(false);
    expect(
      shouldPushTuioStatusToChild(active, { ...active, packetsReceived: 6 }, 1000, 1600, 500),
    ).toBe(true);
  });

  it('maps WallPulse fallback keys to sensorhub:command envelopes', () => {
    expect(resolveWallPulseFallbackCommand('KeyO', 'o')).toBe('start-sync');
    expect(resolveWallPulseFallbackCommand('KeyO', 'O')).toBe('start-sync');
    expect(resolveWallPulseFallbackCommand('', 'o')).toBe('start-sync');
    expect(resolveWallPulseFallbackCommand('Escape', 'Escape')).toBe('cancel-or-menu');
    expect(resolveWallPulseFallbackCommand('Space', ' ')).toBeNull();

    expect(createCommandMessage('start-sync')).toEqual({
      type: 'sensorhub:command',
      command: 'start-sync',
    });
    expect(createCommandMessage('cancel-or-menu')).toEqual({
      type: 'sensorhub:command',
      command: 'cancel-or-menu',
    });
    expect(createCommandMessage('toggle-menu')).toEqual({
      type: 'sensorhub:command',
      command: 'toggle-menu',
    });
  });
});
