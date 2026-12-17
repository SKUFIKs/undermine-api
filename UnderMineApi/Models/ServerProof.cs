using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using UnderMineApi.Domain.Entities;

namespace UnderMineApi.Models;

/// <summary>
/// One issued short-lived server proof. The row is authoritative for one-time use: the
/// (server_id, nonce) pair prevents reusing a server challenge and consumed_at prevents
/// replaying the same proof jti.
/// </summary>
[Table("server_proofs")]
public class ServerProof
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Required]
    [MaxLength(64)]
    [Column("jti")]
    public string Jti { get; set; } = string.Empty;

    [Column("server_id")]
    public long ServerId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Required]
    [MaxLength(64)]
    [Column("key_fingerprint")]
    public string KeyFingerprint { get; set; } = string.Empty;

    [Required]
    [MaxLength(64)]
    [Column("nonce")]
    public string Nonce { get; set; } = string.Empty;

    [Column("issued_at")]
    public long IssuedAt { get; set; }

    [Column("expires_at")]
    public long ExpiresAt { get; set; }

    [Column("consumed_at")]
    public long? ConsumedAt { get; set; }

    [Column("token_version")]
    public int TokenVersion { get; set; }

    [Required]
    [MaxLength(50)]
    [Column("role")]
    public string Role { get; set; } = "user";

    [ForeignKey(nameof(ServerId))]
    public ServerManifest? Server { get; set; }

    [ForeignKey(nameof(UserId))]
    public UserAccount? User { get; set; }
}
