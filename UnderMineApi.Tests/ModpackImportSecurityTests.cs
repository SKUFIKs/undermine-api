using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class ModpackImportSecurityTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "undermine-modpack-tests-" + Guid.NewGuid().ToString("N"));

    public ModpackImportSecurityTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData("http://example.com/file.jar")]
    [InlineData("https://127.0.0.1/file.jar")]
    [InlineData("https://[::1]/file.jar")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://10.0.0.1/file.jar")]
    [InlineData("https://172.16.0.1/file.jar")]
    [InlineData("https://192.168.1.1/file.jar")]
    [InlineData("https://100.64.0.1/file.jar")]
    [InlineData("https://2130706433/file.jar")]
    [InlineData("https://0177.0.0.1/file.jar")]
    [InlineData("https://0x7f.0.0.1/file.jar")]
    [InlineData("https://localhost/file.jar")]
    [InlineData("https://metadata.google.internal/computeMetadata/v1/")]
    [InlineData("https://[::ffff:127.0.0.1]/file.jar")]
    [InlineData("https://[::ffff:169.254.169.254]/file.jar")]
    [InlineData("https://[fc00::1]/file.jar")]
    [InlineData("https://user:password@example.com/file.jar")]
    [InlineData("file:///etc/passwd")]
    [InlineData("not a url")]
    public void DownloadUrlPolicy_RejectsUnsafeTargets(string url)
    {
        Assert.False(ModpackImportService.TryValidateDownloadUriSyntax(url, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("https://93.184.216.34/files/mod.jar")]
    [InlineData("https://cdn.modrinth.com/data/project/version/mod.jar")]
    public void DownloadUrlPolicy_AllowsPublicHttps(string url)
    {
        Assert.True(ModpackImportService.TryValidateDownloadUriSyntax(url, out var uri, out var error), error);
        Assert.NotNull(uri);
    }

    [Fact]
    public async Task Download_RejectsHostResolvingToPrivateAddress()
    {
        var handler = new StubHttpMessageHandler(_ => JsonResponse("[]"));
        using var service = CreateService(
            handler,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));

        var destination = Path.Combine(_root, "downloaded.bin");
        var hashes = new Dictionary<string, string>
        {
            ["sha512"] = Convert.ToHexString(SHA512.HashData(new byte[] { 1 })).ToLowerInvariant()
        };

        var error = await Assert.ThrowsAsync<ModpackImportException>(() =>
            service.DownloadVerifiedAsync(
                "https://rebind.example/file.bin",
                destination,
                hashes,
                expectedSize: null,
                progress: null,
                displayPath: "file.bin",
                CancellationToken.None));

        Assert.Contains("non-public", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.Calls);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task Download_RequiresAValidHashBeforeAnyRequest()
    {
        var handler = new StubHttpMessageHandler(_ => JsonResponse("[]"));
        using var service = CreateService(handler);
        var destination = Path.Combine(_root, "unverified.bin");

        await Assert.ThrowsAsync<ModpackImportException>(() =>
            service.DownloadVerifiedAsync(
                "https://93.184.216.34/file.bin",
                destination,
                hashes: null,
                expectedSize: 10,
                progress: null,
                displayPath: "file.bin",
                CancellationToken.None));

        await Assert.ThrowsAsync<ModpackImportException>(() =>
            service.DownloadVerifiedAsync(
                "https://93.184.216.34/file.bin",
                destination,
                hashes: new Dictionary<string, string> { ["sha1"] = "not-a-sha1" },
                expectedSize: 10,
                progress: null,
                displayPath: "file.bin",
                CancellationToken.None));

        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Download_StreamsAndVerifiesHash()
    {
        var content = Encoding.UTF8.GetBytes("verified mod payload");
        var sha512 = Convert.ToHexString(SHA512.HashData(content)).ToLowerInvariant();
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(content)
        });
        using var service = CreateService(handler);
        var destination = Path.Combine(_root, "mods", "mod.jar");

        await service.DownloadVerifiedAsync(
            "https://93.184.216.34/mod.jar",
            destination,
            new Dictionary<string, string> { ["sha512"] = sha512 },
            expectedSize: content.Length,
            progress: null,
            displayPath: "mods/mod.jar",
            CancellationToken.None);

        Assert.Equal(content, await File.ReadAllBytesAsync(destination));
        Assert.Equal(1, handler.Calls);
        Assert.False(File.Exists(destination + ".part"));
    }

    [Fact]
    public async Task Download_EnforcesStreamingByteBudgetAndCleansPartFile()
    {
        var content = Encoding.UTF8.GetBytes("0123456789");
        var sha512 = Convert.ToHexString(SHA512.HashData(content)).ToLowerInvariant();
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(content)
        });
        using var service = CreateService(handler);
        var destination = Path.Combine(_root, "mods", "too-large.jar");

        await Assert.ThrowsAsync<ModpackImportException>(() =>
            service.DownloadVerifiedAsync(
                "https://93.184.216.34/too-large.jar",
                destination,
                new Dictionary<string, string> { ["sha512"] = sha512 },
                expectedSize: null,
                progress: null,
                displayPath: "mods/too-large.jar",
                CancellationToken.None,
                totalBudget: new ModpackImportService.DownloadByteBudget(5)));

        Assert.False(File.Exists(destination));
        Assert.False(File.Exists(destination + ".part"));
    }

    [Fact]
    public async Task Download_ValidatesRedirectTargetBeforeFollowingIt()
    {
        var handler = new StubHttpMessageHandler(call =>
        {
            if (call == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://127.0.0.1/internal");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("should not be reached"))
            };
        });
        using var service = CreateService(handler);
        var destination = Path.Combine(_root, "mods", "redirect.jar");
        var hashes = new Dictionary<string, string> { ["sha1"] = new string('a', 40) };

        await Assert.ThrowsAsync<ModpackImportException>(() =>
            service.DownloadVerifiedAsync(
                "https://93.184.216.34/redirect",
                destination,
                hashes,
                expectedSize: null,
                progress: null,
                displayPath: "mods/redirect.jar",
                CancellationToken.None));

        Assert.Equal(1, handler.Calls);
        Assert.False(File.Exists(destination));
    }

    [Theory]
    [InlineData("http://127.0.0.1/file.jar", true)]
    [InlineData("https://127.0.0.1/file.jar", true)]
    [InlineData("https://cdn.example.com/file.jar", false)]
    public void ReadDescriptor_RejectsUnsafeOrMissingHashes(string url, bool includeValidHash)
    {
        var sha = new string('a', 128);
        var hashes = includeValidHash ? $",\"hashes\":{{\"sha512\":\"{sha}\"}}" : string.Empty;
        var json = $$"""
        {
          "game": "minecraft",
          "files": [
            {
              "path": "mods/test.jar",
              "downloads": ["{{url}}"]{{hashes}}
            }
          ]
        }
        """;
        var archive = CreateZip(("modrinth.index.json", Encoding.UTF8.GetBytes(json)));
        using var service = CreateService(new StubHttpMessageHandler(_ => JsonResponse("[]")));

        Assert.Throws<ModpackImportException>(() => service.ReadDescriptor(archive));
    }

    [Fact]
    public void ReadDescriptor_RejectsManifestOverDecompressedLimit()
    {
        var archive = Path.Combine(_root, "bomb.mrpack");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("modrinth.index.json");
            using var stream = entry.Open();
            stream.Write(new byte[ModpackImportService.MaxManifestBytes + 1]);
        }

        using var service = CreateService(new StubHttpMessageHandler(_ => JsonResponse("[]")));
        var error = Assert.Throws<ModpackImportException>(() => service.ReadDescriptor(archive));
        Assert.Contains("maximum allowed size", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadDescriptor_AcceptsValidPublicManifest()
    {
        var sha = new string('a', 128);
        var json = $$"""
        {
          "game": "minecraft",
          "files": [
            {
              "path": "mods/example.jar",
              "hashes": { "sha512": "{{sha}}" },
              "downloads": [ "https://cdn.modrinth.com/data/example/example.jar" ]
            }
          ]
        }
        """;
        var archive = CreateZip(("modrinth.index.json", Encoding.UTF8.GetBytes(json)));
        using var service = CreateService(new StubHttpMessageHandler(_ => JsonResponse("[]")));

        var descriptor = service.ReadDescriptor(archive);

        Assert.Equal(ModpackImportService.FormatModrinth, descriptor.Format);
        Assert.Single(descriptor.Index.Files);
        Assert.Equal("mods/example.jar", descriptor.Index.Files[0].Path);
    }

    [Fact]
    public void ApplyOverrides_EnforcesUncompressedByteLimit()
    {
        var archive = CreateZip(("overrides/config.txt", Encoding.UTF8.GetBytes("0123456789")));
        var output = Path.Combine(_root, "overrides-out");
        Directory.CreateDirectory(output);
        var config = Config(("ModpackImport:MaxOverrideBytes", "5"));
        using var service = CreateService(new StubHttpMessageHandler(_ => JsonResponse("[]")), config);

        Assert.Throws<ModpackImportException>(() =>
            service.ApplyOverrides(archive, output, new[] { "overrides/" }, CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(output, "config.txt")));
        Assert.Empty(Directory.EnumerateFiles(output));
    }

    [Fact]
    public void ApplyOverrides_EnforcesEntryCountLimit()
    {
        var archive = Path.Combine(_root, "many-overrides.mrpack");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "overrides/a.txt", "overrides/b.txt" })
            {
                var entry = zip.CreateEntry(name);
                using var stream = entry.Open();
                stream.WriteByte(1);
            }
        }

        var output = Path.Combine(_root, "overrides-count-out");
        Directory.CreateDirectory(output);
        var config = Config(("ModpackImport:MaxOverrideEntries", "1"));
        using var service = CreateService(new StubHttpMessageHandler(_ => JsonResponse("[]")), config);

        Assert.Throws<ModpackImportException>(() =>
            service.ApplyOverrides(archive, output, new[] { "overrides/" }, CancellationToken.None));
    }

    [Fact]
    public async Task ApplyOverrides_ExtractsNormalOverrideFiles()
    {
        var archive = CreateZip(("overrides/config/settings.txt", Encoding.UTF8.GetBytes("enabled=true")));
        var output = Path.Combine(_root, "overrides-valid-out");
        Directory.CreateDirectory(output);
        using var service = CreateService(new StubHttpMessageHandler(_ => JsonResponse("[]")));

        var count = service.ApplyOverrides(archive, output, new[] { "overrides/" }, CancellationToken.None);

        Assert.Equal(1, count);
        Assert.Equal("enabled=true", await File.ReadAllTextAsync(Path.Combine(output, "config", "settings.txt")));
    }

    private ModpackImportService CreateService(
        HttpMessageHandler handler,
        IConfiguration? config = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
    {
        config ??= Config();
        var factory = new StubHttpClientFactory(handler);
        var curseForge = new CurseForgeService(factory, config, NullLogger<CurseForgeService>.Instance);
        return new ModpackImportService(
            factory,
            config,
            NullLogger<ModpackImportService>.Instance,
            curseForge,
            new HttpClient(handler),
            dnsResolver);
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    private string CreateZip(params (string Name, byte[] Content)[] entries)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var stream = entry.Open();
            stream.Write(content);
        }
        return path;
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<int, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<int, HttpResponseMessage> responder) => _responder = responder;

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_responder(Calls));
        }
    }
}
