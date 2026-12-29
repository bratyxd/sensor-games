import { readFileSync } from "node:fs";
import path from "node:path";
import { DatabaseSync, type SQLInputValue } from "node:sqlite";
import { fileURLToPath } from "node:url";
import { afterEach, describe, expect, it } from "vitest";
import { handleRequest } from "../src/handler";
import worker from "../src/index";
import type { Env, FetchLike } from "../src/types";
import { MAX_BODY_BYTES } from "../src/validation";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const INIT_MIGRATION_SQL = readFileSync(
  path.resolve(__dirname, "../migrations/0001_init.sql"),
  "utf8",
);

const TEST_RECIPIENT_EMAIL = "feedback-owner@example.com";
const TEST_RESEND_API_KEY = "re_test_secret_key_9942_example";
const TEST_FROM_EMAIL = "Sensor Wall Hub <onboarding@resend.dev>";

interface FeedbackRow {
  id: number;
  created_at: string;
  title: string;
  description: string;
  game_id: string | null;
  game_version: string | null;
  hub_version: string | null;
  diagnostics: string | null;
  client_ip_hash: string | null;
  email_status: string;
}

class SqliteD1PreparedStatement {
  private readonly sqlite: DatabaseSync;
  private readonly query: string;
  private readonly boundValues: SQLInputValue[];

  constructor(
    sqlite: DatabaseSync,
    query: string,
    boundValues: SQLInputValue[] = [],
  ) {
    this.sqlite = sqlite;
    this.query = query;
    this.boundValues = boundValues;
  }

  bind(...values: unknown[]): SqliteD1PreparedStatement {
    const normalized: SQLInputValue[] = values.map((value) => {
      if (value === undefined || value === null) {
        return null;
      }
      if (
        typeof value === "string" ||
        typeof value === "number" ||
        typeof value === "bigint" ||
        value instanceof Uint8Array
      ) {
        return value;
      }
      return String(value);
    });
    return new SqliteD1PreparedStatement(this.sqlite, this.query, normalized);
  }

  async first<T = Record<string, unknown>>(
    colName?: string,
  ): Promise<T | null> {
    await Promise.resolve();
    const stmt = this.sqlite.prepare(this.query);
    const row = stmt.get(...this.boundValues) as
      | Record<string, unknown>
      | undefined;
    if (!row) {
      return null;
    }
    if (colName !== undefined) {
      return (row[colName] as T) ?? null;
    }
    return { ...row } as T;
  }

  async all<T = Record<string, unknown>>(): Promise<{
    results: T[];
    success: true;
    meta: Record<string, unknown>;
  }> {
    await Promise.resolve();
    const stmt = this.sqlite.prepare(this.query);
    const rows = stmt.all(...this.boundValues) as Record<string, unknown>[];
    return {
      results: rows.map((row) => ({ ...row }) as T),
      success: true,
      meta: {},
    };
  }

  async run(): Promise<{
    results: unknown[];
    success: true;
    meta: { changes: number; last_row_id: number };
  }> {
    await Promise.resolve();
    const stmt = this.sqlite.prepare(this.query);
    const info = stmt.run(...this.boundValues);
    return {
      results: [],
      success: true,
      meta: {
        changes: Number(info.changes),
        last_row_id: Number(info.lastInsertRowid),
      },
    };
  }
}

interface TestDatabaseHandle {
  d1: D1Database;
  sqlite: DatabaseSync;
  close: () => void;
}

const openHandles: TestDatabaseHandle[] = [];

function createInMemoryD1(): TestDatabaseHandle {
  const sqlite = new DatabaseSync(":memory:");
  sqlite.exec(INIT_MIGRATION_SQL);

  const d1 = {
    prepare(query: string) {
      return new SqliteD1PreparedStatement(sqlite, query);
    },
    async exec(sql: string) {
      await Promise.resolve();
      sqlite.exec(sql);
      return { count: 1, duration: 0 };
    },
    async batch(statements: SqliteD1PreparedStatement[]) {
      const results = [];
      for (const stmt of statements) {
        results.push(await stmt.all());
      }
      return results;
    },
  } as unknown as D1Database;

  const handle: TestDatabaseHandle = {
    d1,
    sqlite,
    close: () => sqlite.close(),
  };
  openHandles.push(handle);
  return handle;
}

