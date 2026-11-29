-- BrewForge - migration 006: supervised exams (lockdown mode, like Safe Exam Browser).
--
-- One row per sitting of a quiz in exam mode: the server-kept deadline, the answers saved as the
-- learner goes, the order the questions were shown in, and what the exam browser saw.
--
-- Safe to run again, like every script after 001.

CREATE TABLE IF NOT EXISTS exam_session (
    id                     BIGINT GENERATED ALWAYS AS IDENTITY NOT NULL,
    enrollment_id          BIGINT NOT NULL,
    user_id                BIGINT NOT NULL,
    quiz_id                BIGINT NOT NULL,
    started_at             TIMESTAMPTZ NOT NULL,
    expires_at             TIMESTAMPTZ NOT NULL,
    last_seen_at           TIMESTAMPTZ NOT NULL,
    ended_at               TIMESTAMPTZ,
    status                 VARCHAR(12) NOT NULL DEFAULT 'ACTIVE',
    violation_count        INT NOT NULL DEFAULT 0,
    events_json            JSONB NOT NULL DEFAULT '[]',
    answers_json           JSONB NOT NULL DEFAULT '{}',
    question_order_json    JSONB NOT NULL DEFAULT '[]',
    attempt_no             INT,
    score                  INT,
    passed                 BOOLEAN,
    client_info            VARCHAR(200),
    PRIMARY KEY (id),
    CHECK (status IN ('ACTIVE', 'SUBMITTED', 'EXPIRED', 'TERMINATED')),
    CHECK (expires_at > started_at),
    CHECK (violation_count >= 0),
    FOREIGN KEY (enrollment_id) REFERENCES enrollment(id) ON DELETE CASCADE,
    FOREIGN KEY (user_id) REFERENCES app_user(id) ON DELETE RESTRICT,
    FOREIGN KEY (quiz_id) REFERENCES quiz(id) ON DELETE RESTRICT
);

-- At most one exam open per enrolment.
CREATE UNIQUE INDEX IF NOT EXISTS ux_exam_session_active ON exam_session(enrollment_id) WHERE status = 'ACTIVE';
CREATE INDEX IF NOT EXISTS ix_exam_session_status ON exam_session(status, started_at);

-- Quizzes count only in exam mode unless an administrator turns this off.
INSERT INTO system_setting (setting_key, value) VALUES ('exam.lockdown_required', 'true')
ON CONFLICT (setting_key) DO NOTHING;
