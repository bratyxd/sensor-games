-- 0001_init.sql
-- Initial schema for Sensor Wall Hub Feedback mini-service.
-- Uses INTEGER PRIMARY KEY AUTOINCREMENT so Feedback IDs are strictly atomic and monotonic.

CREATE TABLE IF NOT EXISTS feedback (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  created_at TEXT NOT NULL,
  title TEXT NOT NULL,
  description TEXT NOT NULL,
  game_id TEXT,
  game_version TEXT,
  hub_version TEXT,
  diagnostics TEXT,
  client_ip_hash TEXT,
  email_status TEXT NOT NULL DEFAULT 'pending' CHECK (email_status IN ('pending', 'sent', 'failed'))
);

CREATE INDEX IF NOT EXISTS idx_feedback_created_at ON feedback (created_at);
CREATE INDEX IF NOT EXISTS idx_feedback_email_status ON feedback (email_status);

-- Sliding-window per-IP rate limiting persisted in D1 so limits apply consistently across isolates.
CREATE TABLE IF NOT EXISTS rate_limits (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  ip_hash TEXT NOT NULL,
  created_at_ms INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_rate_limits_ip_time ON rate_limits (ip_hash, created_at_ms);
CREATE INDEX IF NOT EXISTS idx_rate_limits_time ON rate_limits (created_at_ms);
