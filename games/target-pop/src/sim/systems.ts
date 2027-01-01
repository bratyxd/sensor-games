import {
  Clock,
  Command,
  InputCapture,
  Random,
} from 'brought';
import type { WallPoint } from 'brought/wall';
import {
  CYAN_KIDS_DRIFT_SCALE,
  GAME_ID,
  GAME_VERSION,
  KIDS_BTN,
  MAX_TARGET_SLOTS,
  MIN_ALIVE_TARGETS,
  PLAY_BTN,
  RECENT_HITS_CAPACITY,
  REPLAY_BTN,
  SIM_DT,
  SIM_HZ,
  SPAWN_SPACING_ATTEMPTS,
  clampNumber,
  computeMultiplier,
  computeTargetBasePoints,
  computeTargetLifetimeSteps,
  computeTargetRadius,
  isInsideWallRect,
  secondsToSteps,
  testCircleHit3x2,
  type TargetKind,
  type TargetPopPhase,
  type TargetPopTuning,
} from './constants.ts';
import {
  GameFlow,
  HostCommand,
  HostFlags,
  HostFlagsService,
  KeyInput,
  KeyboardService,
  MatchState,
  Rng,
  SimEvent,
  Target,
  TargetPop,
  Time,
  TuningConfig,
  WallFrame,
  WallInputService,
  type MatchStateData,
  type RecordedWallHit,
  type TargetComponentData,
} from './schema.ts';

interface MutableSlotRecord {
  existedAtTickStart: boolean;
  slotIndex: number;
  targetId: number;
  kind: TargetKind;
  u: number;
  v: number;
  velU: number;
  radiusU: number;
  ageSteps: number;
  lifetimeSteps: number;
  popped: boolean;
}

export interface TargetPopRenderSnapshot {
  readonly phase: TargetPopPhase;
  readonly simTick: number;
  readonly kidsOverride: boolean;
  readonly effectiveKidsMode: boolean;
  readonly overlayOpen: boolean;
  readonly timeRemainingSteps: number;
  readonly timeRemainingSec: number;
  readonly score: number;
  readonly bestScore: number;
  readonly combo: number;
  readonly bestCombo: number;
  readonly multiplier: number;
  readonly hits: number;
  readonly misses: number;
  readonly hitsTotal: number;
  readonly activeTargets: number;
  readonly nextTargetId: number;
  readonly recentHits: readonly RecordedWallHit[];
  readonly targets: readonly TargetComponentData[];
}

function appendRecentHit(
  prev: readonly RecordedWallHit[],
  point: WallPoint,
  tick: number,
): RecordedWallHit[] {
  const next = prev.length >= RECENT_HITS_CAPACITY ? prev.slice(prev.length - RECENT_HITS_CAPACITY + 1) : prev.slice();
  next.push({
    u: clampNumber(point.x, 0, 1),
    v: clampNumber(point.y, 0, 1),
    source: point.source,
    tick,
  });
  return next;
}

