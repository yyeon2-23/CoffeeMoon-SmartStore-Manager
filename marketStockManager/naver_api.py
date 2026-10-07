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

    # ------------------------------------------------------------------ #
    # 재고 변경 로직
    # ------------------------------------------------------------------ #

    # ------------------------------------------------------------------ #
    # 전시 켜기 + 재고 0 (예약 작업용)
    # ------------------------------------------------------------------ #
