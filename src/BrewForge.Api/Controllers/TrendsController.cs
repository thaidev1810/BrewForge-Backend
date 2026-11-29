using BrewForge.Api.Auth;
using BrewForge.Application.Trends;
using BrewForge.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BrewForge.Api.Controllers;

/// <summary>Trends, the seasonal drinks calendar, and drink suggestions that become draft recipes.</summary>
[ApiController]
[Route("api/v1/trends")]
public sealed class TrendsController(TrendService trends) : ControllerBase
{
    /// <summary><c>season</c> (TET, SPRING, SUMMER, AUTUMN, WINTER) scores the ideas for that season instead of today's.</summary>
    [HttpGet, AuthorizeRoles(RoleName.Admin, RoleName.RdSpecialist, RoleName.RdManager)]
    public Task<TrendOverviewDto> Overview([FromQuery] DateOnly? date, [FromQuery] string? season,
        CancellationToken cancellationToken) =>
        trends.GetOverviewAsync(date, season, cancellationToken);

    [HttpPost("suggestions/{key}/draft"), Authorize(Policy = Policies.RdSpecialist)]
    public async Task<ActionResult<TrendDraftResultDto>> Draft(string key, CancellationToken cancellationToken)
    {
        var result = await trends.CreateDraftAsync(key, cancellationToken);
        return Created($"/api/v1/recipes/{result.RecipeId}", result);
    }
}
