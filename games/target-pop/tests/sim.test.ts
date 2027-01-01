import { Events, Inspector } from 'brought';
import {
  WallInput,
  type TuioFrame,
  type WallMessageEventLike,
  type WallPostMessageTarget,
} from 'brought/wall';
import { describe, expect, it } from 'vitest';
import {
  CYAN_KIDS_DRIFT_SCALE,
  DEFAULT_TUNING,
  HostCommand,
  InspectTargetPop,
  KIDS_BTN,
  PLAY_BTN,
  REPLAY_BTN,
  SIM_HZ,
  SimEvent,
  VIRTUAL_HEIGHT,
  computeMultiplier,
  computeStateHash,
  computeVisualTargetDiameterPx,
  computeWallButtonSizePx,
  createMutableHostFlags,
  createScriptedHostFlags,
  createScriptedKeyboard,
  formatDiagnosticsText,
  isInsideWallRect,
  makeTargetPopSimulation,
  parseTargetPopTuning,
  testCircleHit3x2,
  update,
  type TargetPopRenderSnapshot,
  type TargetPopSimEventPayload,
  type TargetPopTuning,
} from '../src/sim/index.ts';

function tickOnce(runtime: ReturnType<typeof makeTargetPopSimulation>): void {
  const res = runtime.tick(update);
  expect(res.ok).toBe(true);
}

function inspect(runtime: ReturnType<typeof makeTargetPopSimulation>): TargetPopRenderSnapshot {
  return Inspector.run(runtime, InspectTargetPop);
}

