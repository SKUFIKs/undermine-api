using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models;

/// <summary>
/// Registered Ed25519 public key that identifies a game server. A server may have several
/// active keys during rotation; revoked keys remain in the table for audit and can never be
/// reactivated.
/// </summary>
[Table("server_auth_keys")]
public class ServerAuthKey
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("server_id")]
    public long ServerId { get; set; }

    /// <summary>Lowercase hex SHA-256 of the raw 32-byte Ed25519 public key.</summary>
    [Required]
    [MaxLength(64)]
    [Column("fingerprint")]
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>Base64url-encoded raw 32-byte Ed25519 public key.</summary>
    [Required]
    [MaxLength(64)]
    [Column("public_key")]
    public string PublicKey { get; set; } = string.Empty;

    [Required]
    [MaxLength(20)]
    [Column("algorithm")]
    public string Algorithm { get; set; } = "Ed25519";

    [MaxLength(100)]
    [Column("label")]
    public string? Label { get; set; }

    [Column("is_active")]
    public bool IsActive { get; set; } = true;

    [Column("created_at")]
    public long CreatedAt { get; set; }

    [Required]
    [MaxLength(100)]
    [Column("created_by")]
    public string CreatedBy { get; set; } = "system";

    [Column("revoked_at")]
    public long? RevokedAt { get; set; }

    [MaxLength(100)]
    [Column("revoked_by")]
    public string? RevokedBy { get; set; }

    [ForeignKey(nameof(ServerId))]
    public ServerManifest? Server { get; set; }
}
