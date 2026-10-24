namespace CoffeeMoon.StoreSync.Core.Notion;

/// <summary>Severity of a schema finding.</summary>
public enum SchemaIssueSeverity
{
    /// <summary>Publishing can proceed; the operator may still want to fix this.</summary>
    Warning,

    /// <summary>Publishing is disabled until this is fixed.</summary>
    Blocking,
}

/// <summary>One finding from schema validation.</summary>
/// <param name="Role">Role the finding concerns.</param>
/// <param name="Severity">Whether the finding blocks publishing.</param>
/// <param name="KoreanMessage">Operator-facing Korean explanation.</param>
public readonly record struct SchemaIssue(
    NotionPropertyRole Role,
    SchemaIssueSeverity Severity,
    string KoreanMessage);

/// <summary>Full schema report shown in the settings window.</summary>
/// <param name="Issues">Every finding, blocking ones first.</param>
public readonly record struct SchemaValidationReport(IReadOnlyList<SchemaIssue> Issues)
{
    /// <summary>True when synchronization may be enabled.</summary>
    public bool CanPublish => !Issues.Any(static issue => issue.Severity == SchemaIssueSeverity.Blocking);

    /// <summary>Findings that block publishing.</summary>
    public IEnumerable<SchemaIssue> BlockingIssues =>
        Issues.Where(static issue => issue.Severity == SchemaIssueSeverity.Blocking);

    /// <summary>Single-line Korean summary for the status dashboard.</summary>
    public string ToKoreanSummary()
    {
        if (Issues.Count == 0)
        {
            return "Notion 속성 구성이 정상입니다.";
        }

        int blocking = Issues.Count(static issue => issue.Severity == SchemaIssueSeverity.Blocking);
        int warnings = Issues.Count - blocking;

        return blocking > 0
            ? $"필수 속성 문제 {blocking}건이 있어 반영을 진행할 수 없습니다. (경고 {warnings}건)"
            : $"경고 {warnings}건이 있지만 반영은 가능합니다.";
    }
}

/// <summary>
/// Validates the operator's existing Notion schema against the mapping.
/// A missing or mistyped property disables publishing rather than triggering a schema change:
/// this application never creates, renames or deletes the operator's Notion properties.
/// </summary>
public static class NotionSchemaValidator
{
    /// <summary>Validates a mapping against a schema.</summary>
    public static SchemaValidationReport Validate(NotionSchema schema, NotionPropertyMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(mapping);

        var issues = new List<SchemaIssue>();

        foreach (NotionPropertyRole role in NotionPropertyRoles.All)
        {
            ValidateRole(schema, mapping, role, issues);
        }

        ValidateProductNumberPair(schema, mapping, issues);
        ValidateStatusOptions(schema, mapping, issues);

        issues.Sort(static (left, right) => right.Severity.CompareTo(left.Severity));
        return new SchemaValidationReport(issues);
    }

    private static void ValidateRole(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        NotionPropertyRole role,
        List<SchemaIssue> issues)
    {
        NotionPropertyRoleInfo info = NotionPropertyRoles.Describe(role);
        string? mappedName = mapping.GetName(role);

        if (mappedName is null)
        {
            // Product-number roles are checked as a pair below; either one may be absent.
            if (info.IsAlwaysRequired)
            {
                issues.Add(new SchemaIssue(role, SchemaIssueSeverity.Blocking,
                    $"'{info.DefaultKoreanName}' 역할에 연결할 Notion 속성을 선택해 주세요."));
            }
            else if (role == NotionPropertyRole.PublishedHash)
            {
                issues.Add(new SchemaIssue(role, SchemaIssueSeverity.Warning,
                    $"'{info.DefaultKoreanName}' 속성이 연결되지 않았습니다. 같은 원고를 다시 반영하는 것을 막을 수 없습니다."));
            }

            return;
        }

        NotionPropertyDefinition? property = schema.Find(mappedName);
        if (property is null)
        {
            SchemaIssueSeverity severity = info.IsAlwaysRequired
                ? SchemaIssueSeverity.Blocking
                : SchemaIssueSeverity.Warning;

            issues.Add(new SchemaIssue(role, severity,
                $"Notion 데이터베이스에 '{mappedName}' 속성이 없습니다. 속성 이름을 확인해 주세요."));
            return;
        }

        if (!NotionPropertyRoles.Accepts(role, property.Type))
        {
            string expected = string.Join(" 또는 ",
                info.AcceptedTypes.Select(NotionPropertyRoles.DescribeType));

            issues.Add(new SchemaIssue(role, SchemaIssueSeverity.Blocking,
                $"'{mappedName}' 속성의 형식이 '{NotionPropertyRoles.DescribeType(property.Type)}'입니다. "
                + $"'{expected}' 형식이어야 합니다."));
        }
    }

    private static void ValidateProductNumberPair(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        List<SchemaIssue> issues)
    {
        bool originUsable = IsUsable(schema, mapping, NotionPropertyRole.OriginProductNumber);
        bool channelUsable = IsUsable(schema, mapping, NotionPropertyRole.ChannelProductNumber);

        if (!originUsable && !channelUsable)
        {
            issues.Add(new SchemaIssue(NotionPropertyRole.OriginProductNumber, SchemaIssueSeverity.Blocking,
                "'원상품 번호' 또는 '채널 상품 번호' 중 하나는 반드시 연결되어야 합니다. "
                + "두 속성이 모두 없으면 어떤 상품을 수정할지 알 수 없습니다."));
        }
    }

    private static bool IsUsable(NotionSchema schema, NotionPropertyMapping mapping, NotionPropertyRole role)
    {
        string? name = mapping.GetName(role);
        if (name is null)
        {
            return false;
        }

        NotionPropertyDefinition? property = schema.Find(name);
        return property is not null && NotionPropertyRoles.Accepts(role, property.Type);
    }

    private static void ValidateStatusOptions(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        List<SchemaIssue> issues)
    {
        ValidateOption(schema, mapping, NotionPropertyRole.CopyStatus,
            mapping.ApprovedCopyStatusValue, SchemaIssueSeverity.Blocking, issues,
            "승인 값");

        // Publish-status values are written by this application, so a missing option means the
        // write will fail at run time. Notion rejects unknown status options on update.
        foreach (string value in mapping.AllPublishStatusValues())
        {
            ValidateOption(schema, mapping, NotionPropertyRole.PublishStatus,
                value, SchemaIssueSeverity.Blocking, issues, "반영 상태 값");
        }
    }

    private static void ValidateOption(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        NotionPropertyRole role,
        string optionName,
        SchemaIssueSeverity severity,
        List<SchemaIssue> issues,
        string label)
    {
        string? propertyName = mapping.GetName(role);
        if (propertyName is null)
        {
            return;
        }

        NotionPropertyDefinition? property = schema.Find(propertyName);
        if (property is null || !property.HasOptions)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(optionName))
        {
            issues.Add(new SchemaIssue(role, severity,
                $"'{propertyName}' 속성의 {label}이 비어 있습니다."));
            return;
        }

        if (!property.HasOption(optionName))
        {
            string available = property.Options.Count == 0
                ? "(선택 항목 없음)"
                : string.Join(", ", property.Options);

            issues.Add(new SchemaIssue(role, severity,
                $"'{propertyName}' 속성에 '{optionName}' 항목이 없습니다. "
                + $"Notion에서 항목을 추가하거나 설정에서 다른 값을 지정해 주세요. 현재 항목: {available}"));
        }
    }
}
