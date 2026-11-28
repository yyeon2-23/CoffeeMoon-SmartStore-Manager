# -*- coding: utf-8 -*-
"""
예약 작업 (정해 둔 시각에 재고/전시 상태를 자동으로 바꾸기)

예약 내용은 이 폴더의 schedule.json 에 저장됩니다.
  - GUI(app.py)는 켜져 있는 동안 몇 초마다 예약을 확인해 시각이 되면 실행합니다.
  - CLI(cli.py schedule run-due)는 지금 실행할 예약이 있으면 실행합니다.
    (Windows 작업 스케줄러 같은 외부 예약 도구에서 부르는 용도)

예약 시각에 프로그램이 꺼져 있었다면, 다음에 켰을 때 예약 시각으로부터
GRACE_MINUTES 분 안이면 바로 실행하고, 그보다 늦었으면 실행하지 않고 '놓침'으로 표시합니다.
"""

import os
import json
import time
from datetime import datetime, timedelta, timezone

from naver_api import NaverCommerceError

BASE_DIR = os.path.dirname(os.path.abspath(__file__))
SCHEDULE_PATH = os.path.join(BASE_DIR, "schedule.json")

KST = timezone(timedelta(hours=9), "KST")
GRACE_MINUTES = 60          # 예약 시각에서 이만큼 지나면 실행하지 않는다
STALE_RUNNING_MINUTES = 10  # '실행 중'으로 이만큼 멈춰 있으면 다시 실행할 수 있다
ATTEMPTS_PER_PRODUCT = 3    # 상품 하나당 시도 횟수 (일시적인 오류 대비)
RETRY_GAP_SEC = 3

ACTIONS = {
    "open_zero": "전시 켜고 재고 0 (보이지만 구매 불가)",
    "zero": "재고 0으로",
    "increase": "재고 증가",
}

STATUS_LABELS = {
    "pending": "대기",
    "running": "실행 중",
    "done": "완료",
    "partial": "일부 실패",
    "failed": "실패",
    "missed": "놓침",
    "canceled": "취소",
}


def now_kst():
    return datetime.now(KST)


def parse_time(text):
    """'2026-11-23 21:59' 또는 ISO 형식 문자열을 한국 시간 datetime 으로 바꾼다."""
    text = str(text).strip().replace("T", " ")
    try:
        value = datetime.fromisoformat(text)
    except ValueError:
        raise ValueError("시각은 '2026-11-23 21:59' 형식으로 적어 주세요.")
    if value.tzinfo is None:
        value = value.replace(tzinfo=KST)
    return value.astimezone(KST)


def format_time(value):
    if isinstance(value, str):
        value = parse_time(value)
    return value.astimezone(KST).strftime("%Y-%m-%d %H:%M")


def action_label(job):
    label = ACTIONS.get(job.get("action"), job.get("action") or "")
    if job.get("action") == "increase":
        label = f"재고 +{job.get('amount', 0)} 증가"
    return label


def load_jobs(path=None):
    path = path or SCHEDULE_PATH
    if not os.path.exists(path):
        return []
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except (OSError, ValueError):
        return []
    return data.get("jobs", []) if isinstance(data, dict) else []


def save_jobs(jobs, path=None):
    path = path or SCHEDULE_PATH
    with open(path, "w", encoding="utf-8") as f:
        json.dump({"jobs": jobs}, f, ensure_ascii=False, indent=2)


def add_job(run_at, action, targets, amount=0, path=None):
    """예약을 추가한다. targets: [{"no": 채널상품번호, "name": 상품명}, ...]"""
    if action not in ACTIONS:
        raise ValueError(f"알 수 없는 작업입니다: {action}")
    if not targets:
        raise ValueError("대상 상품이 없습니다.")
    if action == "increase" and int(amount) <= 0:
        raise ValueError("증가 수량은 1 이상이어야 합니다.")
    run_at = parse_time(run_at) if isinstance(run_at, str) else run_at.astimezone(KST)
    jobs = load_jobs(path)
    base = run_at.strftime("%Y%m%d-%H%M")
    used = {j.get("id") for j in jobs}
    n = 1
    while f"{base}-{n}" in used:
        n += 1
    job = {
        "id": f"{base}-{n}",
        "run_at": run_at.isoformat(timespec="seconds"),
        "action": action,
        "amount": int(amount) if action == "increase" else 0,
        "targets": [{"no": int(t["no"]), "name": t.get("name", "")} for t in targets],
        "status": "pending",
        "created_at": now_kst().isoformat(timespec="seconds"),
        "started_at": None,
        "finished_at": None,
        "results": [],
    }
    jobs.append(job)
    save_jobs(jobs, path)
    return job


def cancel_job(job_id, path=None):
    """대기 중인 예약을 취소한다. 취소했으면 True."""
    jobs = load_jobs(path)
    for job in jobs:
        if job.get("id") == job_id and job.get("status") == "pending":
            job["status"] = "canceled"
            job["finished_at"] = now_kst().isoformat(timespec="seconds")
            save_jobs(jobs, path)
            return True
    return False


def _is_runnable(job, now):
    status = job.get("status")
    if status == "pending":
        return True
    if status == "running" and job.get("started_at"):
        return now - parse_time(job["started_at"]) > timedelta(minutes=STALE_RUNNING_MINUTES)
    return False


