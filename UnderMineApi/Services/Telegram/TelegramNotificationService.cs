using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Metrics;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Services.Telegram;

/// <summary>
/// Transactional outbox and subscription service for Telegram notifications. Outbox writes
/// are best-effort with savepoint isolation so a notification problem never aborts the
/// business operation that produced the event.
/// </summary>
public sealed class TelegramNotificationService
{
    private const string DefaultEventName = "unknown";
    private const string UnlinkedLastError = "unlinked";

    private static readonly TimeSpan[] RetryBackoff =
    {
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30)
    };

    private static readonly JsonSerializerOptions PayloadJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _context;
    private readonly IOptions<TelegramBotOptions> _options;
    private readonly IPermissionService _permissions;
    private readonly ILogger<TelegramNotificationService> _logger;

    public TelegramNotificationService(
        AppDbContext context,
        IOptions<TelegramBotOptions> options,
        IPermissionService permissions,
        ILogger<TelegramNotificationService> logger)
    {
        _context = context;
        _options = options;
        _permissions = permissions;
        _logger = logger;
    }

    private TelegramBotOptions Options => _options.Value;

    public bool Enabled => Options.Enabled && Options.NotificationsEnabled;

    public static string NormalizeDedupKey(string key)
    {
        var trimmed = (key ?? string.Empty).Trim();
        if (trimmed.Length <= 128)
            return trimmed;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed))).ToLowerInvariant();
        return trimmed[..63] + ":" + hash;
    }

    // ---------------------------------------------------------------------
    // Event producers
    // ---------------------------------------------------------------------

    public async Task<bool> NotifyLoginNewIpAsync(
        UserAccount user,
        string ip,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ip))
            return false;

        return await EnqueueUserNotificationAsync(
            user,
            TelegramNotificationEventTypes.LoginNewIp,
            preference: TelegramNotificationPrefsSelect.LoginNewIp,
            payload: new
            {
                username = user.Username,
                realName = user.RealName,
                ip,
                occurredAt
            },
            dedupKey: $"auth.login_new_ip:{user.Id}:{ip}",
            cancellationToken);
    }

    public async Task<bool> NotifyPasswordChangedAsync(
        UserAccount user,
        string initiatedBy,
        int tokenVersion,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueUserNotificationAsync(
            user,
            TelegramNotificationEventTypes.PasswordChanged,
            preference: TelegramNotificationPrefsSelect.PasswordChanged,
            payload: new
            {
                username = user.Username,
                realName = user.RealName,
                initiatedBy,
                occurredAt
            },
            dedupKey: $"auth.password_changed:{user.Id}:{tokenVersion}",
            cancellationToken);
    }

    public async Task<bool> NotifyAccountBannedAsync(
        UserAccount user,
        long banId,
        string reason,
        long? expiresAt,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueUserNotificationAsync(
            user,
            TelegramNotificationEventTypes.AccountBanned,
            preference: TelegramNotificationPrefsSelect.BanEvents,
            payload: new
            {
                username = user.Username,
                realName = user.RealName,
                reason = Truncate(reason, 2000),
                expiresAt,
                occurredAt
            },
            dedupKey: $"account.banned:{user.Id}:{banId}",
            cancellationToken);
    }

    public async Task<bool> NotifyAccountUnbannedAsync(
        UserAccount user,
        long lastDeactivatedBanId,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueUserNotificationAsync(
            user,
            TelegramNotificationEventTypes.AccountUnbanned,
            preference: TelegramNotificationPrefsSelect.BanEvents,
            payload: new
            {
                username = user.Username,
                realName = user.RealName,
                occurredAt
            },
            dedupKey: $"account.unbanned:{user.Id}:{lastDeactivatedBanId}",
            cancellationToken);
    }

    public async Task<bool> NotifyServerDownAsync(
        ServerManifest server,
        long? lastSuccessAt,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueAdminNotificationAsync(
            TelegramNotificationEventTypes.ServerDown,
            Permissions.ServersView,
            payload: new
            {
                serverId = server.Id,
                serverName = server.ServerName,
                address = server.IpAddress,
                lastSuccessAt,
                occurredAt
            },
            dedupBaseKey: $"server.down:{server.Id}:{lastSuccessAt?.ToString() ?? "never"}",
            cancellationToken);
    }

    public async Task<bool> NotifyServerUpAsync(
        ServerManifest server,
        long outageToken,
        long downtimeSeconds,
        int? latencyMs,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueAdminNotificationAsync(
            TelegramNotificationEventTypes.ServerUp,
            Permissions.ServersView,
            payload: new
            {
                serverId = server.Id,
                serverName = server.ServerName,
                downtimeSeconds = Math.Max(0, downtimeSeconds),
                latencyMs,
                occurredAt
            },
            dedupBaseKey: $"server.up:{server.Id}:{outageToken}",
            cancellationToken);
    }

    public async Task<bool> NotifyServerLowTpsAsync(
        ServerManifest server,
        double tps,
        double? mspt,
        int? playersOnline,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueAdminNotificationAsync(
            TelegramNotificationEventTypes.ServerLowTps,
            Permissions.ServersView,
            payload: new
            {
                serverId = server.Id,
                serverName = server.ServerName,
                tps,
                mspt,
                playersOnline,
                occurredAt
            },
            dedupBaseKey: $"server.low_tps:{server.Id}:{occurredAt}",
            cancellationToken);
    }

    public async Task<bool> NotifyBuildCompletedAsync(
        BuildInstance build,
        int totalFiles,
        double durationSeconds,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueAdminNotificationAsync(
            TelegramNotificationEventTypes.BuildCompleted,
            Permissions.BuildsUpload,
            payload: new
            {
                buildId = build.Id,
                name = build.Name,
                mcVersion = build.McVersion,
                loaderType = build.LoaderType,
                loaderVersion = build.LoaderVersion,
                totalFiles,
                durationSeconds = Math.Max(0, durationSeconds),
                occurredAt
            },
            dedupBaseKey: $"build.completed:{build.Id}",
            cancellationToken);
    }

    public async Task<bool> NotifyBuildFailedAsync(
        BuildInstance build,
        int attempts,
        string? error,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueAdminNotificationAsync(
            TelegramNotificationEventTypes.BuildFailed,
            Permissions.BuildsUpload,
            payload: new
            {
                buildId = build.Id,
                name = build.Name,
                mcVersion = build.McVersion,
                loaderType = build.LoaderType,
                loaderVersion = build.LoaderVersion,
                attempts,
                error = Truncate(error ?? string.Empty, 300),
                occurredAt
            },
            dedupBaseKey: $"build.failed:{build.Id}",
            cancellationToken);
    }

    public async Task<bool> NotifyReportCreatedAsync(
        ClientReport report,
        string? username,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueAdminNotificationAsync(
            TelegramNotificationEventTypes.ReportCreated,
            Permissions.ReportsView,
            payload: new
            {
                reportId = report.Id,
                kind = report.Kind,
                title = report.Title,
                username,
                deviceId = report.DeviceId,
                minecraftVersion = report.MinecraftVersion,
                loader = report.Loader,
                os = report.Os,
                occurredAt
            },
            dedupBaseKey: $"report.created:{report.Id}",
            cancellationToken);
    }

    /// <summary>Notifies the linked player that the admin changed the report status.</summary>
    public async Task<TelegramUserNotificationResult> NotifyReportStatusChangedAsync(
        ClientReport report,
        string previousStatus,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        return await NotifyReportUserAsync(
            report,
            TelegramNotificationEventTypes.ReportStatusChanged,
            payload: new
            {
                reportId = report.Id,
                title = Truncate(report.Title, 200),
                previousStatus,
                status = report.Status,
                occurredAt
            },
            dedupKey: $"report.status:{report.Id}:{report.Status}:{occurredAt}",
            cancellationToken);
    }

    /// <summary>
    /// Notifies the linked player about an admin reply. The current status is included in the
    /// same message so a combined reply+status save does not produce two notifications.
    /// </summary>
    public async Task<TelegramUserNotificationResult> NotifyReportReplyAsync(
        ClientReport report,
        long occurredAt,
        CancellationToken cancellationToken = default)
    {
        var reply = Truncate(report.AdminReply, 2000);
        if (string.IsNullOrWhiteSpace(reply))
            return TelegramUserNotificationResult.NotQueued("empty_reply");

        var replyHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(reply))).ToLowerInvariant()[..8];

        return await NotifyReportUserAsync(
            report,
            TelegramNotificationEventTypes.ReportReply,
            payload: new
            {
                reportId = report.Id,
                title = Truncate(report.Title, 200),
                status = report.Status,
                reply,
                occurredAt
            },
            dedupKey: $"report.reply:{report.Id}:{report.AdminReplyAt ?? occurredAt}:{replyHash}",
            cancellationToken);
    }

    public async Task<bool> NotifyApplicationSubmittedAsync(
        RecruitmentApplication application,
        ApplicationCampaign campaign,
        string? username,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(campaign.Kind, ApplicationCampaignKinds.Survey, StringComparison.Ordinal))
            return false;

        return await EnqueueAdminNotificationAsync(
            TelegramNotificationEventTypes.ApplicationSubmitted,
            Permissions.ApplicationsView,
            payload: new
            {
                applicationId = application.Id,
                campaignId = campaign.Id,
                campaignTitle = campaign.Title,
                telegramId = application.TelegramId,
                telegramUsername = application.TelegramUsername,
                username
            },
            dedupBaseKey: $"application.submitted:{application.Id}",
            cancellationToken);
    }

    public async Task<TelegramUserNotificationResult> NotifyApplicationApprovedAsync(
        RecruitmentApplication application,
        ApplicationCampaign campaign,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueApplicationUserNotificationAsync(
            application,
            TelegramNotificationEventTypes.ApplicationApproved,
            payload: new
            {
                applicationId = application.Id,
                campaignId = campaign.Id,
                campaignTitle = campaign.Title,
                grantsAccess = campaign.GrantsAccess,
                approvedMessage = campaign.ApprovedMessage
            },
            dedupKey: $"application.approved:{application.Id}",
            cancellationToken);
    }

    public async Task<TelegramUserNotificationResult> NotifyApplicationRejectedAsync(
        RecruitmentApplication application,
        ApplicationCampaign campaign,
        CancellationToken cancellationToken = default)
    {
        return await EnqueueApplicationUserNotificationAsync(
            application,
            TelegramNotificationEventTypes.ApplicationRejected,
            payload: new
            {
                applicationId = application.Id,
                campaignId = campaign.Id,
                campaignTitle = campaign.Title,
                rejectedMessage = campaign.RejectedMessage,
                decisionComment = application.DecisionComment,
                allowResubmit = campaign.AllowResubmitAfterReject,
                resubmitCooldownHours = campaign.ResubmitCooldownHours
            },
            dedupKey: $"application.rejected:{application.Id}",
            cancellationToken);
    }

    /// <summary>
    /// Queues one campaign announcement for a known group/channel through the outbox. The
    /// optional topic thread id travels in the payload so the bot worker can pass it as
    /// message_thread_id without a dedicated outbox column.
    /// </summary>
    public async Task<bool> NotifyCampaignAnnouncedAsync(
        ApplicationCampaign campaign,
        TelegramKnownChat chat,
        string messageText,
        string dedupKey,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled || campaign == null || chat == null)
            return false;

        try
        {
            var text = Truncate(messageText, ApplicationAnnouncementDefaults.MaxTextLength);
            if (string.IsNullOrWhiteSpace(text))
                text = ApplicationAnnouncementDefaults.DefaultText(campaign.Title, campaign.Kind);

            var notification = CreateNotification(
                TelegramNotificationEventTypes.ApplicationCampaignAnnounced,
                userId: null,
                chatId: chat.ChatId,
                payload: new
                {
                    campaignId = campaign.Id,
                    campaignSlug = campaign.Slug,
                    campaignTitle = campaign.Title,
                    campaignKind = campaign.Kind,
                    messageText = text,
                    threadId = chat.DefaultThreadId
                },
                dedupKey: NormalizeDedupKey(dedupKey));

            return await InsertNotificationAsync(notification, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enqueue campaign announcement");
            return false;
        }
    }

    /// <summary>
    /// Queues one information announcement for a known group/channel through the outbox.
    /// The optional topic thread id travels in the payload so the bot worker can pass it as
    /// message_thread_id without a dedicated outbox column.
    /// </summary>
    public async Task<bool> NotifyInformationAnnouncementGroupAsync(
        InformationAnnouncement announcement,
        TelegramKnownChat chat,
        string dedupKey,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled || announcement == null || chat == null)
            return false;

        try
        {
            var title = Truncate(announcement.Title, 200) ?? string.Empty;
            var text = Truncate(announcement.Text, 3500) ?? string.Empty;

            var notification = CreateNotification(
                TelegramNotificationEventTypes.AnnouncementGroup,
                userId: null,
                chatId: chat.ChatId,
                payload: new
                {
                    announcementId = announcement.Id,
                    title,
                    messageText = text,
                    threadId = chat.DefaultThreadId
                },
                dedupKey: NormalizeDedupKey(dedupKey));

            return await InsertNotificationAsync(notification, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enqueue group information announcement");
            return false;
        }
    }

    /// <summary>
    /// Queues one direct information announcement for a linked player account. Announcements
    /// ignore subscription preferences but still skip users who blocked the bot.
    /// </summary>
    public async Task<TelegramUserNotificationResult> NotifyInformationAnnouncementDirectAsync(
        UserAccount user,
        InformationAnnouncement announcement,
        string dedupKey,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled)
            return TelegramUserNotificationResult.NotQueued("telegram_disabled");
        if (announcement == null || user == null)
            return TelegramUserNotificationResult.NotQueued("invalid");

        var title = Truncate(announcement.Title, 200) ?? string.Empty;
        var text = Truncate(announcement.Text, 3500) ?? string.Empty;

        return await EnqueueUserNotificationDetailedAsync(
            user,
            TelegramNotificationEventTypes.AnnouncementDirect,
            preference: TelegramNotificationPrefsSelect.Announcements,
            payload: new
            {
                announcementId = announcement.Id,
                title,
                messageText = text
            },
            dedupKey: dedupKey,
            cancellationToken);
    }

    private async Task<TelegramUserNotificationResult> EnqueueApplicationUserNotificationAsync(
        RecruitmentApplication application,
        string eventType,
        object payload,
        string dedupKey,
        CancellationToken cancellationToken)
    {
        if (!Enabled)
            return TelegramUserNotificationResult.NotQueued("telegram_disabled");

        try
        {
            UserAccount? user = null;
            if (application.UserId.HasValue)
            {
                user = await _context.McAuthAccounts
                    .AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Id == application.UserId.Value, cancellationToken);
            }

            user ??= await _context.McAuthAccounts
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.TelegramId == application.TelegramId, cancellationToken);

            if (user != null)
            {
                var prefs = await _context.TelegramNotificationPrefs
                    .AsNoTracking()
                    .FirstOrDefaultAsync(p => p.UserId == user.Id, cancellationToken);
                if (prefs?.IsBotBlocked == true)
                    return TelegramUserNotificationResult.NotQueued("bot_blocked");
            }

            if (application.TelegramId <= 0)
                return TelegramUserNotificationResult.NotQueued("telegram_not_linked");

            var notification = CreateNotification(
                eventType,
                user?.Id,
                application.TelegramId,
                payload,
                NormalizeDedupKey(dedupKey));

            var inserted = await InsertNotificationAsync(notification, cancellationToken);
            return inserted
                ? TelegramUserNotificationResult.QueuedResult
                : TelegramUserNotificationResult.NotQueued("duplicate");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enqueue application notification");
            return TelegramUserNotificationResult.NotQueued("error");
        }
    }

    private async Task<TelegramUserNotificationResult> NotifyReportUserAsync(
        ClientReport report,
        string eventType,
        object payload,
        string dedupKey,
        CancellationToken cancellationToken)
    {
        if (!Enabled)
            return TelegramUserNotificationResult.NotQueued("telegram_disabled");

        if (!report.UserId.HasValue)
            return TelegramUserNotificationResult.NotQueued("anonymous");

        try
        {
            var user = await _context.McAuthAccounts
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == report.UserId.Value, cancellationToken);
            if (user == null)
                return TelegramUserNotificationResult.NotQueued("user_not_found");

            return await EnqueueUserNotificationDetailedAsync(
                user,
                eventType,
                preference: TelegramNotificationPrefsSelect.ReportUpdates,
                payload,
                dedupKey,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enqueue report notification for user");
            return TelegramUserNotificationResult.NotQueued("error");
        }
    }

    // ---------------------------------------------------------------------
    // User notification prefs / internal endpoints
    // ---------------------------------------------------------------------

    public async Task<List<TelegramLeasedNotificationDto>> LeaseAsync(
        int limit,
        int leaseSeconds,
        CancellationToken cancellationToken = default)
    {
        var effectiveLimit = Math.Clamp(limit > 0 ? limit : 20, 1, 50);
        var configuredLease = Math.Max(1, Options.NotificationLeaseSeconds);
        var effectiveLease = Math.Clamp(leaseSeconds > 0 ? leaseSeconds : configuredLease, 1, 3600);
        var now = DateTimeOffset.UtcNow;
        var leasedUntil = now.AddSeconds(effectiveLease);

        if (_context.Database.IsNpgsql())
            return await LeasePostgresAsync(effectiveLimit, now, leasedUntil, cancellationToken);

        return await LeaseSqliteAsync(effectiveLimit, now, leasedUntil, cancellationToken);
    }

    private async Task<List<TelegramLeasedNotificationDto>> LeasePostgresAsync(
        int limit,
        DateTimeOffset now,
        DateTimeOffset leasedUntil,
        CancellationToken cancellationToken)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        var ids = new List<long>(limit);
        var connection = _context.Database.GetDbConnection();
        var dbTransaction = transaction.GetDbTransaction();

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = dbTransaction;
            command.CommandText = """
                SELECT id
                FROM telegram_notifications
                WHERE (status = 'pending' AND next_attempt_at <= @now)
                   OR (status = 'leased' AND leased_until < @now)
                ORDER BY created_at ASC, id ASC
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
                """;

            var nowParameter = command.CreateParameter();
            nowParameter.ParameterName = "@now";
            nowParameter.Value = now;
            command.Parameters.Add(nowParameter);

            var limitParameter = command.CreateParameter();
            limitParameter.ParameterName = "@limit";
            limitParameter.Value = limit;
            command.Parameters.Add(limitParameter);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                ids.Add(reader.GetInt64(0));
        }

        if (ids.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new List<TelegramLeasedNotificationDto>();
        }

        await _context.TelegramNotifications
            .Where(n => ids.Contains(n.Id))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(n => n.Status, TelegramNotificationStatuses.Leased)
                .SetProperty(n => n.LeasedUntil, leasedUntil), cancellationToken);

        var rows = await _context.TelegramNotifications
            .AsNoTracking()
            .Where(n => ids.Contains(n.Id))
            .ToListAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return rows
            .OrderBy(n => n.CreatedAt)
            .ThenBy(n => n.Id)
            .Select(ToLeasedDto)
            .ToList();
    }

    private async Task<List<TelegramLeasedNotificationDto>> LeaseSqliteAsync(
        int limit,
        DateTimeOffset now,
        DateTimeOffset leasedUntil,
        CancellationToken cancellationToken)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // SQLite cannot compare DateTimeOffset in SQL reliably; filter and order in memory.
        var candidates = await _context.TelegramNotifications
            .Where(n => n.Status == TelegramNotificationStatuses.Pending ||
                        n.Status == TelegramNotificationStatuses.Leased)
            .ToListAsync(cancellationToken);

        var selected = candidates
            .Where(n =>
                (n.Status == TelegramNotificationStatuses.Pending && n.NextAttemptAt <= now) ||
                (n.Status == TelegramNotificationStatuses.Leased &&
                 n.LeasedUntil.HasValue && n.LeasedUntil.Value < now))
            .OrderBy(n => n.CreatedAt)
            .ThenBy(n => n.Id)
            .Take(limit)
            .ToList();

        foreach (var row in selected)
        {
            row.Status = TelegramNotificationStatuses.Leased;
            row.LeasedUntil = leasedUntil;
        }

        if (selected.Count > 0)
            await _context.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return selected.Select(ToLeasedDto).ToList();
    }

    private static TelegramLeasedNotificationDto ToLeasedDto(TelegramNotification notification)
    {
        JsonElement payload;
        try
        {
            using var document = JsonDocument.Parse(notification.PayloadJson);
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            payload = JsonSerializer.SerializeToElement(new { });
        }

        return new TelegramLeasedNotificationDto
        {
            Id = notification.Id,
            ChatId = notification.ChatId,
            EventType = notification.EventType,
            Payload = payload,
            Attempts = notification.Attempts,
            CreatedAt = notification.CreatedAt
        };
    }

    public async Task<int> AckAsync(
        IReadOnlyList<TelegramNotificationAckResultDto> results,
        CancellationToken cancellationToken = default)
    {
        if (results == null || results.Count == 0)
            return 0;

        var maxAttempts = Math.Max(1, Options.NotificationMaxAttempts);
        var now = DateTimeOffset.UtcNow;
        var processed = 0;

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        foreach (var result in results)
        {
            var outcome = (result.Outcome ?? string.Empty).Trim().ToLowerInvariant();
            if (outcome is not ("sent" or "retry" or "failed" or "blocked"))
                continue;

            var notification = await _context.TelegramNotifications
                .FirstOrDefaultAsync(n => n.Id == result.Id, cancellationToken);

            if (notification == null ||
                notification.Status != TelegramNotificationStatuses.Leased)
            {
                continue;
            }

            var error = string.IsNullOrWhiteSpace(result.Error)
                ? null
                : Truncate(result.Error, 500);
            notification.Attempts = checked(notification.Attempts + 1);
            notification.LeasedUntil = null;

            switch (outcome)
            {
                case "sent":
                    notification.Status = TelegramNotificationStatuses.Sent;
                    notification.ProcessedAt = now;
                    notification.LastError = null;
                    break;

                case "failed":
                    notification.Status = TelegramNotificationStatuses.Failed;
                    notification.ProcessedAt = now;
                    notification.LastError = error ?? "failed";
                    break;

                case "retry":
                    if (notification.Attempts >= maxAttempts)
                    {
                        notification.Status = TelegramNotificationStatuses.Failed;
                        notification.ProcessedAt = now;
                        notification.LastError = error ?? "max_attempts";
                    }
                    else
                    {
                        var backoff = GetBackoff(notification.Attempts);
                        var retryAfter = result.RetryAfterSeconds.HasValue
                            ? TimeSpan.FromSeconds(Math.Max(0, result.RetryAfterSeconds.Value))
                            : TimeSpan.Zero;
                        if (retryAfter > backoff)
                            backoff = retryAfter;

                        notification.Status = TelegramNotificationStatuses.Pending;
                        notification.NextAttemptAt = now.Add(backoff);
                        notification.ProcessedAt = null;
                        notification.LastError = error;
                    }
                    break;

                case "blocked":
                    notification.Status = TelegramNotificationStatuses.Blocked;
                    notification.ProcessedAt = now;
                    notification.LastError = error ?? "bot_blocked_by_user";

                    var pendingToBlock = await _context.TelegramNotifications
                        .Where(n => n.Id != notification.Id &&
                                    n.Status == TelegramNotificationStatuses.Pending &&
                                    (n.ChatId == notification.ChatId ||
                                     (notification.UserId.HasValue && n.UserId == notification.UserId)))
                        .ToListAsync(cancellationToken);

                    foreach (var pending in pendingToBlock)
                    {
                        pending.Status = TelegramNotificationStatuses.Blocked;
                        pending.ProcessedAt = now;
                        pending.LeasedUntil = null;
                        pending.LastError = error ?? "bot_blocked_by_user";
                    }

                    if (notification.UserId.HasValue)
                    {
                        var prefs = await _context.TelegramNotificationPrefs
                            .FirstOrDefaultAsync(p => p.UserId == notification.UserId.Value, cancellationToken);

                        if (prefs == null)
                        {
                            _context.TelegramNotificationPrefs.Add(new TelegramNotificationPrefs
                            {
                                UserId = notification.UserId.Value,
                                LoginNewIp = true,
                                PasswordChanged = true,
                                BanEvents = true,
                                IsBotBlocked = true,
                                UpdatedAt = now
                            });
                        }
                        else
                        {
                            prefs.IsBotBlocked = true;
                            prefs.UpdatedAt = now;
                        }
                    }
                    else
                    {
                        _logger.LogError(
                            "Telegram bot is blocked in admin alert chat {ChatId}; pending group notifications were marked blocked.",
                            notification.ChatId);
                    }
                    break;
            }

            await _context.SaveChangesAsync(cancellationToken);
            processed++;
        }

        await transaction.CommitAsync(cancellationToken);
        return processed;
    }

    private static TimeSpan GetBackoff(int attempts)
    {
        var index = Math.Clamp(attempts - 1, 0, RetryBackoff.Length - 1);
        return RetryBackoff[index];
    }

    public async Task<TelegramNotificationPrefsDto?> GetPrefsAsync(
        long telegramId,
        CancellationToken cancellationToken = default)
    {
        var user = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(u => u.TelegramId == telegramId)
            .Select(u => new { u.Id, u.Username, u.RealName })
            .FirstOrDefaultAsync(cancellationToken);

        if (user == null)
            return null;

        var prefs = await _context.TelegramNotificationPrefs
            .FirstOrDefaultAsync(p => p.UserId == user.Id, cancellationToken);

        if (prefs != null && prefs.IsBotBlocked)
        {
            prefs.IsBotBlocked = false;
            prefs.UpdatedAt = DateTimeOffset.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
        }

        return new TelegramNotificationPrefsDto
        {
            Username = user.Username,
            RealName = user.RealName,
            LoginNewIp = prefs?.LoginNewIp ?? true,
            PasswordChanged = prefs?.PasswordChanged ?? true,
            BanEvents = prefs?.BanEvents ?? true,
            IsBotBlocked = false
        };
    }

    public async Task<TelegramNotificationPrefsDto?> UpdatePrefsAsync(
        long telegramId,
        TelegramUpdateNotificationPrefsRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var user = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(u => u.TelegramId == telegramId)
            .Select(u => new { u.Id, u.Username, u.RealName })
            .FirstOrDefaultAsync(cancellationToken);

        if (user == null)
            return null;

        var prefs = await _context.TelegramNotificationPrefs
            .FirstOrDefaultAsync(p => p.UserId == user.Id, cancellationToken);

        if (prefs == null)
        {
            prefs = new TelegramNotificationPrefs
            {
                UserId = user.Id,
                LoginNewIp = true,
                PasswordChanged = true,
                BanEvents = true,
                IsBotBlocked = false,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _context.TelegramNotificationPrefs.Add(prefs);
        }

        if (request.LoginNewIp.HasValue)
            prefs.LoginNewIp = request.LoginNewIp.Value;
        if (request.PasswordChanged.HasValue)
            prefs.PasswordChanged = request.PasswordChanged.Value;
        if (request.BanEvents.HasValue)
            prefs.BanEvents = request.BanEvents.Value;

        prefs.IsBotBlocked = false;
        prefs.UpdatedAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        return new TelegramNotificationPrefsDto
        {
            Username = user.Username,
            RealName = user.RealName,
            LoginNewIp = prefs.LoginNewIp,
            PasswordChanged = prefs.PasswordChanged,
            BanEvents = prefs.BanEvents,
            IsBotBlocked = false
        };
    }

    public static async Task MarkPendingUnlinkedAsync(
        AppDbContext context,
        long userId,
        long telegramId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await context.TelegramNotifications
            .Where(n => n.Status == TelegramNotificationStatuses.Pending &&
                        (n.UserId == userId || n.ChatId == telegramId))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(n => n.Status, TelegramNotificationStatuses.Failed)
                .SetProperty(n => n.LastError, UnlinkedLastError)
                .SetProperty(n => n.ProcessedAt, now)
                .SetProperty(n => n.LeasedUntil, (DateTimeOffset?)null), cancellationToken);
    }

    // ---------------------------------------------------------------------
    // Outbox insertion
    // ---------------------------------------------------------------------

    private enum TelegramNotificationPrefsSelect
    {
        LoginNewIp,
        PasswordChanged,
        BanEvents,
        ReportUpdates,
        Announcements
    }

    private async Task<bool> EnqueueUserNotificationAsync(
        UserAccount user,
        string eventType,
        TelegramNotificationPrefsSelect preference,
        object payload,
        string dedupKey,
        CancellationToken cancellationToken)
    {
        var result = await EnqueueUserNotificationDetailedAsync(
            user, eventType, preference, payload, dedupKey, cancellationToken);
        return result.Queued;
    }

    private async Task<TelegramUserNotificationResult> EnqueueUserNotificationDetailedAsync(
        UserAccount user,
        string eventType,
        TelegramNotificationPrefsSelect preference,
        object payload,
        string dedupKey,
        CancellationToken cancellationToken)
    {
        if (!Enabled)
            return TelegramUserNotificationResult.NotQueued("telegram_disabled");

        try
        {
            if (user.TelegramId is not long telegramId || telegramId <= 0)
                return TelegramUserNotificationResult.NotQueued("telegram_not_linked");

            var prefs = await _context.TelegramNotificationPrefs
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.UserId == user.Id, cancellationToken);

            if (prefs?.IsBotBlocked == true)
                return TelegramUserNotificationResult.NotQueued("bot_blocked");

            var allowed = preference switch
            {
                TelegramNotificationPrefsSelect.LoginNewIp => prefs?.LoginNewIp ?? true,
                TelegramNotificationPrefsSelect.PasswordChanged => prefs?.PasswordChanged ?? true,
                TelegramNotificationPrefsSelect.BanEvents => prefs?.BanEvents ?? true,
                TelegramNotificationPrefsSelect.ReportUpdates => true,
                TelegramNotificationPrefsSelect.Announcements => true,
                _ => false
            };
            if (!allowed)
                return TelegramUserNotificationResult.NotQueued("preference_disabled");

            var notification = CreateNotification(
                eventType,
                user.Id,
                telegramId,
                payload,
                NormalizeDedupKey(dedupKey));

            var inserted = await InsertNotificationAsync(notification, cancellationToken);
            return inserted
                ? TelegramUserNotificationResult.QueuedResult
                : TelegramUserNotificationResult.NotQueued("duplicate");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enqueue Telegram notification");
            return TelegramUserNotificationResult.NotQueued("error");
        }
    }

    private async Task<bool> EnqueueAdminNotificationAsync(
        string eventType,
        string requiredPermission,
        object payload,
        string dedupBaseKey,
        CancellationToken cancellationToken)
    {
        if (!Enabled)
            return false;

        try
        {
            return await EnqueueAdminNotificationCoreAsync(
                eventType, requiredPermission, payload, dedupBaseKey, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enqueue team Telegram notification");
            return false;
        }
    }

    private async Task<bool> EnqueueAdminNotificationCoreAsync(
        string eventType,
        string requiredPermission,
        object payload,
        string dedupBaseKey,
        CancellationToken cancellationToken)
    {
        if (Options.AdminAlertChatId is long adminChatId && adminChatId != 0)
        {
            var notification = CreateNotification(
                eventType,
                userId: null,
                chatId: adminChatId,
                payload,
                NormalizeDedupKey(dedupBaseKey));
            return await InsertNotificationAsync(notification, cancellationToken);
        }

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var users = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(u => u.TelegramId != null)
            .Select(u => new { u.Id, u.TelegramId, u.Role })
            .ToListAsync(cancellationToken);

        if (users.Count == 0)
            return false;

        var userIds = users.Select(u => u.Id).ToList();
        var blockedIds = await _context.TelegramNotificationPrefs
            .AsNoTracking()
            .Where(p => userIds.Contains(p.UserId) && p.IsBotBlocked)
            .Select(p => p.UserId)
            .ToListAsync(cancellationToken);
        var blockedSet = blockedIds.ToHashSet();

        var bannedIds = await _context.UserBans
            .AsNoTracking()
            .Where(b => userIds.Contains(b.UserId) &&
                        b.IsActive &&
                        (b.ExpiresAt == null || b.ExpiresAt > nowUnix))
            .Select(b => b.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var bannedSet = bannedIds.ToHashSet();

        var rolePermissions = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var recipients = new List<(long UserId, long ChatId)>();

        foreach (var user in users)
        {
            if (user.TelegramId is not long chatId || chatId <= 0)
                continue;
            if (blockedSet.Contains(user.Id) || bannedSet.Contains(user.Id))
                continue;

            var role = user.Role ?? string.Empty;
            if (!rolePermissions.TryGetValue(role, out var allowed))
            {
                allowed = await _permissions.HasPermissionAsync(
                    role, requiredPermission, cancellationToken);
                rolePermissions[role] = allowed;
            }

            if (!allowed)
                continue;

            recipients.Add((user.Id, chatId));
        }

        if (recipients.Count == 0)
            return false;

        var anyInserted = false;
        foreach (var recipient in recipients)
        {
            var key = recipients.Count == 1
                ? dedupBaseKey
                : $"{dedupBaseKey}:{recipient.ChatId}";

            var notification = CreateNotification(
                eventType,
                recipient.UserId,
                recipient.ChatId,
                payload,
                NormalizeDedupKey(key));

            if (await InsertNotificationAsync(notification, cancellationToken))
                anyInserted = true;
        }

        return anyInserted;
    }

    private static TelegramNotification CreateNotification(
        string eventType,
        long? userId,
        long chatId,
        object payload,
        string dedupKey)
    {
        var now = DateTimeOffset.UtcNow;
        return new TelegramNotification
        {
            UserId = userId,
            ChatId = chatId,
            EventType = eventType,
            PayloadJson = JsonSerializer.Serialize(payload, PayloadJsonOptions),
            Status = TelegramNotificationStatuses.Pending,
            Attempts = 0,
            NextAttemptAt = now,
            DedupKey = dedupKey,
            CreatedAt = now
        };
    }

    private async Task<bool> InsertNotificationAsync(
        TelegramNotification notification,
        CancellationToken cancellationToken)
    {
        var transaction = _context.Database.CurrentTransaction;
        string? savepoint = null;

        try
        {
            if (transaction != null)
            {
                savepoint = "tg_notify_" + Guid.NewGuid().ToString("N");
                await transaction.CreateSavepointAsync(savepoint, cancellationToken);
            }

            _context.TelegramNotifications.Add(notification);
            await _context.SaveChangesAsync(cancellationToken);

            if (transaction != null && savepoint != null)
                await transaction.ReleaseSavepointAsync(savepoint, cancellationToken);

            AppMetrics.TelegramNotificationEnqueued(notification.EventType);
            return true;
        }
        catch (Exception ex)
        {
            if (transaction != null && savepoint != null)
            {
                try
                {
                    await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                }
                catch (Exception rollbackEx)
                {
                    _logger.LogWarning(rollbackEx, "Failed to rollback Telegram notification savepoint");
                }
            }

            _context.Entry(notification).State = EntityState.Detached;

            if (IsUniqueViolation(ex))
                return false;

            _logger.LogWarning(ex, "Failed to enqueue Telegram notification");
            return false;
        }
    }

    private static bool IsUniqueViolation(Exception ex)
    {
        if (ex is DbUpdateException update && update.InnerException != null)
            ex = update.InnerException;

        if (ex is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            return true;

        return ex.GetType().Name == "SqliteException" &&
               ex.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (value == null)
            return null;

        var cleaned = value.Trim();
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }
}

public sealed record TelegramUserNotificationResult(bool Queued, string? Reason)
{
    public static TelegramUserNotificationResult QueuedResult { get; } = new(true, null);

    public static TelegramUserNotificationResult NotQueued(string reason) => new(false, reason);
}
