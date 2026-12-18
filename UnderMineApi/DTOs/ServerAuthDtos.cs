using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UnderMineApi.DTOs;

/// <summary>
/// Request for a short-lived, server-scoped proof. The client sends the user's API bearer
/// token only to this endpoint; the resulting proof is sent to the game server.
/// </summary>
public sealed class ServerAssertionRequestDto
{
    [JsonConverter(typeof(JsonStringOrNumberConverter))]
    public string ServerId { get; set; } = string.Empty;

    /// <summary>Base64url-encoded 32-byte challenge nonce.</summary>
    public string Nonce { get; set; } = string.Empty;

    /// <summary>Lowercase hex SHA-256 fingerprint of the server's Ed25519 public key.</summary>
    public string ServerKeyFingerprint { get; set; } = string.Empty;

    /// <summary>
    /// Base64url-encoded ephemeral X25519 public key from the v3 challenge. Required when
    /// ServerAuth:RequireChallengeSignature is enabled.
    /// </summary>
    public string? EphemeralPublicKey { get; set; }

    /// <summary>
    /// Ed25519 signature over UTF8(serverId) || nonceBytes || ephemeralPublicKeyBytes from the
    /// server challenge. Required when ServerAuth:RequireChallengeSignature is enabled.
    /// </summary>
    public string? ChallengeSignature { get; set; }
}

public sealed class ServerAssertionResponseDto
{
    public string Proof { get; set; } = string.Empty;
    public string TokenType { get; set; } = "server_proof";
    public string ServerId { get; set; } = string.Empty;
    public string Nonce { get; set; } = string.Empty;
    public string Jti { get; set; } = string.Empty;
    public string ServerKeyFingerprint { get; set; } = string.Empty;
    public string Algorithm { get; set; } = "ES256";
    public long IssuedAt { get; set; }
    public long ExpiresAt { get; set; }
    public int ExpiresIn { get; set; }
    public string JwksUrl { get; set; } = "/api/v1.0/auth/server-assertion/jwks";
}

/// <summary>
/// Server-to-API redemption request. The server forwards the proof it received from the
/// client; this endpoint consumes the proof exactly once and rechecks bans/session/keys.
/// </summary>
public sealed class ServerProofValidationRequestDto
{
    [JsonConverter(typeof(JsonStringOrNumberConverter))]
    public string ServerId { get; set; } = string.Empty;

    public string Proof { get; set; } = string.Empty;
}

public sealed class ServerProofValidationResponseDto
{
    public bool Valid { get; set; }
    public string? Message { get; set; }
    public long? UserId { get; set; }
    public string? Username { get; set; }
    public string? Role { get; set; }
    public string? ServerId { get; set; }
    public string? Nonce { get; set; }
    public string? Jti { get; set; }
    public int? TokenVersion { get; set; }
    public long? IssuedAt { get; set; }
    public long? ExpiresAt { get; set; }
    public long? ConsumedAt { get; set; }
}

public sealed class RegisterServerAuthKeyRequestDto
{
    /// <summary>Raw 32-byte Ed25519 public key in base64url or hex.</summary>
    [Required]
    [MaxLength(128)]
    public string PublicKey { get; set; } = string.Empty;

    /// <summary>
    /// Optional lowercase hex SHA-256 fingerprint. When present it must match
    /// <see cref="PublicKey"/>; the API always computes and stores the canonical value.
    /// </summary>
    [MaxLength(64)]
    public string? Fingerprint { get; set; }

    [MaxLength(100)]
    public string? Label { get; set; }
}

public sealed class ServerAuthKeyDto
{
    public long Id { get; set; }
    public long ServerId { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
    public string PublicKey { get; set; } = string.Empty;
    public string Algorithm { get; set; } = "Ed25519";
    public string? Label { get; set; }
    public bool IsActive { get; set; }
    public long CreatedAt { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public long? RevokedAt { get; set; }
    public string? RevokedBy { get; set; }
}

public sealed class ServerAuthKeyListDto
{
    public long ServerId { get; set; }
    public List<ServerAuthKeyDto> Keys { get; set; } = new();
}

public sealed class PublicServerAuthKeyDto
{
    public string Fingerprint { get; set; } = string.Empty;
    public string PublicKey { get; set; } = string.Empty;
    public string Algorithm { get; set; } = "Ed25519";
}

public sealed class PublicServerAuthKeyListDto
{
    public long ServerId { get; set; }
    public List<PublicServerAuthKeyDto> Keys { get; set; } = new();
}

public sealed class JwksDocumentDto
{
    public List<JwksKeyDto> Keys { get; set; } = new();
}

public sealed class JwksKeyDto
{
    public string Kty { get; set; } = "EC";
    public string Crv { get; set; } = "P-256";
    public string X { get; set; } = string.Empty;
    public string Y { get; set; } = string.Empty;
    public string Use { get; set; } = "sig";
    public string Alg { get; set; } = "ES256";
    public string Kid { get; set; } = string.Empty;
}

public sealed class JsonStringOrNumberConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number when reader.TryGetInt64(out var value) =>
                value.ToString(CultureInfo.InvariantCulture),
            JsonTokenType.Null => null,
            _ => throw new JsonException("Expected a string or integer value.")
        };
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
