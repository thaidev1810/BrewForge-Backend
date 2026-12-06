using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Recipes.Drafting;
using BrewForge.Domain.Identity;
using BrewForge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Npgsql;

namespace BrewForge.Api.Tests.Infrastructure;

/// <summary>
/// Hosts the real API in-process against a real PostgreSQL 16 database that
/// is created for the test run and dropped afterwards. The schema is the one
/// in db/migrations, so the triggers and partial unique indexes that enforce
/// business rules are in play exactly as in production.
///
/// The server is taken from BREWFORGE_TEST_DB, or localhost:5432 with the
/// docker-compose credentials. Start it with `docker compose up -d` or
/// `scripts/start-db.ps1`.
/// </summary>
public sealed class BrewForgeApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>Password of every seeded user in the test database. Never used outside it.</summary>
    public const string SeedPassword = "Test-Only-Passw0rd";

    private const string DefaultServer = "Host=localhost;Port=5432;Username=brewforge;Password=brewforge";

    private readonly string _server = Environment.GetEnvironmentVariable("BREWFORGE_TEST_DB") ?? DefaultServer;
    private string _database = $"brewforge_test_{Guid.NewGuid():N}";
    private readonly ConcurrentDictionary<string, string> _accessTokens = new();
    private bool _retainBrowserResources;
    private int? _browserPort;
    private int _browserFrontendPort = 5176;
    private bool _attachedBrowserDatabase;
    private bool _pilotDemoEnabled;
    public void EnablePilotDemo() => _pilotDemoEnabled = true;
    private bool _ownedRealPush;
    public void EnableOwnedRealPush() { RetainStandaloneEvidence(); _ownedRealPush = true; }
    private TimeProvider? _pilotClock;
    public void UsePilotClock(TimeProvider value) => _pilotClock = value;
    public void SeedAccessToken(string username, string token) => _accessTokens[username] = token;
    public bool HasSeededAccessToken(string username) => _accessTokens.ContainsKey(username);
    public void UseExistingDatabase(string database)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(database, "^brewforge_test_[a-f0-9]{32}$"))
            throw new InvalidOperationException("The calendar test can attach only to its isolated test database.");
        _database = database;
        _attachedBrowserDatabase = true;
    }
    public string TestDatabaseName => _database;

    public void RetainStandaloneEvidence()
    {
        var target = new NpgsqlConnectionStringBuilder(_server);
        if (target.Host is not ("localhost" or "127.0.0.1" or "::1")) throw new InvalidOperationException("Evidence retention requires a loopback test server.");
        _retainBrowserResources = true;
    }

    // Opt-in real HTTP host for browser tests. Ordinary integration tests retain
    // their existing ephemeral lifecycle; browser resources survive for review.
    public void EnableBrowserHost(int port, int frontendPort = 5176)
    {
        if (!((port == 5114 && frontendPort == 5176) || (port == 5115 && frontendPort == 5177) || (port == 5120 && frontendPort == 5180) || (port == 5121 && frontendPort == 5181))) throw new ArgumentOutOfRangeException(nameof(port));
        var target = new NpgsqlConnectionStringBuilder(_server);
        if (target.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new InvalidOperationException("Browser test database must use a loopback server.");
        _retainBrowserResources = true;
        _browserPort = port;
        _browserFrontendPort = frontendPort;
        UseKestrel(port);
    }

    /// <summary>Where the recordings uploaded in this run are kept. Removed with the database.</summary>
    public string VideoRoot { get; private set; } = Path.Combine(Path.GetTempPath(), $"brewforge-test-videos-{Guid.NewGuid():N}");

    /// <summary>Reopen only an explicitly retained loopback browser-test database, without migration/seed.</summary>
    public void AttachRetainedBrowserDatabase(string database, string storage)
    {
        if (!_retainBrowserResources || !System.Text.RegularExpressions.Regex.IsMatch(database, "^brewforge_test_[a-f0-9]{32}$"))
            throw new InvalidOperationException("Only a retained isolated browser-test database can be reopened.");
        var root = Path.GetFullPath(storage);
        var parentPath = Path.GetDirectoryName(root);
        if (parentPath is null) throw new InvalidOperationException("The retained storage must not be a filesystem root.");
        var parent = Path.TrimEndingDirectorySeparator(parentPath);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!parent.Equals(temp, StringComparison.OrdinalIgnoreCase) || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(root), "^brewforge-test-videos-[a-f0-9]{32}$") || !Directory.Exists(root))
            throw new InvalidOperationException("The retained storage must be the exact existing test directory under the system temporary directory.");
        _database = database;
        VideoRoot = root;
        _attachedBrowserDatabase = true;
    }

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);

    private string ConnectionString =>
        new NpgsqlConnectionStringBuilder(_server) { Database = _database, IncludeErrorDetail = true }.ToString();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        if (_ownedRealPush)
        {
            builder.ConfigureLogging(logging=>logging.AddFilter("System.Net.Http.HttpClient",LogLevel.None));
            var secretPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Microsoft","UserSecrets","BrewForge.Api.Local","secrets.json");
            using var secret=JsonDocument.Parse(File.ReadAllText(secretPath));
            foreach(var key in new[]{"WebPush:Subject","WebPush:PublicKey","WebPush:PrivateKey"})
                builder.UseSetting(key,secret.RootElement.GetProperty(key).GetString());
        }
        builder.UseSetting("PilotDemo:Enabled", _pilotDemoEnabled ? "true" : "false");
        if (_browserPort.HasValue) builder.UseSetting("Cors:AllowedOrigins:0", "http://localhost:" + _browserFrontendPort);
        builder.UseSetting("ConnectionStrings:BrewForge", ConnectionString);
        builder.UseSetting("Jwt:SigningKey", "integration-test-signing-key-0123456789-abcdefghij");
        builder.UseSetting("Database:InitializeOnStartup", _attachedBrowserDatabase ? "false" : "true");
        builder.UseSetting("Seed:Enabled", _attachedBrowserDatabase ? "false" : "true");
        builder.UseSetting("Seed:DefaultPassword", SeedPassword);
        // Cheap parameters keep the suite fast; the algorithm is still Argon2id.
        builder.UseSetting("Argon2:MemoryKib", "8192");
        builder.UseSetting("Argon2:Iterations", "1");
        // The scheduler does not run on its own in tests; a test runs it when it wants it to.
        builder.UseSetting("Scheduler:PilotEndIntervalMinutes", "0");
        builder.UseSetting("Scheduler:NotificationIntervalSeconds", "0");
        builder.UseSetting("Scheduler:ReminderIntervalMinutes", "0");
        builder.UseSetting("Storage:PracticalVideoRoot", VideoRoot);
        builder.UseSetting("Storage:LessonMediaRoot", Path.Combine(VideoRoot, "lesson-media"));

        // No test ever reaches a real language model.
        builder.ConfigureTestServices(services =>
        {
            if (_pilotClock is not null) services.RemoveAll<TimeProvider>();
            if (_pilotClock is not null) services.AddSingleton<TimeProvider>(new BrewForge.Infrastructure.Persistence.DatabasePrecisionTimeProvider(_pilotClock));
            if (_pilotClock is not null) {
                services.RemoveAll<BrewForge.Application.Launch.PilotService>();
                services.AddScoped(p => new BrewForge.Application.Launch.PilotService(
                    p.GetRequiredService<BrewForge.Application.Abstractions.IBrewForgeDbContext>(),
                    p.GetRequiredService<BrewForge.Application.Launch.LaunchReadinessService>(),
                    p.GetRequiredService<BrewForge.Application.Launch.LaunchHistory>(),
                    p.GetRequiredService<BrewForge.Application.Abstractions.ICurrentUser>(), _pilotClock,
                    p.GetRequiredService<BrewForge.Application.Launch.PilotDemoPolicy>()));
            }
            services.RemoveAll<IRecipeDraftModel>();
            services.AddSingleton<IRecipeDraftModel>(DraftModel);
            // Nor a real mail server or push service.
            services.RemoveAll<IEmailSender>();
            services.AddSingleton<IEmailSender>(Email);
            services.RemoveAll<IPushSender>();
            services.AddSingleton<IPushSender>(Push);
            if (_ownedRealPush)
            {
                services.RemoveAll<IPushSender>();
                services.AddHttpClient<IPushSender,BrewForge.Infrastructure.Notifications.WebPushSender>(http=>http.Timeout=TimeSpan.FromSeconds(20));
            }
        });
    }

    /// <summary>The scripted language model the API talks to in tests.</summary>
    public FakeDraftModel DraftModel { get; } = new();

    /// <summary>The mail server the API sends through in tests.</summary>
    public FakeEmailSender Email { get; } = new();

    /// <summary>The push services the API sends to in tests.</summary>
    public FakePushSender Push { get; } = new();

    public async Task InitializeAsync()
    {
        try
        {
            if (!_attachedBrowserDatabase) await ExecuteOnServerAsync($"CREATE DATABASE \"{_database}\"");
        }
        catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException)
        {
            throw new InvalidOperationException(
                "The integration tests need PostgreSQL 16. Start it with 'docker compose up -d' or " +
                "'scripts/start-db.ps1', or point BREWFORGE_TEST_DB at a server. " + exception.Message, exception);
        }

        using var startup = CreateClient(); // starts TestServer or the opt-in isolated Kestrel host
        if (_attachedBrowserDatabase)
        {
            using var response = await startup.GetAsync("/api/v1/system/info");
            using var info = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (!response.IsSuccessStatusCode || !info.RootElement.GetProperty("ready").GetBoolean()
                || info.RootElement.GetProperty("environment").GetString() != "Testing")
                throw new InvalidOperationException("Retained test database is not ready; no migration or seed was attempted.");
        }
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        if (_retainBrowserResources) return;
        NpgsqlConnection.ClearAllPools();
        await ExecuteOnServerAsync($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)");
        if (Directory.Exists(VideoRoot)) Directory.Delete(VideoRoot, recursive: true);
    }

    /// <summary>A client carrying a valid access token of the seeded user.</summary>
    public async Task<HttpClient> ClientForAsync(string username)
    {
        // A full run may outlive the ordinary 15-minute access token. Authenticate a new client
        // with a fresh token instead of making unrelated later tests fail with TOKEN_EXPIRED.
        // Production lifetimes and explicit auth/expiry test clients remain unchanged.
        if (!_accessTokens.TryGetValue(username, out var token)
            || (!HasSeededAccessToken(username) && new JsonWebToken(token).ValidTo <= DateTime.UtcNow.AddMinutes(1)))
        {
            token = (await LoginAsync(username)).AccessToken;
            _accessTokens[username] = token;
        }

        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public Task<HttpClient> ClientForAsync(RoleName role) => ClientForAsync(TestUsers.For(role));

    public async Task<LoginResult> LoginAsync(string username, string password = SeedPassword)
    {
        using var client = CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { username, password });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<LoginResult>(Json))!;
    }

    /// <summary>Runs against the database with no caller, that is, unrestricted.</summary>
    public async Task<T> WithDbAsync<T>(Func<BrewForgeDbContext, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<BrewForgeDbContext>());
    }

    public Task WithDbAsync(Func<BrewForgeDbContext, Task> work) =>
        WithDbAsync(async db =>
        {
            await work(db);
            return true;
        });

    /// <summary>A context that sees the database as the given caller would.</summary>
    public BrewForgeDbContext CreateDbContextAs(ICurrentUser caller)
    {
        var options = Services.GetRequiredService<DbContextOptions<BrewForgeDbContext>>();
        return new BrewForgeDbContext(options, caller, TimeProvider.System);
    }

    public Task<long> BranchIdAsync(string branchCode) =>
        WithDbAsync(db => db.Branches.Where(b => b.BranchCode == branchCode).Select(b => b.Id).SingleAsync());

    public Task<long> UserIdAsync(string username) =>
        WithDbAsync(db => db.Users.Where(u => u.Username == username).Select(u => u.Id).SingleAsync());

    private async Task ExecuteOnServerAsync(string sql)
    {
        var admin = new NpgsqlConnectionStringBuilder(_server) { Database = "postgres", Pooling = false };
        await using var connection = new NpgsqlConnection(admin.ToString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

public sealed record LoginResult(string AccessToken, string RefreshToken, JsonElement User);

/// <summary>The seeded user that represents each role in the tests.</summary>
public static class TestUsers
{
    public const string Admin = "admin";
    public const string RdSpecialist = "rdspec";
    public const string RdManager = "rdmanager";
    public const string Trainer = "trainer";
    public const string Auditor = "auditor";
    public const string TrainingManager = "trainingmgr";

    /// <summary>Branch manager of B01.</summary>
    public const string BranchManager = "branchmgr";

    /// <summary>Branch manager of B02.</summary>
    public const string BranchManagerB02 = "branchmgr2";

    /// <summary>Trainee of B01.</summary>
    public const string Trainee = "trainee";

    public static string For(RoleName role) => role switch
    {
        RoleName.Admin => Admin,
        RoleName.RdSpecialist => RdSpecialist,
        RoleName.RdManager => RdManager,
        RoleName.Trainer => Trainer,
        RoleName.Trainee => Trainee,
        RoleName.QualityAuditor => Auditor,
        RoleName.BranchManager => BranchManager,
        RoleName.TrainingManager => TrainingManager,
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<BrewForgeApiFactory>
{
    public const string Name = "api";
}
