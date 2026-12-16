using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Services.Telegram;

/// <summary>
/// Server-side support ticket workflow for the Telegram bot. All authorization and
/// anti-spam rules live here; the bot only renders screens and delivers messages.
/// Message texts are never written to logs.
/// </summary>
public sealed class TelegramSupportService
{
    public const int MinUserMessageLength = 5;
    public const int MaxMessageLength = 2000;

    private readonly AppDbContext _context;
    private readonly ConfigCacheService _cache;
    private readonly IUserAccessService _access;
    private readonly IPermissionService _permissions;
    private readonly IOptions<TelegramBotOptions> _options;
    private readonly AdminAuditService _audit;
    private readonly ILogger<TelegramSupportService> _logger;

    public TelegramSupportService(
        AppDbContext context,
        ConfigCacheService cache,
        IUserAccessService access,
        IPermissionService permissions,
        IOptions<TelegramBotOptions> options,
        AdminAuditService audit,
        ILogger<TelegramSupportService> logger)
    {
        _context = context;
        _cache = cache;
        _access = access;
        _permissions = permissions;
        _options = options;
        _audit = audit;
        _logger = logger;
    }

    public async Task<SupportStatusDto> GetStatusAsync(long telegramId, CancellationToken ct = default)
    {
        if (telegramId <= 0)
            throw InvalidRequest("telegramId must be positive.");

        var active = await FindActiveTicketAsync(telegramId, ct);
        var cooldown = await GetCooldownSecondsLeftAsync(telegramId, DateTimeOffset.UtcNow, ct);

        return new SupportStatusDto
        {
            SupportEnabled = _cache.SupportEnabled,
            OpenTicketId = active?.Id,
            CooldownSecondsLeft = cooldown
        };
    }

    public async Task<SupportCreateTicketResponseDto> CreateTicketAsync(
        SupportCreateTicketRequestDto request,
        CancellationToken ct = default)
    {
        if (!_cache.SupportEnabled)
        {
            throw new SupportTicketException(
                StatusCodes.Status503ServiceUnavailable,
                "SUPPORT_DISABLED",
                "Support intake is temporarily disabled.");
        }

        if (request.TelegramId <= 0)
            throw InvalidRequest("telegramId must be positive.");

        var messageText = ValidateMessage(request.MessageText, MinUserMessageLength, MaxMessageLength);
        var username = NormalizeOptionalName(request.TelegramUsername, 64);

        var active = await FindActiveTicketAsync(request.TelegramId, ct);
        if (active != null)
        {
            throw new SupportTicketException(
                StatusCodes.Status409Conflict,
                "TICKET_ALREADY_OPEN",
                "This Telegram account already has an active support ticket.",
                new Dictionary<string, object?> { ["openTicketId"] = active.Id });
        }

        var now = DateTimeOffset.UtcNow;
        var cooldown = await GetCooldownSecondsLeftAsync(request.TelegramId, now, ct);
        if (cooldown > 0)
        {
            throw new SupportTicketException(
                StatusCodes.Status429TooManyRequests,
                "SUPPORT_COOLDOWN",
                "A new support ticket can be created after the cooldown.",
                new Dictionary<string, object?> { ["retryAfterSeconds"] = cooldown });
        }

        var profile = await BuildProfileAsync(request.TelegramId, ct);
        var ticket = new SupportTicket
        {
            UserId = profile.Linked ? profile.UserId : null,
            TelegramId = request.TelegramId,
            TelegramUsername = username,
            Status = SupportTicketStatuses.Open,
            ConsecutiveUserMessages = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        ticket.Messages.Add(new SupportTicketMessage
        {
            SenderRole = SupportSenderRoles.User,
            SenderTelegramId = request.TelegramId,
            SenderName = username ?? NormalizeOptionalName(profile.Username, 64),
            MessageText = messageText,
            HasAttachment = request.HasAttachment,
            Delivered = true,
            CreatedAt = now
        });

        _context.SupportTickets.Add(ticket);
        await _context.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Support ticket {TicketId} created for telegram {TelegramId}",
            ticket.Id,
            ticket.TelegramId);

        return new SupportCreateTicketResponseDto
        {
            TicketId = ticket.Id,
            Status = ticket.Status,
            CreatedAt = ticket.CreatedAt,
            User = profile
        };
    }

