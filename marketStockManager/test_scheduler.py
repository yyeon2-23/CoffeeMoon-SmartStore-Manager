# -*- coding: utf-8 -*-
"""예약 작업과 '전시 켜고 재고 0' 동작 테스트 (네이버에 실제 요청을 보내지 않습니다).

실행:  python -m unittest test_scheduler
"""
import copy
import os
import tempfile
import unittest
from datetime import timedelta
from unittest.mock import patch

import scheduler
from naver_api import NaverCommerceClient, NaverCommerceError


class FakeClient(NaverCommerceClient):
    """네이버 대신 메모리 안의 상품을 조회/수정하는 가짜 클라이언트."""

    def __init__(self, products, reject_combined=False, fail_numbers=(), fail_first=0):
        super().__init__("id", "secret", "https://example.invalid", request_delay_sec=0)
        self.products = products
        self.reject_combined = reject_combined
        self.fail_numbers = {int(n) for n in fail_numbers}
        self.fail_first = fail_first
        self.history = []   # 수정이 반영될 때마다의 (번호, 전시, 재고)
        self.puts = 0

    def get_channel_product(self, no):
        no = int(no)
        if no in self.fail_numbers:
            raise NaverCommerceError(f"상품({no}) 조회 실패 (HTTP 500)")
        if self.fail_first > 0:
            self.fail_first -= 1
            raise NaverCommerceError("일시적인 오류 (HTTP 503)")
        return copy.deepcopy(self.products[no])

    def update_channel_product(self, no, payload):
        no = int(no)
        self.puts += 1
        origin = payload["originProduct"]
        channel = payload["smartstoreChannelProduct"]
        if origin.get("statusType") == "OUTOFSTOCK":
            raise NaverCommerceError("statusType OUTOFSTOCK 은 수정 요청에 쓸 수 없습니다 (HTTP 400)")
        old = self.products[no]
        display_changed = (channel["channelProductDisplayStatusType"]
                           != old["smartstoreChannelProduct"]["channelProductDisplayStatusType"])
        stock_changed = origin["stockQuantity"] != old["originProduct"]["stockQuantity"]
        if self.reject_combined and display_changed and stock_changed:
            raise NaverCommerceError("한 번에 바꿀 수 없습니다 (HTTP 400)")
        new = copy.deepcopy(payload)
        new["originProduct"]["statusType"] = "OUTOFSTOCK" if origin["stockQuantity"] == 0 else "SALE"
        self.products[no] = new
        self.history.append((no, channel["channelProductDisplayStatusType"], origin["stockQuantity"]))
        return True


def product(name, stock=5, display="SUSPENSION", status="SALE"):
    return {
        "originProduct": {"name": name, "statusType": status, "stockQuantity": stock, "detailAttribute": {}},
        "smartstoreChannelProduct": {"channelProductDisplayStatusType": display},
    }


class OpenAndZeroTests(unittest.TestCase):
    def test_hidden_product_becomes_visible_and_sold_out_in_one_request(self):
        client = FakeClient({1: product("리스")})
        res = client.open_and_zero(1)
        self.assertEqual((res["display"], res["stock"], res["status"], res["steps"]), ("ON", 0, "OUTOFSTOCK", 1))
        self.assertEqual((res["before_display"], res["before_stock"]), ("SUSPENSION", 5))
        self.assertEqual(client.puts, 1)

    def test_never_visible_with_stock_even_when_two_steps_are_needed(self):
        client = FakeClient({1: product("리스")}, reject_combined=True)
        res = client.open_and_zero(1)
        self.assertEqual((res["display"], res["stock"], res["steps"]), ("ON", 0, 2))
        self.assertEqual(client.history, [(1, "SUSPENSION", 0), (1, "ON", 0)])
        self.assertFalse(any(display == "ON" and stock > 0 for _, display, stock in client.history))

    def test_running_twice_gives_the_same_result(self):
        client = FakeClient({1: product("리스")})
        client.open_and_zero(1)
        res = client.open_and_zero(1)
        self.assertEqual((res["display"], res["stock"], res["status"]), ("ON", 0, "OUTOFSTOCK"))

    def test_option_product_sets_every_option_to_zero(self):
        item = product("옵션 상품", stock=7)
        item["originProduct"]["detailAttribute"] = {"optionInfo": {"optionCombinations": [
            {"stockQuantity": 3}, {"stockQuantity": 4}]}}
        client = FakeClient({1: item})
        res = client.open_and_zero(1)
        self.assertEqual((res["before_stock"], res["stock"]), (7, 0))
        combos = client.products[1]["originProduct"]["detailAttribute"]["optionInfo"]["optionCombinations"]
        self.assertEqual([c["stockQuantity"] for c in combos], [0, 0])


class SchedulerTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.path = os.path.join(self.temp.name, "schedule.json")
        patcher = patch.object(scheduler, "SCHEDULE_PATH", self.path)
        patcher.start()
        self.addCleanup(patcher.stop)
        sleeper = patch.object(scheduler.time, "sleep", lambda seconds: None)
        sleeper.start()
        self.addCleanup(sleeper.stop)
        self.addCleanup(self.temp.cleanup)
        self.logs = []
        self.targets = [{"no": 1, "name": "리스 A"}, {"no": 2, "name": "리스 B"}]

    def client(self, **kwargs):
        return FakeClient({1: product("리스 A"), 2: product("리스 B")}, **kwargs)

    def test_parse_time_reads_korean_local_time(self):
        value = scheduler.parse_time("2026-11-23 21:59")
        self.assertEqual(value.isoformat(), "2026-11-23T21:59:00+09:00")
        self.assertEqual(scheduler.parse_time("2026-11-23T12:59:00+00:00").isoformat(), "2026-11-23T21:59:00+09:00")
        with self.assertRaises(ValueError):
            scheduler.parse_time("오늘 밤")

    def test_job_waits_until_its_time_then_runs_once(self):
        run_at = scheduler.now_kst() + timedelta(minutes=5)
        job = scheduler.add_job(run_at, "open_zero", self.targets)
        client = self.client()
        self.assertEqual(scheduler.run_due(client, log=self.logs.append, delay=0), [])
        self.assertEqual(client.puts, 0)

        changed = scheduler.run_due(client, log=self.logs.append, delay=0, now=run_at + timedelta(seconds=1))
        self.assertEqual([j["status"] for j in changed], ["done"])
        self.assertEqual(client.puts, 2)
        saved = scheduler.load_jobs()[0]
        self.assertEqual((saved["id"], saved["status"], len(saved["results"])), (job["id"], "done", 2))
        self.assertTrue(all(p["smartstoreChannelProduct"]["channelProductDisplayStatusType"] == "ON"
                            and p["originProduct"]["stockQuantity"] == 0 for p in client.products.values()))

        self.assertEqual(scheduler.run_due(client, log=self.logs.append, delay=0,
                                           now=run_at + timedelta(minutes=2)), [])
        self.assertEqual(client.puts, 2)

    def test_job_is_skipped_when_too_late(self):
        run_at = scheduler.now_kst() - timedelta(minutes=scheduler.GRACE_MINUTES + 5)
        scheduler.add_job(run_at, "open_zero", self.targets)
        client = self.client()
        changed = scheduler.run_due(client, log=self.logs.append, delay=0)
        self.assertEqual([j["status"] for j in changed], ["missed"])
        self.assertEqual(client.puts, 0)

    def test_late_start_within_grace_still_runs(self):
        scheduler.add_job(scheduler.now_kst() - timedelta(minutes=10), "open_zero", self.targets)
        changed = scheduler.run_due(self.client(), log=self.logs.append, delay=0)
        self.assertEqual([j["status"] for j in changed], ["done"])

    def test_one_failing_product_does_not_stop_the_others(self):
        scheduler.add_job(scheduler.now_kst() - timedelta(seconds=5), "open_zero", self.targets)
        client = self.client(fail_numbers=[1])
        changed = scheduler.run_due(client, log=self.logs.append, delay=0)
        self.assertEqual(changed[0]["status"], "partial")
        self.assertEqual([r["ok"] for r in changed[0]["results"]], [False, True])
        self.assertEqual(client.products[2]["smartstoreChannelProduct"]["channelProductDisplayStatusType"], "ON")

    def test_temporary_error_is_retried(self):
        scheduler.add_job(scheduler.now_kst() - timedelta(seconds=5), "open_zero", self.targets)
        changed = scheduler.run_due(self.client(fail_first=1), log=self.logs.append, delay=0)
        self.assertEqual(changed[0]["status"], "done")

    def test_canceled_job_does_not_run(self):
        job = scheduler.add_job(scheduler.now_kst() - timedelta(seconds=5), "zero", self.targets)
        self.assertTrue(scheduler.cancel_job(job["id"]))
        self.assertFalse(scheduler.cancel_job(job["id"]))
        client = self.client()
        self.assertEqual(scheduler.run_due(client, log=self.logs.append, delay=0), [])
        self.assertEqual(client.puts, 0)

    def test_zero_and_increase_jobs(self):
        client = self.client()
        scheduler.add_job(scheduler.now_kst() - timedelta(seconds=9), "zero", self.targets)
        scheduler.add_job(scheduler.now_kst() - timedelta(seconds=5), "increase", self.targets, amount=3)
        changed = scheduler.run_due(client, log=self.logs.append, delay=0)
        self.assertEqual([j["status"] for j in changed], ["done", "done"])
        self.assertEqual([p["originProduct"]["stockQuantity"] for p in client.products.values()], [3, 3])
        # 재고만 바꾸는 작업은 전시 상태를 건드리지 않는다
        self.assertTrue(all(p["smartstoreChannelProduct"]["channelProductDisplayStatusType"] == "SUSPENSION"
                            for p in client.products.values()))

    def test_add_job_rejects_bad_input(self):
        with self.assertRaises(ValueError):
            scheduler.add_job(scheduler.now_kst(), "open_zero", [])
        with self.assertRaises(ValueError):
            scheduler.add_job(scheduler.now_kst(), "delete_everything", self.targets)
        with self.assertRaises(ValueError):
            scheduler.add_job(scheduler.now_kst(), "increase", self.targets, amount=0)


if __name__ == "__main__":
    unittest.main()