function trySpawnTargetIntoSlots(
  slots: Array<MutableSlotRecord | null>,
  tuning: TargetPopTuning,
  kidsMode: boolean,
  random: ReturnType<typeof Random.draw>,
  nextTargetId: number,
  forceKind: TargetKind | null,
): { readonly spawned: MutableSlotRecord | null; readonly nextTargetId: number } {
  let freeSlot = -1;
  for (let i = 0; i < MAX_TARGET_SLOTS; i++) {
    if (slots[i] === null) {
      freeSlot = i;
      break;
    }
  }
  if (freeSlot < 0) {
    return { spawned: null, nextTargetId };
  }

  let kind: TargetKind;
  if (forceKind !== null) {
    kind = forceKind;
  } else {
    const roll = Math.floor(random.next() * 100);
    if (roll < tuning.goldSpawnChancePct) {
      kind = 'gold';
    } else if (roll < tuning.goldSpawnChancePct + tuning.cyanSpawnChancePct) {
      kind = 'cyan';
    } else {
      kind = 'coral';
    }
  }

  const minU = tuning.spawnMinU;
  const maxU = tuning.spawnMaxU;
  const minV = kidsMode ? tuning.kindergartenMinV : tuning.spawnMinV;
  const maxV = kidsMode ? tuning.kindergartenMaxV : tuning.spawnMaxV;

  let chosenU = random.range(minU, maxU);
  let chosenV = random.range(minV, maxV);

  for (let attempt = 0; attempt < SPAWN_SPACING_ATTEMPTS; attempt++) {
    let crowded = false;
    for (let i = 0; i < MAX_TARGET_SLOTS; i++) {
      const existing = slots[i];
      if (existing === null || existing.popped) {
        continue;
      }
      if (testCircleHit3x2(chosenU, chosenV, existing.u, existing.v, tuning.minTargetSpacingU).hit) {
        crowded = true;
        break;
      }
    }
    if (!crowded) {
      break;
    }
    chosenU = random.range(minU, maxU);
    chosenV = random.range(minV, maxV);
  }

  let velU = 0;
  if (kind === 'cyan') {
    const dir = random.next() < 0.5 ? 1 : -1;
    velU = tuning.cyanDriftSpeedU * dir;
    if (kidsMode) {
      velU *= CYAN_KIDS_DRIFT_SCALE;
    }
  }

  const record: MutableSlotRecord = {
    existedAtTickStart: false,
    slotIndex: freeSlot,
    targetId: nextTargetId,
    kind,
    u: chosenU,
    v: chosenV,
    velU,
    radiusU: computeTargetRadius(tuning, kind, kidsMode),
    ageSteps: 0,
    lifetimeSteps: computeTargetLifetimeSteps(tuning, kind, kidsMode),
    popped: false,
  };
  slots[freeSlot] = record;

  return { spawned: record, nextTargetId: nextTargetId + 1 };
}

// ── Systems ─────────────────────────────────────────────────────────────

export const CaptureWall = InputCapture.system(TargetPop, {
  name: 'TargetPop/CaptureWall',
  source: WallInputService,
  resource: WallFrame,
});

export const CaptureKeyboard = InputCapture.system(TargetPop, {
  name: 'TargetPop/CaptureKeyboard',
  source: KeyboardService,
  resource: KeyInput,
});

export const CaptureHostFlags = InputCapture.system(TargetPop, {
  name: 'TargetPop/CaptureHostFlags',
  source: HostFlagsService,
  resource: HostFlags,
});

export const AdvanceTime = Clock.system(TargetPop, {
  name: 'TargetPop/AdvanceTime',
  resource: Time,
});

