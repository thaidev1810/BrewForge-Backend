Synthetic technical fixtures, no people or real competency evidence.

- PNG: Chromium canvas from `frontend/scripts/generate-operational-media.mjs`.
- JPEG/WebP/GIF: generated and browser-decoded by `frontend/scripts/generate-image-format-fixtures.mjs`.
- MP4: Chromium MediaRecorder,30frames/4227bytes, browser playback and full FFmpeg decode verified.
- WebM: existing synthetic canvas recording,46frames/33089bytes, browser playback and full FFmpeg decode verified.
- MOV: actual FFmpeg H264 encode/QuickTime mux from the synthetic MP4,30frames/4912bytes; not an extension rename.
- Streaming WebM: FFmpeg live WebM remux with17unknown-size streaming clusters,30frames. Full decode verified after assigning the valid unknown-length EBML markers; exercises sibling cluster boundaries.

FFmpeg is a fixture-only tool installed under the external run backup. The application does not require FFmpeg. Server video validation checks container boundaries, track and payload, not full codec decoding of arbitrary uploads. Native SkiaSharp decodes images before persistence, with explicit pixel/frame limits.
