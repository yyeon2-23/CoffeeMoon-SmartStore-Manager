using CoffeeMoon.StoreSync.Core.Html;
using Xunit;

namespace CoffeeMoon.StoreSync.Tests;

/// <summary>Plain-text to safe HTML rendering and injection prevention.</summary>
public class HtmlRenderingTests
{
    [Fact]
    public void Render_BlankLineSeparatedText_BecomesParagraphs()
    {
        string html = PlainTextToHtmlRenderer.Render("첫 번째 문단입니다.\n\n두 번째 문단입니다.");

        Assert.Equal("<p>첫 번째 문단입니다.</p>\n<p>두 번째 문단입니다.</p>", html);
    }

    [Fact]
    public void Render_SingleLineBreak_BecomesBrElement()
    {
        string html = PlainTextToHtmlRenderer.Render("첫째 줄\n둘째 줄");

        Assert.Equal("<p>첫째 줄<br />둘째 줄</p>", html);
    }

    [Fact]
    public void Render_MultipleBlankLines_CollapseToOneParagraphBreak()
    {
        string html = PlainTextToHtmlRenderer.Render("가\n\n\n\n나");

        Assert.Equal("<p>가</p>\n<p>나</p>", html);
    }

    [Fact]
    public void Render_WindowsAndUnicodeLineBreaks_AreTreatedAsNewlines()
    {
        // CRLF, CR, U+2028 and U+2029 must all behave like a plain newline.
        string text = "가\r\n나\r다" + (char)0x2028 + "라" + (char)0x2029 + "마";
        string html = PlainTextToHtmlRenderer.Render(text);

        Assert.Equal("<p>가<br />나<br />다<br />라<br />마</p>", html);
    }