afterEach(() => {
  while (openHandles.length > 0) {
    const handle = openHandles.pop();
    handle?.close();
  }
});

interface RecordedResendCall {
  url: string;
  method: string;
  headers: Headers;
  body: {
    from: string;
    to: string[];
    subject: string;
    text: string;
    html: string;
  };
}

function createMockResendFetch(options?: {
  status?: number;
  responseBody?: unknown;
  responseHeaders?: Record<string, string>;
  throwError?: Error;
}): { fetchFn: FetchLike; calls: RecordedResendCall[] } {
  const calls: RecordedResendCall[] = [];
  const fetchFn: FetchLike = async (url, init) => {
    const headers = new Headers(init?.headers);
    const rawBody = typeof init?.body === "string" ? init.body : "{}";
    calls.push({
      url,
      method: init?.method ?? "GET",
      headers,
      body: JSON.parse(rawBody),
    });

    if (options?.throwError) {
      throw options.throwError;
    }

    const status = options?.status ?? 200;
    const responseBody = options?.responseBody ?? { id: `re_msg_${calls.length}` };
    return new Response(JSON.stringify(responseBody), {
      status,
      headers: {
        "Content-Type": "application/json",
        ...(options?.responseHeaders ?? {}),
      },
    });
  };
  return { fetchFn, calls };
}

function createTestEnv(db: D1Database, overrides?: Partial<Env>): Env {
  return {
    FEEDBACK_DB: db,
    FEEDBACK_TO_EMAIL: TEST_RECIPIENT_EMAIL,
    RESEND_API_KEY: TEST_RESEND_API_KEY,
    FEEDBACK_FROM_EMAIL: TEST_FROM_EMAIL,
    ENVIRONMENT: "test",
    ALLOWED_APP_ID: "",
    RATE_LIMIT_MAX_REQUESTS: "5",
    RATE_LIMIT_WINDOW_SECONDS: "600",
    ...overrides,
  };
}

function makeFeedbackRequest(
  payload: unknown,
  options?: {
    ip?: string;
    contentType?: string | null;
    appId?: string;
    rawBody?: string | ReadableStream<Uint8Array> | null;
    extraHeaders?: Record<string, string>;
    method?: string;
    path?: string;
  },
): Request {
  const headers = new Headers(options?.extraHeaders);
  if (options?.contentType !== null) {
    headers.set("Content-Type", options?.contentType ?? "application/json");
  }
  if (options?.ip !== undefined) {
    headers.set("CF-Connecting-IP", options.ip);
  } else {
    headers.set("CF-Connecting-IP", "203.0.113.10");
  }
  if (options?.appId !== undefined) {
    headers.set("X-App-Id", options.appId);
  }

  const url = `https://feedback.example.workers.dev${options?.path ?? "/v1/feedback"}`;
  const method = options?.method ?? "POST";

  if (method === "GET" || method === "HEAD") {
    return new Request(url, { method, headers });
  }

  const body =
    options?.rawBody !== undefined
      ? options.rawBody
      : JSON.stringify(payload);

  const init: RequestInit & { duplex?: "half" } = {
    method,
    headers,
    body,
  };
  if (body instanceof ReadableStream) {
    init.duplex = "half";
  }
  return new Request(url, init);
}

