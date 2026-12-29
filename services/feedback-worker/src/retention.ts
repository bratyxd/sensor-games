import type { Env } from "./types";

export const DEFAULT_RETENTION_DAYS = 30;
export const RATE_LIMIT_RETENTION_MS = 24 * 60 * 60 * 1000; // 24 hours
const MS_PER_DAY = 24 * 60 * 60 * 1000;

export interface RetentionPruneResult {
  feedbackCutoffIso: string;
  rateLimitCutoffMs: number;
  feedbackDeleted: number;
  rateLimitsDeleted: number;
}

export function parseRetentionDays(
  env: Pick<Env, "RETENTION_DAYS">,
): number {
  const parsed = Number.parseInt(env.RETENTION_DAYS ?? "", 10);
  if (Number.isFinite(parsed) && parsed > 0) {
    return parsed;
  }
  return DEFAULT_RETENTION_DAYS;
}

/**
 * Deletes expired `feedback` rows (older than `retentionDays`) and stale
 * `rate_limits` rows (older than 24 hours).
 *
 * Because `feedback.id` uses `INTEGER PRIMARY KEY AUTOINCREMENT`, SQLite
 * preserves `sqlite_sequence` across DELETE statements, so future Feedback IDs
 * remain strictly monotonic and NEVER reset or collide after pruning.
 */
export async function pruneExpiredRecords(
  db: D1Database,
  retentionDays: number = DEFAULT_RETENTION_DAYS,
  nowMs: number = Date.now(),
): Promise<RetentionPruneResult> {
  const effectiveDays =
    Number.isFinite(retentionDays) && retentionDays > 0
      ? Math.floor(retentionDays)
      : DEFAULT_RETENTION_DAYS;

  const feedbackCutoffIso = new Date(
    nowMs - effectiveDays * MS_PER_DAY,
  ).toISOString();
  const rateLimitCutoffMs = nowMs - RATE_LIMIT_RETENTION_MS;

  const feedbackResult = await db
    .prepare("DELETE FROM feedback WHERE created_at < ?")
    .bind(feedbackCutoffIso)
    .run();

  const rateLimitsResult = await db
    .prepare("DELETE FROM rate_limits WHERE created_at_ms < ?")
    .bind(rateLimitCutoffMs)
    .run();

  return {
    feedbackCutoffIso,
    rateLimitCutoffMs,
    feedbackDeleted: Number(feedbackResult.meta?.changes ?? 0),
    rateLimitsDeleted: Number(rateLimitsResult.meta?.changes ?? 0),
  };
}
