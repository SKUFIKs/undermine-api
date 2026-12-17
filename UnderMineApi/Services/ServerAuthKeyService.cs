using Microsoft.EntityFrameworkCore;
using Npgsql;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Services;

/// <summary>Stable error returned by server-auth endpoints.</summary>
public sealed class ServerAuthException : Exception
{
    public ServerAuthException(
        int statusCode,
        string code,
        string message,
        string? reason = null,
        long? expiresAt = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        Reason = reason;
        ExpiresAt = expiresAt;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public string? Reason { get; }
    public long? ExpiresAt { get; }
}

/// <summary>
/// Registration, rotation and public lookup of Ed25519 keys identifying game servers.
/// A fingerprint is globally unique for the lifetime of the key and a revoked key can never
/// be reactivated.
/// </summary>
public sealed class ServerAuthKeyService
{
    private readonly AppDbContext _context;
    private readonly IConfiguration _config;
    private readonly AdminAuditService? _audit;
    private readonly ILogger<ServerAuthKeyService> _logger;

    public ServerAuthKeyService(
        AppDbContext context,
        IConfiguration config,
        ILogger<ServerAuthKeyService> logger,
        AdminAuditService? audit = null)
    {
        _context = context;
        _config = config;
        _logger = logger;
        _audit = audit;
    }

    public async Task<IReadOnlyList<ServerAuthKeyDto>> ListAsync(
        long serverId,
        bool includeRevoked = true,
        CancellationToken cancellationToken = default)
    {
        var exists = await _context.ServerManifests
            .AsNoTracking()
            .AnyAsync(s => s.Id == serverId, cancellationToken);
        if (!exists)
            throw new ServerAuthException(StatusCodes.Status404NotFound, "SERVER_NOT_FOUND", "Server not found.");

        var query = _context.ServerAuthKeys
            .AsNoTracking()
            .Where(k => k.ServerId == serverId);
        if (!includeRevoked)
            query = query.Where(k => k.IsActive);

        var rows = await query
            .OrderByDescending(k => k.IsActive)
            .ThenByDescending(k => k.CreatedAt)
            .ThenBy(k => k.Id)
            .ToListAsync(cancellationToken);

        return rows.Select(ToDto).ToList();
    }

    public async Task<PublicServerAuthKeyListDto> GetPublicKeysAsync(
        long serverId,
        CancellationToken cancellationToken = default)
    {
        var serverExists = await _context.ServerManifests
            .AsNoTracking()
            .AnyAsync(s => s.Id == serverId && s.IsActive, cancellationToken);
        if (!serverExists)
            throw new ServerAuthException(StatusCodes.Status404NotFound, "SERVER_NOT_FOUND", "Server not found.");

        var keys = await _context.ServerAuthKeys
            .AsNoTracking()
            .Where(k => k.ServerId == serverId && k.IsActive)
            .OrderBy(k => k.CreatedAt)
            .ThenBy(k => k.Id)
            .Select(k => new PublicServerAuthKeyDto
            {
                Fingerprint = k.Fingerprint,
                PublicKey = k.PublicKey,
                Algorithm = k.Algorithm
            })
            .ToListAsync(cancellationToken);

        return new PublicServerAuthKeyListDto
        {
            ServerId = serverId,
            Keys = keys
        };
    }

    /// <summary>
    /// Returns the newest active public key per server for list/details/manifest responses.
    /// Launchers use it as a hint; the full active key set remains available via GetPublicKeysAsync.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, PublicServerAuthKeyDto>> GetPrimaryPublicKeysAsync(
        IEnumerable<long> serverIds,
        CancellationToken cancellationToken = default)
    {
        var ids = serverIds.Distinct().ToList();
        var result = new Dictionary<long, PublicServerAuthKeyDto>();
        if (ids.Count == 0)
            return result;

        var rows = await _context.ServerAuthKeys
            .AsNoTracking()
            .Where(k => k.IsActive && ids.Contains(k.ServerId))
            .OrderByDescending(k => k.CreatedAt)
            .ThenByDescending(k => k.Id)
            .Select(k => new { k.ServerId, k.Fingerprint, k.PublicKey, k.Algorithm })
            .ToListAsync(cancellationToken);

        foreach (var row in rows)
        {
            if (!result.ContainsKey(row.ServerId))
            {
                result[row.ServerId] = new PublicServerAuthKeyDto
                {
                    Fingerprint = row.Fingerprint,
                    PublicKey = row.PublicKey,
                    Algorithm = row.Algorithm
                };
            }
        }

        return result;
    }

