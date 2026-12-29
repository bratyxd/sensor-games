import { bindings, defineConfig, triggers } from "cf/config";
import * as entrypoint from "./src/index" with { type: "cf-worker" };

// Cloudflare Workers configuration for the Sensor Wall Hub Feedback mini-service.
// Secrets MUST NEVER be placed in this file or committed to git.
// Configure runtime secrets exclusively via Cloudflare Worker Secrets:
//   FEEDBACK_TO_EMAIL  (private recipient inbox, e.g. feedback-owner@example.com)
//   RESEND_API_KEY     (Resend API key, re_...)
//   IP_HASH_SALT       (optional salt for SHA-256 client IP hashing)
export default defineConfig({
  worker: {
    name: "sensor-games-feedback",
    compatibilityDate: "2025-03-01",
    entrypoint,
    workersDev: true,
    // Daily 03:00 UTC cron trigger for automatic 30-day D1 retention cleanup.
    triggers: [triggers.scheduled({ schedule: "0 3 * * *" })],
    env: {
      // Run `scripts/deploy_feedback_worker.ps1` (or `npx cf d1 create --name sensor-games-feedback-db`)
      // and replace `id` with your created D1 database UUID before deploying.
      FEEDBACK_DB: bindings.d1({
        name: "sensor-games-feedback-db",
        id: "de02963f-8f9c-4f6c-a799-5c19a90d32b2",
      }),
      ENVIRONMENT: bindings.text("production"),
      FEEDBACK_FROM_EMAIL: bindings.text(
        "Sensor Wall Hub <onboarding@resend.dev>",
      ),
      // Optional: set to a non-empty value to require an identical `X-App-Id` header on POST /v1/feedback.
      ALLOWED_APP_ID: bindings.text(""),
      // Per-IP sliding window rate limit (default: 5 requests per 10 minutes).
      RATE_LIMIT_MAX_REQUESTS: bindings.text("5"),
      RATE_LIMIT_WINDOW_SECONDS: bindings.text("600"),
      // Automatic D1 feedback retention window in days (default: 30).
      RETENTION_DAYS: bindings.text("30"),
    },
  },
});
