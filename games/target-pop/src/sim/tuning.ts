import { MAX_TARGET_SLOTS, clampNumber, type TargetPopTuning } from './constants.ts';

export const DEFAULT_TUNING: TargetPopTuning = Object.freeze({
  roundDurationSec: 60.0,
  maxActiveTargets: 5,
  initialTargetCount: 3,
  spawnIntervalSec: 0.85,

  coralRadiusU: 0.044,
  cyanRadiusU: 0.040,
  goldRadiusU: 0.038,
  kindergartenRadiusScale: 1.25,
  kindergartenLifetimeScale: 1.35,

  coralLifetimeSec: 7.5,
  cyanLifetimeSec: 6.5,
  goldLifetimeSec: 4.6,
  cyanDriftSpeedU: 0.075,

  coralPoints: 100,
  cyanPoints: 150,
  goldPoints: 300,
  comboTimeoutSec: 4.0,

  goldSpawnChancePct: 18,
  cyanSpawnChancePct: 32,

  spawnMinU: 0.13,
  spawnMaxU: 0.87,
  spawnMinV: 0.20,
  spawnMaxV: 0.86,
  kindergartenMinV: 0.30,
  kindergartenMaxV: 0.88,
  minTargetSpacingU: 0.14,
});

function readClampedFloat(
  obj: Record<string, unknown>,
  key: string,
  fallback: number,
  min: number,
  max: number,
): number {
  const raw = obj[key];
  if (typeof raw !== 'number' || !Number.isFinite(raw)) {
    return fallback;
  }
  return clampNumber(raw, min, max);
}

function readClampedInt(
  obj: Record<string, unknown>,
  key: string,
  fallback: number,
  min: number,
  max: number,
): number {
  const raw = obj[key];
  if (typeof raw !== 'number' || !Number.isFinite(raw)) {
    return fallback;
  }
  const truncated = Math.trunc(raw);
  return Math.trunc(clampNumber(truncated, min, max));
}

/**
 * Safely parses `assets/tuning.json` data into clamped {@link TargetPopTuning}.
 * Ignores non-object roots, nested objects/arrays under scalar keys, and non-finite values.
 */
export function parseTargetPopTuning(raw: unknown): TargetPopTuning {
  if (typeof raw !== 'object' || raw === null || Array.isArray(raw)) {
    return DEFAULT_TUNING;
  }
  const obj = raw as Record<string, unknown>;
  const def = DEFAULT_TUNING;

  return {
    roundDurationSec: readClampedFloat(obj, 'round_duration_sec', def.roundDurationSec, 5, 600),
    maxActiveTargets: readClampedInt(obj, 'max_active_targets', def.maxActiveTargets, 1, MAX_TARGET_SLOTS),
    initialTargetCount: readClampedInt(obj, 'initial_target_count', def.initialTargetCount, 1, MAX_TARGET_SLOTS),
    spawnIntervalSec: readClampedFloat(obj, 'spawn_interval_sec', def.spawnIntervalSec, 0.15, 10),

    coralRadiusU: readClampedFloat(obj, 'coral_radius_u', def.coralRadiusU, 0.02, 0.15),
    cyanRadiusU: readClampedFloat(obj, 'cyan_radius_u', def.cyanRadiusU, 0.02, 0.15),
    goldRadiusU: readClampedFloat(obj, 'gold_radius_u', def.goldRadiusU, 0.02, 0.15),
    kindergartenRadiusScale: readClampedFloat(obj, 'kindergarten_radius_scale', def.kindergartenRadiusScale, 1.0, 2.0),
    kindergartenLifetimeScale: readClampedFloat(obj, 'kindergarten_lifetime_scale', def.kindergartenLifetimeScale, 1.0, 2.5),

    coralLifetimeSec: readClampedFloat(obj, 'coral_lifetime_sec', def.coralLifetimeSec, 1.5, 30),
    cyanLifetimeSec: readClampedFloat(obj, 'cyan_lifetime_sec', def.cyanLifetimeSec, 1.5, 30),
    goldLifetimeSec: readClampedFloat(obj, 'gold_lifetime_sec', def.goldLifetimeSec, 1.5, 30),
    cyanDriftSpeedU: readClampedFloat(obj, 'cyan_drift_speed_u', def.cyanDriftSpeedU, 0.0, 0.4),

    coralPoints: readClampedInt(obj, 'coral_points', def.coralPoints, 10, 10000),
    cyanPoints: readClampedInt(obj, 'cyan_points', def.cyanPoints, 10, 10000),
    goldPoints: readClampedInt(obj, 'gold_points', def.goldPoints, 10, 10000),
    comboTimeoutSec: readClampedFloat(obj, 'combo_timeout_sec', def.comboTimeoutSec, 0.5, 20),

    goldSpawnChancePct: readClampedInt(obj, 'gold_spawn_chance_pct', def.goldSpawnChancePct, 0, 80),
    cyanSpawnChancePct: readClampedInt(obj, 'cyan_spawn_chance_pct', def.cyanSpawnChancePct, 0, 80),

    spawnMinU: readClampedFloat(obj, 'spawn_min_u', def.spawnMinU, 0.05, 0.45),
    spawnMaxU: readClampedFloat(obj, 'spawn_max_u', def.spawnMaxU, 0.55, 0.95),
    spawnMinV: readClampedFloat(obj, 'spawn_min_v', def.spawnMinV, 0.12, 0.50),
    spawnMaxV: readClampedFloat(obj, 'spawn_max_v', def.spawnMaxV, 0.55, 0.94),
    kindergartenMinV: readClampedFloat(obj, 'kindergarten_min_v', def.kindergartenMinV, 0.25, 0.65),
    kindergartenMaxV: readClampedFloat(obj, 'kindergarten_max_v', def.kindergartenMaxV, 0.70, 0.95),
    minTargetSpacingU: readClampedFloat(obj, 'min_target_spacing_u', def.minTargetSpacingU, 0.05, 0.35),
  };
}
