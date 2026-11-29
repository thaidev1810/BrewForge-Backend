using BrewForge.Api.Auth;
using BrewForge.Application.Training;
using BrewForge.Domain.Identity;
using Microsoft.AspNetCore.Mvc;

namespace BrewForge.Api.Controllers;

/// <summary>Exam mode for quizzes (lockdown, server-kept time), and the supervisor's live room.</summary>
[ApiController]
[Route("api/v1")]
public sealed class ExamsController(ExamService exams) : ControllerBase
{
    /// <summary>Starts the exam, or reopens the open one (which counts as a reload).</summary>
    [HttpPost("enrollments/{id:long}/exam-sessions"), AuthorizeRoles(RoleName.Trainee, RoleName.Trainer)]
    public Task<ExamSessionDto> Start(long id, StartExamRequest? request, CancellationToken cancellationToken) =>
        exams.StartAsync(id, request, cancellationToken);

    [HttpGet("enrollments/{id:long}/exam-sessions"), AuthorizeRoles(
        RoleName.Trainee, RoleName.Trainer, RoleName.TrainingManager, RoleName.Admin)]
    public Task<IReadOnlyList<ExamSessionDto>> History(long id, CancellationToken cancellationToken) =>
        exams.HistoryAsync(id, cancellationToken);

    [HttpGet("exam-sessions/{id:long}"), AuthorizeRoles(RoleName.Trainee, RoleName.Trainer)]
    public Task<ExamSessionDto> Get(long id, CancellationToken cancellationToken) =>
        exams.GetAsync(id, cancellationToken);

    /// <summary>Saves the answers given so far; also tells the browser the server's time.</summary>
    [HttpPut("exam-sessions/{id:long}/answers"), AuthorizeRoles(RoleName.Trainee, RoleName.Trainer)]
    public Task<ExamSessionDto> SaveAnswers(long id, SaveExamAnswersRequest request,
        CancellationToken cancellationToken) =>
        exams.SaveAnswersAsync(id, request, cancellationToken);

    /// <summary>What the exam browser saw: leaving the page, leaving full screen, copying, and so on.</summary>
    [HttpPost("exam-sessions/{id:long}/events"), AuthorizeRoles(RoleName.Trainee, RoleName.Trainer)]
    public Task<ExamSessionDto> Event(long id, ExamEventRequest request, CancellationToken cancellationToken) =>
        exams.RecordEventAsync(id, request, cancellationToken);

    [HttpPost("exam-sessions/{id:long}/submit"), AuthorizeRoles(RoleName.Trainee, RoleName.Trainer)]
    public Task<ExamSessionDto> Submit(long id, SaveExamAnswersRequest? request, CancellationToken cancellationToken) =>
        exams.SubmitAsync(id, request, cancellationToken);

    [HttpGet("exam-sessions/live"), AuthorizeRoles(RoleName.Trainer, RoleName.TrainingManager, RoleName.Admin)]
    public Task<IReadOnlyList<LiveExamDto>> Live(CancellationToken cancellationToken) =>
        exams.LiveAsync(cancellationToken);
}
