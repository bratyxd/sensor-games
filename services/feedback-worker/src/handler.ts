import {
  buildFeedbackEmail,
  DEFAULT_FROM_EMAIL,
  sendFeedbackEmail,
} from "./email";
import {
  consumeRateLimit,
  extractClientIp,
  hashClientIp,
  parseRateLimitConfig,
} from "./rateLimit";
import { parseRetentionDays, pruneExpiredRecords } from "./retention";
import type { Env, ExecutionContextLike, HandlerDependencies } from "./types";
import {
  isJsonContentType,
  readBoundedBodyText,
  validateFeedbackPayload,
} from "./validation";

export const D1_DIAGNOSTICS_MAX_LENGTH = 1024;
const DIAGNOSTICS_TRUNCATION_SUFFIX = "\n...[truncated]";

const BASE_SECURITY_HEADERS: Record<string, string> = {
  "Content-Type": "application/json; charset=utf-8",
  "Cache-Control": "no-store",
  "X-Content-Type-Options": "nosniff",
  "Referrer-Policy": "no-referrer",
};

export function summarizeDiagnosticsForD1(
  diagnostics: string | null,
  maxLength: number = D1_DIAGNOSTICS_MAX_LENGTH,
): string | null {
  if (!diagnostics || diagnostics.length === 0) {
    return null;
  }
  if (diagnostics.length <= maxLength) {
    return diagnostics;
  }
  if (maxLength <= DIAGNOSTICS_TRUNCATION_SUFFIX.length) {
    return diagnostics.slice(0, maxLength);
  }

  let end = maxLength - DIAGNOSTICS_TRUNCATION_SUFFIX.length;
  // Avoid slicing in the middle of a UTF-16 surrogate pair.
  if (
    end > 0 &&
    end < diagnostics.length &&
    diagnostics.charCodeAt(end - 1) >= 0xd800 &&
    diagnostics.charCodeAt(end - 1) <= 0xdbff
  ) {
    end -= 1;
  }

  return `${diagnostics.slice(0, end).trimEnd()}${DIAGNOSTICS_TRUNCATION_SUFFIX}`;
}

function scheduleOpportunisticPrune(
  env: Env,
  nowMs: number,
  ctx?: ExecutionContextLike,
): void {
  if (!ctx || typeof ctx.waitUntil !== "function") {
    return;
  }

  const retentionDays = parseRetentionDays(env);
  try {
    ctx.waitUntil(
      pruneExpiredRecords(env.FEEDBACK_DB, retentionDays, nowMs).catch(() => {
        // Non-blocking opportunistic cleanup: swallow errors so requests never fail.
      }),
    );
  } catch {
    // Ignore waitUntil scheduling errors in unusual runtime contexts.
  }
}

export function createJsonResponse(
  body: unknown,
  status: number,
  extraHeaders?: Record<string, string>,
): Response {
  const headers = new Headers(BASE_SECURITY_HEADERS);
  if (extraHeaders) {
    for (const [key, value] of Object.entries(extraHeaders)) {
      headers.set(key, value);
    }
  }
  return new Response(JSON.stringify(body), { status, headers });
}

function isPlausibleEmail(value: string): boolean {
  if (value.length < 3 || value.length > 320) {
    return false;
  }
  if (/[\s\r\n]/.test(value)) {
    return false;
  }
  const atIndex = value.indexOf("@");
  return atIndex > 0 && atIndex < value.length - 1;
}

