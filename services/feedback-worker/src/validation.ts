import type { ValidatedFeedbackInput } from "./types";

export const MAX_BODY_BYTES = 768 * 1024; // 768 KB
export const TITLE_MIN_LENGTH = 3;
export const TITLE_MAX_LENGTH = 120;
export const DESCRIPTION_MIN_LENGTH = 10;
export const DESCRIPTION_MAX_LENGTH = 4000;
export const META_FIELD_MAX_LENGTH = 64;
export const DIAGNOSTICS_MAX_LENGTH = 16000;
export const LOG_TEXT_MAX_LENGTH = 512 * 1024; // 524,288 chars (512 KB)

export type BodyReadResult =
  | { ok: true; text: string }
  | { ok: false; status: 400 | 413; error: string };

export type ValidationResult =
  | { ok: true; data: ValidatedFeedbackInput }
  | { ok: false; error: string; details: string[] };

export function isJsonContentType(contentTypeHeader: string | null): boolean {
  if (!contentTypeHeader) {
    return false;
  }
  const mediaType = contentTypeHeader.split(";", 1)[0]?.trim().toLowerCase();
  return mediaType === "application/json";
}

export async function readBoundedBodyText(
  request: Request,
  maxBytes: number = MAX_BODY_BYTES,
): Promise<BodyReadResult> {
  const contentLengthHeader = request.headers.get("Content-Length");
  if (contentLengthHeader !== null) {
    const trimmed = contentLengthHeader.trim();
    if (/^\d+$/.test(trimmed)) {
      const declaredBytes = Number(trimmed);
      if (declaredBytes > maxBytes) {
        return {
          ok: false,
          status: 413,
          error: `Request body exceeds maximum size of ${maxBytes} bytes.`,
        };
      }
    }
  }

  if (!request.body) {
    return {
      ok: false,
      status: 400,
      error: "Request body is required.",
    };
  }

  const reader = request.body.getReader();
  const chunks: Uint8Array[] = [];
  let totalBytes = 0;

  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) {
        break;
      }
      if (!value || value.byteLength === 0) {
        continue;
      }

      totalBytes += value.byteLength;
      if (totalBytes > maxBytes) {
        try {
          await reader.cancel();
        } catch {
          // Ignore stream cancellation errors after enforcing the limit.
        }
        return {
          ok: false,
          status: 413,
          error: `Request body exceeds maximum size of ${maxBytes} bytes.`,
        };
      }

      chunks.push(value);
    }
  } finally {
    reader.releaseLock();
  }

  if (totalBytes === 0) {
    return {
      ok: false,
      status: 400,
      error: "Request body must not be empty.",
    };
  }

  const merged = new Uint8Array(totalBytes);
  let offset = 0;
  for (const chunk of chunks) {
    merged.set(chunk, offset);
    offset += chunk.byteLength;
  }

  let text: string;
  try {
    text = new TextDecoder("utf-8", { fatal: true, ignoreBOM: false }).decode(
      merged,
    );
  } catch {
    return {
      ok: false,
      status: 400,
      error: "Request body must be valid UTF-8.",
    };
  }

  if (text.trim().length === 0) {
    return {
      ok: false,
      status: 400,
      error: "Request body must not be empty.",
    };
  }

  return { ok: true, text };
}

export function sanitizeSingleLine(value: string): string {
  return value
    .replace(/[\r\n\t]+/g, " ")
    .replace(/[\u0000-\u001F\u007F]/g, "")
    .replace(/ {2,}/g, " ")
    .trim();
}

export function sanitizeMultiLine(value: string): string {
  return value
    .replace(/\r\n?/g, "\n")
    .replace(/[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F]/g, "")
    .trim();
}

function validateOptionalSingleLine(
  record: Record<string, unknown>,
  fieldName: string,
  maxLength: number,
  details: string[],
): string | null {
  const raw = record[fieldName];
  if (raw === undefined || raw === null) {
    return null;
  }
  if (typeof raw !== "string") {
    details.push(`${fieldName} must be a string when provided.`);
    return null;
  }
  const sanitized = sanitizeSingleLine(raw);
  if (sanitized.length === 0) {
    return null;
  }
  if (sanitized.length > maxLength) {
    details.push(`${fieldName} must be at most ${maxLength} characters.`);
    return null;
  }
  return sanitized;
}

export function validateFeedbackPayload(raw: unknown): ValidationResult {
  if (typeof raw !== "object" || raw === null || Array.isArray(raw)) {
    return {
      ok: false,
      error: "Request body must be a JSON object.",
      details: ["Expected a top-level JSON object."],
    };
  }

  const record = raw as Record<string, unknown>;
  const details: string[] = [];

  let title = "";
  if (typeof record.title !== "string") {
    details.push("title is required and must be a string.");
  } else {
    title = sanitizeSingleLine(record.title);
    if (title.length < TITLE_MIN_LENGTH || title.length > TITLE_MAX_LENGTH) {
      details.push(
        `title must be between ${TITLE_MIN_LENGTH} and ${TITLE_MAX_LENGTH} characters.`,
      );
    }
  }

  let description = "";
  if (typeof record.description !== "string") {
    details.push("description is required and must be a string.");
  } else {
    description = sanitizeMultiLine(record.description);
    if (
      description.length < DESCRIPTION_MIN_LENGTH ||
      description.length > DESCRIPTION_MAX_LENGTH
    ) {
      details.push(
        `description must be between ${DESCRIPTION_MIN_LENGTH} and ${DESCRIPTION_MAX_LENGTH} characters.`,
      );
    }
  }

  const gameId = validateOptionalSingleLine(
    record,
    "gameId",
    META_FIELD_MAX_LENGTH,
    details,
  );
  const gameVersion = validateOptionalSingleLine(
    record,
    "gameVersion",
    META_FIELD_MAX_LENGTH,
    details,
  );
  const hubVersion = validateOptionalSingleLine(
    record,
    "hubVersion",
    META_FIELD_MAX_LENGTH,
    details,
  );

  let diagnostics: string | null = null;
  if (record.diagnostics !== undefined && record.diagnostics !== null) {
    if (typeof record.diagnostics !== "string") {
      details.push("diagnostics must be a string when provided.");
    } else {
      const sanitizedDiag = sanitizeMultiLine(record.diagnostics);
      if (sanitizedDiag.length > DIAGNOSTICS_MAX_LENGTH) {
        details.push(
          `diagnostics must be at most ${DIAGNOSTICS_MAX_LENGTH} characters.`,
        );
      } else if (sanitizedDiag.length > 0) {
        diagnostics = sanitizedDiag;
      }
    }
  }

  let logText: string | null = null;
  if (record.logText !== undefined && record.logText !== null) {
    if (typeof record.logText !== "string") {
      details.push("logText must be a string when provided.");
    } else if (record.logText.length > LOG_TEXT_MAX_LENGTH) {
      details.push(
        `logText must be at most ${LOG_TEXT_MAX_LENGTH} characters.`,
      );
    } else if (record.logText.trim().length > 0) {
      // Preserve logText verbatim so the Resend attachment decodes byte-for-byte
      // to the client's original log content.
      logText = record.logText;
    }
  }

  if (details.length > 0) {
    return {
      ok: false,
      error: "Validation failed.",
      details,
    };
  }

  return {
    ok: true,
    data: {
      title,
      description,
      gameId,
      gameVersion,
      hubVersion,
      diagnostics,
      logText,
    },
  };
}
