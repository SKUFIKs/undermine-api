using UnderMineApi.Models;

namespace UnderMineApi.DTOs;

/// <summary>Runtime settings of the join-request captcha, shared by admin and bot APIs.</summary>
public sealed class CaptchaSettingsDto
{
    public bool Enabled { get; set; }
    public List<long> ProtectedChatIds { get; set; } = new();
    public int TimeoutSec { get; set; } = CaptchaSettingsDefaults.DefaultTimeoutSeconds;
    public int MaxAttempts { get; set; } = CaptchaSettingsDefaults.DefaultMaxAttempts;
    public int OptionsCount { get; set; } = CaptchaSettingsDefaults.DefaultOptionsCount;
}

public sealed class CaptchaSettingsUpdateDto
{
    public bool Enabled { get; set; }
    public List<long>? ProtectedChatIds { get; set; }
    public int TimeoutSec { get; set; } = CaptchaSettingsDefaults.DefaultTimeoutSeconds;
    public int MaxAttempts { get; set; } = CaptchaSettingsDefaults.DefaultMaxAttempts;
    public int OptionsCount { get; set; } = CaptchaSettingsDefaults.DefaultOptionsCount;
}
