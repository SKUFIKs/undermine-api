using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;

namespace UnderMineApi.Services;

/// <summary>
/// Builds and caches clean client archives for active servers. An archive is a plain ZIP
/// with the linked build's files at the archive root, ready to be extracted into a game
/// directory by a third-party launcher.
/// </summary>
/// <remarks>
/// Files marked <c>PRESERVE</c> (saves, logs, screenshots, etc.) and partial <c>.part</c>
/// downloads are excluded from the clean distribution. The archive is stored under an
/// immutable key derived from the build id and the included files (paths, hashes and sizes),
/// so any build edit naturally produces a new archive URL.
/// </remarks>
public sealed class CleanBuildArchiveService
{
    internal const string ArchiveFormatVersion = "v1";
    private const string StoragePrefix = "downloads/clean-builds/";
    private const int MaxSlugLength = 32;

    private static readonly ConcurrentDictionary<long, SemaphoreSlim> GenerationLocks = new();

    private static readonly HashSet<string> AlreadyCompressedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".7z", ".br", ".bz2", ".gif", ".gz", ".jar", ".jpeg", ".jpg", ".m4a",
        ".mp3", ".mp4", ".ogg", ".png", ".webp", ".xz", ".zip", ".zst"
    };

    private readonly AppDbContext _context;
    private readonly BuildLinkService _buildLink;
    private readonly S3StorageService _s3;
    private readonly IConfiguration _config;
    private readonly ILogger<CleanBuildArchiveService> _logger;

    public CleanBuildArchiveService(
        AppDbContext context,
        BuildLinkService buildLink,
        S3StorageService s3,
        IConfiguration config,
        ILogger<CleanBuildArchiveService> logger)
    {
        _context = context;
        _buildLink = buildLink;
        _s3 = s3;
        _config = config;
        _logger = logger;
    }

    public static string GetBuildStoragePrefix(string buildId) =>
        $"{StoragePrefix}{buildId}/";

    public static string GetPublicDownloadPath(long serverId) =>
        $"/api/v1.0/servers/{serverId}/clean-archive/download";

    /// <summary>
    /// Lists archives for every active server. Missing archives are reported with status
    /// <c>missing</c> and are built lazily by <see cref="GenerateAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<CleanBuildArchiveAdminDto>> ListActiveAsync(
        CancellationToken ct = default)
    {
        var distributionDisabled = await LoadDistributionDisabledServersAsync(ct);
        var descriptions = await LoadDescriptionsAsync(ct);
        var servers = await _context.ServerManifests
            .AsNoTracking()
            .Include(s => s.Config)
            .Where(s => s.IsActive)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        var result = new List<CleanBuildArchiveAdminDto>(servers.Count);
        foreach (var server in servers)
        {
            ct.ThrowIfCancellationRequested();
            descriptions.TryGetValue(server.Id, out var customDescription);
            result.Add(await DescribeAsync(
                server,
                !distributionDisabled.Contains(server.Id),
                customDescription,
                ct));
        }

        return result;
    }

    /// <summary>Describes the archive of an active server, or returns null when it does not exist.</summary>
    public async Task<CleanBuildArchiveAdminDto?> GetActiveAsync(
        long serverId,
        CancellationToken ct = default)
    {
        var server = await LoadActiveServerAsync(serverId, ct);
        if (server == null)
            return null;

        var distributionDisabled = await LoadDistributionDisabledServersAsync(ct);
        var customDescription = await LoadCustomDescriptionAsync(serverId, ct);
        return await DescribeAsync(
            server,
            !distributionDisabled.Contains(server.Id),
            customDescription,
            ct);
    }

    /// <summary>
    /// Enables or hides the clean archive of an active server in the public catalog and
    /// third-party launcher API. Returns null when the server is not active.
    /// </summary>
    public async Task<CleanBuildArchiveAdminDto?> SetDistributionEnabledAsync(
        long serverId,
        bool enabled,
        CancellationToken ct = default)
    {
        var server = await LoadActiveServerAsync(serverId, ct);
        if (server == null)
            return null;

        var distributionDisabled = await LoadDistributionDisabledServersAsync(ct);
        var changed = enabled
            ? distributionDisabled.Remove(serverId)
            : distributionDisabled.Add(serverId);

        if (changed)
        {
            var json = JsonSerializer.Serialize(distributionDisabled.OrderBy(id => id).ToList());
            var setting = await _context.GlobalSettings
                .FirstOrDefaultAsync(
                    s => s.Key == CleanBuildDistributionDefaults.DisabledServersSettingKey,
                    ct);
            if (setting == null)
            {
                _context.GlobalSettings.Add(new GlobalSetting
                {
                    Key = CleanBuildDistributionDefaults.DisabledServersSettingKey,
                    Value = json
                });
            }
            else
            {
                setting.Value = json;
            }

            await _context.SaveChangesAsync(ct);
            _logger.LogInformation(
                "Clean archive distribution for server {ServerId} set to {Enabled}.",
                serverId,
                enabled);
        }

        var customDescription = await LoadCustomDescriptionAsync(serverId, ct);
        return await DescribeAsync(
            server,
            !distributionDisabled.Contains(serverId),
            customDescription,
            ct);
    }

    /// <summary>
    /// Replaces the rich-text description of an active server's clean archive. A null or blank
    /// value removes the custom description and restores the generated default template.
    /// </summary>
    public async Task<CleanBuildArchiveAdminDto?> UpdateDescriptionAsync(
        long serverId,
        string? descriptionHtml,
        CancellationToken ct = default)
    {
        var server = await LoadActiveServerAsync(serverId, ct);
        if (server == null)
            return null;

        string? sanitized = null;
        if (!string.IsNullOrWhiteSpace(descriptionHtml))
        {
            try
            {
                var result = CleanBuildDescriptionSanitizer.Sanitize(descriptionHtml);
                sanitized = string.IsNullOrWhiteSpace(result) ? null : result;
            }
            catch (ArgumentException ex)
            {
                throw new CleanBuildArchiveException(
                    StatusCodes.Status400BadRequest,
                    "INVALID_DESCRIPTION",
                    ex.Message);
            }
        }

        var key = DescriptionSettingKey(serverId);
        var setting = await _context.GlobalSettings
            .FirstOrDefaultAsync(s => s.Key == key, ct);
        if (sanitized == null)
        {
            if (setting != null)
                _context.GlobalSettings.Remove(setting);
        }
        else if (setting == null)
        {
            _context.GlobalSettings.Add(new GlobalSetting
            {
                Key = key,
                Value = sanitized
            });
        }
        else
        {
            setting.Value = sanitized;
        }

        await _context.SaveChangesAsync(ct);
        _logger.LogInformation(
            "Clean archive description for server {ServerId} updated (custom={Custom}).",
            serverId,
            sanitized != null);

        var distributionDisabled = await LoadDistributionDisabledServersAsync(ct);
        return await DescribeAsync(
            server,
            !distributionDisabled.Contains(serverId),
            sanitized,
            ct);
    }

    /// <summary>
    /// Ensures the archive exists and returns its metadata. With <paramref name="force"/>
    /// the archive is rebuilt even when the cached object for the current fingerprint exists.
    /// </summary>
    public async Task<CleanBuildArchiveAdminDto> GenerateAsync(
        long serverId,
        bool force = false,
        CancellationToken ct = default)
    {
        _logger.LogInformation(
            "Clean archive generation requested for server {ServerId} (force={Force})",
            serverId,
            force);

        var server = await LoadActiveServerAsync(serverId, ct)
            ?? throw RecordMissingServer(serverId);
        var distributionEnabled = !(await LoadDistributionDisabledServersAsync(ct)).Contains(serverId);
        var customDescription = await LoadCustomDescriptionAsync(serverId, ct);

        // Serialize packaging per server in this process. The upload is idempotent and uses an
        // immutable key, so a second replica racing with this one cannot corrupt the archive.
        var gate = GenerationLocks.GetOrAdd(serverId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            _logger.LogInformation(
                "Clean archive generation started for server {ServerId} ({ServerName}, active={Active})",
                server.Id,
                LogSanitizer.Clean(server.ServerName),
                server.IsActive);

            var (build, files) = await ResolveBuildAsync(server, ct);
            if (build == null)
            {
                _logger.LogWarning(
                    "Clean archive generation failed for server {ServerId}: no completed build resolved (serverBuildId={ServerBuildId}, mc={McVersion}, loader={LoaderType}, loaderVersion={LoaderVersion})",
                    server.Id,
                    LogSanitizer.Clean(server.BuildId ?? "auto"),
                    LogSanitizer.Clean(server.AppVersion),
                    LogSanitizer.Clean(server.LoaderType),
                    LogSanitizer.Clean(server.Config?.TypeVersion ?? string.Empty));
                throw new CleanBuildArchiveException(
                    StatusCodes.Status409Conflict,
                    "CLEAN_ARCHIVE_NO_BUILD",
                    "The server has no completed build linked.");
            }

            var plan = BuildPlan(files);
            if (plan.Count == 0)
            {
                _logger.LogWarning(
                    "Clean archive generation failed for server {ServerId}, build {BuildId}: {FileCount} build file records, but none are distributable",
                    server.Id,
                    build.BuildId,
                    files.Count);
                throw new CleanBuildArchiveException(
                    StatusCodes.Status409Conflict,
                    "CLEAN_ARCHIVE_EMPTY",
                    "The linked build contains no distributable files.");
            }

            var fingerprint = ComputeFingerprint(build.BuildId, plan);
            var fileName = BuildFileName(server, build);
            var s3Key = BuildStorageKey(build.BuildId, server.Id, fingerprint, fileName);
            _logger.LogInformation(
                "Clean archive plan for server {ServerId}, build {BuildId}: {IncludedFiles}/{SourceFiles} files, {UncompressedBytes} bytes, fingerprint={Fingerprint}, targetKey={S3Key}",
                server.Id,
                build.BuildId,
                plan.Count,
                files.Count,
                plan.Sum(item => item.File.Size),
                fingerprint,
                s3Key);

            if (!force)
            {
                var existing = await _s3.GetObjectMetadataAsync(s3Key, ct);
                if (existing is { Size: > 0 })
                {
                    _logger.LogInformation(
                        "Clean archive already exists for server {ServerId}, build {BuildId}: {S3Key} ({Bytes} bytes); reusing",
                        server.Id,
                        build.BuildId,
                        s3Key,
                        existing.Size);
                    return BuildReadyDto(
                        server,
                        build,
                        plan,
                        fileName,
                        s3Key,
                        existing,
                        distributionEnabled,
                        customDescription);
                }
            }

            // Remember older versions before uploading the new one. Deleting only this
            // snapshot avoids removing a newer archive produced by a concurrent edit.
            var oldKeys = await ListOldArchiveKeysAsync(build.BuildId, server.Id, s3Key, ct);

            long sizeBytes;
            string sha256;
            try
            {
                (sizeBytes, sha256) = await CreateAndUploadArchiveAsync(
                    server, build, plan, fileName, s3Key, ct);
            }
            catch (OperationCanceledException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Clean archive generation cancelled for server {ServerId} (build {BuildId})",
                    server.Id,
                    build.BuildId);
                throw;
            }
            catch (CleanBuildArchiveException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Clean archive generation failed for server {ServerId} (build {BuildId}, code={ErrorCode}, status={StatusCode})",
                    server.Id,
                    build.BuildId,
                    ex.ErrorCode,
                    ex.StatusCode);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Unexpected error generating clean archive for server {ServerId} (build {BuildId}, targetKey={S3Key})",
                    server.Id,
                    build.BuildId,
                    s3Key);

                throw new CleanBuildArchiveException(
                    StatusCodes.Status503ServiceUnavailable,
                    "CLEAN_ARCHIVE_FAILED",
                    "Could not prepare the clean archive.");
            }

            await DeleteOldArchiveKeysAsync(oldKeys, server.Id, build.BuildId, ct);

            _logger.LogInformation(
                "Generated clean archive for server {ServerId} from build {BuildId}: {Files} files, {Bytes} bytes, sha256={Sha256}, key={S3Key} (force={Force})",
                server.Id,
                build.BuildId,
                plan.Count,
                sizeBytes,
                sha256,
                s3Key,
                force);

            var readyDto = new CleanBuildArchiveAdminDto
            {
                ServerId = server.Id,
                ServerName = server.ServerName,
                IsActive = server.IsActive,
                GameVersion = server.AppVersion,
                LoaderType = server.LoaderType,
                LoaderVersion = server.Config?.TypeVersion,
                BuildId = build.BuildId,
                BuildName = build.Name,
                Status = "ready",
                FileName = fileName,
                SizeBytes = sizeBytes,
                Sha256 = sha256,
                FileCount = plan.Count,
                DownloadUrl = GetPublicDownloadPath(server.Id),
                DistributionEnabled = distributionEnabled,
                DirectUrl = _s3.GetPublicUrl(s3Key)
            };
            ApplyDescription(readyDto, customDescription);
            return readyDto;
        }
        finally
        {
            gate.Release();
        }
    }

    private CleanBuildArchiveException RecordMissingServer(long serverId)
    {
        _logger.LogWarning(
            "Clean archive generation failed: active server {ServerId} was not found",
            serverId);
        return new CleanBuildArchiveException(
            StatusCodes.Status404NotFound,
            "SERVER_NOT_FOUND",
            "Active server not found.");
    }

    private async Task<List<string>> ListOldArchiveKeysAsync(
        string buildId,
        long serverId,
        string currentKey,
        CancellationToken ct)
    {
        var prefix = $"{GetBuildStoragePrefix(buildId)}{serverId}/";
        try
        {
            var keys = await _s3.ListObjectKeysAsync(prefix, ct);
            return keys
                .Where(key => !string.Equals(key, currentKey, StringComparison.Ordinal))
                .ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not list previous clean archives for server {ServerId} (build {BuildId})",
                serverId,
                buildId);
            return new List<string>();
        }
    }

    private async Task DeleteOldArchiveKeysAsync(
        IReadOnlyCollection<string> keys,
        long serverId,
        string buildId,
        CancellationToken ct)
    {
        if (keys.Count == 0)
            return;

        try
        {
            await _s3.DeleteObjectsAsync(keys, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not remove previous clean archives for server {ServerId} (build {BuildId})",
                serverId,
                buildId);
        }
    }

    /// <summary>Ensures the archive is ready and returns the redirect target for the stable download URL.</summary>
    public async Task<CleanBuildArchiveDownload> PrepareDownloadAsync(
        long serverId,
        CancellationToken ct = default)
    {
        _ = await LoadActiveServerAsync(serverId, ct)
            ?? throw RecordMissingServer(serverId);
        if (await IsDistributionDisabledAsync(serverId, ct))
        {
            _logger.LogInformation(
                "Rejected public clean archive download for server {ServerId}: distribution is disabled",
                serverId);
            throw new CleanBuildArchiveException(
                StatusCodes.Status404NotFound,
                "CLEAN_ARCHIVE_DISABLED",
                "Clean archive distribution is disabled for this server.");
        }

        var archive = await GenerateAsync(serverId, force: false, ct);
        if (string.IsNullOrWhiteSpace(archive.DirectUrl))
            throw new CleanBuildArchiveException(
                StatusCodes.Status503ServiceUnavailable,
                "CLEAN_ARCHIVE_FAILED",
                "Could not prepare the clean archive.");

        return new CleanBuildArchiveDownload(
            archive.DirectUrl,
            archive.FileName ?? "clean-build.zip");
    }

    private async Task<CleanBuildArchiveAdminDto> DescribeAsync(
        ServerManifest server,
        bool distributionEnabled,
        string? customDescription,
        CancellationToken ct)
    {
        var (build, files) = await ResolveBuildAsync(server, ct);
        if (build == null)
        {
            var noBuild = new CleanBuildArchiveAdminDto
            {
                ServerId = server.Id,
                ServerName = server.ServerName,
                IsActive = server.IsActive,
                GameVersion = server.AppVersion,
                LoaderType = server.LoaderType,
                LoaderVersion = server.Config?.TypeVersion,
                DistributionEnabled = distributionEnabled,
                Status = "no_build",
                Error = "No completed build is linked to this server."
            };
            ApplyDescription(noBuild, customDescription);
            return noBuild;
        }

        var plan = BuildPlan(files);
        if (plan.Count == 0)
        {
            var empty = new CleanBuildArchiveAdminDto
            {
                ServerId = server.Id,
                ServerName = server.ServerName,
                IsActive = server.IsActive,
                GameVersion = server.AppVersion,
                LoaderType = server.LoaderType,
                LoaderVersion = server.Config?.TypeVersion,
                BuildId = build.BuildId,
                BuildName = build.Name,
                DistributionEnabled = distributionEnabled,
                Status = "empty",
                FileCount = 0,
                DownloadUrl = GetPublicDownloadPath(server.Id),
                Error = "The linked build contains no distributable files."
            };
            ApplyDescription(empty, customDescription);
            return empty;
        }

        var fingerprint = ComputeFingerprint(build.BuildId, plan);
        var fileName = BuildFileName(server, build);
        var s3Key = BuildStorageKey(build.BuildId, server.Id, fingerprint, fileName);
        var existing = await _s3.GetObjectMetadataAsync(s3Key, ct);
        var ready = existing is { Size: > 0 };

        var archive = new CleanBuildArchiveAdminDto
        {
            ServerId = server.Id,
            ServerName = server.ServerName,
            IsActive = server.IsActive,
            GameVersion = server.AppVersion,
            LoaderType = server.LoaderType,
            LoaderVersion = server.Config?.TypeVersion,
            BuildId = build.BuildId,
            BuildName = build.Name,
            DistributionEnabled = distributionEnabled,
            Status = ready ? "ready" : "missing",
            FileName = fileName,
            SizeBytes = ready ? existing!.Size : null,
            Sha256 = ready ? existing!.Sha256 : null,
            FileCount = plan.Count,
            DownloadUrl = GetPublicDownloadPath(server.Id),
            DirectUrl = ready ? _s3.GetPublicUrl(s3Key) : null
        };
        ApplyDescription(archive, customDescription);
        return archive;
    }

    private CleanBuildArchiveAdminDto BuildReadyDto(
        ServerManifest server,
        BuildInstance build,
        IReadOnlyList<CleanArchiveSourceFile> plan,
        string fileName,
        string s3Key,
        S3ObjectMetadata metadata,
        bool distributionEnabled,
        string? customDescription)
    {
        var dto = new CleanBuildArchiveAdminDto
        {
            ServerId = server.Id,
            ServerName = server.ServerName,
            IsActive = server.IsActive,
            GameVersion = server.AppVersion,
            LoaderType = server.LoaderType,
            LoaderVersion = server.Config?.TypeVersion,
            BuildId = build.BuildId,
            BuildName = build.Name,
            DistributionEnabled = distributionEnabled,
            Status = "ready",
            FileName = fileName,
            SizeBytes = metadata.Size,
            Sha256 = metadata.Sha256,
            FileCount = plan.Count,
            DownloadUrl = GetPublicDownloadPath(server.Id),
            DirectUrl = _s3.GetPublicUrl(s3Key)
        };
        ApplyDescription(dto, customDescription);
        return dto;
    }

    private static string DescriptionSettingKey(long serverId) =>
        $"{CleanBuildDistributionDefaults.DescriptionSettingPrefix}{serverId}";

    private async Task<Dictionary<long, string>> LoadDescriptionsAsync(CancellationToken ct)
    {
        var rows = await _context.GlobalSettings
            .AsNoTracking()
            .Where(s => s.Key.StartsWith(CleanBuildDistributionDefaults.DescriptionSettingPrefix))
            .Select(s => new { s.Key, s.Value })
            .ToListAsync(ct);
        var result = new Dictionary<long, string>();
        foreach (var row in rows)
        {
            var suffix = row.Key[CleanBuildDistributionDefaults.DescriptionSettingPrefix.Length..];
            if (long.TryParse(suffix, out var serverId) && !string.IsNullOrWhiteSpace(row.Value))
                result[serverId] = row.Value;
        }
        return result;
    }

    private async Task<string?> LoadCustomDescriptionAsync(long serverId, CancellationToken ct)
    {
        var key = DescriptionSettingKey(serverId);
        var value = await _context.GlobalSettings
            .AsNoTracking()
            .Where(s => s.Key == key)
            .Select(s => s.Value)
            .FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static void ApplyDescription(
        CleanBuildArchiveAdminDto dto,
        string? customDescription)
    {
        dto.DescriptionIsCustom = !string.IsNullOrWhiteSpace(customDescription);
        dto.DescriptionHtml = dto.DescriptionIsCustom
            ? customDescription!
            : BuildDefaultDescriptionHtml(dto);
    }

    private static string BuildDefaultDescriptionHtml(CleanBuildArchiveAdminDto dto)
    {
        var buildName = FirstNonEmpty(dto.BuildName, dto.ServerName, "—");
        var gameVersion = FirstNonEmpty(dto.GameVersion, "—");
        var loader = string.Join(
            " ",
            new[] { dto.LoaderType, dto.LoaderVersion }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => (value ?? string.Empty).Trim()));
        if (loader.Length == 0)
            loader = "—";
        return
            "<b>Чистая сборка для сторонних лаунчеров:</b>\n" +
            $"Название сборки: {EscapeDescriptionText(buildName)}\n" +
            $"Версия игры: {EscapeDescriptionText(gameVersion)}\n" +
            $"Версия загрузчика: {EscapeDescriptionText(loader)}";
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;

    private static string EscapeDescriptionText(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private async Task<HashSet<long>> LoadDistributionDisabledServersAsync(CancellationToken ct)
    {
        var raw = await _context.GlobalSettings
            .AsNoTracking()
            .Where(s => s.Key == CleanBuildDistributionDefaults.DisabledServersSettingKey)
            .Select(s => s.Value)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(raw))
            return new HashSet<long>();

        try
        {
            var ids = JsonSerializer.Deserialize<List<long>>(raw);
            return ids?.ToHashSet() ?? new HashSet<long>();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(
                ex,
                "Invalid clean build distribution setting; assuming all active servers are distributed");
            return new HashSet<long>();
        }
    }

    private async Task<bool> IsDistributionDisabledAsync(long serverId, CancellationToken ct)
    {
        var disabled = await LoadDistributionDisabledServersAsync(ct);
        return disabled.Contains(serverId);
    }

    private Task<ServerManifest?> LoadActiveServerAsync(long serverId, CancellationToken ct) =>
        _context.ServerManifests
            .AsNoTracking()
            .Include(s => s.Config)
            .FirstOrDefaultAsync(s => s.Id == serverId && s.IsActive, ct);

    private async Task<(BuildInstance? Build, List<BuildFile> Files)> ResolveBuildAsync(
        ServerManifest server,
        CancellationToken ct)
    {
        BuildInstance? build = null;
        if (server.BuildId == null)
        {
            build = await _buildLink.FindMatchingAsync(
                server.AppVersion,
                server.LoaderType,
                server.Config?.TypeVersion,
                ct);
            if (build == null)
            {
                _logger.LogWarning(
                    "No exact auto-matched build for server {ServerId} (mc={McVersion}, loader={LoaderType}, loaderVersion={LoaderVersion}); attempting cached manifest and safe fallback resolution",
                    server.Id,
                    LogSanitizer.Clean(server.AppVersion),
                    LogSanitizer.Clean(server.LoaderType),
                    LogSanitizer.Clean(server.Config?.TypeVersion ?? string.Empty));
                build = await ResolveBuildFromCachedManifestAsync(server, ct);
                if (build == null &&
                    string.IsNullOrWhiteSpace(server.Config?.TypeVersion))
                {
                    build = await FindSingleMatchingBuildAsync(server, ct);
                }
            }
        }
        else if (server.BuildId.Length > 0)
        {
            build = await _buildLink.FindByIdAsync(server.BuildId, ct);
            if (build == null)
            {
                _logger.LogWarning(
                    "Pinned build {BuildId} for server {ServerId} was not found, is not completed, or has no manifest",
                    LogSanitizer.Clean(server.BuildId),
                    server.Id);
            }
        }
        else
        {
            _logger.LogInformation(
                "Server {ServerId} is explicitly configured with no linked build (build_id is empty)",
                server.Id);
        }

        if (build == null || string.IsNullOrWhiteSpace(build.BuildId))
            return (null, new List<BuildFile>());

        var files = await _context.BuildFiles
            .AsNoTracking()
            .Where(f => f.BuildInstanceId == build.Id)
            .ToListAsync(ct);

        _logger.LogInformation(
            "Resolved build {BuildId} for clean archive of server {ServerId}: {FileCount} file records",
            build.BuildId,
            server.Id,
            files.Count);

        return (build, files);
    }

    private async Task<BuildInstance?> ResolveBuildFromCachedManifestAsync(
        ServerManifest server,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(server.BuildManifest))
            return null;

        try
        {
            using var document = JsonDocument.Parse(server.BuildManifest);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, "buildId", StringComparison.OrdinalIgnoreCase) ||
                    property.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var buildId = property.Value.GetString();
                if (string.IsNullOrWhiteSpace(buildId))
                    return null;

                var build = await _buildLink.FindByIdAsync(buildId, ct);
                if (build == null)
                {
                    _logger.LogWarning(
                        "Cached manifest for server {ServerId} references unavailable build {BuildId}",
                        server.Id,
                        LogSanitizer.Clean(buildId));
                    return null;
                }

                _logger.LogWarning(
                    "Resolved build {BuildId} for server {ServerId} from cached server manifest",
                    build.BuildId,
                    server.Id);
                return build;
            }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not parse cached build manifest for server {ServerId}",
                server.Id);
        }

        return null;
    }

    private async Task<BuildInstance?> FindSingleMatchingBuildAsync(
        ServerManifest server,
        CancellationToken ct)
    {
        var mc = (server.AppVersion ?? string.Empty).Trim().ToLowerInvariant();
        var loader = (server.LoaderType ?? string.Empty).Trim().ToLowerInvariant();
        if (mc.Length == 0 || loader.Length == 0)
            return null;

        var candidates = await _context.BuildInstances
            .AsNoTracking()
            .Where(b =>
                b.Status == BuildLinkService.CompletedStatus &&
                b.ManifestJson != null &&
                b.McVersion.ToLower() == mc &&
                b.LoaderType.ToLower() == loader)
            .OrderByDescending(b => b.CompletedAt ?? b.CreatedAt)
            .ThenByDescending(b => b.Id)
            .Take(2)
            .ToListAsync(ct);

        if (candidates.Count == 1)
        {
            _logger.LogWarning(
                "Using the only completed build {BuildId} matching MC {McVersion} and loader {LoaderType} for server {ServerId}; server loader version is empty",
                candidates[0].BuildId,
                LogSanitizer.Clean(server.AppVersion),
                LogSanitizer.Clean(server.LoaderType),
                server.Id);
            return candidates[0];
        }

        if (candidates.Count > 1)
        {
            _logger.LogWarning(
                "Cannot choose between {Count}+ completed builds matching server {ServerId} because the server loader version is empty",
                candidates.Count,
                server.Id);
        }

        return null;
    }

    private async Task<(long SizeBytes, string Sha256)> CreateAndUploadArchiveAsync(
        ServerManifest server,
        BuildInstance build,
        IReadOnlyList<CleanArchiveSourceFile> plan,
        string fileName,
        string s3Key,
        CancellationToken ct)
    {
        // Build archives can be hundreds of megabytes; keep temporary files on the builds
        // volume rather than a possibly small container /tmp.
        var buildRoot = _config["Build:RootPath"] ?? "builds";
        var tempRoot = Path.Combine(
            buildRoot,
            ".clean-archive-tmp",
            Guid.NewGuid().ToString("N"));
        _logger.LogInformation(
            "Preparing clean archive temp directory for build {BuildId}, server {ServerId}: {TempRoot} (Build:RootPath={BuildRoot})",
            build.BuildId,
            server.Id,
            tempRoot,
            buildRoot);
        Directory.CreateDirectory(tempRoot);

        var zipPath = Path.Combine(tempRoot, fileName);
        try
        {
            await WriteZipAsync(zipPath, build, plan, tempRoot, ct);

            var info = new FileInfo(zipPath);
            _logger.LogInformation(
                "Clean archive ZIP assembled for build {BuildId}: {ZipPath} ({Bytes} bytes); calculating SHA-256",
                build.BuildId,
                zipPath,
                info.Length);
            var sha256 = await ComputeSha256Async(zipPath, ct);
            _logger.LogInformation(
                "Uploading clean archive for build {BuildId} to S3 key {S3Key}: {Bytes} bytes, sha256={Sha256}",
                build.BuildId,
                s3Key,
                info.Length,
                sha256);
            await _s3.UploadFileAsync(zipPath, s3Key, sha256, ct);
            return (info.Length, sha256);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private async Task WriteZipAsync(
        string zipPath,
        BuildInstance build,
        IReadOnlyList<CleanArchiveSourceFile> plan,
        string tempRoot,
        CancellationToken ct)
    {
        var buildRoot = _config["Build:RootPath"] ?? "builds";
        var buildDir = Path.Combine(buildRoot, build.BuildId);
        var localRootExists = Directory.Exists(buildDir);
        var entryTime = NormalizeZipTimestamp(build.UpdatedAt);
        var localFileCount = 0;
        var s3FileCount = 0;
        long uncompressedBytes = 0;

        _logger.LogInformation(
            "Writing clean archive ZIP for build {BuildId}: {Files} planned files, localBuildDir={BuildDir}, localDirExists={LocalDirExists}",
            build.BuildId,
            plan.Count,
            buildDir,
            localRootExists);

        await using var zipStream = new FileStream(
            zipPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true);

        for (var index = 0; index < plan.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var item = plan[index];
            string? localPath = null;

            if (localRootExists)
            {
                try
                {
                    var candidate = BuildPathSafety.ResolveUnderRoot(buildDir, item.Path);
                    if (File.Exists(candidate))
                        localPath = candidate;
                }
                catch (BuildPathException)
                {
                    // Invalid paths are rejected by BuildPlan; fall through to S3 defensively.
                }
            }

            if (localPath != null)
            {
                localFileCount++;
                uncompressedBytes += new FileInfo(localPath).Length;
                await WriteEntryAsync(archive, item.Path, localPath, entryTime, ct);
                continue;
            }

            var sourceKeys = BuildS3KeyCandidates(build, item);
            if (sourceKeys.Count == 0)
            {
                _logger.LogWarning(
                    "Cannot archive {Path} from build {BuildId}: local file is missing (localDirExists={LocalDirExists}) and no S3 source key is available",
                    item.Path,
                    build.BuildId,
                    localRootExists);
                throw new CleanBuildArchiveException(
                    StatusCodes.Status409Conflict,
                    "BUILD_FILES_UNAVAILABLE",
                    "One or more build files are unavailable for the archive.");
            }

            var tempSource = Path.Combine(tempRoot, "sources", $"{index:D5}.bin");
            Exception? lastDownloadError = null;
            var downloaded = false;
            foreach (var sourceKey in sourceKeys)
            {
                try
                {
                    await _s3.DownloadFileAsync(sourceKey, tempSource, ct);
                    downloaded = true;
                    _logger.LogInformation(
                        "Fetched {Path} from S3 for clean archive of build {BuildId} using key {S3Key}",
                        item.Path,
                        build.BuildId,
                        sourceKey);
                    break;
                }
                catch (OperationCanceledException)
                {
                    TryDeleteFile(tempSource);
                    throw;
                }
                catch (Exception ex)
                {
                    lastDownloadError = ex;
                    TryDeleteFile(tempSource);
                    _logger.LogWarning(
                        ex,
                        "Failed to fetch {Path} from S3 for clean archive of build {BuildId} using key {S3Key}",
                        item.Path,
                        build.BuildId,
                        sourceKey);
                }
            }

            if (!downloaded)
            {
                _logger.LogError(
                    lastDownloadError,
                    "Cannot archive {Path} from build {BuildId}: all S3 source keys failed ({S3Keys})",
                    item.Path,
                    build.BuildId,
                    string.Join(", ", sourceKeys));
                throw new CleanBuildArchiveException(
                    StatusCodes.Status409Conflict,
                    "BUILD_FILES_UNAVAILABLE",
                    "One or more build files are unavailable for the archive.");
            }

            try
            {
                await WriteEntryAsync(archive, item.Path, tempSource, entryTime, ct);
                s3FileCount++;
                uncompressedBytes += new FileInfo(tempSource).Length;
            }
            catch (CleanBuildArchiveException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to write {Path} to clean archive ZIP for build {BuildId}",
                    item.Path,
                    build.BuildId);
                throw new CleanBuildArchiveException(
                    StatusCodes.Status409Conflict,
                    "BUILD_FILES_UNAVAILABLE",
                    "One or more build files are unavailable for the archive.");
            }
            finally
            {
                TryDeleteFile(tempSource);
            }
        }

        _logger.LogInformation(
            "Clean archive ZIP written for build {BuildId}: {Files} entries ({LocalFiles} local, {S3Files} from S3), {UncompressedBytes} uncompressed bytes, zip={ZipPath}",
            build.BuildId,
            plan.Count,
            localFileCount,
            s3FileCount,
            uncompressedBytes,
            zipPath);
    }

    private static List<string> BuildS3KeyCandidates(
        BuildInstance build,
        CleanArchiveSourceFile item)
    {
        var keys = new List<string>(2);

        void Add(string? key)
        {
            var normalized = key?.Trim();
            if (string.IsNullOrWhiteSpace(normalized))
                return;
            if (!keys.Contains(normalized, StringComparer.Ordinal))
                keys.Add(normalized);
        }

        Add(item.File.S3Key);
        try
        {
            Add(BuildPathSafety.ToS3Key(build.BuildId, item.Path));
        }
        catch (BuildPathException)
        {
            // BuildPlan already validated the path; keep the DB key as a last resort.
        }

        return keys;
    }

    private static async Task WriteEntryAsync(
        ZipArchive archive,
        string entryPath,
        string sourcePath,
        DateTimeOffset entryTime,
        CancellationToken ct)
    {
        var entry = archive.CreateEntry(entryPath, CompressionLevelFor(entryPath));
        entry.LastWriteTime = entryTime;

        await using var entryStream = entry.Open();
        await using var sourceStream = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            useAsync: true);
        await sourceStream.CopyToAsync(entryStream, 81920, ct);
    }

    private static CompressionLevel CompressionLevelFor(string path) =>
        AlreadyCompressedExtensions.Contains(Path.GetExtension(path))
            ? CompressionLevel.NoCompression
            : CompressionLevel.Fastest;

    private static DateTimeOffset NormalizeZipTimestamp(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value.ToUniversalTime()
        };
        if (utc.Year < 1980)
            return new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        if (utc.Year > 2107)
            return new DateTimeOffset(2107, 12, 31, 23, 59, 58, TimeSpan.Zero);
        return new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal sealed record CleanArchiveSourceFile(BuildFile File, string Path);

    internal static List<CleanArchiveSourceFile> BuildPlan(IEnumerable<BuildFile> files)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var plan = new List<CleanArchiveSourceFile>();

        foreach (var file in files)
        {
            if (file == null || string.IsNullOrWhiteSpace(file.Path))
                continue;

            if (string.Equals(file.Policy, SyncPolicy.Preserve, StringComparison.OrdinalIgnoreCase))
                continue;

            if (file.Path.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                continue;

            string normalized;
            try
            {
                normalized = BuildPathSafety.NormalizeRelativePath(file.Path);
            }
            catch (BuildPathException)
            {
                continue;
            }

            if (!seen.Add(normalized))
                continue;

            plan.Add(new CleanArchiveSourceFile(file, normalized));
        }

        plan.Sort((a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
        return plan;
    }

    internal static string ComputeFingerprint(
        string buildId,
        IReadOnlyList<CleanArchiveSourceFile> plan)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        AppendHashPart(hash, ArchiveFormatVersion);
        AppendHashPart(hash, buildId);
        AppendHashPart(hash, plan.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var item in plan)
        {
            AppendHashPart(hash, item.Path);
            AppendHashPart(hash, item.File.Sha256 ?? string.Empty);
            AppendHashPart(hash, item.File.Size.ToString(CultureInfo.InvariantCulture));
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void AppendHashPart(IncrementalHash hash, string value)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData(new byte[] { 0 });
    }

    internal static string BuildFileName(ServerManifest server, BuildInstance build)
    {
        var slug = Slugify(server.ServerName);
        var shortBuildId = build.BuildId.Length > 8 ? build.BuildId[..8] : build.BuildId;
        return $"undermine-{server.Id}-{slug}-{shortBuildId}.zip";
    }

    internal static string BuildStorageKey(
        string buildId,
        long serverId,
        string fingerprint,
        string fileName) =>
        $"{GetBuildStoragePrefix(buildId)}{serverId}/{fingerprint}/{fileName}";

    internal static string Slugify(string? value)
    {
        var input = (value ?? string.Empty).Trim().ToLowerInvariant();
        var builder = new StringBuilder(input.Length);
        var previousDash = false;

        foreach (var ch in input)
        {
            if (ch <= 127 && char.IsLetterOrDigit(ch))
            {
                if (builder.Length >= MaxSlugLength)
                    break;
                builder.Append(ch);
                previousDash = false;
            }
            else if (builder.Length > 0 && !previousDash)
            {
                if (builder.Length >= MaxSlugLength)
                    break;
                builder.Append('-');
                previousDash = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? "server" : slug;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Temp cleanup is best effort.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Temp cleanup is best effort.
        }
    }
}

public sealed record CleanBuildArchiveDownload(string DirectUrl, string FileName);

public sealed class CleanBuildArchiveException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }

    public CleanBuildArchiveException(int statusCode, string errorCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }
}
