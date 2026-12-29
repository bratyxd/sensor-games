export interface Env {
  FEEDBACK_DB: D1Database;
  /**
   * Runtime secret configured exclusively via Cloudflare Worker Secrets
   * (`npx cf workers secrets update FEEDBACK_TO_EMAIL --worker sensor-games-feedback --type secret_text ...`).
   * NEVER commit, log, or return this value in HTTP responses.
   */
  FEEDBACK_TO_EMAIL?: string;
  /**
   * Runtime secret configured exclusively via Cloudflare Worker Secrets
   * (`npx cf workers secrets update RESEND_API_KEY --worker sensor-games-feedback --type secret_text ...`).
   * NEVER commit, log, or return this value in HTTP responses.
   */
  RESEND_API_KEY?: string;
  /**
   * Optional runtime secret used to salt SHA-256 client IP hashes.
   */
  IP_HASH_SALT?: string;
  /**
   * Public sender address (non-secret binding in `cloudflare.config.ts`).
   * Defaults to `Sensor Wall Hub <onboarding@resend.dev>`.
   */
  FEEDBACK_FROM_EMAIL?: string;
  /**
   * Deployment environment label (e.g. `production`, `staging`, `development`, `test`).
   */
  ENVIRONMENT?: string;
  /**
   * Optional shared app identifier. When non-empty, POST /v1/feedback requires
   * an identical `X-App-Id` request header.
   */
  ALLOWED_APP_ID?: string;
  /**
   * Optional positive integer string overriding max requests per IP per window (default: 5).
   */
  RATE_LIMIT_MAX_REQUESTS?: string;
  /**
   * Optional positive integer string overriding rate-limit window in seconds (default: 600).
   */
  RATE_LIMIT_WINDOW_SECONDS?: string;
  /**
   * Optional positive integer string overriding D1 feedback retention window in days (default: 30).
   */
  RETENTION_DAYS?: string;
}

export interface ValidatedFeedbackInput {
  title: string;
  description: string;
  gameId: string | null;
  gameVersion: string | null;
  hubVersion: string | null;
  diagnostics: string | null;
  logText: string | null;
}

export type FetchLike = (input: string, init?: RequestInit) => Promise<Response>;

export interface ExecutionContextLike {
  waitUntil(promise: Promise<unknown>): void;
}

export interface HandlerDependencies {
  fetchFn?: FetchLike;
  now?: () => number;
  ctx?: ExecutionContextLike;
}
