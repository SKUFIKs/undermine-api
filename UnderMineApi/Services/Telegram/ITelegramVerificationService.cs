using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Services.Interfaces;

namespace UnderMineApi.Services.Telegram;

public static class TelegramPurposes
{
    public const string Register = "register";
    public const string Link = "link";
}

public sealed record TelegramChallengeResult(
    Guid ChallengeId,
    string BotLink,
    DateTime ExpiresAt,
    string Purpose);

public sealed record TelegramChallengeOperationResult(
    bool Success,
    string? Error,
    string? Message,
    int? RetryAfterSeconds,
    TelegramChallengeResult? Challenge)
{
    public static TelegramChallengeOperationResult Ok(TelegramChallengeResult challenge) =>
        new(true, null, null, null, challenge);

    public static TelegramChallengeOperationResult Fail(
        string error,
        string message,
        int? retryAfterSeconds = null) =>
        new(false, error, message, retryAfterSeconds, null);
}

public sealed record TelegramIssueCodeResult(
    bool Success,
    string? Error,
    string? Message,
    string? Code,
    DateTime? ExpiresAt,
    int ExpiresInSeconds,
    string? Username,
    string? RealName,
    string? Purpose)
{
    public static TelegramIssueCodeResult Fail(string error, string message) =>
        new(false, error, message, null, null, 0, null, null, null);
}

public sealed record TelegramConfirmResult(
    bool Success,
    string? Error,
    string? Message,
    UserAccount? User,
    int? RemainingAttempts,
    int? RetryAfterSeconds,
    BanStatus? Ban)
{
    public static TelegramConfirmResult Fail(
        string error,
        string message,
        int? remainingAttempts = null,
        int? retryAfterSeconds = null,
        BanStatus? ban = null) =>
        new(false, error, message, null, remainingAttempts, retryAfterSeconds, ban);
}

public sealed record TelegramUnlinkResult(
    bool Success,
    string? Error,
    string? Message,
    string? Username,
    string? RealName,
    bool VerificationRequired)
{
    public static TelegramUnlinkResult Ok(
        string username,
        string realName,
        bool verificationRequired) =>
        new(true, null, null, username, realName, verificationRequired);

    public static TelegramUnlinkResult Fail(
        string error,
        string message,
        bool verificationRequired = false) =>
        new(false, error, message, null, null, verificationRequired);
}

public interface ITelegramVerificationService
{
    bool Enabled { get; }
    bool VerificationRequired { get; }

    /// <summary>
    /// Creates a new challenge for the account and invalidates its previous outstanding
    /// challenges. Used by registration and by login of an unverified account.
    /// </summary>
    Task<TelegramChallengeResult> CreateChallengeAsync(
        UserAccount user,
        string purpose,
        string? createdIp,
        CancellationToken cancellationToken = default);

    /// <summary>Starts voluntary linking for an authenticated account.</summary>
    Task<TelegramChallengeOperationResult> StartLinkAsync(
        long userId,
        string? createdIp,
        CancellationToken cancellationToken = default);

    /// <summary>Issues a fresh challenge after the resend cooldown.</summary>
    Task<TelegramChallengeOperationResult> ResendAsync(
        Guid challengeId,
        string? createdIp,
        CancellationToken cancellationToken = default);

    /// <summary>Validates the deep-link token and returns a six-digit code for the bot.</summary>
    Task<TelegramIssueCodeResult> IssueCodeAsync(
        string linkToken,
        long telegramId,
        string? telegramUsername,
        CancellationToken cancellationToken = default);

    /// <summary>Verifies the code, links the account and returns the user for JWT issuance.</summary>
    Task<TelegramConfirmResult> ConfirmAsync(
        Guid challengeId,
        string code,
        string? loginIp,
        CancellationToken cancellationToken = default);

    /// <summary>Read-only profile lookup used by future bot commands.</summary>
    Task<TelegramUserProfileDto?> GetUserByTelegramIdAsync(
        long telegramId,
        CancellationToken cancellationToken = default);

    /// <summary>Unlinks the player's Telegram account after checking active bans.</summary>
    Task<TelegramUnlinkResult> UnlinkAsync(
        long telegramId,
        CancellationToken cancellationToken = default);
}