    public async Task<SupportGroupMessageResponseDto> SetGroupMessageAsync(
        int ticketId,
        SupportGroupMessageUpdateDto request,
        CancellationToken ct = default)
    {
        if (request.GroupChatId == 0 || request.GroupMessageId <= 0)
            throw InvalidRequest("groupChatId and a positive groupMessageId are required.");

        var ticket = await _context.SupportTickets.FirstOrDefaultAsync(t => t.Id == ticketId, ct)
                     ?? throw TicketNotFound();

        ticket.GroupChatId = request.GroupChatId;
        ticket.GroupMessageId = request.GroupMessageId;
        await _context.SaveChangesAsync(ct);

        return new SupportGroupMessageResponseDto
        {
            TicketId = ticket.Id,
            GroupChatId = request.GroupChatId,
            GroupMessageId = request.GroupMessageId
        };
    }

    public async Task<SupportUserMessageResponseDto> AppendUserMessageAsync(
        int ticketId,
        SupportUserMessageRequestDto request,
        CancellationToken ct = default)
    {
        if (request.TelegramId <= 0)
            throw InvalidRequest("telegramId must be positive.");

        var ticket = await _context.SupportTickets.FirstOrDefaultAsync(t => t.Id == ticketId, ct)
                     ?? throw TicketNotFound();

        if (ticket.TelegramId != request.TelegramId)
        {
            throw new SupportTicketException(
                StatusCodes.Status403Forbidden,
                "FORBIDDEN",
                "This support ticket belongs to another Telegram account.");
        }

        if (ticket.Status == SupportTicketStatuses.Closed)
        {
            throw new SupportTicketException(
                StatusCodes.Status409Conflict,
                "TICKET_ALREADY_CLOSED",
                "The support ticket is already closed.");
        }

        var messageText = ValidateMessage(request.MessageText, MinUserMessageLength, MaxMessageLength);
        var maxConsecutive = Math.Max(1, _options.Value.SupportMaxConsecutiveUserMessages);
        if (ticket.ConsecutiveUserMessages >= maxConsecutive)
        {
            throw new SupportTicketException(
                StatusCodes.Status429TooManyRequests,
                "TOO_MANY_CONSECUTIVE_MESSAGES",
                "The ticket already has the maximum number of consecutive user messages.");
        }

        var now = DateTimeOffset.UtcNow;
        var message = new SupportTicketMessage
        {
            TicketId = ticket.Id,
            SenderRole = SupportSenderRoles.User,
            SenderTelegramId = request.TelegramId,
            SenderName = NormalizeOptionalName(ticket.TelegramUsername, 64),
            MessageText = messageText,
            HasAttachment = request.HasAttachment,
            Delivered = true,
            CreatedAt = now
        };
        _context.SupportTicketMessages.Add(message);

        ticket.ConsecutiveUserMessages++;
        ticket.Status = SupportTicketStatuses.Open;
        ticket.UpdatedAt = now;

        await _context.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Support ticket {TicketId} appended by telegram {TelegramId} (consecutive={Consecutive})",
            ticket.Id,
            request.TelegramId,
            ticket.ConsecutiveUserMessages);

