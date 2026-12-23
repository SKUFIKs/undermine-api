using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services.Interfaces;

namespace UnderMineApi.Services;

/// <summary>
/// Manages the client download catalog: public cached view for the Telegram bot,
/// admin CRUD, S3 artifact uploads and optional GitHub Releases synchronization.
/// All authorization decisions are made by the controllers; this service validates
/// input, persists changes, writes audits and refreshes the config cache.
/// </summary>
public class ClientDownloadService
{
    public const long MaxUploadBytes = 1L * 1024 * 1024 * 1024;
    public const string GitHubHttpClientName = "ClientDownloadsGitHub";
    public const int MaxNotesLength = 4000;
    private const string GitHubReleasesUrl =
        "https://api.github.com/repos/SKUFIKs/undermine-launcher/releases?per_page=50";

    private readonly AppDbContext _context;
    private readonly S3StorageService _s3;
    private readonly ConfigCacheService _cache;
    private readonly AdminAuditService _audit;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<ClientDownloadService> _logger;
    private readonly IAccessGateService? _accessGate;
    private readonly CleanBuildArchiveService? _cleanBuilds;

    public ClientDownloadService(
        AppDbContext context,
        S3StorageService s3,
        ConfigCacheService cache,
        AdminAuditService audit,
        IHttpClientFactory httpClientFactory,
        IHostEnvironment environment,
        ILogger<ClientDownloadService> logger,
        IAccessGateService? accessGate = null,
        CleanBuildArchiveService? cleanBuilds = null)
    {
        _context = context;
        _s3 = s3;
        _cache = cache;
        _audit = audit;
        _httpClientFactory = httpClientFactory;
        _environment = environment;
        _logger = logger;
        _accessGate = accessGate;
        _cleanBuilds = cleanBuilds;
    }

    public Task<ClientDownloadsDto> GetPublicCatalogAsync(CancellationToken ct = default) =>
        GetPublicCatalogAsync(telegramId: null, ct);