describe("Health and Routing", () => {
  it("returns 200 OK on GET /health with expected JSON and security headers", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);

    const res = await handleRequest(
      new Request("https://feedback.example.workers.dev/health", {
        method: "GET",
      }),
      env,
    );

    expect(res.status).toBe(200);
    expect(res.headers.get("Cache-Control")).toBe("no-store");
    expect(res.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(await res.json()).toEqual({
      ok: true,
      service: "sensor-games-feedback",
    });
  });

  it("delegates Worker default fetch export to request handler", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);

    const res = await worker.fetch(
      new Request("https://feedback.example.workers.dev/health"),
      env,
      {} as ExecutionContext,
    );

    expect(res.status).toBe(200);
    expect(await res.json()).toEqual({
      ok: true,
      service: "sensor-games-feedback",
    });
  });

  it("returns 405 on wrong HTTP methods and 404 on unknown routes", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);

    const postHealth = await handleRequest(
      new Request("https://feedback.example.workers.dev/health", {
        method: "POST",
      }),
      env,
    );
    expect(postHealth.status).toBe(405);
    expect(postHealth.headers.get("Allow")).toBe("GET");

    const getFeedback = await handleRequest(
      new Request("https://feedback.example.workers.dev/v1/feedback", {
        method: "GET",
      }),
      env,
    );
    expect(getFeedback.status).toBe(405);
    expect(getFeedback.headers.get("Allow")).toBe("POST");

    const putFeedback = await handleRequest(
      new Request("https://feedback.example.workers.dev/v1/feedback", {
        method: "PUT",
        body: "{}",
      }),
      env,
    );
    expect(putFeedback.status).toBe(405);
    expect(putFeedback.headers.get("Allow")).toBe("POST");

    const unknownRoute = await handleRequest(
      new Request("https://feedback.example.workers.dev/v2/feedback", {
        method: "POST",
        body: "{}",
      }),
      env,
    );
    expect(unknownRoute.status).toBe(404);
  });
});

describe("Atomic Monotonic Feedback IDs", () => {
  it("allocates sequential IDs 1, 2, 3 and stores hashed client IPs in D1", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);
    const { fetchFn, calls } = createMockResendFetch();

    const ids: number[] = [];
    for (let i = 1; i <= 3; i += 1) {
      const req = makeFeedbackRequest(
        {
          title: `Wall calibration drift #${i}`,
          description: `Ball hits on the lower-left corner drifted by 5cm during round ${i}.`,
          gameId: "bubble-pop",
          gameVersion: "1.2.0",
          hubVersion: "0.4.1",
          diagnostics: `seed=42\ntick=${i * 100}\nstate=active`,
        },
        { ip: "198.51.100.25" },
      );

      const res = await handleRequest(req, env, {
        fetchFn,
        now: () => 1_750_000_000_000 + i * 1000,
      });
      expect(res.status).toBe(201);
      const body = (await res.json()) as Record<string, unknown>;
      expect(Object.keys(body).sort()).toEqual(["feedbackId", "ok"]);
      expect(body.ok).toBe(true);
      ids.push(body.feedbackId as number);
    }

    expect(ids).toEqual([1, 2, 3]);
    expect(calls).toHaveLength(3);

    const rows = db.sqlite
      .prepare("SELECT * FROM feedback ORDER BY id ASC")
      .all() as unknown as FeedbackRow[];
    expect(rows).toHaveLength(3);
    expect(rows.map((r) => r.id)).toEqual([1, 2, 3]);
    expect(rows.every((r) => r.email_status === "sent")).toBe(true);
    // Client IP must be SHA-256 hashed (64 hex chars), never stored raw.
    for (const row of rows) {
      expect(row.client_ip_hash).toMatch(/^[0-9a-f]{64}$/);
      expect(row.client_ip_hash).not.toContain("198.51.100.25");
    }
  });

  it("allocates strictly unique contiguous IDs across concurrent parallel submissions", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);
    const { fetchFn, calls } = createMockResendFetch();

    const total = 15;
    const responses = await Promise.all(
      Array.from({ length: total }, (_, idx) => {
        const req = makeFeedbackRequest(
          {
            title: `Concurrent report ${idx + 1}`,
            description: `Submitting concurrent feedback report number ${idx + 1} from wall PC.`,
            gameId: "target-blitz",
            gameVersion: "1.0.0",
            hubVersion: "0.5.0",
          },
          { ip: `198.51.100.${idx + 1}` },
        );
        return handleRequest(req, env, {
          fetchFn,
          now: () => 1_750_000_000_000,
        });
      }),
    );

    const returnedIds: number[] = [];
    for (const res of responses) {
      expect(res.status).toBe(201);
      const body = (await res.json()) as { ok: boolean; feedbackId: number };
      expect(body.ok).toBe(true);
      returnedIds.push(body.feedbackId);
    }

    const sortedIds = [...returnedIds].sort((a, b) => a - b);
    expect(sortedIds).toEqual(Array.from({ length: total }, (_, i) => i + 1));
    expect(new Set(returnedIds).size).toBe(total);
    expect(calls).toHaveLength(total);

    const subjectIds = calls
      .map((call) => {
        const match = call.body.subject.match(/^\[SensorWall Feedback #(\d+)\]/);
        return match ? Number(match[1]) : -1;
      })
      .sort((a, b) => a - b);
    expect(subjectIds).toEqual(Array.from({ length: total }, (_, i) => i + 1));
  });
});

