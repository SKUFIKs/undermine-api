using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Metrics;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services.Interfaces;

namespace UnderMineApi.Services.Telegram;

/// <summary>
/// Owns the Telegram verification lifecycle: challenge creation, deep-link token hashing,
/// six-digit code issuance, confirmation, resends and the read-only bot profile lookup.
/// </summary>
public sealed class TelegramVerificationService : ITelegramVerificationService
{
    private readonly AppDbContext _context;
    private readonly IOptions<TelegramBotOptions> _options;
    private readonly IUserService _userService;
    private readonly IUserAccessService? _access;
    private readonly IAccessGateService? _accessGate;
    private readonly PlayerStatsService? _playerStats;
    private readonly ILogger<TelegramVerificationService> _logger;

    public TelegramVerificationService(
        AppDbContext context,
        IOptions<TelegramBotOptions> options,
        IUserService userService,
        ILogger<TelegramVerificationService> logger,
        IUserAccessService? access = null,
        IAccessGateService? accessGate = null,
        PlayerStatsService? playerStats = null)
    {
        _context = context;
        _options = options;
        _userService = userService;
        _logger = logger;
        _access = access;
        _accessGate = accessGate;
        _playerStats = playerStats;
    }

    private TelegramBotOptions Options => _options.Value;

    public bool Enabled => Options.Enabled;

    public bool VerificationRequired => Options.VerificationRequired;

