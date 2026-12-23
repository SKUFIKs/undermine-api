using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class CleanBuildDescriptionTests
{
    [Fact]
    public void Sanitize_ConvertsEditorHtmlToTelegramSafeSubset()
    {
        var result = CleanBuildDescriptionSanitizer.Sanitize(
            "<div><b>Bold</b> <strong>Strong</strong> <i>Italic</i> <em>Em</em> " +
            "<u>Under</u> <strike>Strike</strike> <del>Del</del></div>" +
            "<ul><li>one</li><li>two</li></ul>" +
            "<ol><li>first</li></ol>" +
            "<a href=\"https://example.com/path?a=1&amp;b=2\">link</a>" +
            "<div><code>inline</code></div><pre>code block</pre><blockquote>quote</blockquote>");

        Assert.Contains("<b>Bold</b>", result);
        Assert.Contains("<b>Strong</b>", result);
        Assert.Contains("<i>Italic</i>", result);
        Assert.Contains("<i>Em</i>", result);
        Assert.Contains("<u>Under</u>", result);
        Assert.Contains("<s>Strike</s>", result);
        Assert.Contains("<s>Del</s>", result);
        Assert.Contains("• one\n• two", result);
        Assert.Contains("1. first", result);
        Assert.Contains("<a href=\"https://example.com/path?a=1&amp;b=2\">link</a>", result);
        Assert.Contains("<code>inline</code>", result);
        Assert.Contains("<pre>code block</pre>", result);
        Assert.Contains("<blockquote>quote</blockquote>", result);
        Assert.DoesNotContain("<div", result);
        Assert.DoesNotContain("<ul", result);
        Assert.DoesNotContain("<ol", result);
        Assert.DoesNotContain("<li", result);
    }

    [Fact]
    public void Sanitize_StripsScriptsStylesUnsafeLinksAndEventHandlers()
    {
        var result = CleanBuildDescriptionSanitizer.Sanitize(
            "<script>alert(1)</script><style>body{display:none}</style>" +
            "<span onclick=\"alert(1)\">2 &lt; 3 &amp; &lt;b&gt;</span>" +
            "<a href=\"javascript:alert(1)\">bad link</a>" +
            "<img src=x onerror=alert(1)><b>ok</b>");

        Assert.Equal("2 &lt; 3 &amp; &lt;b&gt;bad link<b>ok</b>", result);
        Assert.DoesNotContain("script", result);
        Assert.DoesNotContain("style", result);
        Assert.DoesNotContain("javascript", result);
        Assert.DoesNotContain("onclick", result);
        Assert.DoesNotContain("onerror", result);
        Assert.DoesNotContain("<img", result);
    }

    [Fact]
    public void Sanitize_ClosesUnclosedTagsAndNormalizesLineBreaks()
    {
        var result = CleanBuildDescriptionSanitizer.Sanitize(
            "<div>first</div><div><br></div><div>second</div><b>unclosed\n\n\n\nline");

        Assert.Equal("first\n\nsecond\n<b>unclosed\n\nline</b>", result);
    }

    [Fact]
    public void Sanitize_RejectsTooLongInput()
    {
        var error = Assert.Throws<ArgumentException>(() =>
            CleanBuildDescriptionSanitizer.Sanitize(new string('x', 20001)));
        Assert.Contains("3500", error.Message);
    }
}
