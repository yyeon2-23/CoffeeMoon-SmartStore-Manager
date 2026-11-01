using System.Text;

namespace CoffeeMoon.StoreSync.Core.Html;

/// <summary>A construct that was rejected or would be rejected by the sanitizer.</summary>
/// <param name="Code">Stable machine-readable code, used in logs and tests.</param>
/// <param name="Detail">Short human-readable detail, safe to show in the UI.</param>
public readonly record struct HtmlSafetyIssue(string Code, string Detail);

/// <summary>
/// Allowlist HTML sanitizer. Output is rebuilt from scratch out of tokens the policy accepts,
/// so anything the tokenizer did not understand simply does not reach the result.
/// </summary>
public static class HtmlSanitizer
{
    private static readonly string[] DangerousSchemes =
        ["javascript", "vbscript", "data", "file", "about", "blob", "livescript", "mocha"];

    /// <summary>Sanitizes HTML using the minimal copy-region policy.</summary>
    public static string SanitizeCopyRegion(string? html) => Sanitize(html, HtmlSanitizerPolicy.CopyRegion);

    /// <summary>Sanitizes HTML for on-screen preview of an existing detail page.</summary>
    public static string SanitizeForPreview(string? html) => Sanitize(html, HtmlSanitizerPolicy.Preview);

    /// <summary>Sanitizes HTML against an explicit policy.</summary>
    public static string Sanitize(string? html, HtmlSanitizerPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        List<HtmlToken> tokens = HtmlTokenizer.Tokenize(html);
        var builder = new StringBuilder(html?.Length ?? 0);
        var openElements = new Stack<string>();
        string? discardingElement = null;
        int discardDepth = 0;

        foreach (HtmlToken token in tokens)
        {
            if (discardingElement is not null)
            {
                // Inside a script/style/iframe-like element: drop everything until it closes.
                if (token.Kind == HtmlTokenKind.StartTag
                    && string.Equals(token.Name, discardingElement, StringComparison.Ordinal)
                    && !token.SelfClosing)
                {
                    discardDepth++;
                }
                else if (token.Kind == HtmlTokenKind.EndTag
                    && string.Equals(token.Name, discardingElement, StringComparison.Ordinal))
                {
                    discardDepth--;
                    if (discardDepth <= 0)
                    {
                        discardingElement = null;
                    }
                }

                continue;
            }

            switch (token.Kind)
            {
                case HtmlTokenKind.Text:
                    builder.Append(HtmlEntity.Encode(token.Text));
                    break;

                case HtmlTokenKind.Comment:
                case HtmlTokenKind.Declaration:
                    // Comments are dropped: conditional comments and mXSS vectors live there.
                    break;

                case HtmlTokenKind.StartTag:
                    AppendStartTag(builder, token, policy, openElements, ref discardingElement, ref discardDepth);
                    break;

                case HtmlTokenKind.EndTag:
                    AppendEndTag(builder, token, policy, openElements);
                    break;

                default:
                    break;
            }
        }

        // Close anything the source left open so the result is well formed.
        while (openElements.Count > 0)
        {
            builder.Append("</").Append(openElements.Pop()).Append('>');
        }

        return builder.ToString();
    }

    private static void AppendStartTag(
        StringBuilder builder,
        HtmlToken token,
        HtmlSanitizerPolicy policy,
        Stack<string> openElements,
        ref string? discardingElement,
        ref int discardDepth)
    {
        if (HtmlSanitizerPolicy.ContentDiscardingElements.Contains(token.Name))
        {
            if (!token.SelfClosing && !HtmlSanitizerPolicy.VoidElements.Contains(token.Name))
            {
                discardingElement = token.Name;
                discardDepth = 1;
            }

            return;
        }

        if (!policy.IsElementAllowed(token.Name))
        {
            // Unknown but harmless wrapper: drop the tag, keep the children.
            return;
        }

        var kept = new List<HtmlAttributeToken>();
        foreach (HtmlAttributeToken attribute in token.Attributes)
        {
            if (!policy.IsAttributeAllowed(token.Name, attribute.Name))
            {
                continue;
            }

            if (IsUrlAttribute(attribute.Name))
            {
                if (!IsUrlAllowed(attribute.Value, policy)
                    || !IsImageSourceAllowed(token.Name, attribute, policy))
                {
                    continue;
                }
            }
            else if (ContainsControlCharacter(attribute.Value))
            {
                continue;
            }

            kept.Add(attribute);
        }

        builder.Append('<').Append(token.Name);
        foreach (HtmlAttributeToken attribute in kept)
        {
            builder.Append(' ').Append(attribute.Name)
                   .Append("=\"").Append(HtmlEntity.Encode(attribute.Value)).Append('"');
        }

        bool isVoid = HtmlSanitizerPolicy.VoidElements.Contains(token.Name);
        if (isVoid)
        {
            builder.Append(" />");
            return;
        }

        builder.Append('>');
        if (!token.SelfClosing)
        {
            openElements.Push(token.Name);
        }
        else
        {
            builder.Append("</").Append(token.Name).Append('>');
        }
    }