describe("Validation, Sanitization, and Payload Limits", () => {
  it("rejects non-JSON Content-Type with 415 and accepts charset parameter", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);
    const { fetchFn } = createMockResendFetch();

    const plainTextRes = await handleRequest(
      makeFeedbackRequest(
        {
          title: "Valid title",
          description: "This description is plenty long enough.",
        },
        { contentType: "text/plain" },
      ),
      env,
      { fetchFn },
    );
    expect(plainTextRes.status).toBe(415);

    const missingCtRes = await handleRequest(
      makeFeedbackRequest(
        {
          title: "Valid title",
          description: "This description is plenty long enough.",
        },
        { contentType: null },
      ),
      env,
      { fetchFn },
    );
    expect(missingCtRes.status).toBe(415);

    const withCharsetRes = await handleRequest(
      makeFeedbackRequest(
        {
          title: "Valid title",
          description: "This description is plenty long enough.",
        },
        { contentType: "application/json; charset=utf-8" },
      ),
      env,
      { fetchFn },
    );
    expect(withCharsetRes.status).toBe(201);
  });

  it("rejects empty, malformed, and non-object JSON bodies with 400", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);
    const { fetchFn } = createMockResendFetch();

    const cases: Array<string | null> = [
      null,
      "",
      "   ",
      "{not-valid-json",
      "[]",
      '"just a string"',
      "42",
      "null",
    ];

    for (const rawBody of cases) {
      const res = await handleRequest(
        makeFeedbackRequest(null, { rawBody }),
        env,
        { fetchFn },
      );
      expect(res.status).toBe(400);
    }
  });

  it("enforces field length boundaries and types for title, description, metadata, and diagnostics", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);
    const { fetchFn } = createMockResendFetch();

    const invalidPayloads: unknown[] = [
      { title: "", description: "Valid description here." },
      { title: "  ab  ", description: "Valid description here." }, // 2 chars after trim
      { title: "a".repeat(121), description: "Valid description here." },
      { title: 12345, description: "Valid description here." },
      { title: "Valid title", description: "Too short" }, // 9 chars
      { title: "Valid title", description: "   short   " }, // 5 chars after trim
      { title: "Valid title", description: "d".repeat(4001) },
      { title: "Valid title", description: ["not", "a", "string"] },
      {
        title: "Valid title",
        description: "Valid description here.",
        gameId: 999,
      },
      {
        title: "Valid title",
        description: "Valid description here.",
        gameId: "g".repeat(65),
      },
      {
        title: "Valid title",
        description: "Valid description here.",
        gameVersion: "v".repeat(65),
      },
      {
        title: "Valid title",
        description: "Valid description here.",
        hubVersion: "h".repeat(65),
      },
      {
        title: "Valid title",
        description: "Valid description here.",
        diagnostics: { nested: true },
      },
      {
        title: "Valid title",
        description: "Valid description here.",
        diagnostics: "x".repeat(16001),
      },
    ];

    for (const payload of invalidPayloads) {
      const res = await handleRequest(makeFeedbackRequest(payload), env, {
        fetchFn,
      });
      expect(res.status).toBe(400);
    }

    // Exact lower & upper valid boundaries should pass.
    const minBoundaryRes = await handleRequest(
      makeFeedbackRequest(
        {
          title: "abc",
          description: "0123456789",
          gameId: "   ", // treated as null when blank
          gameVersion: null,
          hubVersion: undefined,
          diagnostics: "",
        },
        { ip: "203.0.113.21" },
      ),
      env,
      { fetchFn },
    );
    expect(minBoundaryRes.status).toBe(201);

    const maxBoundaryRes = await handleRequest(
      makeFeedbackRequest(
        {
          title: "t".repeat(120),
          description: "d".repeat(4000),
          gameId: "g".repeat(64),
          gameVersion: "1".repeat(64),
          hubVersion: "2".repeat(64),
          diagnostics: "x".repeat(16000),
        },
        { ip: "203.0.113.22" },
      ),
      env,
      { fetchFn },
    );
    expect(maxBoundaryRes.status).toBe(201);
  });

  it("rejects payloads over 32 KB with 413 (both via Content-Length and streaming body)", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);
    const { fetchFn } = createMockResendFetch();

    const oversizedJson = JSON.stringify({
      title: "Oversized body",
      description: "Valid description text.",
      diagnostics: "z".repeat(MAX_BODY_BYTES + 1024),
    });

    const withContentLengthRes = await handleRequest(
      makeFeedbackRequest(null, {
        rawBody: oversizedJson,
        extraHeaders: {
          "Content-Length": String(Buffer.byteLength(oversizedJson, "utf8")),
        },
      }),
      env,
      { fetchFn },
    );
    expect(withContentLengthRes.status).toBe(413);

    // Streaming body with NO Content-Length header must also be capped and rejected.
    const encoded = new TextEncoder().encode(oversizedJson);
    const stream = new ReadableStream<Uint8Array>({
      start(controller) {
        const chunkSize = 4096;
        for (let offset = 0; offset < encoded.length; offset += chunkSize) {
          controller.enqueue(encoded.subarray(offset, offset + chunkSize));
        }
        controller.close();
      },
    });

    const streamedRes = await handleRequest(
      makeFeedbackRequest(null, { rawBody: stream }),
      env,
      { fetchFn },
    );
    expect(streamedRes.status).toBe(413);
  });

  it("enforces optional ALLOWED_APP_ID when configured", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1, { ALLOWED_APP_ID: "sensor-wall-hub-v1" });
    const { fetchFn } = createMockResendFetch();

    const payload = {
      title: "App ID test",
      description: "Verifying optional X-App-Id header enforcement.",
    };

    const missingHeaderRes = await handleRequest(
      makeFeedbackRequest(payload),
      env,
      { fetchFn },
    );
    expect(missingHeaderRes.status).toBe(403);

    const wrongHeaderRes = await handleRequest(
      makeFeedbackRequest(payload, { appId: "wrong-app" }),
      env,
      { fetchFn },
    );
    expect(wrongHeaderRes.status).toBe(403);

    const validHeaderRes = await handleRequest(
      makeFeedbackRequest(payload, { appId: "sensor-wall-hub-v1" }),
      env,
      { fetchFn },
    );
    expect(validHeaderRes.status).toBe(201);
  });
});

