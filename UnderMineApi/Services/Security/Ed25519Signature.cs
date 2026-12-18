using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace UnderMineApi.Services.Security;

/// <summary>
/// Ed25519 key encoding and challenge-signature verification for game servers. The wire
/// format is base64url (without padding); hex is accepted for fixed-size inputs as a
/// convenience for operators and tests.
/// </summary>
public static class Ed25519Signature
{
    public const int PublicKeyBytes = 32;
    public const int SignatureBytes = 64;
    public const int NonceBytes = 32;
    public const int EphemeralKeyBytes = 32;
    public const string Algorithm = "Ed25519";
    public const string CanonicalChallengeVersion = "3";

    public static string Base64UrlEncode(ReadOnlySpan<byte> bytes)
    {
        var value = Convert.ToBase64String(bytes);
        return value.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static bool TryDecodePublicKey(string? encoded, out byte[] publicKey)
    {
        if (!TryDecodeFixed(encoded, PublicKeyBytes, out publicKey))
            return false;

        try
        {
            // BouncyCastle validates that the 32 bytes decode to a valid Ed25519 curve point.
            _ = new Ed25519PublicKeyParameters(publicKey, 0);
            return true;
        }
        catch
        {
            publicKey = Array.Empty<byte>();
            return false;
        }
    }

    public static string ComputeFingerprint(ReadOnlySpan<byte> publicKey) =>
        Convert.ToHexString(SHA256.HashData(publicKey)).ToLowerInvariant();

    /// <summary>
    /// Canonical challenge signing input:
    /// UTF8(serverId) || nonce (32 bytes) || ephemeral X25519 public key (32 bytes).
    /// </summary>
    public static byte[] BuildChallengeTranscript(
        string serverId,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ephemeralPublicKey)
    {
        if (nonce.Length != NonceBytes)
            throw new ArgumentException("Nonce must be 32 bytes.", nameof(nonce));
        if (ephemeralPublicKey.Length != EphemeralKeyBytes)
            throw new ArgumentException("Ephemeral public key must be 32 bytes.", nameof(ephemeralPublicKey));

        var idBytes = Encoding.UTF8.GetBytes(serverId);
        var transcript = new byte[idBytes.Length + nonce.Length + ephemeralPublicKey.Length];
        idBytes.CopyTo(transcript, 0);
        nonce.CopyTo(transcript.AsSpan(idBytes.Length, nonce.Length));
        ephemeralPublicKey.CopyTo(transcript.AsSpan(idBytes.Length + nonce.Length, ephemeralPublicKey.Length));
        return transcript;
    }

    public static bool Verify(
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeyBytes || signature.Length != SignatureBytes)
            return false;

        try
        {
            var key = new Ed25519PublicKeyParameters(publicKey.ToArray(), 0);
            var signer = new Ed25519Signer();
            signer.Init(false, key);
            var messageBytes = message.ToArray();
            signer.BlockUpdate(messageBytes, 0, messageBytes.Length);
            return signer.VerifySignature(signature.ToArray());
        }
        catch
        {
            return false;
        }
    }

    public static bool VerifyChallengeSignature(
        ReadOnlySpan<byte> publicKey,
        string serverId,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ephemeralPublicKey,
        ReadOnlySpan<byte> signature)
    {
        var transcript = BuildChallengeTranscript(serverId, nonce, ephemeralPublicKey);
        return Verify(publicKey, transcript, signature);
    }

    internal static bool TryDecodeFixed(string? value, int expectedLength, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();

        // Fixed-size hex is unambiguous (64 hex chars for a 32-byte key, 128 for a signature).
        if (trimmed.Length == expectedLength * 2 && trimmed.All(Uri.IsHexDigit))
        {
            try
            {
                bytes = Convert.FromHexString(trimmed);
                return true;
            }
            catch
            {
                bytes = Array.Empty<byte>();
                return false;
            }
        }

        var normalized = trimmed.Replace('-', '+').Replace('_', '/');
        var remainder = normalized.Length % 4;
        if (remainder == 1)
            return false;
        if (remainder > 0)
            normalized = normalized.PadRight(normalized.Length + (4 - remainder), '=');

        try
        {
            var decoded = Convert.FromBase64String(normalized);
            if (decoded.Length != expectedLength)
                return false;

            bytes = decoded;
            return true;
        }
        catch
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }
}
