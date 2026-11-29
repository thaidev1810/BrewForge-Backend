using System.Text.Json;
using System.Text.RegularExpressions;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Courses;
using BrewForge.Domain.Courses;
using BrewForge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BrewForge.Infrastructure.Media;

public sealed class PheLaMediaOptions
{
    public const string Section = "PheLaMedia";

    /// <summary>Folder holding manifest.json, pages/ and images/ extracted from the Phê La recipe book.</summary>
    public string Folder { get; set; } = "PheLaMedia";

    public bool ImportOnStartup { get; set; } = true;
}

/// <summary>
/// Puts the pictures of the Phê La recipe book ("Bộ công thức Phê La Update 13/07/2026") onto the lessons
/// of the Phê La courses, once. A lesson gets the pages it cites ("Trang 84-93"); a drink course gets the
/// pages of its recipe card. Lessons that already have files are left as they are, and the import never
/// runs a second time, so files a trainer removes stay removed.
/// </summary>
public sealed partial class PheLaMediaImporter(
    BrewForgeDbContext db,
    IPracticalVideoStorage storage,
    IOptions<PheLaMediaOptions> options,
    TimeProvider clock,
    ILogger<PheLaMediaImporter> logger)
{
    public const string MarkerKey = "media.phela_import";
    private const int MaxPerLesson = 12;

    /// <summary>The recipe-card pages of each Phê La drink course, by the code at the end of its title.</summary>
    private static readonly Dictionary<string, int[]> CoursePages = new(StringComparer.Ordinal)
    {
        ["PL01"] = [13], ["PL02"] = [14, 15, 16, 11, 12], ["PL03"] = [21], ["PL04"] = [22, 23],
        ["PL05"] = [24], ["PL06"] = [25], ["PL07"] = [26, 27], ["PL08"] = [28], ["PL09"] = [29, 30],
        ["PL10"] = [31, 32], ["PL11"] = [33, 34, 38], ["PL12"] = [39, 40, 41],
    };

    private sealed record PageEntry(int Page, string Title, string PageImage, List<string> Images);

    public async Task<int> ImportAsync(CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var folder = Path.IsPathRooted(settings.Folder) ? settings.Folder : Path.Combine(AppContext.BaseDirectory, settings.Folder);
        var manifestPath = Path.Combine(folder, "manifest.json");
        if (!settings.ImportOnStartup || !File.Exists(manifestPath)) return 0;

        var done = await db.SystemSettings.AsNoTracking().AnyAsync(s => s.SettingKey == MarkerKey, cancellationToken);
        if (done) return 0;

        var pages = JsonSerializer.Deserialize<List<PageEntry>>(await File.ReadAllTextAsync(manifestPath, cancellationToken),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.ToDictionary(p => p.Page);

        // Phê La courses, and any other course whose lessons cite pages of the book.
        var courses = (await db.Courses.Include(c => c.Modules).ThenInclude(m => m.Lessons).ToListAsync(cancellationToken))
            .Where(c => c.Title.Contains("Phê La", StringComparison.Ordinal) || CourseCode().IsMatch(c.Title)
                || c.Modules.SelectMany(m => m.Lessons).Any(l => CitedPages($"{l.Title} {l.Content}").Count > 0))
            .ToList();
        var lessonIds = courses.SelectMany(c => c.Modules).SelectMany(m => m.Lessons).Select(l => l.Id).ToList();
        var withMedia = (await db.LessonMedia.Where(m => lessonIds.Contains(m.LessonId)).Select(m => m.LessonId)
            .Distinct().ToListAsync(cancellationToken)).ToHashSet();

        var stored = new Dictionary<string, (string Url, long Size)>(StringComparer.Ordinal);
        async Task<(string Url, long Size)?> StoreAsync(string relative)
        {
            if (stored.TryGetValue(relative, out var hit)) return hit;
            var path = Path.Combine(folder, relative);
            if (!File.Exists(path)) return null;
            await using var file = File.OpenRead(path);
            var saved = await storage.SaveAsync(file, Path.GetExtension(path).ToLowerInvariant(), LessonMediaService.MaxBytes,
                cancellationToken);
            if (saved is null) return null;
            return stored[relative] = (LessonMediaService.UrlPrefix + saved.Key, saved.SizeBytes);
        }

        // Every picture of the book goes onto the server, attached or not, so trainers can use any of them.
        foreach (var page in pages.Values)
        {
            await StoreAsync(page.PageImage);
            foreach (var image in page.Images) await StoreAsync(image);
        }

        var now = clock.GetUtcNow();
        var attached = 0;
        foreach (var course in courses)
        {
            var code = CourseCode().Match(course.Title) is { Success: true } m ? m.Groups[1].Value : null;
            var cardPages = code is not null && CoursePages.TryGetValue(code, out var p) ? p : [];
            var first = true;
            foreach (var module in course.OrderedModules())
            {
                foreach (var lesson in module.OrderedLessons())
                {
                    var cited = CitedPages($"{lesson.Title} {lesson.Content}").Where(pages.ContainsKey).ToList();
                    List<(string File, string Caption, int Page)> files = [];
                    if (cited.Count > 0)
                    {
                        files = Files(cited, pages, photosFromFirst: 2);
                    }
                    else if (cardPages.Length > 0 && first)
                    {
                        files = Files([.. cardPages], pages, photosFromFirst: cardPages.Length);
                    }
                    else if (cardPages.Length > 0 && lesson.RecipeStepId is not null)
                    {
                        files = Files([cardPages[0]], pages, photosFromFirst: 0);
                    }
                    first = false;
                    if (files.Count == 0 || withMedia.Contains(lesson.Id)) continue;

                    var order = 0;
                    foreach (var (relative, caption, page) in files.Take(MaxPerLesson))
                    {
                        if (await StoreAsync(relative) is not { } saved) continue;
                        db.LessonMedia.Add(LessonMedia.Create(lesson.Id, saved.Url, Path.GetFileName(relative),
                            "image/jpeg", saved.Size, caption, page, order++, null, now));
                        attached++;
                    }
                }
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO system_setting (setting_key, value) VALUES ({0}, {1}) ON CONFLICT (setting_key) DO NOTHING",
            [MarkerKey, $"{now:yyyy-MM-dd} · {stored.Count} files stored, {attached} attached"], cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(folder, "stored.json"),
            JsonSerializer.Serialize(stored.ToDictionary(s => s.Key, s => s.Value.Url)), cancellationToken);
        logger.LogInformation("Phê La recipe book: {Attached} images attached to lessons ({Files} files stored)",
            attached, stored.Count);
        return attached;
    }

    private static List<(string File, string Caption, int Page)> Files(IReadOnlyList<int> pageNumbers,
        IReadOnlyDictionary<int, PageEntry> pages, int photosFromFirst)
    {
        List<(string, string, int)> files = [];
        foreach (var n in pageNumbers.Distinct())
        {
            var page = pages[n];
            files.Add((page.PageImage, $"Phê La · Trang {n} · {page.Title}", n));
        }
        foreach (var n in pageNumbers.Distinct().Take(photosFromFirst))
        {
            // A photo reused on the next page is attached once, under the first page that shows it.
            files.AddRange(pages[n].Images.Where(image => files.All(f => f.Item1 != image))
                .Select(image => (image, $"Ảnh minh họa · Trang {n}", n)));
        }
        return files;
    }

    /// <summary>Page numbers a text cites: "Trang 2-5", "Trang 33, 38", "Trang 6 &amp; 8".</summary>
    public static IReadOnlyList<int> CitedPages(string text)
    {
        List<int> pages = [];
        foreach (Match match in Citation().Matches(text))
        {
            foreach (Match part in Part().Matches(match.Groups[1].Value))
            {
                var from = int.Parse(part.Groups[1].Value);
                var to = part.Groups[2].Success ? int.Parse(part.Groups[2].Value) : from;
                if (to < from || to - from > 12) to = from;
                for (var n = from; n <= to; n++) if (!pages.Contains(n)) pages.Add(n);
            }
        }
        return pages;
    }

    [GeneratedRegex(@"Trang\s+([0-9][0-9\s,\-–&và]*)")]
    private static partial Regex Citation();

    [GeneratedRegex(@"(\d+)\s*(?:[-–]\s*(\d+))?")]
    private static partial Regex Part();

    [GeneratedRegex(@"\((PL\d{2})\)\s*$")]
    private static partial Regex CourseCode();
}
