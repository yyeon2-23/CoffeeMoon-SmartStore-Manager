using System.Collections.Frozen;

namespace CoffeeMoon.StoreSync.Core.Notion;

/// <summary>The job a Notion property does in the sync pipeline.</summary>
public enum NotionPropertyRole
{
    /// <summary>Product name, used for display and log messages.</summary>
    ProductName,

    /// <summary>Approved copy to publish.</summary>
    FinalCopy,

    /// <summary>Editorial state; publishing requires the approved value.</summary>
    CopyStatus,

    /// <summary>Operator's request to publish.</summary>
    PublishRequest,

    /// <summary>Result state written back by this application.</summary>
    PublishStatus,

    /// <summary>Timestamp of the last successful publish.</summary>
    PublishedAt,

    /// <summary>Failure detail written back by this application.</summary>
    ErrorMessage,

    /// <summary>Naver origin product number.</summary>
    OriginProductNumber,

    /// <summary>Naver channel product number.</summary>
    ChannelProductNumber,

    /// <summary>Hash of the last successfully published copy, used for idempotency.</summary>
    PublishedHash,
}

/// <summary>Notion property types this application understands.</summary>
public enum NotionPropertyType
{
    /// <summary>A type this application cannot use.</summary>
    Unsupported = 0,

    /// <summary>The database title property.</summary>
    Title,

    /// <summary>Rich text.</summary>
    RichText,

    /// <summary>Status property with a fixed option set.</summary>
    Status,

    /// <summary>Select property with a fixed option set.</summary>
    Select,

    /// <summary>Checkbox.</summary>
    Checkbox,

    /// <summary>Date, optionally with time.</summary>
    Date,

    /// <summary>Number.</summary>
    Number,
}

/// <summary>Static description of what each role needs from the Notion schema.</summary>
/// <param name="Role">The role described.</param>
/// <param name="DefaultKoreanName">Default Korean property name suggested during setup.</param>
/// <param name="AcceptedTypes">Property types the role can bind to.</param>
/// <param name="IsAlwaysRequired">True when synchronization cannot run without this property.</param>
/// <param name="IsWritten">True when this application writes the property back.</param>
public readonly record struct NotionPropertyRoleInfo(
    NotionPropertyRole Role,
    string DefaultKoreanName,
    IReadOnlyList<NotionPropertyType> AcceptedTypes,
    bool IsAlwaysRequired,
    bool IsWritten);

/// <summary>Lookup table describing every role.</summary>
public static class NotionPropertyRoles
{
    private static readonly FrozenDictionary<NotionPropertyRole, NotionPropertyRoleInfo> Map =
        new NotionPropertyRoleInfo[]
        {
            new(NotionPropertyRole.ProductName, "상품명",
                [NotionPropertyType.Title], true, false),
            new(NotionPropertyRole.FinalCopy, "최종 원고",
                [NotionPropertyType.RichText], true, false),
            new(NotionPropertyRole.CopyStatus, "원고 상태",
                [NotionPropertyType.Status, NotionPropertyType.Select], true, false),
            new(NotionPropertyRole.PublishRequest, "스토어 반영 요청",
                [NotionPropertyType.Checkbox], true, true),
            new(NotionPropertyRole.PublishStatus, "반영 상태",
                [NotionPropertyType.Status, NotionPropertyType.Select], true, true),
            new(NotionPropertyRole.PublishedAt, "반영 일시",
                [NotionPropertyType.Date], true, true),
            new(NotionPropertyRole.ErrorMessage, "오류 내용",
                [NotionPropertyType.RichText], true, true),
            new(NotionPropertyRole.OriginProductNumber, "원상품 번호",
                [NotionPropertyType.Number, NotionPropertyType.RichText], false, false),
            new(NotionPropertyRole.ChannelProductNumber, "채널 상품 번호",
                [NotionPropertyType.Number, NotionPropertyType.RichText], false, false),
            new(NotionPropertyRole.PublishedHash, "반영 해시",
                [NotionPropertyType.RichText], false, true),
        }.ToFrozenDictionary(static info => info.Role);

    /// <summary>All roles in setup-wizard display order.</summary>
    public static IReadOnlyList<NotionPropertyRole> All { get; } =
        Enum.GetValues<NotionPropertyRole>();

    /// <summary>Describes a role.</summary>
    public static NotionPropertyRoleInfo Describe(NotionPropertyRole role) => Map[role];

    /// <summary>Default Korean property name for a role.</summary>
    public static string DefaultName(NotionPropertyRole role) => Map[role].DefaultKoreanName;

    /// <summary>True when the role can bind to the given property type.</summary>
    public static bool Accepts(NotionPropertyRole role, NotionPropertyType type) =>
        Map[role].AcceptedTypes.Contains(type);

    /// <summary>Korean label for a property type, used in the schema report.</summary>
    public static string DescribeType(NotionPropertyType type) => type switch
    {
        NotionPropertyType.Title => "제목",
        NotionPropertyType.RichText => "텍스트",
        NotionPropertyType.Status => "상태",
        NotionPropertyType.Select => "선택",
        NotionPropertyType.Checkbox => "체크박스",
        NotionPropertyType.Date => "날짜",
        NotionPropertyType.Number => "숫자",
        _ => "지원하지 않는 형식",
    };

    /// <summary>Maps a Notion API type string to the supported set.</summary>
    public static NotionPropertyType ParseType(string? notionType) => notionType switch
    {
        "title" => NotionPropertyType.Title,
        "rich_text" => NotionPropertyType.RichText,
        "status" => NotionPropertyType.Status,
        "select" => NotionPropertyType.Select,
        "checkbox" => NotionPropertyType.Checkbox,
        "date" => NotionPropertyType.Date,
        "number" => NotionPropertyType.Number,
        _ => NotionPropertyType.Unsupported,
    };

    /// <summary>Maps a supported type back to its Notion API type string.</summary>
    public static string ToApiTypeString(NotionPropertyType type) => type switch
    {
        NotionPropertyType.Title => "title",
        NotionPropertyType.RichText => "rich_text",
        NotionPropertyType.Status => "status",
        NotionPropertyType.Select => "select",
        NotionPropertyType.Checkbox => "checkbox",
        NotionPropertyType.Date => "date",
        NotionPropertyType.Number => "number",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported Notion property type."),
    };
}
