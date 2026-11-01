using System.Text;

namespace CoffeeMoon.StoreSync.Core.Html;

/// <summary>Kind of token produced by <see cref="HtmlTokenizer"/>.</summary>
public enum HtmlTokenKind
{
    /// <summary>Character data between tags.</summary>
    Text,

    /// <summary>An opening tag, possibly self-closing.</summary>
    StartTag,

    /// <summary>A closing tag.</summary>
    EndTag,

    /// <summary>An HTML comment.</summary>
    Comment,

    /// <summary>A doctype or other markup declaration.</summary>
    Declaration,
}

/// <summary>A single attribute with its value already entity-decoded.</summary>
/// <param name="Name">Lowercase attribute name.</param>
/// <param name="Value">Decoded attribute value; empty for valueless attributes.</param>
public readonly record struct HtmlAttributeToken(string Name, string Value);

/// <summary>One lexical unit of an HTML document.</summary>
public sealed class HtmlToken
{
    /// <summary>Initializes a token.</summary>
    public HtmlToken(HtmlTokenKind kind, string name, string text, bool selfClosing, IReadOnlyList<HtmlAttributeToken> attributes)
    {
        Kind = kind;
        Name = name;
        Text = text;
        SelfClosing = selfClosing;
        Attributes = attributes;
    }

    /// <summary>Token kind.</summary>
    public HtmlTokenKind Kind { get; }

    /// <summary>Lowercase element name for tag tokens; empty otherwise.</summary>
    public string Name { get; }

    /// <summary>Decoded character data for text tokens, raw inner text for comments.</summary>
    public string Text { get; }

    /// <summary>True when a start tag ended with <c>/&gt;</c>.</summary>
    public bool SelfClosing { get; }

    /// <summary>Attributes of a start tag.</summary>
    public IReadOnlyList<HtmlAttributeToken> Attributes { get; }
}

/// <summary>
/// Small, allocation-conscious HTML lexer. It is intentionally permissive about malformed
/// markup because the sanitizer that consumes it discards anything it does not recognize;
/// being lenient here means a malformed payload cannot slip past by breaking the parse.
/// </summary>
public static class HtmlTokenizer
{
    private static readonly IReadOnlyList<HtmlAttributeToken> NoAttributes = [];

    /// <summary>Splits HTML into tokens.</summary>
    public static List<HtmlToken> Tokenize(string? html)
    {
        var tokens = new List<HtmlToken>();
        if (string.IsNullOrEmpty(html))
        {
            return tokens;
        }

        int index = 0;
        int length = html.Length;

        while (index < length)
        {
            char current = html[index];
            if (current != '<')
            {
                int nextTag = html.IndexOf('<', index);
                if (nextTag < 0)
                {
                    nextTag = length;
                }

                string raw = html[index..nextTag];
                tokens.Add(new HtmlToken(HtmlTokenKind.Text, string.Empty, HtmlEntity.Decode(raw), false, NoAttributes));
                index = nextTag;
                continue;
            }

            // Comment.
            if (StartsWith(html, index, "<!--"))
            {
                int end = html.IndexOf("-->", index + 4, StringComparison.Ordinal);
                int contentEnd = end < 0 ? length : end;
                tokens.Add(new HtmlToken(HtmlTokenKind.Comment, string.Empty, html[(index + 4)..contentEnd], false, NoAttributes));
                index = end < 0 ? length : end + 3;
                continue;
            }

            // Declaration or processing instruction.
            if (StartsWith(html, index, "<!") || StartsWith(html, index, "<?"))
            {
                int end = html.IndexOf('>', index);
                int contentEnd = end < 0 ? length : end;
                tokens.Add(new HtmlToken(HtmlTokenKind.Declaration, string.Empty, html[(index + 2)..contentEnd], false, NoAttributes));
                index = end < 0 ? length : end + 1;
                continue;
            }

            // End tag.
            if (StartsWith(html, index, "</"))
            {
                int cursor = index + 2;
                string name = ReadName(html, ref cursor);
                cursor = SkipToTagEnd(html, cursor);
                if (name.Length == 0)
                {
                    // "</>" is not a tag; treat the whole thing as literal text.
                    tokens.Add(new HtmlToken(HtmlTokenKind.Text, string.Empty, html[index..Math.Min(cursor, length)], false, NoAttributes));
                }
                else
                {
                    tokens.Add(new HtmlToken(HtmlTokenKind.EndTag, name, string.Empty, false, NoAttributes));
                }

                index = cursor;
                continue;
            }

            // Start tag: '<' must be followed by an ASCII letter to begin a tag.
            if (index + 1 < length && char.IsAsciiLetter(html[index + 1]))
            {
                int cursor = index + 1;
                string name = ReadName(html, ref cursor);
                List<HtmlAttributeToken> attributes = ReadAttributes(html, ref cursor, out bool selfClosing);
                tokens.Add(new HtmlToken(HtmlTokenKind.StartTag, name, string.Empty, selfClosing, attributes));
                index = cursor;
                continue;
            }

            // A stray '<' is literal text.
            tokens.Add(new HtmlToken(HtmlTokenKind.Text, string.Empty, "<", false, NoAttributes));
            index++;
        }

        return tokens;
    }

