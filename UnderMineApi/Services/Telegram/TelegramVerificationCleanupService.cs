using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;

namespace UnderMineApi.Services.Telegram;

/// <summary>
/// Deletes old Telegram challenge rows and, when verification is enforced, abandoned
/// unverified registrations. The latter must not accumulate logins/device/IP quota.
/// </summary>
public sealed class TelegramVerificationCleanupService : BackgroundService
{
    private const int ChallengeRetentionHours = 24;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<TelegramVerificationCleanupService> _logger;

    public TelegramVerificationCleanupService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<TelegramVerificationCleanupService> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalMinutes = Math.Max(
            1, _configuration.GetValue("TelegramBot:CleanupIntervalMinutes", 60));
        var interval = TimeSpan.FromMinutes(intervalMinutes);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var verificationRequired = _configuration.GetValue(
                    "TelegramBot:VerificationRequired", false);
                var retentionHours = Math.Max(0, _configuration.GetValue(
                    "TelegramBot:UnverifiedAccountRetentionHours", 24));
                var supportRetentionDays = Math.Max(0, _configuration.GetValue(
                    "TelegramBot:SupportRetentionDays", 90));
                var notificationRetentionDays = Math.Max(0, _configuration.GetValue(
                    "TelegramBot:NotificationRetentionDays", 7));

                var result = await CleanupAsync(
                    context,
                    verificationRequired,
                    retentionHours,
                    DateTime.UtcNow,
                    supportRetentionDays,
                    stoppingToken,
                    notificationRetentionDays);

                if (result.Challenges > 0 || result.Accounts > 0 ||
                    result.SupportTickets > 0 || result.Notifications > 0)
                {
                    _logger.LogInformation(
                        "Telegram cleanup removed {Challenges} challenge(s), {Accounts} unverified account(s), {SupportTickets} support ticket(s) and {Notifications} notification(s)",
                        result.Challenges,
                        result.Accounts,
                        result.SupportTickets,
                        result.Notifications);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Telegram verification cleanup failed");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Testable cleanup core. Challenge history is retained for 24 hours after expiry/use.
    /// Unverified accounts are removed only when verification is required and the configured
    /// retention is non-zero; confirmed accounts and administrators are never touched.
    /// </summary>
    internal static async Task<(int Challenges, int Accounts, int SupportTickets, int Notifications)> CleanupAsync(
        AppDbContext context,
        bool verificationRequired,
        int unverifiedAccountRetentionHours,
        DateTime nowUtc,
        int supportRetentionDays = 0,
        CancellationToken cancellationToken = default,
        int notificationRetentionDays = 7)
    {
        var cutoff = nowUtc.AddHours(-ChallengeRetentionHours);

        var challenges = await context.TelegramVerifications
            .Where(v => v.ExpiresAt < cutoff || (v.ConsumedAt != null && v.ConsumedAt < cutoff))
            .ExecuteDeleteAsync(cancellationToken);

        var accounts = 0;

        if (verificationRequired && unverifiedAccountRetentionHours > 0)
        {
            var accountCutoff = new DateTimeOffset(nowUtc)
                .AddHours(-unverifiedAccountRetentionHours)
                .ToUnixTimeSeconds();

            accounts = await context.McAuthAccounts
                .Where(u => !u.IsTelegramVerified &&
                            u.TelegramId == null &&
                            u.Role == "user" &&
                            (u.LastLogin == null || u.LastLogin == 0) &&
                            u.RegDate < accountCutoff)
                .ExecuteDeleteAsync(cancellationToken);
        }

        var supportTickets = 0;
        if (supportRetentionDays > 0)
        {
            var ticketCutoff = new DateTimeOffset(nowUtc).AddDays(-supportRetentionDays);
            // SQLite (test provider) cannot compare DateTimeOffset in SQL.
            var candidates = await context.SupportTickets
                .Where(t => t.Status == UnderMineApi.Models.SupportTicketStatuses.Closed)
                .Select(t => new { t.Id, t.ClosedAt })
                .ToListAsync(cancellationToken);

            var ticketIds = candidates
                .Where(t => t.ClosedAt.HasValue && t.ClosedAt.Value < ticketCutoff)
                .Select(t => t.Id)
                .ToList();

            if (ticketIds.Count > 0)
            {
                await context.SupportTicketMessages
                    .Where(m => ticketIds.Contains(m.TicketId))
                    .ExecuteDeleteAsync(cancellationToken);

                supportTickets = await context.SupportTickets
                    .Where(t => ticketIds.Contains(t.Id))
                    .ExecuteDeleteAsync(cancellationToken);
            }
        }

        var notifications = 0;
        if (notificationRetentionDays > 0)
        {
            var notificationCutoff = new DateTimeOffset(nowUtc).AddDays(-notificationRetentionDays);
            // SQLite (test provider) cannot compare DateTimeOffset in SQL; filter client-side.
            var candidates = await context.TelegramNotifications
                .AsNoTracking()
                .Where(n => n.ProcessedAt != null &&
                            (n.Status == UnderMineApi.Models.TelegramNotificationStatuses.Sent ||
                             n.Status == UnderMineApi.Models.TelegramNotificationStatuses.Failed ||
                             n.Status == UnderMineApi.Models.TelegramNotificationStatuses.Blocked))
                .Select(n => new { n.Id, n.ProcessedAt })
                .ToListAsync(cancellationToken);

            var notificationIds = candidates
                .Where(n => n.ProcessedAt.HasValue && n.ProcessedAt.Value < notificationCutoff)
                .Select(n => n.Id)
                .ToList();

            if (notificationIds.Count > 0)
            {
                notifications = await context.TelegramNotifications
                    .Where(n => notificationIds.Contains(n.Id))
                    .ExecuteDeleteAsync(cancellationToken);
            }
        }

        return (challenges, accounts, supportTickets, notifications);
    }
}
