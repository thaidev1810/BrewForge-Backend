using BrewForge.Api.Auth;
using BrewForge.Application.Training;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Common;
using BrewForge.Domain.Training;
using Microsoft.AspNetCore.Mvc;

namespace BrewForge.Api.Controllers;

[ApiController]
[Route("api/v1/trainer-qualifications")]
[AuthorizeRoles(RoleName.TrainingManager, RoleName.RdManager, RoleName.RdSpecialist, RoleName.Trainer)]
public sealed class TrainerQualificationsController(TrainerQualificationService service) : ControllerBase
{
    [HttpGet("options"), AuthorizeRoles(RoleName.TrainingManager, RoleName.RdManager)]
    public Task<QualificationOptions> Options(CancellationToken ct) => service.OptionsAsync(ct);
    [HttpGet]
    public Task<IReadOnlyList<TrainerQualificationRound>> List(CancellationToken ct) => service.ListAsync(ct);
    [HttpGet("{id:long}")]
    public Task<QualificationRoundView> Get(long id, CancellationToken ct) => service.GetAsync(id, ct);
    [HttpPost, AuthorizeRoles(RoleName.TrainingManager)]
    public Task<TrainerQualificationRound> Create(QualificationCreateRequest request, CancellationToken ct) => service.CreateAsync(request, ct);
    [HttpPost("{id:long}/approve"), AuthorizeRoles(RoleName.RdManager)]
    public Task<TrainerQualificationRound> Approve(long id, QualificationApprovalRequest request, CancellationToken ct) => service.ApproveAsync(id, request, ct);
    [HttpPost("{id:long}/experts"), AuthorizeRoles(RoleName.RdManager)]
    public Task<bool> AssignExpert(long id, QualificationExpertRequest request, CancellationToken ct) => service.AssignExpertAsync(id, request, ct);
    [HttpPost("{id:long}/experts/{assignmentId:long}/revoke"), AuthorizeRoles(RoleName.RdManager)]
    public Task<bool> Revoke(long id, long assignmentId, QualificationReasonRequest request, CancellationToken ct) => service.RevokeAsync(id, assignmentId, request, ct);
    [HttpPost("{id:long}/sessions"), AuthorizeRoles(RoleName.TrainingManager)]
    public Task<TrainerQualificationSession> Session(long id, QualificationSessionRequest request, CancellationToken ct) => service.SessionAsync(id, request, ct);
    [HttpPost("{id:long}/sessions/{sessionId:long}/candidates/{candidateId:long}/attendance")]
    public Task<TrainerQualificationAttendance> Attendance(long id, long sessionId, long candidateId, QualificationAttendanceRequest request, CancellationToken ct) => service.AttendAsync(id, sessionId, candidateId, request, ct);
    [HttpPost("{id:long}/candidates/{candidateId:long}/recordings")]
    [RequestSizeLimit(PracticalVideo.MaxBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = PracticalVideo.MaxBytes + 1024 * 1024)]
    public async Task<PracticalVideoDto> Upload(long id, long candidateId, CancellationToken ct)
    {
        // Read after authorization, as the existing practical/POS uploads do. Inferred form binding
        // otherwise lets a content-type routing rejection (415) precede the role refusal (403).
        var file = Request.HasFormContentType ? (await Request.ReadFormAsync(ct)).Files.GetFile("file") : null;
        if (file is null) throw DomainException.Validation("A video is required in multipart field 'file'.", new ErrorDetail("file", "is required"));
        await using var stream = file.OpenReadStream();
        return await service.UploadAsync(id, candidateId, file.FileName, file.Length, stream, ct);
    }
    [HttpGet("{id:long}/candidates/{candidateId:long}/recordings/{videoId:long}/content")]
    public async Task<IActionResult> Content(long id, long candidateId, long videoId, CancellationToken ct)
    {
        var recording = await service.OpenAsync(id, candidateId, videoId, ct);
        return File(recording.Content, recording.ContentType, enableRangeProcessing: true);
    }
    [HttpPost("{id:long}/candidates/{candidateId:long}/evaluations")]
    public Task<TrainerQualificationEvaluation> Evaluate(long id, long candidateId, QualificationEvaluationRequest request, CancellationToken ct) => service.EvaluateAsync(id, candidateId, request, ct);
}
