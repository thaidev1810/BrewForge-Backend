-- BrewForge - migration 015: the in-app notification inbox (UI/UX Playbook §5).
--
-- A notification gets what the app needs to show it well: what it is about
-- (category, severity), the record it points at (target_type, target_id),
-- when the user read it (read_at), and a lease that lets only one dispatcher
-- run deliver it (claimed_until, Playbook D-08: two API instances sent 150 of
-- 900 notifications twice).
--
-- Safe to run again, like every script after 001.

ALTER TABLE notification ADD COLUMN IF NOT EXISTS category      VARCHAR(20) NOT NULL DEFAULT 'INFO';
ALTER TABLE notification ADD COLUMN IF NOT EXISTS severity      VARCHAR(10) NOT NULL DEFAULT 'INFO';
ALTER TABLE notification ADD COLUMN IF NOT EXISTS target_type   VARCHAR(40);
ALTER TABLE notification ADD COLUMN IF NOT EXISTS target_id     BIGINT;
ALTER TABLE notification ADD COLUMN IF NOT EXISTS read_at       TIMESTAMPTZ;
ALTER TABLE notification ADD COLUMN IF NOT EXISTS claimed_until TIMESTAMPTZ;

ALTER TABLE notification DROP CONSTRAINT IF EXISTS ck_notification_category;
ALTER TABLE notification ADD CONSTRAINT ck_notification_category CHECK (category IN
    ('INFO','COURSE','SCHEDULE','WORKSHOP','CERTIFICATE','APPROVAL','RECIPE','READINESS','LAUNCH','RETRAINING'));
ALTER TABLE notification DROP CONSTRAINT IF EXISTS ck_notification_severity;
ALTER TABLE notification ADD CONSTRAINT ck_notification_severity CHECK (severity IN ('INFO','SUCCESS','WARNING','DANGER'));

-- The bell asks for "newest of mine" and "how many unread" on every page.
CREATE INDEX IF NOT EXISTS ix_notification_user_newest ON notification(user_id, id DESC);
CREATE INDEX IF NOT EXISTS ix_notification_unread ON notification(user_id) WHERE read_at IS NULL;
