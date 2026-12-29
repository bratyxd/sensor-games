# Deploying the Sensor Wall Hub Feedback Service (5-Minute Guide)

This service relays user feedback from **Sensor Wall Hub** to your private inbox using the **Cloudflare `cf` 1.0 CLI** (`cloudflare.config.ts`) + **Cloudflare D1 SQLite** + **Resend HTTPS API**, with:

- **Strictly atomic Feedback IDs (`#1`, `#2`, `#3`, …)** backed by Cloudflare D1 SQLite (`INTEGER PRIMARY KEY AUTOINCREMENT` with `INSERT ... RETURNING id`). IDs remain strictly monotonic forever—even after old rows are pruned.
- **Full log file attachments + compact D1 storage**: optional `logText` (up to 512 KB UTF-8) is attached verbatim as `feedback-<id>-engine.log` in the Resend email (Base64) with up to 60 recent `[FATAL]`/`[ERROR]`/`[WARN ]` lines extracted inline, while `logText` is **never** stored in D1 and D1 `diagnostics` is capped to a compact `<= 1,024`-char summary.
- **Automatic 30-day D1 retention cleanup**: a daily Cloudflare Cron Trigger (`0 3 * * *` UTC, configurable via `RETENTION_DAYS = "30"`) plus non-blocking opportunistic `ctx.waitUntil` cleanup on `POST /v1/feedback` automatically deletes `feedback` rows older than 30 days and `rate_limits` rows older than 24 hours.
- **Strict recipient privacy**: your destination email address is **never** committed to git, `cloudflare.config.ts`, the Hub `.exe`, or any HTTP response/error body. It lives exclusively in Cloudflare Worker Secrets (`FEEDBACK_TO_EMAIL`).
- **Abuse protection**: strict JSON & field-length validation, 768 KB request cap, and D1-backed sliding-window per-IP rate limiting (5 submissions per 10 minutes per SHA-256-hashed IP, trusting only `CF-Connecting-IP` in production).
- **$0/month free tier**: Cloudflare Workers (100k req/day) + D1 SQLite + Resend (3,000 emails/month, 100/day).

---

## Prerequisites (~2 minutes)