async function handleFeedbackPost(
  request: Request,
  env: Env,
  deps: HandlerDependencies,
): Promise<Response> {
  const allowedAppId = env.ALLOWED_APP_ID?.trim();
  if (allowedAppId) {
    const providedAppId = request.headers.get("X-App-Id")?.trim();
    if (providedAppId !== allowedAppId) {
      return createJsonResponse({ ok: false, error: "Forbidden." }, 403);
    }
  }

  if (!isJsonContentType(request.headers.get("Content-Type"))) {
    return createJsonResponse(
      { ok: false, error: "Content-Type must be application/json." },
      415,
    );
  }

  const bodyResult = await readBoundedBodyText(request);
  if (!bodyResult.ok) {
    return createJsonResponse(
      { ok: false, error: bodyResult.error },
      bodyResult.status,
    );
  }

  let parsedBody: unknown;
  try {
    parsedBody = JSON.parse(bodyResult.text);
  } catch {
    return createJsonResponse(
      { ok: false, error: "Invalid JSON payload." },
      400,
    );
  }

  const validation = validateFeedbackPayload(parsedBody);
  if (!validation.ok) {
    return createJsonResponse(
      {
        ok: false,
        error: validation.error,
        details: validation.details,
      },
      400,
    );
  }

  const toEmail = env.FEEDBACK_TO_EMAIL?.trim() ?? "";
  const resendApiKey = env.RESEND_API_KEY?.trim() ?? "";
  if (!isPlausibleEmail(toEmail) || resendApiKey.length === 0) {
    return createJsonResponse(
      { ok: false, error: "Feedback service is not configured." },
      500,
    );
  }

  const nowMs = deps.now ? deps.now() : Date.now();
  const clientIp = extractClientIp(request, env);
  const ipHash = await hashClientIp(clientIp, env.IP_HASH_SALT);
  const rateLimitConfig = parseRateLimitConfig(env);

  const rateLimitDecision = await consumeRateLimit(
    env.FEEDBACK_DB,
    ipHash,
    nowMs,
    rateLimitConfig,
  );
  if (!rateLimitDecision.allowed) {
    return createJsonResponse(
      {
        ok: false,
        error: "Too many feedback submissions. Please try again later.",
      },
      429,
      { "Retry-After": String(rateLimitDecision.retryAfterSeconds) },
    );
  }

  const fromEmail = env.FEEDBACK_FROM_EMAIL?.trim() || DEFAULT_FROM_EMAIL;
  const createdAtIso = new Date(nowMs).toISOString();
  const feedback = validation.data;
  // Keep D1 rows compact: NEVER store `logText` in D1, and cap stored
  // `diagnostics` to a compact summary (<= 1,024 chars) while the full
  // diagnostics & log attachment are delivered via Resend email.
  const compactDiagnostics = summarizeDiagnosticsForD1(feedback.diagnostics);

  // Strictly atomic Feedback ID allocation via SQLite INTEGER PRIMARY KEY AUTOINCREMENT.
  const inserted = await env.FEEDBACK_DB.prepare(
    `INSERT INTO feedback (
       created_at,
       title,
       description,
       game_id,
       game_version,
       hub_version,
       diagnostics,
       client_ip_hash,
       email_status
     )
     VALUES (?, ?, ?, ?, ?, ?, ?, ?, 'pending')
     RETURNING id`,
  )
    .bind(
      createdAtIso,
      feedback.title,
      feedback.description,
      feedback.gameId,
      feedback.gameVersion,
      feedback.hubVersion,
      compactDiagnostics,
      ipHash,
    )
    .first<{ id: number | bigint }>();

  const feedbackId =
    inserted?.id !== undefined && inserted?.id !== null
      ? Number(inserted.id)
      : Number.NaN;

  if (!Number.isSafeInteger(feedbackId) || feedbackId <= 0) {
    return createJsonResponse(
      { ok: false, error: "Failed to record feedback." },
      500,
    );
  }

  // Run opportunistic 30-day retention cleanup asynchronously after allocation.
  scheduleOpportunisticPrune(env, nowMs, deps.ctx);

  const emailPayload = buildFeedbackEmail(
    feedbackId,
    createdAtIso,
    feedback,
    fromEmail,
    toEmail,
  );

  const delivery = await sendFeedbackEmail(
    emailPayload,
    resendApiKey,
    feedbackId,
    deps.fetchFn,
  );

  const emailStatus = delivery.ok ? "sent" : "failed";
  try {
    await env.FEEDBACK_DB.prepare(
      "UPDATE feedback SET email_status = ? WHERE id = ?",
    )
      .bind(emailStatus, feedbackId)
      .run();
  } catch {
    // Do not mask delivery outcome or leak internal database errors.
  }

  if (!delivery.ok) {
    // Log only non-sensitive metadata (never log recipient email, API key, or upstream error body).
    console.error(
      `[feedback-worker] Email delivery failed for feedback #${feedbackId} (upstream status=${delivery.statusCode}).`,
    );
    return createJsonResponse(
      {
        ok: false,
        error: "Unable to deliver feedback right now. Please try again later.",
      },
      502,
    );
  }

  return createJsonResponse({ ok: true, feedbackId }, 201);
}

export async function handleRequest(
  request: Request,
  env: Env,
  deps: HandlerDependencies = {},
): Promise<Response> {
  try {
    const url = new URL(request.url);
    const pathname = url.pathname;
    const method = request.method.toUpperCase();

    if (pathname === "/health") {
      if (method !== "GET") {
        return createJsonResponse(
          { ok: false, error: "Method not allowed." },
          405,
          { Allow: "GET" },
        );
      }
      return createJsonResponse(
        { ok: true, service: "sensor-games-feedback" },
        200,
      );
    }

    if (pathname === "/v1/feedback") {
      if (method !== "POST") {
        return createJsonResponse(
          { ok: false, error: "Method not allowed." },
          405,
          { Allow: "POST" },
        );
      }
      return await handleFeedbackPost(request, env, deps);
    }

    return createJsonResponse({ ok: false, error: "Not found." }, 404);
  } catch {
    // Safety net: never leak unexpected exception messages, stack traces, or env secrets.
    return createJsonResponse(
      { ok: false, error: "Internal server error." },
      500,
    );
  }
}
