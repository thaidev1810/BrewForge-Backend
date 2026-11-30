using System.Text.RegularExpressions;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Domain.Common;
using BrewForge.Domain.Courses;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Courses;

/// <summary>A file the API now stores. Attach it to a lesson with its <c>Url</c>.</summary>
public sealed record UploadedMediaDto(string Key, string Url, string FileName, string ContentType, string Kind,
    long SizeBytes);

public sealed record AttachLessonMediaRequest(string? Url, string? FileName, string? Caption, int? SortOrder);

public sealed record EditLessonMediaRequest(string? Caption, int? SortOrder);

public sealed record MediaContent(Stream Content, string ContentType);

/// <summary>One file of the library with the course and lesson it is shown in.</summary>
public sealed record MediaLibraryItemDto(long Id, long LessonId, string LessonTitle, long CourseId, string CourseTitle,
    string ModuleType, string Url, string FileName, string ContentType, string Kind, long SizeBytes, string? Caption,
    int? SourcePage, int SortOrder, DateTimeOffset CreatedAt);

public sealed record MediaLibraryCourseDto(long CourseId, string CourseTitle, int Files);

/// <summary>Every file of every course in one place, with the courses that have files and the PDF pages they come from.</summary>
public sealed record MediaLibraryDto(IReadOnlyList<MediaLibraryItemDto> Items, int Page, int Size, int Total,
    IReadOnlyList<MediaLibraryCourseDto> Courses, IReadOnlyList<int> SourcePages, int Images, int Documents);

