namespace UnderMineApi.DTOs;

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using UnderMineApi.Services.Registration;

public class RegRequestDto
{
    [Required]
    [StringLength(LoginPolicy.MaxLength)]
    [RegularExpression(LoginPolicy.Pattern, ErrorMessage = "Username contains invalid characters.")]
    public string Login { get; set; } = string.Empty;

    [Required]
    public string Password { get; set; } = string.Empty;

    [Required]
    [JsonPropertyName("deviceID")]
    public string DeviceId { get; set; } = string.Empty;
}
public class LogRequestDto
{
    [Required]
    [StringLength(LoginPolicy.MaxLength)]
    [RegularExpression(LoginPolicy.Pattern, ErrorMessage = "Username contains invalid characters.")]
    [JsonPropertyName("login")]
    public string Login { get; set; } = string.Empty;

    [Required]
    [JsonPropertyName("password")]
    public string Password { get; set; } = string.Empty;

}

public class AuthResponseDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public long UserId { get; set; } 
    public string Login { get; set; } = string.Empty;

    /// <summary>True when the account was created but still needs Telegram confirmation.</summary>
    public bool RequiresVerification { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ChallengeId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BotLink { get; set; }

    /// <summary>UTC expiry of the deep-link challenge.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ExpiresAt { get; set; }
}


public class LoginResponseDto : AuthResponseDto
{
    public string Token { get; set; } = string.Empty;
    public int ExpiresIn { get; set; }
}

public class ValidationResponseDto
{
    public bool Valid { get; set; }
    public string Message { get; set; } = string.Empty;
}

public class ChangePasswordRequestDto
{
    [Required]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required]
    public string NewPassword { get; set; } = string.Empty;
}
