-- Freeze the CURRENT policy of existing cycles using their historical UTC date.
-- This schema runner reapplies scripts after 001 on startup, so every operation
-- here is repeatable and the backfill touches only rows with no snapshot yet.
ALTER TABLE enrollment
 ADD COLUMN IF NOT EXISTS policy_time_zone varchar(40),
 ADD COLUMN IF NOT EXISTS policy_assigned_on date,
 ADD COLUMN IF NOT EXISTS policy_regulation_id bigint REFERENCES training_regulation(id),
 ADD COLUMN IF NOT EXISTS policy_due_days integer,
 ADD COLUMN IF NOT EXISTS policy_max_retakes integer,
 ADD COLUMN IF NOT EXISTS policy_min_attendance_pct integer;

WITH snapshot AS (
 SELECT e.id, (e.enrolled_at AT TIME ZONE 'UTC')::date AS assigned_on,
        r.id AS regulation_id, COALESCE(r.due_days,14) AS due_days,
        COALESCE(r.max_retakes,2) AS max_retakes, COALESCE(r.min_attendance_pct,80) AS min_attendance_pct
 FROM enrollment e JOIN course c ON c.id=e.course_id
 LEFT JOIN LATERAL (
   SELECT tr.* FROM training_regulation tr
   WHERE tr.course_type=c.course_type AND tr.effective_from <= (e.enrolled_at AT TIME ZONE 'UTC')::date
   ORDER BY tr.effective_from DESC,tr.id DESC LIMIT 1
 ) r ON true
 WHERE e.policy_time_zone IS NULL
)
UPDATE enrollment e SET policy_time_zone='UTC',policy_assigned_on=s.assigned_on,
 policy_regulation_id=s.regulation_id,policy_due_days=s.due_days,
 policy_max_retakes=s.max_retakes,policy_min_attendance_pct=s.min_attendance_pct
FROM snapshot s WHERE s.id=e.id;

ALTER TABLE enrollment
 ALTER COLUMN policy_time_zone SET NOT NULL,
 ALTER COLUMN policy_assigned_on SET NOT NULL,
 ALTER COLUMN policy_due_days SET NOT NULL,
 ALTER COLUMN policy_max_retakes SET NOT NULL,
 ALTER COLUMN policy_min_attendance_pct SET NOT NULL;

DO $$ BEGIN
 IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname='ck_enrollment_policy_calendar' AND conrelid='enrollment'::regclass) THEN
  ALTER TABLE enrollment ADD CONSTRAINT ck_enrollment_policy_calendar CHECK(policy_time_zone IN ('UTC','Asia/Ho_Chi_Minh'));
 END IF;
 IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname='ck_enrollment_policy_rules' AND conrelid='enrollment'::regclass) THEN
  ALTER TABLE enrollment ADD CONSTRAINT ck_enrollment_policy_rules CHECK(policy_due_days>0 AND policy_max_retakes>=0 AND policy_min_attendance_pct BETWEEN 0 AND 100);
 END IF;
END $$;
