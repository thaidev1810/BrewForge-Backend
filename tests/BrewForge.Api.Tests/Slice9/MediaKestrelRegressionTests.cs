using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Application.Quality;
using Npgsql;
using static BrewForge.Api.Tests.Infrastructure.AssessmentScenario;

namespace BrewForge.Api.Tests.Slice9;

public sealed class MediaKestrelRegressionTests
{
    [Fact]
    public async Task Final_media_build_accepts_streaming_clusters_and_rejects_fake_images_over_actual_Kestrel()
    {
        var configured = Environment.GetEnvironmentVariable("BREWFORGE_TEST_DB");
        if (!string.IsNullOrEmpty(configured))
        {
            var target = new NpgsqlConnectionStringBuilder(configured);
            Assert.True(target.Host is "localhost" or "127.0.0.1" or "::1", "Kestrel regression requires a loopback test database server.");
        }
        await using var factory = new BrewForgeApiFactory();
        factory.RetainStandaloneEvidence();
        factory.UseKestrel(0); // Real HTTP on an OS-assigned ephemeral port; never API5113.
        await factory.InitializeAsync();
        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        Assert.Equal("http", auditor.BaseAddress!.Scheme);
        Assert.True(auditor.BaseAddress.Port > 0 && auditor.BaseAddress.Port != 5113);
        var system = await (await auditor.GetAsync("/api/v1/system/info")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(system.GetProperty("ready").GetBoolean());
        Assert.Equal("Testing", system.GetProperty("environment").GetString());
        Assert.Equal(27, system.GetProperty("database").GetProperty("appliedScripts").GetInt32());
        using var form = new MultipartFormDataContent { { new ByteArrayContent([137,80,78,71,13,10,26,10,0,0,0,13]), "file", "fake.png" } };
        await (await auditor.PostAsync("/api/v1/branch-audits/evidence", form)).ShouldBeErrorAsync(HttpStatusCode.BadRequest);
        var learner = await factory.NewEligibleLearnerAsync();
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-practical.streaming.webm"));
        var stored = await (await factory.UploadPracticalVideoAsync(learner, fileName: "streaming.webm", content: bytes)).ShouldBeAsync(HttpStatusCode.Created);
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        using var response = await trainer.GetAsync("/api/v1/practical-videos/" + stored.GetProperty("id").GetInt64());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
        var directory = Environment.GetEnvironmentVariable("BREWFORGE_RETEST_EVIDENCE_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "final-kestrel-media.json"), JsonSerializer.Serialize(new
            {
                result = "PASS_ISOLATED", transport = "actual Kestrel HTTP", port = auditor.BaseAddress.Port,
                database = factory.TestDatabaseName, retained = true,
                schemaScripts = system.GetProperty("database").GetProperty("appliedScripts").GetInt32(),
                applicationSha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(typeof(EvidenceService).Assembly.Location))),
                bytes = bytes.Length, assertions = new[] { "fake image400", "streaming WebM17unknown-size clusters201", "stored bytes match" },
            }));
        }
    }
}
