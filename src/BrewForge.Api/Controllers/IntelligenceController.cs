using BrewForge.Api.Auth;
using BrewForge.Application.Intelligence;
using BrewForge.Domain.Identity;
using Microsoft.AspNetCore.Mvc;

namespace BrewForge.Api.Controllers;

/// <summary>
/// BrewForge AI Intelligence endpoints:
/// - Model catalog &amp; validation metrics (SensoryTwin v2.0 + FinOpt v2.1)
/// - Sensory &amp; extraction physics digital twin simulation
/// - Financial cashflow forecasting, unit economics BOM breakdown, and optimization
/// </summary>
[ApiController]
[Route("api/v1/intelligence")]
public sealed class IntelligenceController(IntelligenceService intelligence) : ControllerBase
{
    [HttpGet("models"), AuthorizeRoles(
        RoleName.Admin, RoleName.RdSpecialist, RoleName.RdManager, RoleName.Trainer,
        RoleName.QualityAuditor, RoleName.TrainingManager, RoleName.BranchManager)]
    public Task<IReadOnlyList<AiModelInfoDto>> Models(CancellationToken cancellationToken) =>
        intelligence.GetModelsAsync(cancellationToken);

    [HttpGet("model-server"), AuthorizeRoles(
        RoleName.Admin, RoleName.RdSpecialist, RoleName.RdManager, RoleName.Trainer,
        RoleName.QualityAuditor, RoleName.TrainingManager, RoleName.BranchManager)]
    public Task<ModelServerStatusDto> ModelServer(CancellationToken cancellationToken) =>
        intelligence.GetModelServerStatusAsync(cancellationToken);

    [HttpPost("sensory/analyze"), AuthorizeRoles(
        RoleName.Admin, RoleName.RdSpecialist, RoleName.RdManager, RoleName.Trainer, RoleName.QualityAuditor)]
    public Task<SensoryProfileDto> AnalyzeSensory(SensoryAnalyzeRequest request, CancellationToken cancellationToken) =>
        intelligence.AnalyzeSensoryAsync(request, cancellationToken);

    [HttpGet("finance/overview"), AuthorizeRoles(RoleName.Admin, RoleName.RdManager, RoleName.BranchManager)]
    public Task<FinanceOverviewDto> FinanceOverview([FromQuery] long? branchId, [FromQuery] int days = 45,
        CancellationToken cancellationToken = default) =>
        intelligence.GetFinanceOverviewAsync(branchId, days, cancellationToken);

    [HttpGet("finance/unit-economics"), AuthorizeRoles(
        RoleName.Admin, RoleName.RdManager, RoleName.RdSpecialist, RoleName.BranchManager)]
    public Task<IReadOnlyList<RecipeUnitEconomicsDto>> UnitEconomics(CancellationToken cancellationToken) =>
        intelligence.GetUnitEconomicsAsync(cancellationToken);

    [HttpPost("finance/optimize"), AuthorizeRoles(RoleName.Admin, RoleName.RdManager, RoleName.BranchManager)]
    public Task<FinanceOptimizationResultDto> OptimizeFinance(FinanceOptimizeRequest request,
        CancellationToken cancellationToken) =>
        intelligence.OptimizeFinanceAsync(request, cancellationToken);
}

