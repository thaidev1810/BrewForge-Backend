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

    public async Task<QuizQuestionDto> UpdateQuestionAsync(long questionId, QuizQuestionRequest request,
        CancellationToken cancellationToken)
    {
        var (course, question) = await FindQuestionAsync(questionId, cancellationToken);

        var updated = course.UpdateQuizQuestion(question, request.CourseModuleId, request.QuestionText,
            request.Options is null ? null : [.. request.Options.Select(o => new QuizOption(o.Key ?? "", o.Text ?? ""))],
            request.CorrectOption);

        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.UpdateQuestion,
            new { questionId, updated.CourseModuleId, updated.QuestionText });
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(course, updated);
    }

    public async Task DeleteQuestionAsync(long questionId, CancellationToken cancellationToken)
    {
        var (course, question) = await FindQuestionAsync(questionId, cancellationToken);

        course.RemoveQuizQuestion(question);

        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.DeleteQuestion,
            new { questionId, question.QuestionText });
        await db.SaveChangesAsync(cancellationToken);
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

    public async Task<CourseDetailDto> ArchiveAsync(long courseId, CancellationToken cancellationToken)
    {
        var course = await FindAsync(courseId, cancellationToken);
        course.Archive();
        db.Audit(AuditEntities.Course, () => course.Id, AuditActions.Archive, new { course.Title });
        await db.SaveChangesAsync(cancellationToken);
        return await renderer.RenderAsync(course, cancellationToken);
    }

    /// <summary>
    /// Automatically populates authored modules, technique gate coaching prose,
    /// practical checklist, and a 7-module quiz in DRAFT so trainers can author
    /// complete courses rapidly with BrewForge AI Co-Pilot.
    /// </summary>
    public async Task<CourseDetailDto> AiPopulateAsync(long courseId, CancellationToken cancellationToken)
    {
        var course = await FindAsync(courseId, cancellationToken);
        course.EnsureEditable();
        var source = await renderer.LoadSourceAsync(course.RecipeVersionId, cancellationToken);

        // 1. Ensure practical checklist is populated when bound to a recipe version
        if (source is not null && course.PracticalChecklist().Count == 0)
        {
            var steps = source.Version.OrderedSteps();
            var gateSteps = steps.Where(s => !string.IsNullOrWhiteSpace(s.TechniqueGate)).Select(s => s.Id).ToList();
            if (gateSteps.Count == 0 && steps.Count > 0)
            {
                gateSteps = [.. steps.Select(s => s.Id)];
            }
            if (gateSteps.Count > 0)
            {
                course.SetPracticalChecklist(gateSteps, source.Version);
            }
        }

        var recipeTitle = source is not null ? $"{source.Recipe.RecipeCode} · {source.Recipe.Name}" : course.Title;
        var stepsMap = source?.Version.Steps.ToDictionary(s => s.Id);

        // 2. Populate all non-generated modules (TECHNIQUE, COMMON_MISTAKES, EXCEPTION_HANDLING, or all for non-recipe courses)
        foreach (var module in course.OrderedModules())
        {
            if (module.Source == ModuleSource.Generated) continue;

            if (module.ModuleType == ModuleType.Technique)
            {
                foreach (var lesson in module.OrderedLessons())
                {
                    if (!lesson.HasContent)
                    {
                        if (lesson.RecipeStepId is { } sid && stepsMap is not null && stepsMap.TryGetValue(sid, out var step))
                        {
                            var prose = $"Trọng tâm thao tác bước {step.StepOrder} ({step.ActionText}): " +
                                        $"{(string.IsNullOrWhiteSpace(step.TechniqueGate) ? "Tuân thủ đúng thứ tự, vệ sinh bề mặt và thao tác gọn gàng" : step.TechniqueGate)}. " +
                                        $"Thời gian chuẩn: {step.DurationSeconds ?? 30} giây. Giảng viên quan sát góc rót, nhịp tay và kiểm tra cảm quan trước khi chuyển bước.";
                            course.UpdateLesson(module, lesson, null, prose, null);
                        }
                        else
                        {
                            course.UpdateLesson(module, lesson, lesson.Title,
                                $"Thực hành chuẩn thao tác {lesson.Title} cho {recipeTitle}. Đảm bảo đúng nhiệt độ, định lượng và vệ sinh dụng cụ.", null);
                        }
                    }
                }

                if (module.Lessons.Count == 0)
                {
                    course.AddLesson(module, $"Kỹ thuật cốt lõi - {recipeTitle}",
                        "Hướng dẫn chi tiết tư thế đứng quầy, thứ tự chuẩn bị dụng cụ, nhịp thao tác chuẩn và điểm kiểm soát kỹ thuật (Technique Gate) khi phục vụ.", null);
                }

                if (module.DurationMinutes is null or <= 0)
                {
                    course.SetModuleDuration(module, 25);
                }
                else
                {
                    module.ConfirmReviewed();
                }
                continue;
            }

            if (module.Lessons.Count == 0)
            {
                foreach (var (lessonTitle, lessonBody) in BuildAiLessonsForModule(module.ModuleType, recipeTitle, source))
                {
                    course.AddLesson(module, lessonTitle, lessonBody, null);
                }
            }

            if (module.DurationMinutes is null or <= 0)
            {
                course.SetModuleDuration(module, module.ModuleType switch
                {
                    ModuleType.CommonMistakes => 20,
                    ModuleType.ExceptionHandling => 20,
                    _ => 15,
                });
            }
            else
            {
                module.ConfirmReviewed();
            }
        }

        // 3. Ensure at least one question per module in the course quiz (BR-35)
        var modulesWithQuestions = course.Quiz.Questions.Select(q => q.CourseModuleId).ToHashSet();
        foreach (var module in course.OrderedModules())
        {
            if (modulesWithQuestions.Contains(module.Id)) continue;
            var (qText, opts, correct) = BuildAiQuestionForModule(module.ModuleType, recipeTitle, source);
            course.AddQuizQuestion(module.Id, qText, opts, correct);
        }

        db.Audit(AuditEntities.Course, () => course.Id, "AI_POPULATE",
            new { course.Title, modules = course.Modules.Count, questions = course.Quiz.QuestionCount });
        await db.SaveChangesAsync(cancellationToken);
        return await renderer.RenderAsync(course, cancellationToken);
    }

    private static IReadOnlyList<(string Title, string Body)> BuildAiLessonsForModule(ModuleType type, string title,
        CourseRenderer.Source? source)
    {
        var ingNames = source is null
            ? "nguyên liệu chuẩn của quầy"
            : string.Join(", ", source.Version.Steps
                .SelectMany(s => s.Ingredients)
                .Select(i => source.Ingredients.GetValueOrDefault(i.IngredientId)?.Name)
                .Where(n => n is not null)
                .Distinct());
        var equipNames = source is null
            ? "thiết bị pha chế tiêu chuẩn"
            : string.Join(", ", source.Version.Steps
                .Select(s => s.EquipmentClass)
                .Where(e => e is not null)
                .Distinct());
        if (string.IsNullOrWhiteSpace(equipNames)) equipNames = "dụng cụ pha chế thủ công";

        return type switch
        {
            ModuleType.CommonMistakes =>
            [
                ($"Lỗi định lượng & nhiệt độ thường gặp ({title})",
                 $"1. Sai lệch định lượng khi sử dụng {equipNames}: luôn cân/đong đúng ngưỡng chuẩn của nhà sản xuất để giữ cân bằng vị.\n" +
                 $"2. Dùng sai nhiệt độ nước hoặc đánh sữa quá 68°C làm cháy đạm, mất vị ngọt tự nhiên.\n" +
                 $"3. Bỏ qua bước tráng dụng cụ khiến nhiệt độ phục vụ giảm nhanh và ảnh hưởng mùi hương của {ingNames}."),
                ($"Nhận diện sai lệch cảm quan & cách phòng ngừa ({title})",
                 $"1. Kiểm tra màu sắc, độ trong/đục, lớp crema hoặc bọt trước khi trao ly cho khách.\n" +
                 $"2. Tuyệt đối tuân thủ quy tắc hạn sử dụng sau mở nắp/ủ (BR-11) đối với {ingNames}.\n" +
                 $"3. Ghi nhận nhanh lô nguyên liệu nghi vấn và tách riêng ngay khi phát hiện mùi lạ."),
            ],
            ModuleType.ExceptionHandling =>
            [
                ($"Xử lý sự cố thiết bị & hết nguyên liệu ({title})",
                 $"1. Nếu {equipNames} báo lỗi áp suất hoặc nhiệt độ: dừng phục vụ ngay, chuyển sang máy dự phòng hoặc báo Quản lý chi nhánh.\n" +
                 $"2. Nếu nguyên liệu ngắn hạn ({ingNames}) vừa chạm ngưỡng hết hạn BR-11: hủy bỏ theo phiếu hao hụt và ủ/nấu mẻ mới đúng SOP.\n" +
                 $"3. Không tự ý thay đổi tỷ lệ thay thế nguyên liệu khi chưa có hướng dẫn R&D."),
                ($"Quy trình pha lại & phản hồi khách hàng tại quầy ({title})",
                 $"1. Khi khách phản hồi vị nhạt, quá ngọt hoặc nguội: lắng nghe lịch sự, xin phép thu hồi ly cũ để kiểm tra nguyên nhân.\n" +
                 $"2. Pha mới hoàn toàn theo đúng công thức chuẩn trong thời gian ưu tiên (< 3 phút).\n" +
                 $"3. Ghi nhận sự cố vào nhật ký ca để cải thiện chất lượng đồng nhất giữa các ca làm việc."),
            ],
            ModuleType.ProductOverview =>
            [
                ($"Tổng quan tiêu chuẩn chất lượng - {title}",
                 $"Giới thiệu mục tiêu đào tạo, đối tượng áp dụng và tiêu chuẩn vận hành đồng nhất trên toàn hệ thống chi nhánh BrewForge."),
            ],
            ModuleType.Ingredients =>
            [
                ($"Kiểm soát nguyên liệu & hạn sử dụng (BR-11)",
                 $"Nguyên tắc FIFO/FEFO, kiểm tra tem nhãn ngày giờ mở nắp/ủ, bảo quản đúng dải nhiệt độ kho mát (2-6°C) và kho khô (18-24°C)."),
            ],
            ModuleType.Equipment =>
            [
                ($"Vận hành an toàn & hiệu chuẩn thiết bị (BR-10)",
                 $"Kiểm tra áp suất, nhiệt độ, dải định lượng Min-Max chuẩn trước khi vào ca và quy trình vệ sinh backflush cuối ngày."),
            ],
            _ =>
            [
                ($"Quy trình thực hành chuẩn - {title}",
                 $"Thực hiện tuần tự từng bước theo bảng kiểm (Checklist) đảm bảo tốc độ phục vụ, vệ sinh an toàn thực phẩm và độ ổn định hương vị."),
            ],
        };
    }

    private static (string Question, IReadOnlyList<QuizOption> Options, string Correct) BuildAiQuestionForModule(
        ModuleType type, string title, CourseRenderer.Source? source)
    {
        var steps = source?.Version.OrderedSteps() ?? [];
        var firstIng = source is not null
            ? steps.SelectMany(s => s.Ingredients)
                .Select(i => source.Ingredients.GetValueOrDefault(i.IngredientId))
                .FirstOrDefault(i => i is not null)
            : null;
        var firstEquip = steps.Select(s => s.EquipmentClass).FirstOrDefault(e => e is not null);

        return type switch
        {
            ModuleType.ProductOverview => (
                $"Mục tiêu cốt lõi của khóa học '{title}' theo tiêu chuẩn BrewForge là gì?",
                [
                    new("A", "Đảm bảo 100% ly đồ uống tại mọi chi nhánh đồng nhất theo phiên bản công thức đã phát hành"),
                    new("B", "Cho phép mỗi Barista tự do sáng tạo định lượng riêng theo sở thích"),
                    new("C", "Bỏ qua quy trình kiểm định để tăng tốc độ ra món tối đa"),
                    new("D", "Chỉ áp dụng công thức chuẩn cho khách hàng mua mang đi"),
                ],
                "A"),
            ModuleType.Ingredients => (
                firstIng is not null
                    ? $"Theo quy tắc kiểm soát hạn sử dụng (BR-11), nguyên liệu '{firstIng.Name}' ({firstIng.IngredientCode}) có thời hạn sử dụng sau khi mở/pha là bao lâu?"
                    : $"Theo quy tắc BR-11 của BrewForge, Barista phải làm gì với nguyên liệu đã hết thời hạn sử dụng sau khi mở/ủ?",
                firstIng is not null
                    ? [
                        new("A", $"Tối đa {firstIng.ShelfLifeHours} giờ kể từ lúc mở/pha; quá hạn phải hủy bỏ"),
                        new("B", "Không giới hạn thời gian nếu vẫn để trong tủ đông"),
                        new("C", "Luôn dùng được trong 7 ngày liên tiếp"),
                        new("D", "Chỉ cần kiểm tra bằng mắt thường trước khi dùng"),
                    ]
                    : [
                        new("A", "Lập tức ngưng sử dụng, hủy bỏ theo quy định và chuẩn bị mẻ mới"),
                        new("B", "Pha loãng với nước sôi để khử khuẩn rồi tiếp tục dùng"),
                        new("C", "Giữ lại đến cuối tuần mới xử lý"),
                        new("D", "Dùng cho các món có đá để giảm mùi"),
                    ],
                "A"),
            ModuleType.Equipment => (
                firstEquip is not null
                    ? $"Khi vận hành thiết bị '{firstEquip}' trong bài '{title}', nguyên tắc BR-10 yêu cầu điều gì?"
                    : $"Quy tắc BR-10 về thiết bị tiêu chuẩn tại quầy pha chế quy định điều gì?",
                [
                    new("A", "Định lượng đưa qua thiết bị phải nằm đúng trong dải Min - Max chuẩn của thiết bị"),
                    new("B", "Có thể nhồi vượt mức Max miễn là máy không báo lỗi"),
                    new("C", "Không cần hiệu chuẩn thiết bị nếu đã vệ sinh cuối ca trước"),
                    new("D", "Tăng gấp đôi nhiệt độ để rút ngắn thời gian chiết xuất"),
                ],
                "A"),
            ModuleType.Sop => (
                steps.Count > 0
                    ? $"Trong quy trình chuẩn của '{title}', bước đầu tiên Barista cần thực hiện là gì?"
                    : $"Khi thực hiện quy trình SOP tại quầy pha chế, yêu cầu nào sau đây là bắt buộc?",
                steps.Count > 0
                    ? [
                        new("A", $"Thực hiện đúng thao tác '{steps[0].ActionText}' theo đúng thứ tự phụ thuộc"),
                        new("B", "Bỏ qua bước chuẩn bị và trộn tất cả nguyên liệu cùng lúc"),
                        new("C", "Thực hiện bước trang trí trước khi chiết xuất cốt trà/cà phê"),
                        new("D", "Không cần bấm giờ chiết xuất nếu quán đang đông khách"),
                    ]
                    : [
                        new("A", "Tuân thủ tuần tự từng bước đã ban hành và không đảo ngược phụ thuộc"),
                        new("B", "Gộp tất cả các bước thành một thao tác duy nhất"),
                        new("C", "Tùy ý thay đổi thời gian ủ nếu thấy cần thiết"),
                        new("D", "Chỉ làm đúng quy trình khi có Kiểm định viên giám sát"),
                    ],
                "A"),
            ModuleType.Technique => (
                $"Trong module Kỹ thuật (Technique) của '{title}', yếu tố 'Technique Gate' dùng để làm gì?",
                [
                    new("A", "Điểm kiểm soát thao tác thủ công quan trọng mà giảng viên phải quan sát xác nhận"),
                    new("B", "Mã giảm giá dành riêng cho khách hàng thân thiết"),
                    new("C", "Tên gọi của phần mềm xuất hóa đơn POS"),
                    new("D", "Kho lưu trữ nguyên liệu dự phòng của chi nhánh"),
                ],
                "A"),
            ModuleType.CommonMistakes => (
                $"Nếu phát hiện ly đồ uống thành phẩm trong '{title}' bị mất cân bằng vị hoặc sai nhiệt độ chuẩn, Barista phải xử lý ra sao?",
                [
                    new("A", "Không phục vụ ly lỗi, kiểm tra lại thao tác/nhiệt độ và pha lại đúng chuẩn"),
                    new("B", "Thêm nhiều đường hoặc đá hơn để che bớt vị gắt"),
                    new("C", "Vẫn phục vụ khách nếu hình thức bên ngoài trông bình thường"),
                    new("D", "Chờ quản lý chi nhánh về mới xử lý vào cuối ngày"),
                ],
                "A"),
            _ => (
                $"Khi thiết bị gặp sự cố hoặc nguyên liệu chính của '{title}' hết hạn giữa ca bán hàng, hành động đúng theo SOP xử lý ngoại lệ là gì?",
                [
                    new("A", "Ngưng sử dụng nguyên liệu/máy lỗi ngay, thông báo quản lý và tuân thủ quy trình thay thế chuẩn"),
                    new("B", "Tự ý đổi sang loại nguyên liệu khác có sẵn trong kho"),
                    new("C", "Tiếp tục dùng nguyên liệu quá hạn thêm 2 giờ để tránh lãng phí"),
                    new("D", "Tắt cảnh báo trên thiết bị và tiếp tục chiết xuất bình thường"),
                ],
                "A"),
        };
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

    private async Task<(Course Course, QuizQuestion Question)> FindQuestionAsync(long questionId,
        CancellationToken cancellationToken)
    {
        var course = await WithContent(db.Courses)
            .SingleOrDefaultAsync(c => c.Quiz.Questions.Any(q => q.Id == questionId), cancellationToken)
            ?? throw DomainException.NotFound("Quiz question", questionId);
        return (course, course.Quiz.Questions.Single(q => q.Id == questionId));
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
