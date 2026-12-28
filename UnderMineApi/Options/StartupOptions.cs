using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace UnderMineApi.Options;

public sealed class JwtOptions
{
    public string Key { get; set; } = string.Empty;
    public string Issuer { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
}

public sealed class ServerAuthOptions
{
    /// <summary>Lifetime of a one-time server proof in seconds (recommended: 60).</summary>
    public int ProofTtlSeconds { get; set; } = 60;

    /// <summary>
    /// Optional base64 PKCS#8 P-256 private key or PEM. When empty the API generates and
    /// persists a shared P-256 key in server_proof_signing_keys.
    /// </summary>
    public string? ProofSigningKey { get; set; }

    public string ProofSigningKeyId { get; set; } = "server-proof-config";

    /// <summary>
    /// Verify the Ed25519 challenge signature forwarded by the client. Disable only for a
    /// temporary migration window; production should keep this enabled.
    /// </summary>
    public bool RequireChallengeSignature { get; set; }

    /// <summary>
    /// Temporary compatibility switch for old authmod versions that still call /validate-token
    /// with a user bearer token. Disable after all servers and clients support protocol v3.
    /// </summary>
    public bool LegacyUserTokenValidationEnabled { get; set; } = true;

    public int ProofRetentionHours { get; set; } = 24;
    public int CleanupIntervalMinutes { get; set; } = 60;
    public int MaxActiveKeysPerServer { get; set; } = 5;

    /// <summary>
    /// Optional shared <c>X-Internal-Token</c> that lets game servers register their
    /// Ed25519 public key automatically. When empty, <c>ServerChat:InternalToken</c> is
    /// used as a fallback. Automatic registration is disabled when both are empty.
    /// </summary>
    public string KeyRegistrationToken { get; set; } = string.Empty;
}

public sealed class S3Options
{
    public string Endpoint { get; set; } = string.Empty;
    public string AccessKey { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public string Bucket { get; set; } = string.Empty;
    public string CdnBaseUrl { get; set; } = string.Empty;
    public bool UseSsl { get; set; }
    public bool PublicRead { get; set; } = true;

    /// <summary>
    /// When false (the default for Garage), the API never creates the bucket or changes its
    /// policy. The bucket, access key and website are provisioned once by garage-bootstrap.yml.
    /// </summary>
    public bool ManageBucket { get; set; }
}

public sealed class BuildOptions
{
    public string RootPath { get; set; } = "builds";

    /// <summary>
    /// Only one node should process the build queue (prod-1). Standby/DR replicas set this
    /// to false and are started with the queue worker disabled.
    /// </summary>
    public bool WorkerEnabled { get; set; } = true;

    /// <summary>
    /// Maximum Java heap for Forge/NeoForge installers. The JVM default is derived from the
    /// container limit and is too small for the 1.21+ mapping processors.
    /// </summary>
    public int InstallerMaxHeapMb { get; set; } = 1024;
}

public sealed class DatabaseOptions
{
    /// <summary>
    /// Migrations run once on the primary. API replicas set this to false and rely on the
    /// already-migrated schema. <c>--migrate-only</c> forces a run regardless of this flag.
    /// </summary>
    public bool MigrateOnStartup { get; set; } = true;
}

public sealed class BootstrapAdminOptions
{
    public bool Enabled { get; set; } = true;
    public string? Username { get; set; }
    public string? Password { get; set; }
}

public sealed class TelegramBotOptions
{
    public bool Enabled { get; set; }
    public bool VerificationRequired { get; set; }
    public string Username { get; set; } = string.Empty;
    public string InternalToken { get; set; } = string.Empty;
    public int ChallengeTtlMinutes { get; set; } = 15;
    public int CodeTtlMinutes { get; set; } = 10;
    public int MaxCodeAttempts { get; set; } = 5;
    public int ResendCooldownSeconds { get; set; } = 60;
    public int UnverifiedAccountRetentionHours { get; set; } = 24;
    public int CleanupIntervalMinutes { get; set; } = 60;
    public int SupportNewTicketCooldownSeconds { get; set; } = 300;
    public int SupportMaxConsecutiveUserMessages { get; set; } = 3;
    public int SupportRetentionDays { get; set; } = 90;
    public bool NotificationsEnabled { get; set; } = true;
    public long? AdminAlertChatId { get; set; }
    public int ServerDownFailureThreshold { get; set; } = 2;
    public double ServerLowTpsThreshold { get; set; } = 15.0;
    public int ServerLowTpsSamples { get; set; } = 2;
    public int ServerLowTpsCooldownMinutes { get; set; } = 15;
    public int NotificationMaxAttempts { get; set; } = 5;
    public int NotificationLeaseSeconds { get; set; } = 60;
    public int NotificationRetentionDays { get; set; } = 7;

