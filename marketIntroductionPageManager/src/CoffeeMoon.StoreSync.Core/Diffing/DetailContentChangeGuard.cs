using System.Text.Json.Nodes;

namespace CoffeeMoon.StoreSync.Core.Diffing;

/// <summary>Outcome of the pre-publish safety check.</summary>
/// <param name="IsAllowed">True only when the sole difference is the approved field.</param>
/// <param name="Differences">Every structural difference found.</param>
/// <param name="ForbiddenDifferences">Differences outside the approved field.</param>
public readonly record struct DetailContentGuardResult(
    bool IsAllowed,
    IReadOnlyList<JsonDifference> Differences,
    IReadOnlyList<JsonDifference> ForbiddenDifferences)
{
    /// <summary>True when the proposed payload is byte-for-byte equivalent to the original.</summary>
    public bool IsNoOp => Differences.Count == 0;

    /// <summary>Korean summary of the forbidden changes, for the failure message written to Notion.</summary>
    public string DescribeForbiddenChanges()
    {
        if (ForbiddenDifferences.Count == 0)
        {
            return string.Empty;
        }

        IEnumerable<string> paths = ForbiddenDifferences.Take(10).Select(static difference => difference.Path);
        string joined = string.Join(", ", paths);
        return ForbiddenDifferences.Count > 10
            ? $"{joined} 외 {ForbiddenDifferences.Count - 10}개"
            : joined;
    }
}

/// <summary>
/// Refuses to publish a Naver update that would change anything except the approved detail
/// content field. This is the last line of defence before a PUT: if the request-building step
/// has a bug that drops or reshapes an unrelated field, the guard stops the update instead of
/// letting the store lose price, stock, option or image data.
/// </summary>
public static class DetailContentChangeGuard
{
    /// <summary>The only JSON path this application is ever allowed to modify.</summary>
    public const string ApprovedPath = "originProduct.detailContent";

    /// <summary>Compares the original and proposed payloads and decides whether the PUT may proceed.</summary>
    /// <param name="original">Payload built from the pre-update GET, with no modifications.</param>
    /// <param name="proposed">Payload that would be sent to Naver.</param>
    /// <param name="approvedPath">Overridable approved path; defaults to <see cref="ApprovedPath"/>.</param>
    public static DetailContentGuardResult Inspect(JsonNode? original, JsonNode? proposed, string? approvedPath = null)
    {
        string allowed = string.IsNullOrWhiteSpace(approvedPath) ? ApprovedPath : approvedPath;
        IReadOnlyList<JsonDifference> differences = JsonDeepDiff.Compare(original, proposed);

        var forbidden = new List<JsonDifference>();
        foreach (JsonDifference difference in differences)
        {
            if (!string.Equals(difference.Path, allowed, StringComparison.Ordinal))
            {
                forbidden.Add(difference);
                continue;
            }

            // The approved field may only be modified, never added or removed: an added field
            // means the original payload was missing it, which points at a malformed GET.
            if (difference.Kind != JsonDifferenceKind.Modified)
            {
                forbidden.Add(difference);
            }
        }

        return new DetailContentGuardResult(forbidden.Count == 0, differences, forbidden);
    }
}