export const StepTargetPop = TargetPop.System(
  'TargetPop/StepTargetPop',
  {
    resources: {
      rng: TargetPop.System.writeResource(Rng),
      tuning: TargetPop.System.readResource(TuningConfig),
      match: TargetPop.System.writeResource(MatchState),
      wall: TargetPop.System.readResource(WallFrame),
      keys: TargetPop.System.readResource(KeyInput),
      hostFlags: TargetPop.System.readResource(HostFlags),
    },
    events: {
      hostCommands: TargetPop.System.readEvent(HostCommand),
      simEvents: TargetPop.System.writeEvent(SimEvent),
    },
    machines: {
      flow: TargetPop.System.machine(GameFlow),
    },
    nextMachines: {
      flow: TargetPop.System.nextState(GameFlow),
    },
    queries: {
      targets: TargetPop.Query({
        selection: {
          target: TargetPop.Query.write(Target),
        },
      }),
    },
    commands: Command.allow(Command.spawns(Target), Command.despawns(Target)),
  },
  ({ resources, events, machines, nextMachines, queries, commands }) => {
    const tuning = resources.tuning.get();
    const prev = resources.match.get();
    const wall = resources.wall.get();
    const keys = resources.keys.get();
    const hostFlags = resources.hostFlags.get();
    const currentFlow = machines.flow.get()._tag;

    let resetRequested = false;
    let startCommandRequested = false;
    let kidsOverride = prev.kidsOverride;

    for (const cmd of events.hostCommands.all()) {
      if (cmd.kind === 'reset') {
        resetRequested = true;
      } else if (cmd.kind === 'startRound') {
        startCommandRequested = true;
      } else if (cmd.kind === 'setKidsOverride') {
        kidsOverride = cmd.enabled;
      }
    }

    if (resetRequested) {
      for (const { count, entities } of queries.targets.each()) {
        for (let i = 0; i < count; i++) {
          commands.despawn(entities[i]!);
        }
      }
      const nextBestScore = Math.max(prev.bestScore, prev.score);
      const effectiveKids = hostFlags.kidsMode || kidsOverride;
      if (currentFlow === 'Playing') {
        const moved = nextMachines.flow.transition({ from: 'Playing', to: 'Title' });
        if (!moved.ok) {
          return;
        }
      } else if (currentFlow === 'RoundOver') {
        const moved = nextMachines.flow.transition({ from: 'RoundOver', to: 'Title' });
        if (!moved.ok) {
          return;
        }
      }
      resources.match.set({
        simTick: prev.simTick,
        kidsOverride,
        effectiveKidsMode: effectiveKids,
        overlayOpen: hostFlags.overlayOpen,
        lastCountdownSec: 6,
        timeRemainingSteps: secondsToSteps(tuning.roundDurationSec),
        spawnTimerSteps: 0,
        comboTimerSteps: 0,
        score: 0,
        bestScore: nextBestScore,
        combo: 0,
        bestCombo: 0,
        multiplier: 1,
        hits: 0,
        misses: 0,
        hitsTotal: prev.hitsTotal,
        activeTargets: 0,
        nextTargetId: prev.nextTargetId,
        recentHits: prev.recentHits.slice(),
      });
      return;
    }

    // Freeze gameplay and suppress all wall hits while SensorHub's overlay is open
    if (hostFlags.overlayOpen) {
      if (!prev.overlayOpen) {
        resources.match.set({
          simTick: prev.simTick,
          kidsOverride,
          effectiveKidsMode: prev.effectiveKidsMode,
          overlayOpen: true,
          lastCountdownSec: prev.lastCountdownSec,
          timeRemainingSteps: prev.timeRemainingSteps,
          spawnTimerSteps: prev.spawnTimerSteps,
          comboTimerSteps: prev.comboTimerSteps,
          score: prev.score,
          bestScore: prev.bestScore,
          combo: prev.combo,
          bestCombo: prev.bestCombo,
          multiplier: prev.multiplier,
          hits: prev.hits,
          misses: prev.misses,
          hitsTotal: prev.hitsTotal,
          activeTargets: prev.activeTargets,
          nextTargetId: prev.nextTargetId,
          recentHits: prev.recentHits.slice(),
        });
      }
      return;
    }

    const simTick = prev.simTick + 1;
    let effectiveKids = hostFlags.kidsMode || kidsOverride;
    let hitsTotal = prev.hitsTotal;
    let recentHits = prev.recentHits.slice();
    let nextTargetId = prev.nextTargetId;
    const pressed = wall.pressed;

    const beginRound = (fromState: 'Title' | 'RoundOver'): void => {
      for (const { count, entities } of queries.targets.each()) {
        for (let i = 0; i < count; i++) {
          commands.despawn(entities[i]!);
        }
      }

      const moved = nextMachines.flow.transition({ from: fromState, to: 'Playing' });
      if (!moved.ok) {
        return;
      }

      const random = Random.draw(resources.rng);
      const slots: Array<MutableSlotRecord | null> = [
        null,
        null,
        null,
        null,
        null,
        null,
        null,
        null,
      ];

      events.simEvents.emit({
        kind: 'roundStarted',
        kidsMode: effectiveKids,
      });

      const maxSlots = Math.min(tuning.maxActiveTargets, MAX_TARGET_SLOTS);
      const initialCount = Math.min(Math.max(1, tuning.initialTargetCount), maxSlots);
      let spawnedCount = 0;

      for (let i = 0; i < initialCount; i++) {
        const res = trySpawnTargetIntoSlots(
          slots,
          tuning,
          effectiveKids,
          random,
          nextTargetId,
          i === 0 ? 'coral' : null,
        );
        nextTargetId = res.nextTargetId;
        if (res.spawned !== null) {
          spawnedCount += 1;
          commands.spawn(
            TargetPop.Command.spawn([
              Target,
              {
                slotIndex: res.spawned.slotIndex,
                targetId: res.spawned.targetId,
                kind: res.spawned.kind,
                u: res.spawned.u,
                v: res.spawned.v,
                velU: res.spawned.velU,
                radiusU: res.spawned.radiusU,
                ageSteps: res.spawned.ageSteps,
                lifetimeSteps: res.spawned.lifetimeSteps,
              },
            ]),
          );
          events.simEvents.emit({
            kind: 'targetSpawned',
            targetKind: res.spawned.kind,
            u: res.spawned.u,
            v: res.spawned.v,
            targetId: res.spawned.targetId,
          });
        }
      }

      resources.match.set({
        simTick,
        kidsOverride,
        effectiveKidsMode: effectiveKids,
        overlayOpen: false,
        lastCountdownSec: 6,
        timeRemainingSteps: secondsToSteps(tuning.roundDurationSec),
        spawnTimerSteps: secondsToSteps(tuning.spawnIntervalSec),
        comboTimerSteps: 0,
        score: 0,
        bestScore: Math.max(prev.bestScore, prev.score),
        combo: 0,
        bestCombo: 0,
        multiplier: 1,
        hits: 0,
        misses: 0,
        hitsTotal,
        activeTargets: spawnedCount,
        nextTargetId,
        recentHits,
      });
    };

    // ── TITLE PHASE ─────────────────────────────────────────────────────
    if (currentFlow === 'Title') {
      let start = keys.actions.start.pressed || startCommandRequested;

      for (let i = 0; i < pressed.length; i++) {
        const pt = pressed[i]!;
        hitsTotal += 1;
        recentHits = appendRecentHit(recentHits, pt, simTick);

        if (isInsideWallRect(pt.x, pt.y, PLAY_BTN)) {
          start = true;
        } else if (isInsideWallRect(pt.x, pt.y, KIDS_BTN)) {
          kidsOverride = !kidsOverride;
          effectiveKids = hostFlags.kidsMode || kidsOverride;
          events.simEvents.emit({
            kind: 'kidsModeToggled',
            u: pt.x,
            v: pt.y,
            enabled: effectiveKids,
          });
        } else {
          events.simEvents.emit({
            kind: 'wallMiss',
            u: pt.x,
            v: pt.y,
            source: pt.source,
          });
        }
      }

      if (start) {
        beginRound('Title');
        return;
      }

      resources.match.set({
        simTick,
        kidsOverride,
        effectiveKidsMode: effectiveKids,
        overlayOpen: false,
        lastCountdownSec: prev.lastCountdownSec,
        timeRemainingSteps: prev.timeRemainingSteps,
        spawnTimerSteps: prev.spawnTimerSteps,
        comboTimerSteps: prev.comboTimerSteps,
        score: prev.score,
        bestScore: prev.bestScore,
        combo: prev.combo,
        bestCombo: prev.bestCombo,
        multiplier: prev.multiplier,
        hits: prev.hits,
        misses: prev.misses,
        hitsTotal,
        activeTargets: 0,
        nextTargetId,
        recentHits,
      });
      return;
    }

    // ── ROUND OVER PHASE ────────────────────────────────────────────────
    if (currentFlow === 'RoundOver') {
      let restart = keys.actions.start.pressed || startCommandRequested;

      for (let i = 0; i < pressed.length; i++) {
        const pt = pressed[i]!;
        hitsTotal += 1;
        recentHits = appendRecentHit(recentHits, pt, simTick);

        if (isInsideWallRect(pt.x, pt.y, REPLAY_BTN)) {
          restart = true;
        } else {
          events.simEvents.emit({
            kind: 'wallMiss',
            u: pt.x,
            v: pt.y,
            source: pt.source,
          });
        }
      }

      if (restart) {
        beginRound('RoundOver');
        return;
      }

      resources.match.set({
        simTick,
        kidsOverride,
        effectiveKidsMode: effectiveKids,
        overlayOpen: false,
        lastCountdownSec: prev.lastCountdownSec,
        timeRemainingSteps: prev.timeRemainingSteps,
        spawnTimerSteps: prev.spawnTimerSteps,
        comboTimerSteps: prev.comboTimerSteps,
        score: prev.score,
        bestScore: prev.bestScore,
        combo: prev.combo,
        bestCombo: prev.bestCombo,
        multiplier: prev.multiplier,
        hits: prev.hits,
        misses: prev.misses,
        hitsTotal,
        activeTargets: 0,
        nextTargetId,
        recentHits,
      });
      return;
    }

    // ── PLAYING PHASE ───────────────────────────────────────────────────
    let timeRemainingSteps = prev.timeRemainingSteps;
    let lastCountdownSec = prev.lastCountdownSec;
    let score = prev.score;
    let bestScore = prev.bestScore;
    let combo = prev.combo;
    let bestCombo = prev.bestCombo;
    let multiplier = prev.multiplier;
    let comboTimerSteps = prev.comboTimerSteps;
    let spawnTimerSteps = prev.spawnTimerSteps;
    let hits = prev.hits;
    let misses = prev.misses;

    // 1. Advance round countdown timer
    if (timeRemainingSteps > 0) {
      timeRemainingSteps -= 1;
      if (timeRemainingSteps <= 0) {
        timeRemainingSteps = 0;
        if (score > bestScore) {
          bestScore = score;
        }
        for (const { count, entities } of queries.targets.each()) {
          for (let i = 0; i < count; i++) {
            commands.despawn(entities[i]!);
          }
        }
        const moved = nextMachines.flow.transition({ from: 'Playing', to: 'RoundOver' });
        if (!moved.ok) {
          return;
        }
        events.simEvents.emit({
          kind: 'roundEnded',
          score,
          bestScore,
          hits,
          bestCombo,
        });
        resources.match.set({
          simTick,
          kidsOverride,
          effectiveKidsMode: effectiveKids,
          overlayOpen: false,
          lastCountdownSec,
          timeRemainingSteps: 0,
          spawnTimerSteps: 0,
          comboTimerSteps: 0,
          score,
          bestScore,
          combo,
          bestCombo,
          multiplier,
          hits,
          misses,
          hitsTotal,
          activeTargets: 0,
          nextTargetId,
          recentHits,
        });
        return;
      }

      const wholeCeil = Math.trunc((timeRemainingSteps + SIM_HZ - 1) / SIM_HZ);
      if (wholeCeil <= 5 && wholeCeil >= 1 && wholeCeil < lastCountdownSec) {
        lastCountdownSec = wholeCeil;
        events.simEvents.emit({
          kind: 'countdownTick',
          countdownSec: wholeCeil,
        });
      }
    }

    // 2. Combo timeout decay
    if (combo > 0) {
      comboTimerSteps -= 1;
      if (comboTimerSteps <= 0) {
        combo = 0;
        multiplier = 1;
        comboTimerSteps = 0;
      }
    }

    // 3. Step active targets (age, expiration, cyan drift + wall bounce, kids radius update)
    const slots: Array<MutableSlotRecord | null> = [
      null,
      null,
      null,
      null,
      null,
      null,
      null,
      null,
    ];
    let aliveCount = 0;

    for (const { count, entities, target } of queries.targets.each()) {
      for (let i = 0; i < count; i++) {
        const ent = entities[i]!;
        const t = target[i]!;
        const nextAge = t.ageSteps + 1;

        if (nextAge >= t.lifetimeSteps) {
          commands.despawn(ent);
          events.simEvents.emit({
            kind: 'targetExpired',
            targetKind: t.kind,
            u: t.u,
            v: t.v,
          });
          continue;
        }

        let nextU = t.u;
        let nextVelU = t.velU;
        if (nextVelU !== 0) {
          nextU += nextVelU * SIM_DT;
          if (nextU < tuning.spawnMinU) {
            nextU = tuning.spawnMinU;
            nextVelU = -nextVelU;
          } else if (nextU > tuning.spawnMaxU) {
            nextU = tuning.spawnMaxU;
            nextVelU = -nextVelU;
          }
        }

        const nextRadius = computeTargetRadius(tuning, t.kind, effectiveKids);
        target[i] = {
          slotIndex: t.slotIndex,
          targetId: t.targetId,
          kind: t.kind,
          u: nextU,
          v: t.v,
          velU: nextVelU,
          radiusU: nextRadius,
          ageSteps: nextAge,
          lifetimeSteps: t.lifetimeSteps,
        };

        slots[t.slotIndex] = {
          existedAtTickStart: true,
          slotIndex: t.slotIndex,
          targetId: t.targetId,
          kind: t.kind,
          u: nextU,
          v: t.v,
          velU: nextVelU,
          radiusU: nextRadius,
          ageSteps: nextAge,
          lifetimeSteps: t.lifetimeSteps,
          popped: false,
        };
        aliveCount += 1;
      }
    }

    const random = Random.draw(resources.rng);
    const spawnOne = (): void => {
      const res = trySpawnTargetIntoSlots(
        slots,
        tuning,
        effectiveKids,
        random,
        nextTargetId,
        null,
      );
      nextTargetId = res.nextTargetId;
      if (res.spawned !== null) {
        aliveCount += 1;
        commands.spawn(
          TargetPop.Command.spawn([
            Target,
            {
              slotIndex: res.spawned.slotIndex,
              targetId: res.spawned.targetId,
              kind: res.spawned.kind,
              u: res.spawned.u,
              v: res.spawned.v,
              velU: res.spawned.velU,
              radiusU: res.spawned.radiusU,
              ageSteps: res.spawned.ageSteps,
              lifetimeSteps: res.spawned.lifetimeSteps,
            },
          ]),
        );
        events.simEvents.emit({
          kind: 'targetSpawned',
          targetKind: res.spawned.kind,
          u: res.spawned.u,
          v: res.spawned.v,
          targetId: res.spawned.targetId,
        });
      }
    };

    // 4. Consume ALL simultaneous wall impacts on this tick (TUIO + LiDAR + Pointer + Sim)
    const comboResetSteps = secondsToSteps(tuning.comboTimeoutSec);
    const poppedTargetIds = new Set<number>();
    for (let hIdx = 0; hIdx < pressed.length; hIdx++) {
      const pt = pressed[hIdx]!;
      hitsTotal += 1;
      recentHits = appendRecentHit(recentHits, pt, simTick);

      const hu = clampNumber(pt.x, 0, 1);
      const hv = clampNumber(pt.y, 0, 1);

      let bestSlotIdx = -1;
      let bestDistSq = Number.MAX_VALUE;

      for (let s = 0; s < MAX_TARGET_SLOTS; s++) {
        const rec = slots[s];
        if (rec === null || rec.popped || !rec.existedAtTickStart) {
          continue;
        }
        const check = testCircleHit3x2(hu, hv, rec.u, rec.v, rec.radiusU);
        if (check.hit && check.distSq < bestDistSq) {
          bestDistSq = check.distSq;
          bestSlotIdx = s;
        }
      }

      if (bestSlotIdx >= 0) {
        const hitTarget = slots[bestSlotIdx]!;
        hitTarget.popped = true;
        poppedTargetIds.add(hitTarget.targetId);
        slots[bestSlotIdx] = null;
        aliveCount = Math.max(0, aliveCount - 1);

        hits += 1;
        const comboGain = hitTarget.kind === 'gold' ? 2 : 1;
        const prevMult = multiplier;
        combo += comboGain;
        if (combo > bestCombo) {
          bestCombo = combo;
        }
        multiplier = computeMultiplier(combo);
        comboTimerSteps = comboResetSteps;

        const basePts = computeTargetBasePoints(tuning, hitTarget.kind);
        const awarded = basePts * multiplier;
        score += awarded;
        if (score > bestScore) {
          bestScore = score;
        }

        events.simEvents.emit({
          kind: 'targetHit',
          targetKind: hitTarget.kind,
          u: hu,
          v: hv,
          points: awarded,
          combo,
          multiplier,
          source: pt.source,
        });

        if (multiplier > prevMult) {
          events.simEvents.emit({
            kind: 'comboMilestone',
            targetKind: hitTarget.kind,
            u: hu,
            v: hv,
            combo,
            multiplier,
          });
        }

        if (aliveCount < MIN_ALIVE_TARGETS) {
          spawnOne();
        }
      } else {
        misses += 1;
        combo = 0;
        multiplier = 1;
        comboTimerSteps = 0;
        events.simEvents.emit({
          kind: 'wallMiss',
          u: hu,
          v: hv,
          source: pt.source,
        });
      }
    }

    if (poppedTargetIds.size > 0) {
      for (const { count, entities, target } of queries.targets.each()) {
        for (let i = 0; i < count; i++) {
          if (poppedTargetIds.has(target[i]!.targetId)) {
            commands.despawn(entities[i]!);
          }
        }
      }
    }

    // 5. Maintain lively arcade target density
    const maxTargets = Math.min(tuning.maxActiveTargets, MAX_TARGET_SLOTS);
    const spawnIntervalSteps = secondsToSteps(tuning.spawnIntervalSec);
    spawnTimerSteps -= 1;
    if (aliveCount < MIN_ALIVE_TARGETS) {
      spawnOne();
      spawnTimerSteps = spawnIntervalSteps;
    } else if (spawnTimerSteps <= 0 && aliveCount < maxTargets) {
      spawnOne();
      spawnTimerSteps = spawnIntervalSteps;
    } else if (spawnTimerSteps < 0) {
      spawnTimerSteps = 0;
    }

    resources.match.set({
      simTick,
      kidsOverride,
      effectiveKidsMode: effectiveKids,
      overlayOpen: false,
      lastCountdownSec,
      timeRemainingSteps,
      spawnTimerSteps,
      comboTimerSteps,
      score,
      bestScore,
      combo,
      bestCombo,
      multiplier,
      hits,
      misses,
      hitsTotal,
      activeTargets: aliveCount,
      nextTargetId,
      recentHits,
    });
  },
);