1. **Node.js 22.19+** (Node 24 recommended).
2. **Free Cloudflare account**: sign up at [dash.cloudflare.com](https://dash.cloudflare.com/).
   - If this is your first Cloudflare Worker, you will pick a free `*.workers.dev` subdomain during `cf deploy` (or beforehand in the Cloudflare dashboard under **Workers & Pages -> Overview -> Your subdomain**).
3. **Free Resend account**: sign up at [resend.com](https://resend.com/) and create an API key (`re_...`).

> **Important Resend Sender Rule (`onboarding@resend.dev`)**
>
> By default, `cloudflare.config.ts` sets `FEEDBACK_FROM_EMAIL` to `"Sensor Wall Hub <onboarding@resend.dev>"`.
> Resend allows sending from `onboarding@resend.dev` **with no custom domain setup** *only* when `FEEDBACK_TO_EMAIL` matches the email address on your Resend account.
> If you want to deliver to a different address (or send from `feedback@yourdomain.com`), verify a domain in Resend and update `FEEDBACK_FROM_EMAIL` in `services/feedback-worker/cloudflare.config.ts`.

---

## Option 1: One-Command Interactive Deploy (Recommended)

From the repository root (`D:\personal\games\sensor-games`), run in an interactive PowerShell terminal:

```powershell
.\scripts\deploy_feedback_worker.ps1
```

The script automatically:

1. Installs npm dependencies in `services/feedback-worker/` if needed.
2. Verifies Cloudflare auth (`npx cf auth whoami --json`, offering `npx cf auth login` if not signed in).
3. Creates the D1 database (`sensor-games-feedback-db`) if it does not already exist and updates `FEEDBACK_DB`'s `id` in `services/feedback-worker/cloudflare.config.ts`.
4. Applies remote D1 SQL migrations (`migrations/0001_init.sql`, `migrations/0002_created_at_index.sql`) via `npx cf d1 migrations apply <database-uuid> --dir ./migrations`.
5. Deploys the Worker via `npx cf deploy` directly on your terminal (so first-time `*.workers.dev` subdomain registration prompts work interactively).
6. Prompts securely (masked input, never echoed or passed on command lines) for:
   - `FEEDBACK_TO_EMAIL` (e.g. `feedback-owner@example.com`)
   - `RESEND_API_KEY` (e.g. `re_...`)
   - Optional `IP_HASH_SALT` (any random string to salt hashed client IPs)
   and uploads them via `npx cf workers secrets update`.
7. Runs a live `GET /health` smoke check and prints the exact `/v1/feedback` URL to configure in Sensor Wall Hub.

---

## Option 2: Manual Step-by-Step Deploy (`cf` 1.0 CLI)

Run these commands inside `services/feedback-worker/`:

```powershell
cd services/feedback-worker
npm install

# 1. Authenticate with Cloudflare
npx cf auth login
npx cf auth whoami

# 2. Create the D1 database and copy the returned `uuid` into `FEEDBACK_DB` in cloudflare.config.ts
npx cf d1 create --name sensor-games-feedback-db

# 3. Apply the SQL schema to the remote D1 database (use the UUID from step 2)
npx cf d1 migrations apply <YOUR_D1_DATABASE_UUID> --dir ./migrations

# 4. Deploy the Worker first so it exists in your Cloudflare account
#    (If this is your first Worker, `cf deploy` will prompt you to choose a free *.workers.dev subdomain.)
npx cf deploy

# 5. Upload encrypted runtime secrets (NEVER commit these to git or cloudflare.config.ts).
#    Using a temporary file with `--text:file` avoids exposing secret values in shell history,
#    and future `cf deploy` runs automatically preserve existing secrets.
#    (Or run `.\scripts\deploy_feedback_worker.ps1` which handles masked prompts and temp cleanup.)
npx cf workers secrets update FEEDBACK_TO_EMAIL --worker sensor-games-feedback --type secret_text --text:file .\path\to\temp-email.txt
npx cf workers secrets update RESEND_API_KEY --worker sensor-games-feedback --type secret_text --text:file .\path\to\temp-resend-key.txt
```

Note the deployed URL printed by `cf deploy`, for example:

```text
https://sensor-games-feedback.<your-subdomain>.workers.dev
```

---

## Verifying the Live Deployment

### 1. Health Check

```powershell
Invoke-RestMethod "https://sensor-games-feedback.<your-subdomain>.workers.dev/health"
```

Expected response (`200 OK`):

```json
{ "ok": true, "service": "sensor-games-feedback" }
```

### 2. End-to-End Test Submission

```powershell
$body = @{
    title       = "Deployment smoke test"
    description = "Verifying atomic Feedback ID allocation and Resend delivery."
    gameId      = "hub"
    gameVersion = "0.1.0"
    hubVersion  = "0.1.0"
    diagnostics = "env=smoke-test"
} | ConvertTo-Json

Invoke-RestMethod `
    -Uri "https://sensor-games-feedback.<your-subdomain>.workers.dev/v1/feedback" `
    -Method Post `
    -ContentType "application/json" `
    -Body $body
```

Expected response (`201 Created`):

```json
{ "ok": true, "feedbackId": 1 }
```

You should receive an email at your `FEEDBACK_TO_EMAIL` inbox with subject:

```text
[SensorWall Feedback #1] Deployment smoke test
```

### 3. Inspecting Recorded Feedback in D1

```powershell
npx cf d1 query <YOUR_D1_DATABASE_UUID> --sql "SELECT id, created_at, title, game_id, email_status FROM feedback ORDER BY id DESC LIMIT 10;"
```

---

## Configuring Sensor Wall Hub

Point Sensor Wall Hub's feedback endpoint configuration to your deployed Worker's `/v1/feedback` URL:

```text
https://sensor-games-feedback.<your-subdomain>.workers.dev/v1/feedback
```

- **Hub settings / config**: set the Feedback Endpoint URL in Hub settings (or `feedbackEndpointUrl` in the Hub's config file) to the URL above.
- **No secrets needed in the Hub**: the Hub binary does **not** hold `FEEDBACK_TO_EMAIL` or `RESEND_API_KEY`.
- **Optional `ALLOWED_APP_ID` gate**: if you want to require an application header, set a non-empty `ALLOWED_APP_ID` in `services/feedback-worker/cloudflare.config.ts`, redeploy, and configure the Hub to send the matching `X-App-Id` header. Leave `ALLOWED_APP_ID` as `""` (default) to accept requests without `X-App-Id`.

---

## API Contract Reference

### `GET /health`

- **200 OK**: `{ "ok": true, "service": "sensor-games-feedback" }`

### `POST /v1/feedback`

- **Required Header**: `Content-Type: application/json` (charset parameter allowed)
- **Optional Header**: `X-App-Id: <ALLOWED_APP_ID>` (only checked when `ALLOWED_APP_ID` is non-empty)
- **Maximum Body Size**: `786,432` bytes (768 KB)
- **Request JSON**:
  ```json
  {
    "title": "Short summary (3..120 chars, required)",
    "description": "Detailed report (10..4000 chars, required)",
    "gameId": "optional-game-slug (max 64 chars)",
    "gameVersion": "optional version string (max 64 chars)",
    "hubVersion": "optional Hub version string (max 64 chars)",
    "diagnostics": "optional structured diagnostics snapshot (max 16000 chars; full text emailed, compact <= 1024-char summary stored in D1)",
    "logText": "optional full session engine log (max 524288 chars / 512 KB; attached verbatim as feedback-<id>-engine.log via Resend + latest 60 [FATAL]/[ERROR]/[WARN ] lines inline, NEVER stored in D1)"
  }
  ```
- **Backwards compatibility**: `logText` is optional; omitting it produces the classic email without an attachment.
- **Responses**:
  - `201 Created`: `{ "ok": true, "feedbackId": 42 }`
  - `400 Bad Request`: invalid JSON or field validation error (`{ "ok": false, "error": "...", "details": [...] }`)
  - `403 Forbidden`: missing/mismatched `X-App-Id` (when `ALLOWED_APP_ID` is enabled)
  - `404 Not Found`: unknown path
  - `405 Method Not Allowed`: wrong HTTP method (includes `Allow` header)
  - `413 Payload Too Large`: request exceeds 768 KB
  - `415 Unsupported Media Type`: `Content-Type` is not `application/json`
  - `429 Too Many Requests`: per-IP sliding-window limit exceeded (includes `Retry-After` header in seconds)
  - `500 Internal Server Error`: missing runtime secrets or unexpected database failure (generic message only)
  - `502 Bad Gateway`: Resend email delivery failed (row recorded with `email_status = 'failed'`; generic message only, never echoes upstream errors or secrets)

### Automatic D1 Storage & 30-Day Retention

- **Compact D1 rows**: `logText` is never persisted to Cloudflare D1. The `feedback.diagnostics` column stores only a compact truncated summary (`<= 1,024` chars, or `null` if omitted) so rows stay tiny (~0.5–1.5 KB) while the full diagnostics and `feedback-<id>-engine.log` attachment are delivered via Resend.
- **Daily Cron Trigger (`0 3 * * *` UTC)**: configured in `services/feedback-worker/cloudflare.config.ts` via `triggers: [triggers.scheduled({ schedule: "0 3 * * *" })]`. Runs `scheduled(controller, env, ctx)` every day at 03:00 UTC to delete:
  - `feedback` rows with `created_at` older than `RETENTION_DAYS` (default `"30"` days), accelerated by `idx_feedback_created_at` (`migrations/0002_created_at_index.sql`).
  - `rate_limits` rows older than 24 hours.
- **Opportunistic cleanup**: each valid `POST /v1/feedback` also schedules the same cleanup asynchronously via `ctx.waitUntil(...)` (non-blocking and error-caught), so expired rows are pruned promptly even before the next daily cron run.
- **Monotonic Feedback IDs**: because `feedback.id` uses `INTEGER PRIMARY KEY AUTOINCREMENT`, SQLite retains `sqlite_sequence` across deletions, guaranteeing Feedback IDs never reset or collide after pruning.

---

## Local Development & Automated Tests

```powershell
cd services/feedback-worker
npm install
npm run typecheck
npm test
npm run deploy:dry-run
```

To run locally with `cf dev`:

1. Create a local-only, gitignored `services/feedback-worker/.dev.vars` file:
   ```dotenv
   FEEDBACK_TO_EMAIL=feedback-owner@example.com
   RESEND_API_KEY=re_your_dev_key_here
   ```
2. Apply migrations to the local D1 emulator (using a valid UUIDv4, or your database UUID from `cloudflare.config.ts`) and start the dev server:
   ```powershell
   npx cf d1 migrations apply 11111111-1111-4111-8111-111111111111 --local --dir ./migrations
   npm run dev
   ```

> **Never commit `.dev.vars` or put a real email address in `cloudflare.config.ts`, source files, tests, or documentation.**

---

## Security & Troubleshooting

- **`workers.dev` subdomain not registered yet**: if deploying from a non-interactive terminal, register your free subdomain once at [dash.cloudflare.com](https://dash.cloudflare.com/) (**Workers & Pages -> Overview -> Your subdomain**), or run `.\scripts\deploy_feedback_worker.ps1` directly in an interactive PowerShell window and answer `cf deploy`'s subdomain prompt.
- **Getting `500 Feedback service is not configured.`**: verify both `FEEDBACK_TO_EMAIL` and `RESEND_API_KEY` secrets have been uploaded with `npx cf workers secrets list --worker sensor-games-feedback`.
- **Getting `502 Unable to deliver feedback right now.`**: check Resend dashboard Logs. Most commonly, `onboarding@resend.dev` can only deliver to the Resend account owner's email until you verify a custom domain in Resend and update `FEEDBACK_FROM_EMAIL`.
- **Adjusting rate limits**: edit `RATE_LIMIT_MAX_REQUESTS` (default `"5"`) and `RATE_LIMIT_WINDOW_SECONDS` (default `"600"`) in `services/feedback-worker/cloudflare.config.ts` and run `npm run deploy`.
