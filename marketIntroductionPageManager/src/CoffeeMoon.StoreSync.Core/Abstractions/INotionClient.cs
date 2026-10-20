using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.Notion;
using CoffeeMoon.StoreSync.Core.Sync;

namespace CoffeeMoon.StoreSync.Core.Abstractions;

/// <summary>Result of a Notion connection test.</summary>
/// <param name="Succeeded">True when the token was accepted.</param>
/// <param name="KoreanMessage">Operator-facing Korean result.</param>
/// <param name="BotName">Integration name Notion reported, when available.</param>
public readonly record struct NotionConnectionTestResult(bool Succeeded, string KoreanMessage, string? BotName);

/// <summary>Access to the Notion data source that drives the queue.</summary>
public interface INotionClient
{
    /// <summary>Verifies the stored integration token.</summary>
    Task<NotionConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Resolves a data source id from a database URL, a bare database id or a data source id.
    /// A database with several data sources returns them all so the operator can choose.
    /// </summary>
    Task<IReadOnlyList<(string DataSourceId, string Name)>> ResolveDataSourcesAsync(
        string databaseUrlOrId,
        CancellationToken cancellationToken);

    /// <summary>Retrieves the schema of a data source.</summary>
    Task<NotionSchema> GetSchemaAsync(string dataSourceId, CancellationToken cancellationToken);

    /// <summary>
    /// Returns every row eligible for publishing, following the cursor until Notion reports no
    /// more pages so a queue longer than one page is never silently truncated.
    /// </summary>
    Task<IReadOnlyList<PublishQueueItem>> GetQueueAsync(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        CancellationToken cancellationToken);

    /// <summary>Returns rows left in the claimed state by an interrupted run.</summary>
    Task<IReadOnlyList<PublishQueueItem>> GetStaleProcessingItemsAsync(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        CancellationToken cancellationToken);

    /// <summary>Applies a property update to a page.</summary>
    Task UpdatePageAsync(string pageId, JsonObject updateBody, CancellationToken cancellationToken);
}