// ── Inspector & Diagnostics ─────────────────────────────────────────────

export const InspectTargetPop = TargetPop.Inspector(
  'TargetPop/InspectTargetPop',
  {
    resources: {
      match: TargetPop.System.readResource(MatchState),
    },
    machines: {
      flow: TargetPop.System.machine(GameFlow),
    },
    queries: {
      targets: TargetPop.Query({
        selection: {
          target: TargetPop.Query.read(Target),
        },
      }),
    },
  },
  ({ resources, machines, queries }): TargetPopRenderSnapshot => {
    const m: MatchStateData = resources.match.get();
    const phase = machines.flow.get()._tag;
    const targets: TargetComponentData[] = [];

    for (const { count, target } of queries.targets.each()) {
      for (let i = 0; i < count; i++) {
        const t = target[i]!;
        targets.push({
          slotIndex: t.slotIndex,
          targetId: t.targetId,
          kind: t.kind,
          u: t.u,
          v: t.v,
          velU: t.velU,
          radiusU: t.radiusU,
          ageSteps: t.ageSteps,
          lifetimeSteps: t.lifetimeSteps,
        });
      }
    }
    targets.sort((a, b) => a.slotIndex - b.slotIndex);

    return {
      phase,
      simTick: m.simTick,
      kidsOverride: m.kidsOverride,
      effectiveKidsMode: m.effectiveKidsMode,
      overlayOpen: m.overlayOpen,
      timeRemainingSteps: m.timeRemainingSteps,
      timeRemainingSec: m.timeRemainingSteps / SIM_HZ,
      score: m.score,
      bestScore: m.bestScore,
      combo: m.combo,
      bestCombo: m.bestCombo,
      multiplier: m.multiplier,
      hits: m.hits,
      misses: m.misses,
      hitsTotal: m.hitsTotal,
      activeTargets: m.activeTargets,
      nextTargetId: m.nextTargetId,
      recentHits: m.recentHits,
      targets,
    };
  },
);

