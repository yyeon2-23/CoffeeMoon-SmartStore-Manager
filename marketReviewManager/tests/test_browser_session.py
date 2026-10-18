"""Session recovery must keep authentication and store identity boundaries."""
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from playwright.sync_api import Error

from review_manager.browser import BrowserAdapter
from review_manager.smartstore import SmartStoreAdapter


class BrowserSessionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.adapter = BrowserAdapter(Path(self.temp.name))

    def test_expired_login_cannot_proceed_after_automatic_reconnect(self):
        def open_login():
            self.adapter.page = Mock(url="https://nid.naver.com/nidlogin.login")
            self.adapter.page.is_closed.return_value = False

        with patch.object(self.adapter, "open", side_effect=open_login) as connect:
            with self.assertRaisesRegex(ValueError, "직접 로그인"):
                self.adapter.guard(False)
            connect.assert_called_once()

    def test_existing_review_page_keeps_current_query(self):
        self.adapter.page = Mock(url="https://sell.smartstore.naver.com/#/review/search?existing=query")
        self.adapter.page.is_closed.return_value = False
        with patch.object(self.adapter, "open") as connect:
            self.adapter.guard(False)
            connect.assert_not_called()
            self.adapter.page.goto.assert_not_called()

    def test_reused_session_must_still_match_store(self):
        adapter = SmartStoreAdapter(Path(self.temp.name))
        adapter.page = Mock(url="https://sell.smartstore.naver.com/#/review/search")
        adapter.page.is_closed.return_value = False
        adapter.page.locator.return_value.get_by_text.return_value.count.return_value = 2
        with self.assertRaisesRegex(ValueError, "스토어"):
            adapter.guard()

    def test_launch_failure_leaves_no_broken_connection_and_hides_browser_details(self):
        manager = Mock()
        manager.start.return_value.chromium.launch_persistent_context.side_effect = Error("sensitive browser details")
        with patch("playwright.sync_api.sync_playwright", return_value=manager):
            with self.assertRaises(ValueError) as caught:
                self.adapter.open()
        self.assertNotIn("sensitive", str(caught.exception))
        self.assertIsNone(self.adapter.pw)
        self.assertIsNone(self.adapter.page)
        manager.start.return_value.stop.assert_called_once()


if __name__ == "__main__":
    unittest.main()
