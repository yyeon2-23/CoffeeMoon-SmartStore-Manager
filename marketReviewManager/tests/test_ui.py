import tempfile
import time
import unittest
from dataclasses import replace
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import app
from review_manager.domain import now_kst
from review_manager.storage import Database
from test_core import plan, review


class UserWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        folder = Path(self.temp.name)
        db = Database(folder / 'reviews.sqlite3')
        self.items = [review(str(i), created_at=now_kst().isoformat()) for i in (1, 2)]
        db.save_reviews(self.items)
        for item in self.items:
            db.save_draft(item, plan())
        with patch.object(app, 'data_dir', return_value=folder):
            self.ui = app.App(auto_start=False)
        self.ui.next_sync = float('inf')
        self.ui.update()

    def tearDown(self):
        self.ui.close()
        self.temp.cleanup()

    def test_two_actions_stay_visible_at_minimum_window_size(self):
        self.ui.geometry('1000x680')
        self.ui.update()
        for button in (self.ui.approve_button, self.ui.regen_button):
            self.assertTrue(button.winfo_ismapped())
            self.assertGreater(button.winfo_height(), 25)
            bottom = button.winfo_rooty() - self.ui.winfo_rooty() + button.winfo_height()
            self.assertLessEqual(bottom, self.ui.winfo_height())
        self.assertGreater(self.ui.reply_text.widget.winfo_height(), 60)

    def test_edits_survive_background_refresh_and_review_switch(self):
        self.ui.reply_text.widget.delete('1.0', 'end')
        self.ui.reply_text.widget.insert('1.0', '제가 다듬은 답글입니다.')
        self.ui.update()
        self.ui.refresh()
        self.assertEqual(self.ui.reply_value(), '제가 다듬은 답글입니다.')
        self.ui.tree.selection_set('2')
        self.ui.update()
        self.ui.tree.selection_set('1')
        self.ui.update()
        self.assertEqual(self.ui.reply_value(), '제가 다듬은 답글입니다.')

    def test_regeneration_uses_text_currently_displayed_in_editor(self):
        self.ui.reply_text.widget.delete('1.0', 'end')
        self.ui.reply_text.widget.insert('1.0', '개선이 필요한 현재 답글입니다.')
        self.ui.update()
        self.ui.regen_button.invoke()
        self.assertEqual(self.ui.pending_regen, ('1', self.ui.drafts['1']['version'], '개선이 필요한 현재 답글입니다.'))
        self.assertEqual(str(self.ui.approve_button.cget('state')), 'disabled')

    def test_approve_button_posts_one_reply_and_moves_to_next_review(self):
        calls = []
        self.ui.browser = SimpleNamespace(read_one=lambda rid: next(r for r in self.items if r.id == rid),
            publish_one=lambda item, text: calls.append((item.id, text)) or replace(item, reply=text), close=lambda: None)
        self.ui.approve_button.invoke()
        self.ui.approve_button.invoke()  # Repeated click must not enqueue a second write.
        self.ui.tick()
        deadline = time.monotonic() + 3
        while self.ui.jobs['browser'] and time.monotonic() < deadline:
            self.ui.update()
            time.sleep(0.01)
        self.assertEqual(calls, [('1', plan()['reply'])])
        self.assertEqual(self.ui.selected_id, '2')
        self.assertEqual(self.ui.db.drafts()['1']['status'], 'published')
        self.assertEqual(self.ui.db.drafts()['2']['status'], 'ready')


if __name__ == '__main__':
    unittest.main()
