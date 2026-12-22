using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Metrics;
using UnderMineApi.Models;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Services;

/// <summary>
/// Central Access Gate: evaluates role bypasses and active grants, owns the Access Gate
/// settings and manages manual grants. Access grants are read directly from the database so
/// revocation takes effect immediately on every replica.
/// </summary>
public sealed class AccessGateService : IAccessGateService
{
    private readonly AppDbContext _context;
    private readonly ConfigCacheService _cache;
    private readonly AdminAuditService _audit;
    private readonly ILogger<AccessGateService> _logger;

    public AccessGateService(
        AppDbContext context,
        ConfigCacheService cache,
        AdminAuditService audit,
        ILogger<AccessGateService> logger)
    {
        _context = context;
        _cache = cache;
        _audit = audit;
        _logger = logger;
    }

    public bool IsEnabled => _cache.AccessGateEnabled;
    public bool ProtectDownloads => _cache.AccessGateProtectDownloads;
    public bool ProtectCleanArchives => _cache.AccessGateProtectCleanArchives;

    public string Message =>
        string.IsNullOrWhiteSpace(_cache.AccessGateMessage)
            ? AccessGateDefaults.DefaultMessage
            : _cache.AccessGateMessage.Trim();

    public async Task<AccessGateCheckResult> CheckAsync(
        long? userId,
        long? telegramId,
        CancellationToken cancellationToken = default)
    {
        return await CheckAsync(userId, telegramId, null, cancellationToken);
    }

