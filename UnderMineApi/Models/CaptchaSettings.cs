namespace UnderMineApi.Models;

/// <summary>
/// Global settings and validation limits for the Telegram join-request captcha.
/// Missing database rows fall back to the Vault-backed CAPTCHA_* environment values.
/// </summary>
public static class CaptchaSettingsDefaults
{
    public const string EnabledSettingKey = "CaptchaEnabled";
    public const string ProtectedChatIdsSettingKey = "CaptchaProtectedChatIds";
    public const string TimeoutSecondsSettingKey = "CaptchaTimeoutSeconds";
    public const string MaxAttemptsSettingKey = "CaptchaMaxAttempts";
    public const string OptionsCountSettingKey = "CaptchaOptionsCount";

    public const int DefaultTimeoutSeconds = 180;
    public const int MinTimeoutSeconds = 10;
    public const int MaxTimeoutSeconds = 3600;
    public const int DefaultMaxAttempts = 2;
    public const int MinMaxAttempts = 1;
    public const int MaxMaxAttempts = 10;
    public const int DefaultOptionsCount = 6;
    public const int MinOptionsCount = 2;
    public const int MaxOptionsCount = 10;
    public const int MaxProtectedChats = 100;
}
