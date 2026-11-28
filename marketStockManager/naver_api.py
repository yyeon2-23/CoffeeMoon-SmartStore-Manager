# -*- coding: utf-8 -*-
"""
네이버 커머스(스마트스토어) API 클라이언트

기능:
  - OAuth2 액세스 토큰 발급 (bcrypt 전자서명)
  - 판매중(SALE) / 품절(OUTOFSTOCK) 채널상품 목록 조회 (전체 페이지)
  - 채널상품 상세 조회
  - 채널상품 재고 수정 (전체 조회 -> 재고 필드만 변경 -> 통째로 PUT)
  - 전시 켜기 + 재고 0 (보이지만 구매 불가, 예약 작업용)

주의:
  네이버는 "재고만 수정"하는 전용 API가 없습니다.
  그래서 상품 하나당 [상세 조회 1회 + 수정 1회] API 호출이 발생합니다.
"""

import time
import base64
import json

import bcrypt
import requests


class NaverCommerceError(Exception):
    """API 호출 실패 시 발생하는 예외"""
    pass


class NaverCommerceClient:
    ACTIVE_PRODUCT_STATUS_TYPES = ("SALE", "OUTOFSTOCK")

    def __init__(self, client_id, client_secret, api_base, request_delay_sec=0.2, max_retries=4):
        self.client_id = client_id
        self.client_secret = client_secret
        self.api_base = api_base.rstrip("/")
        self.request_delay_sec = float(request_delay_sec)
        self.max_retries = int(max_retries)

        self._access_token = None
        self._token_expire_at = 0.0  # epoch seconds

        self.session = requests.Session()

    # ------------------------------------------------------------------ #
    # 인증
    # ------------------------------------------------------------------ #
    def _generate_signature(self, timestamp_ms):
        """
        client_id 와 timestamp 를 '_' 로 연결한 문자열을
        client_secret 을 salt 로 사용해 bcrypt 해싱한 뒤 base64 인코딩한다.
        """
        password = f"{self.client_id}_{timestamp_ms}"
        hashed = bcrypt.hashpw(
            password.encode("utf-8"),
            self.client_secret.encode("utf-8"),
        )
        return base64.b64encode(hashed).decode("utf-8")

    def _issue_token(self):
        timestamp_ms = int(time.time() * 1000)
        signature = self._generate_signature(timestamp_ms)

        url = f"{self.api_base}/v1/oauth2/token"
        data = {
            "client_id": self.client_id,
            "timestamp": timestamp_ms,
            "client_secret_sign": signature,
            "grant_type": "client_credentials",
            "type": "SELF",
        }

        resp = self.session.post(url, data=data, timeout=30)
        if resp.status_code != 200:
            raise NaverCommerceError(
                f"토큰 발급 실패 (HTTP {resp.status_code}): {resp.text}"
            )

        body = resp.json()
        token = body.get("access_token")
        expires_in = int(body.get("expires_in", 3600))
        if not token:
            raise NaverCommerceError(f"토큰 응답에 access_token 이 없습니다: {body}")

        self._access_token = token
        # 만료 60초 전에 갱신하도록 여유를 둔다
        self._token_expire_at = time.time() + expires_in - 60
        return token

    def _get_token(self):
        if self._access_token is None or time.time() >= self._token_expire_at:
            return self._issue_token()
        return self._access_token

    def _auth_headers(self):
        return {
            "Authorization": f"Bearer {self._get_token()}",
            "Content-Type": "application/json",
        }

    def _request_with_retry(self, method, url, **kwargs):
        for attempt in range(self.max_retries + 1):
            resp = self.session.request(method, url, timeout=30, **kwargs)
            if resp.status_code != 429 or attempt >= self.max_retries:
                return resp

            retry_after = resp.headers.get("Retry-After")
            try:
                delay = float(retry_after) if retry_after else None
            except (TypeError, ValueError):
                delay = None
            if delay is None:
                delay = max(1.0, self.request_delay_sec) * (2 ** attempt)
            time.sleep(delay)

        return resp

    def test_connection(self):
        """인증이 정상 동작하는지 확인 (토큰 발급 시도)."""
        self._issue_token()
        return True

    # ------------------------------------------------------------------ #
    # 상품 조회
    # ------------------------------------------------------------------ #
    def list_selling_products(self, page_size=100, progress_cb=None, status_types=None):
        """
        판매중(SALE) 및 품절(OUTOFSTOCK) 상태의 채널상품 목록을 전체 페이지에 걸쳐 조회한다.

        반환: [
            {
                "channelProductNo": int,
                "name": str,
                "statusType": str,
                "stockQuantity": int,
            }, ...
        ]
        """
        url = f"{self.api_base}/v1/products/search"
        results = []
        page = 1
        statuses = tuple(status_types or self.ACTIVE_PRODUCT_STATUS_TYPES)
        status_set = set(statuses)

        while True:
            payload = {
                "productStatusTypes": list(statuses),
                "page": page,
                "size": page_size,
            }
            resp = self._request_with_retry(
                "POST", url, headers=self._auth_headers(), data=json.dumps(payload)
            )
            if resp.status_code != 200:
                raise NaverCommerceError(
                    f"상품 목록 조회 실패 (HTTP {resp.status_code}): {resp.text}"
                )

            body = resp.json()
            contents = body.get("contents", []) or []

            for item in contents:
                for ch in item.get("channelProducts", []) or []:
                    if ch.get("statusType") not in status_set:
                        continue
                    results.append({
                        "channelProductNo": ch.get("channelProductNo"),
                        "name": ch.get("name", ""),
                        "statusType": ch.get("statusType"),
                        "stockQuantity": ch.get("stockQuantity", 0),
                    })

            total_pages = body.get("totalPages")
            if progress_cb:
                progress_cb(page, total_pages, len(results))

            if not contents:
                break
            if total_pages is not None and page >= total_pages:
                break
            page += 1
            if self.request_delay_sec:
                time.sleep(self.request_delay_sec)

        return results

    def get_channel_product(self, channel_product_no):
        """채널상품 상세(수정에 필요한 전체 payload) 조회."""
        url = f"{self.api_base}/v2/products/channel-products/{channel_product_no}"
        resp = self._request_with_retry("GET", url, headers=self._auth_headers())
        if resp.status_code != 200:
            raise NaverCommerceError(
                f"상품({channel_product_no}) 조회 실패 (HTTP {resp.status_code}): {resp.text}"
            )
        return resp.json()

    def update_channel_product(self, channel_product_no, payload):
        """채널상품 수정 (전체 payload 를 통째로 PUT)."""
        url = f"{self.api_base}/v2/products/channel-products/{channel_product_no}"
        resp = self._request_with_retry(
            "PUT", url, headers=self._auth_headers(), data=json.dumps(payload)
        )
        if resp.status_code not in (200, 204):
            raise NaverCommerceError(
                f"상품({channel_product_no}) 수정 실패 (HTTP {resp.status_code}): {resp.text}"
            )
        return True

    # ------------------------------------------------------------------ #
    # 재고 변경 로직
    # ------------------------------------------------------------------ #
    @staticmethod
    def _apply_stock_change(origin_product, mode, amount):
        """
        origin_product 딕셔너리의 재고 값을 mode 에 따라 변경한다 (in-place).

        mode == "zero"     : 재고를 0 으로
        mode == "increase" : 재고를 amount 만큼 증가

        옵션(조합형) 상품이면 각 옵션 조합의 재고에 동일하게 적용하고,
        상품 전체 재고는 옵션 재고의 합으로 다시 계산한다.

        반환: (이전_총재고, 이후_총재고)
        """
        detail = origin_product.get("detailAttribute") or {}
        option_info = detail.get("optionInfo") or {}
        combinations = option_info.get("optionCombinations")

        def new_value(current):
            current = current or 0
            if mode == "zero":
                return 0
            # increase: 음수 방지
            return max(0, current + amount)

        if combinations:
            before = 0
            after = 0
            for comb in combinations:
                cur = comb.get("stockQuantity", 0) or 0
                nv = new_value(cur)
                before += cur
                after += nv
                comb["stockQuantity"] = nv
            # 조합형 옵션 상품의 전체 재고는 옵션 재고 합으로 결정된다
            origin_product["stockQuantity"] = after
            return before, after
        else:
            before = origin_product.get("stockQuantity", 0) or 0
            after = new_value(before)
            origin_product["stockQuantity"] = after
            return before, after

    @staticmethod
    def _prepare_origin_status_for_stock_update(origin_product):
        """
        품절(OUTOFSTOCK)은 조회 응답에는 내려오지만 상품 수정 요청의
        originProduct.statusType enum 으로는 거절된다. 재고 0이면 네이버가
        품절로 처리하므로 수정 요청에는 SALE 로 정규화한다.
        """
        if origin_product.get("statusType") == "OUTOFSTOCK":
            origin_product["statusType"] = "SALE"

    def change_stock(self, channel_product_no, mode, amount=0):
        """
        단일 상품의 재고를 변경한다.
        내부적으로 [상세 조회 -> 재고 수정 -> PUT] 순서로 진행.

        반환: {"before": int, "after": int, "name": str, "has_option": bool}
        """
        product = self.get_channel_product(channel_product_no)

        origin = product.get("originProduct")
        if origin is None:
            raise NaverCommerceError(
                f"상품({channel_product_no}) 응답에 originProduct 가 없습니다."
            )

        detail = origin.get("detailAttribute") or {}
        option_info = detail.get("optionInfo") or {}
        has_option = bool(option_info.get("optionCombinations"))

        before, after = self._apply_stock_change(origin, mode, amount)
        self._prepare_origin_status_for_stock_update(origin)

        self.update_channel_product(channel_product_no, product)

        return {
            "before": before,
            "after": after,
            "name": origin.get("name", ""),
            "has_option": has_option,
        }

    # ------------------------------------------------------------------ #
    # 전시 켜기 + 재고 0 (예약 작업용)
    # ------------------------------------------------------------------ #
    @staticmethod
    def _total_stock(origin_product):
        detail = origin_product.get("detailAttribute") or {}
        combinations = (detail.get("optionInfo") or {}).get("optionCombinations")
        if combinations:
            return sum((c.get("stockQuantity", 0) or 0) for c in combinations)
        return origin_product.get("stockQuantity", 0) or 0

    @staticmethod
    def _display_status(product):
        return (product.get("smartstoreChannelProduct") or {}).get("channelProductDisplayStatusType")

    def open_and_zero(self, channel_product_no):
        """
        전시를 켜고(ON) 재고를 0 으로 만든다.
        -> 고객에게 상품은 보이지만 품절로 표시되어 구매할 수 없다.

        전시 ON 과 재고 0 을 '한 번의 수정 요청'에 함께 담아, 구매 가능한 순간이
        생기지 않게 한다. 한 번에 실패하면 [재고 0 먼저 -> 전시 ON] 두 단계로
        다시 시도한다(이 순서라면 중간에 멈춰도 구매 가능한 상태가 되지 않는다).
        마지막에 상품을 다시 조회해 실제로 반영됐는지 확인한다.

        반환: {"name", "before_stock", "before_display", "display", "status", "stock", "steps"}
        """
        def prepared(product, zero, display_on):
            origin = product.get("originProduct")
            if origin is None:
                raise NaverCommerceError(
                    f"상품({channel_product_no}) 응답에 originProduct 가 없습니다."
                )
            if zero:
                self._apply_stock_change(origin, "zero", 0)
            # 판매중지(SUSPENSION)·품절(OUTOFSTOCK)은 수정 요청에 SALE 로 보낸다.
            # 재고가 0 이면 네이버가 품절로 처리한다.
            if origin.get("statusType") in ("OUTOFSTOCK", "SUSPENSION"):
                origin["statusType"] = "SALE"
            if display_on:
                channel = product.get("smartstoreChannelProduct") or {}
                channel["channelProductDisplayStatusType"] = "ON"
                product["smartstoreChannelProduct"] = channel
            return product

        product = self.get_channel_product(channel_product_no)
        origin = product.get("originProduct") or {}
        name = origin.get("name", "")
        before_stock = self._total_stock(origin)
        before_display = self._display_status(product)

        steps = 1
        try:
            self.update_channel_product(
                channel_product_no, prepared(product, zero=True, display_on=True)
            )
        except NaverCommerceError as first_error:
            steps = 2
            try:
                self.update_channel_product(
                    channel_product_no,
                    prepared(self.get_channel_product(channel_product_no), zero=True, display_on=False),
                )
                if self.request_delay_sec:
                    time.sleep(self.request_delay_sec)
                self.update_channel_product(
                    channel_product_no,
                    prepared(self.get_channel_product(channel_product_no), zero=True, display_on=True),
                )
            except NaverCommerceError as second_error:
                raise NaverCommerceError(
                    f"{second_error} (한 번에 처리했을 때의 오류: {first_error})"
                )

        if self.request_delay_sec:
            time.sleep(self.request_delay_sec)
        after = self.get_channel_product(channel_product_no)
        after_origin = after.get("originProduct") or {}
        display = self._display_status(after)
        stock = self._total_stock(after_origin)
        if display != "ON" or stock != 0:
            raise NaverCommerceError(
                f"상품({channel_product_no}) 반영 확인 실패: 전시={display}, 재고={stock}"
            )
        return {
            "name": name,
            "before_stock": before_stock,
            "before_display": before_display,
            "display": display,
            "status": after_origin.get("statusType"),
            "stock": stock,
            "steps": steps,
        }