describe("Per-IP Sliding Window Rate Limiting", () => {
  it("allows 5 requests per 10 minutes per IP, returns 429 with Retry-After on 6th, and recovers after window", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);
    const { fetchFn, calls } = createMockResendFetch();

    let currentMs = 1_750_000_000_000;
    const now = () => currentMs;

    for (let i = 1; i <= 5; i += 1) {
      const res = await handleRequest(
        makeFeedbackRequest(
          {
            title: `Rate test #${i}`,
            description: `Submitting feedback item number ${i} within rate limit.`,
          },
          { ip: "203.0.113.50" },
        ),
        env,
        { fetchFn, now },
      );
      expect(res.status).toBe(201);
      currentMs += 10_000; // +10s between requests
    }

    // 6th request from same IP within window -> 429 Too Many Requests.
    const blockedRes = await handleRequest(
      makeFeedbackRequest(
        {
          title: "Rate test #6 blocked",
          description: "This 6th request within 10 minutes must be rate-limited.",
        },
        { ip: "203.0.113.50" },
      ),
      env,
      { fetchFn, now },
    );
    expect(blockedRes.status).toBe(429);
    const retryAfter = Number(blockedRes.headers.get("Retry-After"));
    expect(Number.isInteger(retryAfter)).toBe(true);
    expect(retryAfter).toBeGreaterThanOrEqual(540);
    expect(retryAfter).toBeLessThanOrEqual(600);
    expect(calls).toHaveLength(5);

    // Different IP is unaffected.
    const otherIpRes = await handleRequest(
      makeFeedbackRequest(
        {
          title: "Different IP succeeds",
          description: "Another venue IP must still be allowed to submit feedback.",
        },
        { ip: "203.0.113.99" },
      ),
      env,
      { fetchFn, now },
    );
    expect(otherIpRes.status).toBe(201);
    expect(calls).toHaveLength(6);

    // Advance past the 10-minute sliding window from the oldest request -> allowed again.
    currentMs = 1_750_000_000_000 + 601_000;
    const recoveredRes = await handleRequest(
      makeFeedbackRequest(
        {
          title: "Recovered after window",
          description: "First IP can submit again once oldest entry expires.",
        },
        { ip: "203.0.113.50" },
      ),
      env,
      { fetchFn, now },
    );
    expect(recoveredRes.status).toBe(201);
    expect(calls).toHaveLength(7);
  });

  it("enforces rate limit atomically under concurrent bursts from the same IP", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);
    const { fetchFn, calls } = createMockResendFetch();

    const burst = await Promise.all(
      Array.from({ length: 10 }, (_, idx) =>
        handleRequest(
          makeFeedbackRequest(
            {
              title: `Burst request #${idx + 1}`,
              description: `Parallel burst request ${idx + 1} from the same IP.`,
            },
            { ip: "203.0.113.77" },
          ),
          env,
          { fetchFn, now: () => 1_750_000_000_000 },
        ),
      ),
    );

    const statuses = burst.map((r) => r.status);
    expect(statuses.filter((s) => s === 201)).toHaveLength(5);
    expect(statuses.filter((s) => s === 429)).toHaveLength(5);
    expect(calls).toHaveLength(5);
  });
});