    public async Task<TelegramChallengeResult> CreateChallengeAsync(
        UserAccount user,
        string purpose,
        string? createdIp,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var challenge = await CreateChallengeCoreAsync(user, purpose, createdIp, cancellationToken);
            AppMetrics.TelegramVerification("start", "success");
            return challenge;
        }
        catch
        {
            AppMetrics.TelegramVerification("start", "error");
            throw;
        }
    }

    public async Task<TelegramChallengeOperationResult> StartLinkAsync(
        long userId,
        string? createdIp,
        CancellationToken cancellationToken = default)
    {
        if (!Options.Enabled || !Options.CanCreateChallenges)
        {
            AppMetrics.TelegramVerification("start", "error");
            return TelegramChallengeOperationResult.Fail(
                "TELEGRAM_BOT_DISABLED", "Telegram bot integration is disabled.");
        }

        var now = DateTime.UtcNow;
        var user = await _context.McAuthAccounts
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        if (user == null)
        {
            AppMetrics.TelegramVerification("start", "not_found");
            return TelegramChallengeOperationResult.Fail(
                "USER_NOT_FOUND", "User not found.");
        }

        if (user.TelegramId != null)
        {
            AppMetrics.TelegramVerification("start", "already_linked");
            return TelegramChallengeOperationResult.Fail(
                "ACCOUNT_ALREADY_LINKED", "This account already has a linked Telegram account.");
        }

        var retryAfter = await GetRetryAfterAsync(user.Id, now, cancellationToken);
        if (retryAfter > 0)
        {
            AppMetrics.TelegramVerification("start", "cooldown");
            return TelegramChallengeOperationResult.Fail(
                "RESEND_COOLDOWN",
                "Please wait before requesting another Telegram verification link.",
                retryAfter);
        }

        try
        {
            var challenge = await CreateChallengeCoreAsync(
                user, TelegramPurposes.Link, createdIp, cancellationToken);
            AppMetrics.TelegramVerification("start", "success");
            return TelegramChallengeOperationResult.Ok(challenge);
        }
        catch
        {
            AppMetrics.TelegramVerification("start", "error");
            throw;
        }
    }

    public async Task<TelegramChallengeOperationResult> ResendAsync(
        Guid challengeId,
        string? createdIp,
        CancellationToken cancellationToken = default)
    {
        if (!Options.Enabled || !Options.CanCreateChallenges)
        {
            AppMetrics.TelegramVerification("resend", "error");
            return TelegramChallengeOperationResult.Fail(
                "TELEGRAM_BOT_DISABLED", "Telegram bot integration is disabled.");
        }

        var now = DateTime.UtcNow;
        var verification = await _context.TelegramVerifications
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.ChallengeId == challengeId, cancellationToken);

        if (verification == null)
        {
            AppMetrics.TelegramVerification("resend", "not_found");
            return TelegramChallengeOperationResult.Fail(
                "CHALLENGE_NOT_FOUND", "Verification challenge not found.");
        }

        if (verification.ConsumedAt != null)
        {
            AppMetrics.TelegramVerification("resend", "already_linked");
            return TelegramChallengeOperationResult.Fail(
                "CHALLENGE_ALREADY_USED", "This verification challenge has already been used.");
        }

        var user = await _context.McAuthAccounts
            .FirstOrDefaultAsync(u => u.Id == verification.UserId, cancellationToken);

        if (user == null)
        {
            AppMetrics.TelegramVerification("resend", "not_found");
            return TelegramChallengeOperationResult.Fail(
                "USER_NOT_FOUND", "User not found.");
        }

        if (user.TelegramId != null)
        {
            AppMetrics.TelegramVerification("resend", "already_linked");
            return TelegramChallengeOperationResult.Fail(
                "ACCOUNT_ALREADY_LINKED", "This account already has a linked Telegram account.");
        }

        var retryAfter = await GetRetryAfterAsync(user.Id, now, cancellationToken);
        if (retryAfter > 0)
        {
            AppMetrics.TelegramVerification("resend", "cooldown");
            return TelegramChallengeOperationResult.Fail(
                "RESEND_COOLDOWN",
                "Please wait before requesting another Telegram verification link.",
                retryAfter);
        }

        try
        {
            var challenge = await CreateChallengeCoreAsync(
                user, verification.Purpose, createdIp, cancellationToken);
            AppMetrics.TelegramVerification("resend", "success");
            return TelegramChallengeOperationResult.Ok(challenge);
        }
        catch
        {
            AppMetrics.TelegramVerification("resend", "error");
            throw;
        }
    }

    public async Task<TelegramIssueCodeResult> IssueCodeAsync(
        string linkToken,
        long telegramId,
        string? telegramUsername,
        CancellationToken cancellationToken = default)
    {
        if (!Options.Enabled)
        {
            AppMetrics.TelegramVerification("issue_code", "error");
            return TelegramIssueCodeResult.Fail(
                "TELEGRAM_BOT_DISABLED", "Telegram bot integration is disabled.");
        }

        if (string.IsNullOrWhiteSpace(linkToken) || telegramId <= 0)
        {
            AppMetrics.TelegramVerification("issue_code", "error");
            return TelegramIssueCodeResult.Fail(
                "INVALID_REQUEST", "linkToken and telegramId are required.");
        }

        var now = DateTime.UtcNow;
        var normalizedHash = TelegramVerificationTokens.HashLinkToken(linkToken);
        var rawHash = TelegramVerificationTokens.HashRawLinkToken(linkToken);

        var verification = await _context.TelegramVerifications
            .FirstOrDefaultAsync(
                v => v.LinkTokenHash == normalizedHash || v.LinkTokenHash == rawHash,
                cancellationToken);

        if (verification == null)
        {
            AppMetrics.TelegramVerification("issue_code", "not_found");
            return TelegramIssueCodeResult.Fail(
                "CHALLENGE_NOT_FOUND", "Verification challenge not found.");
        }

        if (verification.ConsumedAt != null)
        {
            AppMetrics.TelegramVerification("issue_code", "already_linked");
            return TelegramIssueCodeResult.Fail(
                "CHALLENGE_ALREADY_USED", "This verification challenge has already been used.");
        }

        if (verification.ExpiresAt <= now)
        {
            AppMetrics.TelegramVerification("issue_code", "expired");
            return TelegramIssueCodeResult.Fail(
                "CHALLENGE_EXPIRED", "Verification challenge has expired.");
        }

        var user = await _context.McAuthAccounts
            .FirstOrDefaultAsync(u => u.Id == verification.UserId, cancellationToken);

        if (user == null)
        {
            AppMetrics.TelegramVerification("issue_code", "not_found");
            return TelegramIssueCodeResult.Fail(
                "USER_NOT_FOUND", "User not found.");
        }

        var telegramTaken = await _context.McAuthAccounts
            .AsNoTracking()
            .AnyAsync(u => u.TelegramId == telegramId && u.Id != user.Id, cancellationToken);

        if (telegramTaken)
        {
            AppMetrics.TelegramVerification("issue_code", "already_linked");
            return TelegramIssueCodeResult.Fail(
                "TELEGRAM_ALREADY_LINKED", "This Telegram account is already linked to another user.");
        }

        if (user.TelegramId != null)
        {
            AppMetrics.TelegramVerification("issue_code", "already_linked");
            return TelegramIssueCodeResult.Fail(
                "ACCOUNT_ALREADY_LINKED", "This account already has a linked Telegram account.");
        }

        if (_accessGate != null)
        {
            var gate = await _accessGate.CheckAsync(
                user.Id,
                telegramId,
                UserPermissions.AuthLogin,
                cancellationToken);
            if (!gate.Allowed)
            {
                AppMetrics.TelegramVerification("issue_code", "error");
                return TelegramIssueCodeResult.Fail(
                    gate.ErrorCode ?? "ACCESS_GATE_REQUIRED",
                    gate.Message ?? _accessGate.Message);
            }
        }

        var code = TelegramVerificationTokens.GenerateCode();
        var codeExpiresAt = now.AddMinutes(Math.Max(1, Options.CodeTtlMinutes));

        verification.CodeHash = TelegramVerificationTokens.HashCode(
            code, verification.ChallengeId, Options.InternalToken);
        verification.PendingTelegramId = telegramId;
        verification.PendingTelegramUsername =
            TelegramVerificationTokens.NormalizeUsername(telegramUsername);
        verification.Attempts = 0;
        verification.CodeExpiresAt = codeExpiresAt;

        // If the code was issued near the end of the deep-link window, extend the challenge so
        // the player still gets the full CodeTtlMinutes to type it in.
        if (verification.ExpiresAt < codeExpiresAt)
            verification.ExpiresAt = codeExpiresAt;

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Issued Telegram verification code for challenge {ChallengeId} (user {UserId}, telegram {TelegramId})",
            verification.ChallengeId,
            verification.UserId,
            telegramId);

        AppMetrics.TelegramVerification("issue_code", "success");

        return new TelegramIssueCodeResult(
            Success: true,
            Error: null,
            Message: null,
            Code: code,
            ExpiresAt: AsUtc(codeExpiresAt),
            ExpiresInSeconds: (int)Math.Max(0, (codeExpiresAt - now).TotalSeconds),
            Username: user.Username,
            RealName: user.RealName,
            Purpose: verification.Purpose);
    }

    public async Task<TelegramConfirmResult> ConfirmAsync(
        Guid challengeId,
        string code,
        string? loginIp,
        CancellationToken cancellationToken = default)
    {
        if (!Options.Enabled)
        {
            AppMetrics.TelegramVerification("confirm", "error");
            return TelegramConfirmResult.Fail(
                "TELEGRAM_BOT_DISABLED", "Telegram bot integration is disabled.");
        }

        if (challengeId == Guid.Empty || string.IsNullOrWhiteSpace(code))
        {
            AppMetrics.TelegramVerification("confirm", "error");
            return TelegramConfirmResult.Fail(
                "INVALID_REQUEST", "challengeId and code are required.");
        }

        var now = DateTime.UtcNow;
        var verification = await _context.TelegramVerifications
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.ChallengeId == challengeId, cancellationToken);

        if (verification == null)
        {
            AppMetrics.TelegramVerification("confirm", "not_found");
            return TelegramConfirmResult.Fail(
                "CHALLENGE_NOT_FOUND", "Verification challenge not found.");
        }

        if (verification.ConsumedAt != null)
        {
            AppMetrics.TelegramVerification("confirm", "already_linked");
            return TelegramConfirmResult.Fail(
                "CHALLENGE_ALREADY_USED", "This verification challenge has already been used.");
        }

        if (verification.ExpiresAt <= now)
        {
            AppMetrics.TelegramVerification("confirm", "expired");
            return TelegramConfirmResult.Fail(
                "CHALLENGE_EXPIRED", "Verification challenge has expired.");
        }

        if (verification.CodeHash == null || verification.PendingTelegramId == null)
        {
            AppMetrics.TelegramVerification("confirm", "error");
            return TelegramConfirmResult.Fail(
                "CODE_NOT_ISSUED", "The verification code has not been issued yet. Start the bot first.");
        }

        if (verification.CodeExpiresAt == null || verification.CodeExpiresAt <= now)
        {
            AppMetrics.TelegramVerification("confirm", "expired");
            return TelegramConfirmResult.Fail(
                "CODE_EXPIRED", "The verification code has expired.");
        }

        var maxAttempts = Math.Max(1, Options.MaxCodeAttempts);
        if (verification.Attempts >= maxAttempts)
        {
            AppMetrics.TelegramVerification("confirm", "too_many_attempts");
            return TelegramConfirmResult.Fail(
                "TOO_MANY_ATTEMPTS", "Too many invalid code attempts.", remainingAttempts: 0);
        }

        var valid = TelegramVerificationTokens.VerifyCode(
            code.Trim(),
            verification.ChallengeId,
            Options.InternalToken,
            verification.CodeHash);

        if (!valid)
            return await RegisterInvalidAttemptAsync(verification.Id, maxAttempts, cancellationToken);

        var user = await _context.McAuthAccounts
            .FirstOrDefaultAsync(u => u.Id == verification.UserId, cancellationToken);

        if (user == null)
        {
            AppMetrics.TelegramVerification("confirm", "not_found");
            return TelegramConfirmResult.Fail(
                "USER_NOT_FOUND", "User not found.");
        }

        var ban = await GetActiveBanAsync(user.Id, cancellationToken);
        if (ban.IsBanned)
        {
            AppMetrics.TelegramVerification("confirm", "error");
            return TelegramConfirmResult.Fail(
                "ACCOUNT_BANNED", "This account is banned.", ban: ban);
        }

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var pendingTelegramId = verification.PendingTelegramId.Value;

        if (_accessGate != null)
        {
            var gate = await _accessGate.CheckAsync(
                user.Id,
                pendingTelegramId,
                UserPermissions.AuthLogin,
                cancellationToken);
            if (!gate.Allowed)
            {
                AppMetrics.TelegramVerification("confirm", "error");
                return TelegramConfirmResult.Fail(
                    gate.ErrorCode ?? "ACCESS_GATE_REQUIRED",
                    gate.Message ?? _accessGate.Message);
            }
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // Claim the challenge atomically. Two simultaneous confirmations cannot both proceed.
        var claimed = await _context.TelegramVerifications
            .Where(v => v.Id == verification.Id && v.ConsumedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(v => v.ConsumedAt, now),
                cancellationToken);

        if (claimed == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            AppMetrics.TelegramVerification("confirm", "already_linked");
            return TelegramConfirmResult.Fail(
                "CHALLENGE_ALREADY_USED", "This verification challenge has already been used.");
        }

        if (user.TelegramId != null)
        {
            await transaction.RollbackAsync(cancellationToken);
            AppMetrics.TelegramVerification("confirm", "already_linked");
            return TelegramConfirmResult.Fail(
                "ACCOUNT_ALREADY_LINKED", "This account already has a linked Telegram account.");
        }

        var telegramTaken = await _context.McAuthAccounts
            .AsNoTracking()
            .AnyAsync(u => u.TelegramId == pendingTelegramId && u.Id != user.Id, cancellationToken);

        if (telegramTaken)
        {
            await transaction.RollbackAsync(cancellationToken);
            AppMetrics.TelegramVerification("confirm", "already_linked");
            return TelegramConfirmResult.Fail(
                "TELEGRAM_ALREADY_LINKED", "This Telegram account is already linked to another user.");
        }

        user.TelegramId = pendingTelegramId;
        user.TelegramUsername = verification.PendingTelegramUsername;
        user.TelegramLinkedAt = nowUnix;
        user.IsTelegramVerified = true;

        if (_accessGate != null)
        {
            await _accessGate.AttachTelegramIdentityAsync(
                user.Id,
                pendingTelegramId,
                cancellationToken);
        }

        var prefs = await _context.TelegramNotificationPrefs
            .FirstOrDefaultAsync(p => p.UserId == user.Id, cancellationToken);
        if (prefs != null)
        {
            prefs.IsBotBlocked = false;
            prefs.UpdatedAt = now;
        }

        try
        {
            // Saves the account plus the login IP history row inside the same transaction.
            await _userService.RecordLoginAsync(user, loginIp, nowUnix, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await transaction.RollbackAsync(cancellationToken);
            AppMetrics.TelegramVerification("confirm", "already_linked");
            return TelegramConfirmResult.Fail(
                "TELEGRAM_ALREADY_LINKED", "This Telegram account is already linked to another user.");
        }

        _logger.LogInformation(
            "Linked Telegram account {TelegramId} to user {UserId} ({Username})",
            pendingTelegramId,
            user.Id,
            user.Username);

        AppMetrics.TelegramVerification("confirm", "success");
        return new TelegramConfirmResult(
            Success: true,
            Error: null,
            Message: null,
            User: user,
            RemainingAttempts: null,
            RetryAfterSeconds: null,
            Ban: BanStatus.NotBanned);
    }

    public async Task<TelegramUserProfileDto?> GetUserByTelegramIdAsync(
        long telegramId,
        CancellationToken cancellationToken = default)
    {
        var user = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(u => u.TelegramId == telegramId)
            .Select(u => new
            {
                u.Id,
                u.Username,
                u.RealName,
                u.Uuid,
                u.Role,
                u.RegDate,
                u.LastLogin,
                u.TelegramLinkedAt,
                PlayTime = u.Stats != null ? u.Stats.PlayTime : 0,
                Murders = u.Stats != null ? u.Stats.Murders : 0,
                Deaths = u.Stats != null ? u.Stats.Deaths : 0
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (user == null)
            return null;

        var prefsResetAt = DateTimeOffset.UtcNow;
        await _context.TelegramNotificationPrefs
            .Where(p => p.UserId == user.Id && p.IsBotBlocked)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(p => p.IsBotBlocked, false)
                .SetProperty(p => p.UpdatedAt, prefsResetAt), cancellationToken);

        var ban = await GetActiveBanAsync(user.Id, cancellationToken);
        var totalBans = await _context.UserBans
            .AsNoTracking()
            .CountAsync(b => b.UserId == user.Id, cancellationToken);

        var serverStats = _playerStats != null
            ? await _playerStats.GetProfileAsync(user.Uuid, cancellationToken)
            : new PlayerProfileStatsDto();

        return new TelegramUserProfileDto
        {
            UserId = user.Id,
            Username = user.Username,
            RealName = user.RealName,
            Uuid = user.Uuid,
            Role = user.Role,
            RegisteredAt = user.RegDate > 0 ? user.RegDate : null,
            LastLoginAt = user.LastLogin is long lastLogin && lastLogin > 0 ? lastLogin : null,
            IsBanned = ban.IsBanned,
            BanReason = ban.Reason,
            BanExpiresAt = ban.ExpiresAt.HasValue
                ? DateTimeOffset.FromUnixTimeSeconds(ban.ExpiresAt.Value).UtcDateTime
                : null,
            TotalBansCount = totalBans,
            TelegramLinkedAt = user.TelegramLinkedAt.HasValue
                ? DateTimeOffset.FromUnixTimeSeconds(user.TelegramLinkedAt.Value).UtcDateTime
                : null,
            VerificationRequired = Options.VerificationRequired,
            Statistics = new TelegramUserStatisticsDto
            {
                PlayTime = serverStats.HasServerStats
                    ? serverStats.PlayTimeSeconds
                    : user.PlayTime,
                Murders = serverStats.HasServerStats
                    ? serverStats.MobKills + serverStats.PlayerKills
                    : user.Murders,
                Deaths = serverStats.HasServerStats
                    ? serverStats.Deaths
                    : user.Deaths,
                PlayTimeSeconds = serverStats.PlayTimeSeconds,
                DistanceMeters = serverStats.DistanceMeters,
                MobKills = serverStats.MobKills,
                PlayerKills = serverStats.PlayerKills,
                DamageDealt = serverStats.DamageDealt,
                DamageTaken = serverStats.DamageTaken,
                HasServerStats = serverStats.HasServerStats
            }
        };
    }

    public async Task<TelegramUnlinkResult> UnlinkAsync(
        long telegramId,
        CancellationToken cancellationToken = default)
    {
        var verificationRequired = Options.VerificationRequired;

        if (!Options.Enabled)
        {
            AppMetrics.TelegramVerification("unlink", "error");
            return TelegramUnlinkResult.Fail(
                "TELEGRAM_BOT_DISABLED", "Telegram bot integration is disabled.", verificationRequired);
        }

        if (telegramId <= 0)
        {
            AppMetrics.TelegramVerification("unlink", "error");
            return TelegramUnlinkResult.Fail(
                "INVALID_REQUEST", "telegramId must be positive.", verificationRequired);
        }

        try
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

            var user = await _context.McAuthAccounts
                .FirstOrDefaultAsync(u => u.TelegramId == telegramId, cancellationToken);

            if (user == null)
            {
                await transaction.RollbackAsync(cancellationToken);
                AppMetrics.TelegramVerification("unlink", "not_found");
                return TelegramUnlinkResult.Fail(
                    "USER_NOT_FOUND", "Telegram is not linked to any account.", verificationRequired);
            }

            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (_access != null)
            {
                var snapshot = await _access.GetSnapshotAsync(user.Id, cancellationToken);
                if (!snapshot.Exists)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    AppMetrics.TelegramVerification("unlink", "not_found");
                    return TelegramUnlinkResult.Fail(
                        "USER_NOT_FOUND", "User not found.", verificationRequired);
                }

                if (snapshot.Ban.IsBanned)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    AppMetrics.TelegramVerification("unlink", "banned");
                    return TelegramUnlinkResult.Fail(
                        "ACCOUNT_BANNED", "Account is banned.", verificationRequired);
                }
            }
            else
            {
                var banned = await _context.UserBans
                    .AsNoTracking()
                    .AnyAsync(b => b.UserId == user.Id &&
                                   b.IsActive &&
                                   (b.ExpiresAt == null || b.ExpiresAt > nowUnix), cancellationToken);
                if (banned)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    AppMetrics.TelegramVerification("unlink", "banned");
                    return TelegramUnlinkResult.Fail(
                        "ACCOUNT_BANNED", "Account is banned.", verificationRequired);
                }
            }

            var nowUtc = DateTime.UtcNow;
            user.TelegramId = null;
            user.TelegramUsername = null;
            user.TelegramLinkedAt = null;
            if (verificationRequired)
                user.IsTelegramVerified = false;

            await _context.TelegramVerifications
                .Where(v => v.UserId == user.Id && v.ConsumedAt == null)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(v => v.ConsumedAt, nowUtc),
                    cancellationToken);

            await TelegramNotificationService.MarkPendingUnlinkedAsync(
                _context, user.Id, telegramId, nowUtc, cancellationToken);

            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            _logger.LogInformation(
                "Unlinked Telegram account from user {UserId} (verificationRequired={VerificationRequired})",
                user.Id,
                verificationRequired);

            AppMetrics.TelegramVerification("unlink", "success");
            return TelegramUnlinkResult.Ok(user.Username, user.RealName, verificationRequired);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to unlink Telegram account");
            AppMetrics.TelegramVerification("unlink", "error");
            return TelegramUnlinkResult.Fail(
                "INTERNAL_ERROR", "Could not unlink Telegram account.", verificationRequired);
        }
    }

    private async Task<TelegramChallengeResult> CreateChallengeCoreAsync(
        UserAccount user,
        string purpose,
        string? createdIp,
        CancellationToken cancellationToken)
    {
        if (!Options.CanCreateChallenges)
            throw new InvalidOperationException(
                "TelegramBot:Username is required to create verification links.");

        var now = DateTime.UtcNow;
        var normalizedPurpose = string.Equals(purpose, TelegramPurposes.Register, StringComparison.Ordinal)
            ? TelegramPurposes.Register
            : TelegramPurposes.Link;

        // Only one outstanding challenge per account; the previous deep link and code stop
        // working as soon as a new one is created. Tracked entities are updated in memory
        // (not with ExecuteUpdate) so a later SaveChanges cannot write stale nulls back.
        var activeChallenges = await _context.TelegramVerifications
            .Where(v => v.UserId == user.Id && v.ConsumedAt == null)
            .ToListAsync(cancellationToken);

        foreach (var active in activeChallenges)
            active.ConsumedAt = now;

        var rawToken = TelegramVerificationTokens.GenerateLinkToken();
        var challengeId = Guid.NewGuid();
        var expiresAt = now.AddMinutes(Math.Max(1, Options.ChallengeTtlMinutes));

        var verification = new TelegramVerification
        {
            ChallengeId = challengeId,
            UserId = user.Id,
            Purpose = normalizedPurpose,
            LinkTokenHash = TelegramVerificationTokens.HashRawLinkToken(rawToken),
            Attempts = 0,
            ExpiresAt = expiresAt,
            CreatedAt = now,
            CreatedIp = createdIp
        };

        _context.TelegramVerifications.Add(verification);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Created Telegram verification challenge {ChallengeId} for user {UserId} (purpose {Purpose})",
            challengeId,
            user.Id,
            normalizedPurpose);

        return new TelegramChallengeResult(
            ChallengeId: challengeId,
            BotLink: BuildBotLink(rawToken),
            ExpiresAt: AsUtc(expiresAt),
            Purpose: normalizedPurpose);
    }

    private string BuildBotLink(string rawToken) =>
        $"https://t.me/{Options.NormalizedUsername}?start={TelegramVerificationTokens.LinkPrefix}{rawToken}";

    private async Task<int> GetRetryAfterAsync(
        long userId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var cooldownSeconds = Math.Max(0, Options.ResendCooldownSeconds);
        if (cooldownSeconds == 0)
            return 0;

        var latestCreatedAt = await _context.TelegramVerifications
            .AsNoTracking()
            .Where(v => v.UserId == userId)
            .OrderByDescending(v => v.CreatedAt)
            .Select(v => (DateTime?)v.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (latestCreatedAt == null)
            return 0;

        var remaining = cooldownSeconds - (now - latestCreatedAt.Value).TotalSeconds;
        return remaining > 0 ? (int)Math.Ceiling(remaining) : 0;
    }

    private async Task<TelegramConfirmResult> RegisterInvalidAttemptAsync(
        long verificationId,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        await _context.TelegramVerifications
            .Where(v => v.Id == verificationId && v.Attempts < maxAttempts)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(v => v.Attempts, v => v.Attempts + 1),
                cancellationToken);

        var attempts = await _context.TelegramVerifications
            .AsNoTracking()
            .Where(v => v.Id == verificationId)
            .Select(v => (int?)v.Attempts)
            .FirstOrDefaultAsync(cancellationToken) ?? maxAttempts;

        if (attempts >= maxAttempts)
        {
            AppMetrics.TelegramVerification("confirm", "too_many_attempts");
            return TelegramConfirmResult.Fail(
                "TOO_MANY_ATTEMPTS", "Too many invalid code attempts.", remainingAttempts: 0);
        }

        AppMetrics.TelegramVerification("confirm", "invalid_code");
        return TelegramConfirmResult.Fail(
            "INVALID_CODE",
            "The verification code is invalid.",
            remainingAttempts: Math.Max(0, maxAttempts - attempts));
    }

    private async Task<BanStatus> GetActiveBanAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var ban = await _context.UserBans
            .AsNoTracking()
            .Where(b => b.UserId == userId &&
                        b.IsActive &&
                        (b.ExpiresAt == null || b.ExpiresAt > now))
            .OrderByDescending(b => b.CreatedAt)
            .Select(b => new { b.Reason, b.ExpiresAt, b.BannedBy })
            .FirstOrDefaultAsync(cancellationToken);

        return ban == null
            ? BanStatus.NotBanned
            : new BanStatus(true, ban.Reason, ban.ExpiresAt, ban.BannedBy);
    }

    private static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } ||
        (ex.InnerException?.GetType().Name == "SqliteException" &&
         ex.InnerException.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase));
}
