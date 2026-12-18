using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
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
            result.Add(await DescribeAsync(server, ct));
        }

        return result;
    }

    /// <summary>Describes the archive of an active server, or returns null when it does not exist.</summary>
    public async Task<CleanBuildArchiveAdminDto?> GetActiveAsync(
        long serverId,
        CancellationToken ct = default)
    {
        var server = await LoadActiveServerAsync(serverId, ct);
        return server == null ? null : await DescribeAsync(server, ct);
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
        var server = await LoadActiveServerAsync(serverId, ct)
            ?? throw new CleanBuildArchiveException(
                StatusCodes.Status404NotFound,
                "SERVER_NOT_FOUND",
                "Active server not found.");

        // Serialize packaging per server in this process. The upload is idempotent and uses an
        // immutable key, so a second replica racing with this one cannot corrupt the archive.
        var gate = GenerationLocks.GetOrAdd(serverId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var (build, files) = await ResolveBuildAsync(server, ct);
            if (build == null)
            {
                throw new CleanBuildArchiveException(
                    StatusCodes.Status409Conflict,
                    "CLEAN_ARCHIVE_NO_BUILD",
                    "The server has no completed build linked.");
            }

            var plan = BuildPlan(files);
            if (plan.Count == 0)
            {
                throw new CleanBuildArchiveException(
                    StatusCodes.Status409Conflict,
                    "CLEAN_ARCHIVE_EMPTY",
                    "The linked build contains no distributable files.");
            }

            var fingerprint = ComputeFingerprint(build.BuildId, plan);
            var fileName = BuildFileName(server, build);
            var s3Key = BuildStorageKey(build.BuildId, server.Id, fingerprint, fileName);

            if (!force)
            {
                var existing = await _s3.GetObjectMetadataAsync(s3Key, ct);
                if (existing is { Size: > 0 })
                    return BuildReadyDto(server, build, plan, fileName, s3Key, existing);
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
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (CleanBuildArchiveException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to generate clean archive for server {ServerId} (build {BuildId})",
                    server.Id,
                    build.BuildId);

                throw new CleanBuildArchiveException(
                    StatusCodes.Status503ServiceUnavailable,
                    "CLEAN_ARCHIVE_FAILED",
                    "Could not prepare the clean archive.");
            }

            await DeleteOldArchiveKeysAsync(oldKeys, server.Id, build.BuildId, ct);

            _logger.LogInformation(
                "Generated clean archive for server {ServerId} from build {BuildId}: {Files} files, {Bytes} bytes (force={Force})",
                server.Id,
                build.BuildId,
                plan.Count,
                sizeBytes,
                force);

            return new CleanBuildArchiveAdminDto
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
                DirectUrl = _s3.GetPublicUrl(s3Key)
            };
        }
        finally
        {
            gate.Release();
        }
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
        CancellationToken ct)
    {
        var (build, files) = await ResolveBuildAsync(server, ct);
        if (build == null)
        {
            return new CleanBuildArchiveAdminDto
            {
                ServerId = server.Id,
                ServerName = server.ServerName,
                IsActive = server.IsActive,
                GameVersion = server.AppVersion,
                LoaderType = server.LoaderType,
                LoaderVersion = server.Config?.TypeVersion,
                Status = "no_build",
                Error = "No completed build is linked to this server."
            };
        }

        var plan = BuildPlan(files);
        if (plan.Count == 0)
        {
            return new CleanBuildArchiveAdminDto
            {
                ServerId = server.Id,
                ServerName = server.ServerName,
                IsActive = server.IsActive,
                GameVersion = server.AppVersion,
                LoaderType = server.LoaderType,
                LoaderVersion = server.Config?.TypeVersion,
                BuildId = build.BuildId,
                BuildName = build.Name,
                Status = "empty",
                FileCount = 0,
                DownloadUrl = GetPublicDownloadPath(server.Id),
                Error = "The linked build contains no distributable files."
            };
        }

        var fingerprint = ComputeFingerprint(build.BuildId, plan);
        var fileName = BuildFileName(server, build);
        var s3Key = BuildStorageKey(build.BuildId, server.Id, fingerprint, fileName);
        var existing = await _s3.GetObjectMetadataAsync(s3Key, ct);
        var ready = existing is { Size: > 0 };

        return new CleanBuildArchiveAdminDto
        {
            ServerId = server.Id,
            ServerName = server.ServerName,
            IsActive = server.IsActive,
            GameVersion = server.AppVersion,
            LoaderType = server.LoaderType,
            LoaderVersion = server.Config?.TypeVersion,
            BuildId = build.BuildId,
            BuildName = build.Name,
            Status = ready ? "ready" : "missing",
            FileName = fileName,
            SizeBytes = ready ? existing!.Size : null,
            Sha256 = ready ? existing!.Sha256 : null,
            FileCount = plan.Count,
            DownloadUrl = GetPublicDownloadPath(server.Id),
            DirectUrl = ready ? _s3.GetPublicUrl(s3Key) : null
        };
    }

    private CleanBuildArchiveAdminDto BuildReadyDto(
        ServerManifest server,
        BuildInstance build,
        IReadOnlyList<CleanArchiveSourceFile> plan,
        string fileName,
        string s3Key,
        S3ObjectMetadata metadata) => new()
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
        SizeBytes = metadata.Size,
        Sha256 = metadata.Sha256,
        FileCount = plan.Count,
        DownloadUrl = GetPublicDownloadPath(server.Id),
        DirectUrl = _s3.GetPublicUrl(s3Key)
    };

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
        }
        else if (server.BuildId.Length > 0)
        {
            build = await _buildLink.FindByIdAsync(server.BuildId, ct);
        }

        if (build == null || string.IsNullOrWhiteSpace(build.BuildId))
            return (null, new List<BuildFile>());

        var files = await _context.BuildFiles
            .AsNoTracking()
            .Where(f => f.BuildInstanceId == build.Id)
            .ToListAsync(ct);

        return (build, files);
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
        Directory.CreateDirectory(tempRoot);

        var zipPath = Path.Combine(tempRoot, fileName);
        try
        {
            await WriteZipAsync(zipPath, build, plan, tempRoot, ct);

            var info = new FileInfo(zipPath);
            var sha256 = await ComputeSha256Async(zipPath, ct);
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
                await WriteEntryAsync(archive, item.Path, localPath, entryTime, ct);
                continue;
            }

            if (string.IsNullOrWhiteSpace(item.File.S3Key))
            {
                _logger.LogWarning(
                    "Cannot archive {Path} from build {BuildId}: local file and S3 key are both unavailable",
                    item.Path,
                    build.BuildId);
                throw new CleanBuildArchiveException(
                    StatusCodes.Status409Conflict,
                    "BUILD_FILES_UNAVAILABLE",
                    "One or more build files are unavailable for the archive.");
            }

            var tempSource = Path.Combine(tempRoot, "sources", $"{index:D5}.bin");
            try
            {
                await _s3.DownloadFileAsync(item.File.S3Key, tempSource, ct);
                await WriteEntryAsync(archive, item.Path, tempSource, entryTime, ct);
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
                    "Failed to fetch {Path} from S3 for clean archive of build {BuildId}",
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
        var utc = value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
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
