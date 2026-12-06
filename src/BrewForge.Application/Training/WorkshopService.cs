using System.Text.Json;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Notifications;
using BrewForge.Domain.Common;
using BrewForge.Domain.Courses;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Inventory;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;
namespace BrewForge.Application.Training;
public sealed record WorkshopCourseOption(long Id, string Title, CourseState State);
public sealed record WorkshopRequirementRequest(string Name, string Skill, int DurationMinutes, bool Mandatory,
    string PassCriteria, IReadOnlyList<string> CriticalSkills, IReadOnlyList<long>? PreparationModuleIds = null);
public sealed record WorkshopSessionRequest(long RequirementId, long BranchId, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt,
    string TimeZone, string Room, string Address, int Capacity, bool Draft, string? EquipmentClass, long? AssetId);
public sealed record WorkshopSchedulingRequest(long BranchId, string Reason);
public sealed record WorkshopRosterRequest(IReadOnlyList<long> EnrollmentIds);
public sealed record WorkshopAssignRequest(long TrainerId);
public sealed record WorkshopReplyRequest(bool Accept, string Reason);
public sealed record WorkshopMarkRequest(string Attendance, IReadOnlyDictionary<string, bool>? Skills, string Reason);
public sealed record WorkshopUsageRequest(long IngredientId, decimal Quantity, string Reason);
public sealed record WorkshopGateItem(long RequirementId, string Name, bool Met, string Message);
public sealed record WorkshopGateDto(bool Eligible, IReadOnlyList<WorkshopGateItem> Items);
public sealed record WorkshopSessionView(WorkshopSession Session, WorkshopRequirement Requirement,
    string BranchName, string? TrainerName, IReadOnlyList<WorkshopParticipantView> Participants, IReadOnlyList<string> EquipmentWarnings);
public sealed record WorkshopParticipantView(WorkshopParticipant Participant, string FullName, long UserId);

/// <summary>Practice workshops use the existing course and learning cycle. Pending instructor assignment
/// requires a separate schedule from legacy TrainingSession, whose instructor is mandatory at creation.</summary>
public sealed class WorkshopService(IBrewForgeDbContext db, ICurrentUser user, TimeProvider clock)
{
    private DateTimeOffset Now => clock.GetUtcNow();
    private long Me => user.RequireUserId();
    private static void Require(bool value, string message) { if (!value) throw DomainException.RuleViolation("WORKSHOP", message); }
    private void Role(params RoleName[] roles) { if (user.Role is not { } role || !roles.Contains(role)) throw DomainException.Forbidden(); }
    private void Branch(long branch) { if (user.RestrictedToBranchId is { } own && own != branch) throw DomainException.Forbidden(); }
    // A global schedule lock prevents cross-branch trainer/learner conflicts and roster capacity races.
    private Task Lock(CancellationToken ct) => db.AdvisoryLockAsync("workshop-schedule", ct);

