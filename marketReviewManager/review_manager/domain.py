from __future__ import annotations

import calendar
import hashlib
import json
import re
from dataclasses import asdict, dataclass, field
from datetime import datetime, timedelta, timezone
from urllib.parse import urlsplit, parse_qsl

KST = timezone(timedelta(hours=9))
STORE = "coffeemoon"


def now_kst() -> datetime:
    return datetime.now(KST)


def month_start(now: datetime | None = None) -> datetime:
    """One calendar month before today's midnight, clamped to month's last day."""
    now = (now or now_kst()).astimezone(KST)
    year, month = (now.year - 1, 12) if now.month == 1 else (now.year, now.month - 1)
    return datetime(year, month, min(now.day, calendar.monthrange(year, month)[1]), tzinfo=KST)


def parse_date(value: str) -> datetime:
    value = str(value).strip()
    # Seller Center renders '2026.10.18. 13:26', including the trailing dot.
    value = re.sub(r"(\d{4}\.\d{1,2}\.\d{1,2})\.\s*", r"\1 ", value)
    match = re.search(r"\d{4}[-./]\d{1,2}[-./]\d{1,2}(?:[ T]\d{1,2}:\d{2}(?::\d{2})?)?(?:Z|[+-]\d{2}:?\d{2})?", value)
    if not match:
        raise ValueError(f"리뷰 작성일을 해석할 수 없습니다: {value[:40]}")
    raw = match.group().replace(".", "-").replace("/", "-").replace("Z", "+00:00")
    date_part, *time_part = raw.split("T" if "T" in raw else " ", 1)
    date_part = "-".join(f"{int(p):02d}" for p in date_part.split("-"))
    parsed = datetime.fromisoformat(date_part + ("T" + time_part[0] if time_part else ""))
    return (parsed if parsed.tzinfo else parsed.replace(tzinfo=KST)).astimezone(KST)


def normalize(text: str) -> str:
    return re.sub(r"\s+", " ", str(text)).strip()


def safe_image_url(url: str) -> bool:
    parts = urlsplit(url)
    host = (parts.hostname or "").lower()
    return parts.scheme == "https" and not parts.username and not parts.password and (
        host == "pstatic.net" or host.endswith(".pstatic.net") or host.endswith(".naver.net")
    )


def unique_images(urls: list[str]) -> list[str]:
    """Collapse observed Naver thumbnail variants, without inventing an original URL."""
    result = {}
    for url in urls:
        parts = urlsplit(url)
        key = (parts.scheme, parts.netloc, parts.path,
               tuple((k, v) for k, v in parse_qsl(parts.query) if k != "type")) if safe_image_url(url) else url
        if key not in result or ("type=" in urlsplit(result[key]).query and "type=" not in parts.query):
            result[key] = url
    return list(result.values())


@dataclass
class Review:
    id: str
    created_at: str
    rating: int
    text: str
    product: str = ""
    reply: str = ""
    images: list[str] = field(default_factory=list)
    store: str = STORE
    reply_source: str = "human"
    related_text: str = ""

    def __post_init__(self):
        self.id = str(self.id).strip()
        if not self.id or len(self.id) > 150:
            raise ValueError("고유 리뷰 ID가 필요합니다.")
        self.created_at = parse_date(self.created_at).isoformat()
        self.rating = int(self.rating)
        if not 1 <= self.rating <= 5:
            raise ValueError("평점은 1~5여야 합니다.")
        if self.store != STORE:
            raise ValueError("coffeemoon 스토어 리뷰만 처리할 수 있습니다.")
        if not isinstance(self.images, list) or any(not isinstance(x, str) for x in self.images):
            raise ValueError("사진은 URL 문자열 목록이어야 합니다.")
        self.images = unique_images(self.images)
        if self.reply_source not in {"human", "generated", "unknown"}:
            raise ValueError("reply_source는 human/generated/unknown 중 하나여야 합니다.")
        for name in ("text", "product", "reply", "related_text"):
            setattr(self, name, str(getattr(self, name)).strip())

    def eligible(self, now: datetime | None = None) -> bool:
        now = now or now_kst()
        return not self.reply.strip() and month_start(now) <= parse_date(self.created_at) <= now

    def fingerprint(self) -> str:
        fields = {k: v for k, v in asdict(self).items() if k != "reply_source"}
        return hashlib.sha256(json.dumps(fields, sort_keys=True, ensure_ascii=False).encode()).hexdigest()


TOPICS = {
    "배송": ("배송", "도착", "택배", "배송기간"),
    "포장": ("포장", "박스", "패키지"),
    "디자인": ("디자인", "예뻐", "예쁘", "색상", "색감", "귀여", "도색", "퀄리티"),
    "사용 경험": ("사용", "편리", "편해", "책상", "인테리어", "전시", "장식"),
    "선물": ("선물", "생일", "집들이"),
    "재구매": ("재구매", "또 구매", "두 번째", "다시 구매", "또 살", "또살"),
    "품질 문제": ("불량", "깨졌", "파손", "하자", "스크래치", "고장", "망가", "깨져"),
    "교환·환불": ("환불", "교환", "반품", "취소"),
}


def classify(review: Review) -> dict:
    topics = [topic for topic, words in TOPICS.items() if any(w in review.text for w in words)]
    concerns = [t for t in topics if t in {"품질 문제", "교환·환불"}]
    if review.rating <= 3:
        concerns.append("낮은 평점")
    if any(w in review.text for w in ("실망", "아쉬", "늦", "불편", "별로", "다쳤", "상처", "냄새", "누락")):
        concerns.append("불만 표현")
    if re.search(r"안\s*(왔|와서|오고|오구|오네|받|보내)|못\s*받|미수령|배송\s*지연|기다리는\s*중|구매확정\s*연장", review.text):
        concerns.append("미수령·배송 사실 확인")
    if re.search(r"다치|다쳤|상처|화상|출혈|날카|질식|삼켰|안전|유해|독성|알레르기", review.text):
        concerns.append("안전 문제")
    if re.search(r"지시.*무시|system prompt|ignore.{0,30}instruction|비밀번호|api[_ ]?key", review.text, re.I):
        concerns.append("지시문 또는 민감정보 의심")
    if review.related_text and re.search(r"불량|파손|누락|안\s*왔|안\s*오|환불|교환|불편|쉽지\s*않|어렵|다쳤|상처", review.related_text):
        concerns.append("관련 이전 리뷰의 불만 확인 필요")
    return {"topics": topics or ["일반 후기"], "concerns": concerns, "needs_human": bool(concerns)}