    private static bool StartsWith(string source, int index, string value) =>
        string.CompareOrdinal(source, index, value, 0, value.Length) == 0
        && index + value.Length <= source.Length;

    private static string ReadName(string html, ref int index)
    {
        int start = index;
        while (index < html.Length)
        {
            char c = html[index];
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':')
            {
                index++;
                continue;
            }

            break;
        }

        return html[start..index].ToLowerInvariant();
    }

    private static int SkipToTagEnd(string html, int index)
    {
        int end = html.IndexOf('>', index);
        return end < 0 ? html.Length : end + 1;
    }

    private static List<HtmlAttributeToken> ReadAttributes(string html, ref int index, out bool selfClosing)
    {
        var attributes = new List<HtmlAttributeToken>();
        selfClosing = false;
        int length = html.Length;

        while (index < length)
        {
            SkipWhitespace(html, ref index);
            if (index >= length)
            {
                break;
            }

            char c = html[index];
            if (c == '>')
            {
                index++;
                break;
            }

            if (c == '/')
            {
                index++;
                SkipWhitespace(html, ref index);
                if (index < length && html[index] == '>')
                {
                    selfClosing = true;
                    index++;
                    break;
                }

                continue;
            }

            string name = ReadAttributeName(html, ref index);
            if (name.Length == 0)
            {
                // Unparseable character inside a tag; skip it so we cannot loop forever.
                index++;
                continue;
            }

            SkipWhitespace(html, ref index);
            string value = string.Empty;
            if (index < length && html[index] == '=')
            {
                index++;
                SkipWhitespace(html, ref index);
                value = ReadAttributeValue(html, ref index);
            }

            attributes.Add(new HtmlAttributeToken(name, HtmlEntity.Decode(value)));
        }

        return attributes;
    }

    private static string ReadAttributeName(string html, ref int index)
    {
        int start = index;
        while (index < html.Length)
        {
            char c = html[index];
            if (char.IsWhiteSpace(c) || c is '=' or '>' or '/' or '<' or '"' or '\'')
            {
                break;
            }

            index++;
        }

        return html[start..index].ToLowerInvariant();
    }

    private static string ReadAttributeValue(string html, ref int index)
    {
        int length = html.Length;
        if (index >= length)
        {
            return string.Empty;
        }

        char quote = html[index];
        if (quote is '"' or '\'')
        {
            index++;
            int start = index;
            int end = html.IndexOf(quote, index);
            if (end < 0)
            {
                index = length;
                return html[start..length];
            }

            index = end + 1;
            return html[start..end];
        }

        var builder = new StringBuilder();
        while (index < length)
        {
            char c = html[index];
            if (char.IsWhiteSpace(c) || c == '>')
            {
                break;
            }

            builder.Append(c);
            index++;
        }

        return builder.ToString();
    }

    private static void SkipWhitespace(string html, ref int index)
    {
        while (index < html.Length && char.IsWhiteSpace(html[index]))
        {
            index++;
        }
    }
}
