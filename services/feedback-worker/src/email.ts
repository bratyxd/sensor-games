import type { FetchLike, ValidatedFeedbackInput } from "./types";

export const DEFAULT_FROM_EMAIL = "Sensor Wall Hub <onboarding@resend.dev>";
export const RESEND_API_URL = "https://api.resend.com/emails";
export const MAX_RECENT_ERROR_WARN_LINES = 60;
const RESEND_TIMEOUT_MS = 15_000;
const MAX_INLINE_LOG_LINE_LENGTH = 1000;
const ERROR_WARN_LINE_PATTERN = /\[\s*(FATAL|ERROR|WARN(?:ING)?)\s*\]/i;
const BASE64_ALPHABET =
  "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

export interface ResendAttachment {
  filename: string;
  content: string;
}

export interface ResendEmailPayload {
  from: string;
  to: [string];
  subject: string;
  text: string;
  html: string;
  attachments?: ResendAttachment[];
}

export type EmailSendResult =
  | { ok: true; messageId?: string }
  | { ok: false; statusCode: number };

export function escapeHtml(value: string): string {
  return value
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}

/**
 * Stack-safe, chunked Uint8Array -> standard RFC 4648 Base64 encoder.
 * Never spreads byte arrays into `String.fromCharCode(...)`, so multi-hundred-KB
 * logs encode cleanly without hitting call-stack limits.
 */
export function encodeBytesToBase64(bytes: Uint8Array): string {
  if (bytes.byteLength === 0) {
    return "";
  }

  // Exact multiple of 3 bytes per chunk so padding only occurs on the final chunk.
  const CHUNK_BYTES = 3 * 4096; // 12,288 bytes -> 16,384 base64 chars
  const chunks: string[] = [];

  for (let offset = 0; offset < bytes.byteLength; offset += CHUNK_BYTES) {
    const end = Math.min(offset + CHUNK_BYTES, bytes.byteLength);
    let out = "";
    let i = offset;

    for (; i + 2 < end; i += 3) {
      const triple = (bytes[i]! << 16) | (bytes[i + 1]! << 8) | bytes[i + 2]!;
      out +=
        BASE64_ALPHABET[(triple >>> 18) & 0x3f]! +
        BASE64_ALPHABET[(triple >>> 12) & 0x3f]! +
        BASE64_ALPHABET[(triple >>> 6) & 0x3f]! +
        BASE64_ALPHABET[triple & 0x3f]!;
    }

    const remaining = end - i;
    if (remaining === 1) {
      const b0 = bytes[i]!;
      out +=
        BASE64_ALPHABET[(b0 >>> 2) & 0x3f]! +
        BASE64_ALPHABET[(b0 << 4) & 0x3f]! +
        "==";
    } else if (remaining === 2) {
      const pair = (bytes[i]! << 8) | bytes[i + 1]!;
      out +=
        BASE64_ALPHABET[(pair >>> 10) & 0x3f]! +
        BASE64_ALPHABET[(pair >>> 4) & 0x3f]! +
        BASE64_ALPHABET[(pair << 2) & 0x3f]! +
        "=";
    }

    chunks.push(out);
  }

  return chunks.join("");
}

export function encodeUtf8ToBase64(text: string): string {
  return encodeBytesToBase64(new TextEncoder().encode(text));
}

export function extractRecentErrorAndWarnLines(
  logText: string,
  maxLines: number = MAX_RECENT_ERROR_WARN_LINES,
): string[] {
  if (!logText || maxLines <= 0) {
    return [];
  }

  const lines = logText.split(/\r?\n/);
  const matched: string[] = [];

  for (const rawLine of lines) {
    if (!ERROR_WARN_LINE_PATTERN.test(rawLine)) {
      continue;
    }
    const cleaned = rawLine
      .replace(/[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F]/g, "")
      .trimEnd();
    if (cleaned.length === 0) {
      continue;
    }
    if (cleaned.length > MAX_INLINE_LOG_LINE_LENGTH) {
      matched.push(`${cleaned.slice(0, MAX_INLINE_LOG_LINE_LENGTH - 3)}...`);
    } else {
      matched.push(cleaned);
    }
  }

  if (matched.length <= maxLines) {
    return matched;
  }
  return matched.slice(matched.length - maxLines);
}

function formatOptional(value: string | null): string {
  return value ?? "(not provided)";
}

