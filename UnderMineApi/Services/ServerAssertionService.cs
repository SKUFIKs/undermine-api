using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Services;

/// <summary>
/// Issues and redeems short-lived server proofs. The user bearer token is accepted only on
/// the issuance side (through normal JWT auth); the game server receives only a proof with
/// aud=serverId, nonce, jti and exp.
/// </summary>
public sealed class ServerAssertionService
{
    private readonly AppDbContext _context;
    private readonly ServerProofTokenService _proofTokens;
    private readonly ServerAuthOptions _options;
    private readonly IConfiguration _config;
    private readonly ILogger<ServerAssertionService> _logger;
    private readonly IAccessGateService? _accessGate;

    public ServerAssertionService(
        AppDbContext context,
        ServerProofTokenService proofTokens,
        IOptions<ServerAuthOptions> options,
        IConfiguration config,
        ILogger<ServerAssertionService> logger,
        IAccessGateService? accessGate = null)
    {
        _context = context;
        _proofTokens = proofTokens;
        _options = options.Value;
        _config = config;
        _logger = logger;
        _accessGate = accessGate;
    }

    public async Task<ServerAssertionResponseDto> IssueAsync(
        long userId,
        ServerAssertionRequestDto request,
        CancellationToken cancellationToken = default,
        string? jwtRole = null,
        int? jwtTokenVersion = null)
    {
        if (request == null)
            throw new ServerAuthException(
                StatusCodes.Status400BadRequest, "INVALID_REQUEST", "Request body is required.");

        var serverId = ParseServerId(request.ServerId);
        var serverIdText = serverId.ToString(CultureInfo.InvariantCulture);

        if (!Ed25519Signature.TryDecodeFixed(request.Nonce, Ed25519Signature.NonceBytes, out var nonceBytes))
        {
            throw new ServerAuthException(
                StatusCodes.Status400BadRequest,
                "INVALID_NONCE",
                "nonce must be a base64url-encoded 32-byte challenge value.");
        }
        var nonce = Ed25519Signature.Base64UrlEncode(nonceBytes);

        var fingerprint = NormalizeFingerprint(request.ServerKeyFingerprint);

        var server = await _context.ServerManifests
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == serverId, cancellationToken);
        if (server == null)
            throw new ServerAuthException(
                StatusCodes.Status404NotFound, "SERVER_NOT_FOUND", "Server not found.");
        if (!server.IsActive)
            throw new ServerAuthException(
                StatusCodes.Status403Forbidden, "SERVER_INACTIVE", "Server is not active.");

        var key = await _context.ServerAuthKeys
            .AsNoTracking()
            .FirstOrDefaultAsync(
                k => k.ServerId == serverId && k.Fingerprint == fingerprint,
                cancellationToken);
        if (key == null || !key.IsActive)
        {
            throw new ServerAuthException(
                StatusCodes.Status403Forbidden,
                key == null ? "AUTH_KEY_NOT_FOUND" : "AUTH_KEY_REVOKED",
                key == null
                    ? "The server key fingerprint is not registered for this server."
                    : "The server auth key has been revoked.");
        }

        if (!Ed25519Signature.TryDecodePublicKey(key.PublicKey, out var serverPublicKey) ||
            !string.Equals(
                Ed25519Signature.ComputeFingerprint(serverPublicKey),
                fingerprint,
                StringComparison.Ordinal))
        {
            throw new ServerAuthException(
                StatusCodes.Status403Forbidden,
                "AUTH_KEY_INVALID",
                "The registered server auth key is invalid.");
        }

        VerifyChallengeSignatureIfRequired(serverIdText, nonceBytes, serverPublicKey, request);