    [Fact]
    public void Render_EmptyOrWhitespaceOnly_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, PlainTextToHtmlRenderer.Render(null));
        Assert.Equal(string.Empty, PlainTextToHtmlRenderer.Render(string.Empty));
        Assert.Equal(string.Empty, PlainTextToHtmlRenderer.Render("   \n\n \t "));
    }

    [Fact]
    public void Render_ZeroWidthCharactersOnly_IsTreatedAsEmpty()
    {
        // A line of invisible characters must not publish an empty paragraph.
        string text = new string((char)0x200B, 3) + (char)0xFEFF;

        Assert.Equal(string.Empty, PlainTextToHtmlRenderer.Render(text));
    }

    [Theory]
    [InlineData("<script>alert('x')</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("<iframe src=\"https://evil.example\"></iframe>")]
    [InlineData("<a href=\"javascript:alert(1)\">click</a>")]
    [InlineData("<svg/onload=alert(1)>")]
    [InlineData("<object data=\"x\"></object>")]
    [InlineData("<form action=\"/x\"><input name=\"a\"></form>")]
    public void Render_TreatsMarkupAsLiteralText(string dangerous)
    {
        string html = PlainTextToHtmlRenderer.Render(dangerous);

        // The copy is plain text, so the payload survives as *visible text* -- the word "onerror"
        // legitimately appears in the output. What must not survive is an actual tag, so the check
        // is that no element other than the wrapping paragraph exists.
        Assert.StartsWith("<p>", html, StringComparison.Ordinal);
        Assert.EndsWith("</p>", html, StringComparison.Ordinal);

        string inner = html[3..^4];
        Assert.DoesNotContain("<", inner, StringComparison.Ordinal);
        Assert.Contains("&lt;", inner, StringComparison.Ordinal);

        // And the sanitizer agrees there is nothing unsafe left in the fragment.
        Assert.Empty(HtmlSanitizer.FindUnsafeConstructs(html, HtmlSanitizerPolicy.CopyRegion));
    }

    [Fact]
    public void Render_PreservesKoreanEmojiAndPunctuation()
    {
        const string text = "커피문 신상품 🎁 — 지금 만나보세요! (한정 수량)";

        string html = PlainTextToHtmlRenderer.Render(text);

        Assert.Contains("커피문", html, StringComparison.Ordinal);
        Assert.Contains("🎁", html, StringComparison.Ordinal);
        Assert.Contains("—", html, StringComparison.Ordinal);
        Assert.Contains("(한정 수량)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_AmpersandsAndQuotes_AreEscapedOnce()
    {
        string html = PlainTextToHtmlRenderer.Render("A & B \"인용\" 'test'");

        Assert.Contains("&amp;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("&amp;amp;", html, StringComparison.Ordinal);
        Assert.Contains("&quot;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_RemovesScriptElementIncludingItsContent()
    {
        string sanitized = HtmlSanitizer.SanitizeForPreview(
            "<p>앞</p><script>var evil = 1;</script><p>뒤</p>");

        Assert.Equal("<p>앞</p><p>뒤</p>", sanitized);
        Assert.DoesNotContain("evil", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_KeepsAllowedImagesAndDropsEventHandlers()
    {
        string sanitized = HtmlSanitizer.SanitizeForPreview(
            "<img src=\"https://shop.example/a.jpg\" alt=\"상품\" onerror=\"alert(1)\" />");

        Assert.Contains("src=\"https://shop.example/a.jpg\"", sanitized, StringComparison.Ordinal);
        Assert.Contains("alt=\"상품\"", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("onerror", sanitized, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("  javascript:alert(1)")]
    [InlineData("java\tscript:alert(1)")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("data:text/html;base64,PHNjcmlwdD4=")]
    [InlineData("//evil.example/x")]
    public void IsUrlAllowed_RejectsUnsafeSchemes(string url) =>
        Assert.False(HtmlSanitizer.IsUrlAllowed(url, HtmlSanitizerPolicy.Preview));

    [Theory]
    [InlineData("https://shop.example/a.jpg")]
    [InlineData("http://shop.example/a.jpg")]
    [InlineData("/relative/path.jpg")]
    [InlineData("#anchor")]
    public void IsUrlAllowed_AcceptsSafeUrls(string url) =>
        Assert.True(HtmlSanitizer.IsUrlAllowed(url, HtmlSanitizerPolicy.Preview));

    [Fact]
    public void IsUrlAllowed_EntityEncodedJavascriptScheme_IsStillRejected()
    {
        // A browser decodes the entity before resolving the scheme, so the check must too.
        string decoded = HtmlEntity.Decode("java&#115;cript:alert(1)");

        Assert.Equal("javascript:alert(1)", decoded);
        Assert.False(HtmlSanitizer.IsUrlAllowed(decoded, HtmlSanitizerPolicy.Preview));
    }

    [Fact]
    public void Sanitize_EntityEncodedJavascriptHref_IsDropped()
    {
        string sanitized = HtmlSanitizer.SanitizeForPreview(
            "<a href=\"java&#115;cript:alert(1)\">링크</a>");

        Assert.DoesNotContain("javascript", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("링크", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_UnbalancedTags_AreClosed()
    {
        string sanitized = HtmlSanitizer.SanitizeForPreview("<div><p>내용");

        Assert.Equal("<div><p>내용</p></div>", sanitized);
    }

    [Fact]
    public void Sanitize_StrayClosingTag_IsIgnored()
    {
        string sanitized = HtmlSanitizer.SanitizeForPreview("내용</p></div>");

        Assert.Equal("내용", sanitized);
    }

    [Fact]
    public void Sanitize_DropsHtmlComments()
    {
        string sanitized = HtmlSanitizer.SanitizeForPreview("<p>가</p><!-- [if IE]><script>x</script><![endif] --><p>나</p>");

        Assert.Equal("<p>가</p><p>나</p>", sanitized);
    }

    [Fact]
    public void FindUnsafeConstructs_ReportsForbiddenElementsAndAttributes()
    {
        IReadOnlyList<HtmlSafetyIssue> issues = HtmlSanitizer.FindUnsafeConstructs(
            "<script>x</script><a href=\"javascript:x\" onclick=\"y\">z</a>",
            HtmlSanitizerPolicy.Preview);

        Assert.Contains(issues, issue => issue.Code == "FORBIDDEN_ELEMENT");
        Assert.Contains(issues, issue => issue.Code == "EVENT_HANDLER_ATTRIBUTE");
        Assert.Contains(issues, issue => issue.Code == "UNSAFE_URL");
    }

    [Fact]
    public void FindUnsafeConstructs_OnRenderedCopy_ReportsNothing()
    {
        string rendered = PlainTextToHtmlRenderer.Render(
            "정상 원고입니다.\n\n<script>alert(1)</script> 같은 입력도 안전하게 처리됩니다.");

        Assert.Empty(HtmlSanitizer.FindUnsafeConstructs(rendered, HtmlSanitizerPolicy.CopyRegion));
    }

    [Fact]
    public void ExtractText_ReturnsVisibleTextWithBlockBoundaries()
    {
        string text = HtmlTextExtractor.ExtractText("<p>가</p><p>나<br />다</p>");

        Assert.Contains("가", text, StringComparison.Ordinal);
        Assert.Contains("나", text, StringComparison.Ordinal);
        Assert.Contains("다", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<p>", text, StringComparison.Ordinal);
    }
}
