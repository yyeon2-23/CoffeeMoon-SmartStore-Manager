import json
import tempfile
import unittest
from concurrent.futures import ThreadPoolExecutor
from dataclasses import replace
from pathlib import Path
from types import SimpleNamespace

from review_manager.analysis import analyze
from review_manager.generation import Generator
from review_manager.service import ReviewService
from review_manager.storage import Database
from test_core import NOW, plan, review


class ApprovalWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.db = Database(Path(self.temp.name) / 'reviews.sqlite3')
        self.item = review()
        self.db.save_reviews([self.item, review('old', reply='포장도 예쁘게 봐주셔서 감사합니다.')])
        self.db.save_draft(self.item, plan())
        self.service = ReviewService(self.db)

    def test_no_publish_without_explicit_approval_even_for_ready_drafts(self):
        with self.assertRaises(ValueError):
            self.db.claim(self.item)
        with self.assertRaises(ValueError):
            self.service.publish(object(), NOW)
        self.assertEqual(self.db.drafts()['1']['status'], 'ready')

    def test_approval_posts_only_selected_review_and_exact_edited_text(self):
        other = review('2')
        self.db.save_reviews([other])
        self.db.save_draft(other, plan())
        calls = []
        browser = SimpleNamespace(read_one=lambda rid: self.item,
                  publish_one=lambda item, text: calls.append((item.id, text)) or replace(item, reply=text))
        self.service.approve_and_publish(browser, '1', self.db.drafts()['1']['version'], '직접 확인한 답글입니다.', NOW)
        self.assertEqual(calls, [('1', '직접 확인한 답글입니다.')])
        self.assertEqual(self.db.drafts()['2']['status'], 'ready')
        self.assertTrue(self.db.drafts()['1']['reviewed_by_user'])

    def test_flagged_draft_requires_and_accepts_specific_human_approval(self):
        self.db.save_draft(self.item, plan(needs_human=True, reasons=['확인 필요']))
        d = self.db.drafts()['1']
        with self.assertRaises(ValueError):
            self.db.claim(self.item)
        p = self.db.claim(self.item, expected_version=d['version'], approved_reply=d['reply'])
        self.assertTrue(p['reviewed_by_user'])
        self.assertTrue(p['needs_human'])

    def test_old_approval_cannot_publish_a_new_draft(self):
        old = self.db.drafts()['1']
        self.db.save_draft(self.item, plan(reply='다른 초안입니다.'))
        with self.assertRaises(ValueError):
            self.service.approve_and_publish(object(), '1', old['version'], old['reply'], NOW)

    def test_two_simultaneous_approvals_get_only_one_claim(self):
        d = self.db.drafts()['1']
        def claim():
            try:
                self.db.claim(self.item, expected_version=d['version'], approved_reply=d['reply'])
                return True
            except ValueError:
                return False
        with ThreadPoolExecutor(max_workers=2) as pool:
            results = list(pool.map(lambda _: claim(), range(2)))
        self.assertEqual(sum(results), 1)

    def test_regeneration_retains_previous_text_and_replaces_only_after_success(self):
        old = self.db.drafts()['1']
        calls = []
        def generate(item, history, profile, use_emoji, **kwargs):
            calls.append((item, kwargs))
            return plan(reply='포장을 마음에 들어 해주셔서 감사합니다.')
        self.service.generate_one(SimpleNamespace(generate=generate), '1', previous_reply=old['reply'], expected_version=old['version'], now=NOW)
        new = self.db.drafts()['1']
        self.assertEqual(calls[0][0].fingerprint(), self.item.fingerprint())
        self.assertEqual(calls[0][1]['previous_reply'], old['reply'])
        self.assertEqual(new['previous_reply'], old['reply'])
        self.assertEqual(new['generation_index'], 2)
        self.assertNotEqual(new['version'], old['version'])
        self.assertNotIn('reviewed_by_user', new)
        with self.db.connect() as conn:
            self.assertEqual(conn.execute('SELECT COUNT(*) FROM draft_history').fetchone()[0], 1)

    def test_failed_or_identical_regeneration_preserves_displayed_draft(self):
        old = self.db.drafts()['1']
        def fail(*args, **kwargs):
            raise TimeoutError('local model unavailable')
        for generate in (fail, lambda *a, **k: plan()):
            with self.assertRaises((TimeoutError, ValueError)):
                self.service.generate_one(SimpleNamespace(generate=generate), '1', previous_reply=old['reply'], expected_version=old['version'], now=NOW)
            self.assertEqual(self.db.drafts()['1'], old)

    def test_review_change_during_generation_cannot_overwrite_newer_state(self):
        old = self.db.drafts()['1']
        def generate(*args, **kwargs):
            self.db.save_reviews([replace(self.item, text='수정된 리뷰')])
            return plan(reply='새로운 답글')
        with self.assertRaises(ValueError):
            self.service.generate_one(SimpleNamespace(generate=generate), '1', previous_reply=old['reply'], expected_version=old['version'], now=NOW)
        self.assertEqual(self.db.drafts()['1']['reply'], old['reply'])
        self.assertEqual(self.db.drafts()['1']['status'], 'stale')

    def test_automatic_generation_cannot_overwrite_a_draft_awaiting_approval(self):
        old = self.db.drafts()['1']
        self.service.generate_one(object(), '1', now=NOW)
        self.assertEqual(self.db.drafts()['1'], old)

    def test_openai_revision_has_all_images_original_text_and_redacted_previous_reply(self):
        calls = []
        def create(**kwargs):
            calls.append(kwargs)
            return SimpleNamespace(status='completed', output_text=json.dumps(plan()))
        item = review(images=[f'https://phinf.pstatic.net/{i}.jpg' for i in range(5)])
        Generator('test', 'test', SimpleNamespace(responses=SimpleNamespace(create=create))).generate(
            item, self.db.reviews(), analyze(self.db.reviews()), False,
            previous_reply='연락처 010-1234-5678', revision_reasons=['개인정보 제거'])
        content = calls[0]['input'][0]['content']
        data = json.loads(content[0]['text'])
        self.assertEqual(len(content)-1, 5)
        self.assertEqual(data['review'], item.text)
        self.assertIn('[연락처 생략]', data['revision']['previous_reply'])
        self.assertNotIn('010-1234-5678', data['revision']['previous_reply'])

    def test_sync_only_collects_and_never_claims_or_posts(self):
        calls = []
        browser = SimpleNamespace(set_period=lambda a, b: calls.append('period'),
                                  collect=lambda save, cancel, all_pages: {'complete_query': True, 'collected': 1})
        old = self.db.drafts()['1']
        self.assertTrue(self.service.sync(browser, NOW)['complete_query'])
        self.assertEqual(self.db.drafts()['1'], old)
        self.assertEqual(calls, ['period'])


if __name__ == '__main__':
    unittest.main()
