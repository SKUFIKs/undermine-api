namespace UnderMineApi.Services;

/// <summary>
/// Parses the address stored in <c>server_manifests.ip_address</c>. Minecraft clients
/// normally use <c>host</c> or <c>host:port</c>; IPv6 literals must be wrapped in
/// brackets when a port is present (<c>[2001:db8::1]:25565</c>).
/// </summary>
public static class MinecraftServerAddress
{
    public const int DefaultPort = 25565;
    private const int MaxHostLength = 255;

    public static bool TryParse(
        string? rawAddress,
        out string host,
        out int port,
        out string? error)
        => TryParse(rawAddress, out host, out port, out _, out error);

    /// <summary>
    /// Parses an address and reports whether the port was written explicitly. Callers use
    /// <paramref name="hasExplicitPort"/> to decide whether an SRV lookup is allowed.
    /// </summary>
    public static bool TryParse(
        string? rawAddress,
        out string host,
        out int port,
        out bool hasExplicitPort,
        out string? error)
    {
        host = string.Empty;
        port = DefaultPort;
        hasExplicitPort = false;
        error = null;

        var value = rawAddress?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            error = "Address is empty.";
            return false;
        }

        if (value.Contains("://", StringComparison.Ordinal) ||
            value.Any(char.IsWhiteSpace) ||
            value.IndexOfAny(new[] { '/', '\\' }) >= 0)
        {
            error = "Address must be a hostname or IP, optionally followed by :port.";
            return false;
        }

        string portText = string.Empty;

        if (value.StartsWith("[", StringComparison.Ordinal))
        {
            var closing = value.IndexOf(']');
            if (closing <= 1)
            {
                error = "Invalid IPv6 address: missing ']'.";
                return false;
            }

            host = value[1..closing].Trim();
            var remainder = value[(closing + 1)..];
            if (remainder.Length > 0)
            {
                if (!remainder.StartsWith(":", StringComparison.Ordinal) || remainder.Length == 1)
                {
                    error = "Invalid address after IPv6 literal.";
                    return false;
                }

                portText = remainder[1..];
                hasExplicitPort = true;
            }
        }
        else
        {
            var colons = value.Count(c => c == ':');
            if (colons == 1)
            {
                var separator = value.LastIndexOf(':');
                host = value[..separator].Trim();
                portText = value[(separator + 1)..].Trim();
                hasExplicitPort = true;

                if (portText.Length == 0)
                {
                    error = "Port is empty.";
                    return false;
                }
            }
            else
            {
                // More than one colon without brackets is an IPv6 literal. Port stays default.
                host = value;
            }
        }

        if (string.IsNullOrWhiteSpace(host) || host.Length > MaxHostLength)
        {
            error = "Host is empty or too long.";
            return false;
        }

        if (portText.Length > 0 &&
            (!int.TryParse(portText, System.Globalization.NumberStyles.None,
                 System.Globalization.CultureInfo.InvariantCulture, out port) ||
             port is < 1 or > 65535))
        {
            error = "Port must be between 1 and 65535.";
            return false;
        }

        if (host.StartsWith("[", StringComparison.Ordinal) || host.EndsWith(']'))
        {
            error = "Invalid host format.";
            return false;
        }

        return true;
    }
}
