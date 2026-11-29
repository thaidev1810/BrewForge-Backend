using BrewForge.Domain.Common;

namespace BrewForge.Domain.Courses;

/// <summary>An image or a PDF shown with a lesson. The file is stored and served by the API.</summary>
public sealed class LessonMedia
{
    public const int MaxPerLesson = 30;

    private LessonMedia() { }

    public long Id { get; private set; }
    public long LessonId { get; private set; }
    public string Url { get; private set; } = null!;
    public string FileName { get; private set; } = null!;
    public string ContentType { get; private set; } = null!;
    public long SizeBytes { get; private set; }
    public string? Caption { get; private set; }
    public int? SourcePage { get; private set; }
    public int SortOrder { get; private set; }
    public long? CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public bool IsImage => ContentType.StartsWith("image/", StringComparison.Ordinal);

    public static LessonMedia Create(long lessonId, string url, string fileName, string contentType, long sizeBytes,
        string? caption, int? sourcePage, int sortOrder, long? createdBy, DateTimeOffset now)
    {
        var media = new LessonMedia
        {
            LessonId = lessonId,
            Url = url,
            FileName = fileName.Length > 200 ? fileName[..200] : fileName,
            ContentType = contentType,
            SizeBytes = sizeBytes,
            SourcePage = sourcePage,
            CreatedBy = createdBy,
            CreatedAt = now,
        };
        media.Edit(caption, sortOrder);
        return media;
    }

    public void Edit(string? caption, int sortOrder)
    {
        caption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim();
        new FieldErrors().MaxLength("caption", caption, 300)
            .Check(sortOrder is >= 0 and <= 10_000, "sortOrder", "must be from 0 to 10000")
            .ThrowIfAny();
        Caption = caption;
        SortOrder = sortOrder;
    }
}
