using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models
{
    /// <summary>
    /// One periodic observation of a Minecraft server. Raw samples power the admin charts,
    /// average online, peak online and uptime percentage. Older rows are removed by
    /// <c>ServerStatsRetentionService</c> according to <c>ServerStats:RetentionDays</c>.
    /// </summary>
    [Table("server_metric_samples")]
    public class ServerMetricSample
    {
        [Key]
        [Column("id")]
        public long Id { get; set; }

        [Column("server_id")]
        public long ServerId { get; set; }

        /// <summary>Unix timestamp when the sample was collected.</summary>
        [Column("recorded_at")]
        public long RecordedAt { get; set; }

        [Column("is_online")]
        public bool IsOnline { get; set; }

        [Column("players_online")]
        public int? PlayersOnline { get; set; }

        [Column("players_max")]
        public int? PlayersMax { get; set; }

        [Column("tps")]
        public double? Tps { get; set; }

        [Column("mspt")]
        public double? Mspt { get; set; }

        /// <summary>Server process uptime reported by the metrics exporter.</summary>
        [Column("uptime_seconds")]
        public long? UptimeSeconds { get; set; }

        /// <summary>Uptime observed by the API for the current online streak.</summary>
        [Column("api_uptime_seconds")]
        public long? ApiUptimeSeconds { get; set; }

        [Column("latency_ms")]
        public int? LatencyMs { get; set; }

        [ForeignKey(nameof(ServerId))]
        public virtual ServerManifest? Server { get; set; }
    }
}
