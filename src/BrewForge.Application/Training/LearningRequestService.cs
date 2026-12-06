using System.Text.Json;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Notifications;
using BrewForge.Domain.Common;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Notifications;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Training;

public sealed record LearningRequestCreateRequest(string Kind, long? RequirementId, string? Note);
public sealed record LearningRequestDto(long Id, string Kind, long? RequirementId, string? Note, DateTimeOffset CreatedAt);

/// <summary>A learner asks the responsible staff to arrange makeup or an exam. This never books,
/// marks attendance, changes eligibility or issues a certificate. Staff keep their existing permissions.</summary>
public sealed class LearningRequestService(IBrewForgeDbContext db, LearningService learning, TimeProvider clock)
{
    private const string Entity = "LearningRequest";
    private sealed record Payload(string Kind, long? RequirementId, string? Note, DateTimeOffset CycleStartedAt);
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);
    public async Task<IReadOnlyList<LearningRequestDto>> ListAsync(long id, CancellationToken ct)
    {
        var e = await learning.FindAsync(id, true, ct);
        return await ReadAsync(e, ct);
    }
    private async Task<IReadOnlyList<LearningRequestDto>> ReadAsync(Enrollment e, CancellationToken ct)
    {
        var rows = await db.AuditLogs.AsNoTracking().Where(a => a.EntityType == Entity && a.EntityId == e.Id && a.CreatedAt >= e.EnrolledAt).OrderBy(a => a.Id).ToListAsync(ct);
        return rows.Select(a => new { Audit = a, Data = JsonSerializer.Deserialize<Payload>(a.PayloadJson!, Format)! })
            .Where(x => x.Data.CycleStartedAt == e.EnrolledAt)
            .Select(x => new LearningRequestDto(x.Audit.Id, x.Data.Kind, x.Data.RequirementId, x.Data.Note, x.Audit.CreatedAt)).ToList();
    }
    public Task<bool> SendAsync(long id, LearningRequestCreateRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        await db.AdvisoryLockAsync($"learning-request:{id}", ct);
        var e = await learning.FindAsync(id, true, ct);
        if (r.Kind is not ("MAKEUP" or "PRACTICAL") || r.Note?.Length > 500)
            throw DomainException.Validation("Chọn yêu cầu hợp lệ, ghi chú tối đa 500 ký tự.");
        if (e.State is EnrollmentState.Closed or EnrollmentState.Locked or EnrollmentState.Passed)
            throw DomainException.RuleViolation("LEARNING_REQUEST", "Lượt học đã đóng, khóa hoặc hoàn tất; liên hệ quản lý đào tạo.");
        var gate = await WorkshopGate.ReadAsync(db, e, ct);
        var person = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == e.UserId, ct);
        List<long> recipients;
        string title, message;
        if (r.Kind == "PRACTICAL")
        {
            if (r.RequirementId is not null) throw DomainException.Validation("Yêu cầu thi không chọn workshop học bù.");
            await WorkshopGate.EnsureAsync(db, e, ct);
            if (e.State != EnrollmentState.Eligible || !e.HasPassedQuiz)
                throw DomainException.RuleViolation("LEARNING_REQUEST", "Hoàn tất lý thuyết và đạt quiz trước khi đăng ký thi.");
            if (await db.PracticalSchedules.AnyAsync(s => s.EnrollmentId == id && s.Status == ScheduleStatus.Scheduled, ct))
                throw DomainException.RuleViolation("LEARNING_REQUEST", "Bạn đã có lịch thi; xem thời gian và địa điểm bên dưới.");
            recipients = await db.Users.IgnoreQueryFilters().Where(u => u.Status == UserStatus.Active && u.Role.RoleName == RoleName.Trainer && (u.BranchId == null || u.BranchId == person.BranchId)).Select(u => u.Id).ToListAsync(ct);
            title = "Học viên đề nghị đăng ký thi thực hành";
            message = $"{person.FullName} đã đủ điều kiện workshop/quiz, đề nghị giảng viên sắp lịch thi cho lượt {id}.";
        }
        else
        {
            var item = gate.Items.SingleOrDefault(i => i.RequirementId == r.RequirementId);
            if (item is null || item.Met) throw DomainException.RuleViolation("LEARNING_REQUEST", "Chỉ đề nghị học bù workshop còn thiếu của lượt học này.");
            recipients = await db.Users.IgnoreQueryFilters().Where(u => u.Status == UserStatus.Active && u.Role.RoleName == RoleName.BranchManager && u.BranchId == person.BranchId).Select(u => u.Id).ToListAsync(ct);
            title = "Học viên đề nghị xếp workshop học bù";
            message = $"{person.FullName}, lượt {id}: {item.Name}. {item.Message}";
        }
        if (recipients.Count == 0) throw DomainException.RuleViolation("LEARNING_REQUEST", "Chưa có người phụ trách hoạt động; liên hệ quản lý đào tạo.");
        if ((await ReadAsync(e, ct)).Any(x => x.Kind == r.Kind && x.RequirementId == r.RequirementId)) return true;
        var note = string.IsNullOrWhiteSpace(r.Note) ? null : r.Note.Trim();
        db.Audit(Entity, () => id, r.Kind, new Payload(r.Kind, r.RequirementId, note, e.EnrolledAt));
        foreach (var recipient in recipients)
            db.Notify(recipient, title, message + (note is null ? "" : " " + note), clock.GetUtcNow(),
                about: (r.Kind == "PRACTICAL" ? NotificationReference.PracticalRequest : NotificationReference.WorkshopCourse,
                    () => r.Kind == "PRACTICAL" ? id : e.CourseId));
        await db.SaveChangesAsync(ct);
        return true;
    }, ct);
}