describe("Resend Email Formatting and Secret Routing", () => {
  it("formats subject, plain-text, and escaped HTML email and routes strictly to env.FEEDBACK_TO_EMAIL", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);
    const { fetchFn, calls } = createMockResendFetch();

    const res = await handleRequest(
      makeFeedbackRequest({
        title: "Hitbox bug\r\nBcc: attacker@example.com  <b>test</b>",
        description:
          "Throwing a sponge ball near <script>alert(1)</script> misses.\nSecond line preserved.",
        gameId: "wall-dodge",
        gameVersion: "2.1.0",
        hubVersion: "1.0.3",
        diagnostics: "lidar=COM3\nlastHit=(0.42, 0.81)\n<raw>&\"'",
      }),
      env,
      { fetchFn, now: () => Date.UTC(2026, 4, 15, 12, 30, 0) },
    );

    expect(res.status).toBe(201);
    expect(calls).toHaveLength(1);

    const call = calls[0]!;
    expect(call.url).toBe("https://api.resend.com/emails");
    expect(call.method).toBe("POST");
    expect(call.headers.get("Authorization")).toBe(
      `Bearer ${TEST_RESEND_API_KEY}`,
    );
    expect(call.headers.get("Idempotency-Key")).toBe("sensor-games-feedback-1");

    expect(call.body.from).toBe(TEST_FROM_EMAIL);
    expect(call.body.to).toEqual([TEST_RECIPIENT_EMAIL]);
    expect(call.body.subject).toBe(
      "[SensorWall Feedback #1] Hitbox bug Bcc: attacker@example.com <b>test</b>",
    );
    expect(call.body.subject).not.toMatch(/[\r\n]/);

    // Plain-text body contains all structured fields.
    expect(call.body.text).toContain("#1");
    expect(call.body.text).toContain("2026-05-15T12:30:00.000Z");
    expect(call.body.text).toContain("wall-dodge");
    expect(call.body.text).toContain("2.1.0");
    expect(call.body.text).toContain("1.0.3");
    expect(call.body.text).toContain("Second line preserved.");
    expect(call.body.text).toContain("lastHit=(0.42, 0.81)");

    // HTML body properly escapes HTML special characters.
    expect(call.body.html).toContain("&lt;b&gt;test&lt;/b&gt;");
    expect(call.body.html).toContain("&lt;script&gt;alert(1)&lt;/script&gt;");
    expect(call.body.html).not.toContain("<script>");
    expect(call.body.html).toContain("&lt;raw&gt;&amp;&quot;&#39;");
  });

  it("marks email_status='failed' in D1 and returns 502 when Resend fails", async () => {
    const db = createInMemoryD1();
    const env = createTestEnv(db.d1);
    const { fetchFn } = createMockResendFetch({
      status: 500,
      responseBody: { message: "Upstream provider failure" },
    });

    const res = await handleRequest(
      makeFeedbackRequest({
        title: "Provider outage test",
        description: "Testing Resend 500 response handling and D1 status update.",
      }),
      env,
      { fetchFn },
    );

    expect(res.status).toBe(502);
    const row = db.sqlite
      .prepare("SELECT id, email_status FROM feedback WHERE id = 1")
      .get() as { id: number; email_status: string };
    expect(row).toEqual({ id: 1, email_status: "failed" });
  });
});

