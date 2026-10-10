from __future__ import annotations

import re
from collections import Counter
from statistics import mean, median

import emoji

from .domain import Review, classify

EMOTICON = re.compile(r"\^\^|\^[_\-]?\^|[><]\.[><]|:\)|:-\)|:D|ㅎㅎ+|ㅋㅋ+|ㅠㅠ+|ㅜㅜ+")


def emoji_list(text: str) -> list[str]:
    return [item["emoji"] for item in emoji.emoji_list(text)]


def analyze(reviews: list[Review], expected_total: int | None = None) -> dict:
    """Only observed, previously human-authored seller replies are style examples."""
    answered = [r for r in reviews if r.reply.strip()]
    human = [r for r in answered if r.reply_source == "human"]
    texts = [r.reply for r in human]
    counts = [len(emoji_list(t)) for t in texts]
    emojis = Counter(e for t in texts for e in emoji_list(t))
    ascii_symbols = Counter(e for t in texts for e in EMOTICON.findall(t))
    n = len(texts)
    phrases = Counter()
    for text in texts:
        for phrase in ("감사합니다", "감사드려요", "감사해요", "안녕하세요", "고객님", "소중한 후기", "좋은 하루", "행복한 하루", "만들겠습니다", "커피문"):
            if phrase in text:
                phrases[phrase] += 1
    ratio = sum(c > 0 for c in counts) / n if n else None
    # Zero observed use means zero decoration; never invent a fallback style.
    target = min(ratio, 0.65) if ratio is not None else 0.0
    emoticon_counts = [len(EMOTICON.findall(t)) for t in texts]
    sentences = [s.strip() for t in texts for s in re.split(r"[.!?\n]+", t) if s.strip()]
    openings = Counter(re.split(r"[.!?\n]+", t)[0].strip() for t in texts)
    closings = Counter(next((s.strip() for s in reversed(re.split(r"[.!?\n]+", t)) if s.strip()), "") for t in texts)
    examples = lambda rows: [{"id": r.id, "rating": r.rating, "review": r.text, "reply": r.reply} for r in rows[:3]]
    topics = sorted({t for r in human for t in classify(r)["topics"]})
    topic_responses = {t: {"count": sum(t in classify(r)["topics"] for r in human),
                          "examples": examples([r for r in human if t in classify(r)["topics"]])} for t in topics}
    buckets = {}
    for rating in range(1, 6):
        subset = [r for r in human if r.rating == rating]
        buckets[str(rating)] = {"count": len(subset), "emoji_rate": sum(bool(emoji_list(r.reply)) for r in subset) / len(subset) if subset else None,
                               "examples": examples(subset)}
    return {
        "review_count": len(reviews), "answered_count": len(answered), "human_reply_count": n,
        "excluded_reply_count": len(answered) - n,
        "coverage": "count_matched" if expected_total is not None and expected_total == len(reviews) else "partial_or_unknown",
        "expected_total": expected_total,
        "earliest": min((r.created_at for r in reviews), default=None),
        "latest": max((r.created_at for r in reviews), default=None),
        "emoji_reply_rate": ratio,
        "emoji_per_reply": mean(counts) if n else None,
        "emoji_per_decorated_reply": mean([c for c in counts if c]) if any(counts) else None,
        "emoji_distribution": dict(Counter(counts)),
        "common_emojis": emojis.most_common(12), "common_emoticons": ascii_symbols.most_common(12),
        "emoticon_reply_rate": sum(bool(EMOTICON.search(t)) for t in texts) / n if n else None,
        "emoticon_per_reply": mean(emoticon_counts) if n else None,
        "emoji_reply_count": sum(c > 0 for c in counts), "emoji_total": sum(counts),
        "emoticon_reply_count": sum(c > 0 for c in emoticon_counts), "emoticon_total": sum(emoticon_counts),
        "mean_sentence_length": round(mean(map(len, sentences)), 1) if sentences else None,
        "common_openings": openings.most_common(8), "common_closings": closings.most_common(8),
        "topic_responses": topic_responses,
        "complaint_responses": {"count": sum(classify(r)["needs_human"] for r in human),
                                "examples": examples([r for r in human if classify(r)["needs_human"]])},
        "representative_replies": examples(sorted(human, key=lambda r: r.created_at, reverse=True)),
        "mean_length": round(mean(map(len, texts)), 1) if n else None,
        "median_length": median(map(len, texts)) if n else None,
        "informal_polite_rate": sum(bool(re.search(r"[가-힣]요[.!~\s]*$", EMOTICON.sub("", emoji.replace_emoji(t)))) for t in texts) / n if n else None,
        "formal_polite_rate": sum("니다" in t for t in texts) / n if n else None,
        "common_phrases": phrases.most_common(15), "by_rating": buckets,
        "topic_counts": dict(Counter(t for r in reviews for t in classify(r)["topics"])),
        "target_emoji_rate": target, "emoji_cap": 1,
        "emoji_policy_source": "observed_capped" if n else "no_evidence",
        "warnings": (["기존 판매자 답글이 없어 스타일을 분석할 수 없습니다."] if not n else ["답글 표본이 20개 미만이므로 문체 추정의 신뢰도가 낮습니다."] if n < 20 else [])
            + (["조회된 건수만 분석했습니다. 스토어 전체 리뷰를 수집했는지 아직 확인되지 않았습니다."] if expected_total is None or expected_total != len(reviews) else ["입력한 전체 건수와 일치합니다. 판매자센터의 전체 기간·전체 답변 상태 필터도 확인하세요."]),
    }