        return new SupportUserMessageResponseDto
        {
            TicketId = ticket.Id,
            Status = ticket.Status,
            ConsecutiveUserMessages = ticket.ConsecutiveUserMessages,
            MessageId = message.Id,
            GroupChatId = ticket.GroupChatId,
            GroupMessageId = ticket.GroupMessageId,
            UpdatedAt = ticket.UpdatedAt,
            Ticket = await BuildTicketDetailsAsync(ticket, ct)
        };
    }

    public async Task<SupportTicketDetailsDto> GetTicketAsync(
        int ticketId,
        long actorTelegramId,
        CancellationToken ct = default)
    {
        var actor = await ResolveAdminAsync(actorTelegramId, ct);
        _ = actor;

        var ticket = await _context.SupportTickets
            .AsNoTracking()
            .Include(t => t.Messages)
            .FirstOrDefaultAsync(t => t.Id == ticketId, ct)
            ?? throw TicketNotFound();

        var profile = await BuildProfileAsync(ticket.TelegramId, ct);

        return new SupportTicketDetailsDto
        {
            Id = ticket.Id,
            TelegramId = ticket.TelegramId,
            TelegramUsername = ticket.TelegramUsername,
            Status = ticket.Status,
            GroupChatId = ticket.GroupChatId,
            GroupMessageId = ticket.GroupMessageId,
            LastAdminName = ticket.LastAdminName,
            ConsecutiveUserMessages = ticket.ConsecutiveUserMessages,
            CreatedAt = ticket.CreatedAt,
            UpdatedAt = ticket.UpdatedAt,
            ClosedAt = ticket.ClosedAt,
            User = profile,
            Messages = ticket.Messages
                .OrderBy(m => m.CreatedAt)
                .ThenBy(m => m.Id)
                .Select(m => new SupportTicketMessageDto
                {
                    Id = m.Id,
                    SenderRole = m.SenderRole,
                    SenderName = m.SenderName,
                    MessageText = m.MessageText,
                    HasAttachment = m.HasAttachment,
                    Delivered = m.Delivered,
                    CreatedAt = m.CreatedAt
                })
                .ToList()
        };
    }

    public async Task<SupportAdminReplyResponseDto> AddAdminReplyAsync(
        int ticketId,
        SupportAdminReplyRequestDto request,
        CancellationToken ct = default)
    {
        var actorName = await ResolveAdminAsync(request.ActorTelegramId, ct);

        var messageText = ValidateAdminReplyText(request.MessageText, request.HasAttachment);
        var ticket = await _context.SupportTickets.FirstOrDefaultAsync(t => t.Id == ticketId, ct)
                     ?? throw TicketNotFound();

        if (ticket.Status == SupportTicketStatuses.Closed)
        {
            throw new SupportTicketException(
                StatusCodes.Status409Conflict,
                "TICKET_ALREADY_CLOSED",
                "The support ticket is already closed.");
        }

        var now = DateTimeOffset.UtcNow;
        var delivered = request.Delivered ?? true;
        var message = new SupportTicketMessage
        {
            TicketId = ticket.Id,
            SenderRole = SupportSenderRoles.Admin,
            SenderTelegramId = request.ActorTelegramId,
            SenderName = NormalizeOptionalName(actorName, 64),
            MessageText = messageText,
            HasAttachment = request.HasAttachment,
            Delivered = delivered,
            CreatedAt = now
        };
        _context.SupportTicketMessages.Add(message);

        ticket.Status = SupportTicketStatuses.Answered;
        ticket.ConsecutiveUserMessages = 0;
        ticket.LastAdminTelegramId = request.ActorTelegramId;
        ticket.LastAdminName = NormalizeOptionalName(actorName, 64);
        ticket.UpdatedAt = now;

        await _context.SaveChangesAsync(ct);

        await _audit.LogAsync(
            NormalizeOptionalName(actorName, 64) ?? "support",
            "support_admin_reply",
            "support_ticket",
            ticket.Id,
            $"via=telegram; ticketId={ticket.Id}; status={ticket.Status}; delivered={delivered.ToString().ToLowerInvariant()}",
            ct);

        _logger.LogInformation(
            "Support ticket {TicketId} answered by telegram {ActorTelegramId} (delivered={Delivered})",
            ticket.Id,
            request.ActorTelegramId,
            delivered);

        return new SupportAdminReplyResponseDto
        {
            TicketId = ticket.Id,
            MessageId = message.Id,
            Status = ticket.Status,
            Delivered = delivered,
            UserTelegramId = ticket.TelegramId,
            GroupChatId = ticket.GroupChatId,
            GroupMessageId = ticket.GroupMessageId,
            LastAdminName = ticket.LastAdminName,
            UpdatedAt = ticket.UpdatedAt
        };
    }

    public async Task<SupportCloseResponseDto> CloseTicketAsync(
        int ticketId,
        SupportCloseRequestDto request,
        CancellationToken ct = default)
    {
        var actorName = await ResolveAdminAsync(request.ActorTelegramId, ct);

        var ticket = await _context.SupportTickets.FirstOrDefaultAsync(t => t.Id == ticketId, ct)
                     ?? throw TicketNotFound();

        if (ticket.Status == SupportTicketStatuses.Closed)
        {
            throw new SupportTicketException(
                StatusCodes.Status409Conflict,
                "TICKET_ALREADY_CLOSED",
                "The support ticket is already closed.");
        }

        var now = DateTimeOffset.UtcNow;
        ticket.Status = SupportTicketStatuses.Closed;
        ticket.ClosedAt = now;
        ticket.UpdatedAt = now;
        ticket.LastAdminTelegramId = request.ActorTelegramId;
        ticket.LastAdminName = NormalizeOptionalName(actorName, 64);

        await _context.SaveChangesAsync(ct);

        await _audit.LogAsync(
            NormalizeOptionalName(actorName, 64) ?? "support",
            "support_ticket_close",
            "support_ticket",
            ticket.Id,
            $"via=telegram; ticketId={ticket.Id}; status={ticket.Status}",
            ct);

        _logger.LogInformation(
            "Support ticket {TicketId} closed by telegram {ActorTelegramId}",
            ticket.Id,
            request.ActorTelegramId);

        return new SupportCloseResponseDto
        {
            TicketId = ticket.Id,
            Status = ticket.Status,
            ClosedAt = now,
            UserTelegramId = ticket.TelegramId,
            GroupChatId = ticket.GroupChatId,
            GroupMessageId = ticket.GroupMessageId,
            LastAdminName = ticket.LastAdminName
        };
    }

    public async Task<SupportDeliveryUpdateResponseDto> UpdateDeliveryAsync(
        int ticketId,
        long messageId,
        SupportDeliveryUpdateDto request,
        CancellationToken ct = default)
    {
        _ = await ResolveAdminAsync(request.ActorTelegramId, ct);

        var ticket = await _context.SupportTickets.AsNoTracking()
                         .FirstOrDefaultAsync(t => t.Id == ticketId, ct)
                     ?? throw TicketNotFound();

        var message = await _context.SupportTicketMessages
                          .FirstOrDefaultAsync(m => m.Id == messageId && m.TicketId == ticket.Id, ct)
                      ?? throw new SupportTicketException(
                          StatusCodes.Status404NotFound,
                          "MESSAGE_NOT_FOUND",
                          "Support ticket message not found.");

        if (message.SenderRole != SupportSenderRoles.Admin)
        {
            throw InvalidRequest("Only admin reply messages can update delivery state.");
        }

        message.Delivered = request.Delivered;
        await _context.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Support ticket {TicketId} message {MessageId} delivery marked {Delivered}",
            ticket.Id,
            message.Id,
            request.Delivered);

        return new SupportDeliveryUpdateResponseDto
        {
            TicketId = ticket.Id,
            MessageId = message.Id,
            Delivered = message.Delivered
        };
    }

    private async Task<SupportTicketDetailsDto> BuildTicketDetailsAsync(
        SupportTicket ticket,
        CancellationToken ct)
    {
        var messages = await _context.SupportTicketMessages
            .AsNoTracking()
            .Where(m => m.TicketId == ticket.Id)
            .ToListAsync(ct);
        var profile = await BuildProfileAsync(ticket.TelegramId, ct);

        return new SupportTicketDetailsDto
        {
            Id = ticket.Id,
            TelegramId = ticket.TelegramId,
            TelegramUsername = ticket.TelegramUsername,
            Status = ticket.Status,
            GroupChatId = ticket.GroupChatId,
            GroupMessageId = ticket.GroupMessageId,
            LastAdminName = ticket.LastAdminName,
            ConsecutiveUserMessages = ticket.ConsecutiveUserMessages,
            CreatedAt = ticket.CreatedAt,
            UpdatedAt = ticket.UpdatedAt,
            ClosedAt = ticket.ClosedAt,
            User = profile,
            Messages = messages
                .OrderBy(m => m.CreatedAt)
                .ThenBy(m => m.Id)
                .Select(m => new SupportTicketMessageDto
                {
                    Id = m.Id,
                    SenderRole = m.SenderRole,
                    SenderName = m.SenderName,
                    MessageText = m.MessageText,
                    HasAttachment = m.HasAttachment,
                    Delivered = m.Delivered,
                    CreatedAt = m.CreatedAt
                })
                .ToList()
        };
    }

    private async Task<string> ResolveAdminAsync(long actorTelegramId, CancellationToken ct)
    {
        if (actorTelegramId <= 0)
            throw InvalidRequest("actorTelegramId must be positive.");

        var linked = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(u => u.TelegramId == actorTelegramId)
            .Select(u => new { u.Id, u.Username })
            .FirstOrDefaultAsync(ct);

        if (linked == null)
        {
            throw new SupportTicketException(
                StatusCodes.Status404NotFound,
                "USER_NOT_FOUND",
                "No user is linked to this Telegram account.");
        }

        var snapshot = await _access.GetSnapshotAsync(linked.Id, ct);
        if (!snapshot.Exists)
        {
            throw new SupportTicketException(
                StatusCodes.Status404NotFound,
                "USER_NOT_FOUND",
                "The linked account no longer exists.");
        }

        if (snapshot.Ban.IsBanned)
        {
            throw new SupportTicketException(
                StatusCodes.Status403Forbidden,
                "ACCOUNT_BANNED",
                "The acting account is banned.");
        }

        var role = snapshot.Role ?? string.Empty;
        var allowed = string.Equals(role, Roles.Admin, StringComparison.OrdinalIgnoreCase) ||
                      await _permissions.HasPermissionAsync(role, Permissions.ReportsManage, ct);

        if (!allowed)
        {
            throw new SupportTicketException(
                StatusCodes.Status403Forbidden,
                "FORBIDDEN",
                "Reports management permission is required.");
        }

        return linked.Username;
    }

    private async Task<SupportTicket?> FindActiveTicketAsync(long telegramId, CancellationToken ct) =>
        await _context.SupportTickets
            .AsNoTracking()
            .Where(t => t.TelegramId == telegramId &&
                        (t.Status == SupportTicketStatuses.Open || t.Status == SupportTicketStatuses.Answered))
            .OrderByDescending(t => t.Id)
            .FirstOrDefaultAsync(ct);

    private async Task<int> GetCooldownSecondsLeftAsync(
        long telegramId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var cooldownSeconds = Math.Max(0, _options.Value.SupportNewTicketCooldownSeconds);
        if (cooldownSeconds == 0)
            return 0;

        // SQLite (test provider) cannot compare/order DateTimeOffset in SQL; filter client-side.
        var closedDates = await _context.SupportTickets
            .AsNoTracking()
            .Where(t => t.TelegramId == telegramId &&
                        t.Status == SupportTicketStatuses.Closed &&
                        t.ClosedAt != null)
            .Select(t => t.ClosedAt)
            .ToListAsync(ct);

        if (closedDates.Count == 0)
            return 0;

        var closedAt = closedDates
            .Where(d => d.HasValue)
            .Select(d => d!.Value)
            .DefaultIfEmpty()
            .Max();
        if (closedAt == default)
            return 0;

        var remaining = (closedAt.AddSeconds(cooldownSeconds) - now).TotalSeconds;
        return remaining > 0 ? (int)Math.Ceiling(remaining) : 0;
    }

    private async Task<SupportUserProfileDto> BuildProfileAsync(long telegramId, CancellationToken ct)
    {
        var user = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(u => u.TelegramId == telegramId)
            .Select(u => new
            {
                u.Id,
                u.Username,
                u.RealName,
                u.Role,
                PlayTime = u.Stats != null ? u.Stats.PlayTime : 0
            })
            .FirstOrDefaultAsync(ct);

        if (user == null)
        {
            return new SupportUserProfileDto { Linked = false };
        }

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ban = await _context.UserBans
            .AsNoTracking()
            .Where(b => b.UserId == user.Id &&
                        b.IsActive &&
                        (b.ExpiresAt == null || b.ExpiresAt > nowUnix))
            .OrderByDescending(b => b.CreatedAt)
            .Select(b => new { b.Reason, b.ExpiresAt })
            .FirstOrDefaultAsync(ct);

        return new SupportUserProfileDto
        {
            Linked = true,
            UserId = user.Id,
            Username = user.Username,
            RealName = user.RealName,
            Role = user.Role,
            PlayTime = user.PlayTime,
            IsBanned = ban != null,
            BanReason = ban?.Reason,
            BanExpiresAt = ban?.ExpiresAt is long expires
                ? DateTimeOffset.FromUnixTimeSeconds(expires).UtcDateTime
                : null
        };
    }

    private static string ValidateMessage(string? value, int minLength, int maxLength)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length < minLength || trimmed.Length > maxLength)
        {
            throw new SupportTicketException(
                StatusCodes.Status400BadRequest,
                "INVALID_MESSAGE",
                $"Message text must be between {minLength} and {maxLength} characters.");
        }

        return trimmed;
    }

    private static string ValidateAdminReplyText(string? value, bool hasAttachment)
    {
        var trimmed = (value ?? string.Empty).Trim();
        var minLength = hasAttachment ? 0 : 1;
        if (trimmed.Length < minLength || trimmed.Length > MaxMessageLength)
        {
            throw new SupportTicketException(
                StatusCodes.Status400BadRequest,
                "INVALID_MESSAGE",
                $"Admin reply text must be between {minLength} and {MaxMessageLength} characters.");
        }

        return trimmed;
    }

    private static string? NormalizeOptionalName(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
            trimmed = trimmed[..maxLength];
        return trimmed;
    }

    private static SupportTicketException InvalidRequest(string message) =>
        new(StatusCodes.Status400BadRequest, "INVALID_REQUEST", message);

    private static SupportTicketException TicketNotFound() =>
        new(StatusCodes.Status404NotFound, "TICKET_NOT_FOUND", "Support ticket not found.");
}

public sealed class SupportTicketException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }
    public IReadOnlyDictionary<string, object?>? Extra { get; }

    public SupportTicketException(
        int statusCode,
        string errorCode,
        string message,
        IReadOnlyDictionary<string, object?>? extra = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        Extra = extra;
    }
}
