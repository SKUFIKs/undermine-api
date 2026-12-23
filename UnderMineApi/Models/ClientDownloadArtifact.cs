using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models;

/// <summary>
/// One downloadable client/launcher artifact or the manual build archive shown in the
/// Telegram bot's /download flow and managed from the admin panel.
/// </summary>
[Table("client_download_artifacts")]
public class ClientDownloadArtifact
{
    [Key]
    [Column("id")]
    public int Id { get; set; }

    [Required]
    [Column("platform")]
    [MaxLength(32)]
    public string Platform { get; set; } = string.Empty;

    [Required]
    [Column("variant")]
    [MaxLength(32)]
    public string Variant { get; set; } = string.Empty;

    [Required]
    [Column("title")]
    [MaxLength(80)]
    public string Title { get; set; } = string.Empty;

    [Required]
    [Column("version")]
    [MaxLength(64)]
    public string Version { get; set; } = string.Empty;

    [Required]
    [Column("download_url")]
    [MaxLength(1000)]
    public string DownloadUrl { get; set; } = string.Empty;

    [Column("mirror_url")]
    [MaxLength(1000)]
    public string? MirrorUrl { get; set; }

    [Column("s3_key")]
    [MaxLength(500)]
    public string? S3Key { get; set; }

    [Column("file_name")]
    [MaxLength(255)]
    public string? FileName { get; set; }

    [Column("size_bytes")]
    public long? SizeBytes { get; set; }

    [Column("sha256")]
    [MaxLength(64)]
    public string? Sha256 { get; set; }

    [Column("notes")]
    public string? Notes { get; set; }

    [Column("is_enabled")]
    public bool IsEnabled { get; set; }

    [Column("sort_order")]
    public int SortOrder { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [Column("updated_by")]
    [MaxLength(64)]
    public string? UpdatedBy { get; set; }
}

/// <summary>Shared constants for the client download catalog.</summary>
public static class ClientDownloadDefaults
{
    public const string EnabledSettingKey = "ClientDownloadsEnabled";
    public const string DisabledMessageSettingKey = "ClientDownloadsDisabledMessage";
    public const string CleanBuildDownloadsEnabledSettingKey = "CleanBuildDownloadsEnabled";
    public const string CleanBuildPlatform = "clean_build";
    public const string DefaultDisabledMessage =
        "Выдача клиента временно закрыта. Следите за новостями.";
    public const int MaxDisabledMessageLength = 500;
    public const string S3Prefix = "downloads/";

    public static readonly string[] PlatformOrder =
    {
        "windows",
        "macos_arm64",
        "macos_x64",
        "linux",
        "manual"
    };

    public static readonly IReadOnlyDictionary<string, string[]> AllowedVariants =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["windows"] = new[] { "setup_exe", "setup_msi", "portable_zip" },
            ["macos_arm64"] = new[] { "pkg", "portable_zip" },
            ["macos_x64"] = new[] { "pkg", "portable_zip" },
            ["linux"] = new[] { "appimage" },
            ["manual"] = new[] { "archive" }
        };

    public static bool IsKnownPlatform(string? platform) =>
        !string.IsNullOrEmpty(platform) && AllowedVariants.ContainsKey(platform);

    public static bool IsKnownVariant(string? platform, string? variant) =>
        !string.IsNullOrEmpty(platform) &&
        !string.IsNullOrEmpty(variant) &&
        AllowedVariants.TryGetValue(platform, out var variants) &&
        variants.Contains(variant, StringComparer.Ordinal);

    public static int PlatformRank(string platform)
    {
        var index = Array.IndexOf(PlatformOrder, platform);
        return index >= 0 ? index : int.MaxValue;
    }
}
