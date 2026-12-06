using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Api.Tests.Slice1;

/// <summary>SF-02: API contract section 2.</summary>
[Collection(ApiCollection.Name)]
public sealed class AuthTests(BrewForgeApiFactory factory)
{
    private const string Login = "/api/v1/auth/login";
    private const string Refresh = "/api/v1/auth/refresh";
    private const string Logout = "/api/v1/auth/logout";
    private const string Me = "/api/v1/auth/me";

    [Fact]
    public async Task Login_returns_both_tokens_and_the_user()
    {
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(Login,
            new { username = TestUsers.Trainee, password = BrewForgeApiFactory.SeedPassword });

        var body = await response.ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(string.IsNullOrEmpty(body.GetProperty("accessToken").GetString()));
        Assert.False(string.IsNullOrEmpty(body.GetProperty("refreshToken").GetString()));
        var user = body.GetProperty("user");
        Assert.Equal(TestUsers.Trainee, user.GetProperty("username").GetString());
        Assert.Equal("TRAINEE", user.GetProperty("role").GetString());
        Assert.False(user.TryGetProperty("passwordHash", out _));
        Assert.False(user.TryGetProperty("password", out _));
    }

    [Fact]
    public async Task Access_token_carries_the_claims_of_the_contract()
    {
        var b01 = await factory.BranchIdAsync("B01");
        var traineeId = await factory.UserIdAsync(TestUsers.Trainee);

        var trainee = DecodePayload((await factory.LoginAsync(TestUsers.Trainee)).AccessToken);
        var manager = DecodePayload((await factory.LoginAsync(TestUsers.RdManager)).AccessToken);

        Assert.Equal(traineeId.ToString(), trainee.GetProperty("sub").GetString());
        Assert.Equal(TestUsers.Trainee, trainee.GetProperty("username").GetString());
        Assert.Equal("TRAINEE", trainee.GetProperty("role").GetString());
        Assert.Equal(b01, trainee.GetProperty("branchId").GetInt64());
        Assert.True(trainee.GetProperty("exp").GetInt64() > DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        // A head-office role carries no branch.
        Assert.Equal("RD_MANAGER", manager.GetProperty("role").GetString());
        Assert.False(manager.TryGetProperty("branchId", out var branch) && branch.ValueKind != JsonValueKind.Null);
    }

    [Theory]
    [InlineData(TestUsers.Admin, "wrong-password")]
    [InlineData("nobody-by-this-name", BrewForgeApiFactory.SeedPassword)]
    public async Task Login_with_bad_credentials_is_401_in_the_error_envelope(string username, string password)
    {
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(Login, new { username, password });

        await response.ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Login_without_a_password_is_400_naming_the_field()
    {
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(Login, new { username = TestUsers.Admin });

        var envelope = await response.ShouldBeErrorAsync(HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.Contains("password", envelope.DetailFields());
    }

    [Fact]
    public async Task Me_returns_the_caller_with_role_and_permissions()
    {
        using var client = await factory.ClientForAsync(TestUsers.RdManager);

        var body = await (await client.GetAsync(Me)).ShouldBeAsync(HttpStatusCode.OK);

        Assert.Equal(TestUsers.RdManager, body.GetProperty("username").GetString());
        Assert.Equal("RD_MANAGER", body.GetProperty("role").GetString());
        var permissions = body.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()).ToList();
        Assert.Contains("recipes.release", permissions);
        Assert.DoesNotContain("users.manage", permissions);
    }

    [Fact]
    public async Task Roles_lists_every_role_with_its_permissions_to_any_authenticated_caller()
    {
        // A trainee is the least-privileged role: that it can read confirms the catalogue is open to all.
        using var client = await factory.ClientForAsync(TestUsers.Trainee);

        var body = await (await client.GetAsync("/api/v1/roles")).ShouldBeAsync(HttpStatusCode.OK);

        var roles = body.EnumerateArray().ToDictionary(r => r.GetProperty("role").GetString()!,
            r => r.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()).ToList());
        Assert.Equal(8, roles.Count);
        Assert.Contains("users.manage", roles["ADMIN"]);
        Assert.Contains("recipes.release", roles["RD_MANAGER"]);
        Assert.Equal(["branches.read", "learning.own", "skills.read"], roles["TRAINEE"].Order());
    }

    [Fact]
    public async Task Request_without_a_token_is_401_in_the_error_envelope()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync(Me);

        await response.ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Contains(response.Headers.WwwAuthenticate, header => header.Scheme == "Bearer");
    }

    [Fact]
    public async Task Login_while_a_branch_session_is_open_finds_an_account_of_another_branch()
    {
        // The web app switches account while the old bearer token is still attached;
        // the trainee's branch filter must not hide the head-office trainer being signed into.
        using var client = await factory.ClientForAsync(TestUsers.Trainee);

        var response = await client.PostAsJsonAsync(Login,
            new { username = TestUsers.Trainer, password = BrewForgeApiFactory.SeedPassword });

        var body = await response.ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(TestUsers.Trainer, body.GetProperty("user").GetProperty("username").GetString());
    }

