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
import scheduler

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


def _confirm(prompt):
    try:
        ans = input(f"{prompt} [y/N]: ").strip().lower()
    except EOFError:
        return False
    return ans in ("y", "yes")


def _run_change(client, cfg, items, mode, amount):
    total = len(items)
    label = "0으로 설정" if mode == "zero" else f"+{amount} 증가"
    print(f"\n===== 재고 {label} 시작 (대상 {total}개) =====")
    delay = cfg.get("request_delay_sec", 0.2)
    ok = fail = 0
    for idx, p in enumerate(items, start=1):
        no = p["channelProductNo"]
        name = p.get("name", "")
        try:
            res = client.change_stock(no, mode=mode, amount=amount)
            ok += 1
            opt = " (옵션)" if res["has_option"] else ""
            print(f"[{idx}/{total}] 성공 {name}{opt} : {res['before']} → {res['after']}")
        except NaverCommerceError as e:
            fail += 1
            print(f"[{idx}/{total}] 실패 {name} ({no}) : {e}")
        except Exception as e:
            fail += 1
            print(f"[{idx}/{total}] 예외 {name} ({no}) : {e}")
        if delay:
            time.sleep(delay)
    print(f"\n===== 완료: 성공 {ok}개 / 실패 {fail}개 (총 {total}개) =====")
    return 0 if fail == 0 else 2


def cmd_zero(args, cfg):
    client = build_client(cfg)
    print("인증 중...")
    client.test_connection()
    items = _select_targets(client, args.only)
    if not items:
        print("대상 상품이 없습니다.")
        return 1
    if not args.yes and not _confirm(
        f"판매중/품절 상품 {len(items)}개의 재고를 모두 0으로 바꿉니다. 진행할까요?"
    ):
        print("취소했습니다.")
        return 1
    return _run_change(client, cfg, items, mode="zero", amount=0)


def cmd_increase(args, cfg):
    if args.amount <= 0:
        print("증가 수량(--amount)은 1 이상이어야 합니다.")
        return 1
    client = build_client(cfg)
    print("인증 중...")
    client.test_connection()
    items = _select_targets(client, args.only)
    if not items:
        print("대상 상품이 없습니다.")
        return 1
    if not args.yes and not _confirm(
        f"판매중/품절 상품 {len(items)}개의 재고를 각각 +{args.amount} 증가시킵니다. 진행할까요?"
    ):
        print("취소했습니다.")
        return 1
    return _run_change(client, cfg, items, mode="increase", amount=args.amount)


def cmd_open_zero(args, cfg):
    """전시를 켜고 재고를 0으로 (보이지만 구매 불가). --only 로 지정한 상품만 처리한다."""
    if not args.only:
        print("대상 상품을 --only 로 지정해 주세요. (예: --only 123,456)")
        return 1
    client = build_client(cfg)
    print("인증 중...")
    client.test_connection()
    numbers = [s.strip() for s in args.only.split(",") if s.strip()]
    if not args.yes and not _confirm(
        f"상품 {len(numbers)}개의 전시를 켜고 재고를 0으로 바꿉니다. 진행할까요?"
    ):
        print("취소했습니다.")
        return 1
    delay = cfg.get("request_delay_sec", 0.2)
    ok = fail = 0
    for idx, no in enumerate(numbers, start=1):
        try:
            res = client.open_and_zero(no)
            ok += 1
            print(f"[{idx}/{len(numbers)}] 성공 {res['name']} : 전시 {res['before_display']} → {res['display']}, "
                  f"재고 {res['before_stock']} → {res['stock']}, 상태 {status_label(res['status'])}")
        except NaverCommerceError as e:
            fail += 1
            print(f"[{idx}/{len(numbers)}] 실패 ({no}) : {e}")
        if delay:
            time.sleep(delay)
    print(f"\n===== 완료: 성공 {ok}개 / 실패 {fail}개 (총 {len(numbers)}개) =====")
    return 0 if fail == 0 else 2


def _print_jobs(jobs):
    if not jobs:
        print("예약이 없습니다.")
        return
    for job in jobs:
        status = scheduler.STATUS_LABELS.get(job.get("status"), job.get("status"))
        print(f"[{job['id']}] {scheduler.format_time(job['run_at'])}  {scheduler.action_label(job)}  "
              f"대상 {len(job.get('targets', []))}개  상태: {status}")
        for target in job.get("targets", []):
            print(f"      - {target['no']}  {target.get('name', '')}")
        for result in job.get("results", []):
            mark = "성공" if result.get("ok") else "실패"
            print(f"      > {mark} {result.get('name') or result.get('no') or ''} : {result.get('message', '')}")


