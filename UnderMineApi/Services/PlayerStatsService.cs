using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Options;

namespace UnderMineApi.Services;

public enum PlayerStatsIngestStatus
{
    Accepted,
    InvalidRequest,
    ServerNotFound
}

public sealed record PlayerStatsIngestResult(
    PlayerStatsIngestStatus Status,
    string? Error = null,
    string? Message = null);

/// <summary>
/// Stores cumulative per-player Minecraft statistics reported by the authmod and serves the
/// admin view. Every batch is validated and upserted atomically; out-of-order reports with an
/// older <c>updatedAt</c> never overwrite a newer total.
/// </summary>
public sealed class PlayerStatsService
{
    public const int MaxStatTypeLength = 64;
    public const int MaxStatIdLength = 128;
    public const int MaxPlayerNameLength = 100;

    private const int UpsertChunkSize = 500;
    private const long FutureClockSkewMs = 300_000;
    private const string CustomStatType = "minecraft:custom";

    /// <summary>
    /// Vanilla movement counters summed into the profile's total distance. Falling is
    /// intentionally excluded: it is not distance traveled by the player.
    /// </summary>
    private static readonly string[] DistanceStatIds =
    {
        "minecraft:walk_one_cm",
        "minecraft:sprint_one_cm",
        "minecraft:crouch_one_cm",
        "minecraft:swim_one_cm",
        "minecraft:walk_on_water_one_cm",
        "minecraft:walk_under_water_one_cm",
        "minecraft:climb_one_cm",
        "minecraft:fly_one_cm",
        "minecraft:aviate_one_cm",
        "minecraft:minecart_one_cm",
        "minecraft:boat_one_cm",
        "minecraft:pig_one_cm",
        "minecraft:horse_one_cm",
        "minecraft:strider_one_cm"
    };

    private static readonly HashSet<string> DistanceStatIdSet =
        new(DistanceStatIds, StringComparer.Ordinal);

