using BrewForge.Api.Auth;
using BrewForge.Application.Training;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Training;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
namespace BrewForge.Api.Controllers;
[ApiController]
[Route("api/v1/workshops")]
public sealed class WorkshopsController(WorkshopService workshops) : ControllerBase
{
    [HttpGet, AuthorizeRoles(RoleName.BranchManager, RoleName.TrainingManager, RoleName.Trainer, RoleName.Trainee)]
    public Task<IReadOnlyList<WorkshopSessionView>> List(CancellationToken ct) => workshops.ListAsync(ct);
    [HttpPost("courses/{courseId:long}/request-scheduling"), Authorize(Policy = Policies.Trainer)]
    public async Task<IActionResult> RequestScheduling(long courseId, WorkshopSchedulingRequest request, CancellationToken ct) { await workshops.RequestSchedulingAsync(courseId, request, ct); return NoContent(); }
    [HttpGet("courses"), AuthorizeRoles(RoleName.BranchManager, RoleName.TrainingManager, RoleName.Trainer)]
    public Task<IReadOnlyList<WorkshopCourseOption>> Courses(CancellationToken ct) => workshops.CoursesAsync(ct);
    [HttpGet("courses/{courseId:long}/requirements"), AuthorizeRoles(RoleName.Trainer, RoleName.BranchManager, RoleName.TrainingManager, RoleName.Trainee)]
    public Task<IReadOnlyList<WorkshopRequirement>> Requirements(long courseId, CancellationToken ct) => workshops.RequirementsAsync(courseId, ct);
    [HttpPost("courses/{courseId:long}/requirements"), Authorize(Policy = Policies.Trainer)]
    public Task<WorkshopRequirement> Requirement(long courseId, WorkshopRequirementRequest request, CancellationToken ct) => workshops.AddRequirementAsync(courseId, request, ct);
    [HttpPost, Authorize(Policy = Policies.BranchManager)]
    public Task<WorkshopSession> Create(WorkshopSessionRequest request, CancellationToken ct) => workshops.CreateAsync(request, ct);
    [HttpPut("{id:long}"), AuthorizeRoles(RoleName.BranchManager, RoleName.TrainingManager)]
    public Task<WorkshopSession> Reschedule(long id, WorkshopSessionRequest request, CancellationToken ct) => workshops.RescheduleAsync(id, request, ct);
    [HttpPost("{id:long}/participants"), Authorize(Policy = Policies.BranchManager)]
    public async Task<IActionResult> Participants(long id, WorkshopRosterRequest request, CancellationToken ct) { await workshops.AddParticipantsAsync(id, request, ct); return NoContent(); }
    [HttpPost("{id:long}/assign"), Authorize(Policy = Policies.TrainingManager)]
    public async Task<IActionResult> Assign(long id, WorkshopAssignRequest request, CancellationToken ct) { await workshops.AssignAsync(id, request, ct); return NoContent(); }
    [HttpPost("{id:long}/reply"), Authorize(Policy = Policies.Trainer)]
    public async Task<IActionResult> Reply(long id, WorkshopReplyRequest request, CancellationToken ct) { await workshops.ReplyAsync(id, request, ct); return NoContent(); }
    [HttpPost("{id:long}/cancel"), AuthorizeRoles(RoleName.BranchManager, RoleName.TrainingManager)]
    public async Task<IActionResult> Cancel(long id, WorkshopReplyRequest request, CancellationToken ct) { await workshops.CancelAsync(id, request.Reason, ct); return NoContent(); }
    [HttpPut("{id:long}/participants/{enrollmentId:long}"), Authorize(Policy = Policies.Trainer)]
    public async Task<IActionResult> Mark(long id, long enrollmentId, WorkshopMarkRequest request, CancellationToken ct) { await workshops.MarkAsync(id, enrollmentId, request, ct); return NoContent(); }
    [HttpGet("enrollments/{enrollmentId:long}/gate"), AuthorizeRoles(RoleName.Trainer, RoleName.BranchManager, RoleName.TrainingManager, RoleName.Trainee)]
    public Task<WorkshopGateDto> Gate(long enrollmentId, CancellationToken ct) => workshops.GateAsync(enrollmentId, ct);
    [HttpPut("{id:long}/usage"), Authorize(Policy = Policies.Trainer)]
    public async Task<IActionResult> Usage(long id, WorkshopUsageRequest request, CancellationToken ct) { await workshops.UsageAsync(id, request, ct); return NoContent(); }
    [HttpPost("teaching-scope/{trainerId:long}/{branchId:long}"), Authorize(Policy = Policies.TrainingManager)]
    public async Task<IActionResult> Scope(long trainerId, long branchId, CancellationToken ct) { await workshops.ScopeAsync(trainerId, branchId, ct); return NoContent(); }
}
