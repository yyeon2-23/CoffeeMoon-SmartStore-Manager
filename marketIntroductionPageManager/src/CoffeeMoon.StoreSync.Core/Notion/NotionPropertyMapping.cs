namespace CoffeeMoon.StoreSync.Core.Notion;

/// <summary>
/// Binds each pipeline role to a property name in the operator's existing Notion table, plus the
/// option values used for the status properties. Every name is configurable because the table
/// already exists and this application must never rename or recreate the operator's properties.
/// </summary>
public sealed record NotionPropertyMapping
{
    /// <summary>Role to Notion property name.</summary>
    public required IReadOnlyDictionary<NotionPropertyRole, string> PropertyNames { get; init; }

    /// <summary>Copy-status value that marks copy as approved for publishing.</summary>
    public string ApprovedCopyStatusValue { get; init; } = "검수 완료";

    /// <summary>Publish-status value meaning "not started".</summary>
    public string PublishStatusWaiting { get; init; } = "대기";

    /// <summary>Publish-status value meaning "claimed by this application".</summary>
    public string PublishStatusProcessing { get; init; } = "처리 중";

    /// <summary>Publish-status value meaning "published and verified".</summary>
    public string PublishStatusSuccess { get; init; } = "완료";

    /// <summary>Publish-status value meaning "failed".</summary>
    public string PublishStatusFailure { get; init; } = "실패";

    /// <summary>Default mapping using the documented Korean property names.</summary>
    public static NotionPropertyMapping CreateDefault() => new()
    {
        PropertyNames = NotionPropertyRoles.All.ToDictionary(
            static role => role,
            NotionPropertyRoles.DefaultName),
    };

    /// <summary>Notion property name bound to a role, or null when the role is unmapped.</summary>
    public string? GetName(NotionPropertyRole role) =>
        PropertyNames.TryGetValue(role, out string? name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : null;

    /// <summary>Notion property name bound to a role, throwing when it is required but unmapped.</summary>
    public string GetRequiredName(NotionPropertyRole role) =>
        GetName(role) ?? throw new InvalidOperationException(
            $"Notion property for role '{role}' is not mapped.");

    /// <summary>True when the role has a property name assigned.</summary>
    public bool IsMapped(NotionPropertyRole role) => GetName(role) is not null;

    /// <summary>Returns a copy of this mapping with one role rebound.</summary>
    public NotionPropertyMapping WithProperty(NotionPropertyRole role, string? propertyName)
    {
        var names = new Dictionary<NotionPropertyRole, string>(PropertyNames);
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            names.Remove(role);
        }
        else
        {
            names[role] = propertyName;
        }

        return this with { PropertyNames = names };
    }

    /// <summary>All publish-status values this application writes.</summary>
    public IReadOnlyList<string> AllPublishStatusValues() =>
        [PublishStatusWaiting, PublishStatusProcessing, PublishStatusSuccess, PublishStatusFailure];
}
