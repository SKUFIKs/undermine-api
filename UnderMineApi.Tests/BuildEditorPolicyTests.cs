using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class BuildEditorPolicyTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly BuildEditorService _service;
    private readonly BuildInstance _build;

    public BuildEditorPolicyTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _context = new AppDbContext(dbOptions);
        _context.Database.EnsureCreated();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["S3:CdnBaseUrl"] = "https://cdn.test",
                ["S3:AccessKey"] = "test-access",
                ["S3:SecretKey"] = "test-secret"
            })
            .Build();
        var s3 = new S3StorageService(
            config, new DummyHttpClientFactory(), NullLogger<S3StorageService>.Instance);
        var audit = new AdminAuditService(
            _context, NullLogger<AdminAuditService>.Instance, new HttpContextAccessor());
        _service = new BuildEditorService(
            _context, s3, config, audit, NullLogger<BuildEditorService>.Instance);

        var manifest = new ClientManifestResponse
        {
            BuildId = "build-policy-test",
            DisplayName = "Policy test",
            GameVersion = "1.21.1",
            LoaderType = "neoforge",
            PolicyVersion = 0,
            Files = new List<ClientManifestFile>
            {
                new()
                {
                    Path = "config/settings.toml", Sha256 = "a", Size = 1,
                    Policy = SyncPolicy.ForceSync, Url = "https://cdn.test/config/settings.toml"
                },
                new()
                {
                    Path = "mods/example.jar", Sha256 = "b", Size = 2,
                    Policy = SyncPolicy.ForceSync, Url = "https://cdn.test/mods/example.jar"
                }
            }
        };

        _build = new BuildInstance
        {
            Name = "Policy test",
            McVersion = "1.21.1",
            LoaderType = "neoforge",
            Status = "completed",
            BuildId = "build-policy-test",
            ManifestJson = JsonSerializer.Serialize(manifest),
            Files = new List<BuildFile>
            {
                new()
                {
                    Path = "config/settings.toml", Sha256 = "a", Size = 1,
                    Policy = SyncPolicy.ForceSync, S3Key = "builds/build-policy-test/config/settings.toml"
                },
                new()
                {
                    Path = "mods/example.jar", Sha256 = "b", Size = 2,
                    Policy = SyncPolicy.ForceSync, S3Key = "builds/build-policy-test/mods/example.jar"
                }
            }
        };
        _context.BuildInstances.Add(_build);
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task UpdateFilePolicy_NormalizesLegacyManifestAndUpdatesDbAndManifest()
    {
        var updated = await _service.UpdateFilePolicyAsync(
            _build.Id,
            new UpdateBuildFilePolicyRequest { Path = "mods/example.jar", Policy = "preserve" },
            "admin",
            CancellationToken.None);

        Assert.Equal(SyncPolicy.Preserve, updated.Policy);

        _context.Entry(_build).Reload();
        var dbFiles = await _context.BuildFiles
            .AsNoTracking()
            .Where(file => file.BuildInstanceId == _build.Id)
            .ToDictionaryAsync(file => file.Path);
        Assert.Equal(SyncPolicy.DownloadOnce, dbFiles["config/settings.toml"].Policy);
        Assert.Equal(SyncPolicy.Preserve, dbFiles["mods/example.jar"].Policy);

        var manifest = JsonSerializer.Deserialize<ClientManifestResponse>(_build.ManifestJson!)!;
        Assert.Equal(BuildManifestService.CurrentPolicyVersion, manifest.PolicyVersion);
        Assert.Equal(SyncPolicy.DownloadOnce, manifest.Files.Single(f => f.Path == "config/settings.toml").Policy);
        Assert.Equal(SyncPolicy.Preserve, manifest.Files.Single(f => f.Path == "mods/example.jar").Policy);

        var audit = await _context.AdminAudits.AsNoTracking().SingleAsync();
        Assert.Equal("update_build_file_policy", audit.Action);
        Assert.Contains("FORCE_SYNC -> PRESERVE", audit.Details);
    }

    [Fact]
    public async Task UpdateFilePolicy_AllowsExplicitForceSyncOverrideForConfig()
    {
        await _service.UpdateFilePolicyAsync(
            _build.Id,
            new UpdateBuildFilePolicyRequest { Path = "config/settings.toml", Policy = "FORCE_SYNC" },
            "admin",
            CancellationToken.None);

        _context.Entry(_build).Reload();
        var manifest = JsonSerializer.Deserialize<ClientManifestResponse>(_build.ManifestJson!)!;
        Assert.Equal(SyncPolicy.ForceSync, manifest.Files.Single(f => f.Path == "config/settings.toml").Policy);
        Assert.Equal(BuildManifestService.CurrentPolicyVersion, manifest.PolicyVersion);

        BuildManifestService.NormalizeClientPolicies(manifest);
        Assert.Equal(SyncPolicy.ForceSync, manifest.Files.Single(f => f.Path == "config/settings.toml").Policy);
    }

    [Fact]
    public async Task UpdateFilePolicy_RejectsInvalidPolicyAndMissingFile()
    {
        var invalid = await Assert.ThrowsAsync<BuildEditorException>(() =>
            _service.UpdateFilePolicyAsync(
                _build.Id,
                new UpdateBuildFilePolicyRequest { Path = "mods/example.jar", Policy = "ALWAYS" },
                "admin",
                CancellationToken.None));
        Assert.Equal(400, invalid.StatusCode);
        Assert.Equal("INVALID_POLICY", invalid.ErrorCode);

        var missing = await Assert.ThrowsAsync<BuildEditorException>(() =>
            _service.UpdateFilePolicyAsync(
                _build.Id,
                new UpdateBuildFilePolicyRequest { Path = "mods/missing.jar", Policy = "FORCE_SYNC" },
                "admin",
                CancellationToken.None));
        Assert.Equal(404, missing.StatusCode);
        Assert.Equal("BUILD_FILE_NOT_FOUND", missing.ErrorCode);
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new HttpClientHandler(), disposeHandler: false);
    }
}
