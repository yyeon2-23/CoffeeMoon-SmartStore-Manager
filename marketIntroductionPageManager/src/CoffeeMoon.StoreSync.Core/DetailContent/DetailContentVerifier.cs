using CoffeeMoon.StoreSync.Core.Hashing;
using CoffeeMoon.StoreSync.Core.Html;

namespace CoffeeMoon.StoreSync.Core.DetailContent;

/// <summary>Outcome of re-reading the product after a PUT.</summary>
/// <param name="ExactHtmlMatch">True when the published HTML came back byte-for-byte.</param>
/// <param name="ContainsCopyHtml">True when the rendered copy fragment is present verbatim.</param>
/// <param name="TextHashMatch">True when the visible text of the copy hashes as expected.</param>
/// <param name="ExpectedTextHash">SHA-256 of the visible text that should have been published.</param>
/// <param name="ObservedTextHash">SHA-256 of the visible text actually found.</param>
/// <param name="KoreanMessage">Operator-facing Korean explanation.</param>
public readonly record struct DetailContentVerificationResult(
    bool ExactHtmlMatch,
    bool ContainsCopyHtml,
    bool TextHashMatch,
    string ExpectedTextHash,
    string ObservedTextHash,
    string KoreanMessage)
{
    /// <summary>
    /// True when the update is confirmed on Naver's side. The visible-text hash is authoritative:
    /// Smart Store may re-serialize markup, but it must not change what the shopper reads.
    /// </summary>
    public bool IsVerified => TextHashMatch && MissingImageSources.Count == 0;

    /// <summary>
    /// Image sources from the copy that could not be found in the fetched page. Compared by
    /// host and path, so a query string Smart Store appends does not count as a difference.
    /// </summary>
    public IReadOnlyList<string> MissingImageSources { get; init; } = [];

    /// <summary>
    /// True when the text is correct but the markup was rewritten by Smart Store. Worth logging
    /// because it means the next run's exact-match check will also differ.
    /// </summary>
    public bool MarkupWasRewritten => TextHashMatch && !ExactHtmlMatch;
}

/// <summary>
/// Confirms that a published change actually took effect on Naver before Notion is marked
/// complete. Without this step a silently-ignored PUT would be recorded as a success and the
/// operator would believe the store was updated.
/// </summary>
public static class DetailContentVerifier
{
    /// <summary>Verifies the detail content fetched after the PUT against what was sent.</summary>
    /// <param name="fetchedDetailContent">Detail content from the post-update GET.</param>
    /// <param name="expectedDetailContent">Full detail content that was sent in the PUT.</param>
    /// <param name="expectedCopyHtml">The rendered copy fragment inside the managed region.</param>
    public static DetailContentVerificationResult Verify(
        string? fetchedDetailContent,
        string expectedDetailContent,
        string expectedCopyHtml)
    {
        ArgumentNullException.ThrowIfNull(expectedDetailContent);
        ArgumentNullException.ThrowIfNull(expectedCopyHtml);

        string fetched = fetchedDetailContent ?? string.Empty;

        bool exact = string.Equals(fetched, expectedDetailContent, StringComparison.Ordinal);
        bool contains = expectedCopyHtml.Length > 0
            && fetched.Contains(expectedCopyHtml, StringComparison.Ordinal);

        string expectedTextHash = ComputeVisibleTextHash(expectedCopyHtml);
        bool textMatch;
        string observedTextHash;

        IReadOnlyList<string> expectedImages = ExtractImageSources(expectedCopyHtml);
        bool hasVisibleText =
            ContentHasher.Normalize(HtmlTextExtractor.ExtractText(expectedCopyHtml)).Length > 0;

        if (expectedCopyHtml.Length == 0)
        {
            // Publishing empty copy is rejected earlier; treat it as unverifiable here.
            observedTextHash = string.Empty;
            textMatch = false;
        }
        else if (contains)
        {
            observedTextHash = expectedTextHash;
            textMatch = true;
        }
        else if (!hasVisibleText && expectedImages.Count > 0)
        {
            // An image-only copy has no text to compare; the image check below decides.
            observedTextHash = expectedTextHash;
            textMatch = true;
        }
        else
        {
            // The markup differs. Compare the visible text of the whole page against the
            // expected copy text: the copy must still be readable inside the page.
            string fetchedText = ContentHasher.Normalize(HtmlTextExtractor.ExtractText(fetched));
            string expectedText = ContentHasher.Normalize(HtmlTextExtractor.ExtractText(expectedCopyHtml));

            textMatch = expectedText.Length > 0
                && fetchedText.Contains(expectedText, StringComparison.Ordinal);
            observedTextHash = textMatch
                ? expectedTextHash
                : ContentHasher.ComputeSha256(fetchedText);
        }

        HashSet<string> fetchedImages = [.. ExtractImageSources(fetched).Select(NormalizeImageSource)];
        List<string> missingImages =
        [
            .. expectedImages.Where(source => !fetchedImages.Contains(NormalizeImageSource(source))),
        ];

        string message = (exact, textMatch, missingImages.Count) switch
        {
            (true, _, _) => "상세페이지 반영을 확인했습니다.",
            (false, true, 0) => "상세페이지 본문 반영을 확인했습니다. 네이버가 HTML 형식을 일부 변환했습니다.",
            (false, true, _) =>
                $"상세페이지에서 이미지 {missingImages.Count}장을 찾을 수 없습니다. 반영이 완료되지 않았을 수 있습니다.",
            _ => "상세페이지에서 반영된 원고를 확인할 수 없습니다. 반영이 완료되지 않았을 수 있습니다.",
        };

        return new DetailContentVerificationResult(
            exact,
            contains,
            textMatch,
            expectedTextHash,
            observedTextHash,
            message)
        {
            MissingImageSources = missingImages,
        };
    }

    /// <summary>Lists the <c>src</c> of every <c>img</c> element, in document order.</summary>
    public static IReadOnlyList<string> ExtractImageSources(string? html)
    {
        var sources = new List<string>();
        foreach (HtmlToken token in HtmlTokenizer.Tokenize(html))
        {
            if (token.Kind != HtmlTokenKind.StartTag
                || !string.Equals(token.Name, "img", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (HtmlAttributeToken attribute in token.Attributes)
            {
                if (string.Equals(attribute.Name, "src", StringComparison.OrdinalIgnoreCase)
                    && attribute.Value.Length > 0)
                {
                    sources.Add(attribute.Value);
                }
            }
        }

        return sources;
    }

    private static string NormalizeImageSource(string source)
    {
        if (Uri.TryCreate(source.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return uri.Host.ToLowerInvariant() + uri.AbsolutePath;
        }

        return source.Trim();
    }

    /// <summary>SHA-256 of the normalized visible text of an HTML fragment.</summary>
    public static string ComputeVisibleTextHash(string? html) =>
        ContentHasher.ComputeNormalizedSha256(HtmlTextExtractor.ExtractText(html));
}
