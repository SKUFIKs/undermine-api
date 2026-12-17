namespace UnderMineApi.Services.Registration;

/// <summary>
/// Validates the account login used by registration and authentication. Logins are written to
/// logs and used as audit actors, so whitespace and control characters are rejected up front.
/// </summary>
public static class LoginPolicy
{
    public const int MaxLength = 64;
    public const string Pattern = @"^[^\s\u0000-\u001F\u007F]+$";

    public static bool TryNormalize(string? raw, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;

        var value = raw ?? string.Empty;
        if (value.Length == 0)
        {
            error = "Username is required.";
            return false;
        }

        if (value.Length > MaxLength)
        {
            error = $"Username must be at most {MaxLength} characters.";
            return false;
        }

        foreach (var character in value)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                error = "Username contains invalid characters.";
                return false;
            }
        }

        normalized = value;
        return true;
    }
}
