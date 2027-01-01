export const GAME_ID = 'target-pop' as const;
export const GAME_VERSION = '0.2.0' as const;

export const SIM_HZ = 60 as const;
export const SIM_DT = 1 / SIM_HZ;
export const DEFAULT_RNG_SEED = 0x54415247;

/**
 * Physical wall aspect ratio (3.0m x 2.0m = 1.5) so circular hitboxes match round targets physically.
 */
export const WALL_ASPECT = 1.5;

/**
 * Visual diameter is 92% of the generous physical hitbox so rim throws register forgivingly.
 */
export const VISUAL_DIAMETER_RATIO = 0.92;

export const VIRTUAL_HEIGHT = 720;
export const MAX_TARGET_SLOTS = 8;
export const RECENT_HITS_CAPACITY = 16;
export const MIN_ALIVE_TARGETS = 2;
export const SPAWN_SPACING_ATTEMPTS = 12;
export const CYAN_KIDS_DRIFT_SCALE = 0.65;

export interface WallButtonRect {
  readonly u: number;
  readonly v: number;
  readonly halfW: number;
  readonly halfH: number;
}

/** Wall-hittable Title PLAY button (generous, inside lower 75% of wall). */
export const PLAY_BTN: WallButtonRect = Object.freeze({
  u: 0.50,
  v: 0.58,
  halfW: 0.20,
  halfH: 0.11,
});

/** Wall-hittable Title KIDS MODE toggle button. */
export const KIDS_BTN: WallButtonRect = Object.freeze({
  u: 0.50,
  v: 0.80,
  halfW: 0.19,
  halfH: 0.08,
});

/** Wall-hittable RoundOver PLAY AGAIN button. */
export const REPLAY_BTN: WallButtonRect = Object.freeze({
  u: 0.50,
  v: 0.74,
  halfW: 0.21,
  halfH: 0.11,
});

export type TargetKind = 'coral' | 'cyan' | 'gold';
export type TargetPopPhase = 'Title' | 'Playing' | 'RoundOver';

export interface TargetPopTuning {
  readonly roundDurationSec: number;
  readonly maxActiveTargets: number;
  readonly initialTargetCount: number;
  readonly spawnIntervalSec: number;

  readonly coralRadiusU: number;
  readonly cyanRadiusU: number;
  readonly goldRadiusU: number;
  readonly kindergartenRadiusScale: number;
  readonly kindergartenLifetimeScale: number;

  readonly coralLifetimeSec: number;
  readonly cyanLifetimeSec: number;
  readonly goldLifetimeSec: number;
  readonly cyanDriftSpeedU: number;

  readonly coralPoints: number;
  readonly cyanPoints: number;
  readonly goldPoints: number;
  readonly comboTimeoutSec: number;

  readonly goldSpawnChancePct: number;
  readonly cyanSpawnChancePct: number;

  readonly spawnMinU: number;
  readonly spawnMaxU: number;
  readonly spawnMinV: number;
  readonly spawnMaxV: number;
  readonly kindergartenMinV: number;
  readonly kindergartenMaxV: number;
  readonly minTargetSpacingU: number;
}

export function clampNumber(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) {
    return min;
  }
  if (value < min) {
    return min;
  }
  if (value > max) {
    return max;
  }
  return value;
}

export function secondsToSteps(seconds: number): number {
  const steps = Math.round(seconds * SIM_HZ);
  return steps < 1 ? 1 : steps;
}

export function computeMultiplier(combo: number): number {
  if (combo >= 15) {
    return 5;
  }
  if (combo >= 10) {
    return 4;
  }
  if (combo >= 6) {
    return 3;
  }
  if (combo >= 3) {
    return 2;
  }
  return 1;
}

export function computeTargetRadius(
  tuning: TargetPopTuning,
  kind: TargetKind,
  kidsMode: boolean,
): number {
  let baseR: number;
  if (kind === 'gold') {
    baseR = tuning.goldRadiusU;
  } else if (kind === 'cyan') {
    baseR = tuning.cyanRadiusU;
  } else {
    baseR = tuning.coralRadiusU;
  }
  return kidsMode ? baseR * tuning.kindergartenRadiusScale : baseR;
}

export function computeTargetBasePoints(tuning: TargetPopTuning, kind: TargetKind): number {
  if (kind === 'gold') {
    return tuning.goldPoints;
  }
  if (kind === 'cyan') {
    return tuning.cyanPoints;
  }
  return tuning.coralPoints;
}

export function computeTargetLifetimeSteps(
  tuning: TargetPopTuning,
  kind: TargetKind,
  kidsMode: boolean,
): number {
  let baseSec: number;
  if (kind === 'gold') {
    baseSec = tuning.goldLifetimeSec;
  } else if (kind === 'cyan') {
    baseSec = tuning.cyanLifetimeSec;
  } else {
    baseSec = tuning.coralLifetimeSec;
  }
  const effectiveSec = kidsMode ? baseSec * tuning.kindergartenLifetimeScale : baseSec;
  return secondsToSteps(effectiveSec);
}

/**
 * Evaluates 3:2 physical-aspect circular hit test in normalized wall coordinates.
 * Returns `{ hit, distSq }` where `distSq` is in aspect-scaled squared units.
 */
export function testCircleHit3x2(
  hu: number,
  hv: number,
  cu: number,
  cv: number,
  radiusU: number,
): { readonly hit: boolean; readonly distSq: number } {
  const du = (hu - cu) * WALL_ASPECT;
  const dv = hv - cv;
  const rScaled = radiusU * WALL_ASPECT;
  const distSq = du * du + dv * dv;
  const radSq = rScaled * rScaled;
  return { hit: distSq <= radSq, distSq };
}

export function isInsideWallRect(u: number, v: number, rect: WallButtonRect): boolean {
  const du = u >= rect.u ? u - rect.u : rect.u - u;
  const dv = v >= rect.v ? v - rect.v : rect.v - v;
  return du <= rect.halfW && dv <= rect.halfH;
}

/**
 * Computes visual target diameter in virtual canvas pixels.
 * Scales from `min(virtualW, virtualH * 1.5)` so circular visual rims remain strictly
 * inside the 3:2 physical circular hitbox across 16:9, 3:2, and 4:3 displays alike.
 */
export function computeVisualTargetDiameterPx(
  radiusU: number,
  virtualW: number,
  virtualH: number = VIRTUAL_HEIGHT,
  scaleFactor: number = 1,
): number {
  const targetScaleW = Math.min(virtualW, virtualH * WALL_ASPECT);
  return radiusU * 2 * targetScaleW * VISUAL_DIAMETER_RATIO * scaleFactor;
}

export function computeWallButtonSizePx(
  rect: WallButtonRect,
  virtualW: number,
  virtualH: number,
  maxW: number,
  maxH: number,
): { readonly width: number; readonly height: number } {
  const hitW = rect.halfW * 2 * virtualW;
  const hitH = rect.halfH * 2 * virtualH;
  const minW = Math.min(160, hitW * VISUAL_DIAMETER_RATIO);
  const minH = Math.min(64, hitH * VISUAL_DIAMETER_RATIO);
  return {
    width: clampNumber(hitW * VISUAL_DIAMETER_RATIO, minW, maxW),
    height: clampNumber(hitH * VISUAL_DIAMETER_RATIO, minH, maxH),
  };
}
