using CoffeeMoon.StoreSync.Core.Hashing;

namespace CoffeeMoon.StoreSync.Core.DetailContent;

/// <summary>Why a managed-region template could not be built from a detail page.</summary>
public enum TemplateCreationError
{
    /// <summary>No error.</summary>
    None,

    /// <summary>The detail page was empty.</summary>
    EmptyDetailContent,

    /// <summary>An anchor was blank.</summary>
    AnchorMissing,

    /// <summary>An anchor does not appear in the detail page.</summary>
    AnchorNotFound,

    /// <summary>An anchor appears more than once, so the region is ambiguous.</summary>
    AnchorNotUnique,

    /// <summary>The end anchor appears before the start anchor.</summary>
    AnchorsOutOfOrder,
}

/// <summary>Result of attempting to build a template.</summary>
/// <param name="Template">The template when successful; otherwise null.</param>
/// <param name="Error">Failure reason.</param>
/// <param name="KoreanMessage">Operator-facing Korean explanation.</param>
public readonly record struct TemplateCreationResult(
    ManagedRegionTemplate? Template,
    TemplateCreationError Error,
    string KoreanMessage)
{
    /// <summary>True when a template was produced.</summary>
    public bool Succeeded => Template is not null && Error == TemplateCreationError.None;
}

/// <summary>Why the preserved regions no longer line up with the live detail page.</summary>
public enum StaticRegionStatus
{
    /// <summary>The preserved prefix and suffix are unchanged.</summary>
    Valid,

    /// <summary>The live page no longer begins with the preserved prefix.</summary>
    PrefixChanged,

    /// <summary>The live page no longer ends with the preserved suffix.</summary>
    SuffixChanged,

    /// <summary>The stored hashes do not match the stored HTML; the template file is corrupt.</summary>
    TemplateCorrupt,

    /// <summary>The live page is shorter than the preserved regions combined.</summary>
    DetailContentTooShort,
}

/// <summary>Result of validating a template against the live detail page.</summary>
/// <param name="Status">Validation status.</param>
/// <param name="CurrentManagedRegion">The live managed region when validation succeeded.</param>
/// <param name="KoreanMessage">Operator-facing Korean explanation.</param>
public readonly record struct StaticRegionValidationResult(
    StaticRegionStatus Status,
    string? CurrentManagedRegion,
    string KoreanMessage)
{
    /// <summary>True when publishing may proceed.</summary>
    public bool IsValid => Status == StaticRegionStatus.Valid;

    /// <summary>True when the operator must rebuild the template against the current page.</summary>
    public bool RequiresRebase => Status is StaticRegionStatus.PrefixChanged
        or StaticRegionStatus.SuffixChanged
        or StaticRegionStatus.DetailContentTooShort;
}

/// <summary>
/// Builds and applies managed-region templates.
/// Every method here is deliberately exact-match and ordinal: a "close enough" comparison would
/// let an externally edited detail page be silently overwritten.
/// </summary>
public static class DetailContentComposer
{
    /// <summary>
    /// Captures a template from the current detail page using a start and end anchor.
    /// Both anchors must occur exactly once so the region cannot be misidentified.
    /// </summary>
    public static TemplateCreationResult CreateTemplate(
        string originProductNo,
        string? currentDetailContent,
        string? startAnchor,
        string? endAnchor,
        DateTimeOffset capturedAt)
    {
        if (string.IsNullOrWhiteSpace(currentDetailContent))
        {
            return new TemplateCreationResult(null, TemplateCreationError.EmptyDetailContent,
                "현재 상세페이지 내용을 가져오지 못했습니다. 상품을 다시 조회해 주세요.");
        }

        if (string.IsNullOrWhiteSpace(startAnchor) || string.IsNullOrWhiteSpace(endAnchor))
        {
            return new TemplateCreationResult(null, TemplateCreationError.AnchorMissing,
                "시작 표시와 끝 표시를 모두 입력해야 합니다.");
        }

        int startCount = CountOccurrences(currentDetailContent, startAnchor);
        if (startCount == 0)
        {
            return new TemplateCreationResult(null, TemplateCreationError.AnchorNotFound,
                "시작 표시를 상세페이지에서 찾을 수 없습니다.");
        }

        if (startCount > 1)
        {
            return new TemplateCreationResult(null, TemplateCreationError.AnchorNotUnique,
                $"시작 표시가 상세페이지에 {startCount}번 나타납니다. 한 번만 나타나는 문구를 사용해 주세요.");
        }

        int endCount = CountOccurrences(currentDetailContent, endAnchor);
        if (endCount == 0)
        {
            return new TemplateCreationResult(null, TemplateCreationError.AnchorNotFound,
                "끝 표시를 상세페이지에서 찾을 수 없습니다.");
        }

        if (endCount > 1)
        {
            return new TemplateCreationResult(null, TemplateCreationError.AnchorNotUnique,
                $"끝 표시가 상세페이지에 {endCount}번 나타납니다. 한 번만 나타나는 문구를 사용해 주세요.");
        }

        int startIndex = currentDetailContent.IndexOf(startAnchor, StringComparison.Ordinal);
        int prefixEnd = startIndex + startAnchor.Length;
        int endIndex = currentDetailContent.IndexOf(endAnchor, StringComparison.Ordinal);

        if (endIndex < prefixEnd)
        {
            return new TemplateCreationResult(null, TemplateCreationError.AnchorsOutOfOrder,
                "끝 표시가 시작 표시보다 앞에 있습니다. 두 표시의 순서를 확인해 주세요.");
        }

        string prefix = currentDetailContent[..prefixEnd];
        string suffix = currentDetailContent[endIndex..];

        var template = new ManagedRegionTemplate
        {
            OriginProductNo = originProductNo,
            PrefixHtml = prefix,
            SuffixHtml = suffix,
            PrefixHash = ContentHasher.ComputeSha256(prefix),
            SuffixHash = ContentHasher.ComputeSha256(suffix),
            StartAnchor = startAnchor,
            EndAnchor = endAnchor,
            CreatedAt = capturedAt,
            SourceDetailContentHash = ContentHasher.ComputeSha256(currentDetailContent),
        };

        return new TemplateCreationResult(template, TemplateCreationError.None,
            "상세페이지 관리 영역을 저장했습니다.");
    }

