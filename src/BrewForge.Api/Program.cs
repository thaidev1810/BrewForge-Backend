using BrewForge.Api.Auth;
using BrewForge.Api.Errors;
using BrewForge.Api.Json;
using BrewForge.Api.OpenApi;
using BrewForge.Api.Scheduling;
using BrewForge.Application;
using BrewForge.Application.Abstractions;
using BrewForge.Domain.Common;
using BrewForge.Infrastructure;
using BrewForge.Infrastructure.Persistence;
using BrewForge.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

// Secrets of one machine - the mail password, the model key, the VAPID private key - go in a file
// that is never committed (.gitignore). Environment variables still win over it. The tests do not
// read it: what a developer keeps on their machine must not change what the suite sees.
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
    if (builder.Environment.IsDevelopment())
        builder.Configuration.AddUserSecrets<Program>(optional: true, reloadOnChange: false);
    builder.Configuration.AddEnvironmentVariables();
}

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, HttpContextCurrentUser>();
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
var pilotDemoTarget = new Npgsql.NpgsqlConnectionStringBuilder(builder.Configuration.GetConnectionString("BrewForge"));
var pilotDemoAllowed = (builder.Environment.IsEnvironment("Testing") || builder.Environment.IsDevelopment())
    && (pilotDemoTarget.Host is "localhost" or "127.0.0.1" or "::1")
    && System.Text.RegularExpressions.Regex.IsMatch(pilotDemoTarget.Database ?? "", "^brewforge_test_[a-f0-9]{32}$");
builder.Services.AddSingleton(new BrewForge.Application.Launch.PilotDemoPolicy(
    pilotDemoAllowed && builder.Configuration.GetValue<bool>("PilotDemo:Enabled")));


builder.Services.Configure<SchedulerOptions>(builder.Configuration.GetSection(SchedulerOptions.Section));
builder.Services.AddSingleton<PilotEndScheduler>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<PilotEndScheduler>());
builder.Services.AddSingleton<NotificationDispatcher>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<NotificationDispatcher>());
builder.Services.AddSingleton<TrainingReminderScheduler>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<TrainingReminderScheduler>());

builder.Services.AddControllers()
    .AddJsonOptions(json =>
    {
        json.JsonSerializerOptions.Converters.Add(new EnumCodeJsonConverterFactory());
        json.JsonSerializerOptions.Converters.Add(new TimeOnlyJsonConverter());
    })
    .ConfigureApiBehaviorOptions(api => api.InvalidModelStateResponseFactory = ErrorEnvelope.InvalidModelState);

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtOptions>>((bearer, jwt) =>
    {
        // Keep the claim names of the contract (sub, username, role, branchId) as they are.
        bearer.MapInboundClaims = false;
        bearer.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Value.Issuer,
            ValidAudience = jwt.Value.Audience,
            IssuerSigningKey = jwt.Value.CreateKey(),
            ValidateIssuerSigningKey = true,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = BrewForgeClaims.Username,
            RoleClaimType = BrewForgeClaims.Role,
        };
        // G-11: re-check every access token against the live account, so a lock or role change bites at once.
        bearer.Events = new JwtBearerEvents
        {
            OnTokenValidated = AccessTokenValidator.ValidateAsync,
            OnAuthenticationFailed = AccessTokenValidator.OnAuthenticationFailedAsync,
        };
    });
builder.Services.AddAuthorization(Policies.Configure);
builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, EnvelopeAuthorizationResultHandler>();

const string frontendCors = "frontend";
builder.Services.AddCors(cors => cors.AddPolicy(frontendCors, policy =>
{
    var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()
        // The browser can read the download filename and the range headers a media player needs.
        .WithExposedHeaders("Content-Disposition", "Content-Range", "Accept-Ranges", "Content-Length");
}));

builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer<BearerSecuritySchemeTransformer>();
    options.AddOperationTransformer<AnonymousOperationTransformer>();
});

var app = builder.Build();

if (app.Configuration.GetValue("Database:InitializeOnStartup", false))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().InitializeAsync();
}

app.UseMiddleware<ErrorEnvelopeMiddleware>();
app.UseStatusCodePages(statusCode => ErrorEnvelope.WriteAsync(statusCode.HttpContext,
    statusCode.HttpContext.Response.StatusCode,
    ErrorEnvelope.ForStatusCode(statusCode.HttpContext, statusCode.HttpContext.Response.StatusCode)));

app.UseCors(frontendCors);

// Expose the OpenAPI document and Swagger UI in Development, or anywhere the
// "OpenApi:Enabled" flag is turned on (e.g. a staging deployment). Production stays
// off by default so the full API surface is not published unintentionally.
// Registered before authentication so the Swagger UI assets are not caught by the
// fallback "require authenticated user" policy (see Policies.Configure).
if (app.Environment.IsDevelopment() || app.Configuration.GetValue("OpenApi:Enabled", false))
{
    app.MapOpenApi().AllowAnonymous();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/openapi/v1.json", "BrewForge API v1");
        options.RoutePrefix = "swagger";
    });
}

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

await app.RunAsync();

/// <summary>Exposed so the integration tests can host the API in-process.</summary>
public partial class Program;
