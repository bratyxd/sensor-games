import {
  Descriptor,
  Machine,
  Random,
  Schema,
  createBroughtClock,
  z,
  type InputCapture,
} from 'brought';
import type { WallPointSource, WallSnapshot } from 'brought/wall';
import { MAX_TARGET_SLOTS, SIM_HZ, type TargetKind } from './constants.ts';
import type { HostFlagsSnapshot, TargetPopKeyboardDevice } from './controls.ts';

export const CLOCK = createBroughtClock(SIM_HZ, 'TargetPop/Time');
export const STEP = CLOCK.step;
export const Time = CLOCK.Time;

export const TargetKindSchema = z.enum(['coral', 'cyan', 'gold']);
export const WallPointSourceSchema = z.enum(['tuio', 'lidar', 'pointer', 'touch', 'sim']);

export const RecordedWallHitSchema = z.object({
  u: z.number(),
  v: z.number(),
  source: WallPointSourceSchema,
  tick: z.int().min(0),
});
export type RecordedWallHit = z.infer<typeof RecordedWallHitSchema>;

export const TargetPopTuningSchema = z.object({
  roundDurationSec: z.number().positive(),
  maxActiveTargets: z.int().min(1).max(MAX_TARGET_SLOTS),
  initialTargetCount: z.int().min(1).max(MAX_TARGET_SLOTS),
  spawnIntervalSec: z.number().positive(),
  coralRadiusU: z.number().positive(),
  cyanRadiusU: z.number().positive(),
  goldRadiusU: z.number().positive(),
  kindergartenRadiusScale: z.number().positive(),
  kindergartenLifetimeScale: z.number().positive(),
  coralLifetimeSec: z.number().positive(),
  cyanLifetimeSec: z.number().positive(),
  goldLifetimeSec: z.number().positive(),
  cyanDriftSpeedU: z.number().min(0),
  coralPoints: z.int().positive(),
  cyanPoints: z.int().positive(),
  goldPoints: z.int().positive(),
  comboTimeoutSec: z.number().positive(),
  goldSpawnChancePct: z.int().min(0).max(100),
  cyanSpawnChancePct: z.int().min(0).max(100),
  spawnMinU: z.number(),
  spawnMaxU: z.number(),
  spawnMinV: z.number(),
  spawnMaxV: z.number(),
  kindergartenMinV: z.number(),
  kindergartenMaxV: z.number(),
  minTargetSpacingU: z.number().positive(),
});

// ── Components ──────────────────────────────────────────────────────────

export const Target = Descriptor.ConstructedComponent(
  z.object({
    slotIndex: z.int().min(0).max(MAX_TARGET_SLOTS - 1),
    targetId: z.int().min(1),
    kind: TargetKindSchema,
    u: z.number(),
    v: z.number(),
    velU: z.number(),
    radiusU: z.number().positive(),
    ageSteps: z.int().min(0),
    lifetimeSteps: z.int().min(1),
  }),
)('TargetPop/Target');

export interface TargetComponentData {
  readonly slotIndex: number;
  readonly targetId: number;
  readonly kind: TargetKind;
  readonly u: number;
  readonly v: number;
  readonly velU: number;
  readonly radiusU: number;
  readonly ageSteps: number;
  readonly lifetimeSteps: number;
}

// ── Services ────────────────────────────────────────────────────────────

export const WallInputService = Descriptor.Service<
  InputCapture.Source<WallSnapshot>
>()('TargetPop/WallInputService');

export const KeyboardService = Descriptor.Service<
  InputCapture.SourceOf<TargetPopKeyboardDevice>
>()('TargetPop/KeyboardService');

export const HostFlagsService = Descriptor.Service<
  InputCapture.Source<HostFlagsSnapshot>
>()('TargetPop/HostFlagsService');

// ── Resources ───────────────────────────────────────────────────────────

export const Rng = Descriptor.ConstructedResource(Random.codec)('TargetPop/Rng');

export const TuningConfig = Descriptor.ConstructedResource(TargetPopTuningSchema)(
  'TargetPop/TuningConfig',
);