describe('Target Pop headless simulation', () => {
  it('runs full Title -> Playing -> RoundOver -> Play Again lifecycle (wall hits + Space/Enter fallback)', () => {
    const shortTuning: TargetPopTuning = {
      ...DEFAULT_TUNING,
      roundDurationSec: 6.0,
    };
    const wall = WallInput.create({ defaultSource: 'lidar' });
    const keyboard = createScriptedKeyboard([]);
    const runtime = makeTargetPopSimulation({
      wall,
      keyboard,
      tuning: shortTuning,
      seed: 0x12345678,
    });
    const evReader = Events.reader(runtime, SimEvent);

    expect(inspect(runtime).phase).toBe('Title');
    expect(inspect(runtime).activeTargets).toBe(0);

    // Wall hit on THROW TO PLAY (0.50, 0.58)
    wall.pushHit(PLAY_BTN.u, PLAY_BTN.v, 'lidar');
    tickOnce(runtime);

    let snap = inspect(runtime);
    expect(snap.phase).toBe('Playing');
    expect(snap.activeTargets).toBeGreaterThanOrEqual(3);
    expect(snap.targets.length).toBeGreaterThanOrEqual(3);
    expect(snap.targets.some((t) => t.kind === 'coral')).toBe(true);

    // Pop 3 targets in a row to reach x2 multiplier
    let prevScore = 0;
    for (let i = 0; i < 3; i++) {
      const target = snap.targets[0]!;
      wall.pushHit(target.u, target.v, 'lidar');
      tickOnce(runtime);
      snap = inspect(runtime);
      expect(snap.score).toBeGreaterThan(prevScore);
      prevScore = snap.score;
    }

    expect(snap.hits).toBe(3);
    expect(snap.combo).toBeGreaterThanOrEqual(3);
    expect(snap.multiplier).toBeGreaterThanOrEqual(2);
    const roundScore = snap.score;

    // Guaranteed miss in corner resets combo
    wall.pushHit(0.02, 0.02, 'pointer');
    tickOnce(runtime);
    snap = inspect(runtime);
    expect(snap.misses).toBe(1);
    expect(snap.combo).toBe(0);
    expect(snap.multiplier).toBe(1);

    // Advance until 6-second round ends and collect countdown ticks (5..1)
    const countdownTicks: number[] = [];
    let sawRoundEnd = false;
    for (let t = 0; t < 400; t++) {
      tickOnce(runtime);
      for (const { value } of evReader.take()) {
        if (value.kind === 'countdownTick') {
          countdownTicks.push(value.countdownSec);
        } else if (value.kind === 'roundEnded') {
          sawRoundEnd = true;
        }
      }
      if (inspect(runtime).phase === 'RoundOver') {
        break;
      }
    }

    snap = inspect(runtime);
    expect(snap.phase).toBe('RoundOver');
    expect(sawRoundEnd).toBe(true);
    expect(countdownTicks).toEqual([5, 4, 3, 2, 1]);
    expect(snap.activeTargets).toBe(0);
    expect(snap.bestScore).toBe(roundScore);

    // Throw ball at PLAY AGAIN (0.50, 0.74)
    wall.pushHit(REPLAY_BTN.u, REPLAY_BTN.v, 'tuio');
    tickOnce(runtime);
    snap = inspect(runtime);
    expect(snap.phase).toBe('Playing');
    expect(snap.score).toBe(0);
    expect(snap.bestScore).toBe(roundScore);
    expect(snap.activeTargets).toBeGreaterThanOrEqual(3);

    // SensorHub reset command returns cleanly to Title preserving bestScore
    Events.send(runtime, HostCommand, { kind: 'reset' });
    tickOnce(runtime);
    snap = inspect(runtime);
    expect(snap.phase).toBe('Title');
    expect(snap.activeTargets).toBe(0);
    expect(snap.bestScore).toBe(roundScore);

    evReader.close();

    // Keyboard Space/Enter fallback on Title
    const kbRuntime = makeTargetPopSimulation({
      keyboard: createScriptedKeyboard([{ frame: 0, press: ['start'] }]),
    });
    tickOnce(kbRuntime);
    expect(inspect(kbRuntime).phase).toBe('Playing');
  });

  it('consumes simultaneous multi-ball hits on the same tick from TUIO, LiDAR, and Pointer without double-popping', () => {
    const wall = WallInput.create({ defaultSource: 'lidar' });
    const listeners = new Set<(event: WallMessageEventLike) => void>();
    const fakeWindow: WallPostMessageTarget = {
      addEventListener: (_type, listener) => {
        listeners.add(listener);
      },
      removeEventListener: (_type, listener) => {
        listeners.delete(listener);
      },
    };
    const detachPm = wall.attachPostMessage(fakeWindow);

    const runtime = makeTargetPopSimulation({ wall, seed: 88888 });
    wall.pushHit(PLAY_BTN.u, PLAY_BTN.v, 'sim');
    tickOnce(runtime);

    const before = inspect(runtime);
    expect(before.targets.length).toBeGreaterThanOrEqual(3);
    const t0 = before.targets[0]!;
    const t1 = before.targets[1]!;
    const t2 = before.targets[2]!;

    // Fire 3 simultaneous balls on the SAME tick via 3 different transport paths:
    // 1. TUIO 1.1 frame -> hits t0
    const tuioFrame: TuioFrame = {
      profile: '/tuio/2Dcur',
      fseq: 42,
      source: 'test-tuio',
      timestamp: 1000,
      cursors: [{ sessionId: 7, x: t0.u, y: t0.v, vx: 0, vy: 0, accel: 0 }],
      objects: [],
      blobs: [],
    };
    wall.pushTuioFrame(tuioFrame, 'tuio');

    // 2. SensorHub postMessage (`brought:wall-frame`) -> hits t1 via lidar
    for (const listener of listeners) {
      listener({
        data: {
          type: 'brought:wall-frame',
          source: 'lidar',
          hit: { x: t1.u, y: t1.v, source: 'lidar' },
        },
      });
    }

    // 3. Direct pointer hit -> hits t2
    wall.pushHit(t2.u, t2.v, 'pointer');

    tickOnce(runtime);

    const after = inspect(runtime);
    expect(after.hits).toBe(3);
    expect(after.hitsTotal).toBe(4); // 1 play + 3 target hits
    expect(after.score).toBeGreaterThanOrEqual(300);
    expect(after.recentHits.slice(-3).map((h) => h.source)).toEqual([
      'tuio',
      'lidar',
      'pointer',
    ]);

    // Verify two simultaneous balls hitting the SAME target on one tick do NOT double-score it
    const targetSame = after.targets[0]!;
    const hitsBeforeDup = after.hits;
    wall.pushHit(targetSame.u, targetSame.v, 'tuio');
    wall.pushHit(targetSame.u, targetSame.v, 'lidar');
    tickOnce(runtime);
    const afterDup = inspect(runtime);
    expect(afterDup.hits).toBe(hitsBeforeDup + 1);
    expect(afterDup.misses).toBe(1);

    detachPm();
    wall.dispose();
  });

  it('enforces Kindergarten Mode bounds, enlarged hitboxes, extended lifetimes, and slower cyan drift', () => {
    const wall = WallInput.create();
    const hostFlags = createMutableHostFlags({ overlayOpen: false, kidsMode: false });
    const runtime = makeTargetPopSimulation({ wall, hostFlags, seed: 77777 });

    // Toggle KIDS MODE directly on wall Title button (0.50, 0.80)
    wall.pushHit(KIDS_BTN.u, KIDS_BTN.v, 'lidar');
    tickOnce(runtime);
    let snap = inspect(runtime);
    expect(snap.phase).toBe('Title');
    expect(snap.kidsOverride).toBe(true);
    expect(snap.effectiveKidsMode).toBe(true);

    // Start round via wall PLAY button
    wall.pushHit(PLAY_BTN.u, PLAY_BTN.v, 'lidar');
    tickOnce(runtime);

    const expectedMinRadius =
      DEFAULT_TUNING.goldRadiusU * DEFAULT_TUNING.kindergartenRadiusScale;
    const expectedMinLifetimeSteps = Math.round(
      DEFAULT_TUNING.goldLifetimeSec * DEFAULT_TUNING.kindergartenLifetimeScale * SIM_HZ,
    );
    const expectedCyanSpeed = DEFAULT_TUNING.cyanDriftSpeedU * CYAN_KIDS_DRIFT_SCALE;

    let sawCyan = false;
    for (let roundHit = 0; roundHit < 35; roundHit++) {
      snap = inspect(runtime);
      for (const t of snap.targets) {
        expect(t.v).toBeGreaterThanOrEqual(DEFAULT_TUNING.kindergartenMinV - 1e-6);
        expect(t.v).toBeLessThanOrEqual(DEFAULT_TUNING.kindergartenMaxV + 1e-6);
        expect(t.radiusU).toBeGreaterThanOrEqual(expectedMinRadius - 1e-6);
        expect(t.lifetimeSteps).toBeGreaterThanOrEqual(expectedMinLifetimeSteps);
        if (t.kind === 'cyan') {
          sawCyan = true;
          expect(Math.abs(t.velU)).toBeCloseTo(expectedCyanSpeed, 5);
        }
      }

      const target = snap.targets[0]!;
      wall.pushHit(target.u, target.v, 'sim');
      tickOnce(runtime);
    }

    expect(sawCyan).toBe(true);
    expect(inspect(runtime).hits).toBe(35);
    expect(inspect(runtime).effectiveKidsMode).toBe(true);
  });

  it('awards Gold +300 & +2 combo, applies multiplier tiers & 4.0s combo timeout, and bounces Cyan drift', () => {
    expect(computeMultiplier(0)).toBe(1);
    expect(computeMultiplier(2)).toBe(1);
    expect(computeMultiplier(3)).toBe(2);
    expect(computeMultiplier(6)).toBe(3);
    expect(computeMultiplier(10)).toBe(4);
    expect(computeMultiplier(15)).toBe(5);

    const goldOnlyTuning: TargetPopTuning = {
      ...DEFAULT_TUNING,
      goldSpawnChancePct: 80,
      cyanSpawnChancePct: 20,
      initialTargetCount: 5,
      maxActiveTargets: 5,
    };
    const wall = WallInput.create();
    const runtime = makeTargetPopSimulation({ wall, tuning: goldOnlyTuning, seed: 4242 });

    wall.pushHit(PLAY_BTN.u, PLAY_BTN.v, 'sim');
    tickOnce(runtime);

    // Find and hit a Gold target
    let goldTarget = inspect(runtime).targets.find((t) => t.kind === 'gold');
    for (let tries = 0; tries < 20 && !goldTarget; tries++) {
      const first = inspect(runtime).targets[0]!;
      wall.pushHit(first.u, first.v, 'sim');
      tickOnce(runtime);
      goldTarget = inspect(runtime).targets.find((t) => t.kind === 'gold');
    }
    expect(goldTarget).toBeDefined();

    // Reset combo with a miss first so Gold's exact +300 and +2 combo are isolated
    wall.pushHit(0.01, 0.01, 'sim');
    tickOnce(runtime);
    goldTarget = inspect(runtime).targets.find((t) => t.kind === 'gold')!;
    const scoreBeforeGold = inspect(runtime).score;

    wall.pushHit(goldTarget.u, goldTarget.v, 'lidar');
    tickOnce(runtime);
    const afterGold = inspect(runtime);
    expect(afterGold.combo).toBe(2);
    expect(afterGold.score - scoreBeforeGold).toBe(DEFAULT_TUNING.goldPoints);

    // Idle for 4.0s (240 ticks) -> combo decays to 0
    for (let t = 0; t < SIM_HZ * 4 + 2; t++) {
      tickOnce(runtime);
    }
    expect(inspect(runtime).combo).toBe(0);
    expect(inspect(runtime).multiplier).toBe(1);

    // Verify Cyan drift stays within [spawnMinU, spawnMaxU] and bounces cleanly
    const cyanTuning: TargetPopTuning = {
      ...DEFAULT_TUNING,
      goldSpawnChancePct: 0,
      cyanSpawnChancePct: 80,
      cyanDriftSpeedU: 0.35,
      cyanLifetimeSec: 20,
      initialTargetCount: 5,
    };
    const cyanWall = WallInput.create();
    const cyanRuntime = makeTargetPopSimulation({ wall: cyanWall, tuning: cyanTuning, seed: 999 });
    cyanWall.pushHit(PLAY_BTN.u, PLAY_BTN.v, 'sim');
    tickOnce(cyanRuntime);

    const initialCyan = inspect(cyanRuntime).targets.find((t) => t.kind === 'cyan')!;
    expect(initialCyan).toBeDefined();
    const initialSign = Math.sign(initialCyan.velU);
    let bounced = false;
    for (let t = 0; t < 240; t++) {
      tickOnce(cyanRuntime);
      const tracked = inspect(cyanRuntime).targets.find(
        (x) => x.targetId === initialCyan.targetId,
      );
      if (tracked) {
        expect(tracked.u).toBeGreaterThanOrEqual(cyanTuning.spawnMinU - 1e-6);
        expect(tracked.u).toBeLessThanOrEqual(cyanTuning.spawnMaxU + 1e-6);
        if (Math.sign(tracked.velU) === -initialSign) {
          bounced = true;
        }
      }
    }
    expect(bounced).toBe(true);
  });

  it('freezes timer, spawns, and suppresses all hits while overlayOpen is true', () => {
    const wall = WallInput.create();
    const hostFlags = createMutableHostFlags({ overlayOpen: false, kidsMode: false });
    const runtime = makeTargetPopSimulation({ wall, hostFlags, seed: 314159 });

    wall.pushHit(PLAY_BTN.u, PLAY_BTN.v, 'lidar');
    tickOnce(runtime);

    const before = inspect(runtime);
    const hashBefore = computeStateHash(before);
    const target = before.targets[0]!;

    hostFlags.setOverlayOpen(true);
    for (let i = 0; i < 60; i++) {
      wall.pushHit(target.u, target.v, 'lidar');
      tickOnce(runtime);
    }

    const during = inspect(runtime);
    expect(during.overlayOpen).toBe(true);
    expect(during.simTick).toBe(before.simTick);
    expect(during.timeRemainingSteps).toBe(before.timeRemainingSteps);
    expect(during.hits).toBe(0);
    expect(during.hitsTotal).toBe(before.hitsTotal);
    expect(computeStateHash(during)).toBe(hashBefore);

    // Resuming overlay unfreezes gameplay cleanly
    hostFlags.setOverlayOpen(false);
    tickOnce(runtime);
    const afterResume = inspect(runtime);
    expect(afterResume.overlayOpen).toBe(false);
    expect(afterResume.simTick).toBe(before.simTick + 1);
  });

  it('guarantees visual rim edge hit parity across 16:9, 3:2, and 4:3 aspect ratios', () => {
    const aspects = [16 / 9, 1.5, 4 / 3] as const;
    const radii = [
      DEFAULT_TUNING.coralRadiusU,
      DEFAULT_TUNING.cyanRadiusU,
      DEFAULT_TUNING.goldRadiusU,
    ] as const;
    const maxPulses = [1.035, 1.035, 1.065] as const;
    const diag = Math.SQRT1_2;

    for (const aspect of aspects) {
      const virtualW = VIRTUAL_HEIGHT * aspect;

      for (let r = 0; r < radii.length; r++) {
        const radiusU = radii[r]!;
        const visualDiamPx = computeVisualTargetDiameterPx(
          radiusU,
          virtualW,
          VIRTUAL_HEIGHT,
          maxPulses[r]!,
        );
        const visualRadiusPx = visualDiamPx * 0.5;
        const duEdge = visualRadiusPx / virtualW;
        const dvEdge = visualRadiusPx / VIRTUAL_HEIGHT;

        expect(testCircleHit3x2(0.5 - duEdge, 0.5, 0.5, 0.5, radiusU).hit).toBe(true);
        expect(testCircleHit3x2(0.5 + duEdge, 0.5, 0.5, 0.5, radiusU).hit).toBe(true);
        expect(testCircleHit3x2(0.5, 0.5 - dvEdge, 0.5, 0.5, radiusU).hit).toBe(true);
        expect(testCircleHit3x2(0.5, 0.5 + dvEdge, 0.5, 0.5, radiusU).hit).toBe(true);
        expect(
          testCircleHit3x2(0.5 + duEdge * diag, 0.5 + dvEdge * diag, 0.5, 0.5, radiusU).hit,
        ).toBe(true);
        expect(
          testCircleHit3x2(0.5 - duEdge * diag, 0.5 - dvEdge * diag, 0.5, 0.5, radiusU).hit,
        ).toBe(true);

        // Clearly outside hitbox must miss
        expect(testCircleHit3x2(0.5 + radiusU + 0.01, 0.5, 0.5, 0.5, radiusU).hit).toBe(false);
        expect(testCircleHit3x2(0.5, 0.5 + radiusU * 1.5 + 0.01, 0.5, 0.5, radiusU).hit).toBe(
          false,
        );
      }

      // All 3 wall buttons visual edges remain strictly inside hit rects across 16:9, 3:2, and 4:3
      const buttons = [
        { rect: PLAY_BTN, maxW: 440, maxH: 136, pulse: 1.025 },
        { rect: KIDS_BTN, maxW: 420, maxH: 92, pulse: 1.0 },
        { rect: REPLAY_BTN, maxW: 450, maxH: 136, pulse: 1.025 },
      ] as const;

      for (const b of buttons) {
        const size = computeWallButtonSizePx(b.rect, virtualW, VIRTUAL_HEIGHT, b.maxW, b.maxH);
        const du = (size.width * b.pulse * 0.5) / virtualW;
        const dv = (size.height * b.pulse * 0.5) / VIRTUAL_HEIGHT;
        expect(isInsideWallRect(b.rect.u - du, b.rect.v, b.rect)).toBe(true);
        expect(isInsideWallRect(b.rect.u + du, b.rect.v, b.rect)).toBe(true);
        expect(isInsideWallRect(b.rect.u, b.rect.v - dv, b.rect)).toBe(true);
        expect(isInsideWallRect(b.rect.u, b.rect.v + dv, b.rect)).toBe(true);
      }
    }
  });

  it('produces bit-identical determinism hashes and rich diagnostics across repeated runs', () => {
    const runDeterministicPass = (): {
      readonly hash: string;
      readonly diag: string;
      readonly eventCount: number;
    } => {
      const wall = WallInput.create({ defaultSource: 'sim' });
      const runtime = makeTargetPopSimulation({
        wall,
        hostFlags: createScriptedHostFlags([]),
        seed: 0x54415247,
      });
      const evReader = Events.reader(runtime, SimEvent);
      let eventCount = 0;

      wall.pushHit(PLAY_BTN.u, PLAY_BTN.v, 'sim');
      tickOnce(runtime);

      for (let t = 0; t < 360; t++) {
        if (t % 25 === 10) {
          const cur = inspect(runtime);
          if (cur.targets.length > 0) {
            const target = cur.targets[0]!;
            wall.pushHit(target.u, target.v, 'lidar');
          }
        } else if (t % 90 === 45) {
          wall.pushHit(0.02, 0.02, 'pointer');
        }
        tickOnce(runtime);
        const drained: readonly { readonly value: TargetPopSimEventPayload }[] = evReader.take();
        eventCount += drained.length;
      }

      const finalSnap = inspect(runtime);
      const hash = computeStateHash(finalSnap);
      const diag = formatDiagnosticsText(finalSnap);
      evReader.close();
      return { hash, diag, eventCount };
    };

    const a = runDeterministicPass();
    const b = runDeterministicPass();

    expect(a.hash).toBe(b.hash);
    expect(a.diag).toBe(b.diag);
    expect(a.eventCount).toBe(b.eventCount);
    expect(a.diag).toContain('game_id=target-pop');
    expect(a.diag).toContain('state_hash=0x');
    expect(a.diag).toContain('recent_hits=[');
  });

  it('safely clamps extreme values and ignores nested objects/arrays when parsing tuning.json', () => {
    const spoof = parseTargetPopTuning({
      round_duration_sec: { coral_points: 9999, gold_points: 8888 },
      max_active_targets: [1, { cyan_points: 7777 }],
      unknown_nested: { coral_points: 6666 },
      coral_points: 250,
    });
    expect(spoof.roundDurationSec).toBe(DEFAULT_TUNING.roundDurationSec);
    expect(spoof.maxActiveTargets).toBe(DEFAULT_TUNING.maxActiveTargets);
    expect(spoof.goldPoints).toBe(DEFAULT_TUNING.goldPoints);
    expect(spoof.cyanPoints).toBe(DEFAULT_TUNING.cyanPoints);
    expect(spoof.coralPoints).toBe(250);

    const extreme = parseTargetPopTuning({
      round_duration_sec: 1e30,
      spawn_interval_sec: -1e30,
      coral_radius_u: 1e300,
      cyan_drift_speed_u: -99999.5,
      coral_points: 999999999,
      gold_spawn_chance_pct: -50,
    });
    expect(extreme.roundDurationSec).toBe(600);
    expect(extreme.spawnIntervalSec).toBe(0.15);
    expect(extreme.coralRadiusU).toBe(0.15);
    expect(extreme.cyanDriftSpeedU).toBe(0);
    expect(extreme.coralPoints).toBe(10000);
    expect(extreme.goldSpawnChancePct).toBe(0);

    const arrayRoot = parseTargetPopTuning([{ coral_points: 5000 }]);
    expect(arrayRoot.coralPoints).toBe(DEFAULT_TUNING.coralPoints);
  });
});
