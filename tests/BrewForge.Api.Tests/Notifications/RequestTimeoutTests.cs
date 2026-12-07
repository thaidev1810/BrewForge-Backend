using System.Net;
using BrewForge.Api.Errors;
using BrewForge.Api.Load;
using BrewForge.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BrewForge.Api.Tests.Notifications;

/// <summary>
/// Playbook D-09: a request stopped by the server's timeout answers 504 in the
/// envelope, also when the database driver reports it as some other
/// exception, and a genuine failure inside the time limit stays a 500.
/// Runs the real error and overload pipeline on a small host of its own.
/// </summary>
public sealed class RequestTimeoutTests
{
    [Fact]
    public async Task Timeout_reported_as_a_wrapped_exception_is_504_TIMEOUT()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/slow");

        await response.ShouldBeErrorAsync(HttpStatusCode.GatewayTimeout, "TIMEOUT");
    }

    [Fact]
    public async Task Failure_before_the_timeout_stays_500()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/broken");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Overload:RequestTimeoutSeconds"] = "1",
        });
        builder.Services.AddOverloadProtection(builder.Configuration);

        var app = builder.Build();
        app.UseMiddleware<ErrorEnvelopeMiddleware>();
        app.UseOverloadProtection();
        app.MapGet("/slow", async (HttpContext context) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
            }
            catch (OperationCanceledException cancelled)
            {
                // What Npgsql does when its command is cancelled mid-query.
                throw new InvalidOperationException("Exception while reading from stream", cancelled);
            }
            return Results.Ok();
        });
        app.MapGet("/broken", IResult () => throw new InvalidOperationException("boom"));
        await app.StartAsync();
        return app;
    }
}
