import type { Env } from "./types";

export const DEFAULT_RATE_LIMIT_MAX_REQUESTS = 5;
export const DEFAULT_RATE_LIMIT_WINDOW_SECONDS = 600; // 10 minutes
const DEFAULT_IP_HASH_SALT = "sensor-games-feedback-ip-v1";

export interface RateLimitConfig {
  maxRequests: number;
  windowMs: number;
}

export type RateLimitDecision =
  | { allowed: true }
  | { allowed: false; retryAfterSeconds: number };

export function parseRateLimitConfig(env: Env): RateLimitConfig {
  const parsedMax = Number.parseInt(env.RATE_LIMIT_MAX_REQUESTS ?? "", 10);
  const parsedWindowSec = Number.parseInt(
    env.RATE_LIMIT_WINDOW_SECONDS ?? "",
    10,
  );

  const maxRequests =
    Number.isFinite(parsedMax) && parsedMax > 0
      ? parsedMax
      : DEFAULT_RATE_LIMIT_MAX_REQUESTS;

  const windowSeconds =
    Number.isFinite(parsedWindowSec) && parsedWindowSec > 0
      ? parsedWindowSec
      : DEFAULT_RATE_LIMIT_WINDOW_SECONDS;

  return {
    maxRequests,
    windowMs: windowSeconds * 1000,
  };
}

export function isLocalOrTestEnvironment(
  env?: Pick<Env, "ENVIRONMENT">,
): boolean {
  const normalized = env?.ENVIRONMENT?.trim().toLowerCase();
  return normalized === "test" || normalized === "development";
}

export function extractClientIp(
  request: Request,
  env?: Pick<Env, "ENVIRONMENT">,
): string {
  const cfIp = request.headers.get("CF-Connecting-IP")?.trim();
  if (cfIp) {
    return cfIp;
  }

  // Only trust X-Forwarded-For fallback in explicit local dev/test environments.
  // In production (and whenever ENVIRONMENT is unset/other), rely exclusively on
  // Cloudflare's edge-populated CF-Connecting-IP header and fail closed to "unknown".
  if (isLocalOrTestEnvironment(env)) {
    const forwardedFor = request.headers.get("X-Forwarded-For");
    if (forwardedFor) {
      const firstIp = forwardedFor.split(",", 1)[0]?.trim();
      if (firstIp) {
        return firstIp;
      }
    }
  }

  return "unknown";
}

export async function hashClientIp(ip: string, salt?: string): Promise<string> {
  const effectiveSalt = salt && salt.trim().length > 0 ? salt : DEFAULT_IP_HASH_SALT;
  const input = new TextEncoder().encode(`${effectiveSalt}:${ip}`);
  const digest = await crypto.subtle.digest("SHA-256", input);
  const bytes = new Uint8Array(digest);

  let hex = "";
  for (let i = 0; i < bytes.length; i += 1) {
    hex += bytes[i]!.toString(16).padStart(2, "0");
  }
  return hex;
}

export async function consumeRateLimit(
  db: D1Database,
  ipHash: string,
  nowMs: number,
  config: RateLimitConfig,
): Promise<RateLimitDecision> {
  const cutoffMs = nowMs - config.windowMs;

  // Prune expired sliding-window entries so the table stays bounded.
  await db
    .prepare("DELETE FROM rate_limits WHERE created_at_ms <= ?")
    .bind(cutoffMs)
    .run();

  // Atomically record this request only if fewer than `maxRequests` active
  // entries exist for this hashed IP within the sliding window.
  const inserted = await db
    .prepare(
      `INSERT INTO rate_limits (ip_hash, created_at_ms)
       SELECT ?, ?
       WHERE (
         SELECT COUNT(*) FROM rate_limits
         WHERE ip_hash = ? AND created_at_ms > ?
       ) < ?
       RETURNING id`,
    )
    .bind(ipHash, nowMs, ipHash, cutoffMs, config.maxRequests)
    .first<{ id: number | bigint }>();

  if (inserted && inserted.id !== null && inserted.id !== undefined) {
    return { allowed: true };
  }

  const oldest = await db
    .prepare(
      `SELECT MIN(created_at_ms) AS oldest_ms
       FROM rate_limits
       WHERE ip_hash = ? AND created_at_ms > ?`,
    )
    .bind(ipHash, cutoffMs)
    .first<{ oldest_ms: number | bigint | null }>();

  const oldestMs =
    oldest?.oldest_ms !== null && oldest?.oldest_ms !== undefined
      ? Number(oldest.oldest_ms)
      : nowMs;

  const remainingMs = oldestMs + config.windowMs - nowMs;
  const retryAfterSeconds = Math.max(1, Math.ceil(remainingMs / 1000));

  return {
    allowed: false,
    retryAfterSeconds,
  };
}
