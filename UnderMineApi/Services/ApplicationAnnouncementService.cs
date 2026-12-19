using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Services;

/// <summary>
/// Manages known Telegram chats/channels and queues recruitment campaign announcements
/// through the transactional outbox.
/// </summary>
public sealed class ApplicationAnnouncementService
{
    private readonly AppDbContext _context;
    private readonly AdminAuditService _audit;
    private readonly TelegramNotificationService? _notifications;
    private readonly ILogger<ApplicationAnnouncementService> _logger;

    public ApplicationAnnouncementService(
        AppDbContext context,
        AdminAuditService audit,
        ILogger<ApplicationAnnouncementService> logger,
        TelegramNotificationService? notifications = null)
    {
        _context = context;
        _audit = audit;
        _logger = logger;
        _notifications = notifications;
    }

    public async Task<TelegramKnownChatDto> SyncChatAsync(
        TelegramKnownChatSyncDto request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw Invalid("Request body is required.");
        if (request.ChatId == 0)
            throw Invalid("chatId must be a non-zero Telegram chat id.");

        var chatType = NormalizeChatType(request.ChatType, required: true)!;
        var botStatus = NormalizeBotStatus(request.BotStatus, required: true)!;
        var title = NormalizeTitle(request.Title, request.ChatId);
        var username = NormalizeUsername(request.Username);
        var threadId = NormalizeThreadId(request.DefaultThreadId);
        if (threadId.HasValue && chatType != TelegramKnownChatTypes.Supergroup)
            threadId = null;

        var chat = await _context.TelegramKnownChats
            .FirstOrDefaultAsync(c => c.ChatId == request.ChatId, cancellationToken);
        if (chat == null)
        {
            chat = new TelegramKnownChat
            {
                ChatId = request.ChatId,
                IsAnnouncementEnabled = request.IsAnnouncementEnabled
                                      ?? !(request.IsSupportGroup ?? false)
            };
            _context.TelegramKnownChats.Add(chat);
        }
        else if (request.IsAnnouncementEnabled.HasValue)
        {
            chat.IsAnnouncementEnabled = request.IsAnnouncementEnabled.Value;
        }

        chat.ChatType = chatType;
        chat.Title = title;
        chat.Username = username;
        chat.BotStatus = botStatus;
        if (chatType != TelegramKnownChatTypes.Supergroup)
            chat.DefaultThreadId = null;
        else if (request.DefaultThreadId.HasValue)
            chat.DefaultThreadId = threadId;
        chat.UpdatedAt = DateTimeOffset.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation(
            "Telegram known chat synced: {ChatId} type={ChatType} status={BotStatus}.",
            chat.ChatId,
            chat.ChatType,
            chat.BotStatus);
        return ToDto(chat);
    }

    public async Task<List<TelegramKnownChatDto>> ListChatsAsync(CancellationToken cancellationToken = default)
    {
        var chats = await _context.TelegramKnownChats
            .AsNoTracking()
            .OrderByDescending(c => c.IsAnnouncementEnabled)
            .ThenBy(c => c.Title)
            .ThenBy(c => c.ChatId)
            .ToListAsync(cancellationToken);
        return chats.Select(ToDto).ToList();
    }

