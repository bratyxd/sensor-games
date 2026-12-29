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
import type { Env, HandlerDependencies } from "./types";
import {
  isJsonContentType,
  readBoundedBodyText,
  validateFeedbackPayload,
} from "./validation";

const BASE_SECURITY_HEADERS: Record<string, string> = {
  "Content-Type": "application/json; charset=utf-8",
  "Cache-Control": "no-store",
  "X-Content-Type-Options": "nosniff",
  "Referrer-Policy": "no-referrer",
};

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
  const clientIp = extractClientIp(request);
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
      feedback.diagnostics,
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
