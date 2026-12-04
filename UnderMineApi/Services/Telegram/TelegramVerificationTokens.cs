using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace UnderMineApi.Services.Telegram;

/// <summary>
/// Cryptographic helpers for the Telegram verification flow. Only hashes are persisted:
/// the raw deep-link token and the six-digit code never reach the database or the logs.
/// </summary>
public static class TelegramVerificationTokens
{
    public const string LinkPrefix = "link_";

    /// <summary>URL-safe 32-byte token; fits Telegram's 64-character /start payload limit.</summary>
    public static string GenerateLinkToken() =>
        WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// Strips the public <c>link_</c> prefix so the bot may send either the complete /start
    /// payload or just the raw token.
    /// </summary>
    public static string NormalizeLinkToken(string? linkToken)
    {
        var value = (linkToken ?? string.Empty).Trim();
        return value.StartsWith(LinkPrefix, StringComparison.Ordinal)
            ? value[LinkPrefix.Length..]
            : value;
    }

    public static string HashLinkToken(string linkToken)
    {
        var raw = NormalizeLinkToken(linkToken);
        return HashRawLinkToken(raw);
    }

    /// <summary>Hashes the value exactly as supplied (no <c>link_</c> stripping).</summary>
    public static string HashRawLinkToken(string linkToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(linkToken)))
            .ToLowerInvariant();

    /// <summary>Always produces a six-digit code (100000..999999).</summary>
    public static string GenerateCode() =>
        RandomNumberGenerator.GetInt32(100000, 1_000_000).ToString();

    public static string HashCode(string code, Guid challengeId, string internalToken)
    {
        var key = SHA256.HashData(
            Encoding.UTF8.GetBytes("UnderMine.Telegram.Code:" + internalToken));
        var payload = Encoding.UTF8.GetBytes($"{challengeId:N}:{code}");

        return Convert.ToHexString(HMACSHA256.HashData(key, payload)).ToLowerInvariant();
    }

    public static bool VerifyCode(
        string code,
        Guid challengeId,
        string internalToken,
        string? expectedHash)
    {
        if (string.IsNullOrWhiteSpace(expectedHash))
            return false;

        try
        {
            var expected = Convert.FromHexString(expectedHash);
            var actual = Convert.FromHexString(HashCode(code, challengeId, internalToken));
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Trims, strips a leading @ and enforces the 64-character column limit.</summary>
    public static string? NormalizeUsername(string? username)
    {
        var value = (username ?? string.Empty).Trim().TrimStart('@');
        if (value.Length == 0)
            return null;

        return value.Length <= 64 ? value : value[..64];
    }
}
