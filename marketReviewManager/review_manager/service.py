from __future__ import annotations

from datetime import timedelta
from threading import Event

from .analysis import analyze
from .domain import month_start, normalize, now_kst
from .generation import emoji_allocation


class ReviewService:
    def __init__(self, db, log=lambda message: None):
        self.db, self.log = db, log
        self.cancel = Event()

    def publish(self, browser, now=None):
        raise ValueError('일괄 자동 등록은 사용하지 않습니다. 각 답글을 확인하고 승인해서 올리기를 눌러주세요.')

    def approve_and_publish(self, browser, review_id, version, reply, now=None):
        if self.cancel.is_set():
            return {'published': 0, 'cancelled': True}
        review = next((r for r in self.db.reviews() if r.id == review_id), None)
        draft = self.db.drafts().get(review_id, {})
        if not review or not review.eligible(now):
            raise ValueError('이미 답변했거나 최근 1개월 대상이 아닌 리뷰입니다.')
        if draft.get('version') != version or draft.get('status') not in {'ready', 'review'}:
            raise ValueError('승인한 초안이 변경됐거나 등록 결과를 확인해야 합니다. 최신 상태를 확인하세요.')
        observed = browser.read_one(review_id)
        if observed.id != review.id:
            raise ValueError('조회된 리뷰번호가 승인한 리뷰와 다릅니다.')
        if observed.fingerprint() != review.fingerprint() or not observed.eligible(now):
            self.db.save_reviews([observed])
            raise ValueError('리뷰 원문 또는 기존 답글이 변경되어 등록하지 않았습니다. 최신 내용을 확인하세요.')
        if self.cancel.is_set():
            return {'published': 0, 'cancelled': True}
        plan = self.db.claim(review, expected_version=version, approved_reply=reply)
        try:
            verified = browser.publish_one(review, plan['reply'])
            if verified.id != review.id or normalize(verified.reply) != normalize(plan['reply']):
                raise RuntimeError('등록 후 답글 불일치')
            verified.reply_source = 'generated'
            self.db.save_reviews([verified])
            self.db.status(review.id, 'published', '사용자가 승인한 답글과 실제 등록 내용 재조회 일치')
        except Exception:
            self.db.status(review.id, 'uncertain', '등록 결과 미확인. 자동 재전송 금지')
            raise ValueError('등록 결과를 확인하지 못했습니다. 자동 재전송하지 않으며 다음 동기화에서 실제 답글을 확인합니다.') from None
        self.log('승인한 답글이 네이버에 등록된 것을 확인했습니다.')
        return {'published': 1, 'review_id': review_id}
