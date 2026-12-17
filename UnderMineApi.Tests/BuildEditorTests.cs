using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using UnderMineApi.DTOs;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public class BuildPathSafetyTests
{
    [Theory]
    [InlineData("mods/example.jar", "mods/example.jar")]
    [InlineData("config\\foo.json", "config/foo.json")]
    [InlineData("  assets/minecraft/lang/en_us.json  ", "assets/minecraft/lang/en_us.json")]
    public void NormalizeRelativePath_AcceptsValidPaths(string input, string expected)
    {
        Assert.Equal(expected, BuildPathSafety.NormalizeRelativePath(input));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("mods/../../evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("mods//file.txt")]
    [InlineData("mods/./file.txt")]
    [InlineData("mods/file.")]
    public void NormalizeRelativePath_RejectsTraversalAndInvalidSegments(string path)
    {
        Assert.Throws<BuildPathException>(() => BuildPathSafety.NormalizeRelativePath(path));
    }

    [Fact]
    public void ResolveUnderRoot_StaysInsideRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "undermine-build-editor-tests");

        var resolved = BuildPathSafety.ResolveUnderRoot(root, "mods/example.jar");

        Assert.StartsWith(Path.GetFullPath(root), resolved, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("mods", "example.jar"), resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToS3Key_UsesNormalizedPath()
    {
        Assert.Equal(
            "builds/abc123/mods/example.jar",
            BuildPathSafety.ToS3Key("abc123", "mods\\example.jar"));
    }
}

public class BuildFilePolicyTests
{
    [Theory]
    [InlineData("mods/example.jar", "FORCE_SYNC")]
    [InlineData("config/example.toml", "DOWNLOAD_ONCE")]
    [InlineData("config/defaultoptions/keybindings.txt", "DOWNLOAD_ONCE")]
    [InlineData("config/fzzy_config/keybinds.toml", "DOWNLOAD_ONCE")]
    [InlineData("defaultconfigs/example.toml", "FORCE_SYNC")]
    [InlineData("shaderpacks/pack.zip", "FORCE_SYNC")]
    [InlineData("saves/world/level.dat", "PRESERVE")]
    [InlineData("options.txt", "DOWNLOAD_ONCE")]
    public void ClassifyFile_AppliesLauncherPolicies(string path, string expected)
    {
        Assert.Equal(expected, BuildManifestService.ClassifyFile(path));
    }

    [Fact]
    public void NormalizeClientPolicies_DowngradesOnlyUserConfigs()
    {
        var manifest = new BuildManifestDto(
            "build",
            "Build",
            "1.20.1",
            "forge",
            "47.4.13",
            17,
            "net.minecraft.client.main.Main",
            new List<string>(),
            new List<string>(),
            new List<ManifestFileDto>
            {
                new("config/fzzy_config/keybinds.toml", "hash", 1, "FORCE_SYNC", "url"),
                new("mods/example.jar", "hash", 1, "FORCE_SYNC", "url"),
                new("saves/world/level.dat", "hash", 1, "PRESERVE", "url")
            });

        var normalized = BuildManifestService.NormalizeClientPolicies(manifest);

        Assert.Equal("DOWNLOAD_ONCE", normalized.Files[0].Policy);
        Assert.Equal("FORCE_SYNC", normalized.Files[1].Policy);
        Assert.Equal("PRESERVE", normalized.Files[2].Policy);
    }

    [Fact]
    public void NormalizeClientPolicies_LegacyManifest_DowngradesUserConfigs()
    {
        var manifest = new ClientManifestResponse
        {
            Files = new List<ClientManifestFile>
            {
                new() { Path = "config/defaultoptions/keybindings.txt", Policy = "FORCE_SYNC" },
                new() { Path = "mods/example.jar", Policy = "FORCE_SYNC" }
            }
        };

        var normalized = BuildManifestService.NormalizeClientPolicies(manifest);

        Assert.Equal("DOWNLOAD_ONCE", normalized.Files[0].Policy);
        Assert.Equal("FORCE_SYNC", normalized.Files[1].Policy);
    }

    [Fact]
    public void NormalizeClientPolicies_CurrentVersion_PreservesExplicitConfigOverride()
    {
        var manifest = new ClientManifestResponse
        {
            PolicyVersion = BuildManifestService.CurrentPolicyVersion,
            Files = new List<ClientManifestFile>
            {
                new() { Path = "config/settings.toml", Policy = "FORCE_SYNC" },
                new() { Path = "mods/example.jar", Policy = "FORCE_SYNC" }
            }
        };

        var normalized = BuildManifestService.NormalizeClientPolicies(manifest);

        Assert.Equal("FORCE_SYNC", normalized.Files[0].Policy);
        Assert.Equal("FORCE_SYNC", normalized.Files[1].Policy);
    }

    [Fact]
    public void NormalizeClientPolicies_CurrentDtoVersion_PreservesExplicitConfigOverride()
    {
        var manifest = new BuildManifestDto(
            "build",
            "Build",
            "1.20.1",
            "forge",
            "47.4.13",
            17,
            "net.minecraft.client.main.Main",
            new List<string>(),
            new List<string>(),
            new List<ManifestFileDto>
            {
                new("config/settings.toml", "hash", 1, "FORCE_SYNC", "url")
            },
            PolicyVersion: BuildManifestService.CurrentPolicyVersion);

        var normalized = BuildManifestService.NormalizeClientPolicies(manifest);

        Assert.Equal("FORCE_SYNC", normalized.Files[0].Policy);
    }

    [Fact]
    public void NormalizeClientPolicies_LegacyDto_StampsCurrentVersion()
    {
        var manifest = new BuildManifestDto(
            "build",
            "Build",
            "1.20.1",
            "forge",
            "47.4.13",
            17,
            "net.minecraft.client.main.Main",
            new List<string>(),
            new List<string>(),
            new List<ManifestFileDto>
            {
                new("config/settings.toml", "hash", 1, "FORCE_SYNC", "url"),
                new("mods/example.jar", "hash", 1, "FORCE_SYNC", "url")
            });

        var normalized = BuildManifestService.NormalizeClientPolicies(manifest);

        Assert.Equal("DOWNLOAD_ONCE", normalized.Files[0].Policy);
        Assert.Equal("FORCE_SYNC", normalized.Files[1].Policy);
        Assert.Equal(BuildManifestService.CurrentPolicyVersion, normalized.PolicyVersion);
    }

    [Fact]
    public void PolicyVersion_RoundTripsBetweenManifestShapes()
    {
        var clientManifest = new ClientManifestResponse
        {
            PolicyVersion = BuildManifestService.CurrentPolicyVersion,
            Files = new List<ClientManifestFile>
            {
                new() { Path = "config/settings.toml", Policy = "FORCE_SYNC" }
            }
        };

        var dto = JsonSerializer.Deserialize<BuildManifestDto>(
            JsonSerializer.Serialize(clientManifest))!;

        Assert.Equal(BuildManifestService.CurrentPolicyVersion, dto.PolicyVersion);
        Assert.Equal("FORCE_SYNC", dto.Files[0].Policy);
    }
}
