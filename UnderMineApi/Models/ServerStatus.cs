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

        /// <summary>Current ticks per second reported by the metrics exporter.</summary>
        [Column("tps")]
        public double? Tps { get; set; }

        /// <summary>Average milliseconds per tick reported by the metrics exporter.</summary>
        [Column("mspt")]
        public double? Mspt { get; set; }

        /// <summary>Server process uptime reported by the metrics exporter.</summary>
        [Column("uptime_seconds")]
        public long? UptimeSeconds { get; set; }

        /// <summary>Start of the current API-observed online streak.</summary>
        [Column("online_since")]
        public long? OnlineSince { get; set; }

        /// <summary>Unix timestamp of the last metrics scrape attempt.</summary>
        [Column("metrics_checked_at")]
        public long? MetricsCheckedAt { get; set; }

        /// <summary>Unix timestamp of the last successful metrics scrape.</summary>
        [Column("metrics_last_success_at")]
        public long? MetricsLastSuccessAt { get; set; }

        /// <summary>Human-readable failure reason for the most recent metrics scrape.</summary>
        [Column("metrics_error")]
        [MaxLength(500)]
        public string? MetricsError { get; set; }

        /// <summary>
        /// Cumulative server tick counter from the exporter. Kept to calculate TPS from the
        /// difference between two scrapes instead of the lifetime average.
        /// </summary>
        [Column("tick_count")]
        public double? TickCount { get; set; }

        [Column("tick_sum")]
        public double? TickSum { get; set; }

        [ForeignKey(nameof(ServerId))]
        public virtual ServerManifest? Server { get; set; }
    }
}
