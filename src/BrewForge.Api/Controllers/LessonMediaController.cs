using BrewForge.Api.Auth;
using BrewForge.Application.Courses;
using BrewForge.Domain.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BrewForge.Api.Controllers;

/// <summary>Images and PDFs of lessons: upload, attach, caption, detach, and the files themselves.</summary>
[ApiController]
[Route("api/v1")]
public sealed class LessonMediaController(LessonMediaService media) : ControllerBase
{
    /// <summary>
    /// <c>multipart/form-data</c> with one image (JPG, PNG, WEBP, GIF) or PDF of at most 20 MB in the field
    /// <c>file</c>. Returns the URL to attach to a lesson.
    /// </summary>
    [HttpPost("courses/lessons/media"), Authorize(Policy = Policies.Trainer)]
    [RequestSizeLimit(LessonMediaService.MaxBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = LessonMediaService.MaxBytes + 64 * 1024)]
    [Microsoft.AspNetCore.Http.Timeouts.DisableRequestTimeout]
    public async Task<ActionResult<UploadedMediaDto>> Upload(CancellationToken cancellationToken)
    {
        var file = Request.HasFormContentType
            ? (await Request.ReadFormAsync(cancellationToken)).Files.GetFile("file")
            : null;
        if (file is null)
        {
            throw DomainException.Validation("A file is required, sent as multipart/form-data in the field 'file'.",
                new ErrorDetail("file", "is required"));
        }
        await using var content = file.OpenReadStream();
        return StatusCode(StatusCodes.Status201Created, await media.UploadAsync(file.FileName, content, cancellationToken));
    }

    /// <summary>
    /// The file, for &lt;img&gt; and PDF viewers, which cannot send a token. Keys are random and
    /// unguessable; the content never changes, so it may be cached for a year.
    /// </summary>
    [HttpGet("media/lessons/{**key}"), AllowAnonymous]
    public IActionResult Serve(string key)
    {
        var file = media.Open(key);
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        return File(file.Content, file.ContentType, enableRangeProcessing: true);
    }

    /// <summary>The media library: all files of all lessons, filtered by course, kind, PDF page or text.</summary>
    [HttpGet("lesson-media"), Authorize(Policy = Policies.Trainer)]
    public Task<MediaLibraryDto> Library([FromQuery] long? courseId, [FromQuery] string? kind,
        [FromQuery] int? sourcePage, [FromQuery] string? q, [FromQuery] int page = 1, [FromQuery] int size = 24,
        CancellationToken cancellationToken = default) =>
        media.LibraryAsync(courseId, kind, sourcePage, q, page, size, cancellationToken);

    [HttpPost("lessons/{id:long}/media"), Authorize(Policy = Policies.Trainer)]
    public async Task<ActionResult<LessonMediaDto>> Attach(long id, AttachLessonMediaRequest request,
        CancellationToken cancellationToken) =>
        StatusCode(StatusCodes.Status201Created, await media.AttachAsync(id, request, cancellationToken));

    [HttpPut("lesson-media/{id:long}"), Authorize(Policy = Policies.Trainer)]
    public Task<LessonMediaDto> Edit(long id, EditLessonMediaRequest request, CancellationToken cancellationToken) =>
        media.EditAsync(id, request, cancellationToken);

    [HttpDelete("lesson-media/{id:long}"), Authorize(Policy = Policies.Trainer)]
    public async Task<IActionResult> Detach(long id, CancellationToken cancellationToken)
    {
        await media.DetachAsync(id, cancellationToken);
        return NoContent();
    }
}
