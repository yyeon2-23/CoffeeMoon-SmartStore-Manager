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