/// <summary>
/// Images and PDFs for lessons: the trainer uploads a file, the API keeps it on its own disk and serves
/// it, and the lesson points at it. Files are never taken from another site.
/// </summary>
public sealed partial class LessonMediaService(IBrewForgeDbContext db, IPracticalVideoStorage storage,
    ICurrentUser currentUser, TimeProvider clock)
{
    public const long MaxBytes = 20 * 1024 * 1024;
    public const string UrlPrefix = "/api/v1/media/lessons/";

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".png"] = "image/png", [".webp"] = "image/webp",
        [".gif"] = "image/gif", [".pdf"] = "application/pdf",
    };

    public async Task<UploadedMediaDto> UploadAsync(string? fileName, Stream content, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        if (!Types.TryGetValue(extension, out var contentType))
        {
            throw DomainException.Validation("A lesson file must be an image (JPG, PNG, WEBP, GIF) or a PDF.",
                new ErrorDetail("file", "unsupported file type"));
        }

        var stored = await storage.SaveAsync(content, extension, MaxBytes, cancellationToken)
            ?? throw DomainException.Validation("The file is larger than 20 MB.", new ErrorDetail("file", "too large"));
        var name = Path.GetFileName(fileName!.Trim());
        return new UploadedMediaDto(stored.Key, PublicUrl(stored.Key), name, contentType,
            contentType == "application/pdf" ? "DOCUMENT" : "IMAGE", stored.SizeBytes);
    }

    /// <summary>
    /// The address a stored file is served at. The extension becomes the last path segment
    /// ("2026/11/&lt;guid&gt;/jpg"): web servers commonly route paths ending in ".jpg" or ".pdf" to their own
    /// static files before the API proxy, and then the image never reaches the API.
    /// </summary>
    public static string PublicUrl(string key)
    {
        var dot = key.LastIndexOf('.');
        return UrlPrefix + (dot < 0 ? key : key[..dot] + "/" + key[(dot + 1)..]);
    }

    /// <summary>The storage key for a served path, in either form: "…/&lt;guid&gt;/jpg" or "…/&lt;guid&gt;.jpg".</summary>
    public static string KeyOf(string path)
    {
        var match = PathShape().Match(path ?? "");
        return match.Success ? $"{match.Groups[1].Value}.{match.Groups[2].Value}" : path ?? "";
    }

    /// <summary>Lists the files of all lessons. Filters: course, kind (IMAGE or DOCUMENT), source page of the PDF, text.</summary>
    public async Task<MediaLibraryDto> LibraryAsync(long? courseId, string? kind, int? sourcePage, string? search,
        int page, int size, CancellationToken cancellationToken)
    {
        new FieldErrors()
            .Check(page >= 1, "page", "must be 1 or greater")
            .Check(size is >= 1 and <= 100, "size", "must be between 1 and 100")
            .Check(kind is null or "IMAGE" or "DOCUMENT", "kind", "must be IMAGE or DOCUMENT")
            .ThrowIfAny();

        var all =
            from m in db.LessonMedia
            join row in db.Courses.SelectMany(c => c.Modules.SelectMany(module => module.Lessons.Select(l => new
            {
                LessonId = l.Id, LessonTitle = l.Title, CourseId = c.Id, CourseTitle = c.Title, module.ModuleType,
            }))) on m.LessonId equals row.LessonId
            select new
            {
                m.Id, m.LessonId, row.LessonTitle, row.CourseId, row.CourseTitle, row.ModuleType, m.Url, m.FileName,
                m.ContentType, m.SizeBytes, m.Caption, m.SourcePage, m.SortOrder, m.CreatedAt,
            };

        var query = all;
        if (courseId is { } cid) query = query.Where(x => x.CourseId == cid);
        if (kind == "DOCUMENT") query = query.Where(x => !x.ContentType.StartsWith("image/"));
        if (kind == "IMAGE") query = query.Where(x => x.ContentType.StartsWith("image/"));
        if (sourcePage is { } sp) query = query.Where(x => x.SourcePage == sp);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(x => x.FileName.ToLower().Contains(term) || (x.Caption ?? "").ToLower().Contains(term)
                || x.LessonTitle.ToLower().Contains(term) || x.CourseTitle.ToLower().Contains(term));
        }

        var total = await query.CountAsync(cancellationToken);
        var images = await query.CountAsync(x => x.ContentType.StartsWith("image/"), cancellationToken);
        var rows = await query.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.CourseId).ThenBy(x => x.SourcePage)
            .ThenBy(x => x.SortOrder).ThenBy(x => x.Id)
            .Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken);

        // The filter lists describe the whole library, not the current filter, so choosing one never empties the others.
        var courses = (await all.GroupBy(x => new { x.CourseId, x.CourseTitle })
            .Select(g => new { g.Key.CourseId, g.Key.CourseTitle, Files = g.Count() })
            .ToListAsync(cancellationToken))
            .OrderBy(c => c.CourseTitle, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new MediaLibraryCourseDto(c.CourseId, c.CourseTitle, c.Files)).ToList();
        var pages = await all.Where(x => x.SourcePage != null && (courseId == null || x.CourseId == courseId))
            .Select(x => x.SourcePage!.Value).Distinct().OrderBy(p => p).ToListAsync(cancellationToken);

        return new MediaLibraryDto(
            [.. rows.Select(x => new MediaLibraryItemDto(x.Id, x.LessonId, x.LessonTitle, x.CourseId, x.CourseTitle,
                x.ModuleType.ToString(), x.Url, x.FileName, x.ContentType,
                x.ContentType.StartsWith("image/", StringComparison.Ordinal) ? "IMAGE" : "DOCUMENT", x.SizeBytes,
                x.Caption, x.SourcePage, x.SortOrder, x.CreatedAt))],
            page, size, total, courses, pages, images, total - images);
    }

    public MediaContent Open(string path)
    {
        var key = KeyOf(path);
        var extension = Path.GetExtension(key ?? "").ToLowerInvariant();
        if (!KeyShape().IsMatch(key ?? "") || !Types.TryGetValue(extension, out var contentType)
            || storage.OpenRead(key!) is not { } stream)
        {
            throw DomainException.NotFound("Media", key ?? "");
        }
        return new MediaContent(stream, contentType);
    }

    public async Task<LessonMediaDto> AttachAsync(long lessonId, AttachLessonMediaRequest request,
        CancellationToken cancellationToken)
    {
        await EnsureLessonAsync(lessonId, cancellationToken);
        var url = request.Url?.Trim() ?? "";
        var key = url.StartsWith(UrlPrefix, StringComparison.Ordinal) ? KeyOf(url[UrlPrefix.Length..]) : "";
        var extension = Path.GetExtension(key).ToLowerInvariant();
        if (!KeyShape().IsMatch(key) || !Types.TryGetValue(extension, out var contentType))
        {
            throw DomainException.Validation("Attach a file uploaded through POST /api/v1/courses/lessons/media.",
                new ErrorDetail("url", "is not a lesson file of this server"));
        }
        long size;
        await using (var file = storage.OpenRead(key))
        {
            if (file is null) throw DomainException.Validation("The file is not on the server.", new ErrorDetail("url", "not found"));
            size = file.CanSeek ? file.Length : 0;
        }

        var existing = await db.LessonMedia.Where(m => m.LessonId == lessonId).ToListAsync(cancellationToken);
        if (existing.Count >= LessonMedia.MaxPerLesson)
        {
            throw DomainException.RuleViolation("MEDIA-01", $"A lesson holds at most {LessonMedia.MaxPerLesson} files.");
        }

        url = PublicUrl(key);
        var media = LessonMedia.Create(lessonId, url, request.FileName?.Trim() is { Length: > 0 } n ? n : Path.GetFileName(key),
            contentType, size, request.Caption, null,
            request.SortOrder ?? (existing.Count == 0 ? 0 : existing.Max(m => m.SortOrder) + 1),
            currentUser.UserId, clock.GetUtcNow());
        db.LessonMedia.Add(media);
        db.Audit(AuditEntities.Lesson, () => lessonId, "ATTACH_MEDIA", new { url, media.Caption });
        await db.SaveChangesAsync(cancellationToken);
        return CourseRenderer.ToDto(media);
    }

    public async Task<LessonMediaDto> EditAsync(long mediaId, EditLessonMediaRequest request,
        CancellationToken cancellationToken)
    {
        var media = await db.LessonMedia.SingleOrDefaultAsync(m => m.Id == mediaId, cancellationToken)
                    ?? throw DomainException.NotFound("LessonMedia", mediaId);
        await EnsureLessonAsync(media.LessonId, cancellationToken);
        media.Edit(request.Caption, request.SortOrder ?? media.SortOrder);
        db.Audit(AuditEntities.Lesson, () => media.LessonId, "EDIT_MEDIA", new { mediaId, media.Caption, media.SortOrder });
        await db.SaveChangesAsync(cancellationToken);
        return CourseRenderer.ToDto(media);
    }

    /// <summary>Takes the file off the lesson. The stored file is kept: other lessons may show it.</summary>
    public async Task DetachAsync(long mediaId, CancellationToken cancellationToken)
    {
        var media = await db.LessonMedia.SingleOrDefaultAsync(m => m.Id == mediaId, cancellationToken)
                    ?? throw DomainException.NotFound("LessonMedia", mediaId);
        await EnsureLessonAsync(media.LessonId, cancellationToken);
        db.LessonMedia.Remove(media);
        db.Audit(AuditEntities.Lesson, () => media.LessonId, "DETACH_MEDIA", new { mediaId, media.Url });
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task EnsureLessonAsync(long lessonId, CancellationToken cancellationToken)
    {
        var exists = await db.Courses.AnyAsync(c => c.Modules.Any(m => m.Lessons.Any(l => l.Id == lessonId)),
            cancellationToken);
        if (!exists) throw DomainException.NotFound("Lesson", lessonId);
    }

    // Keys the storage produced: yyyy/MM/<guid>.<extension>
    [GeneratedRegex(@"^\d{4}/\d{2}/[0-9a-f]{32}\.(jpg|jpeg|png|webp|gif|pdf)$")]
    private static partial Regex KeyShape();

    [GeneratedRegex(@"^(\d{4}/\d{2}/[0-9a-f]{32})/(jpg|jpeg|png|webp|gif|pdf)$")]
    private static partial Regex PathShape();
}
