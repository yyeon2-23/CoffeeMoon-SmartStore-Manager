using System.Text;

namespace CoffeeMoon.StoreSync.Core.Html;

/// <summary>
/// Extracts visible text from HTML. Post-update verification compares text rather than raw
/// markup, because Smart Store may re-serialize attribute order or whitespace without changing
/// what a shopper actually reads.
/// </summary>
public static class HtmlTextExtractor
{
    /// <summary>Returns the visible text of an HTML fragment with block boundaries as newlines.</summary>
    public static string ExtractText(string? html)
    {
        var builder = new StringBuilder();
        foreach (HtmlToken token in HtmlTokenizer.Tokenize(html))
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Text:
                    builder.Append(token.Text);
                    break;

                case HtmlTokenKind.StartTag when IsLineBreaking(token.Name):
                    builder.Append('\n');
                    break;

                case HtmlTokenKind.EndTag when IsLineBreaking(token.Name):
                    builder.Append('\n');
                    break;

                default:
                    break;
            }
        }

        return builder.ToString();
    }

    private static bool IsLineBreaking(string elementName) => elementName is
        "p" or "br" or "div" or "li" or "ul" or "ol" or "tr" or "table" or "blockquote"
        or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "hr" or "section" or "article";
}
