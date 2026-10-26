using System.Text.Json.Nodes;

namespace CoffeeMoon.StoreSync.Core.Notion;

/// <summary>
/// Builds the request bodies sent to the Notion data source query and page update endpoints.
/// Kept free of HTTP concerns so the exact JSON shape can be asserted in unit tests.
/// </summary>
public static class NotionQueryBuilder
{
    /// <summary>Page size used for queue queries.</summary>
    public const int DefaultPageSize = 100;

    /// <summary>
    /// Builds the compound filter that selects publishable rows: the operator has ticked the
    /// publish request and the copy has reached the approved editorial state. Both conditions
    /// are required, so a half-finished row is never picked up.
    /// </summary>
    public static JsonObject BuildQueueFilter(NotionSchema schema, NotionPropertyMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(mapping);

        string publishRequestName = mapping.GetRequiredName(NotionPropertyRole.PublishRequest);
        string copyStatusName = mapping.GetRequiredName(NotionPropertyRole.CopyStatus);

        NotionPropertyType copyStatusType = schema.Find(copyStatusName)?.Type
            ?? throw new InvalidOperationException($"Notion property '{copyStatusName}' was not found in the schema.");

        if (copyStatusType is not (NotionPropertyType.Status or NotionPropertyType.Select))
        {
            throw new InvalidOperationException(
                $"Notion property '{copyStatusName}' must be a status or select property.");
        }

        var conditions = new JsonArray
        {
            new JsonObject
            {
                ["property"] = publishRequestName,
                ["checkbox"] = new JsonObject { ["equals"] = true },
            },
            new JsonObject
            {
                ["property"] = copyStatusName,
                [NotionPropertyRoles.ToApiTypeString(copyStatusType)] = new JsonObject
                {
                    ["equals"] = mapping.ApprovedCopyStatusValue,
                },
            },
        };

        return new JsonObject
        {
            ["and"] = conditions,
        };
    }

    /// <summary>Builds the full query body, including the cursor for a follow-up page.</summary>
    public static JsonObject BuildQueueQuery(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        string? startCursor = null,
        int pageSize = DefaultPageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, DefaultPageSize);

        var body = new JsonObject
        {
            ["filter"] = BuildQueueFilter(schema, mapping),
            ["page_size"] = pageSize,
        };

        if (!string.IsNullOrWhiteSpace(startCursor))
        {
            body["start_cursor"] = startCursor;
        }

        return body;
    }

    /// <summary>Builds a page update body that sets the publish status to the claimed state.</summary>
    public static JsonObject BuildClaimUpdate(NotionSchema schema, NotionPropertyMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(mapping);

        var properties = new JsonObject();
        AddStatusProperty(properties, schema, mapping, NotionPropertyRole.PublishStatus, mapping.PublishStatusProcessing);

        return new JsonObject { ["properties"] = properties };
    }

    /// <summary>
    /// Builds the success write-back: completed state, publish time in Asia/Seoul, cleared error,
    /// the publish request unticked so the row is not picked up again, and the published hash.
    /// </summary>
    public static JsonObject BuildSuccessUpdate(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        DateTimeOffset publishedAt,
        string publishedHash)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(mapping);

        var properties = new JsonObject();

        AddStatusProperty(properties, schema, mapping, NotionPropertyRole.PublishStatus, mapping.PublishStatusSuccess);
        AddDateProperty(properties, schema, mapping, NotionPropertyRole.PublishedAt, publishedAt);
        AddRichTextProperty(properties, schema, mapping, NotionPropertyRole.ErrorMessage, string.Empty);
        AddCheckboxProperty(properties, schema, mapping, NotionPropertyRole.PublishRequest, false);
        AddRichTextProperty(properties, schema, mapping, NotionPropertyRole.PublishedHash, publishedHash);

        return new JsonObject { ["properties"] = properties };
    }

    /// <summary>
    /// Builds the failure write-back: failed state and the error text. The publish request stays
    /// ticked so the operator can fix the cause and the row is retried on the next poll.
    /// </summary>
    public static JsonObject BuildFailureUpdate(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        string errorMessage)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(mapping);

        var properties = new JsonObject();

        AddStatusProperty(properties, schema, mapping, NotionPropertyRole.PublishStatus, mapping.PublishStatusFailure);
        AddCheckboxProperty(properties, schema, mapping, NotionPropertyRole.PublishRequest, true);
        AddRichTextProperty(properties, schema, mapping, NotionPropertyRole.ErrorMessage,
            NotionRichText.Truncate(errorMessage, NotionRichText.MaxCharactersPerItem));

        return new JsonObject { ["properties"] = properties };
    }

    /// <summary>Builds an update that returns a row to the waiting state after an interrupted run.</summary>
    public static JsonObject BuildRecoveryUpdate(NotionSchema schema, NotionPropertyMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(mapping);

        var properties = new JsonObject();
        AddStatusProperty(properties, schema, mapping, NotionPropertyRole.PublishStatus, mapping.PublishStatusWaiting);

        return new JsonObject { ["properties"] = properties };
    }

    private static void AddStatusProperty(
        JsonObject properties,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        NotionPropertyRole role,
        string value)
    {
        if (mapping.GetName(role) is not { } name || schema.Find(name) is not { } definition)
        {
            return;
        }

        // status and select take the same shape but must be sent under their own type key.
        switch (definition.Type)
        {
            case NotionPropertyType.Status:
                properties[name] = new JsonObject
                {
                    ["status"] = new JsonObject { ["name"] = value },
                };
                break;

            case NotionPropertyType.Select:
                properties[name] = new JsonObject
                {
                    ["select"] = new JsonObject { ["name"] = value },
                };
                break;

            default:
                throw new InvalidOperationException(
                    $"Notion property '{name}' must be a status or select property.");
        }
    }

    private static void AddRichTextProperty(
        JsonObject properties,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        NotionPropertyRole role,
        string value)
    {
        if (mapping.GetName(role) is not { } name || schema.Find(name) is not { } definition)
        {
            return;
        }

        if (definition.Type != NotionPropertyType.RichText)
        {
            return;
        }

        properties[name] = new JsonObject
        {
            ["rich_text"] = NotionRichText.BuildRichTextArray(value),
        };
    }

    private static void AddCheckboxProperty(
        JsonObject properties,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        NotionPropertyRole role,
        bool value)
    {
        if (mapping.GetName(role) is not { } name || schema.Find(name) is not { } definition)
        {
            return;
        }

        if (definition.Type != NotionPropertyType.Checkbox)
        {
            return;
        }

        properties[name] = new JsonObject { ["checkbox"] = value };
    }

    private static void AddDateProperty(
        JsonObject properties,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        NotionPropertyRole role,
        DateTimeOffset value)
    {
        if (mapping.GetName(role) is not { } name || schema.Find(name) is not { } definition)
        {
            return;
        }

        if (definition.Type != NotionPropertyType.Date)
        {
            return;
        }

        properties[name] = new JsonObject
        {
            ["date"] = new JsonObject
            {
                // ISO 8601 with the offset preserved so Notion shows Korean local time.
                ["start"] = value.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
            },
        };
    }
}