    public async Task<ClientDownloadsDto> GetPublicCatalogAsync(
        long? telegramId,
        CancellationToken ct = default)
    {
        var launcherAllowed = true;
        var cleanBuildsAllowed = true;
        if (_accessGate is { IsEnabled: true })
        {
            var launcherAccess = await _accessGate.CheckAsync(
                userId: null,
                telegramId: telegramId is > 0 ? telegramId : null,
                requiredScope: UserPermissions.DownloadLauncher,
                ct);
            var cleanAccess = await _accessGate.CheckAsync(
                userId: null,
                telegramId: telegramId is > 0 ? telegramId : null,
                requiredScope: UserPermissions.DownloadBuilds,
                ct);
            launcherAllowed = launcherAccess.Allowed;
            cleanBuildsAllowed = cleanAccess.Allowed;
            if (!launcherAllowed && !cleanBuildsAllowed)
            {
                return new ClientDownloadsDto
                {
                    Enabled = _cache.ClientDownloadsEnabled,
                    DisabledMessage = _accessGate.Message,
                    AccessGateBlocked = true
                };
            }
        }

        var enabled = _cache.ClientDownloadsEnabled;
        var disabledMessage = string.IsNullOrWhiteSpace(_cache.ClientDownloadsDisabledMessage)
            ? ClientDownloadDefaults.DefaultDisabledMessage
            : _cache.ClientDownloadsDisabledMessage;

        var catalog = new ClientDownloadsDto
        {
            Enabled = enabled,
            DisabledMessage = disabledMessage,
            AccessGateBlocked = false
        };

        if (!enabled)
            return catalog;

        var allowHttp = _environment.IsDevelopment();
        if (launcherAllowed)
        {
            var platforms = _cache.CachedDownloadArtifacts
                .Where(a =>
                    a.IsEnabled &&
                    ClientDownloadDefaults.IsKnownVariant(a.Platform, a.Variant) &&
                    TryValidateDownloadUrl(a.DownloadUrl, allowHttp, out _))
                .GroupBy(a => a.Platform, StringComparer.Ordinal)
                .OrderBy(g => ClientDownloadDefaults.PlatformRank(g.Key))
                .ThenBy(g => g.Key, StringComparer.Ordinal);

            foreach (var group in platforms)
            {
                var ordered = group
                    .OrderBy(a => a.SortOrder)
                    .ThenBy(a => a.Id)
                    .ToList();

                var notes = ordered
                    .Select(a => a.Notes?.Trim())
                    .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

                var platform = new ClientDownloadPlatformDto
                {
                    Platform = group.Key,
                    Notes = notes,
                    Artifacts = ordered.Select(a => new ClientDownloadArtifactDto
                    {
                        Variant = a.Variant,
                        Title = string.IsNullOrWhiteSpace(a.Title) ? DefaultTitle(a.Variant) : a.Title,
                        Version = a.Version,
                        DownloadUrl = a.DownloadUrl.Trim(),
                        MirrorUrl = TryValidateDownloadUrl(a.MirrorUrl, allowHttp, out var mirror) ? mirror : null,
                        FileName = a.FileName,
                        SizeBytes = a.SizeBytes,
                        Sha256 = a.Sha256
                    }).ToList()
                };

                catalog.Platforms.Add(platform);
            }
        }

        if (enabled && _cache.CleanBuildDownloadsEnabled && cleanBuildsAllowed && _cleanBuilds != null)
        {
            try
            {
                var archives = await _cleanBuilds.ListActiveAsync(ct);
                var artifacts = new List<ClientDownloadArtifactDto>();
                foreach (var archive in archives)
                {
                    if (!archive.DistributionEnabled ||
                        !string.Equals(archive.Status, "ready", StringComparison.OrdinalIgnoreCase) ||
                        !TryValidateDownloadUrl(archive.DirectUrl, allowHttp, out var directUrl))
                    {
                        continue;
                    }

                    var title = string.IsNullOrWhiteSpace(archive.ServerName)
                        ? $"Server {archive.ServerId}"
                        : archive.ServerName.Trim();
                    var version = !string.IsNullOrWhiteSpace(archive.BuildName)
                        ? archive.BuildName.Trim()
                        : archive.GameVersion;
                    artifacts.Add(new ClientDownloadArtifactDto
                    {
                        Variant = "clean_archive",
                        Title = title,
                        Version = version,
                        DownloadUrl = directUrl,
                        FileName = archive.FileName,
                        SizeBytes = archive.SizeBytes,
                        Sha256 = archive.Sha256,
                        DescriptionHtml = archive.DescriptionHtml,
                        ServerName = archive.ServerName,
                        BuildName = archive.BuildName,
                        GameVersion = archive.GameVersion,
                        LoaderType = archive.LoaderType,
                        LoaderVersion = archive.LoaderVersion
                    });
                }

                if (artifacts.Count > 0)
                {
                    catalog.Platforms.Add(new ClientDownloadPlatformDto
                    {
                        Platform = ClientDownloadDefaults.CleanBuildPlatform,
                        Notes = "Чистые сборки для сторонних лаунчеров.",
                        Artifacts = artifacts
                    });
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to add clean build archives to the download catalog");
            }
        }

        return catalog;
    }

    public async Task<ClientDownloadsAdminDto> GetAdminCatalogAsync(CancellationToken ct = default)
    {
        var settings = await ReadSettingsAsync(ct);
        var artifacts = await _context.ClientDownloadArtifacts
            .AsNoTracking()
            .ToListAsync(ct);

        return new ClientDownloadsAdminDto
        {
            Enabled = settings.Enabled,
            CleanBuildDownloadsEnabled = settings.CleanBuildDownloadsEnabled,
            DisabledMessage = settings.DisabledMessage,
            Artifacts = artifacts
                .OrderBy(a => ClientDownloadDefaults.PlatformRank(a.Platform))
                .ThenBy(a => a.Platform, StringComparer.Ordinal)
                .ThenBy(a => a.SortOrder)
                .ThenBy(a => a.Id)
                .Select(ToAdminDto)
                .ToList()
        };
    }

    public Task<TelegramAdminDownloadsStatusDto> GetTelegramAdminStatusAsync(CancellationToken ct = default)
    {
        var status = new TelegramAdminDownloadsStatusDto
        {
            Enabled = _cache.ClientDownloadsEnabled,
            CleanBuildDownloadsEnabled = _cache.CleanBuildDownloadsEnabled,
            DisabledMessage = string.IsNullOrWhiteSpace(_cache.ClientDownloadsDisabledMessage)
                ? ClientDownloadDefaults.DefaultDisabledMessage
                : _cache.ClientDownloadsDisabledMessage,
            ActivePlatformsCount = CountActivePlatforms(_cache.CachedDownloadArtifacts)
        };

        return Task.FromResult(status);
    }

    public async Task<ClientDownloadsSettingsDto> UpdateSettingsAsync(
        bool enabled,
        string? disabledMessage,
        string actor,
        bool viaTelegram,
        bool? cleanBuildDownloadsEnabled = null,
        CancellationToken ct = default)
    {
        string? normalizedMessage = null;
        if (disabledMessage != null)
        {
            normalizedMessage = disabledMessage.Trim();
            if (normalizedMessage.Length > ClientDownloadDefaults.MaxDisabledMessageLength)
            {
                throw new ClientDownloadException(
                    StatusCodes.Status400BadRequest,
                    "INVALID_MESSAGE",
                    $"disabledMessage must be at most {ClientDownloadDefaults.MaxDisabledMessageLength} characters.");
            }
        }

        var enabledSetting = await _context.GlobalSettings
            .FirstOrDefaultAsync(s => s.Key == ClientDownloadDefaults.EnabledSettingKey, ct);

        if (enabledSetting == null)
        {
            _context.GlobalSettings.Add(new GlobalSetting
            {
                Key = ClientDownloadDefaults.EnabledSettingKey,
                Value = enabled ? "true" : "false"
            });
        }
        else
        {
            enabledSetting.Value = enabled ? "true" : "false";
        }

        if (normalizedMessage != null)
        {
            var messageSetting = await _context.GlobalSettings
                .FirstOrDefaultAsync(s => s.Key == ClientDownloadDefaults.DisabledMessageSettingKey, ct);

            if (messageSetting == null)
            {
                _context.GlobalSettings.Add(new GlobalSetting
                {
                    Key = ClientDownloadDefaults.DisabledMessageSettingKey,
                    Value = normalizedMessage
                });
            }
            else
            {
                messageSetting.Value = normalizedMessage;
            }
        }

        if (cleanBuildDownloadsEnabled.HasValue)
        {
            var cleanBuildsSetting = await _context.GlobalSettings
                .FirstOrDefaultAsync(
                    s => s.Key == ClientDownloadDefaults.CleanBuildDownloadsEnabledSettingKey,
                    ct);
            if (cleanBuildsSetting == null)
            {
                _context.GlobalSettings.Add(new GlobalSetting
                {
                    Key = ClientDownloadDefaults.CleanBuildDownloadsEnabledSettingKey,
                    Value = cleanBuildDownloadsEnabled.Value ? "true" : "false"
                });
            }
            else
            {
                cleanBuildsSetting.Value = cleanBuildDownloadsEnabled.Value ? "true" : "false";
            }
        }

        await _context.SaveChangesAsync(ct);
        var settings = await ReadSettingsAsync(ct);

        await _audit.LogAsync(
            NormalizeActor(actor),
            "set_client_downloads",
            "global_settings",
            null,
            $"via={Via(viaTelegram)}; enabled={settings.Enabled.ToString().ToLowerInvariant()}; cleanBuildDownloadsEnabled={settings.CleanBuildDownloadsEnabled.ToString().ToLowerInvariant()}; disabledMessageChars={settings.DisabledMessage.Length}",
            ct);

        await _cache.RefreshAndNotifyAsync(ct);
        return settings;
    }

    public async Task<ClientDownloadArtifactAdminDto> UpsertArtifactAsync(
        ClientDownloadArtifactUpsertDto request,
        string actor,
        CancellationToken ct = default)
    {
        var platform = (request.Platform ?? string.Empty).Trim().ToLowerInvariant();
        var variant = (request.Variant ?? string.Empty).Trim().ToLowerInvariant();

        if (!ClientDownloadDefaults.IsKnownPlatform(platform))
            throw Invalid("INVALID_PLATFORM", "Unknown download platform.");

        if (!ClientDownloadDefaults.IsKnownVariant(platform, variant))
            throw Invalid("INVALID_VARIANT", "Unknown artifact variant for this platform.");

        var title = (request.Title ?? string.Empty).Trim();
        if (title.Length == 0 || title.Length > 80)
            throw Invalid("INVALID_TITLE", "Title is required and must be at most 80 characters.");

        var version = (request.Version ?? string.Empty).Trim();
        if (version.Length == 0 || version.Length > 64)
            throw Invalid("INVALID_VERSION", "Version is required and must be at most 64 characters.");

        var downloadUrl = ValidateInputUrl(request.DownloadUrl, "downloadUrl");
        var mirrorUrl = string.IsNullOrWhiteSpace(request.MirrorUrl)
            ? null
            : ValidateInputUrl(request.MirrorUrl, "mirrorUrl");

        var notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        if (notes is { Length: > MaxNotesLength })
            throw Invalid("INVALID_NOTES", $"Notes must be at most {MaxNotesLength} characters.");

        var artifact = await _context.ClientDownloadArtifacts
            .FirstOrDefaultAsync(a => a.Platform == platform && a.Variant == variant, ct);

        var isNew = artifact == null;
        if (artifact == null)
        {
            artifact = new ClientDownloadArtifact
            {
                Platform = platform,
                Variant = variant
            };
            _context.ClientDownloadArtifacts.Add(artifact);
        }

        artifact.Title = title;
        artifact.Version = version;
        artifact.DownloadUrl = downloadUrl;
        artifact.MirrorUrl = mirrorUrl;
        artifact.Notes = notes;
        artifact.IsEnabled = request.IsEnabled;
        artifact.SortOrder = request.SortOrder;
        artifact.UpdatedAt = DateTimeOffset.UtcNow;
        artifact.UpdatedBy = NormalizeActor(actor);

        await _context.SaveChangesAsync(ct);

        await _audit.LogAsync(
            NormalizeActor(actor),
            "update_download_artifact",
            "client_download_artifact",
            artifact.Id,
            $"via=web; platform={platform}; variant={variant}; action={(isNew ? "create" : "update")}; enabled={artifact.IsEnabled.ToString().ToLowerInvariant()}",
            ct);

        await _cache.RefreshAndNotifyAsync(ct);
        return ToAdminDto(artifact);
    }

    public async Task<ClientDownloadArtifactAdminDto> UploadArtifactAsync(
        int id,
        IFormFile? file,
        string actor,
        CancellationToken ct = default)
    {
        if (file == null || file.Length <= 0)
            throw new ClientDownloadException(
                StatusCodes.Status400BadRequest,
                "FILE_REQUIRED",
                "No file was uploaded.");

        if (file.Length > MaxUploadBytes)
            throw new ClientDownloadException(
                StatusCodes.Status413PayloadTooLarge,
                "FILE_TOO_LARGE",
                $"Uploads are limited to {MaxUploadBytes / 1024 / 1024} MB.");

        var artifact = await _context.ClientDownloadArtifacts
            .FirstOrDefaultAsync(a => a.Id == id, ct);

        if (artifact == null)
            throw new ClientDownloadException(
                StatusCodes.Status404NotFound,
                "ARTIFACT_NOT_FOUND",
                "Download artifact not found.");

        var safeFileName = SanitizeFileName(file.FileName);
        var tempPath = Path.Combine(
            Path.GetTempPath(),
            $"undermine-download-{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var target = File.Create(tempPath))
            {
                await file.CopyToAsync(target, ct);
            }

            var sizeBytes = new FileInfo(tempPath).Length;
            if (sizeBytes <= 0)
                throw new ClientDownloadException(
                    StatusCodes.Status400BadRequest,
                    "FILE_REQUIRED",
                    "The uploaded file is empty.");

            var sha256 = await ComputeSha256Async(tempPath, ct);
            var newKey = $"{ClientDownloadDefaults.S3Prefix}{artifact.Platform}/{artifact.Variant}/{safeFileName}";
            var oldKey = artifact.S3Key;

            // Upload first: the existing DB row and old object stay intact if S3 rejects the upload.
            await _s3.UploadFileAsync(tempPath, newKey, sha256, ct);

            artifact.S3Key = newKey;
            artifact.FileName = safeFileName;
            artifact.SizeBytes = sizeBytes;
            artifact.Sha256 = sha256;
            artifact.DownloadUrl = _s3.GetPublicUrl(newKey);
            artifact.UpdatedAt = DateTimeOffset.UtcNow;
            artifact.UpdatedBy = NormalizeActor(actor);

            await _context.SaveChangesAsync(ct);

            // Remove the superseded object only after the database update succeeded.
            if (!string.IsNullOrEmpty(oldKey) &&
                !string.Equals(oldKey, newKey, StringComparison.Ordinal) &&
                oldKey.StartsWith(ClientDownloadDefaults.S3Prefix, StringComparison.Ordinal))
            {
                try
                {
                    await _s3.RemoveFileIfUnusedAsync(oldKey, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Failed to remove superseded download object after upload");
                }
            }

            await _audit.LogAsync(
                NormalizeActor(actor),
                "update_download_artifact",
                "client_download_artifact",
                artifact.Id,
                $"via=web; platform={artifact.Platform}; variant={artifact.Variant}; action=upload; sizeBytes={sizeBytes}; sha256={sha256}",
                ct);

            await _cache.RefreshAndNotifyAsync(ct);
            return ToAdminDto(artifact);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to delete temporary download upload file");
            }
        }
    }

    public async Task DeleteArtifactAsync(int id, string actor, CancellationToken ct = default)
    {
        var artifact = await _context.ClientDownloadArtifacts
            .FirstOrDefaultAsync(a => a.Id == id, ct);

        if (artifact == null)
            throw new ClientDownloadException(
                StatusCodes.Status404NotFound,
                "ARTIFACT_NOT_FOUND",
                "Download artifact not found.");

        var s3Key = artifact.S3Key;
        var platform = artifact.Platform;
        var variant = artifact.Variant;

        _context.ClientDownloadArtifacts.Remove(artifact);
        await _context.SaveChangesAsync(ct);

        if (!string.IsNullOrEmpty(s3Key) &&
            s3Key.StartsWith(ClientDownloadDefaults.S3Prefix, StringComparison.Ordinal))
        {
            await _s3.RemoveFileIfUnusedAsync(s3Key, ct);
        }

        await _audit.LogAsync(
            NormalizeActor(actor),
            "update_download_artifact",
            "client_download_artifact",
            id,
            $"via=web; platform={platform}; variant={variant}; action=delete",
            ct);

        await _cache.RefreshAndNotifyAsync(ct);
    }

    public async Task<GitHubSyncResultDto> SyncFromGitHubAsync(
        bool includePrerelease,
        string actor,
        CancellationToken ct = default)
    {
        List<GitHubRelease>? releases;
        try
        {
            var client = _httpClientFactory.CreateClient(GitHubHttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, GitHubReleasesUrl);
            request.Headers.UserAgent.ParseAdd("UnderMineApi/1.0");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new ClientDownloadException(
                    StatusCodes.Status502BadGateway,
                    "GITHUB_RELEASE_NOT_FOUND",
                    "Launcher releases are unavailable (the repository may be private).");
            }

            if ((int)response.StatusCode == 403 || response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new ClientDownloadException(
                    StatusCodes.Status429TooManyRequests,
                    "GITHUB_RATE_LIMITED",
                    "GitHub API rate limit exceeded. Try again later.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ClientDownloadException(
                    StatusCodes.Status502BadGateway,
                    "GITHUB_UNAVAILABLE",
                    "GitHub Releases returned an unexpected response.");
            }

            await using var content = await response.Content.ReadAsStreamAsync(ct);
            releases = await JsonSerializer.DeserializeAsync<List<GitHubRelease>>(content, cancellationToken: ct);
        }
        catch (ClientDownloadException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ClientDownloadException(
                StatusCodes.Status504GatewayTimeout,
                "GITHUB_TIMEOUT",
                "GitHub API request timed out.");
        }
        catch (JsonException)
        {
            throw new ClientDownloadException(
                StatusCodes.Status502BadGateway,
                "GITHUB_INVALID_RESPONSE",
                "GitHub Releases returned an unexpected response.");
        }
        catch (HttpRequestException)
        {
            throw new ClientDownloadException(
                StatusCodes.Status502BadGateway,
                "GITHUB_UNAVAILABLE",
                "Could not reach GitHub Releases.");
        }

        if (releases == null || releases.Count == 0)
        {
            throw new ClientDownloadException(
                StatusCodes.Status404NotFound,
                "GITHUB_RELEASE_NOT_FOUND",
                "No launcher release was found.");
        }

        var release = releases.FirstOrDefault(r =>
            !r.Draft && (includePrerelease || !r.Prerelease));

        if (release == null)
        {
            throw new ClientDownloadException(
                StatusCodes.Status404NotFound,
                "GITHUB_RELEASE_NOT_FOUND",
                includePrerelease
                    ? "No launcher release was found."
                    : "No stable launcher release was found.");
        }

        var tag = (release.TagName ?? string.Empty).Trim();
        if (tag.Length == 0)
        {
            throw new ClientDownloadException(
                StatusCodes.Status502BadGateway,
                "GITHUB_INVALID_RESPONSE",
                "The GitHub release has no tag name.");
        }

        if (tag.Length > 64)
            tag = tag[..64];

        var allowHttp = _environment.IsDevelopment();
        var existing = await _context.ClientDownloadArtifacts.ToListAsync(ct);
        var byKey = existing.ToDictionary(
            a => (a.Platform, a.Variant),
            a => a,
            new PlatformVariantComparer());

        var changed = new List<ClientDownloadArtifact>();
        var createdCount = 0;
        var updatedCount = 0;

        foreach (var mapping in GitHubAssetMappings)
        {
            var asset = release.Assets?.FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a.Name) &&
                a.Name.StartsWith("undermine-launcher-", StringComparison.OrdinalIgnoreCase) &&
                a.Name.EndsWith(mapping.Suffix, StringComparison.OrdinalIgnoreCase));

