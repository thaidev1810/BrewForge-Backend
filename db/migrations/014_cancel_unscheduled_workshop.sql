-- Cancelling a draft preserves its original (possibly incomplete) schedule.
-- Active sessions still require both timestamps; no history is rewritten.
DO $$ BEGIN
 IF NOT EXISTS (
     SELECT 1 FROM pg_constraint
     WHERE conname='ck_workshop_confirmed_time' AND conrelid='workshop_session'::regclass
       AND pg_get_constraintdef(oid) LIKE '%DRAFT%'
       AND pg_get_constraintdef(oid) LIKE '%CANCELLED%'
 ) THEN
  ALTER TABLE workshop_session DROP CONSTRAINT IF EXISTS ck_workshop_confirmed_time;
  ALTER TABLE workshop_session ADD CONSTRAINT ck_workshop_confirmed_time
      CHECK (state IN ('DRAFT', 'CANCELLED') OR (starts_at IS NOT NULL AND ends_at IS NOT NULL));
 END IF;
END $$;
