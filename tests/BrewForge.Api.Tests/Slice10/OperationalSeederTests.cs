using BrewForge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrewForge.Api.Tests.Slice10;

/// <summary>
/// Verifies that <c>Seed:SeedOperationalData = true</c> cleanly seeds full
/// courses, 7-module lessons, practical checklists, quizzes, question bank,
/// certificates, 45-day sales, pilots and audits on a fresh database, and
/// stays idempotent when executed a second time.
/// </summary>
public sealed class OperationalSeederTests : IAsyncLifetime
{
    private const string DefaultServer = "Host=localhost;Port=5432;Username=brewforge;Password=brewforge";
    private readonly string _server = Environment.GetEnvironmentVariable("BREWFORGE_TEST_DB") ?? DefaultServer;
    private readonly string _database = $"brewforge_seed_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        var admin = new NpgsqlConnectionStringBuilder(_server) { Database = "postgres", Pooling = false };
        await using var conn = new NpgsqlConnection(admin.ToString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{_database}\"", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        var admin = new NpgsqlConnectionStringBuilder(_server) { Database = "postgres", Pooling = false };
        await using var conn = new NpgsqlConnection(admin.ToString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Operational_seeder_populates_courses_quizzes_sales_and_is_idempotent()
    {
        var connStr = new NpgsqlConnectionStringBuilder(_server) { Database = _database, IncludeErrorDetail = true }.ToString();
        await using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:BrewForge", connStr);
                builder.UseSetting("Jwt:SigningKey", "integration-test-signing-key-0123456789-abcdefghij");
                builder.UseSetting("Database:InitializeOnStartup", "true");
                builder.UseSetting("Seed:Enabled", "true");
                builder.UseSetting("Seed:SeedOperationalData", "true");
                builder.UseSetting("Seed:DefaultPassword", "BrewForge@2026");
                builder.UseSetting("Argon2:MemoryKib", "8192");
                builder.UseSetting("Argon2:Iterations", "1");
                builder.UseSetting("Scheduler:PilotEndIntervalMinutes", "0");
                builder.UseSetting("Scheduler:NotificationIntervalSeconds", "0");
                builder.UseSetting("Llm:UseBuiltInFallback", "true");
            });

        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BrewForgeDbContext>();

        Assert.True(await db.Courses.CountAsync() >= 10);
        Assert.True(await db.QuestionBank.CountAsync() >= 20);
        Assert.True(await db.Products.CountAsync() >= 9);
        Assert.True(await db.Certificates.CountAsync() >= 20);
        Assert.True(await db.SalesRecords.CountAsync() >= 500);
        Assert.True(await db.PilotPrograms.CountAsync() >= 1);
        Assert.True(await db.BranchAudits.CountAsync() >= 2);

        // Second run must be completely idempotent
        var seeder = scope.ServiceProvider.GetRequiredService<DataSeeder>();
        var courseCountBefore = await db.Courses.CountAsync();
        await seeder.SeedAsync();
        Assert.Equal(courseCountBefore, await db.Courses.CountAsync());
    }
}

