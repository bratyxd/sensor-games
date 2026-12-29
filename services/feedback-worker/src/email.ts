import type { FetchLike, ValidatedFeedbackInput } from "./types";

export const DEFAULT_FROM_EMAIL = "Sensor Wall Hub <onboarding@resend.dev>";
export const RESEND_API_URL = "https://api.resend.com/emails";
const RESEND_TIMEOUT_MS = 15_000;

export interface ResendEmailPayload {
  from: string;
  to: [string];
  subject: string;
  text: string;
  html: string;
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

  const textLines = [
    `Sensor Wall Hub Feedback #${feedbackId}`,
    `========================================`,
    `Feedback ID:  #${feedbackId}`,
    `Submitted At: ${createdAtIso}`,
    `Title:        ${input.title}`,
    `Game ID:      ${formatOptional(input.gameId)}`,
    `Game Version: ${formatOptional(input.gameVersion)}`,
    `Hub Version:  ${formatOptional(input.hubVersion)}`,
    ``,
    `Description`,
    `-----------`,
    input.description,
    ``,
    `Diagnostics`,
    `-----------`,
    input.diagnostics ?? "(none provided)",
  ];

  const html = [
    `<!doctype html>`,
    `<html lang="en">`,
    `<body style="font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif; color: #1f2937; line-height: 1.5; max-width: 720px; margin: 0 auto; padding: 16px;">`,
    `  <h2 style="margin: 0 0 12px 0; color: #111827;">Sensor Wall Feedback #${escapeHtml(String(feedbackId))}</h2>`,
    `  <table style="border-collapse: collapse; width: 100%; margin-bottom: 16px; font-size: 14px;">`,
    `    <tbody>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; width: 140px; background: #f9fafb;">Feedback ID</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">#${escapeHtml(String(feedbackId))}</td></tr>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Submitted At</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(createdAtIso)}</td></tr>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Title</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(input.title)}</td></tr>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Game ID</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(formatOptional(input.gameId))}</td></tr>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Game Version</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(formatOptional(input.gameVersion))}</td></tr>`,
    `      <tr><td style="padding: 6px 10px; border: 1px solid #e5e7eb; font-weight: 600; background: #f9fafb;">Hub Version</td><td style="padding: 6px 10px; border: 1px solid #e5e7eb;">${escapeHtml(formatOptional(input.hubVersion))}</td></tr>`,
    `    </tbody>`,
    `  </table>`,
    `  <h3 style="margin: 16px 0 8px 0; font-size: 15px; color: #111827;">Description</h3>`,
    `  <div style="white-space: pre-wrap; padding: 12px; border: 1px solid #e5e7eb; border-radius: 6px; background: #ffffff; font-size: 14px;">${escapeHtml(input.description)}</div>`,
    `  <h3 style="margin: 16px 0 8px 0; font-size: 15px; color: #111827;">Diagnostics</h3>`,
    `  <pre style="white-space: pre-wrap; word-break: break-word; padding: 12px; border: 1px solid #e5e7eb; border-radius: 6px; background: #f3f4f6; font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 12px; margin: 0;">${escapeHtml(input.diagnostics ?? "(none provided)")}</pre>`,
    `</body>`,
    `</html>`,
  ].join("\n");

  return {
    from: fromEmail,
    to: [toEmail],
    subject,
    text: textLines.join("\n"),
    html,
  };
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