            if (asset == null)
                continue;

            if (!TryValidateDownloadUrl(asset.BrowserDownloadUrl, allowHttp, out var url))
            {
                _logger.LogWarning(
                    "Ignoring GitHub release asset with an invalid URL: {Platform}/{Variant}",
                    mapping.Platform,
                    mapping.Variant);
                continue;
            }

            var key = (mapping.Platform, mapping.Variant);
            if (byKey.TryGetValue(key, out var artifact))
            {
                artifact.Version = tag;
                artifact.DownloadUrl = url;
                artifact.FileName = Truncate(asset.Name, 255);
                artifact.SizeBytes = asset.Size > 0 ? asset.Size : artifact.SizeBytes;
                artifact.Sha256 = ParseSha256Digest(asset.Digest);
                artifact.UpdatedAt = DateTimeOffset.UtcNow;
                artifact.UpdatedBy = NormalizeActor(actor);
                updatedCount++;
            }
            else
            {
                artifact = new ClientDownloadArtifact
                {
                    Platform = mapping.Platform,
                    Variant = mapping.Variant,
                    Title = mapping.DefaultTitle,
                    Version = tag,
                    DownloadUrl = url,
                    FileName = Truncate(asset.Name, 255),
                    SizeBytes = asset.Size > 0 ? asset.Size : null,
                    Sha256 = ParseSha256Digest(asset.Digest),
                    IsEnabled = false,
                    SortOrder = DefaultSortOrder(mapping.Variant),
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UpdatedBy = NormalizeActor(actor)
                };
                _context.ClientDownloadArtifacts.Add(artifact);
                byKey[key] = artifact;
                createdCount++;
            }