export function buildFeedbackEmail(
  feedbackId: number,
  createdAtIso: string,
  input: ValidatedFeedbackInput,
  fromEmail: string,
  toEmail: string,
): ResendEmailPayload {
  const safeSubjectTitle = input.title.replace(/[\r\n]+/g, " ").trim();
  const subject = `[SensorWall Feedback #${feedbackId}] ${safeSubjectTitle}`;

  const hasLogText = input.logText !== null && input.logText.length > 0;
  const logFilename = `feedback-${feedbackId}-engine.log`;
  const logBytes = hasLogText ? new TextEncoder().encode(input.logText!) : null;
  const recentErrorWarnLines = hasLogText
    ? extractRecentErrorAndWarnLines(input.logText!)
    : [];

  const textLines = [
    `Sensor Wall Hub Feedback #${feedbackId}`,
    `========================================`,
    `Feedback ID:  #${feedbackId}`,
    `Submitted At: ${createdAtIso}`,
    `Title:        ${input.title}`,
    `Game ID:      ${formatOptional(input.gameId)}`,
    `Game Version: ${formatOptional(input.gameVersion)}`,
    `Hub Version:  ${formatOptional(input.hubVersion)}`,
  ];

  if (hasLogText && logBytes) {
    textLines.push(
      `Attached Log: ${logFilename} (${logBytes.byteLength} bytes)`,
    );
  }

  textLines.push(
    ``,
    `Description`,
    `-----------`,
    input.description,
    ``,
    `Diagnostics`,
    `-----------`,
    input.diagnostics ?? "(none provided)",
  );

  if (hasLogText) {
    textLines.push(
      ``,
      `Recent Errors & Warnings`,
      `------------------------`,
      recentErrorWarnLines.length > 0
        ? recentErrorWarnLines.join("\n")
        : "(no [ERROR] or [WARN] lines found in attached log)",
    );
  }

  const htmlRows = [
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; width: 140px; background: #f9fafb;">Feedback ID</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">#${escapeHtml(String(feedbackId))}</td></tr>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Submitted At</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(createdAtIso)}</td></tr>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Title</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(input.title)}</td></tr>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Game ID</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(formatOptional(input.gameId))}</td></tr>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Game Version</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(formatOptional(input.gameVersion))}</td></tr>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Hub Version</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(formatOptional(input.hubVersion))}</td></tr>`,
  ];

  if (hasLogText && logBytes) {
    htmlRows.push(
      `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Attached Log</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(logFilename)} (${escapeHtml(String(logBytes.byteLength))} bytes)</td></tr>`,
    );
  }

  const htmlParts = [
    `<!doctype html>`,
    `<html lang="en">`,
    `<body style="font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif; color: #1f2937; line-height: 1.5; max-width: 720px; margin: 0 auto; padding: 16px;">`,
    `  <h2 style="margin: 0 0 12px 0; color: #111827;">Sensor Wall Feedback #${escapeHtml(String(feedbackId))}</h2>`,
    `  <table style="border-collapse: collapse; width: 100%; margin-bottom: 16px; font-size: 14px;">`,
    `    <tbody>`,
    ...htmlRows,
    `    </tbody>`,
    `  </table>`,
    `  <h3 style="margin: 16px 0 8px 0; font-size: 15px; color: #111827;">Description</h3>`,
    `  <div style="white-space: pre-wrap; padding: 12px; border: 1px solid #e5e7eb; border-radius: 6px; background: #ffffff; font-size: 14px;">${escapeHtml(input.description)}</div>`,
    `  <h3 style="margin: 16px 0 8px 0; font-size: 15px; color: #111827;">Diagnostics</h3>`,
    `  <pre style="white-space: pre-wrap; word-break: break-word; padding: 12px; border: 1px solid #e5e7eb; border-radius: 6px; background: #f3f4f6; font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 12px; margin: 0;">${escapeHtml(input.diagnostics ?? "(none provided)")}</pre>`,
  ];

  if (hasLogText) {
    const issuesBlock =
      recentErrorWarnLines.length > 0
        ? recentErrorWarnLines.join("\n")
        : "(no [ERROR] or [WARN] lines found in attached log)";
    htmlParts.push(
      `  <h3 style="margin: 16px 0 8px 0; font-size: 15px; color: #111827;">Recent Errors &amp; Warnings</h3>`,
      `  <pre style="white-space: pre-wrap; word-break: break-word; padding: 12px; border: 1px solid #fecaca; border-radius: 6px; background: #fef2f2; font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 12px; margin: 0;">${escapeHtml(issuesBlock)}</pre>`,
    );
  }

  htmlParts.push(`</body>`, `</html>`);

  const payload: ResendEmailPayload = {
    from: fromEmail,
    to: [toEmail],
    subject,
    text: textLines.join("\n"),
    html: htmlParts.join("\n"),
  };

  if (hasLogText && logBytes) {
    payload.attachments = [
      {
        filename: logFilename,
        content: encodeBytesToBase64(logBytes),
      },
    ];
  }

  return payload;
}

export async function sendFeedbackEmail(
  payload: ResendEmailPayload,
  apiKey: string,
  feedbackId: number,
  fetchFn: FetchLike = (input, init) => fetch(input, init),
): Promise<EmailSendResult> {
  const init: RequestInit = {
    method: "POST",
    headers: {
      Authorization: `Bearer ${apiKey}`,
      "Content-Type": "application/json",
      "User-Agent": "sensor-games-feedback-worker/1.0",
      "Idempotency-Key": `sensor-games-feedback-${feedbackId}`,
    },
    body: JSON.stringify(payload),
  };

  if (
    typeof AbortSignal !== "undefined" &&
    typeof AbortSignal.timeout === "function"
  ) {
    init.signal = AbortSignal.timeout(RESEND_TIMEOUT_MS);
  }

  let response: Response;
  try {
    response = await fetchFn(RESEND_API_URL, init);
  } catch {
    return { ok: false, statusCode: 0 };
  }

  if (!response.ok) {
    // Intentionally discard Resend's raw error body so recipient addresses or
    // credentials echoed by upstream errors can NEVER leak to logs or clients.
    try {
      await response.body?.cancel();
    } catch {
      // Ignore cancel failures.
    }
    return { ok: false, statusCode: response.status };
  }

  try {
    const data = (await response.json()) as { id?: unknown };
    return {
      ok: true,
      messageId: typeof data.id === "string" ? data.id : undefined,
    };
  } catch {
    return { ok: true };
  }
}
