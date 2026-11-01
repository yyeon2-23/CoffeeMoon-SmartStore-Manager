using System.Globalization;
using System.Text;

namespace CoffeeMoon.StoreSync.Core.Html;

/// <summary>
/// Entity encoding and decoding used by the sanitizer.
/// Decoding is deliberately generous: attackers hide <c>javascript:</c> behind partial or
/// unterminated numeric references, so anything a browser would decode must decode here too,
/// otherwise a scheme check would inspect text the browser never sees.
/// </summary>
public static class HtmlEntity
{
    private static readonly Dictionary<string, string> NamedEntities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["amp"] = "&",
        ["lt"] = "<",
        ["gt"] = ">",
        ["quot"] = "\"",
        ["apos"] = "'",
        ["nbsp"] = " ",
        ["tab"] = "\t",
        ["newline"] = "\n",
        ["colon"] = ":",
        ["sol"] = "/",
        ["lpar"] = "(",
        ["rpar"] = ")",
        ["excl"] = "!",
        ["num"] = "#",
        ["percnt"] = "%",
        ["equals"] = "=",
    };

    /// <summary>Escapes text so it can be embedded as HTML character data or an attribute value.</summary>
    public static string Encode(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length + 16);
        foreach (char c in text)
        {
            switch (c)
            {
                case '&':
                    builder.Append("&amp;");
                    break;
                case '<':
                    builder.Append("&lt;");
                    break;
                case '>':
                    builder.Append("&gt;");
                    break;
                case '"':
                    builder.Append("&quot;");
                    break;
                case '\'':
                    builder.Append("&#39;");
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>Decodes named and numeric character references, tolerating a missing semicolon.</summary>
    public static string Decode(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('&', StringComparison.Ordinal))
        {
            return text ?? string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        int index = 0;
        int length = text.Length;

        while (index < length)
        {
            char c = text[index];
            if (c != '&')
            {
                builder.Append(c);
                index++;
                continue;
            }

            int cursor = index + 1;
            if (cursor < length && text[cursor] == '#')
            {
                cursor++;
                bool hex = cursor < length && (text[cursor] is 'x' or 'X');
                if (hex)
                {
                    cursor++;
                }

                int digitStart = cursor;
                while (cursor < length && IsDigit(text[cursor], hex))
                {
                    cursor++;
                }

                if (cursor > digitStart)
                {
                    string digits = text[digitStart..cursor];
                    if (TryParseCodePoint(digits, hex, out string decoded))
                    {
                        builder.Append(decoded);
                        // A trailing semicolon is consumed when present but is not required.
                        index = cursor < length && text[cursor] == ';' ? cursor + 1 : cursor;
                        continue;
                    }
                }
            }
            else
            {
                int nameStart = cursor;
                while (cursor < length && char.IsAsciiLetterOrDigit(text[cursor]))
                {
                    cursor++;
                }

                if (cursor > nameStart)
                {
                    string name = text[nameStart..cursor];
                    if (NamedEntities.TryGetValue(name, out string? value))
                    {
                        builder.Append(value);
                        index = cursor < length && text[cursor] == ';' ? cursor + 1 : cursor;
                        continue;
                    }
                }
            }

            builder.Append('&');
            index++;
        }

        return builder.ToString();
    }

    private static bool IsDigit(char c, bool hex) =>
        hex ? char.IsAsciiHexDigit(c) : char.IsAsciiDigit(c);

    private static bool TryParseCodePoint(string digits, bool hex, out string decoded)
    {
        decoded = string.Empty;

        // Overlong references cannot be valid code points; reject before parsing.
        if (digits.Length > 8)
        {
            return false;
        }

        NumberStyles styles = hex ? NumberStyles.HexNumber : NumberStyles.Integer;
        if (!int.TryParse(digits, styles, CultureInfo.InvariantCulture, out int codePoint))
        {
            return false;
        }

        if (codePoint <= 0 || codePoint > 0x10FFFF)
        {
            return false;
        }

        // Lone surrogates cannot be converted to a rune.
        if (codePoint is >= 0xD800 and <= 0xDFFF)
        {
            return false;
        }

        decoded = char.ConvertFromUtf32(codePoint);
        return true;
    }
}
