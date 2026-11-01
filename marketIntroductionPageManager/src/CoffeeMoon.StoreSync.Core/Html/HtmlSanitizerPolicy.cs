using System.Collections.Frozen;

namespace CoffeeMoon.StoreSync.Core.Html;

/// <summary>
/// Conservative allowlist describing which elements, attributes and URL schemes survive
/// sanitization. Anything not named here is removed; there is no deny list to bypass.
/// </summary>
public sealed class HtmlSanitizerPolicy
{
    private static readonly string[] EmptyAttributes = [];

    private HtmlSanitizerPolicy(
        FrozenDictionary<string, FrozenSet<string>> allowedElements,
        FrozenSet<string> allowedUrlSchemes,
        bool restrictImageHosts)
    {
        AllowedElements = allowedElements;
        AllowedUrlSchemes = allowedUrlSchemes;
        RestrictImageHosts = restrictImageHosts;
    }

    /// <summary>Element name (lowercase) mapped to the attributes allowed on that element.</summary>
    public FrozenDictionary<string, FrozenSet<string>> AllowedElements { get; }

    /// <summary>Lowercase URL schemes accepted in <c>href</c> and <c>src</c> attributes.</summary>
    public FrozenSet<string> AllowedUrlSchemes { get; }

    /// <summary>
    /// When true, <c>img src</c> must be an absolute HTTPS URL on Naver's image CDN
    /// (<see cref="CopyImageSyntax.AllowedImageHostSuffixes"/>). Relative and third-party
    /// image URLs are removed, so the published region can never load an outside resource.
    /// </summary>
    public bool RestrictImageHosts { get; }

    /// <summary>Elements that never have closing tags.</summary>
    public static FrozenSet<string> VoidElements { get; } = FrozenSet.ToFrozenSet(
        ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Elements whose entire content is discarded, not just the tag. Keeping the inner text of
    /// a script or style block would re-introduce the payload as visible or executable content.
    /// </summary>
    public static FrozenSet<string> ContentDiscardingElements { get; } = FrozenSet.ToFrozenSet(
        [
            "script", "style", "iframe", "frame", "frameset", "object", "embed", "applet",
            "form", "noscript", "svg", "math", "template", "base", "link", "meta", "title"
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Attributes that are always stripped regardless of element, in addition to any attribute
    /// beginning with <c>on</c> (event handlers) and any attribute containing a control character.
    /// </summary>
    public static FrozenSet<string> AlwaysForbiddenAttributes { get; } = FrozenSet.ToFrozenSet(
        [
            "style", "srcdoc", "formaction", "action", "background", "dynsrc", "lowsrc",
            "ping", "http-equiv", "xlink:href", "xmlns", "xmlns:xlink", "content"
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Policy for the copy region this application generates itself. Deliberately minimal:
    /// paragraph-level text markup plus images served from Naver's own image CDN.
    /// </summary>
    public static HtmlSanitizerPolicy CopyRegion { get; } = Build(
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = EmptyAttributes,
            ["br"] = EmptyAttributes,
            ["strong"] = EmptyAttributes,
            ["b"] = EmptyAttributes,
            ["em"] = EmptyAttributes,
            ["i"] = EmptyAttributes,
            ["u"] = EmptyAttributes,
            ["ul"] = EmptyAttributes,
            ["ol"] = EmptyAttributes,
            ["li"] = EmptyAttributes,
            ["h2"] = EmptyAttributes,
            ["h3"] = EmptyAttributes,
            ["h4"] = EmptyAttributes,
            ["blockquote"] = EmptyAttributes,
            ["div"] = ["class"],
            ["span"] = ["class"],
            ["img"] = ["src", "alt"],
        },
        ["https"],
        restrictImageHosts: true);

    /// <summary>
    /// Policy used when rendering an existing Smart Store detail page for on-screen preview.
    /// Broader than <see cref="CopyRegion"/> because real detail pages contain images and
    /// tables, but still free of scripting, framing and form constructs.
    /// </summary>
    public static HtmlSanitizerPolicy Preview { get; } = Build(
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = EmptyAttributes,
            ["br"] = EmptyAttributes,
            ["hr"] = EmptyAttributes,
            ["strong"] = EmptyAttributes,
            ["b"] = EmptyAttributes,
            ["em"] = EmptyAttributes,
            ["i"] = EmptyAttributes,
            ["u"] = EmptyAttributes,
            ["s"] = EmptyAttributes,
            ["ul"] = EmptyAttributes,
            ["ol"] = EmptyAttributes,
            ["li"] = EmptyAttributes,
            ["h1"] = EmptyAttributes,
            ["h2"] = EmptyAttributes,
            ["h3"] = EmptyAttributes,
            ["h4"] = EmptyAttributes,
            ["h5"] = EmptyAttributes,
            ["h6"] = EmptyAttributes,
            ["blockquote"] = EmptyAttributes,
            ["div"] = ["class", "align"],
            ["span"] = ["class"],
            ["center"] = EmptyAttributes,
            ["table"] = ["class", "border", "cellpadding", "cellspacing", "width"],
            ["thead"] = EmptyAttributes,
            ["tbody"] = EmptyAttributes,
            ["tfoot"] = EmptyAttributes,
            ["tr"] = EmptyAttributes,
            ["td"] = ["colspan", "rowspan", "align", "valign", "width"],
            ["th"] = ["colspan", "rowspan", "align", "valign", "width"],
            ["img"] = ["src", "alt", "width", "height", "class"],
            ["a"] = ["href", "title", "target", "rel"],
        },
        ["https", "http"],
        restrictImageHosts: false);

    private static HtmlSanitizerPolicy Build(
        Dictionary<string, string[]> elements,
        string[] schemes,
        bool restrictImageHosts)
    {
        var allowed = elements.ToFrozenDictionary(
            static pair => pair.Key.ToLowerInvariant(),
            static pair => FrozenSet.ToFrozenSet(pair.Value, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

        return new HtmlSanitizerPolicy(
            allowed,
            FrozenSet.ToFrozenSet(schemes, StringComparer.OrdinalIgnoreCase),
            restrictImageHosts);
    }

    /// <summary>Returns true when the element may appear in the output at all.</summary>
    public bool IsElementAllowed(string elementName) => AllowedElements.ContainsKey(elementName);

    /// <summary>Returns true when the attribute may appear on the given element.</summary>
    public bool IsAttributeAllowed(string elementName, string attributeName)
    {
        if (AlwaysForbiddenAttributes.Contains(attributeName))
        {
            return false;
        }

        if (attributeName.StartsWith("on", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (attributeName.StartsWith("data-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return AllowedElements.TryGetValue(elementName, out FrozenSet<string>? attributes)
            && attributes.Contains(attributeName);
    }
}
