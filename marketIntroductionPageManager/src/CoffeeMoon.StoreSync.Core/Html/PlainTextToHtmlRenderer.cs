using System.Text;

namespace CoffeeMoon.StoreSync.Core.Html;

/// <summary>
/// Converts the Notion copy property into the HTML fragment published into the managed region.
/// The copy is treated as plain text: any markup the author typed is escaped rather than
/// interpreted, which is what makes HTML injection through Notion impossible by construction.
/// </summary>
public static class PlainTextToHtmlRenderer
{
    // Invisible characters are declared by code point rather than as literals, because C#
    // treats U+0085, U+2028 and U+2029 as line terminators in source text.
    private const char NextLine = (char)0x0085;
    private const char LineSeparator = (char)0x2028;
    private const char ParagraphSeparator = (char)0x2029;
    private const char ZeroWidthNoBreakSpace = (char)0xFEFF;
    private const char ZeroWidthSpace = (char)0x200B;

    /// <summary>CSS class on the wrapper of every image block, so a page can target them.</summary>
    public const string ImageBlockClass = "do-image";

    /// <summary>Renders plain text to a sanitized HTML fragment.</summary>
    /// <param name="text">Plain-text copy, typically concatenated Notion rich text.</param>
    /// <returns>An HTML fragment containing only paragraph-level markup.</returns>
    public static string Render(string? text) => Render(text, imageUrls: null);

    /// <summary>
    /// Renders plain text to a sanitized HTML fragment. A line consisting only of
    /// <c>![설명](경로)</c> becomes a full-width image block when its source is a Naver image URL
    /// or is mapped to one in <paramref name="imageUrls"/>; otherwise it stays escaped text so
    /// nothing unresolved is ever emitted as markup.
    /// </summary>
    /// <param name="text">Plain-text copy, typically concatenated Notion rich text.</param>
    /// <param name="imageUrls">Image line source mapped to the uploaded Naver image URL.</param>
    public static string Render(string? text, IReadOnlyDictionary<string, string>? imageUrls)
    {
        string normalized = NormalizeLineEndings(text);
        if (normalized.Trim().Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(normalized.Length + 64);
        bool first = true;

        foreach (string paragraph in SplitParagraphs(normalized))
        {
            AppendParagraphBlocks(builder, paragraph, imageUrls, ref first);
        }

        string html = builder.ToString();

        // Defence in depth: the renderer escapes everything, and the sanitizer proves it.
        return HtmlSanitizer.SanitizeCopyRegion(html);
    }

    /// <summary>
    /// Returns the image URL an image line renders to, or null when the line must stay text.
    /// </summary>
    public static string? ResolveImageUrl(CopyImageLine image, IReadOnlyDictionary<string, string>? imageUrls)
    {
        if (CopyImageSyntax.IsNaverHostedImageUrl(image.Source))
        {
            return image.Source;
        }

        if (imageUrls is not null
            && imageUrls.TryGetValue(image.Source, out string? mapped)
            && CopyImageSyntax.IsNaverHostedImageUrl(mapped))
        {
            return mapped;
        }

        return null;
    }

    private static void AppendParagraphBlocks(
        StringBuilder builder,
        string paragraph,
        IReadOnlyDictionary<string, string>? imageUrls,
        ref bool first)
    {
        var textLines = new List<string>();

        foreach (string line in paragraph.Split('\n'))
        {
            string? url = CopyImageSyntax.TryParse(line, out CopyImageLine image)
                ? ResolveImageUrl(image, imageUrls)
                : null;

            if (url is null)
            {
                textLines.Add(line);
                continue;
            }

            FlushTextBlock(builder, textLines, ref first);
            AppendSeparator(builder, ref first);
            builder.Append("<div class=\"").Append(ImageBlockClass).Append("\"><img src=\"")
                   .Append(HtmlEntity.Encode(url))
                   .Append("\" alt=\"")
                   .Append(HtmlEntity.Encode(image.Alt))
                   .Append("\" /></div>");
        }

        FlushTextBlock(builder, textLines, ref first);
    }

    private static void FlushTextBlock(StringBuilder builder, List<string> lines, ref bool first)
    {
        if (lines.Count == 0)
        {
            return;
        }

        AppendSeparator(builder, ref first);
        builder.Append("<p>");
        AppendParagraph(builder, string.Join('\n', lines));
        builder.Append("</p>");
        lines.Clear();
    }

    private static void AppendSeparator(StringBuilder builder, ref bool first)
    {
        if (!first)
        {
            builder.Append('\n');
        }

        first = false;
    }

    private static void AppendParagraph(StringBuilder builder, string paragraph)
    {
        string[] lines = paragraph.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                builder.Append("<br />");
            }

            builder.Append(HtmlEntity.Encode(lines[i].TrimEnd()));
        }
    }

    /// <summary>Splits text on runs of one or more blank lines.</summary>
    public static IReadOnlyList<string> SplitParagraphs(string normalizedText)
    {
        ArgumentNullException.ThrowIfNull(normalizedText);

        var paragraphs = new List<string>();
        var current = new List<string>();

        foreach (string line in normalizedText.Split('\n'))
        {
            if (line.Trim().Length == 0)
            {
                Flush(paragraphs, current);
                continue;
            }

            current.Add(line);
        }

        Flush(paragraphs, current);
        return paragraphs;
    }

    private static void Flush(List<string> paragraphs, List<string> current)
    {
        if (current.Count == 0)
        {
            return;
        }

        paragraphs.Add(string.Join('\n', current));
        current.Clear();
    }

    /// <summary>
    /// Unifies every line-break form Notion can deliver into '\n' and removes invisible
    /// characters that would otherwise make a visually blank line count as real content.
    /// </summary>
    public static string NormalizeLineEndings(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (c)
            {
                case '\r':
                    // Collapse CRLF into a single newline.
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }

                    builder.Append('\n');
                    break;

                case NextLine:
                case LineSeparator:
                case ParagraphSeparator:
                    builder.Append('\n');
                    break;

                case ZeroWidthNoBreakSpace:
                case ZeroWidthSpace:
                    break;

                default:
                    builder.Append(c);
                    break;
            }
        }

        return builder.ToString();
    }
}
