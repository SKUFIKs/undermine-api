using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models
{
    /// <summary>
    /// Latest cumulative value of one vanilla (or modded) player statistic reported by the
    /// authmod running on a Minecraft server. Rows are unique per server, player UUID and stat;
    /// repeated reports update the total instead of growing an event log.
    /// </summary>
    [Table("server_player_stats")]
    public class ServerPlayerStat
    {
        [Key]
        [Column("id")]
        public long Id { get; set; }

        [Column("server_id")]
        public long ServerId { get; set; }

        [Column("player_uuid")]
        [MaxLength(36)]
        public string PlayerUuid { get; set; } = string.Empty;

        [Column("player_name")]
        [MaxLength(100)]
        public string PlayerName { get; set; } = string.Empty;

        [Column("stat_type")]
        [MaxLength(64)]
        public string StatType { get; set; } = string.Empty;

        [Column("stat_id")]
        [MaxLength(128)]
        public string StatId { get; set; } = string.Empty;

        /// <summary>Current cumulative value, as stored by the vanilla ServerStatsCounter.</summary>
        [Column("total")]
        public long Total { get; set; }

        /// <summary>Unix timestamp in milliseconds of the last stat update, supplied by the game server and clamped.</summary>
        [Column("updated_at")]
        public long UpdatedAt { get; set; }

        /// <summary>Unix timestamp in milliseconds when the API accepted the report (server clock).</summary>
        [Column("received_at")]
        public long ReceivedAt { get; set; }

        [ForeignKey(nameof(ServerId))]
        public virtual ServerManifest? Server { get; set; }
    }
}
