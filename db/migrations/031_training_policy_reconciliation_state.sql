-- Tracks workflow state separately from evidence provenance. This is
-- operational metadata only; deadlines and learner history are not changed.
ALTER TABLE enrollment
    ADD COLUMN IF NOT EXISTS policy_reconciliation_status varchar(32);

UPDATE enrollment
SET policy_reconciliation_status = CASE
    WHEN policy_provenance = 'ASSIGNED' THEN 'NOT_REQUIRED'
    WHEN policy_provenance = 'AUDIT_RECONSTRUCTED' THEN 'CORRECTED'
    ELSE 'REQUIRED'
END
WHERE policy_reconciliation_status IS NULL;

ALTER TABLE enrollment
    ALTER COLUMN policy_reconciliation_status SET DEFAULT 'REQUIRED',
    ALTER COLUMN policy_reconciliation_status SET NOT NULL;

DO $$ BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_enrollment_policy_reconciliation_status'
          AND conrelid = 'enrollment'::regclass
    ) THEN
        ALTER TABLE enrollment ADD CONSTRAINT ck_enrollment_policy_reconciliation_status
            CHECK (policy_reconciliation_status IN ('NOT_REQUIRED', 'REQUIRED', 'PENDING_RIGHTS_REVIEW', 'CORRECTED'));
    END IF;
END $$;
