using BrewForge.Api.Auth;
using BrewForge.Application.Training;
using BrewForge.Domain.Identity;
using Microsoft.AspNetCore.Mvc;

namespace BrewForge.Api.Controllers;

/// <summary>
/// The practical after the quiz: the trainee hands it in (self-assessment
/// and/or a video), a trainer grades it, the Training Manager approves it,
/// then the certificate is issued. Not in the contract table (added 12/2026).
/// </summary>
[ApiController]
[Route("api/v1")]
public sealed class PracticalFlowController(PracticalFlowService flow) : ControllerBase
{
    /// <summary>Stage, checklist, submissions and verdicts of one enrolment. A trainee sees only their own.</summary>
    [HttpGet("enrollments/{id:long}/practical")]
    [AuthorizeRoles(RoleName.Trainee, RoleName.Trainer, RoleName.TrainingManager)]
    public Task<PracticalStatusDto> Status(long id, CancellationToken cancellationToken) =>
        flow.GetStatusAsync(id, cancellationToken);

    /// <summary>
    /// <c>{ practicalVideoId?, note?, selfAssessment: [ { recipeStepId | lessonId, done, note } ] }</c>.
    /// The learner's own action; the video is uploaded first to <c>enrollments/{id}/practical-videos</c>.
    /// 409 PRACTICAL_SUBMISSION before the quiz is passed or while a submission waits.
    /// </summary>
    [HttpPost("enrollments/{id:long}/practical-submissions"), AuthorizeRoles(RoleName.Trainee, RoleName.Trainer)]
    public async Task<ActionResult<PracticalSubmissionDto>> Submit(long id, PracticalSubmissionRequest request,
        CancellationToken cancellationToken)
    {
        var created = await flow.SubmitAsync(id, request, cancellationToken);
        return Created($"/api/v1/enrollments/{id}/practical", created);
    }

    /// <summary>The grading queue: <c>?status=SUBMITTED|GRADED</c>.</summary>
    [HttpGet("practical-submissions"), AuthorizeRoles(RoleName.Trainer)]
    public Task<IReadOnlyList<PracticalQueueItemDto>> GradingQueue([FromQuery] string? status,
        CancellationToken cancellationToken) =>
        flow.GradingQueueAsync(status, cancellationToken);

    /// <summary>The approval queue: <c>?status=PENDING|APPROVED|REJECTED</c>.</summary>
    [HttpGet("practical-reviews"), AuthorizeRoles(RoleName.TrainingManager)]
    public Task<IReadOnlyList<PracticalQueueItemDto>> ReviewQueue([FromQuery] string? status,
        CancellationToken cancellationToken) =>
        flow.ReviewQueueAsync(status, cancellationToken);

    /// <summary>Approves the passed practical and issues the certificate. <c>{ note? }</c>.</summary>
    [HttpPost("practical-evaluations/{id:long}/approve"), AuthorizeRoles(RoleName.TrainingManager)]
    public Task<PracticalQueueItemDto> Approve(long id, [FromBody] PracticalReviewRequest? request,
        CancellationToken cancellationToken) =>
        flow.ApproveAsync(id, request ?? new PracticalReviewRequest(null), cancellationToken);

    /// <summary>Rejects the passed practical; the trainee hands it in again. <c>{ note }</c> is required.</summary>
    [HttpPost("practical-evaluations/{id:long}/reject"), AuthorizeRoles(RoleName.TrainingManager)]
    public Task<PracticalQueueItemDto> Reject(long id, PracticalReviewRequest request,
        CancellationToken cancellationToken) =>
        flow.RejectAsync(id, request, cancellationToken);
}