            changed.Add(artifact);
        }

        if (changed.Count > 0)
            await _context.SaveChangesAsync(ct);

        await _audit.LogAsync(
            NormalizeActor(actor),
            "update_download_artifact",
            "client_download_catalog",
            null,
            $"via=web; action=sync_github; release={tag}; created={createdCount}; updated={updatedCount}",
            ct);

        await _cache.RefreshAndNotifyAsync(ct);

        return new GitHubSyncResultDto
        {
            Tag = tag,
            Name = release.Name,
            Prerelease = release.Prerelease,
            Created = createdCount,
            Updated = updatedCount,
            Artifacts = changed.Select(ToAdminDto).ToList()
        };
    }

    private async Task<ClientDownloadsSettingsDto> ReadSettingsAsync(CancellationToken ct)
    {
        var settings = await _context.GlobalSettings
            .AsNoTracking()
            .Where(s => s.Key == ClientDownloadDefaults.EnabledSettingKey ||
                        s.Key == ClientDownloadDefaults.DisabledMessageSettingKey ||
                        s.Key == ClientDownloadDefaults.CleanBuildDownloadsEnabledSettingKey)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);

        var enabled = settings.TryGetValue(ClientDownloadDefaults.EnabledSettingKey, out var enabledValue) &&
                      string.Equals(enabledValue, "true", StringComparison.OrdinalIgnoreCase);

        var disabledMessage = settings.TryGetValue(ClientDownloadDefaults.DisabledMessageSettingKey, out var message)
            ? message
            : ClientDownloadDefaults.DefaultDisabledMessage;
        var cleanBuildDownloadsEnabled = !settings.TryGetValue(
            ClientDownloadDefaults.CleanBuildDownloadsEnabledSettingKey,
            out var cleanBuildValue) ||
            !bool.TryParse(cleanBuildValue, out var parsedCleanBuildValue) ||
            parsedCleanBuildValue;

        return new ClientDownloadsSettingsDto
        {
            Enabled = enabled,
            CleanBuildDownloadsEnabled = cleanBuildDownloadsEnabled,
            DisabledMessage = disabledMessage
        };
    }

    private int CountActivePlatforms(IEnumerable<ClientDownloadArtifact> artifacts)
    {
        var allowHttp = _environment.IsDevelopment();
        return artifacts
            .Where(a =>
                a.IsEnabled &&
                ClientDownloadDefaults.IsKnownVariant(a.Platform, a.Variant) &&
                TryValidateDownloadUrl(a.DownloadUrl, allowHttp, out _))
            .Select(a => a.Platform)
            .Distinct(StringComparer.Ordinal)
            .Count();
    }

    private string ValidateInputUrl(string? value, string fieldName)
    {
        if (!TryValidateDownloadUrl(value, _environment.IsDevelopment(), out var normalized))
        {
            throw new ClientDownloadException(
                StatusCodes.Status400BadRequest,
                "INVALID_URL",
                $"{fieldName} must be an absolute https:// URL without credentials.");
        }

        return normalized;
    }

    internal static bool TryValidateDownloadUrl(string? value, bool allowHttp, out string normalized)
    {
        normalized = string.Empty;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (trimmed.Length > 1000)
            return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo) || string.IsNullOrWhiteSpace(uri.Host))
            return false;

        var validScheme = uri.Scheme == Uri.UriSchemeHttps ||
                          (allowHttp && uri.Scheme == Uri.UriSchemeHttp);
        if (!validScheme)
            return false;

        normalized = trimmed;
        return true;
    }

    internal static string SanitizeFileName(string? raw)
    {
        var value = (raw ?? string.Empty).Replace('\\', '/');
        var slash = value.LastIndexOf('/');
        if (slash >= 0)
            value = value[(slash + 1)..];

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch <= 127)
            {
                if (char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' or '(' or ')' or '[' or ']' or '+')
                    builder.Append(ch);
                else if (ch == ' ')
                    builder.Append('_');
            }
            else if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
            }
        }

        var name = builder.ToString().Trim().TrimEnd('.');
        while (name.Contains("..", StringComparison.Ordinal))
            name = name.Replace("..", ".", StringComparison.Ordinal);

        if (string.IsNullOrWhiteSpace(name) || name == ".")
            name = "download.bin";

        if (name.Length > 180)
        {
            var extension = Path.GetExtension(name);
            if (extension.Length > 16)
                extension = string.Empty;

            var stem = Path.GetFileNameWithoutExtension(name);
            var maxStem = Math.Max(1, 180 - extension.Length);
            if (stem.Length > maxStem)
                stem = stem[..maxStem];

            name = (stem + extension).TrimEnd('.');
            if (string.IsNullOrWhiteSpace(name) || name == ".")
                name = "download.bin";
        }

        return name;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string? ParseSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
            return null;

        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var hex = digest[prefix.Length..].Trim().ToLowerInvariant();
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex : null;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static string NormalizeActor(string? actor)
    {
        var clean = LogSanitizer.Clean(actor).Trim();
        if (clean.Length == 0)
            clean = "system";
        return clean.Length <= 64 ? clean : clean[..64];
    }

    private static string Via(bool viaTelegram) => viaTelegram ? "telegram" : "web";

    private static ClientDownloadException Invalid(string code, string message) =>
        new(StatusCodes.Status400BadRequest, code, message);

    private static ClientDownloadArtifactAdminDto ToAdminDto(ClientDownloadArtifact a) => new()
    {
        Id = a.Id,
        Platform = a.Platform,
        Variant = a.Variant,
        Title = a.Title,
        Version = a.Version,
        DownloadUrl = a.DownloadUrl,
        MirrorUrl = a.MirrorUrl,
        S3Key = a.S3Key,
        FileName = a.FileName,
        SizeBytes = a.SizeBytes,
        Sha256 = a.Sha256,
        Notes = a.Notes,
        IsEnabled = a.IsEnabled,
        SortOrder = a.SortOrder,
        UpdatedAt = a.UpdatedAt,
        UpdatedBy = a.UpdatedBy
    };

    private static string DefaultTitle(string variant) => variant switch
    {
        "setup_exe" => "Скачать Setup.exe",
        "setup_msi" => "Скачать Setup.msi",
        "portable_zip" => "Скачать Portable.zip",
        "pkg" => "Скачать .pkg",
        "appimage" => "Скачать .AppImage",
        "archive" => "Скачать сборку",
        _ => "Скачать"
    };

    private static int DefaultSortOrder(string variant) => variant switch
    {
        "setup_exe" => 10,
        "setup_msi" => 20,
        "portable_zip" => 30,
        "pkg" => 10,
        "appimage" => 10,
        "archive" => 10,
        _ => 0
    };

    private static readonly GitHubAssetMapping[] GitHubAssetMappings =
    {
        new("windows", "setup_exe", "-win-x64-setup.exe", "Скачать Setup.exe"),
        new("windows", "setup_msi", "-win-x64-setup.msi", "Скачать Setup.msi"),
        new("windows", "portable_zip", "-win-x64-portable.zip", "Скачать Portable.zip"),
        new("linux", "appimage", "-linux-x64.AppImage", "Скачать .AppImage"),
        new("macos_arm64", "pkg", "-osx-arm64-setup.pkg", "Скачать .pkg"),
        new("macos_arm64", "portable_zip", "-osx-arm64-portable.zip", "Скачать Portable.zip"),
        new("macos_x64", "pkg", "-osx-x64-setup.pkg", "Скачать .pkg"),
        new("macos_x64", "portable_zip", "-osx-x64-portable.zip", "Скачать Portable.zip")
    };

    private sealed record GitHubAssetMapping(
        string Platform,
        string Variant,
        string Suffix,
        string DefaultTitle);

    private sealed class PlatformVariantComparer : IEqualityComparer<(string Platform, string Variant)>
    {
        public bool Equals((string Platform, string Variant) x, (string Platform, string Variant) y) =>
            string.Equals(x.Platform, y.Platform, StringComparison.Ordinal) &&
            string.Equals(x.Variant, y.Variant, StringComparison.Ordinal);

        public int GetHashCode((string Platform, string Variant) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Platform),
                StringComparer.Ordinal.GetHashCode(obj.Variant));
    }

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }

        [JsonPropertyName("draft")]
        public bool Draft { get; set; }

        [JsonPropertyName("assets")]
        public List<GitHubAsset> Assets { get; set; } = new();
    }

    private sealed class GitHubAsset
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; set; } = string.Empty;

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("digest")]
        public string? Digest { get; set; }
    }
}

public sealed class ClientDownloadException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }

    public ClientDownloadException(int statusCode, string errorCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }
}