    public async Task RequestSchedulingAsync(long courseId, WorkshopSchedulingRequest r, CancellationToken ct)
    {
        Role(RoleName.Trainer);
        var course = await db.Courses.SingleOrDefaultAsync(c => c.Id == courseId, ct) ?? throw DomainException.NotFound("Course", courseId);
        Require(course.CreatedBy == Me && course.CourseType == CourseType.Product, "Chỉ tác giả khóa PRODUCT gửi yêu cầu lập lịch.");
        Require(await db.WorkshopRequirements.AnyAsync(x => x.CourseId == courseId, ct), "Cần khai workshop trước khi chuyển lập lịch.");
        Require(!string.IsNullOrWhiteSpace(r.Reason), "Cần nội dung yêu cầu.");
        var managers = await db.Users.IgnoreQueryFilters().Where(u => u.Role.RoleName == RoleName.BranchManager && u.BranchId == r.BranchId && u.Status == UserStatus.Active).Select(u => u.Id).ToListAsync(ct);
        Require(managers.Count > 0, "Chi nhánh chưa có quản lý đang hoạt động.");
        foreach (var manager in managers) db.Notify(manager, "Cần lập lịch workshop", $"Khóa {course.Title}. {r.Reason}" + (course.State == CourseState.Published ? " Khóa đã công bố." : " Khóa đang soạn; chỉ lưu lịch nháp trước khi công bố."), Now, new { workshopCourseId = courseId, r.BranchId });
        db.Audit("Course", () => courseId, "REQUEST_WORKSHOP_SCHEDULING", r); await db.SaveChangesAsync(ct);
    }
    public async Task<IReadOnlyList<WorkshopCourseOption>> CoursesAsync(CancellationToken ct) => await db.Courses.AsNoTracking()
        .Where(c => c.CourseType == CourseType.Product && db.WorkshopRequirements.Any(r => r.CourseId == c.Id)
            && (c.State == CourseState.Published || c.State == CourseState.Draft && (c.CreatedBy == Me || db.Notifications.Any(n => n.UserId == Me && n.ReferenceType == "WORKSHOP_COURSE" && n.ReferenceId == c.Id))))
        .OrderBy(c => c.Title).Select(c => new WorkshopCourseOption(c.Id, c.Title, c.State)).ToListAsync(ct);
    public async Task<IReadOnlyList<WorkshopRequirement>> RequirementsAsync(long courseId, CancellationToken ct) =>
        await db.WorkshopRequirements.AsNoTracking().Where(x => x.CourseId == courseId).OrderBy(x => x.Id).ToListAsync(ct);
    public Task<WorkshopRequirement> AddRequirementAsync(long courseId, WorkshopRequirementRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        Role(RoleName.Trainer); await Lock(ct);
        var course = await db.Courses.SingleOrDefaultAsync(x => x.Id == courseId, ct) ?? throw DomainException.NotFound("Course", courseId);
        Require(course.CreatedBy == Me && course.State == CourseState.Draft && course.CourseType == CourseType.Product,
            "Chỉ tác giả được khai workshop khi khóa PRODUCT còn nháp.");
        Require(!string.IsNullOrWhiteSpace(r.Name) && r.Name.Length <= 160 && !string.IsNullOrWhiteSpace(r.Skill) && r.Skill.Length <= 300
            && r.DurationMinutes > 0 && r.DurationMinutes <= 1440 && !string.IsNullOrWhiteSpace(r.PassCriteria) && r.PassCriteria.Length <= 1000,
            "Cần tên, kỹ năng, thời lượng và tiêu chí đạt hợp lệ.");
        Require(r.CriticalSkills is { Count: > 0 } && r.CriticalSkills.All(s => !string.IsNullOrWhiteSpace(s) && s.Length <= 160)
            && r.CriticalSkills.Distinct().Count() == r.CriticalSkills.Count, "Cần checklist kỹ năng trọng yếu, không trùng.");
        Require(!await db.WorkshopRequirements.AnyAsync(x => x.CourseId == courseId && x.RecipeVersionId == course.RecipeVersionId && x.Name == r.Name.Trim(), ct), "Tên workshop đã có trong phiên bản khóa này.");
        var prepIds = r.PreparationModuleIds?.Distinct().ToList() ?? [];
        var moduleIds = await db.Courses.Where(c => c.Id == courseId).SelectMany(c => c.Modules).Select(m => m.Id).ToListAsync(ct);
        Require(prepIds.All(moduleIds.Contains), "Học phần chuẩn bị phải thuộc khóa này.");
        var requirement = new WorkshopRequirement { CourseId = courseId, RecipeVersionId = course.RecipeVersionId,
            Name = r.Name.Trim(), Skill = r.Skill.Trim(), DurationMinutes = r.DurationMinutes, Mandatory = r.Mandatory,
            PassCriteria = r.PassCriteria.Trim(), CriticalSkillsJson = JsonSerializer.Serialize(r.CriticalSkills), PreparationModuleIdsJson = JsonSerializer.Serialize(prepIds) };
        db.WorkshopRequirements.Add(requirement); db.Audit("WorkshopRequirement", () => requirement.Id, "CREATE", r);
        await db.SaveChangesAsync(ct); return requirement;
    }, ct);

    public Task<WorkshopSession> CreateAsync(WorkshopSessionRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        Role(RoleName.BranchManager); Branch(r.BranchId); await Lock(ct);
        var requirement = await db.WorkshopRequirements.SingleOrDefaultAsync(x => x.Id == r.RequirementId, ct) ?? throw DomainException.NotFound("Workshop", r.RequirementId);
        var course = await db.Courses.SingleAsync(x => x.Id == requirement.CourseId, ct);
        Require(course.State == CourseState.Published || r.Draft && course.State == CourseState.Draft, "Chỉ xác nhận lịch cho khóa đã công bố; khóa nháp chỉ lưu lịch nháp.");
        var session = new WorkshopSession { RequirementId = requirement.Id, CourseId = course.Id,
            RecipeVersionId = requirement.RecipeVersionId, BranchId = r.BranchId, CreatedBy = Me, Reason = "Lập lịch workshop" };
        Apply(session, r); await ValidateSchedule(session, ct);
        db.WorkshopSessions.Add(session); db.Audit("WorkshopSession", () => session.Id, "CREATE", r);
        await db.SaveChangesAsync(ct);
        if (session.State != "DRAFT") await NotifyManagers(session, "Cần phân công giảng viên", ct); await db.SaveChangesAsync(ct); return session;
    }, ct);
    private void Apply(WorkshopSession s, WorkshopSessionRequest r)
    {
        Require((r.Draft || r.StartsAt is not null && r.EndsAt is not null && r.EndsAt > r.StartsAt) && r.Capacity > 0 && r.Capacity <= 500, "Thời gian/sức chứa không hợp lệ.");
        try { if (r.TimeZone is not ("Asia/Ho_Chi_Minh" or "Asia/Bangkok")) TimeZoneInfo.FindSystemTimeZoneById(r.TimeZone); } catch (TimeZoneNotFoundException) { throw DomainException.Validation("Múi giờ không hợp lệ."); }
        Require(r.TimeZone.Length <= 80 && r.Room.Length <= 160 && r.Address.Length <= 500, "Thông tin địa điểm quá dài.");
        if (!r.Draft) Require(!string.IsNullOrWhiteSpace(r.Room) && !string.IsNullOrWhiteSpace(r.Address), "Cần phòng/quầy và địa chỉ cụ thể.");
        s.StartsAt = r.StartsAt?.ToUniversalTime(); s.EndsAt = r.EndsAt?.ToUniversalTime();
        s.TimeZone = r.TimeZone; s.Room = r.Room; s.Address = r.Address;
        s.Capacity = r.Capacity; s.EquipmentClass = r.EquipmentClass; s.AssetId = r.AssetId; s.UpdatedAt = Now;
        s.State = r.Draft ? "DRAFT" : s.TrainerId is null ? "WAITING_TRAINER" : "AWAITING_ACCEPTANCE";
    }
    public Task<WorkshopSession> RescheduleAsync(long id, WorkshopSessionRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        Role(RoleName.BranchManager, RoleName.TrainingManager); await Lock(ct); var s = await Find(id, ct); Branch(s.BranchId);
        Require(s.State != "CANCELLED" && r.BranchId == s.BranchId && r.RequirementId == s.RequirementId, "Không đổi chi nhánh/nội dung của buổi đã lập.");
        var before = new { s.StartsAt, s.EndsAt, s.Room, s.Address, s.State };
        var courseState = await db.Courses.Where(c => c.Id == s.CourseId).Select(c => c.State).SingleAsync(ct);
        Require(r.Draft || courseState == CourseState.Published, "Khóa chưa công bố, chỉ được lưu lịch nháp.");
        Apply(s, r);
        Require(await db.WorkshopParticipants.CountAsync(x => x.SessionId == id, ct) <= s.Capacity, "Sức chứa mới thấp hơn danh sách học viên.");
        await ValidateSchedule(s, ct);
        if (s.TrainerId is { } trainer) await ValidateTrainer(s, trainer, ct);
        db.Audit("WorkshopSession", () => s.Id, "RESCHEDULE", new { before, after = r });
        if (before.State == "DRAFT" && s.State != "DRAFT") await NotifyManagers(s, "Cần phân công giảng viên", ct);
        await Notify(s, "Workshop đổi lịch; cần giảng viên xác nhận lại", ct); await db.SaveChangesAsync(ct); return s;
    }, ct);
    public Task AddParticipantsAsync(long id, WorkshopRosterRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        Role(RoleName.BranchManager); await Lock(ct); var s = await Find(id, ct); Branch(s.BranchId);
        Require(s.State != "CANCELLED", "Buổi đã hủy.");
        var existing = await db.WorkshopParticipants.Where(x => x.SessionId == id).Select(x => x.EnrollmentId).ToListAsync(ct);
        var added = r.EnrollmentIds.Distinct().Except(existing).ToList();
        Require(existing.Count + added.Count <= s.Capacity, "Không đủ chỗ cho danh sách học viên.");
        foreach (var enrollmentId in added)
        {
            var e = await db.Enrollments.Include(x => x.User).Include(x => x.Modules).SingleOrDefaultAsync(x => x.Id == enrollmentId, ct) ?? throw DomainException.NotFound("Enrollment", enrollmentId);
            Require(e.CourseId == s.CourseId && e.User.BranchId == s.BranchId && e.State is EnrollmentState.Assigned or EnrollmentState.InProgress or EnrollmentState.Eligible,
                "Học viên phải có lượt PRODUCT hiện hành đúng khóa và chi nhánh.");

            var requirement = await db.WorkshopRequirements.SingleAsync(x => x.Id == s.RequirementId, ct);
            var prepIds = JsonSerializer.Deserialize<long[]>(requirement.PreparationModuleIdsJson)!;
            Require(prepIds.All(mid => e.Modules.Any(m => m.CourseModuleId == mid && m.IsComplete)), "Học viên chưa hoàn thành học phần chuẩn bị của workshop.");
            var mandatory = requirement.Mandatory;
            if (mandatory) Require(await db.WorkshopEnrollmentRequirements.AnyAsync(x => x.EnrollmentId == enrollmentId && x.RequirementId == s.RequirementId, ct), "Workshop không thuộc yêu cầu đã chốt của lượt học này.");
            Require(!await LearnerConflict(e.UserId, s, ct), "Học viên bị trùng lịch.");
            db.WorkshopParticipants.Add(new WorkshopParticipant { SessionId = id, EnrollmentId = enrollmentId, CycleStartedAt = e.EnrolledAt });
        }
        db.Audit("WorkshopSession", () => s.Id, "ADD_PARTICIPANTS", r); await db.SaveChangesAsync(ct);
        if (s.State != "DRAFT") await Notify(s, s.State == "CONFIRMED" ? "Bạn được xếp lịch workshop" : "Dự kiến workshop, chờ giảng viên xác nhận", ct); await db.SaveChangesAsync(ct); return true;
    }, ct);
    public Task AssignAsync(long id, WorkshopAssignRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        Role(RoleName.TrainingManager); await Lock(ct); var s = await Find(id, ct);
        Require(s.State is not ("CANCELLED" or "DRAFT"), "Cần hoàn thiện lịch trước khi phân công.");
        await ValidateTrainer(s, r.TrainerId, ct);
        var old = s.TrainerId; s.TrainerId = r.TrainerId; s.State = "AWAITING_ACCEPTANCE"; s.UpdatedAt = Now;
        db.Audit("WorkshopSession", () => id, "ASSIGN", new { old, r.TrainerId });
        if (old is { } prior && prior != r.TrainerId) db.Notify(prior, "Đổi phân công workshop", $"Buổi {s.Id} đã chuyển giảng viên.", Now, new { workshopSessionId = id });
        db.Notify(r.TrainerId, "Mời nhận buổi workshop", $"{s.StartsAt:O} tại {s.Room}, {s.Address}", Now, new { workshopSessionId = id });
        await db.SaveChangesAsync(ct); return true;
    }, ct);
    public Task ReplyAsync(long id, WorkshopReplyRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        Role(RoleName.Trainer); await Lock(ct); var s = await Find(id, ct);
        Require(s.TrainerId == Me && s.State == "AWAITING_ACCEPTANCE", "Buổi không chờ xác nhận của bạn.");
        Require(!string.IsNullOrWhiteSpace(r.Reason), "Cần lý do nhận/từ chối.");
        if (r.Accept) { await ValidateTrainer(s, Me, ct); await ValidateSchedule(s, ct); s.State = "CONFIRMED"; }
        else { s.TrainerId = null; s.State = "WAITING_TRAINER"; }
        s.Reason = r.Reason; s.UpdatedAt = Now; db.Audit("WorkshopSession", () => id, r.Accept ? "ACCEPT" : "DECLINE", r);
        await Notify(s, r.Accept ? "Workshop đã xác nhận lịch" : "Workshop chờ phân công lại, giữ nguyên học viên", ct);
        await NotifyManagers(s, "Cập nhật phân công workshop", ct); await db.SaveChangesAsync(ct); return true;
    }, ct);
    public Task CancelAsync(long id, string reason, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        Role(RoleName.BranchManager, RoleName.TrainingManager); await Lock(ct); var s = await Find(id, ct); Branch(s.BranchId);
        Require(!string.IsNullOrWhiteSpace(reason), "Cần lý do hoãn/hủy."); s.State = "CANCELLED"; s.Reason = reason; s.UpdatedAt = Now;
        db.Audit("WorkshopSession", () => id, "CANCEL", new { reason }); await Notify(s, "Workshop đã hủy; cần xếp buổi bù", ct);
        await db.SaveChangesAsync(ct); return true;
    }, ct);
    public Task MarkAsync(long id, long enrollmentId, WorkshopMarkRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        Role(RoleName.Trainer); await Lock(ct); var s = await Find(id, ct);
        Require(s.State == "CONFIRMED" && s.TrainerId == Me, "Chỉ giảng viên đã nhận buổi được điểm danh/chấm.");
        Require(Now >= s.StartsAt, "Chưa đến giờ workshop.");
        Require(r.Attendance is "PRESENT" or "ABSENT" or "EXCUSED" && !string.IsNullOrWhiteSpace(r.Reason), "Cần điểm danh và lý do chỉnh sửa.");
        var p = await db.WorkshopParticipants.SingleOrDefaultAsync(x => x.SessionId == id && x.EnrollmentId == enrollmentId, ct) ?? throw DomainException.NotFound("Participant", enrollmentId);
        var cycle = await db.Enrollments.IgnoreQueryFilters().Where(e => e.Id == enrollmentId).Select(e => e.EnrolledAt).SingleAsync(ct);
        Require(p.CycleStartedAt == cycle, "Điểm danh thuộc lượt học trước. Cần xếp buổi cho lượt học hiện tại.");
        var requirement = await db.WorkshopRequirements.SingleAsync(x => x.Id == s.RequirementId, ct);
        var skills = JsonSerializer.Deserialize<string[]>(requirement.CriticalSkillsJson)!;
        Require(r.Skills is null || r.Skills.Keys.All(skills.Contains), "Checklist có kỹ năng không thuộc buổi.");
        var before = new { p.Attendance, p.SkillsJson, p.Reason, p.ConfirmedBy };
        p.Attendance = r.Attendance; p.SkillsJson = r.Skills is null ? null : JsonSerializer.Serialize(r.Skills);
        p.Reason = r.Reason; p.ConfirmedBy = Me; p.UpdatedAt = Now;
        db.Audit("WorkshopParticipant", () => p.Id, "MARK", new { before, after = r });
        await db.SaveChangesAsync(ct); return true;
    }, ct);
    public async Task<WorkshopGateDto> GateAsync(long enrollmentId, CancellationToken ct)
    {
        var enrollmentQuery = user.Role == RoleName.Trainer ? db.Enrollments.IgnoreQueryFilters() : db.Enrollments.AsQueryable();
        var e = await enrollmentQuery.Include(x => x.User).SingleOrDefaultAsync(x => x.Id == enrollmentId, ct) ?? throw DomainException.NotFound("Enrollment", enrollmentId);
        if (user.Role == RoleName.Trainee && e.UserId != Me) throw DomainException.Forbidden();
        if (user.Role == RoleName.Trainer && user.RestrictedToBranchId is { } branch && e.User.BranchId != branch)
        {
            var assigned = await (from p in db.WorkshopParticipants join s in db.WorkshopSessions.IgnoreQueryFilters() on p.SessionId equals s.Id
                where p.EnrollmentId == enrollmentId && s.TrainerId == Me select p.Id).AnyAsync(ct);
            if (!assigned) throw DomainException.NotFound("Enrollment", enrollmentId);
        }
        return await WorkshopGate.ReadAsync(db, e, ct);
    }
    private async Task<WorkshopSession> Find(long id, CancellationToken ct) => await db.WorkshopSessions.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw DomainException.NotFound("WorkshopSession", id);
    private async Task ValidateSchedule(WorkshopSession s, CancellationToken ct)
    {
        if (s.State == "DRAFT") return;
        Require(!await db.WorkshopSessions.IgnoreQueryFilters().AnyAsync(x => x.Id != s.Id && x.BranchId == s.BranchId && x.Room == s.Room
            && x.State != "CANCELLED" && x.State != "DRAFT" && x.StartsAt < s.EndsAt && x.EndsAt > s.StartsAt, ct), "Phòng/quầy bị trùng lịch.");
        if (s.AssetId is { } assetId)
            Require(await db.BranchAssets.IgnoreQueryFilters().AnyAsync(a => a.Id == assetId && a.BranchId == s.BranchId && a.Status == "WORKING" && a.EquipmentClass == s.EquipmentClass, ct), "Máy đã chọn không phù hợp hoặc không hoạt động.");
        var users = await (from p in db.WorkshopParticipants join e in db.Enrollments.IgnoreQueryFilters() on p.EnrollmentId equals e.Id where p.SessionId == s.Id select e.UserId).ToListAsync(ct);
        foreach (var learner in users) Require(!await LearnerConflict(learner, s, ct), "Đổi lịch gây trùng học viên.");
    }
    private async Task<bool> LearnerConflict(long userId, WorkshopSession s, CancellationToken ct) => await (
        from p in db.WorkshopParticipants join e in db.Enrollments.IgnoreQueryFilters() on p.EnrollmentId equals e.Id
        join other in db.WorkshopSessions.IgnoreQueryFilters() on p.SessionId equals other.Id
        where e.UserId == userId && other.Id != s.Id && other.State != "CANCELLED" && other.State != "DRAFT"
            && other.StartsAt < s.EndsAt && other.EndsAt > s.StartsAt select p.Id).AnyAsync(ct);
    private async Task ValidateTrainer(WorkshopSession s, long trainerId, CancellationToken ct)
    {
        var trainer = await db.Users.IgnoreQueryFilters().Include(x => x.Role).SingleOrDefaultAsync(x => x.Id == trainerId, ct);
        Require(trainer is not null && trainer.IsActive && trainer.Role.RoleName == RoleName.Trainer, "Người được phân công phải là giảng viên.");
        Require(trainer!.BranchId == s.BranchId || await db.WorkshopTeachingScopes.AnyAsync(x => x.TrainerId == trainerId && x.BranchId == s.BranchId, ct), "Giảng viên chưa được phép dạy tại chi nhánh này.");
        if (s.RecipeVersionId is { } version) Require(await db.Certificates.AnyAsync(x => x.UserId == trainerId && x.RecipeVersionId == version && x.Status == CertificateStatus.Valid, ct), "Giảng viên thiếu chứng chỉ SOP đúng phiên bản.");
        if (s.RecipeVersionId is { } teachingVersion)
            Require((await TrainerQualificationService.TeachingQualifiedAsync(db, teachingVersion, ct)).Contains(trainerId),
                "Giảng viên chưa đạt thẩm định năng lực hướng dẫn cho đúng SOP/phiên bản.");
        Require(!await db.WorkshopSessions.IgnoreQueryFilters().AnyAsync(x => x.Id != s.Id && x.TrainerId == trainerId && x.State != "CANCELLED"
            && x.StartsAt < s.EndsAt && x.EndsAt > s.StartsAt, ct), "Giảng viên bị trùng lịch.");
        Require(!await db.PracticalSchedules.IgnoreQueryFilters().AnyAsync(x => x.TrainerId == trainerId && x.Status == ScheduleStatus.Scheduled && x.ScheduledAt >= s.StartsAt && x.ScheduledAt < s.EndsAt, ct), "Giảng viên trùng lịch thi thực hành.");
        var legacy = await db.TrainingClasses.IgnoreQueryFilters().Where(x => x.State != ClassState.Cancelled && x.State != ClassState.Closed).SelectMany(x => x.Sessions).Where(x => x.TrainerId == trainerId).ToListAsync(ct);
        Require(!legacy.Any(x => { var start = new DateTimeOffset(x.ScheduledDate.ToDateTime(x.StartTime), TimeSpan.FromHours(7)); return start < s.EndsAt && start.AddMinutes(x.DurationMinutes) > s.StartsAt; }), "Giảng viên trùng lịch lớp học.");
    }
    private async Task Notify(WorkshopSession s, string title, CancellationToken ct)
    {
        var ids = await (from p in db.WorkshopParticipants join e in db.Enrollments.IgnoreQueryFilters() on p.EnrollmentId equals e.Id where p.SessionId == s.Id select e.UserId).ToListAsync(ct);
        if (s.TrainerId is { } trainer) ids.Add(trainer);
        ids.Add(s.CreatedBy);
        foreach (var id in ids.Distinct()) db.Notify(id, title, $"Buổi {s.Id}: {s.StartsAt:O}, {s.Room}, {s.Address}. {s.Reason}", Now, new { workshopSessionId = s.Id });
    }
    private async Task NotifyManagers(WorkshopSession s, string title, CancellationToken ct)
    {
        var ids = await db.Users.IgnoreQueryFilters().Where(x => x.Role.RoleName == RoleName.TrainingManager).Select(x => x.Id).ToListAsync(ct);
        foreach (var id in ids) db.Notify(id, title, $"Buổi {s.Id} tại {s.Address}.", Now, new { workshopSessionId = s.Id });
    }
    public Task UsageAsync(long id, WorkshopUsageRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        Role(RoleName.Trainer); await Lock(ct); var s = await Find(id, ct);
        Require(s.State == "CONFIRMED" && s.TrainerId == Me && Now >= s.StartsAt, "Chỉ giảng viên đã nhận buổi được xác nhận lượng thực dùng sau khi bắt đầu.");
        Require(r.Quantity >= 0 && Math.Round(r.Quantity, 3, MidpointRounding.AwayFromZero) == r.Quantity && !string.IsNullOrWhiteSpace(r.Reason), "Cần tổng thực dùng không âm và lý do.");
        await db.AdvisoryLockAsync($"branch-stock:{s.BranchId}", ct);
        await db.AdvisoryLockAsync($"ingredient-unit:{r.IngredientId}", ct);
        var ingredient = await db.Ingredients.SingleOrDefaultAsync(x => x.Id == r.IngredientId, ct) ?? throw DomainException.NotFound("Ingredient", r.IngredientId);
        var usage = await db.WorkshopUsages.SingleOrDefaultAsync(x => x.SessionId == id && x.IngredientId == r.IngredientId, ct);
        var previous = usage?.Quantity ?? 0;
        if (previous == r.Quantity) return true;
        if (usage is null) { usage = new WorkshopUsage { SessionId = id, IngredientId = r.IngredientId }; db.WorkshopUsages.Add(usage); }
        var amount = r.Quantity - previous;
        var reference = $"workshop:{id};ingredient:{r.IngredientId}";
        var today = BrewForge.Domain.Launch.TradingCalendar.DateOf(Now);
        void Add(long? lotId, decimal quantity, string reason, long? reverses = null) => db.StockEntries.Add(new StockEntry {
            BranchId = s.BranchId, IngredientId = r.IngredientId, LotId = lotId, Quantity = quantity, Reason = reason,
            Reference = reference, ReversesId = reverses, RecordedBy = Me, CreatedAt = Now, BusinessDate = today });
        if (amount > 0)
        {
            var lots = await db.StockLots.IgnoreQueryFilters().Where(x => x.BranchId == s.BranchId && x.IngredientId == r.IngredientId && x.Location == "COUNTER"
                && x.ExpiresOn >= today && x.ReceivedOn <= today && x.Quantity > 0).OrderBy(x => x.ExpiresOn).ThenBy(x => x.Id).ToListAsync(ct);
            foreach (var lot in lots) { var take = Math.Min(amount, lot.Quantity); lot.Quantity -= take; lot.UpdatedAt = Now;
                Add(lot.Id, -take, "WORKSHOP_ACTUAL"); amount -= take; if (amount == 0) break; }
            if (amount > 0) Add(null, -amount, "WORKSHOP_UNRECONCILED");
        }
        else
        {
            amount = -amount;
            var entries = await db.StockEntries.IgnoreQueryFilters().Where(x => x.BranchId == s.BranchId && x.Reference == reference).OrderByDescending(x => x.Id).ToListAsync(ct);
            foreach (var original in entries.Where(x => x.Quantity < 0))
            {
                var remaining = -original.Quantity - entries.Where(x => x.ReversesId == original.Id).Sum(x => x.Quantity);
                var take = Math.Min(amount, remaining); if (take <= 0) continue;
                if (original.LotId is { } lotId) { var lot = await db.StockLots.IgnoreQueryFilters().SingleAsync(x => x.Id == lotId && x.BranchId == s.BranchId, ct); lot.Quantity += take; lot.UpdatedAt = Now; }
                Add(original.LotId, take, "WORKSHOP_REVERSAL", original.Id); amount -= take; if (amount == 0) break;
            }
        }
        usage.Quantity = r.Quantity; db.Audit("WorkshopUsage", () => usage.Id, "CONFIRM_ACTUAL", new { previous, r.Quantity, r.Reason });
        await db.SaveChangesAsync(ct); return true;
    }, ct);
    public Task ScopeAsync(long trainerId, long branchId, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        Role(RoleName.TrainingManager); await Lock(ct);
        if (!await db.WorkshopTeachingScopes.AnyAsync(x => x.TrainerId == trainerId && x.BranchId == branchId, ct))
        { db.WorkshopTeachingScopes.Add(new WorkshopTeachingScope { TrainerId = trainerId, BranchId = branchId, ConfirmedBy = Me }); db.Audit("WorkshopTeachingScope", () => trainerId, "GRANT", new { branchId }); await db.SaveChangesAsync(ct); }
        return true;
    }, ct);
    public async Task<IReadOnlyList<WorkshopSessionView>> ListAsync(CancellationToken ct)
    {
        var sessions = await db.WorkshopSessions.AsNoTracking().OrderBy(x => x.StartsAt).ToListAsync(ct);
        var requirements = await db.WorkshopRequirements.AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        var participants = await db.WorkshopParticipants.AsNoTracking().ToListAsync(ct);
        var enrollments = await db.Enrollments.IgnoreQueryFilters().AsNoTracking().Include(x => x.User).ToDictionaryAsync(x => x.Id, ct);
        var branches = await db.Branches.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        var users = await db.Users.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        var assets = await db.BranchAssets.IgnoreQueryFilters().AsNoTracking().ToListAsync(ct);
        if (user.Role == RoleName.Trainee) sessions = sessions.Where(s => participants.Any(p => p.SessionId == s.Id && enrollments[p.EnrollmentId].UserId == Me)).ToList();
        if (user.Role == RoleName.Trainer) sessions = sessions.Where(s => s.TrainerId == Me).ToList();
        return sessions.Select(s => new WorkshopSessionView(s, requirements[s.RequirementId], branches[s.BranchId].Name,
            s.TrainerId is { } t ? users[t].FullName : null,
            participants.Where(p => p.SessionId == s.Id && (user.Role != RoleName.Trainee || enrollments[p.EnrollmentId].UserId == Me))
                .Select(p => new WorkshopParticipantView(p, enrollments[p.EnrollmentId].User.FullName, enrollments[p.EnrollmentId].UserId)).ToList(),
            s.EquipmentClass is null ? [] : assets.Any(a => a.BranchId == s.BranchId && a.Status == "WORKING" && a.EquipmentClass == s.EquipmentClass && (s.AssetId == null || a.Id == s.AssetId)) ? []
                : new[] { "Thiết bị buổi học không hoạt động. Chọn máy phù hợp, đổi phòng hoặc đổi lịch; giữ nguyên danh sách." })).ToList();
    }
}