const FNV_OFFSET = 14695981039346656037n;
const FNV_PRIME = 1099511628211n;
const MASK_64 = 0xffffffffffffffffn;

function mixHash(hash: bigint, value: bigint): bigint {
  return ((hash ^ (value & MASK_64)) * FNV_PRIME) & MASK_64;
}

function quantizeFloat(value: number): bigint {
  return BigInt(Math.round(value * 1_000_000));
}

function kindCode(kind: TargetKind): bigint {
  if (kind === 'gold') {
    return 2n;
  }
  if (kind === 'cyan') {
    return 1n;
  }
  return 0n;
}

function phaseCode(phase: TargetPopPhase): bigint {
  if (phase === 'RoundOver') {
    return 2n;
  }
  if (phase === 'Playing') {
    return 1n;
  }
  return 0n;
}

/**
 * Bit-exact 64-bit FNV-1a state hash for deterministic replay & regression tests.
 */
export function computeStateHash(snap: TargetPopRenderSnapshot): string {
  let h = FNV_OFFSET;
  h = mixHash(h, BigInt(snap.simTick));
  h = mixHash(h, phaseCode(snap.phase));
  h = mixHash(h, snap.kidsOverride ? 1n : 0n);
  h = mixHash(h, snap.effectiveKidsMode ? 1n : 0n);
  h = mixHash(h, BigInt(snap.timeRemainingSteps));
  h = mixHash(h, BigInt(snap.score));
  h = mixHash(h, BigInt(snap.bestScore));
  h = mixHash(h, BigInt(snap.combo));
  h = mixHash(h, BigInt(snap.bestCombo));
  h = mixHash(h, BigInt(snap.multiplier));
  h = mixHash(h, BigInt(snap.hits));
  h = mixHash(h, BigInt(snap.misses));
  h = mixHash(h, BigInt(snap.hitsTotal));
  h = mixHash(h, BigInt(snap.activeTargets));
  h = mixHash(h, BigInt(snap.nextTargetId));

  for (let i = 0; i < snap.targets.length; i++) {
    const t = snap.targets[i]!;
    h = mixHash(h, BigInt(t.slotIndex));
    h = mixHash(h, BigInt(t.targetId));
    h = mixHash(h, kindCode(t.kind));
    h = mixHash(h, quantizeFloat(t.u));
    h = mixHash(h, quantizeFloat(t.v));
    h = mixHash(h, quantizeFloat(t.velU));
    h = mixHash(h, quantizeFloat(t.radiusU));
    h = mixHash(h, BigInt(t.ageSteps));
    h = mixHash(h, BigInt(t.lifetimeSteps));
  }

  return `0x${h.toString(16).padStart(16, '0')}`;
}

