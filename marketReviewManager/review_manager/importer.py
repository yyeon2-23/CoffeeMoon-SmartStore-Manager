import csv
import io
import json
import re
from pathlib import Path

from .domain import Review

ALIASES = {
    "id": ("id", "리뷰번호", "리뷰 번호", "리뷰ID", "리뷰 ID"),
    "created_at": ("created_at", "리뷰등록일", "리뷰작성일", "리뷰 작성일", "작성일", "등록일"),
    "rating": ("rating", "평점", "구매자평점", "리뷰평점"),
    "text": ("text", "리뷰내용", "리뷰 내용", "내용"),
    "product": ("product", "상품명", "상품 이름"),
    "reply": ("reply", "판매자답글", "판매자 답글", "판매자답변", "판매자 답변", "답글내용", "답글"),
    "images": ("images", "사진URL", "사진 URL", "이미지URL", "사진"),
    "reply_source": ("reply_source", "답글출처"),
    "related_text": ("related_text", "관련일반리뷰"),
}


def load_reviews(path: str | Path) -> list[Review]:
    path = Path(path)
    raw = path.read_bytes()
    try:
        text = raw.decode("utf-8-sig")
    except UnicodeDecodeError:
        text = raw.decode("cp949")
    if path.suffix.lower() == ".json":
        rows = json.loads(text)
        rows = rows.get("reviews", []) if isinstance(rows, dict) else rows
    elif path.suffix.lower() in {".csv", ".tsv"}:
        rows = list(csv.DictReader(io.StringIO(text), delimiter="\t" if path.suffix.lower() == ".tsv" else ","))
    else:
        raise ValueError("CSV, TSV 또는 JSON 파일을 선택하세요.")
    if not isinstance(rows, list) or not rows:
        raise ValueError("리뷰 데이터가 비어 있습니다.")
    result, seen = [], set()
    for index, row in enumerate(rows, 2):
        mapped = {key: next((row[a] for a in aliases if a in row), None) for key, aliases in ALIASES.items()}
        for key in ("id", "created_at", "rating", "text", "reply"):
            if mapped[key] is None:
                raise ValueError(f"{index}행: 필수 열 {key}가 없습니다. 미답변 확인을 위해 reply 열도 필요합니다.")
        mapped = {key: value for key, value in mapped.items() if value is not None}
        if isinstance(mapped.get("images"), str):
            value = mapped["images"].strip()
            mapped["images"] = json.loads(value) if value.startswith("[") else [p.strip() for p in value.split("|") if p.strip()]
        rating = re.fullmatch(r"\s*([1-5])(?:\.0)?(?:\s*점)?\s*", str(mapped["rating"]))
        if not rating:
            raise ValueError(f"{index}행: 평점 형식을 확인하세요.")
        mapped["rating"] = int(rating[1])
        if "store" in row:
            mapped["store"] = row["store"]
        review = Review(**mapped)
        if review.id in seen:
            raise ValueError(f"중복 리뷰 ID: {review.id}. 파일의 고유 리뷰 번호를 확인하세요.")
        seen.add(review.id)
        result.append(review)
    return result
