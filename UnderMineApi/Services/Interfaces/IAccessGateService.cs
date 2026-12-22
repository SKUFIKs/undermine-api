using UnderMineApi.DTOs;

namespace UnderMineApi.Services.Interfaces;

public sealed record AccessGateCheckResult(
    bool Allowed,
    string? ErrorCode = null,
    string? Message = null,
    string? BanReason = null,
    long? BanExpiresAt = null)
{
    public static AccessGateCheckResult Permit { get; } = new(true);
}

public interface IAccessGateService
{
    bool IsEnabled { get; }
    bool ProtectDownloads { get; }
    bool ProtectCleanArchives { get; }
    string Message { get; }

    Task<AccessGateCheckResult> CheckAsync(
        long? userId,
        long? telegramId,
        CancellationToken cancellationToken = default);

    Task<AccessGateCheckResult> CheckAsync(
        long? userId,
        long? telegramId,
        string? requiredScope,
        CancellationToken cancellationToken = default);

    Task<bool> HasActiveGrantAsync(
        long? userId,
        long? telegramId,
        CancellationToken cancellationToken = default);

    Task<bool> HasActiveGrantAsync(
        long? userId,
        long? telegramId,
        string? requiredScope,
        CancellationToken cancellationToken = default);

    Task<AccessGateCheckResult> CheckDefaultPermissionAsync(
        string permission,
        CancellationToken cancellationToken = default);

    Task<List<string>> GetEffectivePermissionsAsync(
        long? userId,
        long? telegramId,
        CancellationToken cancellationToken = default);

    Task<int> AttachTelegramIdentityAsync(
        long userId,
        long telegramId,
        CancellationToken cancellationToken = default);

    Task<AccessGateSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default);

    Task<AccessGateSettingsDto> UpdateSettingsAsync(
        AccessGateSettingsUpdateDto request,
        string actor,
        CancellationToken cancellationToken = default);

    Task<AccessGrantListPageDto> ListGrantsAsync(
        int page,
        int pageSize,
        string? status,
        string? sourceType,
        string? query,
        CancellationToken cancellationToken = default);

    Task<AccessGrantDto> CreateGrantAsync(
        AccessGrantCreateDto request,
        string actor,
        CancellationToken cancellationToken = default);

    Task<AccessGrantDto> UpdateGrantAsync(
        long id,
        AccessGrantUpdateDto request,
        string actor,
        CancellationToken cancellationToken = default);

    Task<AccessGrantDto> RevokeGrantAsync(
        long id,
        AccessGrantRevokeDto request,
        string actor,
        CancellationToken cancellationToken = default);
}
