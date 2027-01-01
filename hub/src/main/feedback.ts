import { closeSync, existsSync, openSync, readSync, statSync } from 'node:fs';
import os from 'node:os';
import {
  HUB_VERSION,
  type FeedbackSubmissionRequest,
  type FeedbackSubmitResult,
  type LidarCalibrationPayload,
  type LidarStatusEvent,
  type TuioBridgeStatus,
} from '../shared/types.js';
import type { FetchLike } from './catalog.js';

export const TITLE_MIN_LENGTH = 3;
export const TITLE_MAX_LENGTH = 120;
export const DESCRIPTION_MIN_LENGTH = 10;
export const DESCRIPTION_MAX_LENGTH = 4000;
export const META_FIELD_MAX_LENGTH = 64;
export const DIAGNOSTICS_MAX_LENGTH = 16000;
export const LOG_TEXT_MAX_LENGTH = 512 * 1024;
export const SESSION_LOG_HEAD_BYTES = 32 * 1024;
export const SESSION_LOG_TAIL_BYTES = 460 * 1024;
export const MAX_PAYLOAD_UTF8_BYTES = 768 * 1024;

export interface FeedbackWirePayload {
  title: string;
  description: string;
  gameId?: string;
  gameVersion?: string;
  hubVersion: string;
  diagnostics?: string;
  logText?: string;
}

export function buildFeedbackPostUrl(endpointBaseUrl: string): string {
  let trimmed = endpointBaseUrl.trim().replace(/\/+$/, '');
  while (trimmed.toLowerCase().endsWith('/v1/feedback/v1/feedback')) {
    trimmed = trimmed.slice(0, -'/v1/feedback'.length);
  }
  if (trimmed.toLowerCase().endsWith('/v1/feedback')) {
    return trimmed;
  }
  return `${trimmed}/v1/feedback`;
}

export function sanitizeSingleLine(value: string): string {
  return value
    .replace(/[\r\n\t]+/g, ' ')
    .replace(/[\u0000-\u001f\u007f]/g, '')
    .replace(/ {2,}/g, ' ')
    .trim();
}

export function sanitizeMultiLine(value: string): string {
  return value
    .replace(/\r\n?/g, '\n')
    .replace(/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/g, '')
    .trim();
}

/**
 * Redacts OS user home directory paths (Windows backslashes, JSON-escaped backslashes,
 * and forward-slash forms) so no username/PII leaks into feedback payloads or log attachments.
 */
