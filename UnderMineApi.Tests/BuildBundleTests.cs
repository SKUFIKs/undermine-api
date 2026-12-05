using System.Collections.Generic;
using System.Linq;
using UnderMineApi.DTOs;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public class BuildBundleTests
{
    private static ClientManifestFile File(string path, long size) => new()
    {
        Path = path,
        Size = size,
        Sha256 = "abc",
        Policy = SyncPolicy.ForceSync,
        Url = "https://cdn/" + path
    };

    [Fact]
    public void GroupsSmallFilesByTopLevelDirectoryAndTargetSize()
    {
        var files = new List<ClientManifestFile>
        {
            File("assets/a", 6),
            File("assets/b", 6),
            File("assets/c", 6),
            File("config/a.json", 6),
            File("config/b.json", 6)
        };

        var plans = BuildBundleService.BuildPlans(
            files, targetBytes: 12, maxFileBytes: 10, minFiles: 2);

        Assert.Equal(2, plans.Count);
        Assert.Equal(2, plans[0].Count);
        Assert.Equal(2, plans[1].Count);
        Assert.DoesNotContain(plans.SelectMany(p => p), f => f.Path == "assets/c");
    }

    [Fact]
    public void LeavesLargeFilesOutOfBundles()
    {
        var files = new List<ClientManifestFile>
        {
            File("mods/large.jar", 1024),
            File("mods/small-a.jar", 8),
            File("mods/small-b.jar", 8)
        };

        var plans = BuildBundleService.BuildPlans(
            files, targetBytes: 1024, maxFileBytes: 16, minFiles: 2);

        var plan = Assert.Single(plans);
        Assert.Equal(2, plan.Count);
        Assert.DoesNotContain(plan, f => f.Path == "mods/large.jar");
    }

    [Fact]
    public void DiscardsSingleFileLeftovers()
    {
        var files = new List<ClientManifestFile>
        {
            File("assets/a", 6),
            File("assets/b", 6),
            File("assets/c", 6)
        };

        var plans = BuildBundleService.BuildPlans(
            files, targetBytes: 12, maxFileBytes: 10, minFiles: 2);

        var plan = Assert.Single(plans);
        Assert.Equal("assets/a", plan[0].Path);
        Assert.Equal("assets/b", plan[1].Path);
    }
}
