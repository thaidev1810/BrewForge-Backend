-- Lesson files are served at ".../<guid>/jpg" instead of ".../<guid>.jpg": nginx sent paths ending in an
-- image or PDF extension to its static files, so the browser never got the image. Re-runnable.
UPDATE lesson_media
SET url = regexp_replace(url, '\.(jpg|jpeg|png|webp|gif|pdf)$', '/\1')
WHERE url LIKE '/api/v1/media/lessons/%'
  AND url ~ '\.(jpg|jpeg|png|webp|gif|pdf)$';
