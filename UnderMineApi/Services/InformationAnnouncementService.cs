using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services.Security;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Services;

/// <summary>
/// CRUD and delivery for admin-authored informational announcements. Group announcements are
/// queued to selected known Telegram chats; direct announcements are queued to linked player
/// accounts filtered by role and optional active-ban exclusion.
/// </summary>
public sealed class InformationAnnouncementService
{
    private const int MaxTitleLength = 200;
    private const int MaxTextLength = 3500;
    private const int MaxChatIds = 50;
    private const string AuditTargetType = "information_announcement";

    private static readonly HashSet<string> AllowedTargetRoles = new(StringComparer.Ordinal)
    {
        Roles.User,
        Roles.Moderator,
        Roles.Admin
    };

    private readonly AppDbContext _context;
    private readonly AdminAuditService _audit;
    private readonly TelegramNotificationService? _notifications;
    private readonly ILogger<InformationAnnouncementService> _logger;

    public InformationAnnouncementService(
        AppDbContext context,
        AdminAuditService audit,
        ILogger<InformationAnnouncementService> logger,
        TelegramNotificationService? notifications = null)
    {
        _context = context;
        _audit = audit;
        _logger = logger;
        _notifications = notifications;
    }

    public async Task<List<InformationAnnouncementDto>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        // SQLite cannot order by DateTimeOffset in SQL; sort in memory for both providers.
        var announcements = await _context.InformationAnnouncements
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        return announcements
            .OrderByDescending(a => a.UpdatedAt)
            .ThenByDescending(a => a.Id)
            .Select(ToDto)
            .ToList();
    }

    public async Task<InformationAnnouncementDto> CreateAsync(
        InformationAnnouncementWriteDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeWrite(request);
        var now = DateTimeOffset.UtcNow;
        var announcement = new InformationAnnouncement
        {
            CreatedAt = now,
            UpdatedAt = now
        };
        ApplyWrite(announcement, normalized, now);

        _context.InformationAnnouncements.Add(announcement);
        await _context.SaveChangesAsync(cancellationToken);

        await _audit.LogAsync(
            NormalizeActor(actor),
            "create_information_announcement",
            AuditTargetType,
            announcement.Id,
            BuildAuditDetails(announcement),
            cancellationToken);

        _logger.LogInformation(
            "Admin {Actor} created information announcement {AnnouncementId} (kind={Kind}).",
            NormalizeActor(actor),
            announcement.Id,
            announcement.Kind);
        return ToDto(announcement);
    }

    public async Task<InformationAnnouncementDto?> UpdateAsync(
        long id,
        InformationAnnouncementWriteDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw Invalid("Request body is required.");

        var announcement = await _context.InformationAnnouncements
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (announcement == null)
            return null;

        var normalized = NormalizeWrite(request);
        var now = DateTimeOffset.UtcNow;
        ApplyWrite(announcement, normalized, now);
        await _context.SaveChangesAsync(cancellationToken);

        await _audit.LogAsync(
            NormalizeActor(actor),
            "update_information_announcement",
            AuditTargetType,
            announcement.Id,
            BuildAuditDetails(announcement),
            cancellationToken);

        _logger.LogInformation(
            "Admin {Actor} updated information announcement {AnnouncementId} (kind={Kind}).",
            NormalizeActor(actor),
            announcement.Id,
            announcement.Kind);
        return ToDto(announcement);
    }

    public async Task<bool> DeleteAsync(
        long id,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var announcement = await _context.InformationAnnouncements
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (announcement == null)
            return false;

        var details = BuildAuditDetails(announcement);
        var kind = announcement.Kind;

        _context.InformationAnnouncements.Remove(announcement);
        await _context.SaveChangesAsync(cancellationToken);

        await _audit.LogAsync(
            NormalizeActor(actor),
            "delete_information_announcement",
            AuditTargetType,
            id,
            details,
            cancellationToken);

        _logger.LogInformation(
            "Admin {Actor} deleted information announcement {AnnouncementId} (kind={Kind}).",
            NormalizeActor(actor),
            id,
            kind);
        return true;
    }

    public async Task<InformationAnnouncementSendResponseDto> SendAsync(
        long id,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var announcement = await _context.InformationAnnouncements
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (announcement == null)
            throw new ApplicationOperationException(
                StatusCodes.Status404NotFound,
                "ANNOUNCEMENT_NOT_FOUND",
                "Information announcement not found.");

        if (!announcement.IsEnabled)
            throw new ApplicationOperationException(
                StatusCodes.Status400BadRequest,
                "ANNOUNCEMENT_DISABLED",
                "Information announcement is disabled.");

        return string.Equals(announcement.Kind, InformationAnnouncementKinds.Group, StringComparison.Ordinal)
            ? await SendGroupAsync(announcement, actor, cancellationToken)
            : string.Equals(announcement.Kind, InformationAnnouncementKinds.Direct, StringComparison.Ordinal)
                ? await SendDirectAsync(announcement, actor, cancellationToken)
                : throw Invalid("Unknown information announcement kind.");
    }

    private async Task<InformationAnnouncementSendResponseDto> SendGroupAsync(
        InformationAnnouncement announcement,
        string actor,
        CancellationToken cancellationToken)
    {
        var chatIds = ParseChatIds(announcement.ChatIdsJson);
        if (chatIds.Count == 0)
            throw new ApplicationOperationException(
                StatusCodes.Status400BadRequest,
                "ANNOUNCEMENT_CHATS_REQUIRED",
                "Select at least one chat for the announcement.");

        var chats = await _context.TelegramKnownChats
            .AsNoTracking()
            .Where(c => chatIds.Contains(c.ChatId))
            .ToListAsync(cancellationToken);
        if (chats.Count != chatIds.Count)
            throw new ApplicationOperationException(
                StatusCodes.Status400BadRequest,
                "ANNOUNCEMENT_CHAT_NOT_FOUND",
                "One or more selected chats were not found in the bot's known chats.");
        if (chats.Any(c => !c.IsAnnouncementEnabled || !TelegramKnownChatBotStatuses.IsActive(c.BotStatus)))
            throw new ApplicationOperationException(
                StatusCodes.Status400BadRequest,
                "ANNOUNCEMENT_CHAT_UNAVAILABLE",
                "One or more selected chats are disabled or the bot is not a member.");

        EnsureNotificationsEnabled();

        var byId = chats.ToDictionary(c => c.ChatId);
        var orderedChats = chatIds.Select(chatId => byId[chatId]).ToList();
        var batchId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var queued = 0;

        for (var i = 0; i < orderedChats.Count; i++)
        {
            var chat = orderedChats[i];
            var dedupKey =
                $"information_announcement.group:{announcement.Id}:{chat.ChatId}:{batchId}:{i}";
            if (await _notifications!.NotifyInformationAnnouncementGroupAsync(
                    announcement,
                    chat,
                    dedupKey,
                    cancellationToken))
            {
                queued++;
            }
        }

        var total = orderedChats.Count;
        var skipped = total - queued;
        return await CompleteSendAsync(
            announcement,
            actor,
            total,
            queued,
            skipped,
            cancellationToken);
    }

    private async Task<InformationAnnouncementSendResponseDto> SendDirectAsync(
        InformationAnnouncement announcement,
        string actor,
        CancellationToken cancellationToken)
    {
        EnsureNotificationsEnabled();

        var targetRoles = ParseTargetRoles(announcement.TargetRolesJson);
        var users = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(u => u.TelegramId != null && u.TelegramId > 0)
            .OrderBy(u => u.Id)
            .ToListAsync(cancellationToken);

        var candidates = targetRoles.Count == 0
            ? users
            : users
                .Where(u => targetRoles.Contains(
                    (u.Role ?? string.Empty).Trim(),
                    StringComparer.OrdinalIgnoreCase))
                .ToList();

        // Total is the audience after role selection; banned and bot-blocked users count as skipped.
        var total = candidates.Count;
        var bannedUserIds = new HashSet<long>();
        if (announcement.ExcludeBanned && candidates.Count > 0)
        {
            var candidateIds = candidates.Select(u => u.Id).ToList();
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var bannedIds = await _context.UserBans
                .AsNoTracking()
                .Where(b => candidateIds.Contains(b.UserId) &&
                            b.IsActive &&
                            (b.ExpiresAt == null || b.ExpiresAt > nowUnix))
                .Select(b => b.UserId)
                .Distinct()
                .ToListAsync(cancellationToken);
            bannedUserIds = bannedIds.ToHashSet();
        }

        var batchId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var queued = 0;
        var recipientIndex = 0;

        foreach (var user in candidates)
        {
            if (bannedUserIds.Contains(user.Id))
                continue;

            var telegramId = user.TelegramId ?? 0;
            var dedupKey =
                $"information_announcement.direct:{announcement.Id}:{telegramId}:{batchId}:{recipientIndex}";
            recipientIndex++;

            var result = await _notifications!.NotifyInformationAnnouncementDirectAsync(
                user,
                announcement,
                dedupKey,
                cancellationToken);
            if (result.Queued)
                queued++;
        }

        var skipped = total - queued;
        return await CompleteSendAsync(
            announcement,
            actor,
            total,
            queued,
            skipped,
            cancellationToken);
    }

    private async Task<InformationAnnouncementSendResponseDto> CompleteSendAsync(
        InformationAnnouncement announcement,
        string actor,
        int total,
        int queued,
        int skipped,
        CancellationToken cancellationToken)
    {
        var sentAt = DateTimeOffset.UtcNow;
        announcement.LastSentAt = sentAt;
        announcement.LastSentCount = queued;
        await _context.SaveChangesAsync(cancellationToken);

        await _audit.LogAsync(
            NormalizeActor(actor),
            "send_information_announcement",
            AuditTargetType,
            announcement.Id,
            BuildAuditDetails(announcement, total, queued, skipped),
            cancellationToken);

        _logger.LogInformation(
            "Admin {Actor} sent information announcement {AnnouncementId} kind={Kind} queued={Queued} skipped={Skipped} total={Total}.",
            NormalizeActor(actor),
            announcement.Id,
            announcement.Kind,
            queued,
            skipped,
            total);

        return new InformationAnnouncementSendResponseDto
        {
            Queued = queued,
            Skipped = skipped,
            Total = total,
            Kind = announcement.Kind,
            Message = BuildMessage(queued, total),
            LastSentAt = sentAt
        };
    }

    private void EnsureNotificationsEnabled()
    {
        if (_notifications == null || !_notifications.Enabled)
            throw new ApplicationOperationException(
                StatusCodes.Status503ServiceUnavailable,
                "TELEGRAM_DISABLED",
                "Telegram notifications are disabled.");
    }

    private static string BuildMessage(int queued, int total)
    {
        if (queued > 0)
            return $"Announcement queued: {queued} of {total}.";
        if (total == 0)
            return "No recipients matched the announcement.";
        return "Announcement was not queued.";
    }

    private static NormalizedAnnouncementWrite NormalizeWrite(InformationAnnouncementWriteDto? request)
    {
        if (request == null)
            throw Invalid("Request body is required.");

        var title = (request.Title ?? string.Empty).Trim();
        if (title.Length == 0)
            throw Invalid("title is required.");
        if (title.Length > MaxTitleLength)
            throw Invalid($"title must not exceed {MaxTitleLength} characters.");

        var text = (request.Text ?? string.Empty).Trim();
        if (text.Length == 0)
            throw Invalid("text is required.");
        if (text.Length > MaxTextLength)
            throw Invalid($"text must not exceed {MaxTextLength} characters.");

        var kind = string.IsNullOrWhiteSpace(request.Kind)
            ? InformationAnnouncementKinds.Group
            : request.Kind.Trim().ToLowerInvariant();
        if (!InformationAnnouncementKinds.All.Contains(kind))
            throw Invalid("kind must be group or direct.");

        var chatIds = NormalizeChatIds(request.ChatIds);
        var targetRoles = NormalizeTargetRoles(request.TargetRoles);

        if (kind == InformationAnnouncementKinds.Direct)
            chatIds.Clear();
        if (kind == InformationAnnouncementKinds.Group)
            targetRoles.Clear();

        return new NormalizedAnnouncementWrite(
            title,
            text,
            kind,
            request.IsEnabled,
            chatIds,
            targetRoles,
            request.ExcludeBanned);
    }

    private static List<long> NormalizeChatIds(IEnumerable<long>? ids)
    {
        var normalized = new List<long>();
        var seen = new HashSet<long>();
        foreach (var id in ids ?? Array.Empty<long>())
        {
            if (id == 0 || !seen.Add(id))
                continue;
            normalized.Add(id);
            if (normalized.Count > MaxChatIds)
                throw Invalid($"chatIds must not contain more than {MaxChatIds} chats.");
        }

        return normalized;
    }

    private static List<string> NormalizeTargetRoles(IEnumerable<string?>? roles)
    {
        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in roles ?? Array.Empty<string?>())
        {
            var role = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (!AllowedTargetRoles.Contains(role))
                throw Invalid("targetRoles may only contain user, moderator or admin.");
            if (seen.Add(role))
                normalized.Add(role);
        }

        return normalized;
    }

    private static void ApplyWrite(
        InformationAnnouncement announcement,
        NormalizedAnnouncementWrite write,
        DateTimeOffset now)
    {
        announcement.Title = write.Title;
        announcement.Text = write.Text;
        announcement.Kind = write.Kind;
        announcement.IsEnabled = write.IsEnabled;
        announcement.ChatIdsJson = SerializeChatIds(write.ChatIds);
        announcement.TargetRolesJson = SerializeTargetRoles(write.TargetRoles);
        announcement.ExcludeBanned = write.ExcludeBanned;
        announcement.UpdatedAt = now;
    }

    public static List<long> ParseChatIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new List<long>();
        try
        {
            var parsed = JsonSerializer.Deserialize<List<long>>(json);
            return parsed == null
                ? new List<long>()
                : parsed.Where(id => id != 0).Distinct().ToList();
        }
        catch (JsonException)
        {
            return new List<long>();
        }
    }

    private static List<string> ParseTargetRoles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new List<string>();
        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(json);
            if (parsed == null)
                return new List<string>();

            var roles = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in parsed)
            {
                var role = (raw ?? string.Empty).Trim().ToLowerInvariant();
                if (role.Length == 0 || !AllowedTargetRoles.Contains(role))
                    continue;
                if (seen.Add(role))
                    roles.Add(role);
            }

            return roles;
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    private static string? SerializeChatIds(List<long> ids) =>
        ids.Count == 0 ? null : JsonSerializer.Serialize(ids);

    private static string? SerializeTargetRoles(List<string> roles) =>
        roles.Count == 0 ? null : JsonSerializer.Serialize(roles);

    private static string BuildAuditDetails(
        InformationAnnouncement announcement,
        int? total = null,
        int? queued = null,
        int? skipped = null)
    {
        var parts = new List<string>
        {
            $"id={announcement.Id}",
            $"kind={announcement.Kind}",
            $"enabled={(announcement.IsEnabled ? "true" : "false")}",
            $"excludeBanned={(announcement.ExcludeBanned ? "true" : "false")}",
            $"chats={ParseChatIds(announcement.ChatIdsJson).Count}",
            $"roles={ParseTargetRoles(announcement.TargetRolesJson).Count}"
        };
        if (total.HasValue)
            parts.Add($"total={total.Value}");
        if (queued.HasValue)
            parts.Add($"queued={queued.Value}");
        if (skipped.HasValue)
            parts.Add($"skipped={skipped.Value}");
        return string.Join("; ", parts);
    }

    private static InformationAnnouncementDto ToDto(InformationAnnouncement announcement) => new()
    {
        Id = announcement.Id,
        Title = announcement.Title,
        Text = announcement.Text,
        Kind = announcement.Kind,
        IsEnabled = announcement.IsEnabled,
        ChatIds = ParseChatIds(announcement.ChatIdsJson).ToArray(),
        TargetRoles = ParseTargetRoles(announcement.TargetRolesJson).ToArray(),
        ExcludeBanned = announcement.ExcludeBanned,
        LastSentAt = announcement.LastSentAt,
        LastSentCount = announcement.LastSentCount,
        CreatedAt = announcement.CreatedAt,
        UpdatedAt = announcement.UpdatedAt
    };

    private static string NormalizeActor(string? actor)
    {
        var cleaned = LogSanitizer.Clean(actor).Trim();
        return cleaned.Length == 0
            ? "system"
            : cleaned.Length <= 100 ? cleaned : cleaned[..100];
    }

    private static ApplicationOperationException Invalid(string message) =>
        new(StatusCodes.Status400BadRequest, "INVALID_REQUEST", message);

    private sealed record NormalizedAnnouncementWrite(
        string Title,
        string Text,
        string Kind,
        bool IsEnabled,
        List<long> ChatIds,
        List<string> TargetRoles,
        bool ExcludeBanned);
}
