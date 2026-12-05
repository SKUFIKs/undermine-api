using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models
{
    /// <summary>
    /// One in-game chat message reported by the authmod running on a Minecraft server.
    /// The row is kept separately from server status so chat history can be filtered,
    /// paginated and expired independently.
    /// </summary>
    [Table("server_chat_messages")]
    public class ServerChatMessage
    {
        [Key]
        [Column("id")]
        public long Id { get; set; }

        [Column("server_id")]
        public long ServerId { get; set; }

        [Column("player_uuid")]
        [MaxLength(36)]
        public string? PlayerUuid { get; set; }

        [Column("player_name")]
        [MaxLength(100)]
        public string PlayerName { get; set; } = string.Empty;

        [Column("message")]
        [MaxLength(1000)]
        public string Message { get; set; } = string.Empty;

        [Column("source")]
        [MaxLength(32)]
        public string Source { get; set; } = "authmod";

        /// <summary>Unix timestamp in milliseconds, supplied by the game server.</summary>
        [Column("sent_at")]
        public long SentAt { get; set; }

        /// <summary>Unix timestamp in milliseconds when the API received the message.</summary>
        [Column("received_at")]
        public long ReceivedAt { get; set; }

        [ForeignKey(nameof(ServerId))]
        public virtual ServerManifest? Server { get; set; }
    }
}
