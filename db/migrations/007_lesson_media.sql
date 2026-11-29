-- BrewForge - migration 007: images and documents attached to lessons.
--
-- A lesson keeps any number of illustrations (images) and documents (PDF), each a file the API stores
-- and serves itself. The Phê La recipe book is imported into these on first start.
--
-- Safe to run again, like every script after 001.

CREATE TABLE IF NOT EXISTS lesson_media (
    id                     BIGINT GENERATED ALWAYS AS IDENTITY NOT NULL,
    lesson_id              BIGINT NOT NULL,
    url                    VARCHAR(500) NOT NULL,
    file_name              VARCHAR(200) NOT NULL,
    content_type           VARCHAR(80) NOT NULL,
    size_bytes             BIGINT NOT NULL,
    caption                VARCHAR(300),
    source_page            INT,
    sort_order             INT NOT NULL DEFAULT 0,
    created_by             BIGINT,
    created_at             TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (id),
    CHECK (size_bytes >= 0),
    FOREIGN KEY (lesson_id) REFERENCES lesson(id) ON DELETE CASCADE,
    FOREIGN KEY (created_by) REFERENCES app_user(id) ON DELETE SET NULL
);

CREATE INDEX IF NOT EXISTS ix_lesson_media_lesson ON lesson_media(lesson_id, sort_order);
