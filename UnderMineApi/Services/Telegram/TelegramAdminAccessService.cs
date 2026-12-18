using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Services.Telegram;

/// <summary>Stable error envelope for the internal Telegram admin API.</summary>
public sealed class TelegramAdminException : Exception
{
    public TelegramAdminException(int statusCode, string errorCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public int StatusCode { get; }
    public string ErrorCode { get; }
}

public sealed record TelegramAdminActor(
    long UserId,
    string Username,
    string RealName,
    string Role,
    IReadOnlySet<string> Permissions)
{
    public bool IsAdmin => string.Equals(Role, Roles.Admin, StringComparison.OrdinalIgnoreCase);

    public bool HasPermission(string permission) =>
        IsAdmin || Permissions.Contains(permission);
}

/// <summary>
/// Resolves an acting Telegram moderator/administrator once for every internal admin endpoint:
/// links the Telegram account, rejects missing/banned accounts, evaluates role permissions and
/// provides the shared role-hierarchy rules.
/// </summary>
public sealed class TelegramAdminAccessService
{
    private readonly AppDbContext _context;
    private readonly IUserAccessService _access;
    private readonly IPermissionService _permissions;

    public TelegramAdminAccessService(
        AppDbContext context,
        IUserAccessService access,
        IPermissionService permissions)
    {
        _context = context;
        _access = access;
        _permissions = permissions;
    }

    public static int RoleRank(string? role) => (role ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        Roles.Admin => 3,
        Roles.Moderator => 2,
        Roles.User => 1,
        _ => 0
    };

    public static void EnsureCanModerate(TelegramAdminActor actor, long targetUserId, string? targetRole)
    {
        if (targetUserId == actor.UserId)
        {
            throw new TelegramAdminException(
                StatusCodes.Status400BadRequest,
                "CANNOT_MODERATE_SELF",
                "You cannot moderate your own account.");
        }

        if (!actor.IsAdmin && RoleRank(targetRole) >= RoleRank(actor.Role))
        {
            throw new TelegramAdminException(
                StatusCodes.Status403Forbidden,
                "FORBIDDEN",
                "You cannot moderate an account with an equal or higher role.");
        }
    }

    public static (bool CanBan, bool CanUnban) GetModerationActions(
        TelegramAdminActor actor,
        long targetUserId,
        string? targetRole,
        bool isBanned)
    {
        if (targetUserId == actor.UserId)
            return (false, false);

        if (!actor.IsAdmin && RoleRank(targetRole) >= RoleRank(actor.Role))
            return (false, false);

        return isBanned ? (false, true) : (true, false);
    }

    public async Task<TelegramAdminActor> ResolveAsync(
        long actorTelegramId,
        string? requiredPermission = null,
        bool requireAdminRole = false,
        CancellationToken cancellationToken = default)
    {
        if (actorTelegramId <= 0)
        {
            throw new TelegramAdminException(
                StatusCodes.Status400BadRequest,
                "INVALID_REQUEST",
                "actorTelegramId must be positive.");
        }

        var user = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(u => u.TelegramId == actorTelegramId)
            .Select(u => new { u.Id, u.Username, u.RealName })
            .FirstOrDefaultAsync(cancellationToken);

        if (user == null)
        {
            throw new TelegramAdminException(
                StatusCodes.Status404NotFound,
                "USER_NOT_FOUND",
                "No user is linked to this Telegram account.");
        }

        var snapshot = await _access.GetSnapshotAsync(user.Id, cancellationToken);
        if (!snapshot.Exists)
        {
            throw new TelegramAdminException(
                StatusCodes.Status404NotFound,
                "USER_NOT_FOUND",
                "The linked account no longer exists.");
        }

        if (snapshot.Ban.IsBanned)
        {
            throw new TelegramAdminException(
                StatusCodes.Status403Forbidden,
                "ACCOUNT_BANNED",
                "This account is banned.");
        }

        var role = (snapshot.Role ?? string.Empty).Trim().ToLowerInvariant();
        var isAdmin = string.Equals(role, Roles.Admin, StringComparison.OrdinalIgnoreCase);
        HashSet<string> permissions;
        if (isAdmin)
        {
            permissions = Permissions.AllKeys.ToHashSet(StringComparer.Ordinal);
        }
        else
        {
            var granted = await _permissions.GetPermissionsAsync(role, cancellationToken);
            permissions = granted
                .Where(Permissions.AllKeys.Contains)
                .ToHashSet(StringComparer.Ordinal);
        }

        if (requireAdminRole && !isAdmin)
        {
            throw new TelegramAdminException(
                StatusCodes.Status403Forbidden,
                "FORBIDDEN",
                "Administrator role is required.");
        }

        if (!string.IsNullOrWhiteSpace(requiredPermission) &&
            !isAdmin &&
            !permissions.Contains(requiredPermission))
        {
            throw new TelegramAdminException(
                StatusCodes.Status403Forbidden,
                "FORBIDDEN",
                "Insufficient permissions.");
        }

        return new TelegramAdminActor(
            user.Id,
            user.Username,
            user.RealName,
            role,
            permissions);
    }

    public async Task<TelegramAdminActor> ResolveAnyAdminAsync(
        long actorTelegramId,
        CancellationToken cancellationToken = default)
    {
        var actor = await ResolveAsync(actorTelegramId, cancellationToken: cancellationToken);
        if (!actor.IsAdmin && actor.Permissions.Count == 0)
        {
            throw new TelegramAdminException(
                StatusCodes.Status403Forbidden,
                "FORBIDDEN",
                "No administrative permissions.");
        }
        return actor;
    }
}