    private static readonly string[] ProfileStatIds = DistanceStatIds
        .Concat(new[]
        {
            "minecraft:play_time",
            "minecraft:mob_kills",
            "minecraft:player_kills",
            "minecraft:damage_dealt",
            "minecraft:damage_taken",
            "minecraft:deaths"
        })
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    private static readonly Regex ResourceLocationPattern = new(
        @"^[a-z0-9_.-]+:[a-z0-9_./-]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly AppDbContext _context;
    private readonly PlayerStatsOptions _options;
    private readonly ILogger<PlayerStatsService> _logger;

    public PlayerStatsService(
        AppDbContext context,
        IOptions<PlayerStatsOptions> options,
        ILogger<PlayerStatsService> logger)
    {
        _context = context;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PlayerStatsIngestResult> IngestAsync(
        PlayerStatsIngestDto? dto,
        CancellationToken cancellationToken = default)
    {
        if (dto == null || dto.ServerId <= 0)
            return Invalid("serverId is required.");

        if (!TryNormalizePlayerUuid(dto.PlayerUuid, out var playerUuid))
            return Invalid("playerUuid must be a valid UUID.");

        var playerName = Clean(dto.PlayerName, MaxPlayerNameLength);
        if (playerName.Length == 0)
            return Invalid("playerName is required.");

        if (dto.Stats == null || dto.Stats.Count == 0)
            return Invalid("stats must contain at least one entry.");

        var maxStats = Math.Clamp(_options.MaxStatsPerBatch, 1, 5000);
        if (dto.Stats.Count > maxStats)
            return Invalid($"stats must not contain more than {maxStats} entries.");

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var reportedAt = NormalizeTimestamp(dto.ReportedAt, now, now);
        var normalized = NormalizeStats(dto.Stats, reportedAt, now, out var validationError);
        if (validationError != null)
            return Invalid(validationError);

        var serverExists = await _context.ServerManifests
            .AsNoTracking()
            .AnyAsync(s => s.Id == dto.ServerId, cancellationToken);
        if (!serverExists)
            return new PlayerStatsIngestResult(
                PlayerStatsIngestStatus.ServerNotFound,
                "SERVER_NOT_FOUND",
                "The server id is not registered in the API.");

        await UpsertAsync(
            dto.ServerId,
            playerUuid,
            playerName,
            normalized,
            now,
            cancellationToken);

        _logger.LogDebug(
            "Player stats stored: serverId={ServerId}, playerUuid={PlayerUuid}, entries={Entries}",
            dto.ServerId, playerUuid, normalized.Count);

        return new PlayerStatsIngestResult(PlayerStatsIngestStatus.Accepted);
    }

    /// <summary>
    /// Sums the profile-relevant cumulative counters for a player across all servers.
    /// The player UUID is normalized the same way as during ingestion, so callers may pass
    /// the account UUID with or without braces/uppercase letters.
    /// </summary>
    public async Task<PlayerProfileStatsDto> GetProfileAsync(
        string? playerUuid,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizePlayerUuid(playerUuid, out var normalizedUuid))
            return new PlayerProfileStatsDto();

        var rows = await _context.ServerPlayerStats
            .AsNoTracking()
            .Where(s => s.PlayerUuid == normalizedUuid &&
                        s.StatType == CustomStatType &&
                        ProfileStatIds.Contains(s.StatId))
            .Select(s => new { s.StatId, s.Total, s.UpdatedAt })
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
            return new PlayerProfileStatsDto();

        long playTicks = 0;
        long distanceCm = 0;
        long mobKills = 0;
        long playerKills = 0;
        long damageDealt = 0;
        long damageTaken = 0;
        long deaths = 0;
        long updatedAt = 0;

        foreach (var row in rows)
        {
            switch (row.StatId)
            {
                case "minecraft:play_time":
                    playTicks += row.Total;
                    break;
                case "minecraft:mob_kills":
                    mobKills += row.Total;
                    break;
                case "minecraft:player_kills":
                    playerKills += row.Total;
                    break;
                case "minecraft:damage_dealt":
                    damageDealt += row.Total;
                    break;
                case "minecraft:damage_taken":
                    damageTaken += row.Total;
                    break;
                case "minecraft:deaths":
                    deaths += row.Total;
                    break;
                default:
                    if (DistanceStatIdSet.Contains(row.StatId))
                        distanceCm += row.Total;
                    break;
            }

            if (row.UpdatedAt > updatedAt)
                updatedAt = row.UpdatedAt;
        }

        return new PlayerProfileStatsDto
        {
            HasServerStats = true,
            PlayTimeSeconds = playTicks / 20,
            DistanceMeters = distanceCm / 100,
            MobKills = mobKills,
            PlayerKills = playerKills,
            DamageDealt = damageDealt,
            DamageTaken = damageTaken,
            Deaths = deaths,
            UpdatedAt = updatedAt > 0 ? updatedAt : null
        };
    }

    public async Task<PlayerStatsPageDto> GetAsync(
        long? serverId,
        string? query,
        string? statType,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var stats = _context.ServerPlayerStats.AsNoTracking();

        if (serverId is > 0)
            stats = stats.Where(s => s.ServerId == serverId.Value);

        var term = query?.Trim();
        if (!string.IsNullOrEmpty(term))
        {
            if (term.Length > 200)
                term = term[..200];
            term = term.ToLowerInvariant();

            stats = stats.Where(s =>
                s.PlayerName.ToLower().Contains(term) ||
                s.PlayerUuid.ToLower().Contains(term) ||
                s.StatId.ToLower().Contains(term) ||
                s.StatType.ToLower().Contains(term));
        }

        var type = statType?.Trim();
        if (!string.IsNullOrEmpty(type))
        {
            if (type.Length > MaxStatTypeLength)
                type = type[..MaxStatTypeLength];
            stats = stats.Where(s => s.StatType == type);
        }

        var totalCount = await stats.CountAsync(cancellationToken);
        var items = await stats
            .OrderByDescending(s => s.UpdatedAt)
            .ThenByDescending(s => s.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(s => new PlayerStatDto
            {
                ServerId = s.ServerId,
                ServerName = s.Server != null ? s.Server.ServerName : string.Empty,
                PlayerUuid = s.PlayerUuid,
                PlayerName = s.PlayerName,
                StatType = s.StatType,
                StatId = s.StatId,
                Total = s.Total,
                UpdatedAt = s.UpdatedAt,
                ReceivedAt = s.ReceivedAt
            })
            .ToListAsync(cancellationToken);

        return new PlayerStatsPageDto
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            TotalPages = totalCount == 0
                ? 0
                : (int)Math.Ceiling(totalCount / (double)pageSize)
        };
    }

    private List<NormalizedStatEntry> NormalizeStats(
        IReadOnlyList<PlayerStatEntryDto> entries,
        long reportedAt,
        long now,
        out string? error)
    {
        var byKey = new Dictionary<string, NormalizedStatEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry == null)
            {
                error = "stats entries must not be null.";
                return new List<NormalizedStatEntry>();
            }

            var type = entry.Type ?? string.Empty;
            var id = entry.Id ?? string.Empty;
            if (type.Length == 0 || type.Length > MaxStatTypeLength || !ResourceLocationPattern.IsMatch(type))
            {
                error = "stat type must be a lowercase namespaced identifier.";
                return new List<NormalizedStatEntry>();
            }
            if (id.Length == 0 || id.Length > MaxStatIdLength || !ResourceLocationPattern.IsMatch(id))
            {
                error = "stat id must be a lowercase namespaced identifier.";
                return new List<NormalizedStatEntry>();
            }
            if (entry.Total < 0 || entry.Total > int.MaxValue)
            {
                error = "stat total must be between 0 and 2147483647.";
                return new List<NormalizedStatEntry>();
            }

            var updatedAt = entry.UpdatedAt > 0 && entry.UpdatedAt <= now + FutureClockSkewMs
                ? entry.UpdatedAt
                : reportedAt;

            // Duplicate keys in one batch are collapsed to the last occurrence.
            byKey[type + "\u0000" + id] = new NormalizedStatEntry(type, id, entry.Total, updatedAt);
        }

