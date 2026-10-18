"""Seller Center DOM observed on 2026-10-18. No private HTTP endpoints.

The grid is virtualized. Read records through the detail dialog and verify the
displayed ordinal. The standalone Tk app uses its own Playwright Chrome window;
Codex uses its connected Chrome tools with the same observed DOM fields.
"""
from __future__ import annotations

import json
import re
import time
from pathlib import Path
from urllib.parse import urlsplit

from .browser import BrowserAdapter
from .domain import Review, normalize, now_kst, month_start

DETAIL_JS = Path(__file__).with_name("seller_detail.js").read_text("utf-8")
DETAIL = '[role="dialog"].data-target-review-detail'


class SmartStoreAdapter(BrowserAdapter):
    def guard(self, require_mapping=True):
        from playwright.sync_api import TimeoutError

        self.open()
        if (urlsplit(self.page.url).hostname == 'sell.smartstore.naver.com' and '/review/' not in self.page.url
                and self.page.locator('#seller-lnb').get_by_text('커피문', exact=True).count() == 1):
            start, end = month_start(), now_kst()
            self.page.goto(f'https://sell.smartstore.naver.com/#/review/search?fromDate={start:%Y.%m.%d}&toDate={end:%Y.%m.%d}')
        super().guard(False)
        store = self.page.locator('#seller-lnb').get_by_text("커피문", exact=True)
        if store.count() == 0:
            try:
                store.wait_for(state="visible", timeout=15000)
            except TimeoutError:
                raise ValueError("커피문 스토어를 확인하지 못했습니다. 전용 Chrome의 로그인 상태와 리뷰 관리 화면을 확인하세요.") from None
        if store.count() != 1:
            raise ValueError("로그인된 커피문 스토어를 확인하지 못했습니다.")

    def calibrate_list(self):
        self.guard()
        self.mapping = {"adapter": "smartstore_detail_20261018", "observed_at": "2026-10-18",
                        "store_text": "커피문"}
        self.save_mapping()
        self.log("실제 상세창 연결을 사용합니다. 목록의 상품번호를 리뷰번호로 사용하지 않습니다.")

    def calibrate_photos(self):
        self.calibrate_list()

    def calibrate_next(self):
        self.calibrate_list()

    def calibrate_editor(self):
        self.guard()
        raw = self.read_detail_raw()
        self.log(f"리뷰 {raw['id']} 상세창과 답글 입력란을 확인했습니다. 등록하지 않았습니다.")

    def read_detail_raw(self):
        self.guard()
        dialog = self.page.locator(DETAIL)
        dialog.wait_for(state="visible")
        raw = dialog.evaluate(DETAIL_JS)
        if bool(raw["reply"].strip()) != bool(raw["can_modify"]):
            raise ValueError("기존 답글과 수정 버튼 상태가 일치하지 않습니다.")
        return raw

    @staticmethod
    def to_review(raw):
        return Review(**{key: raw[key] for key in ("id", "created_at", "rating", "product", "text", "reply", "images", "related_text")})

    def close_detail(self):
        dialog = self.page.locator(DETAIL)
        if dialog.count():
            dialog.get_by_role("button", name="닫기", exact=True).last.press("Enter")
            dialog.wait_for(state="hidden")

    def query_total(self):
        title = self.page.get_by_role("heading", name=re.compile("리뷰목록")).inner_text()
        match = re.search(r"총\s*([\d,]+)\s*개", title)
        if not match:
            raise ValueError("조회 총 건수를 확인할 수 없습니다.")
        return int(match[1].replace(",", ""))

    def set_period(self, start, end):
        self.guard()
        self.close_detail()
        if (end.date() - start.date()).days > 365:
            raise ValueError("판매자센터는 최대 1년씩 조회할 수 있습니다. 기간을 나눠 수집하세요.")
        self.page.get_by_role("button", name="초기화", exact=True).click()
        url = f"https://sell.smartstore.naver.com/#/review/search?fromDate={start:%Y.%m.%d}&toDate={end:%Y.%m.%d}"
        self.page.goto(url)
        self.page.reload(wait_until="domcontentloaded")
        dates = self.page.locator('input[title="날짜 입력"]')
        dates.first.wait_for(state="visible")
        if [dates.nth(i).input_value() for i in range(2)] != [f"{start:%Y.%m.%d}.", f"{end:%Y.%m.%d}."]:
            raise ValueError("조회 시작일·종료일이 요청한 기간과 다릅니다.")
        for field in ("hasComment", "bestReviewYn", "reviewMovement"):
            if self.page.locator(f'input[ng-model="vm.searchFormData.viewData.{field}"]').input_value():
                raise ValueError("답글·베스트리뷰·리뷰이동 필터를 선택안함으로 초기화하세요.")
        if self.page.get_by_role("textbox", name="검색어 입력", exact=True).input_value():
            raise ValueError("상세검색어가 남아 있습니다. 초기화 후 다시 조회하세요.")
        self.page.get_by_role("heading", name=re.compile("리뷰목록")).wait_for(state="visible")
        # The initial heading can briefly still show zero before async results.
        self.page.wait_for_timeout(2500)
        self.guard()

    def wait_detail(self, position=None, review_id=None):
        deadline = time.monotonic() + 20
        previous = None
        stable = 0
        while time.monotonic() < deadline:
            try:
                raw = self.read_detail_raw()
                correct = (position is None or raw["position"] == position) and (review_id is None or raw["id"] == review_id)
                if correct:
                    signature = json.dumps(raw, sort_keys=True, ensure_ascii=False)
                    stable = stable + 1 if signature == previous else 0
                    previous = signature
                    if stable >= 3:
                        return raw
            except (ValueError, RuntimeError):
                pass
            self.page.wait_for_timeout(250)
        raise ValueError("상세창의 리뷰번호·순번·답글 상태 전환을 확인하지 못했습니다.")

    def collect(self, consume, cancel, all_pages=False):
        self.guard()
        self.close_detail()
        total = self.query_total()
        if not total:
            return {"collected": 0, "expected_query_total": 0, "complete_query": True, "scope": "current_query_only"}
        self.page.locator('[col-id="reviewContent"] a').first.press("Enter")
        seen = set()
        expected_position = 1
        while not cancel.is_set():
            raw = self.wait_detail(f"{expected_position}/{total}")
            review = self.to_review(raw)
            if review.id in seen:
                raise ValueError("중복 리뷰번호 또는 반복 상세창을 감지했습니다.")
            consume([review])
            seen.add(review.id)
            self.log(f"조회 범위 수집 {len(seen)}/{total}건 · 리뷰 {review.id}")
            if expected_position == total:
                break
            if not raw["can_next"]:
                raise ValueError(f"{len(seen)}/{total}건에서 다음 리뷰가 없습니다. 전체 수집이 아닙니다.")
            self.page.locator(DETAIL).get_by_role("button", name="다음 리뷰", exact=True).press("Enter")
            expected_position += 1
        self.close_detail()
        return {"collected": len(seen), "expected_query_total": total, "complete_query": len(seen) == total,
                "cancelled": cancel.is_set(), "scope": "current_query_only"}

    def collect_visible(self):
        # Service compatibility: collecting a query is deliberately complete,
        # including off-screen virtualized rows.
        from threading import Event
        rows = []
        self.collect(rows.extend, Event(), True)
        return rows

    def open_by_id(self, review_id):
        self.guard()
        self.close_detail()
        if not str(review_id).isdigit():
            raise ValueError("네이버 리뷰번호 형식이 올바르지 않습니다.")
        kind = self.page.locator('input[ng-model="vm.searchFormData.viewData.searchKeywordType"]')
        if kind.input_value() != "IDS":
            group = kind.locator("..")
            group.locator('.selectize-input').click()
            group.locator('.option[data-value="IDS"]').click()
            if kind.input_value() != "IDS":
                raise ValueError("리뷰글번호 검색을 설정하지 못했습니다.")
        self.page.get_by_role("textbox", name="검색어 입력", exact=True).fill(str(review_id))
        self.page.get_by_role("button", name="검색", exact=True).press("Enter")
        link = self.page.locator(f'[col-id="reviewContent"] a[ng-click="vm.func.openReviewDetailModal({review_id}, true)"]')
        link.wait_for(state="visible")
        if link.count() != 1:
            raise ValueError("검색한 리뷰번호를 하나로 특정할 수 없습니다.")
        link.press("Enter")
        return self.wait_detail(review_id=str(review_id))

    def read_one(self, review_id):
        self.set_period(month_start(), now_kst())
        return self.to_review(self.open_by_id(review_id))

    def publish_one(self, expected, reply):
        current = self.open_by_id(expected.id)
        observed = self.to_review(current)
        if observed.fingerprint() != expected.fingerprint() or not observed.eligible():
            raise ValueError("등록 직전 원문 또는 미답변 상태가 변경되었습니다.")
        if not current["can_create"] or current["can_modify"] or current["reply"].strip():
            raise ValueError("새 답글 등록 상태가 아닙니다. 기존 답글은 덮어쓰지 않습니다.")
        dialog = self.page.locator(DETAIL)
        editor = dialog.locator("textarea")
        editor.fill(reply)
        before = dialog.evaluate(DETAIL_JS)
        if before['id'] != expected.id or before['text'] != expected.text or editor.input_value() != reply or before['can_modify']:
            raise ValueError("등록 직전 대상 또는 입력 내용이 변경되었습니다.")
        dialog.get_by_role("button", name="답글 등록", exact=True).press("Enter")
        # A submission is never retried. Any unrecognized confirmation or timeout
        # propagates to the service's durable 'uncertain' state.
        self.page.get_by_text("답글이 등록되었습니다.", exact=True).wait_for(state="visible")
        self.page.get_by_role("button", name="확인", exact=True).click()
        dialog.get_by_role("button", name="답글 수정", exact=True).wait_for(state="visible")
        if normalize(editor.input_value()) != normalize(reply):
            raise ValueError("등록 후 답글 내용이 다릅니다.")
        self.close_detail()
        self.page.reload(wait_until="domcontentloaded")
        verified = self.to_review(self.open_by_id(expected.id))
        if normalize(verified.reply) != normalize(reply):
            raise ValueError("새로고침 후 등록된 답글을 확인하지 못했습니다.")
        self.close_detail()
        return verified
