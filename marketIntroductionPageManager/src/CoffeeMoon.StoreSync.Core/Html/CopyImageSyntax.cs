using System.Text.RegularExpressions;

namespace CoffeeMoon.StoreSync.Core.Html;

/// <summary>One image line written in the copy as <c>![설명](경로)</c>.</summary>
/// <param name="Alt">Alternative text shown when the image cannot load.</param>
/// <param name="Source">
/// Either a Naver-hosted HTTPS image URL, or a path relative to the detail image folder on this PC.
/// </param>
public readonly record struct CopyImageLine(string Alt, string Source);

/// <summary>
/// Recognises image lines in the plain-text copy. An image line is a line that consists of
/// nothing but <c>![설명](경로)</c>; anything else, including the same syntax in the middle of a
/// sentence, stays ordinary text and is escaped by the renderer.
/// </summary>
public static partial class CopyImageSyntax
{
    /// <summary>Longest alternative text kept; longer text is cut so a stray paste stays harmless.</summary>
    public const int MaxAltLength = 200;

    /// <summary>
    /// Hosts that may serve images inside the managed region. Only Naver's own image CDN is
    /// accepted, which is where <c>product-images/upload</c> stores files.
    /// </summary>
    public static IReadOnlyList<string> AllowedImageHostSuffixes { get; } = ["pstatic.net"];

    [GeneratedRegex(@"^!\[(?<alt>[^\]\r\n]*)\]\((?<src>[^()\r\n]+)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex ImageLinePattern();

    /// <summary>Parses a single line. Leading and trailing whitespace is ignored.</summary>
    public static bool TryParse(string? line, out CopyImageLine image)
    {
        image = default;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        Match match = ImageLinePattern().Match(line.Trim());
        if (!match.Success)
        {
            return false;
        }

        string source = match.Groups["src"].Value.Trim();
        if (source.Length == 0)
        {
            return false;
        }

        string alt = match.Groups["alt"].Value.Trim();
        if (alt.Length > MaxAltLength)
        {
            alt = alt[..MaxAltLength];
        }

        image = new CopyImageLine(alt, source);
        return true;
    }

    /// <summary>Lists every image line in the copy, in order.</summary>
    public static IReadOnlyList<CopyImageLine> Extract(string? text)
    {
        string normalized = PlainTextToHtmlRenderer.NormalizeLineEndings(text);
        var images = new List<CopyImageLine>();

        foreach (string line in normalized.Split('\n'))
        {
            if (TryParse(line, out CopyImageLine image))
            {
                images.Add(image);
            }
        }

        return images;
    }

    /// <summary>
    /// True when <paramref name="source"/> is an absolute HTTPS URL on Naver's image CDN.
    /// User info, explicit ports and other schemes are rejected.
    /// </summary>
    public static bool IsNaverHostedImageUrl(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)
            || !Uri.TryCreate(source.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.UserInfo.Length > 0
            || !uri.IsDefaultPort)
        {
            return false;
        }

        return IsAllowedImageHost(uri.Host);
    }

    /// <summary>True when the host is one of <see cref="AllowedImageHostSuffixes"/> or a subdomain of one.</summary>
    public static bool IsAllowedImageHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        foreach (string allowed in AllowedImageHostSuffixes)
        {
            if (string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the source looks like a URL of any kind (has a scheme or starts with //), as
    /// opposed to a relative file path inside the image folder.
    /// </summary>
    public static bool LooksLikeUrl(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        string trimmed = source.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.Contains("://", StringComparison.Ordinal))
        {
            return true;
        }

        int colon = trimmed.IndexOf(':', StringComparison.Ordinal);

        // "C:\..." is a drive letter, not a scheme; it is rejected later as an absolute path.
        return colon > 1 && trimmed[..colon].All(static c => char.IsAsciiLetter(c) || c is '+' or '-' or '.');
    }
}
