namespace CoffeeMoon.StoreSync.Core.Errors;

/// <summary>
/// Classification of every failure the sync pipeline can produce.
/// The distinction between transient and permanent drives retry behaviour, so each new code must
/// be added to <see cref="SyncErrorCodeExtensions.IsTransient"/> deliberately.
/// </summary>
public enum SyncErrorCode
{
    /// <summary>No error.</summary>
    None = 0,

    /// <summary>The caller's public IP is not registered in the Naver Commerce API Center.</summary>
    IpNotAllowed,

    /// <summary>Naver or Notion rate limiting.</summary>
    RateLimited,

    /// <summary>Token issuance or authentication failed.</summary>
    Unauthorized,

    /// <summary>The API rejected the request payload.</summary>
    BadRequest,

    /// <summary>DNS, TLS, socket or timeout failure.</summary>
    NetworkError,

    /// <summary>An unclassified server-side failure.</summary>
    UnknownError,

    /// <summary>Required Notion properties are missing or have the wrong type.</summary>
    NotionSchemaInvalid,

    /// <summary>The approved copy was empty or whitespace only.</summary>
    EmptyCopy,

    /// <summary>Neither product number was usable, or the two disagree.</summary>
    ProductNumberInvalid,

    /// <summary>The preserved regions of the detail page changed outside this application.</summary>
    TemplateRebaseRequired,

    /// <summary>The managed-region template has not been configured for this product.</summary>
    TemplateMissing,

    /// <summary>The proposed payload would have changed a field other than the approved one.</summary>
    ForbiddenFieldChange,

    /// <summary>The post-update read could not confirm the published copy.</summary>
    VerificationFailed,

    /// <summary>Credentials or property mapping are incomplete.</summary>
    ConfigurationMissing,

    /// <summary>Naver reported success but returned an unusable payload.</summary>
    UnexpectedApiResponse,

    /// <summary>
    /// An image line in the copy points outside the detail image folder, at a missing or
    /// unsupported file, or at a host other than Naver's image CDN. Nothing is uploaded or sent.
    /// </summary>
    DetailImageInvalid,
}

/// <summary>Behaviour and presentation attached to each error code.</summary>
public static class SyncErrorCodeExtensions
{
    /// <summary>
    /// True when retrying the same request later could succeed without any human action.
    /// Validation and safety failures are never transient: retrying them would either fail
    /// identically or, worse, publish something that was refused for a reason.
    /// </summary>
    public static bool IsTransient(this SyncErrorCode code) => code switch
    {
        SyncErrorCode.RateLimited => true,
        SyncErrorCode.NetworkError => true,
        SyncErrorCode.UnknownError => true,
        _ => false,
    };

    /// <summary>
    /// True when the error halts all publishing rather than only the current item.
    /// An unregistered IP or a bad credential affects every product equally, so continuing would
    /// only mark the whole queue as failed.
    /// </summary>
    public static bool StopsAllPublishing(this SyncErrorCode code) => code switch
    {
        SyncErrorCode.IpNotAllowed => true,
        SyncErrorCode.Unauthorized => true,
        SyncErrorCode.ConfigurationMissing => true,
        SyncErrorCode.NotionSchemaInvalid => true,
        _ => false,
    };

    /// <summary>True when the operator should be shown a Windows notification.</summary>
    public static bool DeservesNotification(this SyncErrorCode code) =>
        code != SyncErrorCode.None && (code.StopsAllPublishing() || !code.IsTransient());

    /// <summary>Concise Korean description written to the Notion error property.</summary>
    public static string ToKoreanMessage(this SyncErrorCode code) => code switch
    {
        SyncErrorCode.None => string.Empty,
        SyncErrorCode.IpNotAllowed =>
            "네이버 커머스 API에 이 PC의 공용 IP가 등록되어 있지 않습니다. API 센터에서 현재 공용 IPv4 주소를 등록한 뒤 연결 테스트를 다시 실행해 주세요.",
        SyncErrorCode.RateLimited =>
            "네이버 API 호출 한도를 초과했습니다. 잠시 후 자동으로 다시 시도합니다.",
        SyncErrorCode.Unauthorized =>
            "네이버 커머스 API 인증에 실패했습니다. 애플리케이션 ID와 시크릿을 다시 확인해 주세요.",
        SyncErrorCode.BadRequest =>
            "네이버 API가 요청을 거부했습니다. 상품 정보를 확인해 주세요.",
        SyncErrorCode.NetworkError =>
            "네트워크 연결에 문제가 있어 요청을 완료하지 못했습니다.",
        SyncErrorCode.UnknownError =>
            "알 수 없는 오류가 발생했습니다. 로그 폴더의 기록을 확인해 주세요.",
        SyncErrorCode.NotionSchemaInvalid =>
            "Notion 속성 구성이 올바르지 않습니다. 설정에서 속성 연결을 다시 확인해 주세요.",
        SyncErrorCode.EmptyCopy =>
            "최종 원고가 비어 있어 반영하지 않았습니다.",
        SyncErrorCode.ProductNumberInvalid =>
            "원상품 번호 또는 채널 상품 번호가 올바르지 않습니다. 숫자만 입력되어 있는지 확인해 주세요.",
        SyncErrorCode.TemplateRebaseRequired =>
            "상세페이지의 고정 영역이 외부에서 변경되었습니다. 덮어쓰지 않고 중단했습니다. 상세페이지 영역을 다시 설정해 주세요.",
        SyncErrorCode.TemplateMissing =>
            "이 상품의 상세페이지 관리 영역이 설정되지 않았습니다. 설정에서 영역을 먼저 지정해 주세요.",
        SyncErrorCode.ForbiddenFieldChange =>
            "상세페이지 외의 항목이 변경될 수 있어 반영을 중단했습니다. 가격, 재고, 옵션, 대표·추가 이미지는 이 프로그램이 변경하지 않습니다.",
        SyncErrorCode.VerificationFailed =>
            "반영 후 확인 단계에서 원고를 찾을 수 없어 완료로 표시하지 않았습니다.",
        SyncErrorCode.ConfigurationMissing =>
            "연결 설정이 완료되지 않았습니다. 설정 창에서 Notion과 네이버 정보를 입력해 주세요.",
        SyncErrorCode.UnexpectedApiResponse =>
            "네이버 API 응답 형식이 예상과 달라 처리를 중단했습니다.",
        SyncErrorCode.DetailImageInvalid =>
            "원고의 이미지 줄을 처리할 수 없어 반영하지 않았습니다. 이미지 파일 이름과 위치를 확인해 주세요.",
        _ => "처리 중 오류가 발생했습니다.",
    };
}