describe("Strict Non-Disclosure of Recipient Email and API Key", () => {
  it("NEVER leaks FEEDBACK_TO_EMAIL or RESEND_API_KEY in any 200, 201, 400, 403, 404, 405, 413, 415, 429, 500, or 502 response body or headers", async () => {
    const canaryEmail = "canary-private-recipient-9942@example.invalid";
    const canaryApiKey = "re_canary_secret_key_9942_do_not_leak";

    async function assertNoSecretLeak(
      label: string,
      response: Response,
      expectedStatus: number,
    ): Promise<void> {
      expect(response.status, `${label} status`).toBe(expectedStatus);

      const rawText = await response.text();
      const lowerText = rawText.toLowerCase();
      expect(lowerText, `${label} body leaks email`).not.toContain(
        canaryEmail.toLowerCase(),
      );
      expect(rawText, `${label} body leaks api key`).not.toContain(
        canaryApiKey,
      );

      for (const [headerName, headerValue] of response.headers.entries()) {
        const combined = `${headerName}: ${headerValue}`;
        expect(
          combined.toLowerCase(),
          `${label} header leaks email`,
        ).not.toContain(canaryEmail.toLowerCase());
        expect(combined, `${label} header leaks api key`).not.toContain(
          canaryApiKey,
        );
      }
    }

    const db = createInMemoryD1();
    const env = createTestEnv(db.d1, {
      FEEDBACK_TO_EMAIL: canaryEmail,
      RESEND_API_KEY: canaryApiKey,
      RATE_LIMIT_MAX_REQUESTS: "1",
    });

    const { fetchFn: okFetch } = createMockResendFetch();

    // 200 Health
    await assertNoSecretLeak(
      "200 /health",
      await handleRequest(
        new Request("https://feedback.example.workers.dev/health"),
        env,
        { fetchFn: okFetch },
      ),
      200,
    );

    // 201 Created
    const res201 = await handleRequest(
      makeFeedbackRequest(
        {
          title: "Success submission",
          description: "Valid submission verifying strict 201 payload.",
        },
        { ip: "203.0.113.100" },
      ),
      env,
      { fetchFn: okFetch },
    );
    const res201Clone = res201.clone();
    await assertNoSecretLeak("201 /v1/feedback", res201, 201);
    const body201 = (await res201Clone.json()) as Record<string, unknown>;
    expect(Object.keys(body201).sort()).toEqual(["feedbackId", "ok"]);

    // 429 Too Many Requests (same IP immediately hits limit=1)
    await assertNoSecretLeak(
      "429 /v1/feedback",
      await handleRequest(
        makeFeedbackRequest(
          {
            title: "Second submission",
            description: "Triggers 429 rate limit response.",
          },
          { ip: "203.0.113.100" },
        ),
        env,
        { fetchFn: okFetch },
      ),
      429,
    );

    // 400 Bad Request
    await assertNoSecretLeak(
      "400 /v1/feedback",
      await handleRequest(
        makeFeedbackRequest({ title: "x", description: "short" }),
        env,
        { fetchFn: okFetch },
      ),
      400,
    );

    // 403 Forbidden (ALLOWED_APP_ID mismatch)
    await assertNoSecretLeak(
      "403 /v1/feedback",
      await handleRequest(
        makeFeedbackRequest({
          title: "Valid title",
          description: "Valid description for 403 test.",
        }),
        { ...env, ALLOWED_APP_ID: "required-hub-id" },
        { fetchFn: okFetch },
      ),
      403,
    );

    // 404 Not Found
    await assertNoSecretLeak(
      "404 /missing",
      await handleRequest(
        new Request("https://feedback.example.workers.dev/missing"),
        env,
        { fetchFn: okFetch },
      ),
      404,
    );

    // 405 Method Not Allowed
    await assertNoSecretLeak(
      "405 /v1/feedback",
      await handleRequest(
        new Request("https://feedback.example.workers.dev/v1/feedback", {
          method: "GET",
        }),
        env,
        { fetchFn: okFetch },
      ),
      405,
    );

    // 413 Payload Too Large
    await assertNoSecretLeak(
      "413 /v1/feedback",
      await handleRequest(
        makeFeedbackRequest(null, {
          rawBody: JSON.stringify({
            title: "Too big",
            description: "Valid description text.",
            diagnostics: "a".repeat(MAX_BODY_BYTES + 100),
          }),
        }),
        env,
        { fetchFn: okFetch },
      ),
      413,
    );

    // 415 Unsupported Media Type
    await assertNoSecretLeak(
      "415 /v1/feedback",
      await handleRequest(
        makeFeedbackRequest(
          { title: "Plain text", description: "Valid description text." },
          { contentType: "text/plain" },
        ),
        env,
        { fetchFn: okFetch },
      ),
      415,
    );

    // 500 Internal Server Error (missing secret)
    await assertNoSecretLeak(
      "500 missing RESEND_API_KEY",
      await handleRequest(
        makeFeedbackRequest(
          {
            title: "Missing key test",
            description: "Valid description when API key is missing.",
          },
          { ip: "203.0.113.101" },
        ),
        { ...env, RESEND_API_KEY: "" },
        { fetchFn: okFetch },
      ),
      500,
    );

    // 500 Internal Server Error (D1 throws an exception whose message echoes both secrets!)
    const leakingD1 = {
      prepare() {
        throw new Error(
          `DB exploded while routing to ${canaryEmail} using ${canaryApiKey}`,
        );
      },
    } as unknown as D1Database;
    await assertNoSecretLeak(
      "500 exploding D1",
      await handleRequest(
        makeFeedbackRequest(
          {
            title: "Exploding D1 test",
            description: "Ensures unexpected errors never echo internal details.",
          },
          { ip: "203.0.113.102" },
        ),
        { ...env, FEEDBACK_DB: leakingD1 },
        { fetchFn: okFetch },
      ),
      500,
    );

    // 502 Bad Gateway (Resend raw error body AND headers explicitly echo BOTH secrets!)
    const echoingResendError = createMockResendFetch({
      status: 422,
      responseBody: {
        name: "validation_error",
        message: `You can only send testing emails to your own email address; rejected recipient ${canaryEmail} for key ${canaryApiKey}`,
      },
      responseHeaders: {
        "X-Debug-Echo": `${canaryEmail} ${canaryApiKey}`,
      },
    });
    await assertNoSecretLeak(
      "502 Resend echoes secrets",
      await handleRequest(
        makeFeedbackRequest(
          {
            title: "Resend error echo test",
            description: "Ensures upstream Resend errors are never returned raw.",
          },
          { ip: "203.0.113.103" },
        ),
        env,
        { fetchFn: echoingResendError.fetchFn },
      ),
      502,
    );

    // 502 Bad Gateway (network error thrown with secrets in message)
    const networkThrowFetch = createMockResendFetch({
      throwError: new Error(
        `TLS error sending to ${canaryEmail} with ${canaryApiKey}`,
      ),
    });
    await assertNoSecretLeak(
      "502 network throw echoes secrets",
      await handleRequest(
        makeFeedbackRequest(
          {
            title: "Resend network error test",
            description: "Ensures fetch exception messages never leak to clients.",
          },
          { ip: "203.0.113.104" },
        ),
        env,
        { fetchFn: networkThrowFetch.fetchFn },
      ),
      502,
    );
  });
});
