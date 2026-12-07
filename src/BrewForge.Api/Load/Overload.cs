using Microsoft.AspNetCore.Http.Timeouts;
using System.Diagnostics;
using System.Globalization;
using System.Threading.RateLimiting;
using BrewForge.Api.Errors;
using BrewForge.Infrastructure.Security;
using Microsoft.AspNetCore.RateLimiting;

namespace BrewForge.Api.Load;

public sealed class OverloadOptions
{
    public const string Section = "Overload";

    public bool Enabled { get; set; } = true;

    /// <summary>Requests the API works on at once. More wait in the queue, oldest first.</summary>
    public int MaxConcurrentRequests { get; set; } = 64;

    /// <summary>Requests that may wait for a free slot. Beyond it the API answers 503 at once.</summary>
    public int QueueLimit { get; set; } = 256;

    /// <summary>Steady requests per second for one signed-in user, or one address when signed out.</summary>
    public int PerClientPerSecond { get; set; } = 20;

    /// <summary>How far one client may burst above its steady rate.</summary>
    public int PerClientBurst { get; set; } = 60;

    /// <summary>Sign-in attempts per minute from one address, against password guessing.</summary>
    public int LoginPerMinute { get; set; } = 30;

    /// <summary>A request taking longer is stopped with 504, so one slow query cannot hold a slot for long.</summary>
    public int RequestTimeoutSeconds { get; set; } = 60;
}

/// <summary>Counts what the API is doing, for the health and test pages.</summary>
public sealed class LoadMonitor
{
    private readonly Lock _gate = new();
    private readonly double[] _durations = new double[2048];
    private readonly Queue<long> _recent = new();
    private int _next;
    private int _filled;
    private int _inFlight;

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public long Total;
    public long Rejected429;
    public long Rejected503;
    public long TimedOut;
    public long ServerErrors;
    public int PeakInFlight;

    public int InFlight => Volatile.Read(ref _inFlight);

    public void Started()
    {
        var now = Interlocked.Increment(ref _inFlight);
        int peak;
        while (now > (peak = Volatile.Read(ref PeakInFlight))
            && Interlocked.CompareExchange(ref PeakInFlight, now, peak) != peak)
        {
        }
    }

    public void Finished(double milliseconds, int statusCode)
    {
        Interlocked.Decrement(ref _inFlight);
        Interlocked.Increment(ref Total);
        if (statusCode == StatusCodes.Status504GatewayTimeout) Interlocked.Increment(ref TimedOut);
        else if (statusCode >= 500 && statusCode != StatusCodes.Status503ServiceUnavailable)
            Interlocked.Increment(ref ServerErrors);
        lock (_gate)
        {
            _durations[_next] = milliseconds;
            _next = (_next + 1) % _durations.Length;
            _filled = Math.Min(_filled + 1, _durations.Length);
            var tick = Environment.TickCount64;
            _recent.Enqueue(tick);
            while (_recent.Count > 0 && tick - _recent.Peek() > 10_000) _recent.Dequeue();
        }
    }

    public LoadSnapshot Snapshot(OverloadOptions options)
    {
        double[] sample;
        double perSecond;
        lock (_gate)
        {
            sample = _durations[.._filled];
            var tick = Environment.TickCount64;
            while (_recent.Count > 0 && tick - _recent.Peek() > 10_000) _recent.Dequeue();
            perSecond = _recent.Count / 10.0;
        }
        Array.Sort(sample);
        double Percentile(double p) => sample.Length == 0 ? 0 : sample[(int)Math.Min(sample.Length - 1, Math.Ceiling(p * sample.Length) - 1)];

        return new LoadSnapshot(
            StartedAt,
            InFlight,
            Volatile.Read(ref PeakInFlight),
            Interlocked.Read(ref Total),
            Interlocked.Read(ref Rejected429),
            Interlocked.Read(ref Rejected503),
            Interlocked.Read(ref TimedOut),
            Interlocked.Read(ref ServerErrors),
            Math.Round(perSecond, 1),
            Math.Round(Percentile(0.5), 1),
            Math.Round(Percentile(0.95), 1),
            Math.Round(Percentile(0.99), 1),
            sample.Length,
            new OverloadLimitsDto(options.Enabled, options.MaxConcurrentRequests, options.QueueLimit,
                options.PerClientPerSecond, options.PerClientBurst, options.LoginPerMinute,
                options.RequestTimeoutSeconds),
            GC.GetTotalMemory(false) / (1024 * 1024),
            Environment.ProcessorCount);
    }
}

public sealed record OverloadLimitsDto(bool Enabled, int MaxConcurrentRequests, int QueueLimit,
    int PerClientPerSecond, int PerClientBurst, int LoginPerMinute, int RequestTimeoutSeconds);

/// <summary>Latency percentiles are over the last <c>SampleSize</c> requests.</summary>
public sealed record LoadSnapshot(
    DateTimeOffset StartedAt,
    int InFlight,
    int PeakInFlight,
    long TotalRequests,
    long Rejected429,
    long Rejected503,
    long TimedOut,
    long ServerErrors,
    double RequestsPerSecond,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    int SampleSize,
    OverloadLimitsDto Limits,
    long ManagedMemoryMb,
    int ProcessorCount);