export function redactUserHomePaths(text: string, homeDir: string = os.homedir()): string {
  if (!text || !homeDir || !homeDir.trim()) {
    return text;
  }
  const normalizedHome = homeDir.replace(/[\\/]+$/, '');
  const variants = new Set<string>([
    normalizedHome,
    normalizedHome.replace(/\\/g, '\\\\'),
    normalizedHome.replace(/\\/g, '/'),
    normalizedHome.replace(/\//g, '\\'),
  ]);

  // Replace longest forms first (e.g. escaped `C:\\Users\\alice` before `C:\Users\alice`).
  const ordered = Array.from(variants)
    .filter((v) => v.length > 0)
    .sort((a, b) => b.length - a.length);

  let out = text;
  for (const variant of ordered) {
    const escapedRegex = variant.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    out = out.replace(new RegExp(escapedRegex, 'gi'), '<USER_HOME>');
  }
  return out;
}

function trimHeadToLineBoundary(text: string, maxChars: number): string {
  if (!text || maxChars <= 0) return '';
  if (text.length <= maxChars) return text;
  const nl = text.lastIndexOf('\n', maxChars - 1);
  if (nl > 0) {
    return text.slice(0, nl).replace(/\r$/, '');
  }
  return text.slice(0, maxChars);
}

function trimTailToLineBoundary(text: string, maxChars: number): string {
  if (!text || maxChars <= 0) return '';
  if (text.length <= maxChars) return text;
  const start = text.length - maxChars;
  const nl = text.indexOf('\n', start);
  if (nl >= 0 && nl + 1 < text.length) {
    return text.slice(nl + 1);
  }
  return text.slice(start);
}

export function cropHeadAndTailText(text: string, maxChars: number): string {
  if (!text || maxChars <= 0) return '';
  if (text.length <= maxChars) return text;
  if (maxChars < 512) {
    return trimTailToLineBoundary(text, maxChars);
  }

  const headBudget =
    maxChars >= LOG_TEXT_MAX_LENGTH ? SESSION_LOG_HEAD_BYTES : Math.max(128, Math.floor(maxChars / 16));
  const tailBudget =
    maxChars >= LOG_TEXT_MAX_LENGTH
      ? Math.min(SESSION_LOG_TAIL_BYTES, maxChars - headBudget - 128)
      : Math.max(128, maxChars - headBudget - 128);

  let head = trimHeadToLineBoundary(text, headBudget);
  let tail = trimTailToLineBoundary(text, tailBudget);
  const omittedChars = Math.max(1, text.length - head.length - tail.length);
  const omittedKb = Math.max(1, Math.round(omittedChars / 1024));
  const marker = `\n... [truncated ~${omittedKb} KB from middle of hub.log] ...\n`;

  if (head.length + marker.length + tail.length <= maxChars) {
    return `${head}${marker}${tail}`;
  }

  const remaining = maxChars - marker.length;
  if (remaining <= 0) {
    return trimTailToLineBoundary(tail, maxChars);
  }
  const maxHead = Math.max(0, Math.min(head.length, Math.floor(remaining / 8)));
  if (head.length > maxHead) {
    head = trimHeadToLineBoundary(head, maxHead);
  }
  const maxTail = Math.max(0, remaining - head.length);
  if (tail.length > maxTail) {
    tail = trimTailToLineBoundary(tail, maxTail);
  }
  const combined = !head ? tail : !tail ? head : `${head}${marker}${tail}`;
  return combined.length <= maxChars ? combined : combined.slice(combined.length - maxChars);
}

/**
 * Reads `hub.log` up to `maxChars` (default 512 KB), redacting user home paths and cropping
 * huge logs cleanly into Head (~32 KB) + marker + Tail (~460 KB).
 */
export function readSessionLogSafe(
  logFilePath: string | null | undefined,
  maxChars: number = LOG_TEXT_MAX_LENGTH,
  homeDir: string = os.homedir(),
): string {
  if (!logFilePath || maxChars <= 0 || !existsSync(logFilePath)) {
    return '';
  }

  try {
    const st = statSync(logFilePath);
    if (!st.isFile() || st.size <= 0) {
      return '';
    }

    const fd = openSync(logFilePath, 'r');
    try {
      if (st.size <= maxChars) {
        const buf = Buffer.allocUnsafe(st.size);
        const bytesRead = readSync(fd, buf, 0, st.size, 0);
        let decoded = buf.toString('utf8', 0, bytesRead);
        if (decoded.charCodeAt(0) === 0xfeff) {
          decoded = decoded.slice(1);
        }
        const redacted = redactUserHomePaths(decoded, homeDir);
        return redacted.length <= maxChars ? redacted : cropHeadAndTailText(redacted, maxChars);
      }

      const headBudget =
        maxChars >= LOG_TEXT_MAX_LENGTH
          ? SESSION_LOG_HEAD_BYTES
          : Math.max(128, Math.floor(maxChars / 16));
      const tailBudget =
        maxChars >= LOG_TEXT_MAX_LENGTH
          ? Math.min(SESSION_LOG_TAIL_BYTES, maxChars - headBudget - 128)
          : Math.max(128, maxChars - headBudget - 128);

      const headBuf = Buffer.allocUnsafe(headBudget);
      const headRead = readSync(fd, headBuf, 0, headBudget, 0);
      let headStr = headBuf.toString('utf8', 0, headRead);
      if (headStr.charCodeAt(0) === 0xfeff) {
        headStr = headStr.slice(1);
      }
      headStr = trimHeadToLineBoundary(redactUserHomePaths(headStr, homeDir), headBudget);

      const tailOffset = Math.max(headRead, st.size - tailBudget);
      const tailLen = Math.min(tailBudget, st.size - tailOffset);
      const tailBuf = Buffer.allocUnsafe(tailLen);
      const tailRead = readSync(fd, tailBuf, 0, tailLen, tailOffset);
      let tailStr = tailBuf.toString('utf8', 0, tailRead);
      const firstNl = tailStr.indexOf('\n');
      if (firstNl >= 0 && firstNl + 1 < tailStr.length) {
        tailStr = tailStr.slice(firstNl + 1);
      }
      tailStr = redactUserHomePaths(tailStr, homeDir);

      const omittedBytes = Math.max(1024, tailOffset - headRead);
      const omittedKb = Math.max(1, Math.round(omittedBytes / 1024));
      const marker = `\n... [truncated ~${omittedKb} KB from middle of hub.log] ...\n`;
      const combined = `${headStr}${marker}${tailStr}`;
      return combined.length <= maxChars ? combined : cropHeadAndTailText(combined, maxChars);
    } finally {
      closeSync(fd);
    }
  } catch {
    return '';
  }
}

export interface DiagnosticsBundleOptions {
  readonly activeGameId?: string | null;
  readonly activeGameVersion?: string | null;
  readonly gameDiagnostics?: string | null;
  readonly lidarStatus?: LidarStatusEvent | null;
  readonly calibration?: LidarCalibrationPayload | null;
  readonly tuioStatus?: TuioBridgeStatus | null;
  readonly homeDir?: string;
}

const MOUNT_NAMES = ['Top', 'Bottom', 'Left', 'Right'] as const;

export function buildDiagnosticsBundle(opts: DiagnosticsBundleOptions): string {
  const lines: string[] = [
    `hub_version=${HUB_VERSION}`,
    `runtime=electron-${process.versions.electron ?? 'node'} node-${process.versions.node ?? ''}`,
    `os=${os.type()} ${os.release()} (${process.arch})`,
    `utc=${new Date().toISOString()}`,
    `lidar_connected=${opts.lidarStatus?.connected ? 'true' : 'false'}`,
    `lidar_port=${opts.lidarStatus?.resolvedPort ?? opts.lidarStatus?.port ?? 'NONE'}`,
    `lidar_scan_hz=${opts.lidarStatus ? opts.lidarStatus.scanHz.toFixed(1) : '0.0'}`,
  ];

  if (opts.calibration) {
    const mountName = MOUNT_NAMES[opts.calibration.mountSide] ?? String(opts.calibration.mountSide);
    lines.push(
      `wall_calibration=${Math.round(opts.calibration.wallWidthMm)}x${Math.round(opts.calibration.wallHeightMm)}mm mount=${mountName} bg=${opts.calibration.bgCaptured ? 'READY' : 'DEFAULT'}`,
    );
  }

  if (opts.tuioStatus) {
    lines.push(
      `tuio_listening=${opts.tuioStatus.listening} port=${opts.tuioStatus.udpPort ?? 'NONE'} packets=${opts.tuioStatus.packetsReceived} frames=${opts.tuioStatus.framesEmitted}`,
    );
  }

  if (opts.activeGameId) {
    lines.push(`active_game=${opts.activeGameId} v${opts.activeGameVersion ?? '?'}`);
  } else {
    lines.push('active_game=hub_launcher');
  }

  if (opts.gameDiagnostics && opts.gameDiagnostics.trim()) {
    lines.push('--- game_diagnostics ---');
    lines.push(opts.gameDiagnostics.trim());
  }

  const redacted = redactUserHomePaths(lines.join('\n'), opts.homeDir);
  return redacted.length <= DIAGNOSTICS_MAX_LENGTH
    ? redacted
    : redacted.slice(0, DIAGNOSTICS_MAX_LENGTH);
}

export function validateFeedbackInput(request: {
  title: string;
  description: string;
}): { ok: true } | { ok: false; error: string } {
  const title = sanitizeSingleLine(request.title ?? '');
  if (title.length < TITLE_MIN_LENGTH || title.length > TITLE_MAX_LENGTH) {
    return {
      ok: false,
      error: `Title must be between ${TITLE_MIN_LENGTH} and ${TITLE_MAX_LENGTH} characters.`,
    };
  }
  const description = sanitizeMultiLine(request.description ?? '');
  if (description.length < DESCRIPTION_MIN_LENGTH || description.length > DESCRIPTION_MAX_LENGTH) {
    return {
      ok: false,
      error: `Description must be between ${DESCRIPTION_MIN_LENGTH} and ${DESCRIPTION_MAX_LENGTH} characters.`,
    };
  }
  return { ok: true };
}

/**
 * Serializes a feedback payload strictly bounded to `<= 768 KB` UTF-8 JSON bytes
 * (matching `services/feedback-worker/src/validation.ts`).
 */
export function serializeFeedbackPayloadBounded(input: {
  title: string;
  description: string;
  gameId?: string | null;
  gameVersion?: string | null;
  hubVersion?: string | null;
  diagnostics?: string | null;
  logText?: string | null;
  homeDir?: string;
}): { json: string; byteLength: number; payload: FeedbackWirePayload } {
  const homeDir = input.homeDir ?? os.homedir();
  const title = sanitizeSingleLine(input.title).slice(0, TITLE_MAX_LENGTH);
  const description = redactUserHomePaths(sanitizeMultiLine(input.description), homeDir).slice(
    0,
    DESCRIPTION_MAX_LENGTH,
  );
  const trimOpt = (v: string | null | undefined): string | undefined => {
    if (!v) return undefined;
    const s = sanitizeSingleLine(v).slice(0, META_FIELD_MAX_LENGTH);
    return s.length > 0 ? s : undefined;
  };

  const gameId = trimOpt(input.gameId);
  const gameVersion = trimOpt(input.gameVersion);
  const hubVersion = trimOpt(input.hubVersion) ?? HUB_VERSION;

  let diagnostics = input.diagnostics
    ? redactUserHomePaths(sanitizeMultiLine(input.diagnostics), homeDir).slice(
        0,
        DIAGNOSTICS_MAX_LENGTH,
      )
    : undefined;
  if (diagnostics === '') diagnostics = undefined;

  let logText = input.logText
    ? cropHeadAndTailText(redactUserHomePaths(input.logText, homeDir), LOG_TEXT_MAX_LENGTH)
    : undefined;
  if (!logText || !logText.trim()) logText = undefined;

  const encode = (): { json: string; byteLength: number; payload: FeedbackWirePayload } => {
    const payload: FeedbackWirePayload = {
      title,
      description,
      hubVersion,
      ...(gameId ? { gameId } : {}),
      ...(gameVersion ? { gameVersion } : {}),
      ...(diagnostics ? { diagnostics } : {}),
      ...(logText ? { logText } : {}),
    };
    const json = JSON.stringify(payload);
    return { json, byteLength: Buffer.byteLength(json, 'utf8'), payload };
  };

  let encoded = encode();

  while (encoded.byteLength > MAX_PAYLOAD_UTF8_BYTES && logText) {
    if (logText.length <= 256) {
      logText = undefined;
    } else {
      const targetBytes = Math.max(4096, MAX_PAYLOAD_UTF8_BYTES - 4096);
      const scale = Math.max(0.1, Math.min(0.92, targetBytes / encoded.byteLength));
      const nextLen = Math.min(logText.length - 256, Math.floor(logText.length * scale));
      logText = nextLen >= 256 ? cropHeadAndTailText(logText, nextLen) : undefined;
    }
    encoded = encode();
  }

  while (encoded.byteLength > MAX_PAYLOAD_UTF8_BYTES && diagnostics) {
    diagnostics =
      diagnostics.length > 512 ? diagnostics.slice(0, Math.floor(diagnostics.length / 2)) : undefined;
    encoded = encode();
  }

  return encoded;
}

export async function submitFeedback(
  endpointUrl: string,
  request: FeedbackSubmissionRequest,
  context: {
    readonly appId?: string;
    readonly logFilePath?: string | null;
    readonly diagnosticsOpts?: DiagnosticsBundleOptions;
    readonly fetchFn?: FetchLike;
    readonly homeDir?: string;
  } = {},
): Promise<FeedbackSubmitResult> {
  const validation = validateFeedbackInput(request);
  if (!validation.ok) {
    return {
      ok: false,
      feedbackId: 0,
      httpStatusCode: 400,
      retryAfterSeconds: 0,
      userMessage: validation.error,
      validationDetails: [validation.error],
    };
  }

  if (!endpointUrl || !endpointUrl.trim()) {
    return {
      ok: false,
      feedbackId: 0,
      httpStatusCode: 0,
      retryAfterSeconds: 0,
      userMessage: 'Feedback endpoint URL is not configured.',
      validationDetails: [],
    };
  }

  const postUrl = buildFeedbackPostUrl(endpointUrl);
  let parsedUrl: URL;
  try {
    parsedUrl = new URL(postUrl);
  } catch {
    return {
      ok: false,
      feedbackId: 0,
      httpStatusCode: 0,
      retryAfterSeconds: 0,
      userMessage: 'Feedback endpoint URL must be a valid http:// or https:// address.',
      validationDetails: [],
    };
  }
  if (parsedUrl.protocol !== 'http:' && parsedUrl.protocol !== 'https:') {
    return {
      ok: false,
      feedbackId: 0,
      httpStatusCode: 0,
      retryAfterSeconds: 0,
      userMessage: 'Feedback endpoint URL must use http:// or https://.',
      validationDetails: [],
    };
  }

  const diagnostics = request.includeDiagnostics
    ? buildDiagnosticsBundle({
        ...context.diagnosticsOpts,
        activeGameId: request.gameId ?? context.diagnosticsOpts?.activeGameId,
        activeGameVersion: request.gameVersion ?? context.diagnosticsOpts?.activeGameVersion,
        gameDiagnostics: request.gameDiagnostics ?? context.diagnosticsOpts?.gameDiagnostics,
        homeDir: context.homeDir,
      })
    : undefined;

  const logText = request.includeDiagnostics
    ? readSessionLogSafe(context.logFilePath, LOG_TEXT_MAX_LENGTH, context.homeDir)
    : undefined;

  const serialized = serializeFeedbackPayloadBounded({
    title: request.title,
    description: request.description,
    gameId: request.gameId,
    gameVersion: request.gameVersion,
    hubVersion: HUB_VERSION,
    diagnostics,
    logText,
    homeDir: context.homeDir,
  });

  const headers: Record<string, string> = {
    'Content-Type': 'application/json; charset=utf-8',
    'User-Agent': `SensorHub/${HUB_VERSION}`,
  };
  if (context.appId && context.appId.trim()) {
    headers['X-App-Id'] = context.appId.trim();
  }

  const fetchImpl = context.fetchFn ?? ((u, init) => fetch(u, init));
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 30_000);

  try {
    const res = await fetchImpl(postUrl, {
      method: 'POST',
      headers,
      body: serialized.json,
      signal: controller.signal,
    });
    const statusCode = res.status;
    let bodyObj: Record<string, unknown> = {};
    try {
      const text = await res.text();
      const parsed: unknown = JSON.parse(text);
      if (typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed)) {
        bodyObj = parsed as Record<string, unknown>;
      }
    } catch {
      // Non-JSON upstream error body.
    }

    const okFlag = bodyObj.ok === true;
    const feedbackId = typeof bodyObj.feedbackId === 'number' ? bodyObj.feedbackId : 0;
    const serverError = typeof bodyObj.error === 'string' ? bodyObj.error.trim() : '';
    const details = Array.isArray(bodyObj.details)
      ? bodyObj.details.filter((d): d is string => typeof d === 'string' && d.trim().length > 0)
      : [];

    if ((statusCode === 201 || res.ok) && okFlag && feedbackId > 0) {
      return {
        ok: true,
        feedbackId,
        httpStatusCode: statusCode,
        retryAfterSeconds: 0,
        userMessage: `Feedback #${feedbackId} sent!`,
        validationDetails: [],
      };
    }

    if (statusCode === 429) {
      const retryRaw = res.headers.get('Retry-After')?.trim() ?? '';
      const retryAfter = /^\d+$/.test(retryRaw) ? Number(retryRaw) : 0;
      return {
        ok: false,
        feedbackId: 0,
        httpStatusCode: statusCode,
        retryAfterSeconds: retryAfter,
        userMessage:
          retryAfter > 0
            ? `Too many feedback submissions. Please wait ${retryAfter}s and try again.`
            : 'Too many feedback submissions. Please wait a few minutes and try again.',
        validationDetails: details,
      };
    }

    if (statusCode === 400) {
      return {
        ok: false,
        feedbackId: 0,
        httpStatusCode: statusCode,
        retryAfterSeconds: 0,
        userMessage:
          details.length > 0
            ? details.join(' ')
            : serverError || 'Please check the title and description and try again.',
        validationDetails: details,
      };
    }

    if (statusCode === 403) {
      return {
        ok: false,
        feedbackId: 0,
        httpStatusCode: statusCode,
        retryAfterSeconds: 0,
        userMessage: 'Feedback service rejected the app identifier (403).',
        validationDetails: [],
      };
    }

    if (statusCode === 502 || statusCode === 503) {
      return {
        ok: false,
        feedbackId: 0,
        httpStatusCode: statusCode,
        retryAfterSeconds: 0,
        userMessage: 'Feedback delivery service is temporarily unavailable. Please retry in a moment.',
        validationDetails: [],
      };
    }

    return {
      ok: false,
      feedbackId: 0,
      httpStatusCode: statusCode,
      retryAfterSeconds: 0,
      userMessage: serverError
        ? `Unable to send feedback (HTTP ${statusCode}): ${serverError}`
        : `Unable to send feedback (HTTP ${statusCode}). Please try again later.`,
      validationDetails: details,
    };
  } catch (err) {
    const isAbort = err instanceof Error && err.name === 'AbortError';
    return {
      ok: false,
      feedbackId: 0,
      httpStatusCode: 0,
      retryAfterSeconds: 0,
      userMessage: isAbort
        ? 'Request timed out while contacting the feedback service. Please retry.'
        : `Network error contacting feedback service: ${err instanceof Error ? err.message : String(err)}`,
      validationDetails: [],
    };
  } finally {
    clearTimeout(timeout);
  }
}
