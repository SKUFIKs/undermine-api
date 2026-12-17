namespace UnderMineApi.DTOs;

public sealed class TelegramBotCommandDto
{
    public string Key { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

public sealed class TelegramBotCommandRoleDto
{
    public string Role { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<string> DisabledCommands { get; set; } = new();
}

public sealed class TelegramBotCommandSettingsDto
{
    public List<TelegramBotCommandDto> Commands { get; set; } = new();
    public List<TelegramBotCommandRoleDto> Roles { get; set; } = new();
}

public sealed class TelegramBotCommandRoleUpdateDto
{
    public List<string>? DisabledCommands { get; set; }
}

public sealed class TelegramBotCommandAccessDto
{
    public string Role { get; set; } = string.Empty;
    public List<string> DisabledCommands { get; set; } = new();
}