def cmd_schedule(args, cfg):
    sub = args.schedule_command
    if sub == "list":
        _print_jobs(scheduler.load_jobs())
        return 0

    if sub == "add":
        if not args.only:
            print("대상 상품을 --only 로 지정해 주세요. (예: --only 123,456)")
            return 1
        try:
            run_at = scheduler.parse_time(args.at)
        except ValueError as e:
            print(e)
            return 1
        wanted = [s.strip() for s in args.only.split(",") if s.strip()]
        client = build_client(cfg)
        print("인증 중... 상품 이름을 확인합니다.")
        targets = []
        for no in wanted:
            product = client.get_channel_product(no)
            targets.append({"no": int(no), "name": (product.get("originProduct") or {}).get("name", "")})
        try:
            job = scheduler.add_job(run_at, args.action, targets, amount=args.amount)
        except ValueError as e:
            print(e)
            return 1
        print("예약을 추가했습니다.")
        _print_jobs([job])
        if run_at <= scheduler.now_kst():
            print("※ 예약 시각이 이미 지났습니다. 다음 확인 때 바로 실행됩니다.")
        return 0

    if sub == "cancel":
        if scheduler.cancel_job(args.job_id):
            print(f"예약 {args.job_id} 을(를) 취소했습니다.")
            return 0
        print(f"대기 중인 예약 {args.job_id} 을(를) 찾지 못했습니다.")
        return 1

    if sub == "run-due":
        deadline = time.time() + max(0, args.wait)
        while not scheduler.has_due():
            upcoming = scheduler.next_pending()
            if upcoming is None:
                print("실행할 예약이 없습니다.")
                return 0
            remaining = (scheduler.parse_time(upcoming["run_at"]) - scheduler.now_kst()).total_seconds()
            if time.time() + remaining > deadline:
                print(f"아직 시각이 되지 않았습니다. 다음 예약: {scheduler.format_time(upcoming['run_at'])} "
                      f"({scheduler.action_label(upcoming)})")
                return 0
            time.sleep(min(max(remaining, 0.2), 5))
        changed = scheduler.run_due(lambda: build_client(cfg), delay=cfg.get("request_delay_sec", 0.2))
        return 0 if all(job.get("status") in ("done", "missed") for job in changed) else 2

    return 1


def build_parser(cfg):
    p = argparse.ArgumentParser(description="스마트스토어 재고 관리 (CLI)")
    sub = p.add_subparsers(dest="command", required=True)

    sub.add_parser("myip", help="현재 공인 IP 확인 (네이버에 등록할 IP)")
    sub.add_parser("list", help="판매중 상품 목록 출력")

    default_amount = int(cfg.get("increase_amount", 5))

    pz = sub.add_parser("zero", help="판매중 재고를 0으로")
    pz.add_argument("--only", help="특정 채널상품번호만 (쉼표로 구분)")
    pz.add_argument("--yes", action="store_true", help="확인 없이 실행")

    pi = sub.add_parser("increase", help="판매중 재고를 일괄 증가")
    pi.add_argument("--amount", type=int, default=default_amount, help=f"증가 수량 (기본 {default_amount})")
    pi.add_argument("--only", help="특정 채널상품번호만 (쉼표로 구분)")
    pi.add_argument("--yes", action="store_true", help="확인 없이 실행")

    po = sub.add_parser("open-zero", help="전시를 켜고 재고를 0으로 (보이지만 구매 불가)")
    po.add_argument("--only", help="대상 채널상품번호 (쉼표로 구분, 필수)")
    po.add_argument("--yes", action="store_true", help="확인 없이 실행")

    ps = sub.add_parser("schedule", help="예약 작업 (추가/목록/취소/실행)")
    ssub = ps.add_subparsers(dest="schedule_command", required=True)
    ssub.add_parser("list", help="예약 목록")
    pa = ssub.add_parser("add", help="예약 추가")
    pa.add_argument("--at", required=True, help='실행 시각 (한국 시간, 예: "2026-11-23 21:59")')
    pa.add_argument("--action", required=True, choices=sorted(scheduler.ACTIONS),
                    help="open_zero=전시 켜고 재고 0, zero=재고 0, increase=재고 증가")
    pa.add_argument("--only", help="대상 채널상품번호 (쉼표로 구분, 필수)")
    pa.add_argument("--amount", type=int, default=default_amount, help="increase 일 때 증가 수량")
    pc = ssub.add_parser("cancel", help="대기 중인 예약 취소")
    pc.add_argument("job_id", help="예약 ID (schedule list 에 표시)")
    pr = ssub.add_parser("run-due", help="실행할 시각이 된 예약을 지금 실행")
    pr.add_argument("--wait", type=int, default=0, help="이 시간(초) 안에 시각이 되는 예약이 있으면 기다렸다 실행")

    return p


def main():
    cfg = load_config()
    parser = build_parser(cfg)
    args = parser.parse_args()

    handlers = {
        "myip": cmd_myip,
        "list": cmd_list,
        "zero": cmd_zero,
        "increase": cmd_increase,
        "open-zero": cmd_open_zero,
        "schedule": cmd_schedule,
    }
    try:
        return handlers[args.command](args, cfg)
    except NaverCommerceError as e:
        print(f"\n[API 오류] {e}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