    private static void AppendEndTag(
        StringBuilder builder,
        HtmlToken token,
        HtmlSanitizerPolicy policy,
        Stack<string> openElements)
    {
        if (!policy.IsElementAllowed(token.Name) || HtmlSanitizerPolicy.VoidElements.Contains(token.Name))
        {
            return;
        }

        if (!openElements.Contains(token.Name))
        {
            // Stray closing tag with no matching open element.
            return;
        }

        // Implicitly close any elements the source forgot to close.
        while (openElements.Count > 0)
        {
            string open = openElements.Pop();
            builder.Append("</").Append(open).Append('>');
            if (string.Equals(open, token.Name, StringComparison.Ordinal))
            {
                break;
            }
        }
    }

    /// <summary>
    /// Applies <see cref="HtmlSanitizerPolicy.RestrictImageHosts"/>: an image source must be an
    /// absolute HTTPS URL on Naver's image CDN. Other attributes and elements pass through.
    /// </summary>
    private static bool IsImageSourceAllowed(
        string elementName,
        HtmlAttributeToken attribute,
        HtmlSanitizerPolicy policy) =>
        !policy.RestrictImageHosts
        || !string.Equals(elementName, "img", StringComparison.OrdinalIgnoreCase)
        || !string.Equals(attribute.Name, "src", StringComparison.OrdinalIgnoreCase)
        || CopyImageSyntax.IsNaverHostedImageUrl(attribute.Value);

    private static bool IsUrlAttribute(string name) =>
        name is "href" or "src" or "poster" or "cite" or "formaction" or "action";

    private static bool ContainsControlCharacter(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c) && c is not ('\t' or '\n' or '\r'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true when a URL is safe under the policy. Relative URLs and fragment/anchor
    /// links are permitted; everything with a scheme must match the allowlist.
    /// </summary>
    public static bool IsUrlAllowed(string? url, HtmlSanitizerPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        // Browsers ignore leading control characters and whitespace when resolving a scheme.
        string candidate = StripIgnorableCharacters(url);
        if (candidate.Length == 0)
        {
            return false;
        }

        int colon = candidate.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            // No scheme: relative path, fragment or query. Reject protocol-relative URLs
            // because they inherit an attacker-controllable scheme.
            return !candidate.StartsWith("//", StringComparison.Ordinal);
        }

        int slash = candidate.IndexOf('/', StringComparison.Ordinal);
        int question = candidate.IndexOf('?', StringComparison.Ordinal);
        int hash = candidate.IndexOf('#', StringComparison.Ordinal);
        if ((slash >= 0 && slash < colon) || (question >= 0 && question < colon) || (hash >= 0 && hash < colon))
        {
            // The colon appears inside a path or query, not as a scheme separator.
            return true;
        }

        string scheme = candidate[..colon].ToLowerInvariant();
        return policy.AllowedUrlSchemes.Contains(scheme);
    }

    private static string StripIgnorableCharacters(string url)
    {
        var builder = new StringBuilder(url.Length);
        foreach (char c in url)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                continue;
            }

            builder.Append(c);
        }

        return builder.ToString().TrimStart();
    }

    /// <summary>
    /// Reports unsafe constructs without rewriting the input. Used to refuse to publish content
    /// that would have to be stripped, so the operator sees the problem instead of silently
    /// getting different HTML than the diff preview showed.
    /// </summary>
    public static IReadOnlyList<HtmlSafetyIssue> FindUnsafeConstructs(string? html, HtmlSanitizerPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var issues = new List<HtmlSafetyIssue>();
        foreach (HtmlToken token in HtmlTokenizer.Tokenize(html))
        {
            if (token.Kind != HtmlTokenKind.StartTag)
            {
                continue;
            }

            if (HtmlSanitizerPolicy.ContentDiscardingElements.Contains(token.Name))
            {
                issues.Add(new HtmlSafetyIssue("FORBIDDEN_ELEMENT", $"<{token.Name}>"));
                continue;
            }

            if (!policy.IsElementAllowed(token.Name))
            {
                issues.Add(new HtmlSafetyIssue("ELEMENT_NOT_ALLOWED", $"<{token.Name}>"));
            }

            foreach (HtmlAttributeToken attribute in token.Attributes)
            {
                if (attribute.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new HtmlSafetyIssue("EVENT_HANDLER_ATTRIBUTE", $"{token.Name}@{attribute.Name}"));
                    continue;
                }

                if (IsUrlAttribute(attribute.Name) && !IsUrlAllowed(attribute.Value, policy))
                {
                    string scheme = DescribeScheme(attribute.Value);
                    issues.Add(new HtmlSafetyIssue("UNSAFE_URL", $"{token.Name}@{attribute.Name}={scheme}"));
                    continue;
                }

                if (!IsImageSourceAllowed(token.Name, attribute, policy))
                {
                    issues.Add(new HtmlSafetyIssue("IMAGE_HOST_NOT_ALLOWED", $"{token.Name}@{attribute.Name}"));
                    continue;
                }

                if (!policy.IsAttributeAllowed(token.Name, attribute.Name))
                {
                    issues.Add(new HtmlSafetyIssue("ATTRIBUTE_NOT_ALLOWED", $"{token.Name}@{attribute.Name}"));
                }
            }
        }

        return issues;
    }

    private static string DescribeScheme(string url)
    {
        string candidate = StripIgnorableCharacters(url).ToLowerInvariant();
        foreach (string scheme in DangerousSchemes)
        {
            if (candidate.StartsWith(scheme + ":", StringComparison.Ordinal))
            {
                return scheme + ":";
            }
        }

        return candidate.StartsWith("//", StringComparison.Ordinal) ? "//" : "unknown";
    }
}
