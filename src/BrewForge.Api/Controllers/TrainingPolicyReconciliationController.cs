using BrewForge.Api.Auth;
using BrewForge.Application.Training;
using BrewForge.Application.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BrewForge.Api.Controllers;

[ApiController]
[Route("api/v1/enrollments/{id:long}/policy-reconciliation")]
[Authorize(Policy = Policies.TrainingManager)]
public sealed class TrainingPolicyReconciliationController(TrainingPolicyReconciliationService service) : ControllerBase
{
    [HttpPost("preview")]
    public Task<TrainingPolicyReconciliationPreviewDto> Preview(long id, CancellationToken cancellationToken) =>
        service.PreviewAsync(id, cancellationToken);

    [HttpGet("history")]
    public Task<TrainingPolicyCycleHistoryPageDto> History(long id, [FromQuery] PageQuery paging,
        CancellationToken cancellationToken) => service.CycleHistoryAsync(id, paging, cancellationToken);

    [HttpPost("approve")]
    public Task<TrainingPolicyCorrectionResultDto> Approve(long id,
        ApproveTrainingPolicyCorrectionRequest request, CancellationToken cancellationToken) =>
        service.ApproveAsync(id, request, cancellationToken);
}
