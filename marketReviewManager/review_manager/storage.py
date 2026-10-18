from __future__ import annotations

import json
import os
import sqlite3
from contextlib import contextmanager
from dataclasses import asdict
from pathlib import Path

from .domain import Review, normalize, now_kst


def data_dir() -> Path:
    base = Path(os.environ.get("LOCALAPPDATA", str(Path.home() / ".local" / "share")))
    folder = base / "CoffeeMoon" / "ReviewManager"
    folder.mkdir(parents=True, exist_ok=True)
    return folder


class Database:
    def __init__(self, path: Path | str):
        self.path = str(path)
        with self.connect() as conn:
            conn.executescript("""
                CREATE TABLE IF NOT EXISTS reviews (
                    id TEXT PRIMARY KEY, payload TEXT NOT NULL, fingerprint TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS drafts (
                    review_id TEXT PRIMARY KEY, fingerprint TEXT NOT NULL,
                    payload TEXT NOT NULL, status TEXT NOT NULL, updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS events (
                    id INTEGER PRIMARY KEY, review_id TEXT, action TEXT NOT NULL,
                    detail TEXT NOT NULL, created_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS metadata (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS draft_history (
                    id INTEGER PRIMARY KEY, review_id TEXT NOT NULL, payload TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );
            """)

    @contextmanager
    def connect(self):
        conn = sqlite3.connect(self.path, timeout=15)
        conn.row_factory = sqlite3.Row
        try:
            with conn:
                yield conn
        finally:
            conn.close()

    def save_reviews(self, reviews: list[Review]) -> int:
        with self.connect() as conn:
            for review in reviews:
                old = conn.execute("SELECT payload, fingerprint FROM reviews WHERE id=?", (review.id,)).fetchone()
                draft = conn.execute("SELECT payload, status FROM drafts WHERE review_id=?", (review.id,)).fetchone()
                if old:
                    previous = Review(**json.loads(old["payload"]))
                    if previous.reply_source == "generated" and normalize(previous.reply) == normalize(review.reply):
                        review.reply_source = "generated"
                if draft and review.reply:
                    proposed = json.loads(draft["payload"])["reply"]
                    if normalize(review.reply) == normalize(proposed):
                        review.reply_source = "generated"
                        conn.execute("UPDATE drafts SET status='published' WHERE review_id=?", (review.id,))
                    elif draft["status"] != "published":
                        conn.execute("UPDATE drafts SET status='conflict' WHERE review_id=?", (review.id,))
                fingerprint = review.fingerprint()
                if old and old["fingerprint"] != fingerprint:
                    conn.execute("UPDATE drafts SET status='stale' WHERE review_id=? AND status NOT IN ('published','uncertain','publishing','conflict')", (review.id,))
                conn.execute("INSERT OR REPLACE INTO reviews VALUES (?,?,?)", (review.id, json.dumps(asdict(review), ensure_ascii=False), fingerprint))
        return len(reviews)

    def reviews(self) -> list[Review]:
        with self.connect() as conn:
            return [Review(**json.loads(r[0])) for r in conn.execute("SELECT payload FROM reviews ORDER BY id")]

    def save_draft(self, review: Review, plan: dict, *, expected_version=None):
        with self.connect() as conn:
            conn.execute("BEGIN IMMEDIATE")
            existing = conn.execute("SELECT * FROM drafts WHERE review_id=?", (review.id,)).fetchone()
            current = conn.execute("SELECT fingerprint FROM reviews WHERE id=?", (review.id,)).fetchone()
            if not current or current[0] != review.fingerprint() or review.reply:
                raise ValueError("리뷰가 변경되었습니다. 최신 리뷰를 확인한 뒤 다시 생성합니다.")
            if existing and existing["status"] in {"published", "publishing", "uncertain", "conflict"}:
                raise ValueError("등록 완료/결과 미확인 답글은 재생성할 수 없습니다. 먼저 판매자센터와 동기화하세요.")
            if expected_version is not None and expected_version != (existing["updated_at"] if existing else ""):
                raise ValueError("답글이 변경되었습니다. 최신 답글을 확인하세요.")
            if existing:
                conn.execute("INSERT INTO draft_history(review_id,payload,created_at) VALUES (?,?,?)",
                             (review.id, existing["payload"], existing["updated_at"]))
            plan = {k: v for k, v in plan.items() if k not in {"reviewed_by_user", "approved_at", "version", "fingerprint", "status"}}
            status = "review" if plan.get("needs_human") else "ready"
            conn.execute("INSERT OR REPLACE INTO drafts VALUES (?,?,?,?,?)", (review.id, review.fingerprint(), json.dumps(plan, ensure_ascii=False), status, now_kst().isoformat()))

    def drafts(self) -> dict[str, dict]:
        with self.connect() as conn:
            return {r["review_id"]: {**json.loads(r["payload"]), "status": r["status"], "fingerprint": r["fingerprint"], "version": r["updated_at"]} for r in conn.execute("SELECT * FROM drafts")}

    def claim(self, review: Review, *, expected_version=None, approved_reply=None) -> dict:
        """One explicit approval claims exactly the displayed draft version and text."""
        if not expected_version or not isinstance(approved_reply, str) or not 1 <= len(approved_reply.strip()) <= 600:
            raise ValueError("화면에서 답글을 확인하고 승인해서 올리기를 눌러주세요.")
        with self.connect() as conn:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute("SELECT * FROM drafts WHERE review_id=?", (review.id,)).fetchone()
            current = conn.execute("SELECT fingerprint FROM reviews WHERE id=?", (review.id,)).fetchone()
            if (not row or row["status"] not in {"ready", "review"} or row["fingerprint"] != review.fingerprint()
                    or row["updated_at"] != expected_version or not current or current[0] != review.fingerprint() or review.reply):
                raise ValueError("등록 가능한 최신 초안이 아닙니다.")
            timestamp = now_kst().isoformat()
            plan = json.loads(row["payload"])
            plan.update(reply=approved_reply.strip(), reviewed_by_user=True, approved_at=timestamp)
            conn.execute("INSERT INTO draft_history(review_id,payload,created_at) VALUES (?,?,?)", (review.id, row["payload"], row["updated_at"]))
            conn.execute("UPDATE drafts SET status='publishing', payload=?, updated_at=? WHERE review_id=?",
                         (json.dumps(plan, ensure_ascii=False), timestamp, review.id))
            conn.execute("INSERT INTO events(review_id,action,detail,created_at) VALUES (?,?,?,?)",
                         (review.id, "approved", "화면의 초안 버전과 승인한 답글을 확인함", timestamp))
            return plan

    def status(self, review_id: str, status: str, detail: str = ""):
        with self.connect() as conn:
            conn.execute("UPDATE drafts SET status=?, updated_at=? WHERE review_id=?", (status, now_kst().isoformat(), review_id))
            conn.execute("INSERT INTO events(review_id,action,detail,created_at) VALUES (?,?,?,?)", (review_id, status, detail, now_kst().isoformat()))

    def meta(self, key: str, value=None):
        with self.connect() as conn:
            if value is not None:
                conn.execute("INSERT OR REPLACE INTO metadata VALUES (?,?)", (key, json.dumps(value, ensure_ascii=False)))
                return value
            row = conn.execute("SELECT value FROM metadata WHERE key=?", (key,)).fetchone()
            return json.loads(row[0]) if row else None

