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

    def sync(self, browser, now=None):
        end = now or now_kst()
        if not any(r.reply and r.reply_source == 'human' for r in self.db.reviews()):
            self.log('기존 판매자 말투를 자동으로 가져오고 있습니다.')
            browser.set_period(end - timedelta(days=365), end)
            result = browser.collect(self.db.save_reviews, self.cancel, True)
            if not result.get('complete_query') or self.cancel.is_set():
                return result
        browser.set_period(month_start(end), end)
        result = browser.collect(self.db.save_reviews, self.cancel, True)
        if result.get('complete_query'):
            self.db.meta('last_sync', now_kst().isoformat())
        return result

    def generate_one(self, generator, review_id, *, previous_reply=None, expected_version=None, now=None):
        if self.cancel.is_set():
            return {'cancelled': True}
        history = self.db.reviews()
        review = next((r for r in history if r.id == review_id), None)
        old = self.db.drafts().get(review_id, {})
        if not review or not review.eligible(now):
            raise ValueError('최근 1개월의 미답변 리뷰만 생성할 수 있습니다.')
        if old.get('status') in {'publishing', 'published', 'uncertain', 'conflict'}:
            raise ValueError('등록 중이거나 등록 결과를 확인해야 하는 답글입니다.')
        version = old.get('version', '')
        if expected_version is not None and expected_version != version:
            raise ValueError('답글이 변경되었습니다. 최신 답글을 확인하세요.')
        if previous_reply is None and old.get('status') in {'ready', 'review'}:
            return {'skipped': True}
        if previous_reply is not None and not 1 <= len(previous_reply.strip()) <= 600:
            raise ValueError('개선할 이전 답글은 1~600자여야 합니다.')
        profile = analyze(history, self.db.meta('expected_total'))
        emojis = emoji_allocation([r for r in history if r.eligible(now)], profile['target_emoji_rate'])
        attempts = 2 if previous_reply is not None else 1
        for attempt in range(1, attempts + 1):
            kwargs = {} if previous_reply is None else dict(previous_reply=previous_reply,
                      revision_reasons=old.get('reasons', []), revision_attempt=attempt)
            plan = generator.generate(review, history, profile, review.id in emojis, **kwargs)
            if self.cancel.is_set():
                return {'cancelled': True}
            if previous_reply is None or normalize(plan['reply']) != normalize(previous_reply):
                break
            if attempt == attempts:
                raise ValueError('AI가 이전과 같은 답글을 반환했습니다. 기존 답글은 보존했습니다. 다시 생성을 눌러주세요.')
            self.log('이전과 같은 답글이어서 한 번 더 개선하고 있습니다.')
        plan['generation_index'] = int(old.get('generation_index', 1 if old else 0)) + 1
        if previous_reply is not None:
            plan['previous_reply'] = previous_reply
        self.db.save_draft(review, plan, expected_version=version)
        self.log('새 답글이 준비됐습니다. 확인 후 승인해서 올려주세요.')
        return {'generated': 1, 'review_id': review_id}

    def generate(self, generator, now=None):
        existing = self.db.drafts()
        pending = [r for r in self.db.reviews() if r.eligible(now) and
                   (r.id not in existing or existing[r.id]['status'] == 'stale')]
        count, failed = 0, 0
        for review in pending:
            if self.cancel.is_set():
                break
            try:
                result = self.generate_one(generator, review.id, now=now)
                count += result.get('generated', 0)
            except Exception as exc:
                failed += 1
                self.log(f'생성 실패: 리뷰 {review.id} ({type(exc).__name__})')
        return {'generated': count, 'failed': failed}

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