    [Fact]
    public async Task Request_with_a_tampered_token_is_401()
    {
        var token = (await factory.LoginAsync(TestUsers.Trainee)).AccessToken;
        var parts = token.Split('.');
        // Promote the trainee to ADMIN and keep the original signature.
        var forgedPayload = Encoding.UTF8.GetString(Base64Url(parts[1])).Replace("TRAINEE", "ADMIN");
        var forged = $"{parts[0]}.{Convert.ToBase64String(Encoding.UTF8.GetBytes(forgedPayload)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.{parts[2]}";

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", forged);

        await (await client.GetAsync("/api/v1/users")).ShouldBeErrorAsync(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Refresh_issues_a_new_pair_and_the_old_refresh_token_stops_working()
    {
        using var client = factory.CreateClient();
        var first = await factory.LoginAsync(TestUsers.Trainer);

        var refreshed = await (await client.PostAsJsonAsync(Refresh, new { refreshToken = first.RefreshToken }))
            .ShouldBeAsync(HttpStatusCode.OK);
        var newAccess = refreshed.GetProperty("accessToken").GetString()!;
        var newRefresh = refreshed.GetProperty("refreshToken").GetString()!;

        Assert.NotEqual(first.RefreshToken, newRefresh);

        // The new access token works.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", newAccess);
        await (await client.GetAsync(Me)).ShouldBeAsync(HttpStatusCode.OK);

        // The rotated token is spent; the new one is good exactly once more.
        await (await client.PostAsJsonAsync(Refresh, new { refreshToken = first.RefreshToken }))
            .ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await (await client.PostAsJsonAsync(Refresh, new { refreshToken = newRefresh }))
            .ShouldBeAsync(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Two_refreshes_of_the_same_token_at_once_yield_one_new_session_and_one_401()
    {
        using var client = factory.CreateClient();
        var session = await factory.LoginAsync(TestUsers.Trainer);

        // The same refresh token is presented twice at the same moment (a double-submit or a retry).
        var responses = await Task.WhenAll(
            client.PostAsJsonAsync(Refresh, new { refreshToken = session.RefreshToken }),
            client.PostAsJsonAsync(Refresh, new { refreshToken = session.RefreshToken }));

        // Single-use holds under the race: exactly one gets a new pair, the other is refused.
        var statuses = responses.Select(r => r.StatusCode).OrderBy(s => s).ToArray();
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Unauthorized], statuses);
        Assert.False(string.IsNullOrEmpty((await responses.Single(r => r.StatusCode == HttpStatusCode.OK).JsonAsync())
            .GetProperty("refreshToken").GetString()));
        await responses.Single(r => r.StatusCode == HttpStatusCode.Unauthorized)
            .ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");

        // The token is spent either way: presenting it a third time is still refused.
        await (await client.PostAsJsonAsync(Refresh, new { refreshToken = session.RefreshToken }))
            .ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Logout_revokes_the_refresh_token()
    {
        var session = await factory.LoginAsync(TestUsers.Auditor);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        await (await client.PostAsJsonAsync(Logout, new { refreshToken = session.RefreshToken }))
            .ShouldBeAsync(HttpStatusCode.NoContent);

        await (await client.PostAsJsonAsync(Refresh, new { refreshToken = session.RefreshToken }))
            .ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Two_logouts_of_the_same_token_at_once_both_succeed_and_neither_is_a_500()
    {
        var session = await factory.LoginAsync(TestUsers.Auditor);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        // A double-click on "log out": both race to revoke the same refresh token.
        var responses = await Task.WhenAll(
            client.PostAsJsonAsync(Logout, new { refreshToken = session.RefreshToken }),
            client.PostAsJsonAsync(Logout, new { refreshToken = session.RefreshToken }));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.NoContent, response.StatusCode));
        await (await client.PostAsJsonAsync(Refresh, new { refreshToken = session.RefreshToken }))
            .ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Logout_with_another_users_refresh_token_is_403()
    {
        var mine = await factory.LoginAsync(TestUsers.Trainee);
        var theirs = await factory.LoginAsync(TestUsers.Trainer);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", mine.AccessToken);

        await (await client.PostAsJsonAsync(Logout, new { refreshToken = theirs.RefreshToken }))
            .ShouldBeErrorAsync(HttpStatusCode.Forbidden, "MSG-E01");
    }

    [Fact]
    public async Task The_two_token_kinds_are_not_interchangeable()
    {
        var session = await factory.LoginAsync(TestUsers.Trainee);
        using var client = factory.CreateClient();

        // A refresh token is not a bearer token...
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.RefreshToken);
        await (await client.GetAsync(Me)).ShouldBeErrorAsync(HttpStatusCode.Unauthorized);

        // ...and an access token cannot be refreshed.
        await (await client.PostAsJsonAsync(Refresh, new { refreshToken = session.AccessToken }))
            .ShouldBeErrorAsync(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Passwords_are_stored_as_argon2id_hashes()
    {
        var hashes = await factory.WithDbAsync(db => db.Users.Select(u => u.PasswordHash).ToListAsync());

        Assert.NotEmpty(hashes);
        Assert.All(hashes, hash =>
        {
            Assert.StartsWith("$argon2id$v=19$", hash);
            Assert.DoesNotContain(BrewForgeApiFactory.SeedPassword, hash);
        });
        // Each hash has its own salt, so equal passwords do not produce equal hashes.
        Assert.Equal(hashes.Count, hashes.Distinct().Count());
    }

    [Fact]
    public async Task G_11_a_locked_account_is_refused_at_once_even_with_a_still_valid_access_token()
    {
        using var admin = await factory.ClientForAsync(TestUsers.Admin);
        var newcomer = await NewTraineeAsync(admin);
        using var client = await AuthedClientAsync(newcomer);

        // The token still has fifteen minutes to run, but deactivating the account refuses the next request.
        await (await admin.PostAsync($"/api/v1/users/{newcomer.Id}/deactivate", null)).ShouldBeAsync(HttpStatusCode.OK);
        await (await client.GetAsync(Me)).ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task G_11_a_role_change_invalidates_a_token_minted_with_the_old_role()
    {
        using var admin = await factory.ClientForAsync(TestUsers.Admin);
        var newcomer = await NewTraineeAsync(admin);
        using var client = await AuthedClientAsync(newcomer);

        // The admin changes the account's role (to a head-office one, so its branch clears too).
        await (await admin.PutAsJsonAsync($"/api/v1/users/{newcomer.Id}", new
        {
            email = $"{newcomer.Username}@brewforge.local", fullName = "Session Test", role = "TRAINER",
            branchId = (long?)null,
        })).ShouldBeAsync(HttpStatusCode.OK);
        await (await client.GetAsync(Me)).ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task G_11_a_branch_change_invalidates_a_token_minted_for_the_old_branch()
    {
        using var admin = await factory.ClientForAsync(TestUsers.Admin);
        var newcomer = await NewTraineeAsync(admin);
        using var client = await AuthedClientAsync(newcomer);

        // The trainee is moved to another branch; the token minted for B01 no longer matches.
        await (await admin.PutAsJsonAsync($"/api/v1/users/{newcomer.Id}", new
        {
            email = $"{newcomer.Username}@brewforge.local", fullName = "Session Test", role = "TRAINEE",
            branchId = await factory.BranchIdAsync("B02"),
        })).ShouldBeAsync(HttpStatusCode.OK);
        await (await client.GetAsync(Me)).ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task G_11_a_password_reset_ends_the_old_sessions()
    {
        using var admin = await factory.ClientForAsync(TestUsers.Admin);
        var newcomer = await NewTraineeAsync(admin);
        using var client = await AuthedClientAsync(newcomer);

        // Role and branch are unchanged; only the password is reset, which still ends the session.
        await (await admin.PutAsJsonAsync($"/api/v1/users/{newcomer.Id}", new
        {
            email = $"{newcomer.Username}@brewforge.local", fullName = "Session Test", role = "TRAINEE",
            branchId = await factory.BranchIdAsync("B01"), password = "A-New-Test-Passw0rd",
        })).ShouldBeAsync(HttpStatusCode.OK);
        await (await client.GetAsync(Me)).ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task G_11_a_password_reset_also_ends_the_refresh_token()
    {
        using var admin = await factory.ClientForAsync(TestUsers.Admin);
        var newcomer = await NewTraineeAsync(admin);
        var session = await factory.LoginAsync(newcomer.Username, newcomer.Password);

        await (await admin.PutAsJsonAsync($"/api/v1/users/{newcomer.Id}", new
        {
            email = $"{newcomer.Username}@brewforge.local", fullName = "Session Test", role = "TRAINEE",
            branchId = await factory.BranchIdAsync("B01"), password = "A-New-Test-Passw0rd",
        })).ShouldBeAsync(HttpStatusCode.OK);

        // The refresh token minted before the reset cannot mint a fresh session after it.
        using var client = factory.CreateClient();
        await (await client.PostAsJsonAsync(Refresh, new { refreshToken = session.RefreshToken }))
            .ShouldBeErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    private async Task<(long Id, string Username, string Password)> NewTraineeAsync(HttpClient admin)
    {
        var name = $"g11{Guid.NewGuid():N}"[..14];
        const string password = "Another-Test-Passw0rd";
        var created = await (await admin.PostAsJsonAsync("/api/v1/users", new
        {
            username = name, email = $"{name}@brewforge.local", password, fullName = "Session Test",
            role = "TRAINEE", branchId = await factory.BranchIdAsync("B01"),
        })).ShouldBeAsync(HttpStatusCode.Created);
        return (created.GetProperty("id").GetInt64(), name, password);
    }

    // A client bearing the newcomer's access token, confirmed working before the change under test.
    private async Task<HttpClient> AuthedClientAsync((long Id, string Username, string Password) newcomer)
    {
        var token = (await factory.LoginAsync(newcomer.Username, newcomer.Password)).AccessToken;
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await (await client.GetAsync(Me)).ShouldBeAsync(HttpStatusCode.OK);
        return client;
    }

    private static JsonElement DecodePayload(string jwt) =>
        JsonSerializer.Deserialize<JsonElement>(Base64Url(jwt.Split('.')[1]));

    private static byte[] Base64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }
}