    public async Task<ServerAuthKeyDto> RegisterAsync(
        long serverId,
        RegisterServerAuthKeyRequestDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var (rawKey, fingerprint) = await ValidateRegistrationAsync(serverId, request, cancellationToken);
        return await InsertAsync(serverId, rawKey, fingerprint, request.Label, actor, cancellationToken);
    }

    /// <summary>
    /// Idempotent registration used by game servers at startup. Repeating the same public
    /// key for the same server confirms the stored key; a revoked key or a key owned by
    /// another server is still rejected.
    /// </summary>
    public async Task<ServerAuthKeyDto> EnsureRegisteredAsync(
        long serverId,
        RegisterServerAuthKeyRequestDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var (rawKey, fingerprint) = await ValidateRegistrationAsync(serverId, request, cancellationToken);
        var existing = await _context.ServerAuthKeys
            .AsNoTracking()
            .FirstOrDefaultAsync(k => k.Fingerprint == fingerprint, cancellationToken);
        if (existing != null)
            return ConfirmExisting(existing, serverId, fingerprint);

        try
        {
            return await InsertAsync(serverId, rawKey, fingerprint, request.Label, actor, cancellationToken);
        }
        catch (ServerAuthException ex) when (ex.Code == "AUTH_KEY_ALREADY_REGISTERED")
        {
            var raced = await _context.ServerAuthKeys
                .AsNoTracking()
                .FirstOrDefaultAsync(k => k.Fingerprint == fingerprint, cancellationToken);
            if (raced != null)
                return ConfirmExisting(raced, serverId, fingerprint);
            throw;
        }
    }

