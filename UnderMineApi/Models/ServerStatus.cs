using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models
{
    /// <summary>
    /// Last known result of a Minecraft Server List Ping for one configured server.
    /// Kept in a separate table so the server row stays configuration-only and the
    /// monitor can update status frequently without touching the manifest columns.
    /// </summary>
    [Table("server_statuses")]
    public class ServerStatus
    {
        [Key]
        [Column("server_id")]
        public long ServerId { get; set; }

        [Column("is_online")]
        public bool IsOnline { get; set; }

        [Column("players_online")]
        public int? PlayersOnline { get; set; }

        [Column("players_max")]
        public int? PlayersMax { get; set; }

        [Column("version_name")]
        [MaxLength(100)]
        public string? VersionName { get; set; }

        [Column("motd")]
        [MaxLength(500)]
        public string? Motd { get; set; }

        [Column("latency_ms")]
        public int? LatencyMs { get; set; }

        /// <summary>Unix timestamp of the last ping attempt, successful or not.</summary>
        [Column("last_checked_at")]
        public long? LastCheckedAt { get; set; }

        /// <summary>Unix timestamp of the last successful status response.</summary>
        [Column("last_success_at")]
        public long? LastSuccessAt { get; set; }

        /// <summary>Human-readable failure reason for the most recent failed ping.</summary>
        [Column("last_error")]
        [MaxLength(500)]
        public string? LastError { get; set; }

        [ForeignKey(nameof(ServerId))]
        public virtual ServerManifest? Server { get; set; }
    }
}
