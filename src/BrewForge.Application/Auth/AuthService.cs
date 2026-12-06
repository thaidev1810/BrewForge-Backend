using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Application.Users;
using BrewForge.Domain.Common;
using BrewForge.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Auth;

public sealed record LoginRequest(string? Username, string? Password);

public sealed record RefreshRequest(string? RefreshToken);

public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);

public sealed record LoginResponse(string AccessToken, string RefreshToken, UserDto User);

public sealed record MeResponse(long Id, string Username, string Email, string FullName, RoleName Role,
    long? BranchId, UserStatus Status, IReadOnlyList<string> Permissions);

/// <summary>SF-02: login, token refresh with rotation, logout and the caller's own profile.</summary>
public sealed class AuthService(IBrewForgeDbContext db, IPasswordHasher hasher, ITokenService tokens,
    ICurrentUser currentUser)
{
    // Verified against when the username is unknown, so that a wrong username
    // and a wrong password take about the same time to refuse.
    private readonly Lazy<string> _decoyHash = new(() => hasher.Hash("decoy-password-never-matches"));

    private static readonly IReadOnlyDictionary<string, string> UsernameAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["barista"] = "trainee",
            ["rd_staff"] = "rdspec",
            ["rd_specialist"] = "rdspec",
            ["rd_manager"] = "rdmanager",
            ["training_manager"] = "trainingmgr",
            ["branch_manager"] = "branchmgr",
            ["quality_auditor"] = "auditor"
        };

    public async Task<LoginResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        new FieldErrors()
            .Required("username", request.Username)
            .Required("password", request.Password)
            .ThrowIfAny();

        var username = request.Username!.Trim();
        // Signing in identifies a user before any scope applies: the branch filter of a
        // session that is still open in the browser must not hide the account being signed into.
        var user = await db.Users.IgnoreQueryFilters().Include(u => u.Role)
            .SingleOrDefaultAsync(u => u.Username == username, cancellationToken);

        if (user is null && UsernameAliases.TryGetValue(username, out var mappedUsername))
        {
            user = await db.Users.IgnoreQueryFilters().Include(u => u.Role)
                .SingleOrDefaultAsync(u => u.Username == mappedUsername, cancellationToken);
        }

        var passwordMatches = hasher.Verify(request.Password!, user?.PasswordHash ?? _decoyHash.Value);
        if (user is null || !passwordMatches || !user.IsActive)
        {
            throw DomainException.Unauthenticated("The username or password is incorrect.");
        }

        var issued = tokens.Issue(user);
        db.Audit(AuditEntities.User, () => user.Id, AuditActions.Login,
            new { refreshTokenId = issued.RefreshTokenId }, actorUserId: user.Id);
        await db.SaveChangesAsync(cancellationToken);

        return new LoginResponse(issued.AccessToken, issued.RefreshToken, UserDto.From(user));
    }

    /// <summary>
    /// Exchanges a refresh token for a new pair. The presented token is revoked
    /// in the same transaction, so each refresh token works once.
    /// </summary>
    public async Task<LoginResponse> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken)
    {
        new FieldErrors().Required("refreshToken", request.RefreshToken).ThrowIfAny();

        var claims = tokens.ReadRefreshToken(request.RefreshToken);
        if (claims is null || await IsRevokedAsync(claims.TokenId, cancellationToken))
        {
            throw DomainException.Unauthenticated("The refresh token is invalid, expired or revoked.");
        }

        var user = await db.Users.IgnoreQueryFilters().Include(u => u.Role)
            .SingleOrDefaultAsync(u => u.Id == claims.UserId, cancellationToken);
        if (user is null || !user.IsActive)
        {
            throw DomainException.Unauthenticated("The account is no longer active.");
        }

        var issued = tokens.Issue(user);
        db.Audit(AuditEntities.RefreshToken, () => claims.TokenId, AuditActions.Revoke,
            new { reason = "ROTATED", replacedBy = issued.RefreshTokenId }, actorUserId: user.Id);
        await db.SaveChangesAsync(cancellationToken);

        return new LoginResponse(issued.AccessToken, issued.RefreshToken, UserDto.From(user));
    }

    /// <summary>Revokes the caller's refresh token. Safe to repeat.</summary>
    public async Task LogoutAsync(RefreshRequest request, CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();

        var claims = tokens.ReadRefreshToken(request.RefreshToken);
        if (claims is null) return; // nothing usable to revoke
        if (claims.UserId != userId) throw DomainException.Forbidden();
        if (await IsRevokedAsync(claims.TokenId, cancellationToken)) return;

        db.Audit(AuditEntities.RefreshToken, () => claims.TokenId, AuditActions.Revoke, new { reason = "LOGOUT" });
        db.Audit(AuditEntities.User, () => userId, AuditActions.Logout);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<MeResponse> MeAsync(CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();
        var user = await db.Users.AsNoTracking().Include(u => u.Role)
            .SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || !user.IsActive)
        {
            throw DomainException.Unauthenticated("The account is no longer active.");
        }

        return new MeResponse(user.Id, user.Username, user.Email, user.FullName, user.Role.RoleName,
            user.BranchId, user.Status, user.Role.Permissions);
    }

    public async Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        new FieldErrors()
            .Required("currentPassword", request.CurrentPassword)
            .Check(request.NewPassword is { Length: >= UserService.MinPasswordLength and <= UserService.MaxPasswordLength },
                "newPassword", $"must be between {UserService.MinPasswordLength} and {UserService.MaxPasswordLength} characters")
            .ThrowIfAny();

        var userId = currentUser.RequireUserId();
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId, cancellationToken)
            ?? throw DomainException.Unauthenticated("The account is no longer active.");
        if (!user.IsActive)
        {
            throw DomainException.Unauthenticated("The account is no longer active.");
        }
        if (!hasher.Verify(request.CurrentPassword!, user.PasswordHash))
        {
            throw DomainException.Validation("The current password is incorrect.",
                new ErrorDetail("currentPassword", "is incorrect"));
        }

        user.ChangePasswordHash(hasher.Hash(request.NewPassword!));
        db.Audit(AuditEntities.User, () => user.Id, AuditActions.ChangePassword);
        await db.SaveChangesAsync(cancellationToken);
    }

    private Task<bool> IsRevokedAsync(long tokenId, CancellationToken cancellationToken) =>
        db.AuditLogs.AnyAsync(a => a.EntityType == AuditEntities.RefreshToken && a.EntityId == tokenId
                                   && a.Action == AuditActions.Revoke, cancellationToken);
}