export function formatDiagnosticsText(snap: TargetPopRenderSnapshot): string {
  const hash = computeStateHash(snap);
  const recent = snap.recentHits
    .slice(-8)
    .map((h) => `(${h.u.toFixed(3)},${h.v.toFixed(3)}:${h.source}@${h.tick})`)
    .join(',');
  return [
    `game_id=${GAME_ID}`,
    `version=${GAME_VERSION}`,
    `tick=${snap.simTick}`,
    `phase=${snap.phase}`,
    `score=${snap.score}`,
    `best_score=${snap.bestScore}`,
    `hits=${snap.hits}`,
    `misses=${snap.misses}`,
    `combo=${snap.combo}`,
    `best_combo=${snap.bestCombo}`,
    `multiplier=${snap.multiplier}`,
    `active_targets=${snap.activeTargets}`,
    `time_remaining=${snap.timeRemainingSec.toFixed(2)}`,
    `kids_mode=${snap.effectiveKidsMode}`,
    `overlay_open=${snap.overlayOpen}`,
    `state_hash=${hash}`,
    `recent_hits=[${recent}]`,
  ].join('\n');
}

// ── Schedules ───────────────────────────────────────────────────────────

export const update = TargetPop.Schedule(
  CaptureWall,
  CaptureKeyboard,
  CaptureHostFlags,
  AdvanceTime,
  StepTargetPop,
  TargetPop.Schedule.applyDeferred(),
  TargetPop.Schedule.applyStateTransitions(),
);