    /// <summary>Builds the full detail page to publish: preserved prefix, new copy, preserved suffix.</summary>
    public static string Compose(ManagedRegionTemplate template, string renderedCopyHtml)
    {
        ArgumentNullException.ThrowIfNull(template);
        return string.Concat(template.PrefixHtml, renderedCopyHtml ?? string.Empty, template.SuffixHtml);
    }

    /// <summary>
    /// Confirms the preserved regions of the live page still match the template before publishing.
    /// If someone edited the page in the Smart Store editor, this fails and the operator is asked
    /// to rebuild the template rather than having their edit overwritten.
    /// </summary>
    public static StaticRegionValidationResult ValidateStaticRegions(
        ManagedRegionTemplate template,
        string? currentDetailContent)
    {
        ArgumentNullException.ThrowIfNull(template);

        if (!template.HashesAreSelfConsistent())
        {
            return new StaticRegionValidationResult(StaticRegionStatus.TemplateCorrupt, null,
                "저장된 상세페이지 영역 정보가 손상되었습니다. 영역을 다시 설정해 주세요.");
        }

        string current = currentDetailContent ?? string.Empty;
        if (current.Length < template.PrefixHtml.Length + template.SuffixHtml.Length)
        {
            return new StaticRegionValidationResult(StaticRegionStatus.DetailContentTooShort, null,
                "현재 상세페이지가 저장된 고정 영역보다 짧습니다. 상세페이지가 외부에서 변경된 것으로 보입니다. 영역을 다시 설정해 주세요.");
        }

        if (!current.StartsWith(template.PrefixHtml, StringComparison.Ordinal))
        {
            return new StaticRegionValidationResult(StaticRegionStatus.PrefixChanged, null,
                "상세페이지 앞부분이 외부에서 변경되었습니다. 덮어쓰지 않고 중단했습니다. 영역을 다시 설정해 주세요.");
        }

        if (!current.EndsWith(template.SuffixHtml, StringComparison.Ordinal))
        {
            return new StaticRegionValidationResult(StaticRegionStatus.SuffixChanged, null,
                "상세페이지 뒷부분이 외부에서 변경되었습니다. 덮어쓰지 않고 중단했습니다. 영역을 다시 설정해 주세요.");
        }

        string managedRegion = current[template.PrefixHtml.Length..(current.Length - template.SuffixHtml.Length)];
        return new StaticRegionValidationResult(StaticRegionStatus.Valid, managedRegion,
            "고정 영역이 그대로 유지되고 있습니다.");
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        if (needle.Length == 0)
        {
            return 0;
        }

        int count = 0;
        int index = 0;
        while (true)
        {
            index = haystack.IndexOf(needle, index, StringComparison.Ordinal);
            if (index < 0)
            {
                return count;
            }

            count++;
            index += needle.Length;
        }
    }
}
