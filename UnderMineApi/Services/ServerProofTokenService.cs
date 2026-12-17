using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Services;

public sealed class ServerProofTokenException : Exception
{
    public ServerProofTokenException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

public sealed record IssuedServerProofToken(
    string Token,
    string KeyId,
    string Algorithm,
    long IssuedAt,
    long ExpiresAt);

public sealed record ValidatedServerProofToken(
    ClaimsPrincipal Principal,
    JwtSecurityToken Jwt);

/// <summary>
/// Signs and verifies API-issued server proofs with ES256. The proof signing key is separate
/// from the symmetric user JWT key; servers verify proofs via the JWKS endpoint.
/// </summary>
public sealed class ServerProofTokenService
{
    public const string TokenType = "server_proof";
    public const string ClaimTokenType = "typ";
    public const string ClaimServerId = "server_id";
    public const string ClaimServerKeyFingerprint = "server_key_fingerprint";
    public const string ClaimNonce = "nonce";
    public const string ClaimTokenVersion = "token_version";
    public const string Algorithm = "ES256";

    private const string DefaultDatabaseKeyId = "server-proof-default";

    private readonly AppDbContext _context;
    private readonly IConfiguration _config;
    private readonly ServerAuthOptions _options;
    private readonly ILogger<ServerProofTokenService> _logger;

