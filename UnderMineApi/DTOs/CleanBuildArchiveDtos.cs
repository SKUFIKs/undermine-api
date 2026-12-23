namespace UnderMineApi.DTOs;

/// <summary>
/// Public description of the clean client archive for an active server. The stable
/// <see cref="DownloadUrl"/> always points at the current server build and redirects to the
/// immutable CDN object for that build.
/// </summary>
public class CleanBuildArchiveDto
{
    public long ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string GameVersion { get; set; } = string.Empty;
    public string LoaderType { get; set; } = string.Empty;
    public string? LoaderVersion { get; set; }
    public string? BuildId { get; set; }
    public string? BuildName { get; set; }

    /// <summary>ready, missing, no_build or empty.</summary>
    public string Status { get; set; } = "no_build";

    public string? FileName { get; set; }
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public int? FileCount { get; set; }
    public string? DownloadUrl { get; set; }
    public string? DescriptionHtml { get; set; }
}

/// <summary>Admin view of a clean server archive, including storage details and the stable link.</summary>
public sealed class CleanBuildArchiveAdminDto : CleanBuildArchiveDto
{
    public bool IsActive { get; set; }
    public bool DistributionEnabled { get; set; } = true;
    public bool DescriptionIsCustom { get; set; }
    public string? DirectUrl { get; set; }
    public string? Error { get; set; }
}

/// <summary>Request to enable or hide the clean archive of one active server from distribution.</summary>
public sealed class CleanBuildDistributionUpdateDto
{
    public bool Enabled { get; set; }
}

/// <summary>Request to replace or reset the rich-text description of one clean server archive.</summary>
public sealed class CleanBuildDescriptionUpdateDto
{
    /// <summary>Telegram-safe HTML; null or blank resets to the generated default template.</summary>
    public string? DescriptionHtml { get; set; }
}
