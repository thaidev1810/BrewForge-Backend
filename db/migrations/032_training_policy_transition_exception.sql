-- A rights-preserving exception is attached to the current enrollment cycle.
-- The legacy policy columns remain the effective gate values until reset.
ALTER TABLE enrollment
    ADD COLUMN IF NOT EXISTS transition_reconstructed_due_days integer,
    ADD COLUMN IF NOT EXISTS transition_cycle_started_at timestamptz,
    ADD COLUMN IF NOT EXISTS transition_reconstructed_max_retakes integer,
    ADD COLUMN IF NOT EXISTS transition_reconstructed_min_attendance_pct integer,
    ADD COLUMN IF NOT EXISTS transition_reason varchar(500),
    ADD COLUMN IF NOT EXISTS transition_source_audit_ids bigint[],
    ADD COLUMN IF NOT EXISTS transition_approved_by bigint REFERENCES app_user(id) ON DELETE RESTRICT,
    ADD COLUMN IF NOT EXISTS transition_approved_at timestamptz;

ALTER TABLE enrollment DROP CONSTRAINT IF EXISTS ck_enrollment_policy_reconciliation_status;
ALTER TABLE enrollment ADD CONSTRAINT ck_enrollment_policy_reconciliation_status
    CHECK (policy_reconciliation_status IN ('NOT_REQUIRED', 'REQUIRED', 'PENDING_RIGHTS_REVIEW', 'CORRECTED', 'APPROVAL_IN_PROGRESS', 'TRANSITION_EXCEPTION'));

ALTER TABLE enrollment ADD CONSTRAINT ck_enrollment_transition_exception_complete CHECK (
    policy_reconciliation_status <> 'TRANSITION_EXCEPTION' OR
    (transition_reconstructed_due_days IS NOT NULL AND transition_cycle_started_at IS NOT NULL AND
     transition_reconstructed_max_retakes IS NOT NULL AND
     transition_reconstructed_min_attendance_pct IS NOT NULL AND transition_reason IS NOT NULL AND
     transition_source_audit_ids IS NOT NULL AND transition_approved_by IS NOT NULL AND transition_approved_at IS NOT NULL)
);
