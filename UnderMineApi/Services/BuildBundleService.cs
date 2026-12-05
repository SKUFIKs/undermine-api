using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;

namespace UnderMineApi.Services;

public sealed record BundlePackResult(
    int Bundles,
    int BundledFiles,
    long SourceBytes,
    long BundleBytes);

/// <summary>
/// Groups small build files into ZIP chunks so the launcher needs far fewer HTTP requests.
/// The chunk is a plain ZIP (no archive-level compression beyond per-entry Fastest/store),
/// keeping the API CPU and temporary disk usage low. Large files stay as individual objects.
///
/// <para>Individual file URLs are retained for old launchers and the admin file editor; this
/// intentionally trades some object storage for compatibility. Set
/// <c>Build:Bundles:MaxFileBytes</c> lower to reduce duplication.</para>
/// </summary>
public sealed class BuildBundleService
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> AlreadyCompressedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".7z", ".br", ".bz2", ".gif", ".gz", ".jar", ".jpeg", ".jpg", ".m4a",
        ".mp3", ".mp4", ".ogg", ".png", ".webp", ".xz", ".zip", ".zst"
    };

    private readonly AppDbContext _context;
    private readonly S3StorageService _s3;
    private readonly IConfiguration _config;
    private readonly ILogger<BuildBundleService> _logger;
    private readonly SemaphoreSlim _repackLock = new(1, 1);

    public BuildBundleService(
        AppDbContext context,
        S3StorageService s3,
        IConfiguration config,
        ILogger<BuildBundleService> logger)
    {
        _context = context;
        _s3 = s3;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Adds bundle metadata to a freshly generated manifest. Build files are read from the
    /// local build directory when it still exists (normal build path), with an S3 fallback.
    /// </summary>
    public async Task<BundlePackResult> PackAsync(
        BuildInstance build,
        ClientManifestResponse manifest,
        string? localBuildDir,
        BuildProgressReporter? progress,
        CancellationToken ct = default,
        IReadOnlyCollection<BuildFile>? sourceFiles = null)
    {
        if (!_config.GetValue("Build:Bundles:Enabled", true))
            return new BundlePackResult(0, 0, 0, 0);

        manifest.Bundles ??= new List<ClientManifestBundle>();
        manifest.Bundles.Clear();
        foreach (var file in manifest.Files)
        {
            file.BundleId = null;
            file.BundleEntry = null;
        }

        var targetBytes = Math.Clamp(
            _config.GetValue("Build:Bundles:TargetBytes", 8 * 1024 * 1024),
            512 * 1024,
            128 * 1024 * 1024);
        var maxFileBytes = Math.Clamp(
            _config.GetValue("Build:Bundles:MaxFileBytes", 512 * 1024),
            0,
            64 * 1024 * 1024);
        var minFiles = Math.Max(2, _config.GetValue("Build:Bundles:MinFiles", 2));

        var plans = BuildPlans(manifest.Files, targetBytes, maxFileBytes, minFiles);
        if (plans.Count == 0)
            return new BundlePackResult(0, 0, 0, 0);

        var source = sourceFiles ?? build.Files.ToList();
        var dbByPath = source
            .GroupBy(f => f.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var tempRoot = Path.Combine(
            Path.GetTempPath(), $"undermine-bundles-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var sourceBytes = 0L;
        var bundleBytes = 0L;
        var bundledFiles = 0;

        try
        {
            progress?.SetStep($"Упаковка {plans.Count} чанков");
            if (progress != null) await progress.FlushAsync(ct);

            for (var index = 0; index < plans.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var files = plans[index];
                var bundleId = $"bundle-{index:D4}";
                var zipPath = Path.Combine(tempRoot, bundleId + ".zip");

                await WriteZipAsync(
                    build, files, dbByPath, localBuildDir, tempRoot, zipPath, ct);

                var zipInfo = new FileInfo(zipPath);
                var sha = await ComputeSha256Async(zipPath, ct);
                var s3Key = $"builds/{build.BuildId}/bundles/{bundleId}.zip";
                await _s3.UploadFileAsync(zipPath, s3Key, sha, ct);

                var uncompressedSize = files.Sum(f => Math.Max(0, f.Size));
                manifest.Bundles.Add(new ClientManifestBundle
                {
                    Id = bundleId,
                    Url = _s3.GetPublicUrl(s3Key),
                    Sha256 = sha,
                    Size = zipInfo.Length,
                    UncompressedSize = uncompressedSize,
                    FileCount = files.Count
                });

                foreach (var file in files)
                {
                    file.BundleId = bundleId;
                    file.BundleEntry = file.Path;
                }

                sourceBytes += uncompressedSize;
                bundleBytes += zipInfo.Length;
                bundledFiles += files.Count;

                if (progress != null)
                {
                    await progress.LogAsync(
                        "info",
                        $"Чанк {bundleId}: {files.Count} файлов, {zipInfo.Length / 1024} КБ",
                        ct);
                }
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }

        if (bundledFiles > 0)
        {
            _logger.LogInformation(
                "Packed build {BuildId}: {Files} files into {Bundles} chunks ({SourceBytes} -> {BundleBytes} bytes)",
                build.BuildId, bundledFiles, manifest.Bundles.Count, sourceBytes, bundleBytes);
        }

        return new BundlePackResult(
            manifest.Bundles.Count, bundledFiles, sourceBytes, bundleBytes);
    }

    /// <summary>Re-packs an existing completed build in a background worker.</summary>
    public async Task<BundlePackResult?> RepackBuildAsync(
        long buildInstanceId,
        CancellationToken ct = default)
    {
        await _repackLock.WaitAsync(ct);
        try
        {
            var build = await _context.BuildInstances
                .Include(b => b.Files)
                .FirstOrDefaultAsync(b => b.Id == buildInstanceId, ct);

            if (build == null ||
                !string.Equals(build.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(build.ManifestJson))
            {
                return null;
            }

            ClientManifestResponse? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<ClientManifestResponse>(
                    build.ManifestJson, ManifestJsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Cannot repack build {BuildId}: invalid manifest", build.BuildId);
                return null;
            }

            if (manifest == null)
                return null;

            var localDir = Path.Combine(
                _config["Build:RootPath"] ?? "builds", build.BuildId);

            // Repacking through the S3 API would mean thousands of small GETs and would
            // compete with client traffic on a small VPS. Only repack while the original
            // build directory is still on local disk.
            if (!Directory.Exists(localDir))
            {
                _logger.LogWarning(
                    "Skipping repack for build {BuildId}: local build directory {Dir} is missing.",
                    build.BuildId, localDir);
                return null;
            }

            var result = await PackAsync(build, manifest, localDir, null, ct);
            build.ManifestJson = JsonSerializer.Serialize(manifest, ManifestJsonOptions);
            build.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Repacked build {BuildId}: {Bundles} bundles, {Files} files",
                build.BuildId, result.Bundles, result.BundledFiles);

            return result;
        }
        finally
        {
            _repackLock.Release();
        }
    }

    internal static List<List<ClientManifestFile>> BuildPlans(
        IReadOnlyList<ClientManifestFile> files,
        long targetBytes,
        long maxFileBytes,
        int minFiles)
    {
        var plans = new List<List<ClientManifestFile>>();

        var groups = files
            .Where(f => f.Size >= 0 && f.Size <= maxFileBytes)
            .GroupBy(f => FirstSegment(f.Path), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var current = new List<ClientManifestFile>();
            var currentBytes = 0L;

            foreach (var file in group.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                if (current.Count > 0 && currentBytes + file.Size > targetBytes)
                {
                    AddPlan(plans, current, minFiles);
                    current = new List<ClientManifestFile>();
                    currentBytes = 0;
                }

                current.Add(file);
                currentBytes += Math.Max(0, file.Size);
            }

            AddPlan(plans, current, minFiles);
        }

        return plans;
    }

    private static void AddPlan(
        List<List<ClientManifestFile>> plans,
        List<ClientManifestFile> files,
        int minFiles)
    {
        if (files.Count >= minFiles)
            plans.Add(files);
    }

    private static string FirstSegment(string path)
    {
        var slash = path.IndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private async Task WriteZipAsync(
        BuildInstance build,
        IReadOnlyList<ClientManifestFile> files,
        IReadOnlyDictionary<string, BuildFile> dbByPath,
        string? localBuildDir,
        string tempRoot,
        string zipPath,
        CancellationToken ct)
    {
        await using var zipStream = new FileStream(
            zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);

        for (var index = 0; index < files.Count; index++)
        {
            var file = files[index];
            var (sourcePath, temporary) = await ResolveSourceAsync(
                build, file, index, dbByPath, localBuildDir, tempRoot, ct);

            try
            {
                var entry = archive.CreateEntry(file.Path, CompressionLevelFor(file.Path));
                await using var entryStream = entry.Open();
                await using var sourceStream = new FileStream(
                    sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                await sourceStream.CopyToAsync(entryStream, 81920, ct);
            }
            finally
            {
                if (temporary)
                    TryDeleteFile(sourcePath);
            }
        }
    }

    private async Task<(string Path, bool Temporary)> ResolveSourceAsync(
        BuildInstance build,
        ClientManifestFile file,
        int index,
        IReadOnlyDictionary<string, BuildFile> dbByPath,
        string? localBuildDir,
        string tempRoot,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(localBuildDir))
        {
            try
            {
                var localPath = BuildPathSafety.ResolveUnderRoot(localBuildDir, file.Path);
                if (File.Exists(localPath))
                    return (localPath, false);
            }
            catch (BuildPathException)
            {
                // Fall through to S3; the manifest path will be validated elsewhere.
            }
        }

        if (!dbByPath.TryGetValue(file.Path, out var dbFile) ||
            string.IsNullOrWhiteSpace(dbFile.S3Key))
        {
            throw new InvalidOperationException(
                $"Cannot pack {file.Path}: local file and S3 key are both unavailable.");
        }

        var safeName = Path.GetFileName(file.Path);
        var tempPath = Path.Combine(
            tempRoot, "sources", build.BuildId, $"{index:D4}-{safeName}");
        await _s3.DownloadFileAsync(dbFile.S3Key, tempPath, ct);
        return (tempPath, true);
    }

    private static CompressionLevel CompressionLevelFor(string path)
    {
        var extension = Path.GetExtension(path);
        return AlreadyCompressedExtensions.Contains(extension)
            ? CompressionLevel.NoCompression
            : CompressionLevel.Fastest;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