/// <summary>Times every request and keeps the counters of <see cref="LoadMonitor"/>.</summary>
public sealed class LoadMonitorMiddleware(RequestDelegate next, LoadMonitor monitor)
{
    public async Task InvokeAsync(HttpContext context)
    {
        monitor.Started();
        var watch = Stopwatch.StartNew();
        try
        {
            await next(context);
        }
        finally
        {
            monitor.Finished(watch.Elapsed.TotalMilliseconds, context.Response.StatusCode);
        }
    }
}

public static class OverloadSetup
{
    public const string LoginPolicy = "login";

    public static IServiceCollection AddOverloadProtection(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(OverloadOptions.Section).Get<OverloadOptions>() ?? new OverloadOptions();
        services.Configure<OverloadOptions>(configuration.GetSection(OverloadOptions.Section));
        services.AddSingleton<LoadMonitor>();

        services.AddRequestTimeouts(timeouts =>
        {
            timeouts.DefaultPolicy = new Microsoft.AspNetCore.Http.Timeouts.RequestTimeoutPolicy
            {
                Timeout = TimeSpan.FromSeconds(Math.Max(1, options.RequestTimeoutSeconds)),
                TimeoutStatusCode = StatusCodes.Status504GatewayTimeout,
                WriteTimeoutResponse = context => ErrorEnvelope.WriteAsync(context, StatusCodes.Status504GatewayTimeout,
                    ErrorEnvelope.Create(context, "TIMEOUT",
                        $"The request took longer than {options.RequestTimeoutSeconds} s and was stopped.")),
            };
        });

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            // Everyone together: how many requests are worked on at once, and how many may wait.
            var global = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                RateLimitPartition.GetConcurrencyLimiter("all", _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = Math.Max(1, options.MaxConcurrentRequests),
                    QueueLimit = Math.Max(0, options.QueueLimit),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                }));

            // Each user, or each address when signed out: a steady rate with room for a burst.
            var perClient = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                RateLimitPartition.GetTokenBucketLimiter(ClientKey(context), _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = Math.Max(1, options.PerClientBurst),
                    TokensPerPeriod = Math.Max(1, options.PerClientPerSecond),
                    ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                }));

            limiter.GlobalLimiter = PartitionedRateLimiter.CreateChained(perClient, global);

            limiter.AddPolicy(LoginPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                "login:" + Address(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, options.LoginPerMinute),
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));

            limiter.OnRejected = async (rejection, cancellationToken) =>
            {
                var context = rejection.HttpContext;
                var monitor = context.RequestServices.GetRequiredService<LoadMonitor>();
                var retryAfter = rejection.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait)
                    ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))
                    : 2;
                context.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);

                // An empty queue slot means the whole API is full; anything else is this client going too fast.
                var serverFull = !rejection.Lease.TryGetMetadata(MetadataName.RetryAfter, out _)
                    && !context.Request.Path.StartsWithSegments("/api/v1/auth/login");
                if (serverFull)
                {
                    Interlocked.Increment(ref monitor.Rejected503);
                    await ErrorEnvelope.WriteAsync(context, StatusCodes.Status503ServiceUnavailable,
                        ErrorEnvelope.Create(context, "OVERLOADED",
                            $"The system is busy. Please try again in {retryAfter} s."));
                }
                else
                {
                    Interlocked.Increment(ref monitor.Rejected429);
                    await ErrorEnvelope.WriteAsync(context, StatusCodes.Status429TooManyRequests,
                        ErrorEnvelope.Create(context, "TOO_MANY_REQUESTS",
                            $"Too many requests. Please wait {retryAfter} s and try again."));
                }
            };
        });

        return services;
    }

    public static WebApplication UseOverloadProtection(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OverloadOptions>>().Value;
        app.UseMiddleware<LoadMonitorMiddleware>();
        if (options.Enabled)
        {
            app.UseRateLimiter();
            app.UseRequestTimeouts();
            // D-09: when the request timeout fires, EF Core or Npgsql often
            // surfaces it as a wrapped exception rather than a bare
            // OperationCanceledException, and the error envelope used to turn
            // that into 500. A request whose timeout token fired is a 504.
            app.Use(async (context, next) =>
            {
                try
                {
                    await next(context);
                }
                catch (Exception) when (TimedOut(context) && !context.Response.HasStarted)
                {
                    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("BrewForge.Timeout")
                        .LogWarning("Request {Method} {Path} timed out", context.Request.Method, context.Request.Path);
                    await ErrorEnvelope.WriteAsync(context, StatusCodes.Status504GatewayTimeout,
                        ErrorEnvelope.Create(context, "TIMEOUT",
                            "The request took too long and was stopped. Please try again."));
                }
            });
        }
        return app;
    }

    private static bool TimedOut(HttpContext context) =>
        context.Features.Get<IHttpRequestTimeoutFeature>()?.RequestTimeoutToken.IsCancellationRequested == true;

    private static string ClientKey(HttpContext context)
    {
        var user = context.User.FindFirst(BrewForgeClaims.Subject)?.Value;
        return user is not null ? "user:" + user : "ip:" + Address(context);
    }

    private static string Address(HttpContext context) =>
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
