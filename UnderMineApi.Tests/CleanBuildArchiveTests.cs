using System.IO.Compression;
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
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Controllers;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class CleanBuildArchiveTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly string _tempRoot;
    private readonly string _buildRoot;
    private readonly IConfiguration _config;
    private readonly FakeS3Storage _s3;
    private readonly CleanBuildArchiveService _service;
    private readonly ServerManifest _server;
    private readonly BuildInstance _build;

    public CleanBuildArchiveTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "undermine-clean-tests-" + Guid.NewGuid().ToString("N"));
        _buildRoot = Path.Combine(_tempRoot, "builds");
        Directory.CreateDirectory(_buildRoot);

        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Build:RootPath"] = _buildRoot,
                ["S3:Bucket"] = "test-bucket",
                ["S3:CdnBaseUrl"] = "https://cdn.test",
                ["S3:Endpoint"] = "http://127.0.0.1:9000",
                ["S3:AccessKey"] = "test",
                ["S3:SecretKey"] = "test",
                ["S3:UseSsl"] = "false"
            })
            .Build();

        _s3 = new FakeS3Storage(_config);

        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _context = new AppDbContext(dbOptions);
        _context.Database.EnsureCreated();

        _build = new BuildInstance
        {
            Name = "Main Pack",
            McVersion = "1.21.1",
            LoaderType = "neoforge",
            LoaderVersion = "21.1.1",
            Status = "completed",
            BuildId = "abcdef1234567890abcdef1234567890",
            ManifestJson = "{}",
            CreatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            UpdatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            CompletedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
        };

        WriteBuildFile(_build.BuildId, "mods/mod.jar", "mod-bytes");
        WriteBuildFile(_build.BuildId, "config/settings.toml", "setting = true");
        WriteBuildFile(_build.BuildId, "options.txt", "fov:90");
        WriteBuildFile(_build.BuildId, "saves/world/level.dat", "player-save");
        WriteBuildFile(_build.BuildId, "logs/latest.log", "log-line");
        WriteBuildFile(_build.BuildId, "cache/temp.part", "partial");

        _build.Files.Add(NewFile(_build, "mods/mod.jar", SyncPolicy.ForceSync));
        _build.Files.Add(NewFile(_build, "config/settings.toml", SyncPolicy.DownloadOnce));
        _build.Files.Add(NewFile(_build, "options.txt", SyncPolicy.DownloadOnce));
        _build.Files.Add(NewFile(_build, "saves/world/level.dat", SyncPolicy.Preserve));
        _build.Files.Add(NewFile(_build, "logs/latest.log", SyncPolicy.Preserve));
        _build.Files.Add(NewFile(_build, "cache/temp.part", SyncPolicy.ForceSync));

        _context.BuildInstances.Add(_build);
        _context.SaveChanges();

        _server = new ServerManifest
        {
            ServerName = "Main Server",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.1",
            IsActive = true,
            BuildId = _build.BuildId
        };
        _context.ServerManifests.Add(_server);
        _context.SaveChanges();

        _service = new CleanBuildArchiveService(
            _context,
            new BuildLinkService(_context),
            _s3,
            _config,
            NullLogger<CleanBuildArchiveService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort test cleanup.
        }
    }

    [Fact]
    public async Task GenerateAsync_CreatesCleanZipWithoutPreserveOrPartFiles_AndReusesIt()
    {
        var before = await _service.GetActiveAsync(_server.Id);
        Assert.NotNull(before);
        Assert.Equal("missing", before!.Status);
        Assert.Equal(CleanBuildArchiveService.GetPublicDownloadPath(_server.Id), before.DownloadUrl);
        Assert.Null(before.DirectUrl);
        Assert.Equal(0, _s3.UploadCount);

        var created = await _service.GenerateAsync(_server.Id);

        Assert.Equal("ready", created.Status);
        Assert.Equal(_build.BuildId, created.BuildId);
        Assert.Equal(3, created.FileCount);
        Assert.True(created.SizeBytes > 0);
        Assert.Equal(64, created.Sha256!.Length);
        Assert.Equal(CleanBuildArchiveService.GetPublicDownloadPath(_server.Id), created.DownloadUrl);
        Assert.StartsWith(
            $"https://cdn.test/downloads/clean-builds/{_build.BuildId}/{_server.Id}/",
            created.DirectUrl);
        Assert.Contains($"undermine-{_server.Id}-main-server-abcdef12.zip", created.FileName);
        Assert.Equal(1, _s3.UploadCount);

        var stored = _s3.Objects.Single(
            pair => pair.Key == created.DirectUrl!.Replace("https://cdn.test/", ""));
        Assert.Equal(created.SizeBytes, stored.Value.Bytes.LongLength);
        Assert.Equal(created.Sha256, stored.Value.Sha256);

        var entries = ReadZip(stored.Value.Bytes);
        Assert.Equal(
            new[] { "config/settings.toml", "mods/mod.jar", "options.txt" },
            entries.Keys.OrderBy(p => p, StringComparer.Ordinal).ToArray());
        Assert.Equal("mod-bytes", Encoding.UTF8.GetString(entries["mods/mod.jar"]));
        Assert.Equal("setting = true", Encoding.UTF8.GetString(entries["config/settings.toml"]));
        Assert.Equal("fov:90", Encoding.UTF8.GetString(entries["options.txt"]));
        Assert.DoesNotContain(entries.Keys, p => p.StartsWith("saves/", StringComparison.Ordinal));
        Assert.DoesNotContain(entries.Keys, p => p.StartsWith("logs/", StringComparison.Ordinal));
        Assert.DoesNotContain(entries.Keys, p => p.EndsWith(".part", StringComparison.Ordinal));

        var cached = await _service.GenerateAsync(_server.Id);
        Assert.Equal("ready", cached.Status);
        Assert.Equal(created.DirectUrl, cached.DirectUrl);
        Assert.Equal(created.Sha256, cached.Sha256);
        Assert.Equal(1, _s3.UploadCount);

        var described = await _service.GetActiveAsync(_server.Id);
        Assert.NotNull(described);
        Assert.Equal("ready", described!.Status);
        Assert.Equal(created.SizeBytes, described.SizeBytes);
        Assert.Equal(created.Sha256, described.Sha256);
        Assert.Equal(created.DirectUrl, described.DirectUrl);
    }

    [Fact]
    public async Task GenerateAsync_WhenFileChanges_BuildsArchiveUnderNewFingerprint()
    {
        var first = await _service.GenerateAsync(_server.Id);
        Assert.Equal(1, _s3.UploadCount);

        var file = await _context.BuildFiles.SingleAsync(f => f.Path == "mods/mod.jar");
        var newContent = Encoding.UTF8.GetBytes("updated-mod");
        WriteRawBuildFile(_build.BuildId, "mods/mod.jar", newContent);
        file.Size = newContent.Length;
        file.Sha256 = Sha256(newContent);
        await _context.SaveChangesAsync();

        var second = await _service.GenerateAsync(_server.Id);

        Assert.Equal("ready", second.Status);
        Assert.Equal(2, _s3.UploadCount);
        Assert.NotEqual(first.DirectUrl, second.DirectUrl);
        Assert.NotEqual(first.Sha256, second.Sha256);
        Assert.False(_s3.Objects.ContainsKey(first.DirectUrl!.Replace("https://cdn.test/", "")));

        var stored = _s3.Objects[second.DirectUrl!.Replace("https://cdn.test/", "")];
        var entries = ReadZip(stored.Bytes);
        Assert.Equal("updated-mod", Encoding.UTF8.GetString(entries["mods/mod.jar"]));
    }

    [Fact]
    public async Task GenerateAsync_FallsBackToS3WhenLocalBuildDirectoryIsMissing()
    {
        var includedPaths = new[] { "mods/mod.jar", "config/settings.toml", "options.txt" };
        foreach (var path in includedPaths)
        {
            _s3.AddSource(
                $"builds/{_build.BuildId}/{path}",
                File.ReadAllBytes(BuildFilePath(_build.BuildId, path)));
        }
        _s3.AddSource(
            $"builds/{_build.BuildId}/saves/world/level.dat",
            Encoding.UTF8.GetBytes("player-save"));

        Directory.Delete(Path.Combine(_buildRoot, _build.BuildId), recursive: true);

        var result = await _service.GenerateAsync(_server.Id);

        Assert.Equal("ready", result.Status);
        Assert.Equal(3, _s3.DownloadCount);
        Assert.DoesNotContain(
            _s3.DownloadedKeys,
            key => key.EndsWith("saves/world/level.dat", StringComparison.Ordinal));

        var stored = _s3.Objects[result.DirectUrl!.Replace("https://cdn.test/", "")];
        var entries = ReadZip(stored.Bytes);
        Assert.Equal(3, entries.Count);
        Assert.Equal("mod-bytes", Encoding.UTF8.GetString(entries["mods/mod.jar"]));
    }

    [Fact]
    public async Task GenerateAsync_WhenS3KeyIsMissing_UsesCanonicalBuildKey()
    {
        foreach (var file in _build.Files)
            file.S3Key = null;
        await _context.SaveChangesAsync();

        foreach (var path in new[] { "mods/mod.jar", "config/settings.toml", "options.txt" })
        {
            _s3.AddSource(
                $"builds/{_build.BuildId}/{path}",
                File.ReadAllBytes(BuildFilePath(_build.BuildId, path)));
        }
        Directory.Delete(Path.Combine(_buildRoot, _build.BuildId), recursive: true);

        var result = await _service.GenerateAsync(_server.Id);

        Assert.Equal("ready", result.Status);
        Assert.Equal(3, result.FileCount);
        Assert.Equal(3, _s3.DownloadCount);
        Assert.All(
            _s3.DownloadedKeys,
            key => Assert.StartsWith($"builds/{_build.BuildId}/", key));
    }

    [Fact]
    public async Task GenerateAsync_WhenStoredS3KeyIsWrong_FallsBackToCanonicalBuildKey()
    {
        var broken = await _context.BuildFiles.SingleAsync(f => f.Path == "mods/mod.jar");
        broken.S3Key = "builds/legacy-broken/mods/mod.jar";
        await _context.SaveChangesAsync();

        foreach (var path in new[] { "mods/mod.jar", "config/settings.toml", "options.txt" })
        {
            _s3.AddSource(
                $"builds/{_build.BuildId}/{path}",
                File.ReadAllBytes(BuildFilePath(_build.BuildId, path)));
        }
        Directory.Delete(Path.Combine(_buildRoot, _build.BuildId), recursive: true);

        var result = await _service.GenerateAsync(_server.Id);

        Assert.Equal("ready", result.Status);
        Assert.Contains("builds/legacy-broken/mods/mod.jar", _s3.DownloadAttempts);
        Assert.Contains($"builds/{_build.BuildId}/mods/mod.jar", _s3.DownloadAttempts);
    }

    [Fact]
    public async Task GetActiveAsync_FallsBackToBuildIdFromCachedManifest()
    {
        var manifestServer = new ServerManifest
        {
            ServerName = "Manifest fallback",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.5",
            IsActive = true,
            BuildId = null,
            BuildManifest = $"{{\"BuildId\":\"{_build.BuildId}\"}}",
            Config = new ServerConfigDetails { TypeVersion = "99.9.9" }
        };
        _context.ServerManifests.Add(manifestServer);
        await _context.SaveChangesAsync();

        var described = await _service.GetActiveAsync(manifestServer.Id);
        Assert.NotNull(described);
        Assert.Equal(_build.BuildId, described!.BuildId);
        Assert.Equal("missing", described.Status);

        var generated = await _service.GenerateAsync(manifestServer.Id);
        Assert.Equal("ready", generated.Status);
        Assert.Equal(_build.BuildId, generated.BuildId);
    }

    [Fact]
    public async Task GenerateAsync_WithEmptyServerLoaderVersion_UsesSingleMatchingBuild()
    {
        var emptyLoaderServer = new ServerManifest
        {
            ServerName = "Empty loader version",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.6",
            IsActive = true,
            BuildId = null,
            BuildManifest = null,
            Config = new ServerConfigDetails { TypeVersion = string.Empty }
        };
        _context.ServerManifests.Add(emptyLoaderServer);
        await _context.SaveChangesAsync();

        var generated = await _service.GenerateAsync(emptyLoaderServer.Id);

        Assert.Equal("ready", generated.Status);
        Assert.Equal(_build.BuildId, generated.BuildId);
    }

    [Fact]
    public async Task GetActiveAsync_ResolvesAutoBuildAndIgnoresInactiveServers()
    {
        var autoServer = new ServerManifest
        {
            ServerName = "Auto Server",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.2",
            IsActive = true,
            BuildId = null,
            Config = new ServerConfigDetails { TypeVersion = "21.1.1" }
        };
        var inactive = new ServerManifest
        {
            ServerName = "Hidden",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.3",
            IsActive = false,
            BuildId = _build.BuildId
        };
        _context.ServerManifests.AddRange(autoServer, inactive);
        await _context.SaveChangesAsync();

        var auto = await _service.GetActiveAsync(autoServer.Id);
        Assert.NotNull(auto);
        Assert.Equal(_build.BuildId, auto!.BuildId);
        Assert.Equal("missing", auto.Status);
        Assert.NotNull(auto.DownloadUrl);

        Assert.Null(await _service.GetActiveAsync(inactive.Id));
        await Assert.ThrowsAsync<CleanBuildArchiveException>(() => _service.GenerateAsync(inactive.Id));

        var list = await _service.ListActiveAsync();
        Assert.Contains(list, item => item.ServerId == autoServer.Id);
        Assert.DoesNotContain(list, item => item.ServerId == inactive.Id);
    }

    [Fact]
    public async Task GenerateAsync_WhenNoBuildLinked_ReturnsConflict()
    {
        var noBuild = new ServerManifest
        {
            ServerName = "No Build",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.4",
            IsActive = true,
            BuildId = ""
        };
        _context.ServerManifests.Add(noBuild);
        await _context.SaveChangesAsync();

        var before = await _service.GetActiveAsync(noBuild.Id);
        Assert.NotNull(before);
        Assert.Equal("no_build", before!.Status);
        Assert.Null(before.DownloadUrl);

        var error = await Assert.ThrowsAsync<CleanBuildArchiveException>(
            () => _service.GenerateAsync(noBuild.Id));
        Assert.Equal(StatusCodes.Status409Conflict, error.StatusCode);
        Assert.Equal("CLEAN_ARCHIVE_NO_BUILD", error.ErrorCode);
    }

    [Fact]
    public async Task PublicDownload_RedirectsToArchiveAndDisablesCaching()
    {
        var controller = new CleanBuildArchivesController(_service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("api.test");

        var metadata = await controller.Get(_server.Id, CancellationToken.None);
        var metadataPayload = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(metadata).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(
            $"https://api.test/api/v1.0/servers/{_server.Id}/clean-archive/download",
            metadataPayload.GetProperty("downloadUrl").GetString());
        Assert.False(metadataPayload.TryGetProperty("directUrl", out _));

        var download = await controller.Download(_server.Id, CancellationToken.None);
        var redirect = Assert.IsType<RedirectResult>(download);
        Assert.StartsWith(
            $"https://cdn.test/downloads/clean-builds/{_build.BuildId}/{_server.Id}/",
            redirect.Url);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Distribution_DefaultEnabled_CanBeDisabledAndHidesArchiveFromPublicApi()
    {
        var generated = await _service.GenerateAsync(_server.Id);
        Assert.True(generated.DistributionEnabled);

        var controller = new CleanBuildArchivesController(_service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        var initialList = Assert.IsType<OkObjectResult>(
            await controller.List(CancellationToken.None));
        var initialItems = Assert.IsAssignableFrom<IEnumerable<CleanBuildArchiveDto>>(initialList.Value);
        Assert.Contains(initialItems, item => item.ServerId == _server.Id);

        var disabled = await _service.SetDistributionEnabledAsync(_server.Id, enabled: false);
        Assert.NotNull(disabled);
        Assert.False(disabled!.DistributionEnabled);

        var setting = await _context.GlobalSettings
            .AsNoTracking()
            .SingleAsync(s => s.Key == CleanBuildDistributionDefaults.DisabledServersSettingKey);
        Assert.Contains(_server.Id.ToString(), setting.Value);

        var listed = await _service.ListActiveAsync();
        Assert.False(Assert.Single(listed, item => item.ServerId == _server.Id).DistributionEnabled);

        var hiddenList = Assert.IsType<OkObjectResult>(
            await controller.List(CancellationToken.None));
        var publicItems = Assert.IsAssignableFrom<IEnumerable<CleanBuildArchiveDto>>(hiddenList.Value);
        Assert.DoesNotContain(publicItems, item => item.ServerId == _server.Id);

        var getHidden = await controller.Get(_server.Id, CancellationToken.None);
        var getNotFound = Assert.IsType<NotFoundObjectResult>(getHidden);
        var getPayload = JsonSerializer.SerializeToElement(
            getNotFound.Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("CLEAN_ARCHIVE_DISABLED", getPayload.GetProperty("error").GetString());

        var downloadHidden = await controller.Download(_server.Id, CancellationToken.None);
        var downloadObject = Assert.IsType<ObjectResult>(downloadHidden);
        Assert.Equal(StatusCodes.Status404NotFound, downloadObject.StatusCode);
        var downloadPayload = JsonSerializer.SerializeToElement(
            downloadObject.Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("CLEAN_ARCHIVE_DISABLED", downloadPayload.GetProperty("error").GetString());

        var exception = await Assert.ThrowsAsync<CleanBuildArchiveException>(
            () => _service.PrepareDownloadAsync(_server.Id));
        Assert.Equal(StatusCodes.Status404NotFound, exception.StatusCode);
        Assert.Equal("CLEAN_ARCHIVE_DISABLED", exception.ErrorCode);

        var enabled = await _service.SetDistributionEnabledAsync(_server.Id, enabled: true);
        Assert.NotNull(enabled);
        Assert.True(enabled!.DistributionEnabled);
        Assert.IsType<OkObjectResult>(await controller.Get(_server.Id, CancellationToken.None));
        Assert.IsType<RedirectResult>(await controller.Download(_server.Id, CancellationToken.None));
    }

    [Fact]
    public async Task AdminSetDistribution_AuditsChange_AndRejectsUnknownServer()
    {
        var audit = new AdminAuditService(
            _context,
            NullLogger<AdminAuditService>.Instance,
            new HttpContextAccessor());
        var controller = new AdminCleanBuildsController(
            _service,
            audit,
            NullLogger<AdminCleanBuildsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.Name, "web_admin")
                    }, "test"))
                }
            }
        };

        var result = await controller.SetDistribution(
            _server.Id,
            new CleanBuildDistributionUpdateDto { Enabled = false },
            CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = JsonSerializer.SerializeToElement(
            ok.Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.False(payload.GetProperty("distributionEnabled").GetBoolean());

        var row = await _context.AdminAudits.AsNoTracking().SingleAsync();
        Assert.Equal("web_admin", row.Actor);
        Assert.Equal("set_clean_archive_distribution", row.Action);
        Assert.Equal("server", row.TargetType);
        Assert.Equal(_server.Id, row.TargetId);
        Assert.Contains("enabled=false", row.Details);

        var missing = await controller.SetDistribution(
            999999,
            new CleanBuildDistributionUpdateDto { Enabled = true },
            CancellationToken.None);
        Assert.IsType<NotFoundObjectResult>(missing);
    }

    [Fact]
    public async Task Description_DefaultTemplate_CustomUpdateSanitizeAndReset()
    {
        var initial = await _service.GetActiveAsync(_server.Id);
        Assert.NotNull(initial);
        Assert.False(initial!.DescriptionIsCustom);
        Assert.Contains("Чистая сборка для сторонних лаунчеров:", initial.DescriptionHtml);
        Assert.Contains("Название сборки: Main Pack", initial.DescriptionHtml);
        Assert.Contains("Версия игры: 1.21.1", initial.DescriptionHtml);
        Assert.Contains("Версия загрузчика: neoforge", initial.DescriptionHtml);
        Assert.DoesNotContain("UnderMine", initial.DescriptionHtml);

        var updated = await _service.UpdateDescriptionAsync(
            _server.Id,
            "<div><b>Custom</b><script>alert(1)</script> " +
            "<a href=\"javascript:alert(1)\">link</a></div>");
        Assert.NotNull(updated);
        Assert.True(updated!.DescriptionIsCustom);
        Assert.Equal("<b>Custom</b> link", updated.DescriptionHtml);

        var loaded = await _service.GetActiveAsync(_server.Id);
        Assert.NotNull(loaded);
        Assert.True(loaded!.DescriptionIsCustom);
        Assert.Equal("<b>Custom</b> link", loaded.DescriptionHtml);

        var listed = await _service.ListActiveAsync();
        var listedItem = Assert.Single(listed, item => item.ServerId == _server.Id);
        Assert.True(listedItem.DescriptionIsCustom);
        Assert.Equal("<b>Custom</b> link", listedItem.DescriptionHtml);

        var reset = await _service.UpdateDescriptionAsync(_server.Id, null);
        Assert.NotNull(reset);
        Assert.False(reset!.DescriptionIsCustom);
        Assert.Contains("Название сборки: Main Pack", reset.DescriptionHtml);
        Assert.Null(await _service.UpdateDescriptionAsync(999999, "<b>x</b>"));
    }

    [Fact]
    public async Task Description_TooLongRejectedByServiceAndAdminEndpointAuditsMetadataOnly()
    {
        var error = await Assert.ThrowsAsync<CleanBuildArchiveException>(() =>
            _service.UpdateDescriptionAsync(_server.Id, new string('x', 20001)));
        Assert.Equal(StatusCodes.Status400BadRequest, error.StatusCode);
        Assert.Equal("INVALID_DESCRIPTION", error.ErrorCode);

        var audit = new AdminAuditService(
            _context,
            NullLogger<AdminAuditService>.Instance,
            new HttpContextAccessor());
        var controller = new AdminCleanBuildsController(
            _service,
            audit,
            NullLogger<AdminCleanBuildsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.Name, "web_admin")
                    }, "test"))
                }
            }
        };

        var ok = await controller.UpdateDescription(
            _server.Id,
            new CleanBuildDescriptionUpdateDto { DescriptionHtml = "<b>Edited</b>" },
            CancellationToken.None);
        var payload = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(ok).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.True(payload.GetProperty("descriptionIsCustom").GetBoolean());
        Assert.Equal("<b>Edited</b>", payload.GetProperty("descriptionHtml").GetString());

        var row = await _context.AdminAudits.AsNoTracking().SingleAsync();
        Assert.Equal("update_clean_archive_description", row.Action);
        Assert.Equal("server", row.TargetType);
        Assert.Equal(_server.Id, row.TargetId);
        Assert.Contains("custom=true", row.Details);
        Assert.DoesNotContain("Edited", row.Details);

        var bad = await controller.UpdateDescription(
            _server.Id,
            new CleanBuildDescriptionUpdateDto { DescriptionHtml = new string('x', 20001) },
            CancellationToken.None);
        var badResult = Assert.IsType<ObjectResult>(bad);
        Assert.Equal(StatusCodes.Status400BadRequest, badResult.StatusCode);
    }

    [Fact]
    public async Task AdminBuild_AuditsAction()
    {
        var audit = new AdminAuditService(
            _context,
            NullLogger<AdminAuditService>.Instance,
            new HttpContextAccessor());
        var controller = new AdminCleanBuildsController(
            _service,
            audit,
            NullLogger<AdminCleanBuildsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.Name, "web_moderator")
                    }, "test"))
                }
            }
        };

        var result = await controller.Build(_server.Id, force: false, CancellationToken.None);
        Assert.IsType<OkObjectResult>(result);

        var row = await _context.AdminAudits.AsNoTracking().SingleAsync();
        Assert.Equal("web_moderator", row.Actor);
        Assert.Equal("build_clean_archive", row.Action);
        Assert.Equal("server", row.TargetType);
        Assert.Equal(_server.Id, row.TargetId);
        Assert.Contains(_build.BuildId, row.Details);
    }

    [Fact]
    public async Task AdminBuild_WithQueue_ReturnsAcceptedAndShowsQueuedStatus()
    {
        var queue = new CleanBuildArchiveQueue();
        var audit = new AdminAuditService(
            _context,
            NullLogger<AdminAuditService>.Instance,
            new HttpContextAccessor());
        var controller = new AdminCleanBuildsController(
            _service,
            audit,
            NullLogger<AdminCleanBuildsController>.Instance,
            queue)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.Name, "web_admin")
                    }, "test"))
                }
            }
        };

        var accepted = await controller.Build(_server.Id, force: false, CancellationToken.None);
        var acceptedObject = Assert.IsType<ObjectResult>(accepted);
        Assert.Equal(StatusCodes.Status202Accepted, acceptedObject.StatusCode);
        Assert.True(queue.TryGetStatus(_server.Id, out var status));
        Assert.Equal("queued", status.Status);

        var listed = await controller.Get(CancellationToken.None);
        var items = Assert.IsAssignableFrom<IEnumerable<CleanBuildArchiveAdminDto>>(
            Assert.IsType<OkObjectResult>(listed).Value);
        var item = Assert.Single(items, entry => entry.ServerId == _server.Id);
        Assert.Equal("queued", item.Status);
    }

    [Fact]
    public void Queue_DeduplicatesAndTracksFailureAndRetry()
    {
        var queue = new CleanBuildArchiveQueue();

        Assert.True(queue.Enqueue(7, force: false, actor: "admin"));
        Assert.False(queue.Enqueue(7, force: false, actor: "admin"));
        Assert.True(queue.TryGetStatus(7, out var queued));
        Assert.Equal("queued", queued.Status);

        queue.MarkGenerating(7);
        Assert.True(queue.TryGetStatus(7, out var generating));
        Assert.Equal("generating", generating.Status);

        queue.MarkFailed(7, "BUILD_FILES_UNAVAILABLE", "file missing");
        Assert.True(queue.TryGetStatus(7, out var failed));
        Assert.Equal("failed", failed.Status);
        Assert.Equal("BUILD_FILES_UNAVAILABLE", failed.ErrorCode);
        Assert.Equal("file missing", failed.Error);

        Assert.True(queue.Enqueue(7, force: true, actor: "admin"));
        queue.MarkReady(7);
        Assert.False(queue.TryGetStatus(7, out _));
    }

    [Fact]
    public void Controllers_RequireExpectedPoliciesAndPermissionIsConfigurable()
    {
        Assert.Contains(Permissions.CleanBuildsIssue, Permissions.AllKeys);
        Assert.Contains(Permissions.All, p => p.Key == Permissions.CleanBuildsIssue);

        foreach (var methodName in new[]
                 {
                     nameof(AdminCleanBuildsController.Get),
                     nameof(AdminCleanBuildsController.Build),
                     nameof(AdminCleanBuildsController.SetDistribution),
                     nameof(AdminCleanBuildsController.UpdateDescription)
                 })
        {
            var method = typeof(AdminCleanBuildsController).GetMethod(methodName);
            Assert.NotNull(method);
            var attribute = method!.GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(attribute);
            Assert.Equal(Permissions.CleanBuildsIssue, attribute!.Policy);
        }

        Assert.Null(typeof(CleanBuildArchivesController).GetCustomAttribute<AuthorizeAttribute>());
        foreach (var methodName in new[]
                 {
                     nameof(CleanBuildArchivesController.List),
                     nameof(CleanBuildArchivesController.Get),
                     nameof(CleanBuildArchivesController.Download)
                 })
        {
            var method = typeof(CleanBuildArchivesController).GetMethod(methodName);
            Assert.NotNull(method);
            Assert.NotNull(method!.GetCustomAttribute<AllowAnonymousAttribute>());
        }
    }

    [Fact]
    public void BuildPlan_FiltersPreservePartAndUnsafePaths_AndFingerprintIsStable()
    {
        var files = new[]
        {
            new BuildFile { Path = "mods/b.jar", Policy = SyncPolicy.ForceSync, Sha256 = "b", Size = 2 },
            new BuildFile { Path = "mods/a.jar", Policy = SyncPolicy.ForceSync, Sha256 = "a", Size = 1 },
            new BuildFile { Path = "saves/world.dat", Policy = SyncPolicy.Preserve, Sha256 = "p", Size = 1 },
            new BuildFile { Path = "mods/c.jar.part", Policy = SyncPolicy.ForceSync, Sha256 = "c", Size = 1 },
            new BuildFile { Path = "../escape.txt", Policy = SyncPolicy.ForceSync, Sha256 = "x", Size = 1 }
        };

        var plan = CleanBuildArchiveService.BuildPlan(files);
        Assert.Equal(new[] { "mods/a.jar", "mods/b.jar" }, plan.Select(p => p.Path).ToArray());

        var first = CleanBuildArchiveService.ComputeFingerprint("build", plan);
        var second = CleanBuildArchiveService.ComputeFingerprint("build", CleanBuildArchiveService.BuildPlan(files));
        Assert.Equal(first, second);
        Assert.Equal(64, first.Length);
    }

    private BuildFile NewFile(BuildInstance build, string path, string policy)
    {
        var bytes = File.ReadAllBytes(BuildFilePath(build.BuildId, path));
        return new BuildFile
        {
            BuildInstanceId = build.Id,
            Path = path,
            Policy = policy,
            Sha256 = Sha256(bytes),
            Size = bytes.LongLength,
            S3Key = $"builds/{build.BuildId}/{path}"
        };
    }

    private string BuildFilePath(string buildId, string relativePath) =>
        Path.Combine(_buildRoot, buildId, relativePath.Replace('/', Path.DirectorySeparatorChar));

    private void WriteBuildFile(string buildId, string relativePath, string content) =>
        WriteRawBuildFile(buildId, relativePath, Encoding.UTF8.GetBytes(content));

    private void WriteRawBuildFile(string buildId, string relativePath, byte[] bytes)
    {
        var fullPath = BuildFilePath(buildId, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, bytes);
    }

    private static string Sha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static Dictionary<string, byte[]> ReadZip(byte[] bytes)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var stream = new MemoryStream(bytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            using var entryStream = entry.Open();
            using var copy = new MemoryStream();
            entryStream.CopyTo(copy);
            result[entry.FullName] = copy.ToArray();
        }

        return result;
    }

    private sealed class FakeS3Storage : S3StorageService
    {
        public FakeS3Storage(IConfiguration config)
            : base(config, new StubHttpClientFactory(), NullLogger<S3StorageService>.Instance)
        {
        }

        public Dictionary<string, StoredObject> Objects { get; } = new(StringComparer.Ordinal);
        public List<string> DownloadedKeys { get; } = new();
        public List<string> DownloadAttempts { get; } = new();
        public int UploadCount { get; private set; }
        public int DownloadCount { get; private set; }

        public void AddSource(string key, byte[] bytes) =>
            Objects[key] = new StoredObject(bytes, Sha256(bytes));

        public override Task<(string S3Key, bool Uploaded)> UploadFileAsync(
            string localPath,
            string s3Key,
            string sha256,
            CancellationToken ct = default)
        {
            var bytes = File.ReadAllBytes(localPath);
            Objects[s3Key] = new StoredObject(bytes, sha256);
            UploadCount++;
            return Task.FromResult((s3Key, true));
        }

        public override Task<S3ObjectMetadata?> GetObjectMetadataAsync(
            string s3Key,
            CancellationToken ct = default)
        {
            if (!Objects.TryGetValue(s3Key, out var stored))
                return Task.FromResult<S3ObjectMetadata?>(null);

            return Task.FromResult<S3ObjectMetadata?>(
                new S3ObjectMetadata(stored.Bytes.LongLength, stored.Sha256));
        }

        public override string GetPublicUrl(string s3Key) => $"https://cdn.test/{s3Key}";

        public override Task<IReadOnlyList<string>> ListObjectKeysAsync(
            string prefix,
            CancellationToken ct = default)
        {
            IReadOnlyList<string> keys = Objects.Keys
                .Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToList();
            return Task.FromResult(keys);
        }

        public override Task DeleteObjectsAsync(
            IEnumerable<string> s3Keys,
            CancellationToken ct = default)
        {
            foreach (var key in s3Keys)
                Objects.Remove(key);
            return Task.CompletedTask;
        }

        public override Task DownloadFileAsync(
            string s3Key,
            string localPath,
            CancellationToken ct = default)
        {
            DownloadAttempts.Add(s3Key);
            if (!Objects.TryGetValue(s3Key, out var stored))
                throw new FileNotFoundException("Object not found", s3Key);

            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            File.WriteAllBytes(localPath, stored.Bytes);
            DownloadedKeys.Add(s3Key);
            DownloadCount++;
            return Task.CompletedTask;
        }
    }

    private sealed record StoredObject(byte[] Bytes, string Sha256);

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new HttpClientHandler(), disposeHandler: false);
    }
}
