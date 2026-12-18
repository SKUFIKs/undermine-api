namespace UnderMineApi.DTOs;

public sealed class TimeZoneOptionDto
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

public sealed class TimeZoneSettingsDto
{
    public string TimeZone { get; set; } = string.Empty;
    public string DefaultTimeZone { get; set; } = string.Empty;
    public List<TimeZoneOptionDto> Options { get; set; } = new();
}

public sealed class TimeZoneSettingsUpdateDto
{
    public string TimeZone { get; set; } = string.Empty;
}

public sealed class TimeZonePublicDto
{
    public string TimeZone { get; set; } = string.Empty;
    public string Offset { get; set; } = string.Empty;
    public long ServerTimeUnix { get; set; }
}

public sealed class TelegramBotConfigDto
{
    public string TimeZone { get; set; } = string.Empty;
}
