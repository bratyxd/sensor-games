-- 0002_created_at_index.sql
-- Ensure created_at index exists on feedback for fast 30-day retention pruning.

CREATE INDEX IF NOT EXISTS idx_feedback_created_at ON feedback (created_at);
