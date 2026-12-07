-- G-13 (Review 2, F-15 and F-16): a drink on sale at a branch can be SUSPENDED and resumed, and a branch
-- manager confirms that the branch is ready before the drink opens there (BR-45, BR-46).
--   SUSPENDED: a failed critical item of a branch audit suspends the sale; closing the corrective action
--              resumes it; a suspended drink can still be withdrawn. No sale is recorded while suspended.
--   branch_confirmed_at / branch_confirmed_by: the readiness confirmation of the branch manager; cleared
--              when the drink is planned again or the branch falls back below its certified staff.
-- Safe to run again.

ALTER TABLE branch_launch_status DROP CONSTRAINT IF EXISTS branch_launch_status_status_check;
ALTER TABLE branch_launch_status DROP CONSTRAINT IF EXISTS ck_branch_launch_status_status;
ALTER TABLE branch_launch_status ADD CONSTRAINT ck_branch_launch_status_status
    CHECK (status IN ('PREPARING', 'READY', 'LIVE', 'SUSPENDED', 'WITHDRAWN'));

ALTER TABLE branch_launch_status ADD COLUMN IF NOT EXISTS branch_confirmed_at TIMESTAMPTZ;
ALTER TABLE branch_launch_status ADD COLUMN IF NOT EXISTS branch_confirmed_by BIGINT;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_branch_launch_status_confirmed_by') THEN
        ALTER TABLE branch_launch_status ADD CONSTRAINT fk_branch_launch_status_confirmed_by
            FOREIGN KEY (branch_confirmed_by) REFERENCES app_user(id) ON DELETE RESTRICT;
    END IF;
END $$;

ALTER TABLE branch_launch_status DROP CONSTRAINT IF EXISTS ck_branch_launch_status_confirmation;
ALTER TABLE branch_launch_status ADD CONSTRAINT ck_branch_launch_status_confirmation
    CHECK ((branch_confirmed_at IS NULL) = (branch_confirmed_by IS NULL));
