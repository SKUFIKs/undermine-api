using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models
{
    [Table("server_manifests")]
    public class ServerManifest
    {
        [Key]
        [Column("id")]
        public long Id { get; set; }

        [Required]
        [Column("name")]
        public string ServerName { get; set; } = string.Empty;

        [Required]
        [Column("type")]
        public string LoaderType { get; set; } = string.Empty;

        [Required]
        [Column("app_version")]
        public string AppVersion { get; set; } = string.Empty;

        [Column("ip_address")] 
        public string IpAddress { get; set; } = "127.0.0.1";

        [Column("is_active")]
        public bool IsActive { get; set; } = false;

        [Column("build_manifest", TypeName = "text")]
        public string? BuildManifest { get; set; }

        // Which build this server hands to the launcher:
        //   null  -> "auto": the newest completed build with matching MC / loader versions,
        //   ""    -> "none": no manifest at all,
        //   value -> pinned to a specific build (build_instances.build_id).
        [Column("build_id")]
        [MaxLength(64)]
        public string? BuildId { get; set; }

        /// <summary>
        /// Optional Prometheus exporter endpoint for this server (for example
        /// <c>https://host:49155/metrics</c>). When empty, only Server List Ping data is
        /// collected and TPS / process uptime stay unavailable.
        /// </summary>
        [Column("metrics_url")]
        [MaxLength(500)]
        public string? MetricsUrl { get; set; }

        /// <summary>Allow a self-signed certificate on <see cref="MetricsUrl"/>.</summary>
        [Column("metrics_skip_tls_verify")]
        public bool MetricsSkipTlsVerify { get; set; }

        public virtual ServerConfigDetails? Config { get; set; }

        /// <summary>Latest Server List Ping result, if the server has been checked.</summary>
        public virtual ServerStatus? Status { get; set; }

        /// <summary>Ed25519 keys used to identify this server in auth protocol v3.</summary>
        public virtual ICollection<ServerAuthKey> AuthKeys { get; set; } = new List<ServerAuthKey>();
    }
}
