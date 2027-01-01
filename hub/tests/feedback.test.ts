import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import {
  buildDiagnosticsBundle,
  buildFeedbackPostUrl,
  LOG_TEXT_MAX_LENGTH,
  MAX_PAYLOAD_UTF8_BYTES,
  readSessionLogSafe,
  redactUserHomePaths,
  serializeFeedbackPayloadBounded,
  submitFeedback,
} from '../src/main/feedback.js';

const tempDirs: string[] = [];

function makeTempDir(prefix: string): string {
  const dir = mkdtempSync(path.join(os.tmpdir(), prefix));
  tempDirs.push(dir);
  return dir;
}

afterEach(() => {
  while (tempDirs.length > 0) {
    const dir = tempDirs.pop()!;
    rmSync(dir, { recursive: true, force: true });
  }
});

describe('FeedbackClientService formatting, redaction & bounds', () => {
  it('normalizes feedback endpoint URLs without double /v1/feedback', () => {
    expect(buildFeedbackPostUrl('https://worker.example')).toBe(
      'https://worker.example/v1/feedback',
    );
    expect(buildFeedbackPostUrl('https://worker.example/v1/feedback/')).toBe(
      'https://worker.example/v1/feedback',
    );
    expect(buildFeedbackPostUrl('https://worker.example/v1/feedback/v1/feedback')).toBe(
      'https://worker.example/v1/feedback',
    );
  });

  it('redacts Windows, POSIX, and JSON-escaped user home paths case-insensitively', () => {
    const fakeHome = 'C:\\Users\\TeacherAlice';
    const raw =
      'Loaded C:\\Users\\teacheralice\\AppData\\Local\\SensorHub and "C:\\\\Users\\\\TeacherAlice\\\\Logs\\\\hub.log" plus C:/Users/TeacherAlice/test';
    const redacted = redactUserHomePaths(raw, fakeHome);

    expect(redacted).not.toMatch(/TeacherAlice/i);
    expect(redacted).toContain('<USER_HOME>\\AppData\\Local\\SensorHub');
    expect(redacted).toContain('<USER_HOME>\\\\Logs\\\\hub.log');
    expect(redacted).toContain('<USER_HOME>/test');
  });

  it('crops oversized hub.log into head + truncation marker + tail within 512KB limit', () => {
    const dir = makeTempDir('sensorhub-logcrop-');
    const logPath = path.join(dir, 'hub.log');
    const fakeHome = 'C:\\Users\\StaffBob';

    const headLine = '2027-01-01T00:00:00Z [INFO] [boot] FIRST_BOOT_MARKER C:\\Users\\StaffBob\\data\n';
    const fillerLine = '2027-01-01T00:01:00Z [DEBUG] [lidar] steady frame tick payload 0123456789abcdef\n';
    const tailLine = '2027-01-01T01:00:00Z [ERROR] [game] FINAL_ERROR_MARKER\n';

    const bigLog = headLine + fillerLine.repeat(9000) + tailLine;
    expect(bigLog.length).toBeGreaterThan(LOG_TEXT_MAX_LENGTH);
    writeFileSync(logPath, bigLog, 'utf8');

    const cropped = readSessionLogSafe(logPath, LOG_TEXT_MAX_LENGTH, fakeHome);
    expect(cropped.length).toBeLessThanOrEqual(LOG_TEXT_MAX_LENGTH);
    expect(cropped).toContain('FIRST_BOOT_MARKER');
    expect(cropped).toContain('FINAL_ERROR_MARKER');
    expect(cropped).toContain('[truncated ~');
    expect(cropped).not.toMatch(/StaffBob/i);
  });

  it('strictly bounds serialized JSON payload to <= 768KB even with heavy escaping', () => {
    const trickyLog = '"\\\n'.repeat(240_000); // expands dramatically under JSON escaping
    const encoded = serializeFeedbackPayloadBounded({
      title: 'Ball hit missed near edge',
      description: 'Throwing soft balls at the top-left corner occasionally misses.',
      diagnostics: buildDiagnosticsBundle({ activeGameId: 'target-pop', activeGameVersion: '0.2.0' }),
      logText: trickyLog,
    });

    expect(encoded.byteLength).toBeLessThanOrEqual(MAX_PAYLOAD_UTF8_BYTES);
    const parsed = JSON.parse(encoded.json) as Record<string, unknown>;
    expect(parsed.title).toBe('Ball hit missed near edge');
    expect(parsed.hubVersion).toBeTruthy();
  });

  it('submits valid feedback and parses Feedback #N sent! and HTTP 429 Retry-After', async () => {
    const captured: { body?: Record<string, unknown>; appId?: string | null } = {};

    const okResult = await submitFeedback(
      'https://sensor-games-feedback.bratyxd.workers.dev/v1/feedback',
      {
        title: 'Target Pop audio level',
        description: 'Audio is a bit loud when five kids pop golden targets together.',
        includeDiagnostics: true,
        gameId: 'target-pop',
        gameVersion: '0.2.0',
      },
      {
        appId: 'sensorhub-app',
        fetchFn: async (_url, init) => {
          const headers = init?.headers as Record<string, string>;
          captured.appId = headers['X-App-Id'] ?? null;
          captured.body = JSON.parse(String(init?.body)) as Record<string, unknown>;
          return new Response(JSON.stringify({ ok: true, feedbackId: 42 }), { status: 201 });
        },
      },
    );

    expect(okResult.ok).toBe(true);
    expect(okResult.feedbackId).toBe(42);
    expect(okResult.userMessage).toBe('Feedback #42 sent!');
    expect(captured.appId).toBe('sensorhub-app');
    expect(captured.body?.gameId).toBe('target-pop');
    expect(typeof captured.body?.diagnostics).toBe('string');

    const rateLimited = await submitFeedback(
      'https://sensor-games-feedback.bratyxd.workers.dev/v1/feedback',
      {
        title: 'Another report',
        description: 'Testing rate limit handling from worker response.',
        includeDiagnostics: false,
      },
      {
        fetchFn: async () =>
          new Response(JSON.stringify({ ok: false, error: 'Too many requests' }), {
            status: 429,
            headers: { 'Retry-After': '120' },
          }),
      },
    );

    expect(rateLimited.ok).toBe(false);
    expect(rateLimited.httpStatusCode).toBe(429);
    expect(rateLimited.retryAfterSeconds).toBe(120);
    expect(rateLimited.userMessage).toContain('120s');
  });
});
