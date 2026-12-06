-- Existing calendar pilots retain their dates and behavior.
ALTER TABLE pilot_program ADD COLUMN IF NOT EXISTS is_demo boolean NOT NULL DEFAULT false;
ALTER TABLE pilot_program ADD COLUMN IF NOT EXISTS demo_started_at timestamptz;
ALTER TABLE pilot_program ADD COLUMN IF NOT EXISTS demo_ends_at timestamptz;
DO $$ BEGIN
ALTER TABLE pilot_program ADD CONSTRAINT pilot_demo_period CHECK (
 (demo_started_at IS NULL AND demo_ends_at IS NULL) OR
 (is_demo AND demo_started_at IS NOT NULL AND demo_ends_at = demo_started_at + interval '10 minutes')
);
EXCEPTION WHEN duplicate_object THEN NULL; END $$;
