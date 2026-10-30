using CoffeeMoon.StoreSync.Core.Hashing;

namespace CoffeeMoon.StoreSync.Core.DetailContent;

/// <summary>How much of the Smart Store detail page this application is allowed to write.</summary>
public enum DetailContentMode
{
    /// <summary>
    /// Default. Only the region between the configured anchors is replaced; the surrounding
    /// images, notices and shipping information are preserved byte-for-byte.
    /// </summary>
    ManagedRegion,

    /// <summary>
    /// The entire detail page is replaced. Opt-in per product and never the default, because a
    /// mistake here destroys existing images and fixed notices.
    /// </summary>
    FullDetailContent,
}

/// <summary>
/// Per-product description of the replaceable region inside a detail page.
/// The prefix ends with the start anchor and the suffix begins with the end anchor, so the
/// published page is always <c>PrefixHtml + copy + SuffixHtml</c>.
/// </summary>
public sealed record ManagedRegionTemplate
{
    /// <summary>Origin product number this template belongs to.</summary>
    public required string OriginProductNo { get; init; }

    /// <summary>HTML that appears before the managed region, including the start anchor.</summary>
    public required string PrefixHtml { get; init; }

    /// <summary>HTML that appears after the managed region, including the end anchor.</summary>
    public required string SuffixHtml { get; init; }

    /// <summary>SHA-256 of <see cref="PrefixHtml"/> recorded when the template was built.</summary>
    public required string PrefixHash { get; init; }

    /// <summary>SHA-256 of <see cref="SuffixHtml"/> recorded when the template was built.</summary>
    public required string SuffixHash { get; init; }

    /// <summary>Marker string that terminates the preserved prefix.</summary>
    public required string StartAnchor { get; init; }

    /// <summary>Marker string that begins the preserved suffix.</summary>
    public required string EndAnchor { get; init; }

    /// <summary>When the template was captured.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>SHA-256 of the whole detail page the template was captured from.</summary>
    public string? SourceDetailContentHash { get; init; }

    /// <summary>Recomputes the stored hashes and reports whether they still match the HTML.</summary>
    public bool HashesAreSelfConsistent() =>
        ContentHasher.HashesEqual(PrefixHash, ContentHasher.ComputeSha256(PrefixHtml))
        && ContentHasher.HashesEqual(SuffixHash, ContentHasher.ComputeSha256(SuffixHtml));
}