    /// <summary>Bot username without the leading <c>@</c>.</summary>
    public string NormalizedUsername => Username.Trim().TrimStart('@');

    public bool CanCreateChallenges =>
        Enabled && !string.IsNullOrWhiteSpace(NormalizedUsername);
}

public sealed class ServerChatOptions
{
    public bool Enabled { get; set; }
    public string InternalToken { get; set; } = string.Empty;
    public int RetentionDays { get; set; } = 30;
    public int RetentionIntervalHours { get; set; } = 24;
    public int MaxMessageLength { get; set; } = 1000;
}

public sealed class PlayerStatsOptions
{
    /// <summary>Accept player statistics batches from the authmod (<c>POST /api/v1.0/server-stats</c>).</summary>
    public bool Enabled { get; set; }

    /// <summary>Dedicated shared <c>X-Internal-Token</c>; never falls back to the chat or auth-key token.</summary>
    public string InternalToken { get; set; } = string.Empty;

    /// <summary>Delete stored player stats after this many days (0 = keep until the server is deleted).</summary>
    public int RetentionDays { get; set; }

    public int RetentionIntervalHours { get; set; } = 24;

    /// <summary>Upper bound for the number of stat entries in one ingest request.</summary>
    public int MaxStatsPerBatch { get; set; } = 5000;
}

public sealed class ServerStatsOptions
{
    public int TimeoutSeconds { get; set; } = 5;
    public int MaxResponseBytes { get; set; } = 1024 * 1024;
    public int RetentionDays { get; set; } = 14;
    public int RetentionIntervalHours { get; set; } = 24;
    public int MaxSeriesPoints { get; set; } = 400;
}

public sealed class JavaRuntimeOptions
{
    public string RootPath { get; set; } = "java";
    public string AdoptiumApiBaseUrl { get; set; } = "https://api.adoptium.net";
    public int CacheHours { get; set; } = 24;
    public int MinMajor { get; set; } = 8;
    public int MaxMajor { get; set; } = 64;
    public long MaxArchiveBytes { get; set; } = 250L * 1024 * 1024;
}

/// <summary>
/// Registers startup-only options models. Their purpose is validation, not consumption: the
/// services still read configuration directly, but ValidateOnStart turns a missing/incorrect
/// key into a clear startup failure instead of a runtime 500.
/// </summary>
public static class StartupOptionsExtensions
{
    public static IServiceCollection AddValidatedStartupOptions(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<JwtOptions>()
            .Bind(configuration.GetSection("Jwt"))
            .Validate(o => !string.IsNullOrWhiteSpace(o.Key) && o.Key.Length >= 32,
                "Jwt:Key is required and must be at least 32 characters long.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Issuer) && !string.IsNullOrWhiteSpace(o.Audience),
                "Jwt:Issuer and Jwt:Audience are required.")
            .ValidateOnStart();

        services.AddOptions<ServerAuthOptions>()
            .Bind(configuration.GetSection("ServerAuth"))
            .Validate(o => o.ProofTtlSeconds is >= 10 and <= 300,
                "ServerAuth:ProofTtlSeconds must be between 10 and 300.")
            .Validate(o => IsValidServerProofSigningKey(o.ProofSigningKey),
                "ServerAuth:ProofSigningKey must be a base64 PKCS#8 or PEM P-256 private key.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProofSigningKeyId) && o.ProofSigningKeyId.Length <= 64,
                "ServerAuth:ProofSigningKeyId must be 1-64 characters.")
            .Validate(o => o.ProofRetentionHours is >= 1 and <= 720,
                "ServerAuth:ProofRetentionHours must be between 1 and 720.")
            .Validate(o => o.CleanupIntervalMinutes is >= 1 and <= 1440,
                "ServerAuth:CleanupIntervalMinutes must be between 1 and 1440.")
            .Validate(o => o.MaxActiveKeysPerServer is >= 1 and <= 20,
                "ServerAuth:MaxActiveKeysPerServer must be between 1 and 20.")
            .Validate(o => string.IsNullOrWhiteSpace(o.KeyRegistrationToken) || o.KeyRegistrationToken.Trim().Length >= 32,
                "ServerAuth:KeyRegistrationToken must be at least 32 characters when configured.")
            .ValidateOnStart();

        services.AddOptions<S3Options>()
            .Bind(configuration.GetSection("S3"))
            .Validate(o => !string.IsNullOrWhiteSpace(o.Endpoint), "S3:Endpoint is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.AccessKey) && !string.IsNullOrWhiteSpace(o.SecretKey),
                "S3:AccessKey and S3:SecretKey are required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Bucket), "S3:Bucket is required.")
            .Validate(o => Uri.TryCreate(o.CdnBaseUrl, UriKind.Absolute, out _),
                "S3:CdnBaseUrl must be an absolute URL (e.g. https://cdn.example.com).")
            .ValidateOnStart();

        services.AddOptions<BuildOptions>()
            .Bind(configuration.GetSection("Build"))
            .Validate(o => !string.IsNullOrWhiteSpace(o.RootPath), "Build:RootPath cannot be empty.")
            .Validate(o => o.InstallerMaxHeapMb >= 256 && o.InstallerMaxHeapMb <= 4096,
                "Build:InstallerMaxHeapMb must be between 256 and 4096.")
            .ValidateOnStart();

        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection("Database"))
            .ValidateOnStart();

        services.AddOptions<BootstrapAdminOptions>()
            .Bind(configuration.GetSection("BootstrapAdmin"))
            .ValidateOnStart();

        services.AddOptions<TelegramBotOptions>()
            .Bind(configuration.GetSection("TelegramBot"))
            .Validate(o => !o.VerificationRequired || o.Enabled,
                "TelegramBot:VerificationRequired=true requires TelegramBot:Enabled=true.")
            .Validate(o => !o.VerificationRequired || !string.IsNullOrWhiteSpace(o.NormalizedUsername),
                "TelegramBot:Username is required when TelegramBot:VerificationRequired=true.")
            .Validate(o => !o.Enabled || (!string.IsNullOrWhiteSpace(o.InternalToken) && o.InternalToken.Length >= 32),
                "TelegramBot:InternalToken must be at least 32 characters when TelegramBot:Enabled=true.")
            .Validate(o => o.ChallengeTtlMinutes > 0,
                "TelegramBot:ChallengeTtlMinutes must be greater than zero.")
            .Validate(o => o.CodeTtlMinutes > 0,
                "TelegramBot:CodeTtlMinutes must be greater than zero.")
            .Validate(o => o.MaxCodeAttempts > 0,
                "TelegramBot:MaxCodeAttempts must be greater than zero.")
            .Validate(o => o.ResendCooldownSeconds >= 0,
                "TelegramBot:ResendCooldownSeconds cannot be negative.")
            .Validate(o => o.UnverifiedAccountRetentionHours >= 0,
                "TelegramBot:UnverifiedAccountRetentionHours cannot be negative.")
            .Validate(o => o.CleanupIntervalMinutes > 0,
                "TelegramBot:CleanupIntervalMinutes must be greater than zero.")
            .Validate(o => o.SupportNewTicketCooldownSeconds >= 0,
                "TelegramBot:SupportNewTicketCooldownSeconds cannot be negative.")
            .Validate(o => o.SupportMaxConsecutiveUserMessages > 0,
                "TelegramBot:SupportMaxConsecutiveUserMessages must be greater than zero.")
            .Validate(o => o.SupportRetentionDays >= 0,
                "TelegramBot:SupportRetentionDays cannot be negative.")
            .Validate(o => !o.AdminAlertChatId.HasValue || o.AdminAlertChatId.Value != 0,
                "TelegramBot:AdminAlertChatId must be null or a non-zero Telegram chat id.")
            .Validate(o => o.ServerDownFailureThreshold >= 1,
                "TelegramBot:ServerDownFailureThreshold must be at least 1.")
            .Validate(o => o.ServerLowTpsThreshold >= 0,
                "TelegramBot:ServerLowTpsThreshold cannot be negative.")
            .Validate(o => o.ServerLowTpsSamples >= 1,
                "TelegramBot:ServerLowTpsSamples must be at least 1.")
            .Validate(o => o.ServerLowTpsCooldownMinutes >= 0,
                "TelegramBot:ServerLowTpsCooldownMinutes cannot be negative.")
            .Validate(o => o.NotificationMaxAttempts >= 1,
                "TelegramBot:NotificationMaxAttempts must be at least 1.")
            .Validate(o => o.NotificationLeaseSeconds >= 1,
                "TelegramBot:NotificationLeaseSeconds must be at least 1.")
            .Validate(o => o.NotificationRetentionDays >= 0,
                "TelegramBot:NotificationRetentionDays cannot be negative.")
            .ValidateOnStart();

        services.AddOptions<ServerChatOptions>()
            .Bind(configuration.GetSection("ServerChat"))
            .Validate(o => !o.Enabled ||
                           (!string.IsNullOrWhiteSpace(o.InternalToken) && o.InternalToken.Length >= 32),
                "ServerChat:InternalToken must be at least 32 characters when ServerChat:Enabled=true.")
            .Validate(o => o.RetentionDays is >= 0 and <= 365,
                "ServerChat:RetentionDays must be between 0 and 365.")
            .Validate(o => o.RetentionIntervalHours is >= 1 and <= 168,
                "ServerChat:RetentionIntervalHours must be between 1 and 168.")
            .Validate(o => o.MaxMessageLength is >= 100 and <= 4000,
                "ServerChat:MaxMessageLength must be between 100 and 4000.")
            .ValidateOnStart();

        services.AddOptions<PlayerStatsOptions>()
            .Bind(configuration.GetSection("PlayerStats"))
            .Validate(o => !o.Enabled ||
                           (!string.IsNullOrWhiteSpace(o.InternalToken) && o.InternalToken.Length >= 32),
                "PlayerStats:InternalToken must be at least 32 characters when PlayerStats:Enabled=true.")
            .Validate(o => o.RetentionDays is >= 0 and <= 3650,
                "PlayerStats:RetentionDays must be between 0 and 3650.")
            .Validate(o => o.RetentionIntervalHours is >= 1 and <= 168,
                "PlayerStats:RetentionIntervalHours must be between 1 and 168.")
            .Validate(o => o.MaxStatsPerBatch is >= 1 and <= 5000,
                "PlayerStats:MaxStatsPerBatch must be between 1 and 5000.")
            .ValidateOnStart();

        services.AddOptions<ServerStatsOptions>()
            .Bind(configuration.GetSection("ServerStats"))
            .Validate(o => o.TimeoutSeconds is >= 1 and <= 30,
                "ServerStats:TimeoutSeconds must be between 1 and 30.")
            .Validate(o => o.MaxResponseBytes is >= 1024 and <= 8 * 1024 * 1024,
                "ServerStats:MaxResponseBytes must be between 1024 and 8388608.")
            .Validate(o => o.RetentionDays is >= 0 and <= 365,
                "ServerStats:RetentionDays must be between 0 and 365.")
            .Validate(o => o.RetentionIntervalHours is >= 1 and <= 168,
                "ServerStats:RetentionIntervalHours must be between 1 and 168.")
            .Validate(o => o.MaxSeriesPoints is >= 50 and <= 2000,
                "ServerStats:MaxSeriesPoints must be between 50 and 2000.")
            .ValidateOnStart();

        services.AddOptions<JavaRuntimeOptions>()
            .Bind(configuration.GetSection("JavaRuntime"))
            .Validate(o => !string.IsNullOrWhiteSpace(o.RootPath),
                "JavaRuntime:RootPath cannot be empty.")
            .Validate(o => Uri.TryCreate(o.AdoptiumApiBaseUrl, UriKind.Absolute, out var uri) &&
                           uri.Scheme == Uri.UriSchemeHttps,
                "JavaRuntime:AdoptiumApiBaseUrl must be an absolute HTTPS URL.")
            .Validate(o => o.CacheHours >= 0,
                "JavaRuntime:CacheHours cannot be negative.")
            .Validate(o => o.MinMajor >= 8 && o.MaxMajor >= o.MinMajor,
                "JavaRuntime:MinMajor/MaxMajor must describe a valid Java version range.")
            .Validate(o => o.MaxArchiveBytes > 0,
                "JavaRuntime:MaxArchiveBytes must be greater than zero.")
            .ValidateOnStart();

        return services;
    }

    private static bool IsValidServerProofSigningKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;

        try
        {
            using var ecdsa = ECDsa.Create();
            var trimmed = value.Trim();
            if (trimmed.Contains("BEGIN", StringComparison.Ordinal))
                ecdsa.ImportFromPem(trimmed);
            else
                ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(trimmed), out _);
            return ecdsa.KeySize == 256;
        }
        catch
        {
            return false;
        }
    }
}
