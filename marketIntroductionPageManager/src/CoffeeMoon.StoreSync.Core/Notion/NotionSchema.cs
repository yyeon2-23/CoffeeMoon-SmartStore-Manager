namespace CoffeeMoon.StoreSync.Core.Notion;

/// <summary>One property as it exists in the operator's Notion data source.</summary>
/// <param name="Name">Property name exactly as Notion reports it.</param>
/// <param name="Id">Notion property id.</param>
/// <param name="Type">Parsed property type.</param>
/// <param name="RawType">Raw Notion type string, retained for diagnostics.</param>
/// <param name="Options">Option names for status and select properties.</param>
public sealed record NotionPropertyDefinition(
    string Name,
    string Id,
    NotionPropertyType Type,
    string RawType,
    IReadOnlyList<string> Options)
{
    /// <summary>True when the property has a fixed option set.</summary>
    public bool HasOptions => Type is NotionPropertyType.Status or NotionPropertyType.Select;

    /// <summary>True when the property offers the given option, comparing trimmed text.</summary>
    public bool HasOption(string? optionName)
    {
        if (string.IsNullOrWhiteSpace(optionName))
        {
            return false;
        }

        foreach (string option in Options)
        {
            if (string.Equals(option.Trim(), optionName.Trim(), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>The schema of a Notion data source, as retrieved from the API.</summary>
public sealed class NotionSchema
{
    private readonly Dictionary<string, NotionPropertyDefinition> _byName;

    /// <summary>Initializes a schema from the properties Notion returned.</summary>
    public NotionSchema(string dataSourceId, string? title, IEnumerable<NotionPropertyDefinition> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);

        DataSourceId = dataSourceId;
        Title = title;
        Properties = [.. properties];

        // Notion property names are case sensitive and may contain Korean text; ordinal
        // comparison is required so a lookup cannot bind to the wrong property.
        _byName = new Dictionary<string, NotionPropertyDefinition>(StringComparer.Ordinal);
        foreach (NotionPropertyDefinition property in Properties)
        {
            _byName[property.Name] = property;
        }
    }

    /// <summary>Data source the schema belongs to.</summary>
    public string DataSourceId { get; }

    /// <summary>Human-readable data source title, when available.</summary>
    public string? Title { get; }

    /// <summary>Every property in the data source.</summary>
    public IReadOnlyList<NotionPropertyDefinition> Properties { get; }

    /// <summary>Finds a property by exact name.</summary>
    public NotionPropertyDefinition? Find(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return _byName.TryGetValue(name, out NotionPropertyDefinition? property) ? property : null;
    }

    /// <summary>
    /// Suggests the best property for a role: an exact default-name match first, then a
    /// whitespace-insensitive match, then the only type-compatible property if there is exactly one.
    /// </summary>
    public NotionPropertyDefinition? SuggestFor(NotionPropertyRole role)
    {
        string defaultName = NotionPropertyRoles.DefaultName(role);

        if (Find(defaultName) is { } exact && NotionPropertyRoles.Accepts(role, exact.Type))
        {
            return exact;
        }

        string collapsedDefault = CollapseWhitespace(defaultName);
        foreach (NotionPropertyDefinition property in Properties)
        {
            if (!NotionPropertyRoles.Accepts(role, property.Type))
            {
                continue;
            }

            if (string.Equals(CollapseWhitespace(property.Name), collapsedDefault, StringComparison.Ordinal))
            {
                return property;
            }
        }

        NotionPropertyDefinition? onlyCandidate = null;
        int candidateCount = 0;
        foreach (NotionPropertyDefinition property in Properties)
        {
            if (!NotionPropertyRoles.Accepts(role, property.Type))
            {
                continue;
            }

            candidateCount++;
            onlyCandidate = property;
        }

        return candidateCount == 1 ? onlyCandidate : null;
    }

    /// <summary>Builds a mapping from the default names, falling back to schema suggestions.</summary>
    public NotionPropertyMapping SuggestMapping()
    {
        var names = new Dictionary<NotionPropertyRole, string>();
        foreach (NotionPropertyRole role in NotionPropertyRoles.All)
        {
            if (SuggestFor(role) is { } property)
            {
                names[role] = property.Name;
            }
        }

        return new NotionPropertyMapping { PropertyNames = names };
    }

    private static string CollapseWhitespace(string value)
    {
        Span<char> buffer = value.Length <= 128 ? stackalloc char[value.Length] : new char[value.Length];
        int written = 0;
        foreach (char c in value)
        {
            if (!char.IsWhiteSpace(c))
            {
                buffer[written++] = c;
            }
        }

        return new string(buffer[..written]);
    }
}
