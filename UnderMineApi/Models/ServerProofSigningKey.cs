using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models;

/// <summary>
/// API signing key for short-lived server proofs. When ServerAuth:ProofSigningKey is not
/// configured, a P-256 key is generated once and persisted here so all API replicas share it.
/// </summary>
[Table("server_proof_signing_keys")]
public class ServerProofSigningKey
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Required]
    [MaxLength(64)]
    [Column("kid")]
    public string Kid { get; set; } = string.Empty;

    [Required]
    [MaxLength(20)]
    [Column("algorithm")]
    public string Algorithm { get; set; } = "ES256";

    [Required]
    [Column("private_key_pkcs8")]
    public string PrivateKeyPkcs8 { get; set; } = string.Empty;

    [Required]
    [Column("public_key_spki")]
    public string PublicKeySpki { get; set; } = string.Empty;

    [Column("is_active")]
    public bool IsActive { get; set; } = true;

    [Column("created_at")]
    public long CreatedAt { get; set; }
}
