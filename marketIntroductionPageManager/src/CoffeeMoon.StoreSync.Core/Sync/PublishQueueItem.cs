using CoffeeMoon.StoreSync.Core.Naver;

namespace CoffeeMoon.StoreSync.Core.Sync;

/// <summary>One Notion row that has been requested for publishing.</summary>
public sealed record PublishQueueItem
{
    /// <summary>Notion page id.</summary>
    public required string PageId { get; init; }

    /// <summary>Product name from the title property.</summary>
    public string ProductName { get; init; } = string.Empty;

    /// <summary>Approved copy, with every rich-text fragment already concatenated.</summary>
    public string CopyText { get; init; } = string.Empty;

    /// <summary>Raw origin product number text as it appears in Notion.</summary>
    public string? OriginProductNoRaw { get; init; }

    /// <summary>Raw channel product number text as it appears in Notion.</summary>
    public string? ChannelProductNoRaw { get; init; }

    /// <summary>Hash of the copy published last time, when the property is mapped.</summary>
    public string? PublishedHash { get; init; }

    /// <summary>Current publish-status value in Notion.</summary>
    public string? PublishStatusValue { get; init; }

    /// <summary>Notion's last-edited timestamp, used for display ordering.</summary>
    public DateTimeOffset? LastEditedAt { get; init; }

    /// <summary>Display label for the UI: the product name, falling back to the page id.</summary>
    public string DisplayName =>
        string.IsNullOrWhiteSpace(ProductName) ? PageId : ProductName;

    /// <summary>
    /// Resolves the origin product number directly from Notion when possible.
    /// A channel-only row returns false and must be resolved through the channel endpoint.
    /// </summary>
    public bool TryGetOriginProductNo(out ProductNumber number, out string? koreanError)
    {
        koreanError = null;

        if (!string.IsNullOrWhiteSpace(OriginProductNoRaw))
        {
            return ProductNumber.TryParse(OriginProductNoRaw, out number, out koreanError);
        }

        number = default;
        return false;
    }

    /// <summary>Resolves the channel product number from Notion when present.</summary>
    public bool TryGetChannelProductNo(out ProductNumber number, out string? koreanError)
    {
        koreanError = null;

        if (!string.IsNullOrWhiteSpace(ChannelProductNoRaw))
        {
            return ProductNumber.TryParse(ChannelProductNoRaw, out number, out koreanError);
        }

        number = default;
        return false;
    }

    /// <summary>True when neither product number is present in Notion.</summary>
    public bool HasNoProductNumber =>
        string.IsNullOrWhiteSpace(OriginProductNoRaw) && string.IsNullOrWhiteSpace(ChannelProductNoRaw);
}