        error = null;
        return byKey.Values
            .OrderBy(e => e.Type, StringComparer.Ordinal)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToList();
    }

    private async Task UpsertAsync(
        long serverId,
        string playerUuid,
        string playerName,
        IReadOnlyList<NormalizedStatEntry> entries,
        long receivedAt,
        CancellationToken cancellationToken)
    {
        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        var dbTransaction = _context.Database.CurrentTransaction!.GetDbTransaction();

        foreach (var chunk in entries.Chunk(UpsertChunkSize))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = dbTransaction;
            command.CommandText = BuildUpsertSql(chunk);
            BindUpsertParameters(command, chunk, serverId, playerUuid, playerName, receivedAt);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static string BuildUpsertSql(NormalizedStatEntry[] entries)
    {
        var sql = new StringBuilder(
            "INSERT INTO server_player_stats " +
            "(server_id, player_uuid, player_name, stat_type, stat_id, total, updated_at, received_at) VALUES ");
        for (var i = 0; i < entries.Length; i++)
        {
            if (i > 0)
                sql.Append(", ");
            var p = i * 8;
            sql.Append("(@p").Append(p).Append(", @p").Append(p + 1)
                .Append(", @p").Append(p + 2).Append(", @p").Append(p + 3)
                .Append(", @p").Append(p + 4).Append(", @p").Append(p + 5)
                .Append(", @p").Append(p + 6).Append(", @p").Append(p + 7).Append(')');
        }
        sql.Append(
            " ON CONFLICT (server_id, player_uuid, stat_type, stat_id) DO UPDATE SET " +
            "player_name = EXCLUDED.player_name, " +
            "total = EXCLUDED.total, " +
            "updated_at = EXCLUDED.updated_at, " +
            "received_at = EXCLUDED.received_at " +
            "WHERE EXCLUDED.updated_at >= server_player_stats.updated_at");
        return sql.ToString();
    }

    private static void BindUpsertParameters(
        DbCommand command,
        NormalizedStatEntry[] entries,
        long serverId,
        string playerUuid,
        string playerName,
        long receivedAt)
    {
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var p = i * 8;
            AddParameter(command, "@p" + p, serverId);
            AddParameter(command, "@p" + (p + 1), playerUuid);
            AddParameter(command, "@p" + (p + 2), playerName);
            AddParameter(command, "@p" + (p + 3), entry.Type);
            AddParameter(command, "@p" + (p + 4), entry.Id);
            AddParameter(command, "@p" + (p + 5), entry.Total);
            AddParameter(command, "@p" + (p + 6), entry.UpdatedAt);
            AddParameter(command, "@p" + (p + 7), receivedAt);
        }
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static long NormalizeTimestamp(long value, long now, long fallback)
    {
        return value > 0 && value <= now + FutureClockSkewMs ? value : fallback;
    }

    private static bool TryNormalizePlayerUuid(string? value, out string normalized)
    {
        if (!string.IsNullOrWhiteSpace(value) && Guid.TryParse(value, out var parsed))
        {
            normalized = parsed.ToString("D");
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    private static PlayerStatsIngestResult Invalid(string message) =>
        new(PlayerStatsIngestStatus.InvalidRequest, "INVALID_REQUEST", message);

    private static string Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var builder = new StringBuilder(value.Length);
        var previousWasSpace = false;

        foreach (var character in value.Trim())
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                if (!previousWasSpace)
                    builder.Append(' ');
                previousWasSpace = true;
                continue;
            }

            builder.Append(character);
            previousWasSpace = false;
        }

        var result = builder.ToString().Trim();
        return result.Length <= maxLength ? result : result[..maxLength];
    }

    private sealed record NormalizedStatEntry(string Type, string Id, long Total, long UpdatedAt);
}