    public async Task<AccessGateCheckResult> CheckAsync(
        long? userId,
        long? telegramId,
        string? requiredScope,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
            return AccessGateCheckResult.Permit;

        var subject = await ResolveSubjectAsync(userId, telegramId, cancellationToken);
        if (subject.Ban != null)
            return subject.Ban;
        if (!subject.UserId.HasValue && !subject.TelegramId.HasValue)
            return Denied();
        if (string.Equals(subject.Role, Roles.Admin, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(subject.Role, Roles.Moderator, StringComparison.OrdinalIgnoreCase))
            return AccessGateCheckResult.Permit;

        var permissions = await GetPermissionsForSubjectAsync(subject, cancellationToken);
        if (string.IsNullOrWhiteSpace(requiredScope))
            return permissions.Count > 0 ? AccessGateCheckResult.Permit : Denied();
        return permissions.Contains(requiredScope, StringComparer.Ordinal)
            ? AccessGateCheckResult.Permit
            : Denied();
    }

    public Task<AccessGateCheckResult> CheckDefaultPermissionAsync(
        string permission,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
            return Task.FromResult(AccessGateCheckResult.Permit);
        return Task.FromResult(
            _cache.DefaultUserPermissions.Contains(permission, StringComparer.Ordinal)
                ? AccessGateCheckResult.Permit
                : Denied());
    }

    public async Task<List<string>> GetEffectivePermissionsAsync(
        long? userId,
        long? telegramId,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
            return UserPermissions.All.ToList();
        var subject = await ResolveSubjectAsync(userId, telegramId, cancellationToken);
        if (subject.Ban != null)
            return new List<string>();
        if (string.Equals(subject.Role, Roles.Admin, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(subject.Role, Roles.Moderator, StringComparison.OrdinalIgnoreCase))
            return UserPermissions.All.ToList();
        if (!subject.UserId.HasValue && !subject.TelegramId.HasValue)
            return new List<string>();
        return await GetPermissionsForSubjectAsync(subject, cancellationToken);
    }

    public async Task<bool> HasActiveGrantAsync(
        long? userId,
        long? telegramId,
        CancellationToken cancellationToken = default)
    {
        return await HasActiveGrantAsync(userId, telegramId, null, cancellationToken);
    }

    public async Task<bool> HasActiveGrantAsync(
        long? userId,
        long? telegramId,
        string? requiredScope,
        CancellationToken cancellationToken = default)
    {
        var hasUserId = userId is > 0;
        var hasTelegramId = telegramId is > 0;
        if (!hasUserId && !hasTelegramId)
            return false;

        var query = _context.AccessGrants
            .AsNoTracking()
            .Where(g => g.RevokedAt == null);

        if (hasUserId && hasTelegramId)
        {
            query = query.Where(g =>
                g.UserId == userId!.Value || g.TelegramId == telegramId!.Value);
        }
        else if (hasUserId)
        {
            query = query.Where(g => g.UserId == userId!.Value);
        }
        else
        {
            query = query.Where(g => g.TelegramId == telegramId!.Value);
        }

        var candidates = await query
            .Select(g => new { g.ExpiresAt, g.PermissionsJson })
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        return candidates.Any(g =>
            (!g.ExpiresAt.HasValue || g.ExpiresAt.Value > now) &&
            (string.IsNullOrWhiteSpace(requiredScope) ||
             UserPermissions.ParseStored(g.PermissionsJson, nullMeansAll: true)
                 .Contains(requiredScope, StringComparer.Ordinal)));
    }

    public async Task<int> AttachTelegramIdentityAsync(
        long userId,
        long telegramId,
        CancellationToken cancellationToken = default)
    {
        var grants = await _context.AccessGrants
            .Where(g => g.TelegramId == telegramId && g.UserId == null)
            .ToListAsync(cancellationToken);

        foreach (var grant in grants)
            grant.UserId = userId;

        var applications = await _context.RecruitmentApplications
            .Where(a => a.TelegramId == telegramId && a.UserId == null)
            .ToListAsync(cancellationToken);

        foreach (var application in applications)
            application.UserId = userId;

        return grants.Count;
    }

    public async Task<AccessGateSettingsDto> GetSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        var settings = await ReadSettingsAsync(cancellationToken);
        return settings;
    }

    public async Task<AccessGateSettingsDto> UpdateSettingsAsync(
        AccessGateSettingsUpdateDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw new AccessGateException(
                StatusCodes.Status400BadRequest,
                "INVALID_REQUEST",
                "Request body is required.");

        var current = await ReadSettingsAsync(cancellationToken);
        var message = request.Message == null
            ? current.Message
            : request.Message.Trim();

        if (string.IsNullOrWhiteSpace(message))
            message = AccessGateDefaults.DefaultMessage;

        if (message.Length > AccessGateDefaults.MaxMessageLength)
        {
            throw new AccessGateException(
                StatusCodes.Status400BadRequest,
                "INVALID_MESSAGE",
                $"message must be at most {AccessGateDefaults.MaxMessageLength} characters.");
        }

        List<string> defaultPermissions;
        try
        {
            defaultPermissions = request.DefaultPermissions == null
                ? current.DefaultPermissions
                : UserPermissions.Normalize(request.DefaultPermissions, nullMeansAll: false);
        }
        catch (ArgumentException ex)
        {
            throw new AccessGateException(
                StatusCodes.Status400BadRequest,
                "INVALID_PERMISSION",
                ex.Message);
        }

        await UpsertSettingAsync(AccessGateDefaults.EnabledSettingKey, request.Enabled ? "true" : "false", cancellationToken);
        await UpsertSettingAsync(AccessGateDefaults.ProtectDownloadsSettingKey, request.ProtectDownloads ? "true" : "false", cancellationToken);
        await UpsertSettingAsync(AccessGateDefaults.ProtectCleanArchivesSettingKey, request.ProtectCleanArchives ? "true" : "false", cancellationToken);
        await UpsertSettingAsync(
            AccessGateDefaults.DefaultPermissionsSettingKey,
            UserPermissions.Serialize(defaultPermissions) ?? "[]",
            cancellationToken);
        await UpsertSettingAsync(AccessGateDefaults.MessageSettingKey, message, cancellationToken);

        await _context.SaveChangesAsync(cancellationToken);

        var normalActor = NormalizeActor(actor);
        await _audit.LogAsync(
            normalActor,
            "update_access_gate_settings",
            "global_settings",
            null,
            $"enabled={(request.Enabled ? "true" : "false")}; defaultPermissions={string.Join(",", defaultPermissions)}; messageChars={message.Length}",
            cancellationToken);

        await _cache.RefreshAndNotifyAsync(cancellationToken);
        _logger.LogInformation(
            "Admin {Actor} updated Access Gate settings (enabled={Enabled}, protectDownloads={ProtectDownloads}, protectCleanArchives={ProtectCleanArchives}).",
            normalActor,
            request.Enabled,
            request.ProtectDownloads,
            request.ProtectCleanArchives);

        return new AccessGateSettingsDto
        {
            Enabled = request.Enabled,
            ProtectDownloads = request.ProtectDownloads,
            ProtectCleanArchives = request.ProtectCleanArchives,
            DefaultPermissions = defaultPermissions,
            Message = message
        };
    }

    public async Task<AccessGrantListPageDto> ListGrantsAsync(
        int page,
        int pageSize,
        string? status,
        string? sourceType,
        string? query,
        CancellationToken cancellationToken = default)
    {
        var effectivePage = Math.Max(1, page);
        var effectivePageSize = Math.Clamp(pageSize > 0 ? pageSize : 20, 1, 100);
        var normalizedStatus = (status ?? string.Empty).Trim().ToLowerInvariant();
        var normalizedSource = (sourceType ?? string.Empty).Trim().ToLowerInvariant();
        var search = (query ?? string.Empty).Trim();

        var grants = await _context.AccessGrants
            .AsNoTracking()
            .Include(g => g.User)
            .Include(g => g.Campaign)
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var rows = grants
            .Select(g => ToGrantDto(g, now))
            .OrderByDescending(g => g.CreatedAt)
            .ThenByDescending(g => g.Id)
            .ToList();

        if (normalizedStatus == "active")
            rows = rows.Where(g => g.IsActive).ToList();
        else if (normalizedStatus == "revoked")
            rows = rows.Where(g => g.RevokedAt != null).ToList();
        else if (normalizedStatus == "expired")
            rows = rows.Where(g => g.RevokedAt == null && g.ExpiresAt != null && g.ExpiresAt <= now).ToList();

        if (normalizedSource is AccessGrantSourceTypes.Campaign or AccessGrantSourceTypes.Manual)
            rows = rows.Where(g => g.SourceType == normalizedSource).ToList();

        if (search.Length > 0)
        {
            long? parsedId = long.TryParse(search, out var id) ? id : null;
            rows = rows.Where(g =>
                (parsedId.HasValue && (g.UserId == parsedId || g.TelegramId == parsedId)) ||
                (!string.IsNullOrEmpty(g.Username) &&
                 g.Username.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(g.CampaignTitle) &&
                 g.CampaignTitle.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();
        }

        var total = rows.Count;
        var totalPages = total == 0 ? 0 : (int)Math.Ceiling(total / (double)effectivePageSize);
        var items = rows
            .Skip((effectivePage - 1) * effectivePageSize)
            .Take(effectivePageSize)
            .ToList();

        return new AccessGrantListPageDto
        {
            Items = items,
            Total = total,
            Page = effectivePage,
            PageSize = effectivePageSize,
            TotalPages = totalPages
        };
    }

    public async Task<AccessGrantDto> CreateGrantAsync(
        AccessGrantCreateDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw InvalidGrant("Telegram ID or user ID is required.");

        var telegramId = request.TelegramId is > 0 ? request.TelegramId : null;
        var userId = request.UserId is > 0 ? request.UserId : null;

        if (!telegramId.HasValue && !userId.HasValue)
            throw InvalidGrant("Telegram ID or user ID is required.");

        if (request.TelegramId is <= 0 || request.UserId is <= 0)
            throw InvalidGrant("Telegram ID and user ID must be positive.");

        UnderMineApi.Domain.Entities.UserAccount? user = null;
        if (userId.HasValue)
        {
            user = await _context.McAuthAccounts
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId.Value, cancellationToken);
            if (user == null)
                throw new AccessGateException(StatusCodes.Status404NotFound, "USER_NOT_FOUND", "User not found.");

            if (telegramId.HasValue && user.TelegramId.HasValue && user.TelegramId != telegramId)
            {
                throw InvalidGrant("The supplied Telegram ID does not match the linked account.");
            }

            telegramId ??= user.TelegramId;
        }
        else if (telegramId.HasValue)
        {
            user = await _context.McAuthAccounts
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.TelegramId == telegramId.Value, cancellationToken);
            userId = user?.Id;
        }

        var now = DateTimeOffset.UtcNow;
        if (request.ExpiresAt.HasValue && request.ExpiresAt.Value <= now)
            throw InvalidGrant("Expiry time must be in the future.");

        List<string> permissions;
        try
        {
            permissions = UserPermissions.Normalize(request.Permissions, nullMeansAll: true);
        }
        catch (ArgumentException ex)
        {
            throw InvalidGrant(ex.Message);
        }
        if (permissions.Count == 0)
            throw InvalidGrant("Select at least one user permission.");

        var reason = NormalizeOptionalText(request.Reason, 1000, "reason");
        var grant = new AccessGrant
        {
            TelegramId = telegramId,
            UserId = userId,
            SourceType = AccessGrantSourceTypes.Manual,
            PermissionsJson = UserPermissions.Serialize(permissions),
            GrantedBy = NormalizeActor(actor),
            Reason = reason,
            ExpiresAt = request.ExpiresAt,
            CreatedAt = now
        };

        _context.AccessGrants.Add(grant);
        await _context.SaveChangesAsync(cancellationToken);

        await _audit.LogAsync(
            grant.GrantedBy,
            "create_access_grant",
            "access_grant",
            grant.Id,
            $"source=manual; permissions={string.Join(",", permissions)}; hasUserId={(userId.HasValue ? "true" : "false")}; hasTelegramId={(telegramId.HasValue ? "true" : "false")}; expiresAt={(request.ExpiresAt.HasValue ? request.ExpiresAt.Value.ToString("O") : "none")}",
            cancellationToken);

        _logger.LogInformation("Admin {Actor} created manual access grant {GrantId}.", grant.GrantedBy, grant.Id);
        return await LoadGrantDtoAsync(grant.Id, cancellationToken);
    }

    public async Task<AccessGrantDto> UpdateGrantAsync(
        long id,
        AccessGrantUpdateDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw new AccessGateException(StatusCodes.Status400BadRequest, "INVALID_REQUEST", "Request body is required.");

        var grant = await _context.AccessGrants.FirstOrDefaultAsync(g => g.Id == id, cancellationToken);
        if (grant == null)
            throw GrantNotFound();
        if (grant.RevokedAt != null)
            throw new AccessGateException(StatusCodes.Status409Conflict, "GRANT_REVOKED", "A revoked grant cannot be edited.");

        if (request.ExpiresAt.HasValue && request.ExpiresAt.Value <= DateTimeOffset.UtcNow)
            throw InvalidGrant("Expiry time must be in the future.");

        if (request.Permissions != null)
        {
            List<string> permissions;
            try
            {
                permissions = UserPermissions.Normalize(request.Permissions, nullMeansAll: false);
            }
            catch (ArgumentException ex)
            {
                throw InvalidGrant(ex.Message);
            }
            if (permissions.Count == 0)
                throw InvalidGrant("Select at least one user permission.");
            grant.PermissionsJson = UserPermissions.Serialize(permissions);
        }

        grant.Reason = request.Reason == null
            ? grant.Reason
            : NormalizeOptionalText(request.Reason, 1000, "reason");
        grant.ExpiresAt = request.ExpiresAt;
        await _context.SaveChangesAsync(cancellationToken);

        var normalActor = NormalizeActor(actor);
        await _audit.LogAsync(
            normalActor,
            "update_access_grant",
            "access_grant",
            grant.Id,
            $"permissions={string.Join(",", UserPermissions.ParseStored(grant.PermissionsJson, nullMeansAll: true))}; expiresAt={(grant.ExpiresAt.HasValue ? grant.ExpiresAt.Value.ToString("O") : "none")}",
            cancellationToken);

        _logger.LogInformation("Admin {Actor} updated access grant {GrantId}.", normalActor, grant.Id);
        return await LoadGrantDtoAsync(grant.Id, cancellationToken);
    }

    public async Task<AccessGrantDto> RevokeGrantAsync(
        long id,
        AccessGrantRevokeDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var grant = await _context.AccessGrants.FirstOrDefaultAsync(g => g.Id == id, cancellationToken);
        if (grant == null)
            throw GrantNotFound();

        var revocationReason = NormalizeOptionalText(request?.Reason, 1000, "reason");
        if (grant.RevokedAt == null)
        {
            grant.RevokedAt = DateTimeOffset.UtcNow;
            if (revocationReason != null)
                grant.Reason = revocationReason;
            await _context.SaveChangesAsync(cancellationToken);

            var normalActor = NormalizeActor(actor);
            await _audit.LogAsync(
                normalActor,
                "revoke_access_grant",
                "access_grant",
                grant.Id,
                $"revoked=true; hasReason={(revocationReason != null ? "true" : "false")}",
                cancellationToken);

            _logger.LogInformation("Admin {Actor} revoked access grant {GrantId}.", normalActor, grant.Id);
        }

        return await LoadGrantDtoAsync(grant.Id, cancellationToken);
    }

    private async Task<AccessGateSubject> ResolveSubjectAsync(
        long? userId,
        long? telegramId,
        CancellationToken cancellationToken)
    {
        var effectiveUserId = userId is > 0 ? userId : null;
        var effectiveTelegramId = telegramId is > 0 ? telegramId : null;
        if (!effectiveUserId.HasValue && !effectiveTelegramId.HasValue)
            return new AccessGateSubject(null, null, null, null);

        var account = effectiveUserId.HasValue
            ? await _context.McAuthAccounts
                .AsNoTracking()
                .Where(u => u.Id == effectiveUserId.Value)
                .Select(u => new { u.Id, u.Role, u.TelegramId })
                .FirstOrDefaultAsync(cancellationToken)
            : await _context.McAuthAccounts
                .AsNoTracking()
                .Where(u => u.TelegramId == effectiveTelegramId!.Value)
                .Select(u => new { u.Id, u.Role, u.TelegramId })
                .FirstOrDefaultAsync(cancellationToken);
        if (account == null)
            return new AccessGateSubject(effectiveUserId, effectiveTelegramId, null, null);

        effectiveUserId = account.Id;
        effectiveTelegramId ??= account.TelegramId;
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ban = await _context.UserBans
            .AsNoTracking()
            .Where(b => b.UserId == account.Id &&
                        b.IsActive &&
                        (b.ExpiresAt == null || b.ExpiresAt > nowUnix))
            .OrderByDescending(b => b.CreatedAt)
            .Select(b => new { b.Reason, b.ExpiresAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (ban != null)
        {
            var banResult = new AccessGateCheckResult(
                Allowed: false,
                ErrorCode: "ACCOUNT_BANNED",
                Message: "This account is banned.",
                BanReason: ban.Reason,
                BanExpiresAt: ban.ExpiresAt);
            return new AccessGateSubject(effectiveUserId, effectiveTelegramId, account.Role, banResult);
        }
        return new AccessGateSubject(effectiveUserId, effectiveTelegramId, account.Role, null);
    }

    private async Task<List<string>> GetPermissionsForSubjectAsync(
        AccessGateSubject subject,
        CancellationToken cancellationToken)
    {
        var effective = new HashSet<string>(
            _cache.DefaultUserPermissions ?? UserPermissions.All.ToList(),
            StringComparer.Ordinal);
        var query = _context.AccessGrants
            .AsNoTracking()
            .Where(g => g.RevokedAt == null);
        if (subject.UserId.HasValue && subject.TelegramId.HasValue)
        {
            query = query.Where(g =>
                g.UserId == subject.UserId.Value ||
                g.TelegramId == subject.TelegramId.Value);
        }
        else if (subject.UserId.HasValue)
        {
            query = query.Where(g => g.UserId == subject.UserId.Value);
        }
        else if (subject.TelegramId.HasValue)
        {
            query = query.Where(g => g.TelegramId == subject.TelegramId.Value);
        }
        else
        {
            return UserPermissions.All.Where(effective.Contains).ToList();
        }

        var rows = await query
            .Select(g => new { g.ExpiresAt, g.PermissionsJson })
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var row in rows)
        {
            if (row.ExpiresAt.HasValue && row.ExpiresAt.Value <= now)
                continue;
            foreach (var permission in UserPermissions.ParseStored(row.PermissionsJson, nullMeansAll: true))
                effective.Add(permission);
        }
        return UserPermissions.All.Where(effective.Contains).ToList();
    }

    private AccessGateCheckResult Denied() => new(
        Allowed: false,
        ErrorCode: "ACCESS_GATE_REQUIRED",
        Message: Message);

    private sealed record AccessGateSubject(
        long? UserId,
        long? TelegramId,
        string? Role,
        AccessGateCheckResult? Ban);

    private async Task<AccessGrantDto> LoadGrantDtoAsync(
        long id,
        CancellationToken cancellationToken)
    {
        var grant = await _context.AccessGrants
            .AsNoTracking()
            .Include(g => g.User)
            .Include(g => g.Campaign)
            .FirstOrDefaultAsync(g => g.Id == id, cancellationToken)
            ?? throw GrantNotFound();

        return ToGrantDto(grant, DateTimeOffset.UtcNow);
    }

    private async Task<AccessGateSettingsDto> ReadSettingsAsync(CancellationToken cancellationToken)
    {
        var keys = new[]
        {
            AccessGateDefaults.EnabledSettingKey,
            AccessGateDefaults.ProtectDownloadsSettingKey,
            AccessGateDefaults.ProtectCleanArchivesSettingKey,
            AccessGateDefaults.DefaultPermissionsSettingKey,
            AccessGateDefaults.MessageSettingKey
        };

        var rows = await _context.GlobalSettings
            .AsNoTracking()
            .Where(s => keys.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key, s => s.Value, cancellationToken);

        var message = rows.TryGetValue(AccessGateDefaults.MessageSettingKey, out var rawMessage) &&
                      !string.IsNullOrWhiteSpace(rawMessage)
            ? rawMessage
            : AccessGateDefaults.DefaultMessage;

        return new AccessGateSettingsDto
        {
            Enabled = ReadBool(rows, AccessGateDefaults.EnabledSettingKey, defaultValue: false),
            ProtectDownloads = ReadBool(rows, AccessGateDefaults.ProtectDownloadsSettingKey, defaultValue: true),
            ProtectCleanArchives = ReadBool(rows, AccessGateDefaults.ProtectCleanArchivesSettingKey, defaultValue: true),
            DefaultPermissions = UserPermissions.ParseStored(
                rows.GetValueOrDefault(AccessGateDefaults.DefaultPermissionsSettingKey),
                nullMeansAll: true),
            Message = message
        };
    }

    private async Task UpsertSettingAsync(
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        var setting = await _context.GlobalSettings
            .FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (setting == null)
        {
            _context.GlobalSettings.Add(new GlobalSetting { Key = key, Value = value });
        }
        else
        {
            setting.Value = value;
        }
    }

    private static bool ReadBool(Dictionary<string, string> rows, string key, bool defaultValue) =>
        rows.TryGetValue(key, out var value) && bool.TryParse(value, out var parsed)
            ? parsed
            : defaultValue;

    private static AccessGrantDto ToGrantDto(AccessGrant grant, DateTimeOffset now) => new()
    {
        Id = grant.Id,
        TelegramId = grant.TelegramId,
        UserId = grant.UserId,
        Username = grant.User?.Username,
        SourceType = grant.SourceType,
        Permissions = UserPermissions.ParseStored(grant.PermissionsJson, nullMeansAll: true),
        CampaignId = grant.CampaignId,
        CampaignTitle = grant.Campaign?.Title,
        ApplicationId = grant.ApplicationId,
        GrantedBy = grant.GrantedBy,
        Reason = grant.Reason,
        ExpiresAt = grant.ExpiresAt,
        RevokedAt = grant.RevokedAt,
        CreatedAt = grant.CreatedAt,
        IsActive = grant.RevokedAt == null &&
                   (!grant.ExpiresAt.HasValue || grant.ExpiresAt.Value > now)
    };

    private static string NormalizeActor(string? actor)
    {
        var cleaned = LogSanitizer.Clean(actor).Trim();
        return cleaned.Length == 0
            ? "system"
            : cleaned.Length <= 100 ? cleaned : cleaned[..100];
    }

    private static string? NormalizeOptionalText(string? value, int maxLength, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var cleaned = value.Trim();
        if (cleaned.Length > maxLength)
            throw InvalidGrant($"{field} must be at most {maxLength} characters.");
        return cleaned;
    }

    private static AccessGateException InvalidGrant(string message) =>
        new(StatusCodes.Status400BadRequest, "INVALID_REQUEST", message);

    private static AccessGateException GrantNotFound() =>
        new(StatusCodes.Status404NotFound, "GRANT_NOT_FOUND", "Access grant not found.");
}

public sealed class AccessGateException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }

    public AccessGateException(int statusCode, string errorCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }
}