        var user = await _context.McAuthAccounts
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user == null)
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized, "USER_NOT_FOUND", "The account no longer exists.");

        if (!string.IsNullOrWhiteSpace(jwtRole) &&
            !string.Equals(user.Role, jwtRole, StringComparison.OrdinalIgnoreCase))
        {
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized, "ROLE_CHANGED", "Your permissions changed. Please sign in again.");
        }

        if (jwtTokenVersion.HasValue && jwtTokenVersion.Value != user.TokenVersion)
        {
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized, "TOKEN_REVOKED", "This session is no longer valid. Please sign in again.");
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var activeBan = await FindActiveBanAsync(userId, now, cancellationToken);
        if (activeBan != null)
        {
            throw new ServerAuthException(
                StatusCodes.Status403Forbidden,
                "ACCOUNT_BANNED",
                "This account is banned.",
                activeBan.Reason,
                activeBan.ExpiresAt);
        }

        if (_accessGate != null)
        {
            var gate = await _accessGate.CheckAsync(
                user.Id,
                null,
                UserPermissions.GameAuth,
                cancellationToken);
            if (!gate.Allowed)
            {
                throw new ServerAuthException(
                    StatusCodes.Status403Forbidden,
                    gate.ErrorCode ?? "ACCESS_GATE_REQUIRED",
                    gate.Message ?? _accessGate.Message);
            }
        }

        var nonceExists = await _context.ServerProofs
            .AsNoTracking()
            .AnyAsync(p => p.ServerId == serverId && p.Nonce == nonce, cancellationToken);
        if (nonceExists)
            throw NonceAlreadyUsed();

        var ttl = Math.Clamp(_options.ProofTtlSeconds, 10, 300);
        var proof = new ServerProof
        {
            Jti = Guid.NewGuid().ToString("N"),
            ServerId = serverId,
            UserId = user.Id,
            KeyFingerprint = fingerprint,
            Nonce = nonce,
            IssuedAt = now,
            ExpiresAt = now + ttl,
            TokenVersion = user.TokenVersion,
            Role = user.Role
        };

        var issued = await _proofTokens.IssueAsync(proof, user, cancellationToken);

        _context.ServerProofs.Add(proof);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _context.Entry(proof).State = EntityState.Detached;
            throw NonceAlreadyUsed();
        }

        _logger.LogInformation(
            "Issued server proof {Jti} for user {UserId} and server {ServerId} (key {Fingerprint})",
            proof.Jti,
            user.Id,
            serverId,
            fingerprint);

        return new ServerAssertionResponseDto
        {
            Proof = issued.Token,
            TokenType = ServerProofTokenService.TokenType,
            ServerId = serverIdText,
            Nonce = nonce,
            Jti = proof.Jti,
            ServerKeyFingerprint = fingerprint,
            Algorithm = issued.Algorithm,
            IssuedAt = proof.IssuedAt,
            ExpiresAt = proof.ExpiresAt,
            ExpiresIn = (int)(proof.ExpiresAt - proof.IssuedAt),
            JwksUrl = "/api/v1.0/auth/server-assertion/jwks"
        };
    }

    public async Task<ServerProofValidationResponseDto> ValidateAsync(
        ServerProofValidationRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw new ServerAuthException(
                StatusCodes.Status400BadRequest, "INVALID_REQUEST", "Request body is required.");

        var serverId = ParseServerId(request.ServerId);
        var serverIdText = serverId.ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(request.Proof))
            throw new ServerAuthException(
                StatusCodes.Status400BadRequest, "INVALID_PROOF", "proof is required.");

        ValidatedServerProofToken validated;
        try
        {
            validated = await _proofTokens.ValidateAsync(request.Proof, serverIdText, cancellationToken);
        }
        catch (ServerProofTokenException ex)
        {
            throw new ServerAuthException(StatusCodes.Status401Unauthorized, ex.Code, ex.Message);
        }

        var principal = validated.Principal;
        var jti = principal.FindFirst("jti")?.Value;
        var userIdText = principal.FindFirst("UserId")?.Value ?? principal.FindFirst("sub")?.Value;
        var nonce = principal.FindFirst(ServerProofTokenService.ClaimNonce)?.Value;
        var fingerprint = principal.FindFirst(ServerProofTokenService.ClaimServerKeyFingerprint)?.Value;
        var claimServerId = principal.FindFirst(ServerProofTokenService.ClaimServerId)?.Value;
        var role = principal.FindFirst("role")?.Value;
        var tokenVersionText = principal.FindFirst(ServerProofTokenService.ClaimTokenVersion)?.Value;

        if (string.IsNullOrWhiteSpace(jti) ||
            !long.TryParse(userIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var userId) ||
            userId <= 0 ||
            string.IsNullOrWhiteSpace(nonce) ||
            string.IsNullOrWhiteSpace(fingerprint) ||
            string.IsNullOrWhiteSpace(role) ||
            !int.TryParse(tokenVersionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tokenVersion) ||
            !string.Equals(claimServerId, serverIdText, StringComparison.Ordinal))
        {
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized,
                "PROOF_CLAIM_MISMATCH",
                "Server proof claims are incomplete or inconsistent.");
        }

        var record = await _context.ServerProofs
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Jti == jti, cancellationToken);
        if (record == null)
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized, "PROOF_NOT_FOUND", "Server proof was not issued by this API.");

        if (record.ServerId != serverId ||
            record.UserId != userId ||
            !string.Equals(record.Nonce, nonce, StringComparison.Ordinal) ||
            !string.Equals(record.KeyFingerprint, fingerprint, StringComparison.Ordinal) ||
            record.TokenVersion != tokenVersion ||
            !string.Equals(record.Role, role, StringComparison.Ordinal))
        {
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized,
                "PROOF_CLAIM_MISMATCH",
                "Server proof claims do not match the issued record.");
        }

        if (record.ConsumedAt.HasValue)
            throw ProofAlreadyUsed();

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (record.ExpiresAt <= now)
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized, "PROOF_EXPIRED", "Server proof has expired.");

        var server = await _context.ServerManifests
            .AsNoTracking()
            .Where(s => s.Id == serverId)
            .Select(s => new { s.IsActive })
            .FirstOrDefaultAsync(cancellationToken);
        if (server == null)
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized, "PROOF_SERVER_NOT_FOUND", "Server for this proof no longer exists.");
        if (!server.IsActive)
            throw new ServerAuthException(
                StatusCodes.Status403Forbidden, "SERVER_INACTIVE", "Server is not active.");

        var keyActive = await _context.ServerAuthKeys
            .AsNoTracking()
            .AnyAsync(
                k => k.ServerId == serverId &&
                     k.Fingerprint == fingerprint &&
                     k.IsActive,
                cancellationToken);
        if (!keyActive)
            throw new ServerAuthException(
                StatusCodes.Status403Forbidden, "AUTH_KEY_REVOKED", "The server auth key has been revoked.");

        var user = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.Id, u.Username, u.Role, u.TokenVersion })
            .FirstOrDefaultAsync(cancellationToken);
        if (user == null)
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized, "USER_NOT_FOUND", "The account no longer exists.");

        var activeBan = await FindActiveBanAsync(userId, now, cancellationToken);
        if (activeBan != null)
        {
            throw new ServerAuthException(
                StatusCodes.Status403Forbidden,
                "ACCOUNT_BANNED",
                "This account is banned.",
                activeBan.Reason,
                activeBan.ExpiresAt);
        }

        if (!string.Equals(user.Role, record.Role, StringComparison.OrdinalIgnoreCase))
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized, "ROLE_CHANGED", "The account role changed. Re-authenticate.");

        if (user.TokenVersion != record.TokenVersion)
            throw new ServerAuthException(
                StatusCodes.Status401Unauthorized, "TOKEN_REVOKED", "The session was revoked. Re-authenticate.");

        if (_accessGate != null)
        {
            var gate = await _accessGate.CheckAsync(
                user.Id,
                null,
                UserPermissions.GameAuth,
                cancellationToken);
            if (!gate.Allowed)
            {
                throw new ServerAuthException(
                    StatusCodes.Status403Forbidden,
                    gate.ErrorCode ?? "ACCESS_GATE_REQUIRED",
                    gate.Message ?? _accessGate.Message);
            }
        }

        var consumed = await _context.ServerProofs
            .Where(p => p.Id == record.Id && p.ConsumedAt == null && p.ExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.ConsumedAt, now), cancellationToken);
        if (consumed != 1)
            throw ProofAlreadyUsed();

        _logger.LogInformation(
            "Redeemed server proof {Jti} for user {UserId} and server {ServerId}",
            record.Jti,
            user.Id,
            serverId);

        return new ServerProofValidationResponseDto
        {
            Valid = true,
            Message = "Server proof is valid.",
            UserId = user.Id,
            Username = user.Username,
            Role = user.Role,
            ServerId = serverIdText,
            Nonce = record.Nonce,
            Jti = record.Jti,
            TokenVersion = user.TokenVersion,
            IssuedAt = record.IssuedAt,
            ExpiresAt = record.ExpiresAt,
            ConsumedAt = now
        };
    }

    private void VerifyChallengeSignatureIfRequired(
        string serverIdText,
        byte[] nonceBytes,
        byte[] serverPublicKey,
        ServerAssertionRequestDto request)
    {
        var hasSignature = !string.IsNullOrWhiteSpace(request.ChallengeSignature);
        var hasEphemeral = !string.IsNullOrWhiteSpace(request.EphemeralPublicKey);
        if (!_options.RequireChallengeSignature && !hasSignature && !hasEphemeral)
            return;

        if (!hasSignature ||
            !hasEphemeral ||
            !Ed25519Signature.TryDecodeFixed(
                request.EphemeralPublicKey,
                Ed25519Signature.EphemeralKeyBytes,
                out var ephemeralKey) ||
            !Ed25519Signature.TryDecodeFixed(
                request.ChallengeSignature,
                Ed25519Signature.SignatureBytes,
                out var signature) ||
            !Ed25519Signature.VerifyChallengeSignature(
                serverPublicKey,
                serverIdText,
                nonceBytes,
                ephemeralKey,
                signature))
        {
            throw new ServerAuthException(
                StatusCodes.Status403Forbidden,
                "INVALID_CHALLENGE_SIGNATURE",
                "The server challenge signature is invalid or incomplete.");
        }
    }

    private async Task<UserBans?> FindActiveBanAsync(
        long userId,
        long now,
        CancellationToken cancellationToken)
    {
        return await _context.UserBans
            .AsNoTracking()
            .Where(b => b.UserId == userId &&
                        b.IsActive &&
                        (b.ExpiresAt == null || b.ExpiresAt > now))
            .OrderByDescending(b => b.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static long ParseServerId(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0 ||
            !value.All(char.IsAsciiDigit) ||
            !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id <= 0)
        {
            throw new ServerAuthException(
                StatusCodes.Status400BadRequest,
                "INVALID_SERVER_ID",
                "serverId must be a positive numeric identifier.");
        }

        if (!string.Equals(id.ToString(CultureInfo.InvariantCulture), value, StringComparison.Ordinal))
        {
            throw new ServerAuthException(
                StatusCodes.Status400BadRequest,
                "INVALID_SERVER_ID",
                "serverId must use its canonical decimal representation.");
        }

        return id;
    }

    private static string NormalizeFingerprint(string? raw)
    {
        var value = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length != 64 || !value.All(Uri.IsHexDigit))
        {
            throw new ServerAuthException(
                StatusCodes.Status400BadRequest,
                "INVALID_KEY_FINGERPRINT",
                "serverKeyFingerprint must be 64 hexadecimal characters.");
        }

        return value;
    }

    private static ServerAuthException NonceAlreadyUsed() =>
        new(StatusCodes.Status409Conflict, "NONCE_ALREADY_USED", "This server challenge nonce was already used.");

    private static ServerAuthException ProofAlreadyUsed() =>
        new(StatusCodes.Status409Conflict, "PROOF_ALREADY_USED", "Server proof has already been redeemed.");

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } ||
        (ex.InnerException?.GetType().Name == "SqliteException" &&
         ex.InnerException.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase));
}