    private async Task<(byte[] RawKey, string Fingerprint)> ValidateRegistrationAsync(
        long serverId,
        RegisterServerAuthKeyRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.PublicKey))
            throw InvalidKey("A base64url or hex Ed25519 public key is required.");

        var serverExists = await _context.ServerManifests
            .AsNoTracking()
            .AnyAsync(s => s.Id == serverId, cancellationToken);
        if (!serverExists)
            throw new ServerAuthException(StatusCodes.Status404NotFound, "SERVER_NOT_FOUND", "Server not found.");

        if (!Ed25519Signature.TryDecodePublicKey(request.PublicKey, out var rawKey))
            throw InvalidKey("Public key must be a valid 32-byte Ed25519 key.");

        var fingerprint = Ed25519Signature.ComputeFingerprint(rawKey);
        if (!string.IsNullOrWhiteSpace(request.Fingerprint))
        {
            var supplied = request.Fingerprint.Trim().ToLowerInvariant();
            if (supplied.Length != 64 || !supplied.All(Uri.IsHexDigit))
                throw new ServerAuthException(
                    StatusCodes.Status400BadRequest,
                    "INVALID_KEY_FINGERPRINT",
                    "The key fingerprint must be 64 hexadecimal characters.");
            if (!string.Equals(supplied, fingerprint, StringComparison.Ordinal))
                throw new ServerAuthException(
                    StatusCodes.Status400BadRequest,
                    "FINGERPRINT_MISMATCH",
                    "The fingerprint does not match the public key.");
        }

        return (rawKey, fingerprint);
    }

    private async Task<ServerAuthKeyDto> InsertAsync(
        long serverId,
        byte[] rawKey,
        string fingerprint,
        string? requestedLabel,
        string actor,
        CancellationToken cancellationToken)
    {
        var existing = await _context.ServerAuthKeys
            .AsNoTracking()
            .AnyAsync(k => k.Fingerprint == fingerprint, cancellationToken);
        if (existing)
            throw new ServerAuthException(
                StatusCodes.Status409Conflict,
                "AUTH_KEY_ALREADY_REGISTERED",
                "This server auth key is already registered.");

        var maxActive = Math.Clamp(
            _config.GetValue("ServerAuth:MaxActiveKeysPerServer", 5), 1, 20);
        var activeCount = await _context.ServerAuthKeys
            .AsNoTracking()
            .CountAsync(k => k.ServerId == serverId && k.IsActive, cancellationToken);
        if (activeCount >= maxActive)
            throw new ServerAuthException(
                StatusCodes.Status409Conflict,
                "TOO_MANY_AUTH_KEYS",
                $"A server can have at most {maxActive} active auth keys. Revoke an old key first.");

        var label = NormalizeLabel(requestedLabel);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var cleanActor = NormalizeActor(actor);
        var entity = new ServerAuthKey
        {
            ServerId = serverId,
            Fingerprint = fingerprint,
            PublicKey = Ed25519Signature.Base64UrlEncode(rawKey),
            Algorithm = Ed25519Signature.Algorithm,
            Label = label,
            IsActive = true,
            CreatedAt = now,
            CreatedBy = cleanActor
        };

        _context.ServerAuthKeys.Add(entity);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _context.Entry(entity).State = EntityState.Detached;
            throw new ServerAuthException(
                StatusCodes.Status409Conflict,
                "AUTH_KEY_ALREADY_REGISTERED",
                "This server auth key is already registered.");
        }

        if (_audit != null)
        {
            await _audit.LogAsync(
                cleanActor,
                "register_server_auth_key",
                "server",
                serverId,
                $"fingerprint={fingerprint}; label={label ?? string.Empty}",
                cancellationToken);
        }

        _logger.LogInformation(
            "Registered Ed25519 auth key {Fingerprint} for server {ServerId}",
            fingerprint,
            serverId);

        return ToDto(entity);
    }

    private ServerAuthKeyDto ConfirmExisting(ServerAuthKey existing, long serverId, string fingerprint)
    {
        if (existing.ServerId != serverId)
            throw new ServerAuthException(
                StatusCodes.Status409Conflict,
                "AUTH_KEY_ALREADY_REGISTERED",
                "This server auth key is already registered for another server.");
        if (!existing.IsActive)
            throw new ServerAuthException(
                StatusCodes.Status409Conflict,
                "AUTH_KEY_REVOKED",
                "This server auth key was revoked and cannot be re-registered.");

        _logger.LogInformation(
            "Confirmed existing Ed25519 auth key {Fingerprint} for server {ServerId}",
            fingerprint,
            serverId);
        return ToDto(existing);
    }

    public async Task<ServerAuthKeyDto> RevokeAsync(
        long serverId,
        string fingerprint,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var normalized = (fingerprint ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length != 64 || !normalized.All(Uri.IsHexDigit))
            throw new ServerAuthException(
                StatusCodes.Status400BadRequest,
                "INVALID_KEY_FINGERPRINT",
                "The key fingerprint must be 64 hexadecimal characters.");

        var key = await _context.ServerAuthKeys
            .FirstOrDefaultAsync(
                k => k.ServerId == serverId && k.Fingerprint == normalized && k.IsActive,
                cancellationToken);
        if (key == null)
            throw new ServerAuthException(
                StatusCodes.Status404NotFound,
                "AUTH_KEY_NOT_FOUND",
                "Active server auth key not found.");

        var cleanActor = NormalizeActor(actor);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        key.IsActive = false;
        key.RevokedAt = now;
        key.RevokedBy = cleanActor;
        await _context.SaveChangesAsync(cancellationToken);

        if (_audit != null)
        {
            await _audit.LogAsync(
                cleanActor,
                "revoke_server_auth_key",
                "server",
                serverId,
                $"fingerprint={normalized}",
                cancellationToken);
        }

        _logger.LogWarning(
            "Revoked Ed25519 auth key {Fingerprint} for server {ServerId}",
            normalized,
            serverId);

        return ToDto(key);
    }

    private static ServerAuthKeyDto ToDto(ServerAuthKey key) => new()
    {
        Id = key.Id,
        ServerId = key.ServerId,
        Fingerprint = key.Fingerprint,
        PublicKey = key.PublicKey,
        Algorithm = key.Algorithm,
        Label = key.Label,
        IsActive = key.IsActive,
        CreatedAt = key.CreatedAt,
        CreatedBy = key.CreatedBy,
        RevokedAt = key.RevokedAt,
        RevokedBy = key.RevokedBy
    };

    private static string? NormalizeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return null;

        var cleaned = new string(label.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length > 100)
            throw new ServerAuthException(
                StatusCodes.Status400BadRequest,
                "INVALID_LABEL",
                "The key label can be at most 100 characters.");
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static string NormalizeActor(string? actor)
    {
        var clean = LogSanitizer.Clean(actor).Trim();
        if (clean.Length == 0)
            clean = "system";
        return clean.Length <= 100 ? clean : clean[..100];
    }

    private static ServerAuthException InvalidKey(string message) =>
        new(StatusCodes.Status400BadRequest, "INVALID_PUBLIC_KEY", message);

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } ||
        (ex.InnerException?.GetType().Name == "SqliteException" &&
         ex.InnerException.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase));
}
