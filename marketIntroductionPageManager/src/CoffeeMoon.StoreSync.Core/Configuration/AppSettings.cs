using CoffeeMoon.StoreSync.Core.DetailContent;
using CoffeeMoon.StoreSync.Core.Notion;

namespace CoffeeMoon.StoreSync.Core.Configuration;

/// <summary>
/// Non-secret application settings, persisted as JSON under the user's LocalAppData directory.
/// Credentials are deliberately absent: they live only in the DPAPI-protected secret store, so
/// this file can be copied or inspected without leaking anything.
/// </summary>
public sealed record AppSettings
{
    /// <summary>Notion API version this application sends.</summary>
    public string NotionApiVersion { get; init; } = "2026-03-11";

    /// <summary>Resolved Notion data source id.</summary>
    public string? NotionDataSourceId { get; init; }

    /// <summary>Notion database id the data source was resolved from, kept for display.</summary>
    public string? NotionDatabaseId { get; init; }

    /// <summary>Role to property-name mapping.</summary>
    public NotionPropertyMapping PropertyMapping { get; init; } = NotionPropertyMapping.CreateDefault();

    /// <summary>Seconds between Notion polls.</summary>
    public int PollingIntervalSeconds { get; init; } = 60;

    /// <summary>
    /// When true, everything runs except the Naver PUT. This is the default so a fresh install
    /// cannot change a live product before the operator has reviewed a diff.
    /// </summary>
    public bool DryRunEnabled { get; init; } = true;

    /// <summary>Whether background polling is active.</summary>
    public bool SyncEnabled { get; init; }

    /// <summary>Whether the per-user Windows startup entry should exist.</summary>
    public bool StartWithWindows { get; init; } = true;

    /// <summary>Delay before the first poll after sign-in, giving the network time to come up.</summary>
    public int StartupDelaySeconds { get; init; } = 20;

    /// <summary>Detail-content mode per origin product number.</summary>
    public IReadOnlyDictionary<string, DetailContentMode> ProductModes { get; init; } =
        new Dictionary<string, DetailContentMode>(StringComparer.Ordinal);

    /// <summary>Origin product numbers for which full replacement has been explicitly confirmed.</summary>
    public IReadOnlyList<string> FullReplacementConfirmations { get; init; } = [];

    /// <summary>Backups retained per product.</summary>
    public int MaxBackupsPerProduct { get; init; } = 20;

    /// <summary>Days of log files retained.</summary>
    public int LogRetentionDays { get; init; } = 30;

    /// <summary>
    /// Set when a blocking IP error was seen. Publishing stays halted until a manual connection
    /// test succeeds, so a wrong IP cannot mark every queued row as failed.
    /// </summary>
    public bool PublishingHaltedByIpError { get; init; }

    /// <summary>Time zone used for the timestamp written back to Notion.</summary>
    public string TimeZoneId { get; init; } = "Korea Standard Time";

    /// <summary>True when the first-run wizard has been completed.</summary>
    public bool SetupCompleted { get; init; }

    /// <summary>Origin product number chosen as the low-risk test product.</summary>
    public string? TestProductOriginProductNo { get; init; }

    /// <summary>
    /// Folder that image lines in the copy (<c>![설명](파일 이름)</c>) are read from. Empty means
    /// the default, <c>문서\CoffeeMoon\상세페이지 이미지</c>. Only files inside this folder can be
    /// uploaded, so a copy edited by someone else cannot publish other files from this PC.
    /// </summary>
    public string? DetailImageFolder { get; init; }

    /// <summary>Effective polling interval, clamped to a sane range.</summary>
    public TimeSpan EffectivePollingInterval =>
        TimeSpan.FromSeconds(Math.Clamp(PollingIntervalSeconds, 15, 3600));

    /// <summary>Detail-content mode for a product; managed region unless explicitly changed.</summary>
    public DetailContentMode GetMode(string originProductNo) =>
        ProductModes.TryGetValue(originProductNo, out DetailContentMode mode)
            ? mode
            : DetailContentMode.ManagedRegion;

    /// <summary>True when full replacement has been confirmed in writing for this product.</summary>
    public bool IsFullReplacementConfirmed(string originProductNo) =>
        FullReplacementConfirmations.Contains(originProductNo, StringComparer.Ordinal);

    /// <summary>Returns a copy with the mode for one product changed.</summary>
    public AppSettings WithMode(string originProductNo, DetailContentMode mode)
    {
        var modes = new Dictionary<string, DetailContentMode>(ProductModes, StringComparer.Ordinal)
        {
            [originProductNo] = mode,
        };

        return this with { ProductModes = modes };
    }

    /// <summary>Returns a copy with full replacement confirmed or revoked for one product.</summary>
    public AppSettings WithFullReplacementConfirmation(string originProductNo, bool confirmed)
    {
        var confirmations = new List<string>(FullReplacementConfirmations);
        bool present = confirmations.Contains(originProductNo, StringComparer.Ordinal);

        if (confirmed && !present)
        {
            confirmations.Add(originProductNo);
        }
        else if (!confirmed && present)
        {
            confirmations.RemoveAll(value => string.Equals(value, originProductNo, StringComparison.Ordinal));
        }

        return this with { FullReplacementConfirmations = confirmations };
    }

    /// <summary>Resolves the configured time zone, falling back to the system local zone.</summary>
    public TimeZoneInfo ResolveTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.Local;
        }
        catch (InvalidTimeZoneException)
        {
            return TimeZoneInfo.Local;
        }
    }
}
