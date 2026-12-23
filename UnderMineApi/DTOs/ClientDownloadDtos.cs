namespace UnderMineApi.DTOs;

/// <summary>Public download catalog consumed by the Telegram bot (cached snapshot).</summary>
public sealed class ClientDownloadsDto
{
    public bool Enabled { get; set; }
    public string DisabledMessage { get; set; } = string.Empty;
    public bool AccessGateBlocked { get; set; }
    public List<ClientDownloadPlatformDto> Platforms { get; set; } = new();
}

public sealed class ClientDownloadPlatformDto
{
    public string Platform { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public List<ClientDownloadArtifactDto> Artifacts { get; set; } = new();
}

public sealed class ClientDownloadArtifactDto
{
    public string Variant { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public string? MirrorUrl { get; set; }
    public string? FileName { get; set; }
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? DescriptionHtml { get; set; }
    public string? ServerName { get; set; }
    public string? BuildName { get; set; }
    public string? GameVersion { get; set; }
    public string? LoaderType { get; set; }
    public string? LoaderVersion { get; set; }
}

/// <summary>Settings + complete artifact list for the admin panel.</summary>
public sealed class ClientDownloadsAdminDto
{
    public bool Enabled { get; set; }
    public bool CleanBuildDownloadsEnabled { get; set; } = true;
    public string DisabledMessage { get; set; } = string.Empty;
    public List<ClientDownloadArtifactAdminDto> Artifacts { get; set; } = new();
}

public sealed class ClientDownloadArtifactAdminDto
{
    public int Id { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string Variant { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public string? MirrorUrl { get; set; }
    public string? S3Key { get; set; }
    public string? FileName { get; set; }
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? Notes { get; set; }
    public bool IsEnabled { get; set; }
    public int SortOrder { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed class ClientDownloadsSettingsUpdateDto
{
    public bool Enabled { get; set; }
    public bool? CleanBuildDownloadsEnabled { get; set; }
    public string? DisabledMessage { get; set; }
}

public sealed class ClientDownloadsSettingsDto
{
    public bool Enabled { get; set; }
    public bool CleanBuildDownloadsEnabled { get; set; } = true;
    public string DisabledMessage { get; set; } = string.Empty;
}

public sealed class ClientDownloadArtifactUpsertDto
{
    public string Platform { get; set; } = string.Empty;
    public string Variant { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public string? MirrorUrl { get; set; }
    public string? Notes { get; set; }
    public bool IsEnabled { get; set; }
    public int SortOrder { get; set; }
}

public sealed class GitHubSyncResultDto
{
    public string Tag { get; set; } = string.Empty;
    public string? Name { get; set; }
    public bool Prerelease { get; set; }
    public int Created { get; set; }
    public int Updated { get; set; }
    public List<ClientDownloadArtifactAdminDto> Artifacts { get; set; } = new();
}

/// <summary>Short download status returned to the Telegram admin screen.</summary>
public sealed class TelegramAdminDownloadsStatusDto
{
    public bool Enabled { get; set; }
    public bool CleanBuildDownloadsEnabled { get; set; } = true;
    public string DisabledMessage { get; set; } = string.Empty;
    public int ActivePlatformsCount { get; set; }
}

public sealed class TelegramAdminDownloadsToggleRequestDto
{
    public long ActorTelegramId { get; set; }
    public bool Enabled { get; set; }
    public string? DisabledMessage { get; set; }
}
