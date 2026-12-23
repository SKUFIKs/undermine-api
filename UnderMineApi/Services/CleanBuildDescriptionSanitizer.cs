using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace UnderMineApi.Services;

/// <summary>
/// Normalizes editor HTML into the Telegram-safe subset supported by the bot
/// (bold, italic, underline, strikethrough, code, pre, blockquote and http(s) links).
/// </summary>
public static class CleanBuildDescriptionSanitizer
{
    public const int MaxLength = 3500;
    public const int MaxInputLength = 20000;

    private static readonly Regex ScriptStyleRegex = new(
        @"(?is)<\s*(script|style)\b[^>]*>.*?<\s*/\s*\1\s*>",
        RegexOptions.Compiled);
    private static readonly Regex TokenRegex = new(
        @"(?s)<!--.*?-->|<\s*/?\s*[a-zA-Z][^>]*>",
        RegexOptions.Compiled);
    private static readonly Regex HrefRegex = new(
        @"(?is)\bhref\s*=\s*(?:""(?<url>[^""]*)""|'(?<url>[^']*)'|(?<url>[^\s>]+))",
        RegexOptions.Compiled);
    private static readonly Regex TrailingSpacesRegex = new(
        @"[ \t]+\n",
        RegexOptions.Compiled);
    private static readonly Regex ExcessNewlinesRegex = new(
        @"\n{3,}",
        RegexOptions.Compiled);

    public static string Sanitize(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;
        if (html.Length > MaxInputLength)
            throw new ArgumentException($"Description must be at most {MaxLength} characters.");

        var input = ScriptStyleRegex.Replace(html, string.Empty);
        input = input.Replace("\r\n", "\n").Replace('\r', '\n');

        var output = new StringBuilder(input.Length + 32);
        var inlineStack = new Stack<string>();
        var listStack = new Stack<ListState>();
        var position = 0;
        foreach (Match match in TokenRegex.Matches(input))
        {
            if (match.Index > position)
                AppendText(output, input[position..match.Index]);
            position = match.Index + match.Length;

            if (match.Value.StartsWith("<!--", StringComparison.Ordinal))
                continue;
            ProcessTag(match.Value, output, inlineStack, listStack);
        }
        if (position < input.Length)
            AppendText(output, input[position..]);
        while (inlineStack.Count > 0)
            output.Append("</").Append(inlineStack.Pop()).Append('>');

        var result = TrailingSpacesRegex.Replace(output.ToString(), "\n");
        result = ExcessNewlinesRegex.Replace(result, "\n\n").Trim();
        if (result.Length > MaxLength)
            throw new ArgumentException($"Description must be at most {MaxLength} characters.");
        return result;
    }

    private static void AppendText(StringBuilder output, string raw)
    {
        if (raw.Length == 0)
            return;
        var decoded = WebUtility.HtmlDecode(raw).Replace('\u00A0', ' ');
        foreach (var ch in decoded)
        {
            switch (ch)
            {
                case '&':
                    output.Append("&amp;");
                    break;
                case '<':
                    output.Append("&lt;");
                    break;
                case '>':
                    output.Append("&gt;");
                    break;
                default:
                    output.Append(ch);
                    break;
            }
        }
    }

    private static void ProcessTag(
        string token,
        StringBuilder output,
        Stack<string> inlineStack,
        Stack<ListState> listStack)
    {
        var inner = token[1..^1].Trim();
        if (inner.Length == 0)
            return;

        if (inner.StartsWith('/'))
        {
            var closingName = ReadTagName(inner[1..]);
            if (closingName.Length == 0)
                return;
            switch (closingName)
            {
                case "div":
                case "p":
                case "li":
                    EnsureLineBreak(output);
                    return;
                case "ul":
                case "ol":
                    if (listStack.Count > 0)
                        listStack.Pop();
                    EnsureLineBreak(output);
                    return;
                case "br":
                    return;
            }

            var normalized = NormalizeInlineTag(closingName);
            if (!IsAllowedInlineTag(normalized))
                return;
            if (!inlineStack.Contains(normalized))
                return;
            while (inlineStack.Count > 0)
            {
                var open = inlineStack.Pop();
                output.Append("</").Append(open).Append('>');
                if (open == normalized)
                    break;
            }
            return;
        }

        var name = ReadTagName(inner);
        if (name.Length == 0)
            return;
        switch (name)
        {
            case "br":
                output.Append('\n');
                return;
            case "div":
            case "p":
                EnsureLineBreak(output);
                return;
            case "ul":
                listStack.Push(new ListState(false));
                EnsureLineBreak(output);
                return;
            case "ol":
                listStack.Push(new ListState(true));
                EnsureLineBreak(output);
                return;
            case "li":
                EnsureLineBreak(output);
                if (listStack.Count > 0 && listStack.Peek() is { Ordered: true } ordered)
                {
                    ordered.Counter++;
                    output.Append(ordered.Counter).Append(". ");
                }
                else
                {
                    output.Append("• ");
                }
                return;
        }

        var normalizedTag = NormalizeInlineTag(name);
        if (!IsAllowedInlineTag(normalizedTag))
            return;
        if (normalizedTag == "a")
        {
            var hrefMatch = HrefRegex.Match(inner);
            if (!hrefMatch.Success || !TryNormalizeHref(hrefMatch.Groups["url"].Value, out var href))
                return;
            output.Append("<a href=\"").Append(href).Append("\">");
            inlineStack.Push("a");
            return;
        }

        output.Append('<').Append(normalizedTag).Append('>');
        inlineStack.Push(normalizedTag);
    }

    private static string ReadTagName(string value)
    {
        var trimmed = value.TrimStart();
        var index = 0;
        while (index < trimmed.Length && char.IsLetterOrDigit(trimmed[index]))
            index++;
        return index == 0 ? string.Empty : trimmed[..index].ToLowerInvariant();
    }

    private static string NormalizeInlineTag(string name) => name switch
    {
        "strong" => "b",
        "em" => "i",
        "strike" => "s",
        "del" => "s",
        "ins" => "u",
        _ => name
    };

    private static bool IsAllowedInlineTag(string name) =>
        name is "b" or "i" or "u" or "s" or "code" or "pre" or "blockquote" or "a";

    private static bool TryNormalizeHref(string raw, out string normalized)
    {
        normalized = string.Empty;
        var decoded = WebUtility.HtmlDecode(raw).Trim();
        if (decoded.Length == 0 || decoded.Length > 500)
            return false;
        if (!Uri.TryCreate(decoded, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }
        var builder = new StringBuilder(decoded.Length);
        foreach (var ch in decoded)
        {
            switch (ch)
            {
                case '&':
                    builder.Append("&amp;");
                    break;
                case '"':
                    builder.Append("&quot;");
                    break;
                case '<':
                    builder.Append("&lt;");
                    break;
                case '>':
                    builder.Append("&gt;");
                    break;
                default:
                    builder.Append(ch);
                    break;
            }
        }
        normalized = builder.ToString();
        return true;
    }

    private static void EnsureLineBreak(StringBuilder output)
    {
        if (output.Length > 0 && output[^1] != '\n')
            output.Append('\n');
    }

    private sealed class ListState
    {
        public ListState(bool ordered) => Ordered = ordered;
        public bool Ordered { get; }
        public int Counter { get; set; }
    }
}