    public async Task<TelegramKnownChatDto> UpsertChatAsync(
        AnnouncementChatWriteDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw Invalid("Request body is required.");
        if (request.ChatId == 0)
            throw Invalid("Укажите корректный Telegram ID чата (например, -1001234567890).");

        var existing = await _context.TelegramKnownChats
            .FirstOrDefaultAsync(c => c.ChatId == request.ChatId, cancellationToken);
        var chatType = NormalizeChatType(request.ChatType, required: false)
                       ?? existing?.ChatType
                       ?? TelegramKnownChatTypes.Supergroup;
        var threadId = NormalizeThreadId(request.DefaultThreadId);
        if (threadId.HasValue && chatType != TelegramKnownChatTypes.Supergroup)
            chatType = TelegramKnownChatTypes.Supergroup;

        var chat = existing ?? new TelegramKnownChat
        {
            ChatId = request.ChatId,
            BotStatus = TelegramKnownChatBotStatuses.Member,
            IsAnnouncementEnabled = request.IsAnnouncementEnabled ?? true
        };
        if (existing == null)
            _context.TelegramKnownChats.Add(chat);

        chat.ChatType = chatType;
        chat.Title = NormalizeTitle(request.Title, request.ChatId, existing?.Title);
        chat.Username = NormalizeUsername(request.Username) ?? existing?.Username;
        if (request.DefaultThreadId.HasValue)
            chat.DefaultThreadId = threadId;
        if (request.IsAnnouncementEnabled.HasValue)
            chat.IsAnnouncementEnabled = request.IsAnnouncementEnabled.Value;
        chat.UpdatedAt = DateTimeOffset.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);
        await _audit.LogAsync(
            NormalizeActor(actor),
            "update_announcement_chat",
            "telegram_known_chat",
            chat.ChatId,
            $"chatType={chat.ChatType}; enabled={(chat.IsAnnouncementEnabled ? "true" : "false")}; threadId={(chat.DefaultThreadId?.ToString() ?? "none")}",
            cancellationToken);
        return ToDto(chat);
    }

    public async Task<bool> RemoveChatAsync(
        long chatId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var chat = await _context.TelegramKnownChats
            .FirstOrDefaultAsync(c => c.ChatId == chatId, cancellationToken);
        if (chat == null)
            return false;

        _context.TelegramKnownChats.Remove(chat);
        await _context.SaveChangesAsync(cancellationToken);
        await _audit.LogAsync(
            NormalizeActor(actor),
            "delete_announcement_chat",
            "telegram_known_chat",
            chatId,
            "deleted=true",
            cancellationToken);
        return true;
    }

    public async Task<ApplicationCampaignAnnounceResponseDto> AnnounceCampaignAsync(
        long campaignId,
        ApplicationCampaignAnnounceRequestDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw Invalid("Request body is required.");
        var requestedIds = NormalizeChatIds(request.ChatIds);
        if (requestedIds.Count == 0)
            throw Invalid("Выберите хотя бы один чат для анонса.");

        var campaign = await _context.ApplicationCampaigns
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
            ?? throw new ApplicationOperationException(
                StatusCodes.Status404NotFound,
                "CAMPAIGN_NOT_FOUND",
                "Application campaign not found.");
        if (string.Equals(campaign.Status, ApplicationCampaignStatuses.Archived, StringComparison.Ordinal))
            throw new ApplicationOperationException(
                StatusCodes.Status409Conflict,
                "CAMPAIGN_ARCHIVED",
                "An archived campaign cannot be announced.");

        var chats = await _context.TelegramKnownChats
            .AsNoTracking()
            .Where(c => requestedIds.Contains(c.ChatId))
            .ToListAsync(cancellationToken);
        if (chats.Count != requestedIds.Count)
            throw new ApplicationOperationException(
                StatusCodes.Status400BadRequest,
                "ANNOUNCEMENT_CHAT_NOT_FOUND",
                "Один или несколько выбранных чатов не найдены в списке известных чатов бота.");
        if (chats.Any(c => !c.IsAnnouncementEnabled || !TelegramKnownChatBotStatuses.IsActive(c.BotStatus)))
            throw new ApplicationOperationException(
                StatusCodes.Status400BadRequest,
                "ANNOUNCEMENT_CHAT_UNAVAILABLE",
                "Один или несколько выбранных чатов отключены или бот в них не состоит.");

        if (_notifications == null || !_notifications.Enabled)
            throw new ApplicationOperationException(
                StatusCodes.Status503ServiceUnavailable,
                "TELEGRAM_DISABLED",
                "Telegram notifications are disabled.");

        var messageText = NormalizeAnnouncementText(request.MessageText)
                          ?? NormalizeAnnouncementText(campaign.AnnouncementText)
                          ?? ApplicationAnnouncementDefaults.DefaultText(campaign.Title, campaign.Kind);
        var byId = chats.ToDictionary(c => c.ChatId);
        var orderedChats = requestedIds.Select(id => byId[id]).ToList();
        var queued = 0;
        var batchId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 0; i < orderedChats.Count; i++)
        {
            var chat = orderedChats[i];
            if (await _notifications.NotifyCampaignAnnouncedAsync(
                    campaign,
                    chat,
                    messageText,
                    $"application.campaign_announced:{campaign.Id}:{chat.ChatId}:manual:{batchId}:{i}",
                    cancellationToken))
            {
                queued++;
            }
        }

        await _audit.LogAsync(
            NormalizeActor(actor),
            "announce_application_campaign",
            "application_campaign",
            campaign.Id,
            $"chats={orderedChats.Count}; queued={queued}; manual=true",
            cancellationToken);
        _logger.LogInformation(
            "Admin {Actor} queued campaign {CampaignId} announcement for {Chats} chats (queued={Queued}).",
            NormalizeActor(actor),
            campaign.Id,
            orderedChats.Count,
            queued);

        return new ApplicationCampaignAnnounceResponseDto
        {
            Queued = queued,
            ChatIds = requestedIds,
            Message = queued > 0
                ? $"Анонс поставлен в очередь: {queued}."
                : "Анонс не поставлен в очередь."
        };
    }

    public async Task<int> EnqueueOnOpenAsync(
        ApplicationCampaign campaign,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (campaign == null)
            return 0;

        return await ProcessOpenAnnouncementAsync(campaign.Id, actor, cancellationToken);
    }

    /// <summary>
    /// Processes every open campaign whose scheduled announcement is now due. The
    /// conditional announced_at update keeps concurrent replicas from queuing duplicates.
    /// </summary>
    public async Task<int> ProcessDueAnnouncementsAsync(
        CancellationToken cancellationToken = default)
    {
        if (_notifications == null || !_notifications.Enabled)
            return 0;

        var now = DateTimeOffset.UtcNow;
        var candidateIds = await _context.ApplicationCampaigns
            .AsNoTracking()
            .Where(c => c.Status == ApplicationCampaignStatuses.Open &&
                        c.AnnounceOnOpen &&
                        c.AnnouncedAt == null)
            .OrderBy(c => c.Id)
            .Select(c => c.Id)
            .Take(100)
            .ToListAsync(cancellationToken);

        var queued = 0;
        foreach (var campaignId in candidateIds)
        {
            try
            {
                var campaign = await _context.ApplicationCampaigns
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken);
                if (campaign == null ||
                    campaign.StartsAt.HasValue && campaign.StartsAt.Value > now)
                {
                    continue;
                }

                queued += await ProcessOpenAnnouncementAsync(
                    campaignId,
                    "system",
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to process scheduled campaign announcement for campaign {CampaignId}.",
                    campaignId);
            }
        }

        return queued;
    }

    private async Task<int> ProcessOpenAnnouncementAsync(
        long campaignId,
        string actor,
        CancellationToken cancellationToken)
    {
        if (_notifications == null || !_notifications.Enabled)
            return 0;

        var now = DateTimeOffset.UtcNow;
        var campaign = await _context.ApplicationCampaigns
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken);
        if (campaign == null ||
            !string.Equals(campaign.Status, ApplicationCampaignStatuses.Open, StringComparison.Ordinal) ||
            !campaign.AnnounceOnOpen ||
            campaign.AnnouncedAt.HasValue ||
            campaign.StartsAt.HasValue && campaign.StartsAt.Value > now)
        {
            return 0;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        var claimed = await _context.ApplicationCampaigns
            .Where(c => c.Id == campaignId &&
                        c.Status == ApplicationCampaignStatuses.Open &&
                        c.AnnounceOnOpen &&
                        c.AnnouncedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(c => c.AnnouncedAt, now),
                cancellationToken);
        if (claimed == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return 0;
        }

        var configuredIds = ParseChatIds(campaign.AnnouncementChatIdsJson);
        var query = _context.TelegramKnownChats
            .AsNoTracking()
            .Where(c => c.IsAnnouncementEnabled &&
                        (c.BotStatus == TelegramKnownChatBotStatuses.Member ||
                         c.BotStatus == TelegramKnownChatBotStatuses.Administrator));
        if (configuredIds.Count > 0)
            query = query.Where(c => configuredIds.Contains(c.ChatId));

        var chats = await query
            .OrderBy(c => c.ChatId)
            .ToListAsync(cancellationToken);

        var messageText = NormalizeAnnouncementText(campaign.AnnouncementText)
                          ?? ApplicationAnnouncementDefaults.DefaultText(campaign.Title, campaign.Kind);
        var queued = 0;
        foreach (var chat in chats)
        {
            if (await _notifications.NotifyCampaignAnnouncedAsync(
                    campaign,
                    chat,
                    messageText,
                    $"application.campaign_announced:{campaign.Id}:{chat.ChatId}:open",
                    cancellationToken))
            {
                queued++;
            }
        }

        if (queued > 0)
        {
            await _audit.LogAsync(
                NormalizeActor(actor),
                "announce_application_campaign_on_open",
                "application_campaign",
                campaign.Id,
                $"kind={campaign.Kind}; chats={chats.Count}; queued={queued}",
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return queued;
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

    public static string? SerializeChatIds(IEnumerable<long>? ids)
    {
        if (ids == null)
            return null;
        var normalized = ids.Where(id => id != 0).Distinct().Take(100).ToList();
        return normalized.Count == 0 ? null : JsonSerializer.Serialize(normalized);
    }

    public static string? NormalizeAnnouncementText(string? value, bool throwOnTooLong = true)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var cleaned = value.Trim();
        if (cleaned.Length > ApplicationAnnouncementDefaults.MaxTextLength)
        {
            if (throwOnTooLong)
                throw Invalid($"Текст анонса не должен превышать {ApplicationAnnouncementDefaults.MaxTextLength} символов.");
            cleaned = cleaned[..ApplicationAnnouncementDefaults.MaxTextLength];
        }
        return cleaned;
    }

    private static List<long> NormalizeChatIds(IEnumerable<long>? ids)
    {
        if (ids == null)
            return new List<long>();
        var list = ids.ToList();
        if (list.Any(id => id == 0))
            throw Invalid("chatIds must not contain 0.");
        var distinct = list.Distinct().ToList();
        if (distinct.Count > 100)
            throw Invalid("Too many chats selected for one announcement.");
        return distinct;
    }

    private static string? NormalizeChatType(string? raw, bool required)
    {
        var value = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length == 0)
        {
            if (required)
                throw Invalid("chatType must be group, supergroup or channel.");
            return null;
        }
        if (!TelegramKnownChatTypes.All.Contains(value))
            throw Invalid("chatType must be group, supergroup or channel.");
        return value;
    }

    private static string? NormalizeBotStatus(string? raw, bool required)
    {
        var value = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length == 0)
        {
            if (required)
                throw Invalid("botStatus must be member, administrator, left or kicked.");
            return null;
        }
        if (!TelegramKnownChatBotStatuses.All.Contains(value))
            throw Invalid("botStatus must be member, administrator, left or kicked.");
        return value;
    }

    private static string NormalizeTitle(string? raw, long chatId, string? fallback = null)
    {
        var title = (raw ?? string.Empty).Trim();
        if (title.Length == 0)
            title = (fallback ?? string.Empty).Trim();
        if (title.Length == 0)
            title = $"Чат {chatId}";
        if (title.Any(char.IsControl))
            throw Invalid("title must not contain control characters.");
        return title.Length <= 255 ? title : title[..255];
    }

    private static string? NormalizeUsername(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var value = raw.Trim().TrimStart('@');
        if (value.Length == 0)
            return null;
        if (value.Length > 64 || value.Any(char.IsControl))
            throw Invalid("username must be at most 64 printable characters.");
        return value;
    }

    private static int? NormalizeThreadId(int? value) =>
        value is > 0 ? value : null;

    private static string NormalizeActor(string? actor)
    {
        var cleaned = LogSanitizer.Clean(actor).Trim();
        return cleaned.Length == 0
            ? "system"
            : cleaned.Length <= 100 ? cleaned : cleaned[..100];
    }

    private static TelegramKnownChatDto ToDto(TelegramKnownChat chat) => new()
    {
        ChatId = chat.ChatId,
        ChatType = chat.ChatType,
        Title = chat.Title,
        Username = chat.Username,
        BotStatus = chat.BotStatus,
        DefaultThreadId = chat.DefaultThreadId,
        IsAnnouncementEnabled = chat.IsAnnouncementEnabled,
        UpdatedAt = chat.UpdatedAt.ToUnixTimeSeconds()
    };

    private static ApplicationOperationException Invalid(string message) =>
        new(StatusCodes.Status400BadRequest, "INVALID_REQUEST", message);
}
