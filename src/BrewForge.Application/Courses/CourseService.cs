using BrewForge.Application.Abstractions;
using BrewForge.Application.Training;
using BrewForge.Application.Common;
using BrewForge.Application.Recipes;
using BrewForge.Domain.Common;
using BrewForge.Domain.Courses;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Recipes;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace BrewForge.Application.Courses;

/// <summary>A trainer as a choice for teaching a session, with whether they may teach this course (BR-34).</summary>
public sealed record TrainerOptionDto(long Id, string FullName, long? BranchId, bool Eligible, string? Reason);

/// <summary>UC-11 to UC-13 and UC-28: course authoring and approval (SCR-13 to SCR-16, SCR-30).</summary>
public sealed class CourseService(IBrewForgeDbContext db, CourseRenderer renderer, ILessonMediaStorage media,
    ICurrentUser currentUser, TimeProvider clock, IImageContentValidator images)
{
    private static readonly SortMap<Course> Sorting = new SortMap<Course>("title", c => c.Id)
        .Add("id", c => c.Id)
        .Add("title", c => c.Title)
        .Add("courseType", c => c.CourseType)
        .Add("state", c => c.State)
        .Add("publishedAt", c => c.PublishedAt);

    private static readonly SortMap<AppUser> TrainerSorting = new SortMap<AppUser>("fullName", u => u.Id)
        .Add("id", u => u.Id)
        .Add("fullName", u => u.FullName)
        .Add("username", u => u.Username);

    // ---------------------------------------------------------------- courses

    public async Task<PagedResult<CourseDto>> ListAsync(PageQuery paging, string? keyword, string? state,
        string? courseType, long? recipeVersionId, CancellationToken cancellationToken)
    {
        var stateFilter = PagingExtensions.ParseFilter<CourseState>(state, "state");
        var typeFilter = PagingExtensions.ParseFilter<CourseType>(courseType, "courseType");

        var query = db.Courses.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var term = keyword.Trim().ToLower();
            query = query.Where(c => c.Title.ToLower().Contains(term));
        }
        if (stateFilter is not null) query = query.Where(c => c.State == stateFilter);
        if (typeFilter is not null) query = query.Where(c => c.CourseType == typeFilter);
        if (recipeVersionId is not null) query = query.Where(c => c.RecipeVersionId == recipeVersionId);

        var page = await query.ToPagedAsync(paging, Sorting, course => course, cancellationToken);
        var versionIds = page.Items.Select(c => c.RecipeVersionId).OfType<long>().Distinct().ToList();
        var versions = await db.RecipeVersions.AsNoTracking()
            .Where(v => versionIds.Contains(v.Id))
            .Join(db.Recipes, v => v.RecipeId, r => r.Id, (v, r) => new { v.Id, v.VersionNo, r.RecipeCode, r.Name, RecipeId = r.Id })
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        return new PagedResult<CourseDto>(
        [
            .. page.Items.Select(course =>
            {
                var bound = course.RecipeVersionId is { } id ? versions.GetValueOrDefault(id) : null;
                return new CourseDto(course.Id, course.RecipeVersionId, course.CourseType, course.Title,
                    course.TotalDurationMin, course.CreatedBy, course.ApprovedBy, course.State, course.PublishedAt,
                    bound?.RecipeId, bound?.RecipeCode, bound?.Name, bound?.VersionNo);
            }),
        ], page.Page, page.Size, page.Total);
    }

    public async Task<CourseDetailDto> GetAsync(long id, CancellationToken cancellationToken) =>
        await renderer.RenderAsync(await FindAsync(id, cancellationToken), cancellationToken);

    /// <summary>
    /// The active trainers, with whether each may teach a session of this course (BR-34): a trainer
    /// must hold a VALID certificate on the recipe version the course is bound to. A course built from
    /// no recipe has no version to be certified on, so every active trainer is eligible. Being a TRAINER
    /// is not enough on its own; the reason says why one is not eligible. Given the branch of the
    /// class, a trainer who belongs to another branch is not eligible either: they could not see it.
    /// </summary>
    public async Task<PagedResult<TrainerOptionDto>> EligibleTrainersAsync(long courseId, PageQuery paging,
        string? keyword, long? branchId, CancellationToken cancellationToken)
    {
        var versionId = await db.Courses.AsNoTracking().Where(c => c.Id == courseId)
            .Select(c => c.RecipeVersionId).FirstOrDefaultAsync(cancellationToken);
        if (!await db.Courses.AnyAsync(c => c.Id == courseId, cancellationToken))
        {
            throw DomainException.NotFound("Course", courseId);
        }

        var query = db.Users.AsNoTracking().Include(u => u.Role)
            .Where(u => u.Role.RoleName == RoleName.Trainer && u.Status == UserStatus.Active);
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var term = keyword.Trim().ToLower();
            query = query.Where(u => u.Username.ToLower().Contains(term) || u.FullName.ToLower().Contains(term));
        }

        // Page over a stable order; eligibility (BR-34) is derived for the page that was drawn.
        var page = await query.ToPagedAsync(paging, TrainerSorting, u => u, cancellationToken);
        var pageIds = page.Items.Select(u => u.Id).ToList();
        var certified = versionId is { } version
            ? (await db.Certificates.AsNoTracking()
                .Where(c => c.Status == CertificateStatus.Valid && c.RecipeVersionId == version && pageIds.Contains(c.UserId))
                .Select(c => c.UserId).ToListAsync(cancellationToken)).ToHashSet()
            : [];

        var teachingQualified = versionId is { } teachingVersion
            ? await TrainerQualificationService.TeachingQualifiedAsync(db, teachingVersion, cancellationToken) : [];
        var items = page.Items.Select(t =>
        {
            var reason = branchId is not null && t.BranchId is { } own && own != branchId ? "belongs to another branch"
                : versionId is not null && certified.Contains(t.Id) && !teachingQualified.Contains(t.Id)
                    ? "not qualified to teach this SOP version"
                : versionId is null || certified.Contains(t.Id) ? null
                : $"not certified on recipe version {versionId}";
            return new TrainerOptionDto(t.Id, t.FullName, t.BranchId, reason is null, reason);
        }).ToList();
        return new PagedResult<TrainerOptionDto>(items, page.Page, page.Size, page.Total);
    }

    public async Task<IReadOnlyList<CourseModuleDto>> GetModulesAsync(long id, CancellationToken cancellationToken)
    {
        var course = await FindAsync(id, cancellationToken);
        return CourseRenderer.RenderModules(course,
            await renderer.LoadSourceAsync(course.RecipeVersionId, cancellationToken));
    }

    /// <summary>UC-11. Creates the course in DRAFT and generates its seven modules (BR-29).</summary>
    public async Task<CourseDetailDto> CreateAsync(CreateCourseRequest request, CancellationToken cancellationToken)
    {
        new FieldErrors().Check(request.CourseType is not null, "courseType", "is required").ThrowIfAny();

        var version = request.RecipeVersionId is { } versionId
            ? await db.RecipeVersions.WithContent().SingleOrDefaultAsync(v => v.Id == versionId, cancellationToken)
              ?? throw DomainException.Validation("The recipe version does not exist.",
                  new ErrorDetail("recipeVersionId", $"recipe version {versionId} does not exist"))
            : null;

        // BR-20 before the duplicate check: a draft version is refused for what it is.
        Course.EnsureUsableAsSource(version);
        // One course of a kind per version: the PRODUCT course, and the RECERTIFICATION course beside it.
        if (request.CourseType is CourseType.Product or CourseType.Recertification && version is not null)
        {
            var existing = await db.Courses.AsNoTracking()
                .Where(c => c.RecipeVersionId == version.Id && c.CourseType == request.CourseType
                            && c.State != CourseState.Archived)
                .Select(c => (long?)c.Id).FirstOrDefaultAsync(cancellationToken);
            if (existing is not null)
            {
                throw DomainException.RuleViolation("BR-18",
                    $"A {request.CourseType.Value.Code()} course already exists for version {version.VersionNo}. Open the existing course instead of creating a duplicate.",
                    "MSG-W04", new ErrorDetail("existingCourseId", existing.Value.ToString()));
            }
        }

        var previous = request.CourseType == CourseType.Recertification && version is not null
            ? await db.FindPreviousVersionAsync(version, cancellationToken)
            : null;
        var course = Course.Create(request.CourseType!.Value, request.Title, version, currentUser.RequireUserId(), previous);

        db.Courses.Add(course);
        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.Create, new
        {
            course.Title, courseType = course.CourseType.Code(), course.RecipeVersionId,
            modules = course.OrderedModules().Select(m => new { type = m.ModuleType.Code(), source = m.Source.Code() }),
        });
        await db.SaveChangesAsync(cancellationToken);
        return await renderer.RenderAsync(course, cancellationToken);
    }

    // ---------------------------------------------------------------- modules and lessons

    /// <summary>Sets the duration of a module. 409 BR-30 on a GENERATED module.</summary>
    public async Task<CourseModuleDto> UpdateModuleAsync(long moduleId, UpdateModuleRequest request,
        CancellationToken cancellationToken)
    {
        var (course, module) = await FindModuleAsync(moduleId, cancellationToken);

        course.SetModuleDuration(module, request.DurationMinutes);

        db.Audit(AuditEntities.CourseModule, () => module.Id, AuditActions.Update,
            new { type = module.ModuleType.Code(), module.DurationMinutes });
        await db.SaveChangesAsync(cancellationToken);
        return await RenderModuleAsync(course, module, cancellationToken);
    }

    /// <summary>Rebuilds a GENERATED module from the bound version. Refuses an AUTHORED one (BR-30).</summary>
    public async Task<CourseModuleDto> RegenerateModuleAsync(long moduleId, CancellationToken cancellationToken)
    {
        var (course, module) = await FindModuleAsync(moduleId, cancellationToken);
        var version = await BoundVersionAsync(course, cancellationToken);
        var previous = course.CourseType == CourseType.Recertification
            ? await db.FindPreviousVersionAsync(version, cancellationToken)
            : null;

        course.RegenerateModule(module, version, previous);


        db.Audit(AuditEntities.CourseModule, () => module.Id, AuditActions.Regenerate,
            new { type = module.ModuleType.Code(), course.RecipeVersionId });
        await db.SaveChangesAsync(cancellationToken);
        return await RenderModuleAsync(course, module, cancellationToken);
    }

    public async Task<IReadOnlyList<LessonDto>> ListLessonsAsync(long moduleId, CancellationToken cancellationToken)
    {
        var (course, module) = await FindModuleAsync(moduleId, cancellationToken);
        return (await RenderModuleAsync(course, module, cancellationToken)).Lessons;
    }

    /// <summary>UC-12. Adds an authored lesson. 409 BR-30 on a GENERATED module.</summary>
    public async Task<LessonDto> AddLessonAsync(long moduleId, LessonRequest request,
        CancellationToken cancellationToken)
    {
        var (course, module) = await FindModuleAsync(moduleId, cancellationToken);

        var lesson = course.AddLesson(module, request.Title, request.Content, request.MediaUrl);

        db.Audit(AuditEntities.Lesson, () => lesson.Id, AuditActions.Create, new { moduleId, lesson.Title });
        await db.SaveChangesAsync(cancellationToken);
        return CourseRenderer.RenderLesson(module, lesson, null);
    }

    public async Task<LessonDto> UpdateLessonAsync(long lessonId, LessonRequest request,
        CancellationToken cancellationToken)
    {
        var (course, module, lesson) = await FindLessonAsync(lessonId, cancellationToken);

        course.UpdateLesson(module, lesson, request.Title, request.Content, request.MediaUrl);

        db.Audit(AuditEntities.Lesson, () => lesson.Id, AuditActions.Update, new { module.Id, lesson.Title });
        await db.SaveChangesAsync(cancellationToken);
        return (await RenderModuleAsync(course, module, cancellationToken)).Lessons.Single(l => l.Id == lessonId);
    }

    public async Task DeleteLessonAsync(long lessonId, CancellationToken cancellationToken)
    {
        var (course, module, lesson) = await FindLessonAsync(lessonId, cancellationToken);
        var pictures = lesson.Media.Select(media => media.StorageKey).ToList();

        course.RemoveLesson(module, lesson);

        db.Audit(AuditEntities.Lesson, () => lessonId, AuditActions.Delete, new { module.Id, lesson.Title });
        await db.SaveChangesAsync(cancellationToken);
        // The rows went with the lesson; the files go once that is certain.
        foreach (var key in pictures) await media.DeleteAsync(key, CancellationToken.None);
    }

    // ---------------------------------------------------------------- pictures of a lesson

    /// <summary>
    /// Adds a picture to a lesson of a draft course. The first bytes of the
    /// file decide what it is, not its name. 409 BR-30 on a GENERATED module,
    /// which is the recipe's and not the trainer's to illustrate.
    /// </summary>
    public async Task<LessonMediaDto> AddLessonMediaAsync(long lessonId, string? fileName, Stream content,
        CancellationToken cancellationToken)
    {
        var (course, module, lesson) = await FindLessonAsync(lessonId, cancellationToken);
        // Refused before a byte is read.
        course.EnsureAcceptsLessonMedia(module, lesson);

        // A picture is small: it is read whole, so that what it is can be told before it is kept.
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > LessonMedia.MaxBytes) LessonMedia.EnsureSize(LessonMedia.MaxBytes + 1);
            buffer.Write(chunk, 0, read);
        }
        LessonMedia.EnsureSize(buffer.Length);
        var (extension, contentType) = LessonMedia.Format(fileName,
            buffer.GetBuffer().AsSpan(0, (int)Math.Min(buffer.Length, LessonMedia.SignatureBytes)));

        buffer.Position = 0;
        images.Validate(buffer, cancellationToken);
        buffer.Position = 0;
        var stored = await media.SaveAsync(buffer, extension, LessonMedia.MaxBytes, cancellationToken)
                     ?? throw DomainException.Validation("The picture is too large.", new ErrorDetail("file", "is too large"));
        try
        {
            var picture = course.AddLessonMedia(module, lesson, currentUser.RequireUserId(),
                Path.GetFileName(fileName!.Trim()), contentType, stored.SizeBytes, stored.Sha256, stored.Key, clock.GetUtcNow());
            db.Audit(AuditEntities.Lesson, () => lesson.Id, AuditActions.AddLessonMedia,
                new { picture.FileName, picture.SizeBytes, picture.Sha256 });
            await db.SaveChangesAsync(cancellationToken);
            return LessonMediaDto.From(picture);
        }
        catch
        {
            // A file nothing refers to is not kept.
            await media.DeleteAsync(stored.Key, CancellationToken.None);
            throw;
        }
    }

    public async Task DeleteLessonMediaAsync(long mediaId, CancellationToken cancellationToken)
    {
        var lessonId = await db.LessonMedia.Where(m => m.Id == mediaId).Select(m => (long?)m.LessonId)
                           .SingleOrDefaultAsync(cancellationToken)
                       ?? throw DomainException.NotFound("Lesson picture", mediaId);
        var (course, module, lesson) = await FindLessonAsync(lessonId, cancellationToken);
        var picture = lesson.Media.Single(m => m.Id == mediaId);

        course.RemoveLessonMedia(module, lesson, picture);

        db.Audit(AuditEntities.Lesson, () => lesson.Id, AuditActions.RemoveLessonMedia, new { picture.FileName });
        await db.SaveChangesAsync(cancellationToken);
        await media.DeleteAsync(picture.StorageKey, CancellationToken.None);
    }

    /// <summary>The picture itself. Course content is not secret within the chain: any signed-in user may see it.</summary>
    public async Task<LessonMediaContent> OpenLessonMediaAsync(long mediaId, CancellationToken cancellationToken)
    {
        var picture = await db.LessonMedia.AsNoTracking().SingleOrDefaultAsync(m => m.Id == mediaId, cancellationToken)
                      ?? throw DomainException.NotFound("Lesson picture", mediaId);
        var content = media.OpenRead(picture.StorageKey) ?? throw DomainException.NotFound("Lesson picture", mediaId);
        return new LessonMediaContent(content, picture.ContentType, picture.FileName);
    }


    // ---------------------------------------------------------------- quiz and checklist

    public async Task<QuizDto> GetQuizAsync(long courseId, CancellationToken cancellationToken) =>
        CourseRenderer.ToDto((await FindAsync(courseId, cancellationToken)).Quiz);

    public async Task<QuizDto> UpdateQuizAsync(long courseId, QuizRequest request, CancellationToken cancellationToken)
    {
        var course = await FindAsync(courseId, cancellationToken);

        course.UpdateQuiz(request.Title, request.PassScore, request.DrawPerModule);

        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.UpdateQuiz,
            new { course.Quiz.Title, course.Quiz.PassScore, course.Quiz.DrawPerModule });
        await db.SaveChangesAsync(cancellationToken);
        return CourseRenderer.ToDto(course.Quiz);
    }

    public async Task<IReadOnlyList<QuizQuestionDto>> ListQuestionsAsync(long courseId,
        CancellationToken cancellationToken)
    {
        var course = await FindAsync(courseId, cancellationToken);
        return [.. course.Quiz.Questions.OrderBy(q => q.Id).Select(question => ToDto(course, question))];
    }

    /// <summary>UC-13. Every question carries the module it tests (BR-35).</summary>
    public async Task<QuizQuestionDto> AddQuestionAsync(long courseId, QuizQuestionRequest request,
        CancellationToken cancellationToken)
    {
        var course = await FindAsync(courseId, cancellationToken);

        var question = course.AddQuizQuestion(request.CourseModuleId, request.QuestionText,
            request.Options is null ? null : [.. request.Options.Select(o => new QuizOption(o.Key ?? "", o.Text ?? ""))],
            request.CorrectOption);

        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.AddQuestion,
            new { question.CourseModuleId, question.QuestionText });
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(course, question);
    }

    public async Task<IReadOnlyList<ChecklistItemDto>> SetPracticalChecklistAsync(long courseId,
        ChecklistRequest request, CancellationToken cancellationToken)
    {
        var course = await FindAsync(courseId, cancellationToken);
        var items = request.Items ?? throw DomainException.Validation("The checklist has no items.",
            new ErrorDetail("items", "is required"));
        new FieldErrors()
            .Check(items.All(item => item.RecipeStepId is not null), "items", "every item must name a recipeStepId")
            .ThrowIfAny();
        var version = await BoundVersionAsync(course, cancellationToken);

        course.SetPracticalChecklist([.. items.Select(item => item.RecipeStepId!.Value)], version);

        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.UpdateChecklist,
            new { steps = items.Select(item => item.RecipeStepId) });
        await db.SaveChangesAsync(cancellationToken);
        return CourseRenderer.RenderChecklist(course,
            await renderer.LoadSourceAsync(course.RecipeVersionId, cancellationToken));
    }

    // ---------------------------------------------------------------- approval

    /// <summary>DRAFT to PENDING_APPROVAL. 409 BR-31 while any module is empty.</summary>
    public async Task<CourseDetailDto> SubmitAsync(long courseId, CancellationToken cancellationToken)
    {
        var course = await FindAsync(courseId, cancellationToken);
        course.Submit();
        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.Submit);
        await db.SaveChangesAsync(cancellationToken);
        return await renderer.RenderAsync(course, cancellationToken);
    }

    /// <summary>UC-28. PENDING_APPROVAL to PUBLISHED.</summary>
    public async Task<CourseDetailDto> ApproveAsync(long courseId, CancellationToken cancellationToken)
    {
        var course = await FindAsync(courseId, cancellationToken);
        course.Approve(currentUser.RequireUserId(), clock.GetUtcNow());
        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.Approve, new { course.Title, course.RecipeVersionId });
        await db.SaveChangesAsync(cancellationToken);
        return await renderer.RenderAsync(course, cancellationToken);
    }

    /// <summary>UC-28. Back to DRAFT. The comment is kept in the audit log, the schema having no column for it.</summary>
    public async Task<CourseDetailDto> ReturnAsync(long courseId, ReturnCourseRequest request,
        CancellationToken cancellationToken)
    {
        var comment = request.Comment?.Trim();
        new FieldErrors().RequiredMax("comment", comment, 1000).ThrowIfAny();

        var course = await FindAsync(courseId, cancellationToken);
        course.Return();
        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.Return, new { comment });
        await db.SaveChangesAsync(cancellationToken);
        return await renderer.RenderAsync(course, cancellationToken);
    }

    public async Task<IReadOnlyList<CourseReturnHistoryDto>> ReturnHistoryAsync(long courseId, CancellationToken cancellationToken)
    {
        var course = await FindAsync(courseId, cancellationToken);
        if (currentUser.Role == RoleName.Trainer && course.CreatedBy != currentUser.RequireUserId())
            throw DomainException.Forbidden("COURSE_RETURN_HISTORY", "Only the course author may read its return history.");
        var entries = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EntityType == AuditEntities.Course && a.EntityId == courseId && a.Action == AuditActions.Return)
            .OrderByDescending(a => a.Id).ToListAsync(cancellationToken);
        return entries.Select(a => new CourseReturnHistoryDto(a.Id, a.UserId, a.CreatedAt, ReadComment(a.PayloadJson))).ToList();

        static string? ReadComment(string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload)) return null;
            try
            {
                using var json = JsonDocument.Parse(payload);
                return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("comment", out var comment) && comment.ValueKind == JsonValueKind.String
                    ? comment.GetString() : null;
            }
            catch (JsonException) { return null; }
        }
    }

    /// <summary>
    /// OUT_OF_DATE to DRAFT on the version now released for the recipe:
    /// generated modules are rebuilt, authored modules are kept (BR-30).
    /// </summary>
    public async Task<CourseDetailDto> RebuildAsync(long courseId, CancellationToken cancellationToken)
    {
        var course = await FindAsync(courseId, cancellationToken);
        var previous = await BoundVersionAsync(course, cancellationToken);
        var current = await db.RecipeVersions.WithContent()
            .SingleOrDefaultAsync(v => v.RecipeId == previous.RecipeId && v.State == VersionState.Released, cancellationToken)
            ?? throw DomainException.RuleViolation("BR-20", "The recipe has no released version to rebuild the course on.");

        course.RebuildOn(current, previous);

        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.Rebuild,
            new { fromVersionId = previous.Id, toVersionId = current.Id });
        await db.SaveChangesAsync(cancellationToken);
        return await renderer.RenderAsync(course, cancellationToken);
    }

    // ---------------------------------------------------------------- loading

    internal static IQueryable<Course> WithContent(IQueryable<Course> courses) =>
        courses
            .Include(course => course.Modules).ThenInclude(module => module.Lessons).ThenInclude(lesson => lesson.Media)
            .Include(course => course.Quiz).ThenInclude(quiz => quiz.Questions);

    internal async Task<Course> FindAsync(long id, CancellationToken cancellationToken) =>
        await WithContent(db.Courses).SingleOrDefaultAsync(course => course.Id == id, cancellationToken)
        ?? throw DomainException.NotFound("Course", id);

    private async Task<(Course Course, CourseModule Module)> FindModuleAsync(long moduleId,
        CancellationToken cancellationToken)
    {
        var course = await WithContent(db.Courses)
            .SingleOrDefaultAsync(c => c.Modules.Any(m => m.Id == moduleId), cancellationToken)
            ?? throw DomainException.NotFound("Course module", moduleId);
        return (course, course.Module(moduleId));
    }

    private async Task<(Course Course, CourseModule Module, Lesson Lesson)> FindLessonAsync(long lessonId,
        CancellationToken cancellationToken)
    {
        var course = await WithContent(db.Courses)
            .SingleOrDefaultAsync(c => c.Modules.Any(m => m.Lessons.Any(l => l.Id == lessonId)), cancellationToken)
            ?? throw DomainException.NotFound("Lesson", lessonId);
        var module = course.Modules.Single(m => m.Lessons.Any(l => l.Id == lessonId));
        return (course, module, module.Lessons.Single(l => l.Id == lessonId));
    }

    private async Task<RecipeVersion> BoundVersionAsync(Course course, CancellationToken cancellationToken) =>
        course.RecipeVersionId is { } versionId
            ? await db.FindVersionAsync(versionId, cancellationToken)
            : throw DomainException.RuleViolation("BR-18", "This course is not bound to a recipe version.");

    private async Task<CourseModuleDto> RenderModuleAsync(Course course, CourseModule module,
        CancellationToken cancellationToken) =>
        CourseRenderer.RenderModule(module, await renderer.LoadSourceAsync(course.RecipeVersionId, cancellationToken));

    private static QuizQuestionDto ToDto(Course course, QuizQuestion question) =>
        new(question.Id, question.CourseModuleId,
            course.Modules.Single(module => module.Id == question.CourseModuleId).ModuleType,
            question.QuestionText, question.Options(), question.CorrectOption);
}
