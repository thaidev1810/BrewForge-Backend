using System.Diagnostics;
using BrewForge.Api.Auth;
using BrewForge.Api.Load;
using BrewForge.Application.Abstractions;
using BrewForge.Domain.Identity;
using BrewForge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BrewForge.Api.Controllers;

public sealed record HealthPartDto(string Name, string Status, double? LatencyMs, string? Detail);

/// <summary><c>Status</c> is ok, degraded (the API works but a part does not) or down.</summary>
public sealed record HealthDto(string Status, DateTimeOffset Time, string Version, IReadOnlyList<HealthPartDto> Parts);

/// <summary>Health for monitors and the test page, and the load counters for administrators.</summary>
[ApiController]
[Route("api/v1/system")]
public sealed class SystemController(LoadMonitor monitor, IOptions<OverloadOptions> overload) : ControllerBase
{
    [HttpGet("health"), AllowAnonymous]
    public async Task<HealthDto> Health([FromServices] BrewForgeDbContext db, [FromServices] IForecastModel model,
        CancellationToken cancellationToken)
    {
        var parts = new List<HealthPartDto>();

        var watch = Stopwatch.StartNew();
        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT 1", cancellationToken);
            parts.Add(new HealthPartDto("database", "ok", Math.Round(watch.Elapsed.TotalMilliseconds, 1), null));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            parts.Add(new HealthPartDto("database", "down", null, "The database does not answer."));
        }

        watch.Restart();
        var info = await model.GetInfoAsync(cancellationToken);
        parts.Add(info is not null
            ? new HealthPartDto("modelServer", "ok", Math.Round(watch.Elapsed.TotalMilliseconds, 1), info.ModelVersion)
            : new HealthPartDto("modelServer", model.IsConfigured ? "down" : "not_configured", null,
                model.IsConfigured ? "The model server does not answer; built-in estimates are used." : null));

        var snapshot = monitor.Snapshot(overload.Value);
        var busy = snapshot.Limits.Enabled && snapshot.InFlight >= snapshot.Limits.MaxConcurrentRequests;
        parts.Add(new HealthPartDto("load", busy ? "busy" : "ok", snapshot.P95Ms,
            $"{snapshot.InFlight} requests in progress"));

        var status = parts[0].Status == "down" ? "down"
            : parts.Any(p => p.Status is "down" or "busy") ? "degraded"
            : "ok";
        if (status == "down") Response.StatusCode = StatusCodes.Status503ServiceUnavailable;

        return new HealthDto(status, DateTimeOffset.UtcNow,
            typeof(Program).Assembly.GetName().Version?.ToString() ?? "", parts);
    }

    [HttpGet("load"), AuthorizeRoles(RoleName.Admin)]
    public LoadSnapshot Load() => monitor.Snapshot(overload.Value);
}
