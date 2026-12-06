-- Existing cycle snapshots may have been reconstructed from current regulation
-- rows by migration 029. Mark their evidentiary status without changing rules,
-- deadlines, attempts, eligibility, or completion state. New cycles are marked
-- ASSIGNED by the application when their policy is captured.
ALTER TABLE enrollment
    ADD COLUMN IF NOT EXISTS policy_provenance varchar(32);

UPDATE enrollment
SET policy_provenance = 'LEGACY_UNVERIFIED'
WHERE policy_provenance IS NULL;

ALTER TABLE enrollment
    ALTER COLUMN policy_provenance SET DEFAULT 'LEGACY_UNVERIFIED',
    ALTER COLUMN policy_provenance SET NOT NULL;

DO $$ BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_enrollment_policy_provenance'
          AND conrelid = 'enrollment'::regclass
    ) THEN
        ALTER TABLE enrollment ADD CONSTRAINT ck_enrollment_policy_provenance
            CHECK (policy_provenance IN ('ASSIGNED', 'LEGACY_UNVERIFIED', 'AUDIT_RECONSTRUCTED'));
    END IF;
END $$;
