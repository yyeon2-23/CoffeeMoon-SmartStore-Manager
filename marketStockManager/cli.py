# -*- coding: utf-8 -*-
"""
스마트스토어 재고 관리 - 명령줄(CLI) 버전

GUI 없이 서버(VPS)에서도 돌릴 수 있습니다.
Tailscale exit node 뒤에서 실행하면 네이버가 보는 공인 IP를 고정할 수 있습니다.

사용 예:
  python cli.py myip                     # 현재 공인 IP 확인 (네이버에 등록할 IP)
  python cli.py list                     # 판매중 상품 목록 출력
  python cli.py zero                     # 판매중 전체 재고 0으로 (확인 후)
  python cli.py zero --yes               # 확인 없이 바로 실행
  python cli.py increase --amount 5      # 판매중 전체 재고 +5
  python cli.py zero --only 123,456      # 특정 채널상품번호만
  python cli.py open-zero --only 123,456 # 전시를 켜고 재고 0으로 (보이지만 구매 불가)

예약 작업:
  python cli.py schedule add --at "2026-11-23 21:59" --action open_zero --only 123,456
  python cli.py schedule list            # 예약 목록
  python cli.py schedule cancel 예약ID   # 대기 중인 예약 취소
  python cli.py schedule run-due         # 실행할 시각이 된 예약을 지금 실행
  python cli.py schedule run-due --wait 120   # 120초 안에 시각이 되는 예약이 있으면 기다렸다 실행
"""

import os
import sys
import json
import time
import argparse

from naver_api import NaverCommerceClient, NaverCommerceError
from pubip import get_public_ip

BASE_DIR = os.path.dirname(os.path.abspath(__file__))
CONFIG_PATH = os.path.join(BASE_DIR, "config.json")


def load_config():
    with open(CONFIG_PATH, "r", encoding="utf-8") as f:
        return json.load(f)


def build_client(cfg):
    return NaverCommerceClient(
        client_id=cfg["client_id"],
        client_secret=cfg["client_secret"],
        api_base=cfg.get("api_base", "https://api.commerce.naver.com/external"),
        request_delay_sec=cfg.get("request_delay_sec", 0.2),
        max_retries=cfg.get("max_retries", 4),
    )


def status_label(status_type):
    labels = {
        "SALE": "판매중",
        "OUTOFSTOCK": "품절",
    }
    return labels.get(status_type, status_type or "")


def cmd_myip(args, cfg):
    """현재 인터넷 요청이 나가는 공인 IP를 확인한다 (네이버에 등록할 IP)."""
    print("현재 공인 IP를 확인합니다...")
    ip = get_public_ip()
    if not ip:
        print("공인 IP 확인 실패 (인터넷 연결을 확인하세요).")
        return 1
    print(f"\n  공인 IP : {ip}")
    print("\n이 IP를 네이버 커머스 API 센터 [내 스토어 애플리케이션] -> [API 호출 IP] 에 등록하세요.")
    print("https://apicenter.commerce.naver.com/ko/basic/main")
    return 0


def cmd_list(args, cfg):
    client = build_client(cfg)
    print("인증 중...")
    client.test_connection()
    print("판매중/품절 상품 조회 중...")
    items = client.list_selling_products()
    print(f"\n판매중/품절 상품 {len(items)}개\n")
    print(f"{'채널상품번호':>14}  {'상태':>6}  {'재고':>6}  상품명")
    print("-" * 82)
    for it in items:
        name = it["name"]
        if len(name) > 40:
            name = name[:39] + "…"
        print(
            f"{it['channelProductNo']:>14}  "
            f"{status_label(it.get('statusType')):>6}  "
            f"{it['stockQuantity']:>6}  {name}"
        )
    return 0


def _select_targets(client, only):
    items = client.list_selling_products()
    if only:
        wanted = {s.strip() for s in only.split(",") if s.strip()}
        items = [it for it in items if str(it["channelProductNo"]) in wanted]
    return items


if __name__ == "__main__":
    sys.exit(main())
