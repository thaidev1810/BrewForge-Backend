-- BrewForge - migration 016: the practical after the quiz, graded by a trainer
-- and approved by the Training Manager before the certificate is issued.
--
-- Flow: quiz passed -> the trainee hands in the practical (a self-assessment
-- of the checklist and/or a recording of themselves) -> a trainer grades it
-- into a practical_evaluation -> a passed evaluation waits for the Training
-- Manager (review_status PENDING) -> APPROVED issues the certificate,
-- REJECTED sends the trainee back to hand it in again.
--
-- Safe to run again, like every script after 001.

CREATE TABLE IF NOT EXISTS practical_submission (
    id                     BIGINT GENERATED ALWAYS AS IDENTITY NOT NULL,
    enrollment_id          BIGINT NOT NULL,
    submitted_by           BIGINT NOT NULL,
    self_assessment_json   JSONB,
    note                   VARCHAR(1000),
    practical_video_id     BIGINT,
    status                 VARCHAR(12) NOT NULL DEFAULT 'SUBMITTED',
    submitted_at           TIMESTAMPTZ NOT NULL DEFAULT now(),
    graded_at              TIMESTAMPTZ,
    PRIMARY KEY (id),
    CHECK (status IN ('SUBMITTED', 'GRADED')),
    -- Something to grade: a self-assessment, a recording, or both.
    CHECK (self_assessment_json IS NOT NULL OR practical_video_id IS NOT NULL),
    FOREIGN KEY (enrollment_id) REFERENCES enrollment(id) ON DELETE CASCADE,
    FOREIGN KEY (submitted_by) REFERENCES app_user(id) ON DELETE RESTRICT,
    FOREIGN KEY (practical_video_id) REFERENCES practical_video(id) ON DELETE RESTRICT
);

CREATE INDEX IF NOT EXISTS ix_pracsub_enrol ON practical_submission(enrollment_id);
-- A recording is handed in once.
CREATE UNIQUE INDEX IF NOT EXISTS ux_pracsub_video ON practical_submission(practical_video_id)
    WHERE practical_video_id IS NOT NULL;
-- At most one submission per enrolment waits for a trainer.
CREATE UNIQUE INDEX IF NOT EXISTS ux_pracsub_open ON practical_submission(enrollment_id) WHERE status = 'SUBMITTED';
CREATE INDEX IF NOT EXISTS ix_pracsub_status ON practical_submission(status, submitted_at);

ALTER TABLE practical_evaluation ADD COLUMN IF NOT EXISTS submission_id BIGINT
    REFERENCES practical_submission(id) ON DELETE RESTRICT;
ALTER TABLE practical_evaluation ADD COLUMN IF NOT EXISTS comment VARCHAR(1000);
ALTER TABLE practical_evaluation ADD COLUMN IF NOT EXISTS review_status VARCHAR(10);
ALTER TABLE practical_evaluation ADD COLUMN IF NOT EXISTS reviewed_by BIGINT REFERENCES app_user(id) ON DELETE RESTRICT;
ALTER TABLE practical_evaluation ADD COLUMN IF NOT EXISTS reviewed_at TIMESTAMPTZ;
ALTER TABLE practical_evaluation ADD COLUMN IF NOT EXISTS review_note VARCHAR(1000);

CREATE UNIQUE INDEX IF NOT EXISTS ux_praceval_submission ON practical_evaluation(submission_id)
    WHERE submission_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_praceval_review ON practical_evaluation(review_status) WHERE review_status = 'PENDING';

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_praceval_review_status') THEN
        ALTER TABLE practical_evaluation ADD CONSTRAINT ck_praceval_review_status
            CHECK (review_status IS NULL OR review_status IN ('PENDING', 'APPROVED', 'REJECTED'));
    END IF;

    -- Evidence of an evaluation: the recording a trainer uploaded, or the trainee's submission.
    -- Replaces practical_evaluation_video_required of 002.
    ALTER TABLE practical_evaluation DROP CONSTRAINT IF EXISTS practical_evaluation_video_required;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'practical_evaluation_evidence_required') THEN
        ALTER TABLE practical_evaluation ADD CONSTRAINT practical_evaluation_evidence_required
            CHECK (practical_video_id IS NOT NULL OR submission_id IS NOT NULL) NOT VALID;

        -- Passed evaluations written before this flow already issued their certificate:
        -- they count as approved. Runs once, together with the constraint above.
        UPDATE practical_evaluation SET review_status = 'APPROVED' WHERE passed AND review_status IS NULL;
    END IF;
END $$;