def report(profile: dict) -> str:
    def pct(value):
        return "분석 불가" if value is None else f"{value * 100:.1f}%"
    lines = ["커피문 · 판매자 답글 스타일 분석", "",
        f"수집 리뷰: {profile['review_count']:,}건 / 답변 있음: {profile['answered_count']:,}건",
        f"분석한 기존 판매자 답글: {profile['human_reply_count']:,}건 (생성/출처불명 제외: {profile['excluded_reply_count']}건)",
        f"수집 기간: {profile['earliest'] or '없음'} ~ {profile['latest'] or '없음'}", "",
        f"이모지가 있는 답글: {pct(profile['emoji_reply_rate'])}",
        f"전체 답글당 평균 이모지: {profile['emoji_per_reply'] if profile['emoji_per_reply'] is not None else '분석 불가'}",
        f"이모지 사용 답글당 평균: {profile['emoji_per_decorated_reply'] if profile['emoji_per_decorated_reply'] is not None else '분석 불가'}",
        f"문자 이모티콘(^^, :), ㅎㅎ 등) 사용률: {pct(profile['emoticon_reply_rate'])}",
        f"평균 답글 길이: {profile['mean_length'] if profile['mean_length'] is not None else '분석 불가'}자",
        f"해요체 종결 비율: {pct(profile['informal_polite_rate'])}",
        f"합니다체 포함 비율: {pct(profile['formal_polite_rate'])}", "",
        "자주 쓰는 이모지: " + (", ".join(f"{e} {n}회" for e, n in profile["common_emojis"]) or "없음"),
        "자주 쓰는 문자 이모티콘: " + (", ".join(f"{e} {n}회" for e, n in profile["common_emoticons"]) or "없음"),
        "자주 쓰는 표현: " + (", ".join(f"{e} ({n}건)" for e, n in profile["common_phrases"]) or "없음"), "",
        f"생성 시 이모지 목표: {profile['target_emoji_rate'] * 100:.0f}% / 답글당 최대 1개",
        "관측된 사용률만 사용합니다. 기존 사용률이 0%이면 생성 답글에도 이모지를 넣지 않습니다.", "",
        *profile["warnings"], "", "별점별 이모지 사용률:"]
    lines.extend(f"  {rating}점: {data['count']}건, {pct(data['emoji_rate'])}" for rating, data in profile["by_rating"].items())
    lines += ["", f"평균 문장 길이: {profile['mean_sentence_length']}자 (문장부호·줄바꿈 기준)",
              f"문자 이모티콘: {profile['emoticon_total']}개 / 답글당 {profile['emoticon_per_reply']}",
              "", "자주 쓰는 시작 표현:"]
    lines.extend(f"  {text} ({count}건)" for text, count in profile['common_openings'])
    lines += ["", "자주 쓰는 마무리:"]
    lines.extend(f"  {text} ({count}건)" for text, count in profile['common_closings'])
    lines += ["", "실제 기존 답글 예시 (생성 답글 제외):"]
    for row in profile['representative_replies']:
        lines += [f"  리뷰 {row['id']} / {row['rating']}점", f"  고객: {row['review']}", f"  판매자: {row['reply']}", ""]
    lines += ["유형별 기존 답글:"]
    for topic, data in profile['topic_responses'].items():
        lines.append(f"  {topic}: {data['count']}건")
        if data['examples']:
            lines.append("    " + data['examples'][0]['reply'])
    return "\n".join(lines)