    public ServerProofTokenService(
        AppDbContext context,
        IConfiguration config,
        IOptions<ServerAuthOptions> options,
        ILogger<ServerProofTokenService> logger)
    {
        _context = context;
        _config = config;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IssuedServerProofToken> IssueAsync(
        ServerProof proof,
        UserAccount user,
        CancellationToken cancellationToken = default)
    {
        var material = await GetSigningMaterialAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(material.PrivateKeyPkcs8))
            throw new InvalidOperationException("Server proof signing key has no private material.");

        var issuer = _config["Jwt:Issuer"];
        if (string.IsNullOrWhiteSpace(issuer))
            throw new InvalidOperationException("Jwt:Issuer is required to issue server proofs.");

        using var ecdsa = CreateFromPkcs8(material.PrivateKeyPkcs8);
        var credentials = new SigningCredentials(
            CreateSecurityKey(ecdsa, material.Kid),
            SecurityAlgorithms.EcdsaSha256);

        var serverIdText = proof.ServerId.ToString(CultureInfo.InvariantCulture);
        var userIdText = proof.UserId.ToString(CultureInfo.InvariantCulture);
        var subject = new ClaimsIdentity(new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, userIdText),
            new Claim("UserId", userIdText),
            new Claim("name", user.Username),
            new Claim("role", proof.Role),
            new Claim(ClaimTokenType, TokenType),
            new Claim(ClaimTokenVersion, proof.TokenVersion.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimServerId, serverIdText),
            new Claim(ClaimServerKeyFingerprint, proof.KeyFingerprint),
            new Claim(ClaimNonce, proof.Nonce),
            new Claim(JwtRegisteredClaimNames.Jti, proof.Jti)
        });

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = serverIdText,
            Subject = subject,
            NotBefore = DateTimeOffset.FromUnixTimeSeconds(proof.IssuedAt).UtcDateTime,
            IssuedAt = DateTimeOffset.FromUnixTimeSeconds(proof.IssuedAt).UtcDateTime,
            Expires = DateTimeOffset.FromUnixTimeSeconds(proof.ExpiresAt).UtcDateTime,
            SigningCredentials = credentials,
            AdditionalHeaderClaims = new Dictionary<string, object>
            {
                ["kid"] = material.Kid
            }
        };

        var token = new JwtSecurityTokenHandler { MapInboundClaims = false }.CreateEncodedJwt(descriptor);
        return new IssuedServerProofToken(
            token,
            material.Kid,
            Algorithm,
            proof.IssuedAt,
            proof.ExpiresAt);
    }

    public async Task<ValidatedServerProofToken> ValidateAsync(
        string token,
        string expectedServerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 8192)
            throw new ServerProofTokenException("INVALID_PROOF", "Server proof is missing or malformed.");

        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        if (!handler.CanReadToken(token))
            throw new ServerProofTokenException("INVALID_PROOF", "Server proof is malformed.");

        JwtSecurityToken unvalidated;
        try
        {
            unvalidated = handler.ReadJwtToken(token);
        }
        catch
        {
            throw new ServerProofTokenException("INVALID_PROOF", "Server proof is malformed.");
        }

        var algorithm = unvalidated.Header.Alg;
        if (!string.Equals(algorithm, SecurityAlgorithms.EcdsaSha256, StringComparison.Ordinal))
        {
            if (string.Equals(algorithm, SecurityAlgorithms.HmacSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new ServerProofTokenException(
                    "WRONG_TOKEN_TYPE",
                    "A user access token cannot be used as a server proof.");
            }

            throw new ServerProofTokenException(
                "INVALID_PROOF",
                "Server proof uses an unsupported signing algorithm.");
        }

        var issuer = _config["Jwt:Issuer"];
        if (string.IsNullOrWhiteSpace(issuer))
            throw new ServerProofTokenException("INVALID_PROOF", "Server proof issuer is not configured.");

        var materials = await GetVerificationMaterialsAsync(cancellationToken);
        if (materials.Count == 0)
            throw new ServerProofTokenException("INVALID_PROOF", "No server proof signing keys are available.");

        var ecdsas = new List<ECDsa>();
        var keys = new Dictionary<string, ECDsaSecurityKey>(StringComparer.Ordinal);
        try
        {
            foreach (var material in materials)
            {
                if (string.IsNullOrWhiteSpace(material.PublicKeySpki))
                    continue;

                var ecdsa = ECDsa.Create();
                ecdsas.Add(ecdsa);
                ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(material.PublicKeySpki), out _);
                keys[material.Kid] = CreateSecurityKey(ecdsa, material.Kid);
            }

            var parameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                ValidateIssuer = true,
                ValidIssuer = issuer,
                ValidateAudience = true,
                ValidAudience = expectedServerId,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ClockSkew = TimeSpan.Zero,
                ValidAlgorithms = new[] { SecurityAlgorithms.EcdsaSha256 },
                IssuerSigningKeyResolver = (_, _, kid, _) =>
                    !string.IsNullOrWhiteSpace(kid) && keys.TryGetValue(kid, out var key)
                        ? new SecurityKey[] { key }
                        : Array.Empty<SecurityKey>()
            };

            try
            {
                var principal = handler.ValidateToken(token, parameters, out var validatedToken);
                if (validatedToken is not JwtSecurityToken jwt ||
                    !string.Equals(jwt.Header.Alg, SecurityAlgorithms.EcdsaSha256, StringComparison.Ordinal))
                {
                    throw new ServerProofTokenException("INVALID_PROOF", "Server proof has an invalid format.");
                }

                var tokenType = principal.FindFirst(ClaimTokenType)?.Value;
                if (!string.Equals(tokenType, TokenType, StringComparison.Ordinal))
                {
                    throw new ServerProofTokenException(
                        "WRONG_TOKEN_TYPE",
                        "The supplied token is not a server proof.");
                }

                return new ValidatedServerProofToken(principal, jwt);
            }
            catch (ServerProofTokenException)
            {
                throw;
            }
            catch (SecurityTokenExpiredException)
            {
                throw new ServerProofTokenException("PROOF_EXPIRED", "Server proof has expired.");
            }
            catch (SecurityTokenInvalidAudienceException)
            {
                throw new ServerProofTokenException(
                    "PROOF_WRONG_AUDIENCE",
                    "Server proof was issued for a different server.");
            }
            catch (SecurityTokenInvalidAlgorithmException)
            {
                throw new ServerProofTokenException(
                    "WRONG_TOKEN_TYPE",
                    "The supplied token is not a server proof.");
            }
            catch (Exception ex) when (
                ex is SecurityTokenInvalidSignatureException ||
                ex is SecurityTokenSignatureKeyNotFoundException)
            {
                throw new ServerProofTokenException(
                    "PROOF_INVALID_SIGNATURE",
                    "Server proof signature is invalid.");
            }
            catch (SecurityTokenException)
            {
                throw new ServerProofTokenException("INVALID_PROOF", "Server proof is invalid.");
            }
        }
        finally
        {
            foreach (var ecdsa in ecdsas)
                ecdsa.Dispose();
        }
    }

    public async Task<JwksDocumentDto> GetJwksAsync(CancellationToken cancellationToken = default)
    {
        var materials = await GetVerificationMaterialsAsync(cancellationToken);
        var document = new JwksDocumentDto();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var material in materials)
        {
            if (!seen.Add(material.Kid) || string.IsNullOrWhiteSpace(material.PublicKeySpki))
                continue;

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(material.PublicKeySpki), out _);
            var parameters = ecdsa.ExportParameters(false);
            if (parameters.Q.X == null || parameters.Q.Y == null)
                continue;

            document.Keys.Add(new JwksKeyDto
            {
                Kty = "EC",
                Crv = "P-256",
                X = Ed25519Signature.Base64UrlEncode(parameters.Q.X),
                Y = Ed25519Signature.Base64UrlEncode(parameters.Q.Y),
                Use = "sig",
                Alg = Algorithm,
                Kid = material.Kid
            });
        }

        return document;
    }

    private async Task<ProofKeyMaterial> GetSigningMaterialAsync(CancellationToken cancellationToken)
    {
        var configured = TryGetConfiguredMaterial();
        if (configured != null)
            return configured;

        var row = await _context.ServerProofSigningKeys
            .AsNoTracking()
            .FirstOrDefaultAsync(k => k.Kid == DefaultDatabaseKeyId && k.IsActive, cancellationToken);
        if (row != null)
            return FromRow(row);

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pkcs8 = ecdsa.ExportPkcs8PrivateKey();
        var spki = ecdsa.ExportSubjectPublicKeyInfo();
        var entity = new ServerProofSigningKey
        {
            Kid = DefaultDatabaseKeyId,
            Algorithm = Algorithm,
            PrivateKeyPkcs8 = Convert.ToBase64String(pkcs8),
            PublicKeySpki = Convert.ToBase64String(spki),
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        _context.ServerProofSigningKeys.Add(entity);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Generated persistent ES256 server proof signing key {Kid}", entity.Kid);
            return FromRow(entity);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _context.Entry(entity).State = EntityState.Detached;
            row = await _context.ServerProofSigningKeys
                .AsNoTracking()
                .FirstOrDefaultAsync(k => k.Kid == DefaultDatabaseKeyId && k.IsActive, cancellationToken);
            if (row == null)
                throw;

            return FromRow(row);
        }
    }

    private async Task<List<ProofKeyMaterial>> GetVerificationMaterialsAsync(CancellationToken cancellationToken)
    {
        var result = new List<ProofKeyMaterial>();
        var configured = TryGetConfiguredMaterial();
        if (configured != null)
            result.Add(configured);

        var rows = await _context.ServerProofSigningKeys
            .AsNoTracking()
            .Where(k => k.IsActive)
            .OrderBy(k => k.Id)
            .ToListAsync(cancellationToken);

        foreach (var row in rows)
        {
            var material = FromRow(row);
            if (result.All(m => !string.Equals(m.Kid, material.Kid, StringComparison.Ordinal)))
                result.Add(material);
        }

        if (result.Count == 0)
            result.Add(await GetSigningMaterialAsync(cancellationToken));

        return result;
    }

    private ProofKeyMaterial? TryGetConfiguredMaterial()
    {
        var configured = _options.ProofSigningKey?.Trim();
        if (string.IsNullOrEmpty(configured))
            return null;

        ECDsa ecdsa;
        if (configured.Contains("BEGIN", StringComparison.Ordinal))
        {
            ecdsa = ImportPem(configured);
        }
        else
        {
            var bytes = Convert.FromBase64String(configured);
            ecdsa = ECDsa.Create();
            try
            {
                ecdsa.ImportPkcs8PrivateKey(bytes, out _);
            }
            catch
            {
                ecdsa.Dispose();
                throw;
            }
        }

        using (ecdsa)
        {
            if (ecdsa.KeySize != 256)
                throw new InvalidOperationException("ServerAuth:ProofSigningKey must be a P-256 key.");

            var kid = string.IsNullOrWhiteSpace(_options.ProofSigningKeyId)
                ? "server-proof-config"
                : _options.ProofSigningKeyId.Trim();
            return new ProofKeyMaterial(
                kid,
                Algorithm,
                Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey()),
                Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()));
        }
    }

    private static ECDsa ImportPem(string pem)
    {
        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(pem);
            return ecdsa;
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }

    private static ECDsa CreateFromPkcs8(string base64)
    {
        var bytes = Convert.FromBase64String(base64);
        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportPkcs8PrivateKey(bytes, out _);
            return ecdsa;
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }

    private static ProofKeyMaterial FromRow(ServerProofSigningKey row) => new(
        row.Kid,
        row.Algorithm,
        row.PrivateKeyPkcs8,
        row.PublicKeySpki);

    private static ECDsaSecurityKey CreateSecurityKey(ECDsa ecdsa, string kid) => new(ecdsa)
    {
        KeyId = kid,
        CryptoProviderFactory = new CryptoProviderFactory
        {
            CacheSignatureProviders = false
        }
    };

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } ||
        (ex.InnerException?.GetType().Name == "SqliteException" &&
         ex.InnerException.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase));

    private sealed record ProofKeyMaterial(
        string Kid,
        string Algorithm,
        string? PrivateKeyPkcs8,
        string PublicKeySpki);
}
