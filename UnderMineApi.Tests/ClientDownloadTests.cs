using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Controllers;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;
using Xunit;

namespace UnderMineApi.Tests;

public class ClientDownloadTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;
    private readonly AppDbContext _context;
    private readonly FakeS3Storage _s3 = new();
    private readonly ConfigCacheService _cache;
    private readonly AdminAuditService _audit;
    private readonly FakeAccessService _access = new();

    public ClientDownloadTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        _provider = services.BuildServiceProvider();

        _context = _provider.GetRequiredService<AppDbContext>();
        _context.Database.EnsureCreated();

        _cache = new ConfigCacheService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ConfigCacheService>.Instance);

        _audit = new AdminAuditService(
            _context,
            NullLogger<AdminAuditService>.Instance,
            new HttpContextAccessor());
    }

    public void Dispose()
    {
        _context.Dispose();
        _provider.Dispose();
        _connection.Dispose();
    }

    private ClientDownloadService CreateService(
        string environmentName = "Production",
        HttpMessageHandler? handler = null,
        string actor = "admin",
        IAccessGateService? accessGate = null,
        CleanBuildArchiveService? cleanBuilds = null)
    {
        _ = actor;
        return new ClientDownloadService(
            _context,
            _s3,
            _cache,
            _audit,
            new StubHttpClientFactory(handler ?? new JsonHandler("[]")),
            new TestHostEnvironment(environmentName),
            NullLogger<ClientDownloadService>.Instance,
            accessGate,
            cleanBuilds);
    }

    private async Task<(CleanBuildArchiveService Service, long ServerId, string TempRoot)> SeedReadyCleanArchiveAsync(
        string serverName = "UnderMine Create(dev-server)")
    {
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "undermine-client-download-tests-" + Guid.NewGuid().ToString("N"));
        var buildRoot = Path.Combine(tempRoot, "builds");
        var buildId = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var modBytes = Encoding.UTF8.GetBytes("mod-bytes");
        var modPath = Path.Combine(buildRoot, buildId, "mods", "mod.jar");
        Directory.CreateDirectory(Path.GetDirectoryName(modPath)!);
        await File.WriteAllBytesAsync(modPath, modBytes);

        var build = new BuildInstance
        {
            Name = "Fast MC",
            McVersion = "1.21.1",
            LoaderType = "neoforge",
            LoaderVersion = "21.1.1",
            Status = "completed",
            BuildId = buildId,
            ManifestJson = "{}",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow
        };
        _context.BuildInstances.Add(build);
        await _context.SaveChangesAsync();

        _context.BuildFiles.Add(new BuildFile
        {
            BuildInstanceId = build.Id,
            Path = "mods/mod.jar",
            Policy = SyncPolicy.ForceSync,
            Sha256 = Convert.ToHexString(SHA256.HashData(modBytes)).ToLowerInvariant(),
            Size = modBytes.LongLength,
            S3Key = $"builds/{buildId}/mods/mod.jar"
        });
        var server = new ServerManifest
        {
            ServerName = serverName,
            LoaderType = "neoforge",
            AppVersion = "1.21.1",
            IpAddress = "127.0.0.1",
            IsActive = true,
            BuildId = buildId,
            Config = new ServerConfigDetails { TypeVersion = "21.1.1" }
        };
        _context.ServerManifests.Add(server);
        await _context.SaveChangesAsync();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Build:RootPath"] = buildRoot,
                ["S3:Bucket"] = "test-bucket",
                ["S3:CdnBaseUrl"] = "https://cdn.test",
                ["S3:Endpoint"] = "http://127.0.0.1:9000",
                ["S3:AccessKey"] = "test",
                ["S3:SecretKey"] = "test",
                ["S3:UseSsl"] = "false"
            })
            .Build();
        var service = new CleanBuildArchiveService(
            _context,
            new BuildLinkService(_context),
            _s3,
            config,
            NullLogger<CleanBuildArchiveService>.Instance);

        var generated = await service.GenerateAsync(server.Id);
        Assert.Equal("ready", generated.Status);
        Assert.NotNull(generated.DirectUrl);
        return (service, server.Id, tempRoot);
    }

    private static ClientDownloadArtifact Artifact(
        string platform,
        string variant,
        bool enabled = true,
        string url = "https://cdn.test/downloads/file.bin",
        string? notes = null,
        int sortOrder = 0,
        string? s3Key = null,
        string? fileName = null,
        long? sizeBytes = null,
        string? sha256 = null) => new()
        {
            Platform = platform,
            Variant = variant,
            Title = "Download",
            Version = "v1.0.0",
            DownloadUrl = url,
            MirrorUrl = null,
            S3Key = s3Key,
            FileName = fileName,
            SizeBytes = sizeBytes,
            Sha256 = sha256,
            Notes = notes,
            IsEnabled = enabled,
            SortOrder = sortOrder,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = "test"
        };

    [Fact]
    public async Task PublicCatalog_WhenDisabled_ReturnsMessageAndNoPlatforms()
    {
        _context.ClientDownloadArtifacts.Add(Artifact("windows", "setup_exe"));
        await _context.SaveChangesAsync();
        await _cache.RefreshCacheAsync();

        var service = CreateService();
        var catalog = await service.GetPublicCatalogAsync();

        Assert.False(catalog.Enabled);
        Assert.Equal(ClientDownloadDefaults.DefaultDisabledMessage, catalog.DisabledMessage);
        Assert.Empty(catalog.Platforms);
    }

    [Fact]
    public async Task PublicCatalog_WhenEnabled_ReturnsOnlyEnabledValidArtifactsAndPlatformNotes()
    {
        _context.ClientDownloadArtifacts.AddRange(
            Artifact("windows", "setup_exe", notes: "  SmartScreen note  ", sortOrder: 10),
            Artifact("windows", "setup_msi", enabled: false, sortOrder: 20),
            Artifact("windows", "portable_zip", notes: "second note", sortOrder: 30),
            Artifact("macos_arm64", "pkg", url: "https://cdn.test/mac.pkg", notes: "  mac note  "),
            Artifact("linux", "appimage", url: "http://insecure.test/linux.AppImage"),
            Artifact("manual", "archive", enabled: false));
        await _context.SaveChangesAsync();
        await _cache.RefreshCacheAsync();

        var service = CreateService();
        await service.UpdateSettingsAsync(true, "Maintenance text", "admin", viaTelegram: false);

        var catalog = await service.GetPublicCatalogAsync();

        Assert.True(catalog.Enabled);
        Assert.Equal("Maintenance text", catalog.DisabledMessage);
        Assert.Equal(new[] { "windows", "macos_arm64" }, catalog.Platforms.Select(p => p.Platform));
        Assert.Equal("SmartScreen note", catalog.Platforms[0].Notes);
        Assert.Equal(new[] { "setup_exe", "portable_zip" }, catalog.Platforms[0].Artifacts.Select(a => a.Variant));
        Assert.Equal("mac note", catalog.Platforms[1].Notes);
    }

    [Fact]
    public async Task UpdateSettings_RejectsLongMessage_AndAuditsTelegramMarker()
    {
        var service = CreateService();

        var tooLong = await Assert.ThrowsAsync<ClientDownloadException>(() =>
            service.UpdateSettingsAsync(true, new string('x', 501), "admin", viaTelegram: true));
        Assert.Equal(400, tooLong.StatusCode);
        Assert.Equal("INVALID_MESSAGE", tooLong.ErrorCode);

        var settings = await service.UpdateSettingsAsync(
            false, "  Closed for update  ", "admin_user", viaTelegram: true);

        Assert.False(settings.Enabled);
        Assert.Equal("Closed for update", settings.DisabledMessage);
        Assert.False(_cache.ClientDownloadsEnabled);
        Assert.Equal("Closed for update", _cache.ClientDownloadsDisabledMessage);

        var audit = await _context.AdminAudits
            .AsNoTracking()
            .OrderByDescending(a => a.Id)
            .FirstAsync();
        Assert.Equal("admin_user", audit.Actor);
        Assert.Equal("set_client_downloads", audit.Action);
        Assert.StartsWith("via=telegram;", audit.Details);
        Assert.DoesNotContain("Closed for update", audit.Details);
    }

    [Fact]
    public async Task PublicCatalog_IncludesReadyCleanBuildArchives_AndHonorsCleanBuildsToggle()
    {
        var (cleanBuilds, serverId, tempRoot) = await SeedReadyCleanArchiveAsync();
        try
        {
            _context.ClientDownloadArtifacts.Add(Artifact("windows", "setup_exe"));
            _context.ServerManifests.Add(new ServerManifest
            {
                ServerName = "Server without build",
                LoaderType = "neoforge",
                AppVersion = "1.21.1",
                IpAddress = "127.0.0.1",
                IsActive = true,
                BuildId = string.Empty
            });
            await _context.SaveChangesAsync();

            var service = CreateService(cleanBuilds: cleanBuilds);
            var initial = await service.UpdateSettingsAsync(true, "Maintenance", "admin", viaTelegram: false);
            Assert.True(initial.CleanBuildDownloadsEnabled);
            Assert.True(_cache.CleanBuildDownloadsEnabled);

            var catalog = await service.GetPublicCatalogAsync();
            Assert.Contains(catalog.Platforms, p => p.Platform == "windows");
            var cleanPlatform = Assert.Single(catalog.Platforms, p => p.Platform == "clean_build");
            var artifact = Assert.Single(cleanPlatform.Artifacts);
            Assert.Equal("clean_archive", artifact.Variant);
            Assert.Equal("UnderMine Create(dev-server)", artifact.Title);
            Assert.Equal("Fast MC", artifact.Version);
            Assert.StartsWith("https://cdn.test/downloads/clean-builds/", artifact.DownloadUrl);
            Assert.EndsWith(".zip", artifact.FileName);
            Assert.NotNull(artifact.SizeBytes);
            Assert.NotNull(artifact.Sha256);
            Assert.Equal("UnderMine Create(dev-server)", artifact.ServerName);
            Assert.Equal("Fast MC", artifact.BuildName);
            Assert.Equal("1.21.1", artifact.GameVersion);
            Assert.Equal("neoforge", artifact.LoaderType);
            Assert.Equal("21.1.1", artifact.LoaderVersion);
            Assert.Contains("Название сборки: Fast MC", artifact.DescriptionHtml);
            Assert.Contains("Версия игры: 1.21.1", artifact.DescriptionHtml);
            Assert.Contains("Версия загрузчика: neoforge 21.1.1", artifact.DescriptionHtml);

            await cleanBuilds.UpdateDescriptionAsync(serverId, "<b>Edited description</b>");
            var editedCatalog = await service.GetPublicCatalogAsync();
            var editedPlatform = Assert.Single(editedCatalog.Platforms, p => p.Platform == "clean_build");
            Assert.Equal("<b>Edited description</b>", Assert.Single(editedPlatform.Artifacts).DescriptionHtml);
            await cleanBuilds.UpdateDescriptionAsync(serverId, null);

            var disabled = await service.UpdateSettingsAsync(
                true, "Maintenance", "admin", viaTelegram: false, cleanBuildDownloadsEnabled: false);
            Assert.False(disabled.CleanBuildDownloadsEnabled);
            Assert.False(_cache.CleanBuildDownloadsEnabled);
            Assert.False((await service.GetAdminCatalogAsync()).CleanBuildDownloadsEnabled);
            Assert.False((await service.GetTelegramAdminStatusAsync()).CleanBuildDownloadsEnabled);

            var withoutClean = await service.GetPublicCatalogAsync();
            Assert.Contains(withoutClean.Platforms, p => p.Platform == "windows");
            Assert.DoesNotContain(withoutClean.Platforms, p => p.Platform == "clean_build");

            var reenabled = await service.UpdateSettingsAsync(
                true, "Maintenance", "admin", viaTelegram: false, cleanBuildDownloadsEnabled: true);
            Assert.True(reenabled.CleanBuildDownloadsEnabled);
            Assert.True((await service.GetAdminCatalogAsync()).CleanBuildDownloadsEnabled);
            var enabledAgain = await service.GetPublicCatalogAsync();
            Assert.Single(enabledAgain.Platforms, p => p.Platform == "clean_build");

            await cleanBuilds.SetDistributionEnabledAsync(serverId, enabled: false);
            var hiddenByDistribution = await service.GetPublicCatalogAsync();
            Assert.DoesNotContain(hiddenByDistribution.Platforms, p => p.Platform == "clean_build");

            await cleanBuilds.SetDistributionEnabledAsync(serverId, enabled: true);
            var sharedAgain = await service.GetPublicCatalogAsync();
            Assert.Single(sharedAgain.Platforms, p => p.Platform == "clean_build");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task PublicCatalog_CleanBuildsUseDownloadBuildsScopeIndependentlyOfLauncherScope()
    {
        var (cleanBuilds, _, tempRoot) = await SeedReadyCleanArchiveAsync();
        try
        {
            _context.ClientDownloadArtifacts.Add(Artifact("windows", "setup_exe"));
            await _context.SaveChangesAsync();
            await _cache.RefreshCacheAsync();

            var accessGate = new AccessGateService(
                _context,
                _cache,
                _audit,
                NullLogger<AccessGateService>.Instance);
            var service = CreateService(accessGate: accessGate, cleanBuilds: cleanBuilds);
            await service.UpdateSettingsAsync(true, "Maintenance", "admin", viaTelegram: false);

            await accessGate.UpdateSettingsAsync(new AccessGateSettingsUpdateDto
            {
                Enabled = true,
                ProtectDownloads = true,
                ProtectCleanArchives = true,
                DefaultPermissions = new List<string> { UserPermissions.DownloadLauncher },
                Message = "Gate closed"
            }, "admin");
            var launcherOnly = await service.GetPublicCatalogAsync(telegramId: 1234);
            Assert.False(launcherOnly.AccessGateBlocked);
            Assert.Contains(launcherOnly.Platforms, p => p.Platform == "windows");
            Assert.DoesNotContain(launcherOnly.Platforms, p => p.Platform == "clean_build");

            await accessGate.UpdateSettingsAsync(new AccessGateSettingsUpdateDto
            {
                Enabled = true,
                ProtectDownloads = true,
                ProtectCleanArchives = true,
                DefaultPermissions = new List<string> { UserPermissions.DownloadBuilds },
                Message = "Gate closed"
            }, "admin");
            var cleanBuildsOnly = await service.GetPublicCatalogAsync(telegramId: 1234);
            Assert.False(cleanBuildsOnly.AccessGateBlocked);
            Assert.DoesNotContain(cleanBuildsOnly.Platforms, p => p.Platform == "windows");
            var cleanPlatform = Assert.Single(cleanBuildsOnly.Platforms, p => p.Platform == "clean_build");
            Assert.Single(cleanPlatform.Artifacts);

            await accessGate.UpdateSettingsAsync(new AccessGateSettingsUpdateDto
            {
                Enabled = true,
                ProtectDownloads = true,
                ProtectCleanArchives = true,
                DefaultPermissions = new List<string>(),
                Message = "Gate closed"
            }, "admin");
            var denied = await service.GetPublicCatalogAsync(telegramId: 1234);
            Assert.True(denied.AccessGateBlocked);
            Assert.Empty(denied.Platforms);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task UpsertArtifact_ValidatesPlatformVariantAndUrls()
    {
        var service = CreateService();
        var valid = new ClientDownloadArtifactUpsertDto
        {
            Platform = "windows",
            Variant = "setup_exe",
            Title = "Setup",
            Version = "v1.0.0",
            DownloadUrl = "https://cdn.test/setup.exe",
            IsEnabled = true,
            SortOrder = 10
        };

        var badPlatform = await Assert.ThrowsAsync<ClientDownloadException>(() =>
            service.UpsertArtifactAsync(new ClientDownloadArtifactUpsertDto
            {
                Platform = "android",
                Variant = "setup_exe",
                Title = "x",
                Version = "1",
                DownloadUrl = "https://cdn.test/x"
            }, "admin"));
        Assert.Equal("INVALID_PLATFORM", badPlatform.ErrorCode);

        var badVariant = await Assert.ThrowsAsync<ClientDownloadException>(() =>
            service.UpsertArtifactAsync(new ClientDownloadArtifactUpsertDto
            {
                Platform = "windows",
                Variant = "appimage",
                Title = "x",
                Version = "1",
                DownloadUrl = "https://cdn.test/x"
            }, "admin"));
        Assert.Equal("INVALID_VARIANT", badVariant.ErrorCode);

        foreach (var badUrl in new[]
                 {
                     "http://cdn.test/x",
                     "ftp://cdn.test/x",
                     "https://user:pass@cdn.test/x",
                     "/relative/x",
                     ""
                 })
        {
            var bad = await Assert.ThrowsAsync<ClientDownloadException>(() =>
                service.UpsertArtifactAsync(new ClientDownloadArtifactUpsertDto
                {
                    Platform = "windows",
                    Variant = "setup_exe",
                    Title = "Setup",
                    Version = "1",
                    DownloadUrl = badUrl
                }, "admin"));
            Assert.Equal("INVALID_URL", bad.ErrorCode);
            Assert.Equal(400, bad.StatusCode);
        }

        var created = await service.UpsertArtifactAsync(valid, "admin");
        Assert.True(created.Id > 0);
        Assert.True(created.IsEnabled);

        var updated = await service.UpsertArtifactAsync(new ClientDownloadArtifactUpsertDto
        {
            Platform = "windows",
            Variant = "setup_exe",
            Title = "Setup updated",
            Version = "v2.0.0",
            DownloadUrl = "https://cdn.test/setup-v2.exe",
            MirrorUrl = "https://mirror.test/setup-v2.exe",
            Notes = "note",
            IsEnabled = false,
            SortOrder = 5
        }, "admin2");

        Assert.Equal(created.Id, updated.Id);
        Assert.Equal("Setup updated", updated.Title);
        Assert.Equal("v2.0.0", updated.Version);
        Assert.Equal("https://mirror.test/setup-v2.exe", updated.MirrorUrl);
        Assert.False(updated.IsEnabled);
        Assert.Equal(1, await _context.ClientDownloadArtifacts.CountAsync());

        var audits = await _context.AdminAudits
            .AsNoTracking()
            .Where(a => a.Action == "update_download_artifact")
            .OrderBy(a => a.Id)
            .ToListAsync();
        Assert.Equal(2, audits.Count);
        Assert.All(audits, a => Assert.StartsWith("via=web;", a.Details));

        _context.ChangeTracker.Clear();
        var devService = CreateService("Development");
        var devCreated = await devService.UpsertArtifactAsync(new ClientDownloadArtifactUpsertDto
        {
            Platform = "linux",
            Variant = "appimage",
            Title = "AppImage",
            Version = "1",
            DownloadUrl = "http://localhost/file.AppImage",
            IsEnabled = true
        }, "dev-admin");
        Assert.Equal("http://localhost/file.AppImage", devCreated.DownloadUrl);
    }

    [Fact]
    public async Task UploadArtifact_UploadsThenUpdatesRowThenDeletesOldObject()
    {
        var artifact = Artifact(
            "windows", "setup_exe",
            s3Key: "downloads/windows/setup_exe/old.exe",
            fileName: "old.exe",
            sizeBytes: 2,
            sha256: "old");
        _context.ClientDownloadArtifacts.Add(artifact);
        await _context.SaveChangesAsync();

        string? keyAtRemoval = null;
        var dbAtUpload = string.Empty;
        _s3.OnUpload = _ =>
        {
            using var checkScope = _provider.CreateScope();
            var checkContext = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
            dbAtUpload = checkContext.ClientDownloadArtifacts.AsNoTracking().Single().S3Key ?? string.Empty;
            return Task.CompletedTask;
        };
        _s3.OnRemove = key =>
        {
            keyAtRemoval = key;
            // The old key is removed only after the DB row points to the new object.
            var current = _context.ClientDownloadArtifacts.AsNoTracking().Single().S3Key;
            Assert.NotEqual(key, current);
            return Task.CompletedTask;
        };

        var bytes = Encoding.UTF8.GetBytes("launcher-binary");
        var file = new FormFile(
            new MemoryStream(bytes),
            0,
            bytes.Length,
            "file",
            "..\\..\\My File<>?.exe");

        var updated = await CreateService().UploadArtifactAsync(artifact.Id, file, "admin");

        var expectedSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var expectedKey = "downloads/windows/setup_exe/My_File.exe";

        Assert.Equal("downloads/windows/setup_exe/old.exe", dbAtUpload);
        Assert.Equal(expectedKey, updated.S3Key);
        Assert.Equal("My_File.exe", updated.FileName);
        Assert.Equal(bytes.Length, updated.SizeBytes);
        Assert.Equal(expectedSha, updated.Sha256);
        Assert.Equal($"https://cdn.test/{expectedKey}", updated.DownloadUrl);
        Assert.Equal("downloads/windows/setup_exe/old.exe", keyAtRemoval);
        Assert.Contains(expectedKey, _s3.UploadedKeys);
        Assert.DoesNotContain("downloads/windows/setup_exe/old.exe", await _context.ClientDownloadArtifacts
            .Where(a => a.Id == artifact.Id)
            .Select(a => a.S3Key)
            .ToListAsync());
    }

    [Fact]
    public async Task UploadArtifact_WhenS3Fails_KeepsDatabaseAndOldObject()
    {
        var artifact = Artifact(
            "manual", "archive",
            s3Key: "downloads/manual/archive/old.mrpack",
            fileName: "old.mrpack",
            sizeBytes: 10,
            sha256: "oldsha");
        _context.ClientDownloadArtifacts.Add(artifact);
        await _context.SaveChangesAsync();

        _s3.UploadError = new IOException("s3 unavailable");
        var bytes = Encoding.UTF8.GetBytes("new-archive");
        var file = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "new.mrpack");

        await Assert.ThrowsAsync<IOException>(() =>
            CreateService().UploadArtifactAsync(artifact.Id, file, "admin"));

        _context.ChangeTracker.Clear();
        var stored = await _context.ClientDownloadArtifacts.AsNoTracking().SingleAsync();
        Assert.Equal("downloads/manual/archive/old.mrpack", stored.S3Key);
        Assert.Equal("old.mrpack", stored.FileName);
        Assert.Equal("oldsha", stored.Sha256);
        Assert.Empty(_s3.RemovedKeys);
    }

    [Fact]
    public async Task DeleteArtifact_RemovesRowAndLocalS3Object()
    {
        var artifact = Artifact(
            "linux", "appimage",
            s3Key: "downloads/linux/appimage/app.AppImage");
        _context.ClientDownloadArtifacts.Add(artifact);
        await _context.SaveChangesAsync();
        await _cache.RefreshCacheAsync();

        await CreateService().DeleteArtifactAsync(artifact.Id, "admin");

        Assert.Equal(0, await _context.ClientDownloadArtifacts.CountAsync());
        Assert.Contains("downloads/linux/appimage/app.AppImage", _s3.RemovedKeys);
        Assert.Contains("action=delete", (await _context.AdminAudits.AsNoTracking().SingleAsync()).Details);
    }

    [Fact]
    public async Task SanitizeFileName_StripsPathsAndUnsafeCharacters()
    {
        Assert.Equal("setup.exe", ClientDownloadService.SanitizeFileName("../../setup.exe"));
        Assert.Equal("My_File.exe", ClientDownloadService.SanitizeFileName("C:\\temp\\My File<>.exe"));
        Assert.Equal("download.bin", ClientDownloadService.SanitizeFileName(".."));
        Assert.Equal("a.b", ClientDownloadService.SanitizeFileName("a..b"));
        Assert.DoesNotContain("..", ClientDownloadService.SanitizeFileName("x/../../y"));
        Assert.True(ClientDownloadService.SanitizeFileName(new string('a', 300) + ".exe").Length <= 180);
    }

    [Fact]
    public async Task SyncGitHub_MapsLatestStableReleaseAndKeepsEnabledState()
    {
        const string releaseJson = """
        [
          {
            "tag_name": "v1.2.2-debug.2",
            "name": "Debug 2",
            "prerelease": true,
            "draft": false,
            "assets": [
              { "name": "undermine-launcher-v1.2.2-debug.2-win-x64-setup.exe", "browser_download_url": "https://github.com/x/debug.exe", "size": 111 }
            ]
          },
          {
            "tag_name": "v1.2.2",
            "name": "Release 1.2.2",
            "prerelease": false,
            "draft": false,
            "assets": [
              { "name": "undermine-launcher-v1.2.2-win-x64-setup.exe", "browser_download_url": "https://github.com/x/win-setup.exe", "size": 100, "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
              { "name": "undermine-launcher-v1.2.2-win-x64-setup.msi", "browser_download_url": "https://github.com/x/win.msi", "size": 101 },
              { "name": "undermine-launcher-v1.2.2-win-x64-portable.zip", "browser_download_url": "https://github.com/x/win.zip", "size": 102 },
              { "name": "undermine-launcher-v1.2.2-linux-x64.AppImage", "browser_download_url": "https://github.com/x/linux.AppImage", "size": 103 },
              { "name": "undermine-launcher-v1.2.2-osx-arm64-setup.pkg", "browser_download_url": "https://github.com/x/arm.pkg", "size": 104 },
              { "name": "undermine-launcher-v1.2.2-osx-arm64-portable.zip", "browser_download_url": "https://github.com/x/arm.zip", "size": 105 },
              { "name": "undermine-launcher-v1.2.2-osx-x64-setup.pkg", "browser_download_url": "https://github.com/x/x64.pkg", "size": 106 },
              { "name": "undermine-launcher-v1.2.2-osx-x64-portable.zip", "browser_download_url": "https://github.com/x/x64.zip", "size": 107 },
              { "name": "RELEASES", "browser_download_url": "https://github.com/x/RELEASES", "size": 3 }
            ]
          }
        ]
        """;

        var existing = Artifact("windows", "setup_exe", enabled: true, url: "https://old.test/setup.exe");
        existing.Version = "v1.0.0";
        _context.ClientDownloadArtifacts.Add(existing);
        await _context.SaveChangesAsync();
        await _cache.RefreshCacheAsync();

        var service = CreateService(handler: new JsonHandler(releaseJson));
        var result = await service.SyncFromGitHubAsync(includePrerelease: false, "admin");

        Assert.Equal("v1.2.2", result.Tag);
        Assert.False(result.Prerelease);
        Assert.Equal(7, result.Created);
        Assert.Equal(1, result.Updated);
        Assert.Equal(8, result.Artifacts.Count);
        Assert.All(result.Artifacts, a => Assert.True(a.IsEnabled == (a.Platform == "windows" && a.Variant == "setup_exe")));

        var artifacts = await _context.ClientDownloadArtifacts.AsNoTracking().ToListAsync();
        Assert.Equal(8, artifacts.Count);
        var setupExe = artifacts.Single(a => a.Platform == "windows" && a.Variant == "setup_exe");
        Assert.True(setupExe.IsEnabled);
        Assert.Equal("v1.2.2", setupExe.Version);
        Assert.Equal("https://github.com/x/win-setup.exe", setupExe.DownloadUrl);
        Assert.Equal("a" + new string('a', 63), setupExe.Sha256);
        Assert.All(artifacts.Where(a => !(a.Platform == "windows" && a.Variant == "setup_exe")),
            a => Assert.False(a.IsEnabled));
        Assert.True(_cache.ClientDownloadsEnabled == false);
        Assert.Equal(8, _cache.CachedDownloadArtifacts.Count);

        var pre = await service.SyncFromGitHubAsync(includePrerelease: true, "admin");
        Assert.Equal("v1.2.2-debug.2", pre.Tag);
        Assert.True(pre.Prerelease);
    }

    [Fact]
    public async Task SyncGitHub_MapsGitHubErrorsToClientErrors()
    {
        var cases = new (HttpMessageHandler Handler, int Status, string Code)[]
        {
            (new StatusHandler(HttpStatusCode.NotFound), 502, "GITHUB_RELEASE_NOT_FOUND"),
            (new StatusHandler(HttpStatusCode.Forbidden), 429, "GITHUB_RATE_LIMITED"),
            (new StatusHandler((HttpStatusCode)429), 429, "GITHUB_RATE_LIMITED"),
            (new ThrowingHandler(new HttpRequestException("boom")), 502, "GITHUB_UNAVAILABLE"),
            (new ThrowingHandler(new TaskCanceledException("timeout")), 504, "GITHUB_TIMEOUT"),
            (new JsonHandler("not json"), 502, "GITHUB_INVALID_RESPONSE")
        };

        foreach (var test in cases)
        {
            var service = CreateService(handler: test.Handler);
            var error = await Assert.ThrowsAsync<ClientDownloadException>(() =>
                service.SyncFromGitHubAsync(false, "admin"));
            Assert.Equal(test.Status, error.StatusCode);
            Assert.Equal(test.Code, error.ErrorCode);
            Assert.False(string.IsNullOrWhiteSpace(error.Message));
        }
    }

    [Fact]
    public async Task InternalAdminDownloads_ResolvesLinkedAccountBanAndAdminRole()
    {
        var user = new UserAccount
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Username = "user",
            RealName = "User",
            HashPassword = "x",
            RegDate = 1,
            Role = "user",
            TelegramId = 222,
            Stats = new UserData()
        };
        var admin = new UserAccount
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Username = "admin",
            RealName = "Admin",
            HashPassword = "x",
            RegDate = 1,
            Role = "admin",
            TelegramId = 111,
            Stats = new UserData()
        };
        var bannedAdmin = new UserAccount
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Username = "banned_admin",
            RealName = "Banned",
            HashPassword = "x",
            RegDate = 1,
            Role = "admin",
            TelegramId = 333,
            Stats = new UserData()
        };
        _context.McAuthAccounts.AddRange(user, admin, bannedAdmin);
        await _context.SaveChangesAsync();

        _access.Snapshots[user.Id] = new UserAccessSnapshot(
            true, "admin", 0, BanStatus.NotBanned);
        _access.Snapshots[admin.Id] = new UserAccessSnapshot(
            true, "admin", 0, BanStatus.NotBanned);
        _access.Snapshots[bannedAdmin.Id] = new UserAccessSnapshot(
            true, "admin", 0, new BanStatus(true, "cheating", null, "root"));

        await _cache.RefreshCacheAsync();
        var service = CreateService();
        var controller = new InternalTelegramController(
            null!,
            service,
            _context,
            _access,
            NullLogger<InternalTelegramController>.Instance);

        var unlinked = await controller.GetAdminDownloads(999, CancellationToken.None);
        AssertError(unlinked, 404, "USER_NOT_FOUND");

        var banned = await controller.GetAdminDownloads(333, CancellationToken.None);
        AssertError(banned, 403, "ACCOUNT_BANNED");

        _access.Snapshots[user.Id] = new UserAccessSnapshot(true, "user", 0, BanStatus.NotBanned);
        var forbidden = await controller.GetAdminDownloads(222, CancellationToken.None);
        AssertError(forbidden, 403, "FORBIDDEN");

        var status = await controller.GetAdminDownloads(111, CancellationToken.None);
        var statusPayload = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(status).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.False(statusPayload.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, statusPayload.GetProperty("activePlatformsCount").GetInt32());

        var toggle = await controller.ToggleDownloads(new TelegramAdminDownloadsToggleRequestDto
        {
            ActorTelegramId = 111,
            Enabled = false,
            DisabledMessage = "Closed via Telegram"
        }, CancellationToken.None);
        var togglePayload = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(toggle).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.False(togglePayload.GetProperty("enabled").GetBoolean());
        Assert.Equal("Closed via Telegram", togglePayload.GetProperty("disabledMessage").GetString());

        var audit = await _context.AdminAudits.AsNoTracking().OrderByDescending(a => a.Id).FirstAsync();
        Assert.Equal("admin", audit.Actor);
        Assert.Equal("set_client_downloads", audit.Action);
        Assert.StartsWith("via=telegram;", audit.Details);
    }

    [Fact]
    public async Task InternalAdminDownloads_ActivePlatformsCountUsesEnabledValidArtifacts()
    {
        _context.ClientDownloadArtifacts.AddRange(
            Artifact("windows", "setup_exe", enabled: true),
            Artifact("windows", "setup_msi", enabled: true),
            Artifact("linux", "appimage", enabled: false),
            Artifact("manual", "archive", enabled: true, url: "not-a-url"));
        await _context.SaveChangesAsync();
        await _cache.RefreshCacheAsync();

        var status = await CreateService().GetTelegramAdminStatusAsync();
        Assert.Equal(1, status.ActivePlatformsCount);
    }

    [Fact]
    public void AdminDownloadsController_HasExpectedPoliciesAndUploadLimits()
    {
        AssertPolicy(nameof(AdminDownloadsController.Get), Permissions.BuildsUpload);
        AssertPolicy(nameof(AdminDownloadsController.UpsertArtifact), Permissions.BuildsUpload);
        AssertPolicy(nameof(AdminDownloadsController.UploadArtifact), Permissions.BuildsUpload);
        AssertPolicy(nameof(AdminDownloadsController.DeleteArtifact), Permissions.BuildsUpload);
        AssertPolicy(nameof(AdminDownloadsController.SyncGitHub), Permissions.BuildsUpload);
        AssertPolicy(nameof(AdminDownloadsController.UpdateSettings), Permissions.SettingsManagePolicy);

        var upload = typeof(AdminDownloadsController)
            .GetMethod(nameof(AdminDownloadsController.UploadArtifact))!;
        var sizeLimit = upload.GetCustomAttribute<RequestSizeLimitAttribute>();
        Assert.NotNull(sizeLimit);
        var formLimits = upload.GetCustomAttribute<RequestFormLimitsAttribute>();
        Assert.NotNull(formLimits);
    }

    [Fact]
    public async Task AdminDownloadsController_UsesSignedInActor()
    {
        var controller = new AdminDownloadsController(
            CreateService(),
            NullLogger<AdminDownloadsController>.Instance);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.Name, "web_admin")
                }, "test"))
            }
        };

        var result = await controller.UpdateSettings(new ClientDownloadsSettingsUpdateDto
        {
            Enabled = true,
            DisabledMessage = "Ready"
        }, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("web_admin", (await _context.AdminAudits.AsNoTracking().SingleAsync()).Actor);
        Assert.True(_cache.ClientDownloadsEnabled);
    }

    private static void AssertPolicy(string methodName, string expectedPolicy)
    {
        var method = typeof(AdminDownloadsController).GetMethod(methodName);
        Assert.NotNull(method);
        var attribute = method!.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(attribute);
        Assert.Equal(expectedPolicy, attribute!.Policy);
    }

    private static void AssertError(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        var payload = JsonSerializer.SerializeToElement(
            objectResult.Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(code, payload.GetProperty("error").GetString());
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
            // Best-effort cleanup for temp test assets.
        }
    }

    private sealed class FakeS3Storage : S3StorageService
    {
        public FakeS3Storage()
            : base(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["S3:Bucket"] = "test-bucket",
                    ["S3:CdnBaseUrl"] = "https://cdn.test",
                    ["S3:Endpoint"] = "http://127.0.0.1:9000",
                    ["S3:AccessKey"] = "test",
                    ["S3:SecretKey"] = "test",
                    ["S3:UseSsl"] = "false"
                }).Build(),
                new StubHttpClientFactory(new JsonHandler("[]")),
                NullLogger<S3StorageService>.Instance)
        {
        }

        public List<string> UploadedKeys { get; } = new();
        public List<string> RemovedKeys { get; } = new();
        public Dictionary<string, S3ObjectMetadata> Metadata { get; } = new(StringComparer.Ordinal);
        public Exception? UploadError { get; set; }
        public Func<string, Task>? OnUpload { get; set; }
        public Func<string, Task>? OnRemove { get; set; }

        public override async Task<(string S3Key, bool Uploaded)> UploadFileAsync(
            string localPath,
            string s3Key,
            string sha256,
            CancellationToken ct = default)
        {
            if (UploadError != null)
                throw UploadError;

            if (OnUpload != null)
                await OnUpload(s3Key);

            Metadata[s3Key] = new S3ObjectMetadata(new FileInfo(localPath).Length, sha256);
            UploadedKeys.Add(s3Key);
            return (s3Key, true);
        }

        public override Task<S3ObjectMetadata?> GetObjectMetadataAsync(
            string s3Key,
            CancellationToken ct = default) =>
            Task.FromResult(Metadata.TryGetValue(s3Key, out var metadata) ? metadata : null);

        public override Task<IReadOnlyList<string>> ListObjectKeysAsync(
            string prefix,
            CancellationToken ct = default)
        {
            IReadOnlyList<string> keys = Metadata.Keys
                .Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToList();
            return Task.FromResult(keys);
        }

        public override string GetPublicUrl(string s3Key) => $"https://cdn.test/{s3Key}";

        public override async Task RemoveFileIfUnusedAsync(string s3Key, CancellationToken ct = default)
        {
            if (OnRemove != null)
                await OnRemove(s3Key);

            Metadata.Remove(s3Key);
            RemovedKeys.Add(s3Key);
        }

        public override Task DeleteObjectsAsync(IEnumerable<string> s3Keys, CancellationToken ct = default)
        {
            foreach (var s3Key in s3Keys)
            {
                Metadata.Remove(s3Key);
                RemovedKeys.Add(s3Key);
            }
            return Task.CompletedTask;
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name) =>
            new(_handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private sealed class JsonHandler : HttpMessageHandler
    {
        private readonly string _json;
        private readonly HttpStatusCode _status;

        public JsonHandler(string json, HttpStatusCode status = HttpStatusCode.OK)
        {
            _json = json;
            _status = status;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            });
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;

        public StatusHandler(HttpStatusCode status) => _status = status;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(_status));
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHandler(Exception exception) => _exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(_exception);
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public TestHostEnvironment(string environmentName) => EnvironmentName = environmentName;

        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; } = "UnderMineApi.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class FakeAccessService : IUserAccessService
    {
        public Dictionary<long, UserAccessSnapshot> Snapshots { get; } = new();

        public Task<UserAccessSnapshot> GetSnapshotAsync(long userId, CancellationToken ct = default) =>
            Task.FromResult(Snapshots.TryGetValue(userId, out var snapshot)
                ? snapshot
                : UserAccessSnapshot.Missing);

        public void Invalidate(long userId)
        {
        }
    }
}