def next_pending(path=None, now=None):
    """아직 실행 전인 예약 중 가장 빠른 것 (없으면 None)."""
    now = now or now_kst()
    waiting = [j for j in load_jobs(path) if _is_runnable(j, now)]
    return min(waiting, key=lambda j: parse_time(j["run_at"])) if waiting else None


def has_due(path=None, now=None):
    now = now or now_kst()
    return any(_is_runnable(j, now) and parse_time(j["run_at"]) <= now for j in load_jobs(path))


def _run_target(client, job, target):
    action = job.get("action")
    no = target["no"]
    if action == "open_zero":
        res = client.open_and_zero(no)
        status = "품절" if res["status"] == "OUTOFSTOCK" else res["status"]
        how = "" if res["steps"] == 1 else " (두 단계로 처리)"
        return (f"전시 {res['before_display']} → {res['display']}, "
                f"재고 {res['before_stock']} → {res['stock']}, 상태 {status}{how}"), res["stock"]
    if action == "zero":
        res = client.change_stock(no, mode="zero", amount=0)
        return f"재고 {res['before']} → {res['after']}", res["after"]
    if action == "increase":
        res = client.change_stock(no, mode="increase", amount=int(job.get("amount", 0)))
        return f"재고 {res['before']} → {res['after']}", res["after"]
    raise NaverCommerceError(f"알 수 없는 작업입니다: {action}")


def run_job(client, job, log=print, delay=0.2):
    """예약 하나를 실행하고 job 에 결과를 적는다 (저장은 호출한 쪽에서)."""
    targets = job.get("targets", [])
    total = len(targets)
    log(f"===== 예약 실행: {action_label(job)} (대상 {total}개, 예약 시각 {format_time(job['run_at'])}) =====")
    results = []
    for idx, target in enumerate(targets, start=1):
        name = target.get("name") or str(target["no"])
        message, ok, stock = "", False, None
        for attempt in range(1, ATTEMPTS_PER_PRODUCT + 1):
            try:
                message, stock = _run_target(client, job, target)
                ok = True
                break
            except Exception as e:  # 네트워크 오류 등도 다음 시도로 넘긴다
                message = str(e)
                if attempt < ATTEMPTS_PER_PRODUCT:
                    log(f"[{idx}/{total}] 다시 시도 {name} ({attempt}/{ATTEMPTS_PER_PRODUCT}) : {message}")
                    time.sleep(RETRY_GAP_SEC)
        log(f"[{idx}/{total}] {'성공' if ok else '실패'} {name} : {message}")
        results.append({"no": target["no"], "name": target.get("name", ""), "ok": ok,
                        "message": message, "stock": stock})
        if delay:
            time.sleep(delay)
    ok_count = sum(1 for r in results if r["ok"])
    job["results"] = results
    job["finished_at"] = now_kst().isoformat(timespec="seconds")
    job["status"] = "done" if ok_count == total else ("failed" if ok_count == 0 else "partial")
    log(f"===== 예약 완료: 성공 {ok_count}개 / 실패 {total - ok_count}개 (총 {total}개) =====")
    return job


def run_due(client, log=print, delay=0.2, path=None, now=None):
    """
    실행할 시각이 된 예약을 모두 실행한다.
    client 는 NaverCommerceClient 이거나, 그것을 만들어 돌려주는 함수여도 된다.
    반환: 이번에 상태가 바뀐 예약 목록
    """
    changed = []
    while True:
        current = now or now_kst()
        jobs = load_jobs(path)
        due = [j for j in jobs if _is_runnable(j, current) and parse_time(j["run_at"]) <= current]
        if not due:
            break
        job = min(due, key=lambda j: parse_time(j["run_at"]))
        late = current - parse_time(job["run_at"])
        if late > timedelta(minutes=GRACE_MINUTES):
            job["status"] = "missed"
            job["finished_at"] = current.isoformat(timespec="seconds")
            save_jobs(jobs, path)
            log(f"예약 {format_time(job['run_at'])} ({action_label(job)})은 "
                f"{GRACE_MINUTES}분 넘게 지나 실행하지 않았습니다.")
            changed.append(job)
            continue
        job["status"] = "running"
        job["started_at"] = current.isoformat(timespec="seconds")
        save_jobs(jobs, path)
        try:
            actual_client = client() if callable(client) else client
            run_job(actual_client, job, log=log, delay=delay)
        except Exception as e:
            job["status"] = "failed"
            job["finished_at"] = now_kst().isoformat(timespec="seconds")
            job["results"] = [{"no": None, "name": "", "ok": False, "message": str(e)}]
            log(f"[실패] 예약 실행 중 오류: {e}")
        # 실행하는 동안 다른 예약이 추가됐을 수 있으니 파일을 다시 읽어 이 예약만 갱신한다
        latest = load_jobs(path)
        for i, other in enumerate(latest):
            if other.get("id") == job["id"]:
                latest[i] = job
                break
        else:
            latest.append(job)
        save_jobs(latest, path)
        changed.append(job)
        if now is not None:
            now = None  # 테스트용 고정 시각은 첫 판단에만 쓴다
    return changed
