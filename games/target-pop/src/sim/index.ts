import { Random, Snapshot, type Debug, type InputCapture } from 'brought';
import type { WallSnapshot } from 'brought/wall';
import { DEFAULT_RNG_SEED, secondsToSteps, type TargetPopTuning } from './constants.ts';
import {
  WallInput,
  createIdleHostFlagsSnapshot,
  createIdleKeyboardSnapshot,
  createScriptedHostFlags,
  createScriptedKeyboard,
  type HostFlagsSnapshot,
  type TargetPopKeyboardDevice,
} from './controls.ts';
import {
  CLOCK,
  GameFlow,
  HostFlagsService,
  KeyboardService,
  TargetPop,
  WallInputService,
} from './schema.ts';
import { DEFAULT_TUNING } from './tuning.ts';

export * from './constants.ts';
export * from './tuning.ts';
export * from './controls.ts';
export * from './schema.ts';
export * from './systems.ts';

export const SAVE_FINGERPRINT = 'cb3f3692b8318613' as const;

export function createInitialResources(
  seed: number = DEFAULT_RNG_SEED,
  tuning: TargetPopTuning = DEFAULT_TUNING,
) {
  return {
    Time: CLOCK.start(),
    Rng: Random.seed(seed),
    TuningConfig: tuning,
    MatchState: {
      simTick: 0,
      kidsOverride: false,
      effectiveKidsMode: false,
      overlayOpen: false,
      lastCountdownSec: 6,
      timeRemainingSteps: secondsToSteps(tuning.roundDurationSec),
      spawnTimerSteps: 0,
      comboTimerSteps: 0,
      score: 0,
      bestScore: 0,
      combo: 0,
      bestCombo: 0,
      multiplier: 1,
      hits: 0,
      misses: 0,
      hitsTotal: 0,
      activeTargets: 0,
      nextTargetId: 1,
      recentHits: [],
    },
    WallFrame: WallInput.idle(),
    KeyInput: createIdleKeyboardSnapshot(),
    HostFlags: createIdleHostFlagsSnapshot(),
  };
}

export function createInitialMachines() {
  return TargetPop.Runtime.machines(TargetPop.Runtime.machine(GameFlow, { _tag: 'Title' }));
}

export interface MakeTargetPopSimulationOptions {
  readonly wall?: InputCapture.Source<WallSnapshot>;
  readonly keyboard?: InputCapture.SourceOf<TargetPopKeyboardDevice>;
  readonly hostFlags?: InputCapture.Source<HostFlagsSnapshot>;
  readonly seed?: number;
  readonly tuning?: TargetPopTuning;
  readonly debug?: Debug.Enabled;
}

export function makeTargetPopSimulation(options: MakeTargetPopSimulationOptions = {}) {
  const wall = options.wall ?? WallInput.scripted([]);
  const keyboard = options.keyboard ?? createScriptedKeyboard([]);
  const hostFlags = options.hostFlags ?? createScriptedHostFlags([]);
  const tuning = options.tuning ?? DEFAULT_TUNING;

  const made = TargetPop.Runtime.make({
    services: TargetPop.Runtime.services(
      TargetPop.Runtime.service(WallInputService, wall),
      TargetPop.Runtime.service(KeyboardService, keyboard),
      TargetPop.Runtime.service(HostFlagsService, hostFlags),
    ),
    resources: createInitialResources(options.seed, tuning),
    machines: createInitialMachines(),
    saves: Snapshot.migrations(SAVE_FINGERPRINT),
    debug: options.debug,
  });

  if (!made.ok) {
    throw new Error(
      `Failed to create Target Pop simulation runtime: ${JSON.stringify(made.error)}`,
    );
  }

  return made.value;
}

export type TargetPopRuntime = ReturnType<typeof makeTargetPopSimulation>;
