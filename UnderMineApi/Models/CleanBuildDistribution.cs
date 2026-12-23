namespace UnderMineApi.Models;

/// <summary>
/// Global settings keys for per-server clean build distribution. Servers are distributed
/// by default; disabling one adds its id to the persisted disabled list.
/// </summary>
public static class CleanBuildDistributionDefaults
{
    public const string DisabledServersSettingKey = "CleanBuildDistributionDisabledServers";
    public const string DescriptionSettingPrefix = "CleanBuildDescription:";
}