public static class WorkshopGate
{
    public static async Task<WorkshopGateDto> ReadAsync(IBrewForgeDbContext db, Enrollment enrollment, CancellationToken ct)
    {
        if (await TrainerQualificationService.ReplacesWorkshopAsync(db, enrollment, ct))
            return new(true, [new(0, "Thẩm định giảng viên", true, "Đã tham dự buổi chuyên gia và đạt đánh giá thực hiện trong đợt được duyệt cho đúng SOP và lượt học.")]);
        var requirements = await (from snapshot in db.WorkshopEnrollmentRequirements
            join r in db.WorkshopRequirements on snapshot.RequirementId equals r.Id where snapshot.EnrollmentId == enrollment.Id select r).AsNoTracking().ToListAsync(ct);
        var results = await (from p in db.WorkshopParticipants join s in db.WorkshopSessions.IgnoreQueryFilters() on p.SessionId equals s.Id
            where p.EnrollmentId == enrollment.Id && p.CycleStartedAt == enrollment.EnrolledAt && s.CourseId == enrollment.CourseId
            select new { Participant = p, Session = s }).AsNoTracking().ToListAsync(ct);
        var items = new List<WorkshopGateItem>();
        foreach (var r in requirements)
        {
            var valid = results.Where(x => x.Session.RequirementId == r.Id && x.Session.RecipeVersionId == r.RecipeVersionId && x.Session.State == "CONFIRMED").ToList();
            var skills = JsonSerializer.Deserialize<string[]>(r.CriticalSkillsJson)!;
            bool Passed(WorkshopParticipant p) => p.Attendance == "PRESENT" && p.SkillsJson is not null && skills.All(k => JsonSerializer.Deserialize<Dictionary<string, bool>>(p.SkillsJson)!.GetValueOrDefault(k));
            var met = valid.Any(x => Passed(x.Participant));
            string message;
            if (met) message = "Đã tham dự và đạt kỹ năng.";
            else if (valid.Any(x => x.Participant.Attendance == "PRESENT" && x.Participant.SkillsJson != null))
            {
                var marks = valid.Where(x => x.Participant.Attendance == "PRESENT" && x.Participant.SkillsJson != null).Select(x => JsonSerializer.Deserialize<Dictionary<string, bool>>(x.Participant.SkillsJson!)!).ToList();
                message = "Cần luyện lại: " + string.Join(", ", skills.Where(k => !marks.Any(m => m.GetValueOrDefault(k))));
            }
            else if (valid.Any(x => x.Participant.Attendance is "ABSENT" or "EXCUSED")) message = "Cần học bù: " + r.Name;
            else if (results.Any(x => x.Session.RequirementId == r.Id && x.Session.State == "CANCELLED")) message = "Buổi bị hủy, cần xếp buổi bù; không tính vắng.";
            else message = "Chờ giảng viên xác nhận: " + r.Name;
            items.Add(new(r.Id, r.Name, met, message));
        }
        return new(items.All(x => x.Met), items);
    }
    public static async Task EnsureAsync(IBrewForgeDbContext db, Enrollment enrollment, CancellationToken ct)
    {
        var gate = await ReadAsync(db, enrollment, ct);
        if (!gate.Eligible) throw DomainException.RuleViolation("WORKSHOP_REQUIRED", string.Join(" ", gate.Items.Where(x => !x.Met).Select(x => x.Message)));
    }
}
