using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UnderMineApi.Services;

public sealed record MinecraftStatusPayload(
    int? PlayersOnline,
    int? PlayersMax,
    string? VersionName,
    string? Motd);

/// <summary>
/// Parses the JSON document returned by the Minecraft Server List Ping status request.
/// The <c>description</c> field is either a plain string or a chat component tree.
/// </summary>
public static class MinecraftStatusParser
{
    private const int MaxMotdLength = 500;

    private static readonly Regex FormattingCode = new(
        "§.", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static MinecraftStatusPayload? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            int? playersOnline = null;
            int? playersMax = null;
            if (root.TryGetProperty("players", out var players) &&
                players.ValueKind == JsonValueKind.Object)
            {
                playersOnline = TryGetInt(players, "online");
                playersMax = TryGetInt(players, "max");
            }

            string? versionName = null;
            if (root.TryGetProperty("version", out var version) &&
                version.ValueKind == JsonValueKind.Object &&
                version.TryGetProperty("name", out var name) &&
                name.ValueKind == JsonValueKind.String)
            {
                versionName = Truncate(name.GetString(), 100);
            }

            string? motd = null;
            if (root.TryGetProperty("description", out var description))
                motd = CleanMotd(FlattenDescription(description));

            return new MinecraftStatusPayload(playersOnline, playersMax, versionName, motd);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? TryGetInt(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    internal static string FlattenDescription(JsonElement element)
    {
        var builder = new StringBuilder();
        AppendDescription(builder, element);
        return builder.ToString().Trim();
    }

    private static void AppendDescription(StringBuilder builder, JsonElement element)
    {
        if (builder.Length >= MaxMotdLength * 2)
            return;

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                builder.Append(element.GetString());
                break;

            case JsonValueKind.Array:
                foreach (var child in element.EnumerateArray())
                    AppendDescription(builder, child);
                break;

            case JsonValueKind.Object:
                // A chat component: text plus optional translated/extra children.
                if (element.TryGetProperty("text", out var text) &&
                    text.ValueKind == JsonValueKind.String)
                {
                    builder.Append(text.GetString());
                }

                if (element.TryGetProperty("extra", out var extra))
                    AppendDescription(builder, extra);
                break;
        }
    }

    private static string? CleanMotd(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = FormattingCode.Replace(value, string.Empty);

        // Collapse control characters and repeated whitespace; the admin panel escapes
        // the result but should not receive terminal escape sequences.
        var cleaned = new StringBuilder(text.Length);
        var previousWasSpace = false;

        foreach (var character in text)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                if (!previousWasSpace)
                    cleaned.Append(' ');
                previousWasSpace = true;
                continue;
            }

            cleaned.Append(character);
            previousWasSpace = false;
        }

        var result = cleaned.ToString().Trim();
        return result.Length == 0 ? null : Truncate(result, MaxMotdLength);
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
