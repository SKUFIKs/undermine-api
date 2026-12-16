using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using UnderMineApi.Domain.Entities;

namespace UnderMineApi.Models;

public static class SupportTicketStatuses
{
    public const string Open = "open";
    public const string Answered = "answered";
    public const string Closed = "closed";
}

public static class SupportSenderRoles
{
    public const string User = "user";
    public const string Admin = "admin";
}

/// <summary>
/// One support conversation started from the Telegram bot. The ticket stays linked to the
/// private Telegram chat while admins answer from the closed support group.
/// </summary>
[Table("support_tickets")]
public class SupportTicket
{
    [Key]
    [Column("id")]
    public int Id { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("telegram_id")]
    public long TelegramId { get; set; }

    [Column("telegram_username")]
    [MaxLength(64)]
    public string? TelegramUsername { get; set; }

    [Required]
    [Column("status")]
    [MaxLength(16)]
    public string Status { get; set; } = SupportTicketStatuses.Open;

    [Column("group_chat_id")]
    public long? GroupChatId { get; set; }

    [Column("group_message_id")]
    public int? GroupMessageId { get; set; }

    [Column("last_admin_telegram_id")]
    public long? LastAdminTelegramId { get; set; }

    [Column("last_admin_name")]
    [MaxLength(64)]
    public string? LastAdminName { get; set; }

    [Column("consecutive_user_messages")]
    public int ConsecutiveUserMessages { get; set; } = 1;

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [Column("closed_at")]
    public DateTimeOffset? ClosedAt { get; set; }

    public List<SupportTicketMessage> Messages { get; set; } = new();

    [ForeignKey(nameof(UserId))]
    public UserAccount? User { get; set; }
}

/// <summary>One message in a support ticket thread. Binary attachments are never stored here.</summary>
[Table("support_ticket_messages")]
public class SupportTicketMessage
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("ticket_id")]
    public int TicketId { get; set; }

    [Required]
    [Column("sender_role")]
    [MaxLength(16)]
    public string SenderRole { get; set; } = SupportSenderRoles.User;

    [Column("sender_telegram_id")]
    public long SenderTelegramId { get; set; }

    [Column("sender_name")]
    [MaxLength(64)]
    public string? SenderName { get; set; }

    [Required]
    [Column("message_text")]
    public string MessageText { get; set; } = string.Empty;

    [Column("has_attachment")]
    public bool HasAttachment { get; set; }

    [Column("delivered")]
    public bool Delivered { get; set; } = true;

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [ForeignKey(nameof(TicketId))]
    public SupportTicket? Ticket { get; set; }
}