export const MatchState = Descriptor.ConstructedResource(
  z.object({
    simTick: z.int().min(0),
    kidsOverride: z.boolean(),
    effectiveKidsMode: z.boolean(),
    overlayOpen: z.boolean(),
    lastCountdownSec: z.int().min(0),
    timeRemainingSteps: z.int().min(0),
    spawnTimerSteps: z.int().min(0),
    comboTimerSteps: z.int().min(0),
    score: z.int().min(0),
    bestScore: z.int().min(0),
    combo: z.int().min(0),
    bestCombo: z.int().min(0),
    multiplier: z.int().min(1),
    hits: z.int().min(0),
    misses: z.int().min(0),
    hitsTotal: z.int().min(0),
    activeTargets: z.int().min(0),
    nextTargetId: z.int().min(1),
    recentHits: z.array(RecordedWallHitSchema),
  }),
)('TargetPop/MatchState');

export type MatchStateData = {
  readonly simTick: number;
  readonly kidsOverride: boolean;
  readonly effectiveKidsMode: boolean;
  readonly overlayOpen: boolean;
  readonly lastCountdownSec: number;
  readonly timeRemainingSteps: number;
  readonly spawnTimerSteps: number;
  readonly comboTimerSteps: number;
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
};

export const WallFrame = Descriptor.TransientResource<WallSnapshot>()('TargetPop/WallFrame');

export const KeyInput = Descriptor.TransientResource<
  InputCapture.SnapshotOf<typeof KeyboardService>
>()('TargetPop/KeyInput');

export const HostFlags = Descriptor.TransientResource<HostFlagsSnapshot>()(
  'TargetPop/HostFlags',
);

// ── Events ──────────────────────────────────────────────────────────────

export type HostCommandPayload =
  | { readonly kind: 'reset' }
  | { readonly kind: 'startRound' }
  | { readonly kind: 'setKidsOverride'; readonly enabled: boolean };

export type TargetPopSimEventPayload =
  | {
      readonly kind: 'targetSpawned';
      readonly targetKind: TargetKind;
      readonly u: number;
      readonly v: number;
      readonly targetId: number;
    }
  | {
      readonly kind: 'targetHit';
      readonly targetKind: TargetKind;
      readonly u: number;
      readonly v: number;
      readonly points: number;
      readonly combo: number;
      readonly multiplier: number;
      readonly source: WallPointSource;
    }
  | {
      readonly kind: 'targetExpired';
      readonly targetKind: TargetKind;
      readonly u: number;
      readonly v: number;
    }
  | {
      readonly kind: 'wallMiss';
      readonly u: number;
      readonly v: number;
      readonly source: WallPointSource;
    }
  | {
      readonly kind: 'comboMilestone';
      readonly targetKind: TargetKind;
      readonly u: number;
      readonly v: number;
      readonly combo: number;
      readonly multiplier: number;
    }
  | {
      readonly kind: 'roundStarted';
      readonly kidsMode: boolean;
    }
  | {
      readonly kind: 'countdownTick';
      readonly countdownSec: number;
    }
  | {
      readonly kind: 'roundEnded';
      readonly score: number;
      readonly bestScore: number;
      readonly hits: number;
      readonly bestCombo: number;
    }
  | {
      readonly kind: 'kidsModeToggled';
      readonly u: number;
      readonly v: number;
      readonly enabled: boolean;
    };

export const HostCommand = Descriptor.Event<HostCommandPayload>()('TargetPop/HostCommand');

export const SimEvent = Descriptor.Event<TargetPopSimEventPayload>()('TargetPop/SimEvent');

// ── Bound Schema & State Machine ────────────────────────────────────────

export const Root = Schema.defineRoot('TargetPop');

const coreFragment = Schema.fragment({
  components: {
    Target,
  },
  resources: {
    Time,
    Rng,
    TuningConfig,
    MatchState,
    WallFrame,
    KeyInput,
    HostFlags,
  },
  events: {
    HostCommand,
    SimEvent,
  },
});

const bound = Schema.bind(coreFragment, Root);

type SchemaOf = typeof bound.schema;
export interface TargetPopSchema extends SchemaOf {}

export const TargetPop = bound;

export const GameFlow = Machine.make(
  TargetPop,
  'TargetPop/Flow',
  {
    Title: {},
    Playing: {},
    RoundOver: {},
  },
  {
    transitions: {
      Title: ['Playing'],
      Playing: ['RoundOver', 'Title'],
      RoundOver: ['Playing', 'Title'],
    },
  },
);
