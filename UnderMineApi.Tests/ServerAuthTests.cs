using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using UnderMineApi.Controllers;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace UnderMineApi.Tests;

public sealed class ServerAuthTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly IConfiguration _config;
    private readonly ServerAuthOptions _authOptions;
    private readonly ServerAuthKeyService _keys;
    private readonly ServerProofTokenService _proofTokens;
    private readonly ServerAssertionService _assertions;
    private readonly JwtService _jwt;

    public ServerAuthTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "01234567890123456789012345678901",
                ["Jwt:Issuer"] = "under-test",
                ["Jwt:Audience"] = "under-api",
                ["ServerAuth:MaxActiveKeysPerServer"] = "5",
                ["ServerAuth:ProofTtlSeconds"] = "60",
                ["ServerAuth:RequireChallengeSignature"] = "true"
            })
            .Build();
        _authOptions = new ServerAuthOptions
        {
            ProofTtlSeconds = 60,
            RequireChallengeSignature = true
        };
        var options = OptionsFactory.Create(_authOptions);

        var audit = new AdminAuditService(
            _context,
            NullLogger<AdminAuditService>.Instance,
            new HttpContextAccessor());
        _keys = new ServerAuthKeyService(
            _context, _config, NullLogger<ServerAuthKeyService>.Instance, audit);
        _proofTokens = new ServerProofTokenService(
            _context, _config, options, NullLogger<ServerProofTokenService>.Instance);
        _assertions = new ServerAssertionService(
            _context, _proofTokens, options, _config, NullLogger<ServerAssertionService>.Instance);
        _jwt = new JwtService(_config, NullLogger<JwtService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task RegisterKey_ValidatesDuplicateRevocationAndPublicLookup()
    {
        var server = await AddServerAsync("Main");
        var pair = NewEd25519Pair();
        var publicKey = Ed25519Signature.Base64UrlEncode(pair.PublicKey);

        var invalid = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _keys.RegisterAsync(server.Id, new RegisterServerAuthKeyRequestDto
            {
                PublicKey = Ed25519Signature.Base64UrlEncode(new byte[32])
            }, "admin"));
        Assert.Equal("INVALID_PUBLIC_KEY", invalid.Code);

        var registered = await _keys.RegisterAsync(
            server.Id,
            new RegisterServerAuthKeyRequestDto { PublicKey = publicKey, Label = "primary" },
            "admin");
        Assert.Equal(Ed25519Signature.ComputeFingerprint(pair.PublicKey), registered.Fingerprint);
        Assert.Equal(publicKey, registered.PublicKey);
        Assert.Equal("Ed25519", registered.Algorithm);
        Assert.True(registered.IsActive);

        var duplicate = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _keys.RegisterAsync(server.Id, new RegisterServerAuthKeyRequestDto { PublicKey = publicKey }, "admin"));
        Assert.Equal("AUTH_KEY_ALREADY_REGISTERED", duplicate.Code);

        var otherServer = await AddServerAsync("Other");
        var duplicateOther = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _keys.RegisterAsync(otherServer.Id, new RegisterServerAuthKeyRequestDto { PublicKey = publicKey }, "admin"));
        Assert.Equal("AUTH_KEY_ALREADY_REGISTERED", duplicateOther.Code);

        var publicList = await _keys.GetPublicKeysAsync(server.Id);
        var active = Assert.Single(publicList.Keys);
        Assert.Equal(registered.Fingerprint, active.Fingerprint);

        var revoked = await _keys.RevokeAsync(server.Id, registered.Fingerprint, "admin");
        Assert.False(revoked.IsActive);
        Assert.NotNull(revoked.RevokedAt);
        Assert.Equal("admin", revoked.RevokedBy);
        Assert.Empty((await _keys.GetPublicKeysAsync(server.Id)).Keys);

        var missing = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _keys.RevokeAsync(server.Id, registered.Fingerprint, "admin"));
        Assert.Equal("AUTH_KEY_NOT_FOUND", missing.Code);

        var actions = await _context.AdminAudits.AsNoTracking()
            .OrderBy(a => a.Id)
            .Select(a => a.Action)
            .ToListAsync();
        Assert.Equal(new[] { "register_server_auth_key", "revoke_server_auth_key" }, actions);
    }

    [Fact]
    public async Task PrimaryPublicKeys_ReturnsNewestActiveKeyForServerList()
    {
        var server = await AddServerAsync("Main");
        var first = await RegisterKeyAsync(server.Id);
        var second = await RegisterKeyAsync(server.Id);

        var primary = await _keys.GetPrimaryPublicKeysAsync(new[] { server.Id });
        Assert.Equal(second.Fingerprint, primary[server.Id].Fingerprint);
        Assert.Equal(32, second.Pair.PublicKey.Length);

        await _keys.RevokeAsync(server.Id, second.Fingerprint, "admin");
        primary = await _keys.GetPrimaryPublicKeysAsync(new[] { server.Id });
        Assert.Equal(first.Fingerprint, primary[server.Id].Fingerprint);
    }

    [Fact]
    public async Task IssueProof_ReturnsEs256ServerScopedTokenRejectedByUserJwtValidation()
    {
        var server = await AddServerAsync("Main");
        var user = await AddUserAsync("steve", tokenVersion: 7, role: "moderator");
        var key = await RegisterKeyAsync(server.Id);
        var request = BuildRequest(server.Id, key.Pair, out var nonceBytes);

        var issued = await _assertions.IssueAsync(user.Id, request);
        var userToken = _jwt.GenerateToken(user);

        Assert.Equal("server_proof", issued.TokenType);
        Assert.Equal("ES256", issued.Algorithm);
        Assert.Equal(server.Id.ToString(), issued.ServerId);
        Assert.Equal(Ed25519Signature.Base64UrlEncode(nonceBytes), issued.Nonce);
        Assert.Equal(key.Fingerprint, issued.ServerKeyFingerprint);
        Assert.Equal(60, issued.ExpiresIn);
        Assert.Equal(issued.IssuedAt + 60, issued.ExpiresAt);
        Assert.DoesNotContain(userToken, issued.Proof, StringComparison.Ordinal);

        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var jwt = handler.ReadJwtToken(issued.Proof);
        Assert.Equal("ES256", jwt.Header.Alg);
        Assert.False(string.IsNullOrWhiteSpace(jwt.Header.Kid));
        Assert.Equal("server_proof", jwt.Claims.Single(c => c.Type == "typ").Value);
        Assert.Equal(server.Id.ToString(), jwt.Claims.Single(c => c.Type == "aud").Value);
        Assert.Equal(user.Id.ToString(), jwt.Claims.Single(c => c.Type == "sub").Value);
        Assert.Equal(user.Username, jwt.Claims.Single(c => c.Type == "name").Value);
        Assert.Equal(user.Role, jwt.Claims.Single(c => c.Type == "role").Value);
        Assert.Equal("7", jwt.Claims.Single(c => c.Type == "token_version").Value);
        Assert.Equal(issued.Nonce, jwt.Claims.Single(c => c.Type == "nonce").Value);
        Assert.Equal(issued.Jti, jwt.Claims.Single(c => c.Type == "jti").Value);
        Assert.Equal(key.Fingerprint, jwt.Claims.Single(c => c.Type == "server_key_fingerprint").Value);

        // A proof is not a user token: the user JWT validator must reject it.
        Assert.ThrowsAny<Exception>(() => _jwt.ValidateToken(issued.Proof));
        Assert.Equal("user", handler.ReadJwtToken(userToken).Claims.Single(c => c.Type == "typ").Value);
        Assert.Equal(user.Id.ToString(), _jwt.ValidateToken(userToken).FindFirst("UserId")?.Value);
    }

    [Theory]
    [InlineData("forged-signature", "INVALID_CHALLENGE_SIGNATURE")]
    [InlineData("missing-ephemeral", "INVALID_CHALLENGE_SIGNATURE")]
    [InlineData("missing-signature", "INVALID_CHALLENGE_SIGNATURE")]
    public async Task IssueProof_RejectsInvalidChallengeSignature(string variant, string expectedCode)
    {
        var server = await AddServerAsync("Main");
        var user = await AddUserAsync("steve");
        var key = await RegisterKeyAsync(server.Id);
        var request = BuildRequest(server.Id, key.Pair, out _);

        if (variant == "forged-signature")
        {
            var other = NewEd25519Pair();
            var ephemeral = RandomNumberGenerator.GetBytes(32);
            request.EphemeralPublicKey = Ed25519Signature.Base64UrlEncode(ephemeral);
            var nonce = new byte[32];
            Ed25519Signature.TryDecodeFixed(request.Nonce, 32, out nonce);
            request.ChallengeSignature = Ed25519Signature.Base64UrlEncode(
                SignChallenge(other.PrivateKey, server.Id.ToString(), nonce, ephemeral));
        }
        else if (variant == "missing-ephemeral")
        {
            request.EphemeralPublicKey = null;
        }
        else
        {
            request.ChallengeSignature = null;
        }

        var error = await Assert.ThrowsAsync<ServerAuthException>(
            () => _assertions.IssueAsync(user.Id, request));
        Assert.Equal(expectedCode, error.Code);
    }

    [Fact]
    public async Task IssueProof_RejectsUnknownOrRevokedKeyInactiveServerAndNonceReplay()
    {
        var server = await AddServerAsync("Main");
        var otherServer = await AddServerAsync("Other");
        var user = await AddUserAsync("steve");
        var key = await RegisterKeyAsync(server.Id);

        var unknown = BuildRequest(server.Id, key.Pair, out _, fingerprintOverride: new string('a', 64));
        var unknownError = await Assert.ThrowsAsync<ServerAuthException>(
            () => _assertions.IssueAsync(user.Id, unknown));
        Assert.Equal("AUTH_KEY_NOT_FOUND", unknownError.Code);

        var otherKey = await RegisterKeyAsync(otherServer.Id);
        var foreign = BuildRequest(server.Id, otherKey.Pair, out _);
        var foreignError = await Assert.ThrowsAsync<ServerAuthException>(
            () => _assertions.IssueAsync(user.Id, foreign));
        Assert.Equal("AUTH_KEY_NOT_FOUND", foreignError.Code);

        var request = BuildRequest(server.Id, key.Pair, out _);
        var issued = await _assertions.IssueAsync(user.Id, request);
        Assert.False(string.IsNullOrWhiteSpace(issued.Proof));

        var replayNonce = BuildRequest(server.Id, key.Pair, out _, nonceOverride: request.Nonce);
        var replayError = await Assert.ThrowsAsync<ServerAuthException>(
            () => _assertions.IssueAsync(user.Id, replayNonce));
        Assert.Equal("NONCE_ALREADY_USED", replayError.Code);

        await _keys.RevokeAsync(server.Id, key.Fingerprint, "admin");
        var revokedRequest = BuildRequest(server.Id, key.Pair, out _);
        var revokedError = await Assert.ThrowsAsync<ServerAuthException>(
            () => _assertions.IssueAsync(user.Id, revokedRequest));
        Assert.Equal("AUTH_KEY_REVOKED", revokedError.Code);

        var freshKey = await RegisterKeyAsync(server.Id);
        var inactiveServer = await AddServerAsync("Inactive", active: false);
        var inactiveKey = await RegisterKeyAsync(inactiveServer.Id);
        var inactiveRequest = BuildRequest(inactiveServer.Id, inactiveKey.Pair, out _);
        var inactiveError = await Assert.ThrowsAsync<ServerAuthException>(
            () => _assertions.IssueAsync(user.Id, inactiveRequest));
        Assert.Equal("SERVER_INACTIVE", inactiveError.Code);
    }

    [Fact]
    public async Task IssueProof_RejectsBannedUserAndPreservesReason()
    {
        var server = await AddServerAsync("Main");
        var user = await AddUserAsync("steve");
        var key = await RegisterKeyAsync(server.Id);

        var staleVersion = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.IssueAsync(
                user.Id,
                BuildRequest(server.Id, key.Pair, out _),
                default,
                jwtRole: user.Role,
                jwtTokenVersion: 99));
        Assert.Equal("TOKEN_REVOKED", staleVersion.Code);

        var staleRole = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.IssueAsync(
                user.Id,
                BuildRequest(server.Id, key.Pair, out _),
                default,
                jwtRole: "moderator",
                jwtTokenVersion: user.TokenVersion));
        Assert.Equal("ROLE_CHANGED", staleRole.Code);

        var expiresAt = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();
        _context.UserBans.Add(new UserBans
        {
            UserId = user.Id,
            Reason = "Cheating",
            BannedBy = "admin",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ExpiresAt = expiresAt,
            IsActive = true
        });
        await _context.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.IssueAsync(user.Id, BuildRequest(server.Id, key.Pair, out _)));
        Assert.Equal("ACCOUNT_BANNED", error.Code);
        Assert.Equal("Cheating", error.Reason);
        Assert.Equal(expiresAt, error.ExpiresAt);
    }

    [Fact]
    public async Task IssueProof_AcceptsRecommendedMinimalPayloadWhenSignatureNotRequired()
    {
        var server = await AddServerAsync("Main");
        var user = await AddUserAsync("steve");
        var key = await RegisterKeyAsync(server.Id);
        var options = new ServerAuthOptions
        {
            ProofTtlSeconds = 60,
            RequireChallengeSignature = false
        };
        var assertions = new ServerAssertionService(
            _context,
            _proofTokens,
            OptionsFactory.Create(options),
            _config,
            NullLogger<ServerAssertionService>.Instance);

        var issued = await assertions.IssueAsync(user.Id, new ServerAssertionRequestDto
        {
            ServerId = server.Id.ToString(),
            Nonce = Ed25519Signature.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)),
            ServerKeyFingerprint = key.Fingerprint
        });

        Assert.Equal("server_proof", issued.TokenType);
        Assert.False(string.IsNullOrWhiteSpace(issued.Proof));
        Assert.Equal(server.Id.ToString(), issued.ServerId);
    }

    [Fact]
    public async Task ValidateProof_ConsumesOnceAndRejectsWrongAudienceTamperingAndExpiry()
    {
        var server = await AddServerAsync("Main");
        var other = await AddServerAsync("Other");
        var user = await AddUserAsync("steve", tokenVersion: 2, role: "user");
        var key = await RegisterKeyAsync(server.Id);
        var issued = await _assertions.IssueAsync(
            user.Id, BuildRequest(server.Id, key.Pair, out _));

        var wrongAud = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.ValidateAsync(new ServerProofValidationRequestDto
            {
                ServerId = other.Id.ToString(),
                Proof = issued.Proof
            }));
        Assert.Equal("PROOF_WRONG_AUDIENCE", wrongAud.Code);

        var parts = issued.Proof.Split('.');
        var tamperedSignature = parts[2][..^1] + (parts[2][^1] == 'A' ? 'B' : 'A');
        var tampered = string.Join('.', parts[0], parts[1], tamperedSignature);
        var tamperedError = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.ValidateAsync(new ServerProofValidationRequestDto
            {
                ServerId = server.Id.ToString(),
                Proof = tampered
            }));
        Assert.Equal("PROOF_INVALID_SIGNATURE", tamperedError.Code);

        var valid = await _assertions.ValidateAsync(new ServerProofValidationRequestDto
        {
            ServerId = server.Id.ToString(),
            Proof = issued.Proof
        });
        Assert.True(valid.Valid);
        Assert.Equal(user.Id, valid.UserId);
        Assert.Equal(user.Username, valid.Username);
        Assert.Equal(user.Role, valid.Role);
        Assert.Equal(issued.Jti, valid.Jti);
        Assert.Equal(issued.Nonce, valid.Nonce);
        Assert.NotNull(valid.ConsumedAt);

        var replay = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.ValidateAsync(new ServerProofValidationRequestDto
            {
                ServerId = server.Id.ToString(),
                Proof = issued.Proof
            }));
        Assert.Equal("PROOF_ALREADY_USED", replay.Code);

        var expiring = await _assertions.IssueAsync(
            user.Id, BuildRequest(server.Id, key.Pair, out _));
        var record = await _context.ServerProofs.SingleAsync(p => p.Jti == expiring.Jti);
        record.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds();
        await _context.SaveChangesAsync();
        var expired = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.ValidateAsync(new ServerProofValidationRequestDto
            {
                ServerId = server.Id.ToString(),
                Proof = expiring.Proof
            }));
        Assert.Equal("PROOF_EXPIRED", expired.Code);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expiredTokenProof = new ServerProof
        {
            Jti = Guid.NewGuid().ToString("N"),
            ServerId = server.Id,
            UserId = user.Id,
            KeyFingerprint = key.Fingerprint,
            Nonce = Ed25519Signature.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)),
            IssuedAt = now - 120,
            ExpiresAt = now - 60,
            TokenVersion = user.TokenVersion,
            Role = user.Role
        };
        var expiredToken = await _proofTokens.IssueAsync(expiredTokenProof, user);
        var tokenError = await Assert.ThrowsAsync<ServerProofTokenException>(() =>
            _proofTokens.ValidateAsync(expiredToken.Token, server.Id.ToString()));
        Assert.Equal("PROOF_EXPIRED", tokenError.Code);
    }

    [Fact]
    public async Task ValidateProof_RejectsUserBearerTokenAndStateChangesAfterIssuance()
    {
        var server = await AddServerAsync("Main");
        var user = await AddUserAsync("steve", tokenVersion: 4, role: "user");
        var key = await RegisterKeyAsync(server.Id);
        var userToken = _jwt.GenerateToken(user);

        var wrongType = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.ValidateAsync(new ServerProofValidationRequestDto
            {
                ServerId = server.Id.ToString(),
                Proof = userToken
            }));
        Assert.Equal("WRONG_TOKEN_TYPE", wrongType.Code);

        var revokedKeyProof = await _assertions.IssueAsync(
            user.Id, BuildRequest(server.Id, key.Pair, out _));
        await _keys.RevokeAsync(server.Id, key.Fingerprint, "admin");
        var revokedKeyError = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.ValidateAsync(new ServerProofValidationRequestDto
            {
                ServerId = server.Id.ToString(),
                Proof = revokedKeyProof.Proof
            }));
        Assert.Equal("AUTH_KEY_REVOKED", revokedKeyError.Code);

        var newKey = await RegisterKeyAsync(server.Id);
        var tokenVersionProof = await _assertions.IssueAsync(
            user.Id, BuildRequest(server.Id, newKey.Pair, out _));
        var trackedUser = await _context.McAuthAccounts.SingleAsync(u => u.Id == user.Id);
        trackedUser.TokenVersion++;
        await _context.SaveChangesAsync();
        var tokenVersionError = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.ValidateAsync(new ServerProofValidationRequestDto
            {
                ServerId = server.Id.ToString(),
                Proof = tokenVersionProof.Proof
            }));
        Assert.Equal("TOKEN_REVOKED", tokenVersionError.Code);

        var roleProof = await _assertions.IssueAsync(
            user.Id, BuildRequest(server.Id, newKey.Pair, out _));
        trackedUser.Role = "moderator";
        await _context.SaveChangesAsync();
        var roleError = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.ValidateAsync(new ServerProofValidationRequestDto
            {
                ServerId = server.Id.ToString(),
                Proof = roleProof.Proof
            }));
        Assert.Equal("ROLE_CHANGED", roleError.Code);

        var banProof = await _assertions.IssueAsync(
            user.Id, BuildRequest(server.Id, newKey.Pair, out _));
        _context.UserBans.Add(new UserBans
        {
            UserId = user.Id,
            Reason = "Abuse",
            BannedBy = "admin",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            IsActive = true
        });
        await _context.SaveChangesAsync();
        var banError = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _assertions.ValidateAsync(new ServerProofValidationRequestDto
            {
                ServerId = server.Id.ToString(),
                Proof = banProof.Proof
            }));
        Assert.Equal("ACCOUNT_BANNED", banError.Code);
    }

    [Fact]
    public async Task Jwks_ExposesP256PublicKeyAndVerifiesProofSignature()
    {
        var server = await AddServerAsync("Main");
        var user = await AddUserAsync("steve");
        var key = await RegisterKeyAsync(server.Id);
        var issued = await _assertions.IssueAsync(
            user.Id, BuildRequest(server.Id, key.Pair, out _));

        var jwks = await _proofTokens.GetJwksAsync();
        var jwk = Assert.Single(jwks.Keys);
        Assert.Equal("EC", jwk.Kty);
        Assert.Equal("P-256", jwk.Crv);
        Assert.Equal("ES256", jwk.Alg);
        Assert.Equal("sig", jwk.Use);
        Assert.False(string.IsNullOrWhiteSpace(jwk.Kid));
        Assert.False(string.IsNullOrWhiteSpace(jwk.X));
        Assert.False(string.IsNullOrWhiteSpace(jwk.Y));
        Assert.DoesNotContain("\"d\"", System.Text.Json.JsonSerializer.Serialize(jwks));

        Assert.True(Ed25519Signature.TryDecodeFixed(jwk.X, 32, out var x));
        Assert.True(Ed25519Signature.TryDecodeFixed(jwk.Y, 32, out var y));
        var parts = issued.Proof.Split('.');
        Assert.True(Ed25519Signature.TryDecodeFixed(parts[2], 64, out var signature));
        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = x, Y = y }
        });
        var signedBytes = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        Assert.True(ecdsa.VerifyData(
            signedBytes,
            signature,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public async Task ConfiguredProofSigningKey_IsUsedForIssuanceAndJwks()
    {
        using var configuredKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var options = new ServerAuthOptions
        {
            ProofTtlSeconds = 60,
            RequireChallengeSignature = true,
            ProofSigningKey = Convert.ToBase64String(configuredKey.ExportPkcs8PrivateKey()),
            ProofSigningKeyId = "vault-proof-1"
        };
        var proofTokens = new ServerProofTokenService(
            _context,
            _config,
            OptionsFactory.Create(options),
            NullLogger<ServerProofTokenService>.Instance);
        var assertions = new ServerAssertionService(
            _context,
            proofTokens,
            OptionsFactory.Create(options),
            _config,
            NullLogger<ServerAssertionService>.Instance);

        var server = await AddServerAsync("Configured Key");
        var user = await AddUserAsync("steve");
        var key = await RegisterKeyAsync(server.Id);
        var issued = await assertions.IssueAsync(
            user.Id, BuildRequest(server.Id, key.Pair, out _));

        var jwt = new JwtSecurityTokenHandler { MapInboundClaims = false }.ReadJwtToken(issued.Proof);
        Assert.Equal("vault-proof-1", jwt.Header.Kid);
        var jwks = await proofTokens.GetJwksAsync();
        var jwk = Assert.Single(jwks.Keys);
        Assert.Equal("vault-proof-1", jwk.Kid);
        Assert.Empty(await _context.ServerProofSigningKeys.AsNoTracking().ToListAsync());
    }

    [Fact]
    public void Controllers_EnforceExpectedAuthorizationBoundaries()
    {
        Assert.NotNull(typeof(ServerAssertionController).GetMethod(nameof(ServerAssertionController.Issue))!
            .GetCustomAttribute<AuthorizeAttribute>());
        Assert.Null(typeof(ServerAssertionController).GetMethod(nameof(ServerAssertionController.Issue))!
            .GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.NotNull(typeof(ServerAssertionController).GetMethod(nameof(ServerAssertionController.Validate))!
            .GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.NotNull(typeof(ServerAssertionController).GetMethod(nameof(ServerAssertionController.GetJwks))!
            .GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.NotNull(typeof(ServerAssertionController).GetMethod(nameof(ServerAssertionController.GetCapabilities))!
            .GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.NotNull(typeof(ServerAuthKeysController).GetMethod(nameof(ServerAuthKeysController.GetActiveKeys))!
            .GetCustomAttribute<AllowAnonymousAttribute>());

        Assert.Equal(
            Permissions.ServersView,
            typeof(AdminServerAuthKeysController).GetMethod(nameof(AdminServerAuthKeysController.Get))!
                .GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Equal(
            Permissions.ServersEdit,
            typeof(AdminServerAuthKeysController).GetMethod(nameof(AdminServerAuthKeysController.Register))!
                .GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Equal(
            Permissions.ServersEdit,
            typeof(AdminServerAuthKeysController).GetMethod(nameof(AdminServerAuthKeysController.Revoke))!
                .GetCustomAttribute<AuthorizeAttribute>()!.Policy);
    }

    private async Task<ServerManifest> AddServerAsync(string name, bool active = true)
    {
        var server = new ServerManifest
        {
            ServerName = name,
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.1",
            IsActive = active
        };
        _context.ServerManifests.Add(server);
        await _context.SaveChangesAsync();
        return server;
    }

    private async Task<UserAccount> AddUserAsync(
        string username,
        int tokenVersion = 0,
        string role = "user")
    {
        var user = new UserAccount
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Username = username,
            RealName = username,
            HashPassword = "unused",
            RegDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Role = role,
            TokenVersion = tokenVersion,
            Stats = new UserData()
        };
        _context.McAuthAccounts.Add(user);
        await _context.SaveChangesAsync();
        return user;
    }

    private async Task<RegisteredKey> RegisterKeyAsync(long serverId)
    {
        var pair = NewEd25519Pair();
        var dto = await _keys.RegisterAsync(
            serverId,
            new RegisterServerAuthKeyRequestDto
            {
                PublicKey = Ed25519Signature.Base64UrlEncode(pair.PublicKey),
                Label = "test"
            },
            "admin");
        return new RegisteredKey(dto, pair);
    }

    private static ServerAssertionRequestDto BuildRequest(
        long serverId,
        Ed25519Pair pair,
        out byte[] nonceBytes,
        string? nonceOverride = null,
        string? fingerprintOverride = null)
    {
        nonceBytes = !string.IsNullOrEmpty(nonceOverride) &&
                     Ed25519Signature.TryDecodeFixed(nonceOverride, 32, out var existingNonce)
            ? existingNonce
            : RandomNumberGenerator.GetBytes(32);
        var ephemeral = RandomNumberGenerator.GetBytes(32);
        var signature = SignChallenge(pair.PrivateKey, serverId.ToString(), nonceBytes, ephemeral);
        var nonceText = nonceOverride ?? Ed25519Signature.Base64UrlEncode(nonceBytes);

        return new ServerAssertionRequestDto
        {
            ServerId = serverId.ToString(),
            Nonce = nonceText,
            ServerKeyFingerprint = fingerprintOverride ??
                                   Ed25519Signature.ComputeFingerprint(pair.PublicKey),
            EphemeralPublicKey = Ed25519Signature.Base64UrlEncode(ephemeral),
            ChallengeSignature = Ed25519Signature.Base64UrlEncode(signature)
        };
    }

    private static Ed25519Pair NewEd25519Pair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        return new Ed25519Pair(
            ((Ed25519PublicKeyParameters)pair.Public).GetEncoded(),
            (Ed25519PrivateKeyParameters)pair.Private);
    }

    private static byte[] SignChallenge(
        Ed25519PrivateKeyParameters privateKey,
        string serverId,
        byte[] nonce,
        byte[] ephemeralPublicKey)
    {
        var transcript = Ed25519Signature.BuildChallengeTranscript(serverId, nonce, ephemeralPublicKey);
        var signer = new Ed25519Signer();
        signer.Init(true, privateKey);
        signer.BlockUpdate(transcript, 0, transcript.Length);
        return signer.GenerateSignature();
    }

    private sealed record Ed25519Pair(byte[] PublicKey, Ed25519PrivateKeyParameters PrivateKey);
    private sealed record RegisteredKey(ServerAuthKeyDto Dto, Ed25519Pair Pair)
    {
        public string Fingerprint => Dto.Fingerprint;
    }
}
