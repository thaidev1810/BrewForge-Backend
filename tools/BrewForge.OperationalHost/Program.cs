using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net.Http.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Domain.Identity;

// Local test utility: unique test DB, real HTTP, real business services, external
// delivery/model adapters replaced by the existing integration-test factory.
// No credentials enter the manifest, CLI arguments or logs.
var root = Path.GetFullPath(args[0]);
Directory.SetCurrentDirectory(AppContext.BaseDirectory); // MVC's generated content-root manifest is relative to the runner.
var frontend = Path.Combine(root, "frontend");
var state = Path.Combine(frontend, "e2e-private");
Directory.CreateDirectory(state);
await using var factory = new BrewForgeApiFactory();
var resume = args.Length > 1 && args[1] == "retest-resume";
var retest = args.Length > 1 && args[1] is "retest" or "retest-resume";
var apiPort = retest ? 5115 : 5114; var frontendPort = retest ? 5177 : 5176;
var prefix = retest ? "retest-20261125" : "operations";
factory.EnableBrowserHost(apiPort, frontendPort);
var manifestPath = Path.Combine(state, prefix + "-host-20261125.json");
JsonDocument? retained = null;
if (resume)
{
    retained = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
    var old = retained.RootElement;
    if (old.GetProperty("api").GetString() != "http://localhost:5115/api/v1" || old.GetProperty("frontend").GetString() != "http://localhost:5177" || old.GetProperty("environment").GetString() != "Testing" || !old.GetProperty("retained").GetBoolean())
        throw new InvalidOperationException("The retained manifest does not identify this isolated host.");
    factory.AttachRetainedBrowserDatabase(old.GetProperty("database").GetString()!, old.GetProperty("storage").GetString()!);
    File.Copy(manifestPath, Path.Combine(state, prefix + "-host-before-resume-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ".json"));
}
Console.WriteLine("OPERATIONS_HOST_ALLOCATED database=" + factory.TestDatabaseName + " storage=" + factory.VideoRoot);
await factory.InitializeAsync();
var runId = resume ? retained!.RootElement.GetProperty("runId").GetString()! : "OPS_20261125_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
var password = "T!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(18)) + "9a";
var credentialResets = 0;
if (resume)
{
    using var ledger = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(state, prefix + "-product-20261125.json")));
    var owner = ledger.RootElement.GetProperty("runId").GetString()!;
    if (!owner.StartsWith(runId + "_", StringComparison.Ordinal)) throw new InvalidOperationException("Retained fixture run ownership does not match.");
    using var admin = await factory.ClientForAsync(TestUsers.Admin);
    var index = 0;
    foreach (var entry in ledger.RootElement.GetProperty("users").EnumerateArray())
    {
        var id = entry.GetProperty("id").GetInt64();
        using var account = JsonDocument.Parse(await admin.GetStringAsync("/api/v1/users/" + id));
        var user = account.RootElement;
        var expected = "pd" + owner.Split('_').Last() + (index == 2 ? "_scope" : "_u" + index);
        if (user.GetProperty("username").GetString() != expected || !user.GetProperty("fullName").GetString()!.StartsWith(owner, StringComparison.Ordinal) || user.GetProperty("role").GetString() != "TRAINER" || user.GetProperty("status").GetString() != "ACTIVE")
            throw new InvalidOperationException("Retained user is not an active fixture-owned trainer; no role/status override is permitted.");
        using var updated = await admin.PutAsJsonAsync("/api/v1/users/" + id, new
        {
            username = expected, email = user.GetProperty("email").GetString(), fullName = user.GetProperty("fullName").GetString(),
            role = "TRAINER", branchId = user.GetProperty("branchId").ValueKind == JsonValueKind.Null ? (long?)null : user.GetProperty("branchId").GetInt64(), password,
        });
        if (!updated.IsSuccessStatusCode) throw new InvalidOperationException("Fixture credential restoration failed through the official user API.");
        index++; credentialResets++;
    }
}
var manifest = new { runId, database = factory.TestDatabaseName, api = "http://localhost:" + apiPort + "/api/v1", frontend = "http://localhost:" + frontendPort, environment = "Testing", retained = true, resumed = resume, initializeDatabaseOnStartup = !resume, seedOnStartup = !resume, credentialResets, storage = factory.VideoRoot, apiSha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BrewForge.Api.dll")))), infrastructureSha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BrewForge.Infrastructure.dll")))), applicationSha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BrewForge.Application.dll")))) };
File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest));
retained?.Dispose();
var viteInfo = new ProcessStartInfo("node") { WorkingDirectory = frontend, UseShellExecute = false, CreateNoWindow = true };
foreach (var arg in new[] { "node_modules/vite/bin/vite.js", "--host", "localhost", "--port", frontendPort.ToString(), "--strictPort" }) viteInfo.ArgumentList.Add(arg);
viteInfo.Environment["VITE_API_BASE_URL"] = manifest.api;
using var vite = Process.Start(viteInfo)!;
using var http = new HttpClient();
for (var attempt = 0; attempt < 100; attempt++)
{
    if (vite.HasExited) throw new InvalidOperationException("Isolated frontend could not start; existing listeners are not reused.");
    try { if ((await http.GetAsync(manifest.frontend)).IsSuccessStatusCode) break; } catch (HttpRequestException) { }
    await Task.Delay(200);
}
Console.WriteLine("OPERATIONS_HOST_READY " + JsonSerializer.Serialize(manifest));
var commandFile = Path.Combine(state,prefix + "-command.json");
string? last = null;
try
{
    while (!vite.HasExited)
    {
        if (File.Exists(commandFile))
        {
            var raw = await File.ReadAllTextAsync(commandFile);
            if (raw != last)
            {
                Command? command;
                try { command = JsonSerializer.Deserialize<Command>(raw); }
                catch (JsonException) { await Task.Delay(100); continue; }
                if (command is null) { await Task.Delay(100); continue; }
                last = raw;
                if (!Regex.IsMatch(command.Id, "^[a-zA-Z0-9_-]+$")) throw new InvalidOperationException("Only safe command identifiers are accepted.");
                if (command.Specs.Length == 0 || command.Specs.Any(s => !Regex.IsMatch(s,"^[a-zA-Z0-9_-]+$"))) throw new InvalidOperationException("Only test-name filters are accepted.");
                var ledgerPath = Path.Combine(state, prefix + "-product-20261125.json");
                if (File.Exists(ledgerPath))
                {
                    using var ledger = JsonDocument.Parse(await File.ReadAllTextAsync(ledgerPath));
                    if (!ledger.RootElement.GetProperty("runId").GetString()!.StartsWith(runId + "_", StringComparison.Ordinal))
                        throw new InvalidOperationException("The existing ledger belongs to another retained operational host. Preserve its files and select a fresh ledger before starting a new run.");
                }
                var info = new ProcessStartInfo("node") { WorkingDirectory = frontend, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { "node_modules/@playwright/test/cli.js", "test", "--config", "playwright.merge-review.config.ts", "--output", "merge-live-test-results" }.Concat(command.Specs)) info.ArgumentList.Add(arg);
                info.Environment["E2E_BASE_URL"] = manifest.frontend;
                info.Environment["E2E_APPROVED_API_BASE_URL"] = manifest.api;
                info.Environment["E2E_USE_ISOLATED_HOST"] = "true";
                info.Environment["E2E_OPERATIONS_PREFIX"] = prefix;
                info.Environment["E2E_OPERATIONAL_HOST_MANIFEST"] = "e2e-private/" + prefix + "-host-20261125.json";
                info.Environment["E2E_ASSERTIONS_ONLY"] = "true";
                if (retest) info.Environment["E2E_VERIFY_COURSE_HOSTING"] = "true";
                info.Environment["E2E_ALLOW_BUSINESS_WRITES"] = "true";
                info.Environment["E2E_NEW_TEST_PASSWORD"] = password;
                info.Environment["E2E_PRODUCT_LEDGER"] = "e2e-private/" + prefix + "-product-20261125.json";
                info.Environment["E2E_PRODUCT_OPERATIONS"] = "e2e-private/" + prefix + "-product-20261125-operations.json";
                info.Environment["E2E_PRODUCT_RUN_PREFIX"] = runId + "_";
                info.Environment["E2E_EXPECTED_BE_COMMIT"] = "cfcd67f708ebd856237609506624d5de21ac2830";
                foreach (var role in Enum.GetValues<RoleName>())
                {
                    var code = Regex.Replace(role.ToString(), "(?<!^)([A-Z])", "_$1").ToUpperInvariant();
                    info.Environment[$"E2E_{code}_USERNAME"] = TestUsers.For(role);
                    info.Environment[$"E2E_{code}_PASSWORD"] = BrewForgeApiFactory.SeedPassword;
                }
                using var process = Process.Start(info)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                await File.WriteAllTextAsync(Path.Combine(state,prefix + "-browser-" + command.Id + ".log"), await stdout + await stderr);
                Console.WriteLine($"OPERATIONS_TESTS_FINISHED id={command.Id} exit={process.ExitCode}");
            }
        }
        await Task.Delay(300);
    }
}
finally { if (!vite.HasExited) vite.Kill(entireProcessTree: true); }

internal sealed record Command(string Id, string[] Specs);
