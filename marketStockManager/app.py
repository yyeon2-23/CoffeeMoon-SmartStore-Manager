# -*- coding: utf-8 -*-
"""
스마트스토어 재고 관리 프로그램 (데스크톱 GUI)

버튼 하나로:
  - 판매중인 상품 전체(또는 선택 상품)의 재고를 0 으로
  - 재고를 지정한 수량만큼 일괄 증가
  - 예약 작업: 정해 둔 시각에 자동으로 실행 (전시 켜고 재고 0 / 재고 0 / 재고 증가)

사용법:
  1) config.json 에 client_id / client_secret 이 들어있어야 합니다.
  2) run.bat 을 더블클릭하거나  python app.py  로 실행합니다.
"""

import os
import json
import queue
import threading
import time
import webbrowser

import tkinter as tk
from tkinter import ttk, messagebox

from naver_api import NaverCommerceClient, NaverCommerceError
from pubip import get_public_ip
import scheduler

NAVER_APICENTER_URL = "https://apicenter.commerce.naver.com/ko/basic/main"

BASE_DIR = os.path.dirname(os.path.abspath(__file__))
CONFIG_PATH = os.path.join(BASE_DIR, "config.json")


def load_config():
    with open(CONFIG_PATH, "r", encoding="utf-8") as f:
        return json.load(f)


class StockManagerApp:
    def __init__(self, root):
        self.root = root
        self.root.title("스마트스토어 재고 관리")
        self.root.geometry("820x800")
        self.root.minsize(720, 720)

        self.config = load_config()
        self.client = NaverCommerceClient(
            client_id=self.config["client_id"],
            client_secret=self.config["client_secret"],
            api_base=self.config.get("api_base", "https://api.commerce.naver.com/external"),
            request_delay_sec=self.config.get("request_delay_sec", 0.2),
            max_retries=self.config.get("max_retries", 4),
        )

        # 백그라운드 스레드 -> UI 로 메시지를 전달하는 큐
        self.ui_queue = queue.Queue()
        self.busy = False
        self.products = []  # 현재 목록: dict 리스트
        self.checked_products = set()
        self.schedule_running = False
        self._schedule_snapshot = None

        self._build_ui()
        self.root.after(100, self._drain_queue)
        # 예약 작업: 저장된 예약을 표시하고 몇 초마다 실행할 시각인지 확인
        self._refresh_schedule_view(force=True)
        self.root.after(1500, self._schedule_tick)
        # 시작하자마자 현재 공인 IP 조회
        self.on_refresh_ip()

    # ------------------------------------------------------------------ #
    # UI 구성
    # ------------------------------------------------------------------ #
    def _build_ui(self):
        pad = {"padx": 8, "pady": 6}

        # 최상단: 네이버에 등록할 공인 IP (복사용)
        ipf = ttk.LabelFrame(
            self.root,
            text="네이버에 등록할 공인 IP  —  이 IP를 네이버 API센터 [API 호출 IP]에 등록/교체하세요",
        )
        ipf.pack(fill="x", padx=8, pady=(8, 0))

        self.ip_var = tk.StringVar(value="확인 중...")
        self.ip_entry = ttk.Entry(
            ipf, textvariable=self.ip_var, width=20, justify="center", state="readonly",
            font=("Consolas", 13),
        )
        self.ip_entry.pack(side="left", padx=(8, 6), pady=8)
        ttk.Button(ipf, text="IP 복사", command=self.on_copy_ip).pack(side="left", padx=3)
        ttk.Button(ipf, text="네이버 API센터 열기", command=self.on_open_naver).pack(side="left", padx=3)
        ttk.Button(ipf, text="다시 확인", command=self.on_refresh_ip).pack(side="left", padx=3)

        # 상단: 동작 버튼
        top = ttk.Frame(self.root)
        top.pack(fill="x", **pad)

        self.btn_load = ttk.Button(top, text="① 판매중/품절 상품 불러오기", command=self.on_load)
        self.btn_load.pack(side="left")

        ttk.Label(top, text="증가 수량:").pack(side="left", padx=(16, 4))
        self.amount_var = tk.IntVar(value=int(self.config.get("increase_amount", 5)))
        self.amount_spin = ttk.Spinbox(top, from_=1, to=9999, width=6, textvariable=self.amount_var)
        self.amount_spin.pack(side="left")

        self.btn_increase = ttk.Button(
            top, text="② 재고 일괄 증가", command=self.on_increase, state="disabled"
        )
        self.btn_increase.pack(side="left", padx=(8, 0))

        self.btn_zero = ttk.Button(
            top, text="② 재고 전부 0으로 (주문중단)", command=self.on_zero, state="disabled"
        )
        self.btn_zero.pack(side="left", padx=(8, 0))

        # 안내 문구
        hint = ttk.Label(
            self.root,
            text="체크된 상품만 재고 변경 대상입니다. 일부만 제외하려면 상품별 체크를 해제하세요.",
            foreground="#555",
        )
        hint.pack(fill="x", padx=8)

        # 중앙: 상품 목록 (Treeview)
        mid = ttk.Frame(self.root)
        mid.pack(fill="both", expand=True, **pad)

        select_bar = ttk.Frame(mid)
        select_bar.pack(fill="x", pady=(0, 4))
        self.select_all_var = tk.BooleanVar(value=True)
        self.select_all_check = ttk.Checkbutton(
            select_bar,
            text="전체선택",
            variable=self.select_all_var,
            command=self.on_toggle_all,
        )
        self.select_all_check.pack(side="left")

        columns = ("checked", "no", "name", "status", "stock")
        self.tree = ttk.Treeview(mid, columns=columns, show="headings", selectmode="extended")
        self.tree.heading("checked", text="선택")
        self.tree.heading("no", text="채널상품번호")
        self.tree.heading("name", text="상품명")
        self.tree.heading("status", text="상태")
        self.tree.heading("stock", text="현재 재고")
        self.tree.column("checked", width=54, anchor="center", stretch=False)
        self.tree.column("no", width=130, anchor="center")
        self.tree.column("name", width=340, anchor="w")
        self.tree.column("status", width=80, anchor="center")
        self.tree.column("stock", width=90, anchor="center")
        self.tree.bind("<Button-1>", self.on_tree_click)
        self.tree.bind("<space>", self.on_tree_space)

        vsb = ttk.Scrollbar(mid, orient="vertical", command=self.tree.yview)
        self.tree.configure(yscrollcommand=vsb.set)
        self.tree.pack(side="left", fill="both", expand=True)
        vsb.pack(side="right", fill="y")

        # 예약 작업
        sched = ttk.LabelFrame(
            self.root,
            text="예약 작업  —  이 프로그램이 켜져 있는 동안, 정해 둔 시각에 자동으로 실행합니다",
        )
        sched.pack(fill="x", padx=8, pady=(0, 2))

        sbar = ttk.Frame(sched)
        sbar.pack(fill="x", padx=6, pady=(6, 4))
        now = scheduler.now_kst()
        ttk.Label(sbar, text="날짜").pack(side="left")
        self.sched_date_var = tk.StringVar(value=now.strftime("%Y-%m-%d"))
        ttk.Entry(sbar, textvariable=self.sched_date_var, width=11, justify="center").pack(side="left", padx=(4, 10))
        ttk.Label(sbar, text="시각").pack(side="left")
        self.sched_time_var = tk.StringVar(value="21:59")
        ttk.Entry(sbar, textvariable=self.sched_time_var, width=6, justify="center").pack(side="left", padx=(4, 10))
        self.sched_action_labels = {
            "전시 켜고 재고 0 (보이지만 구매 불가)": "open_zero",
            "재고 0으로": "zero",
            "재고 증가 (위의 증가 수량만큼)": "increase",
        }
        self.sched_action_var = tk.StringVar(value=next(iter(self.sched_action_labels)))
        ttk.Combobox(
            sbar, textvariable=self.sched_action_var, values=list(self.sched_action_labels),
            state="readonly", width=30,
        ).pack(side="left")
        self.btn_sched_add = ttk.Button(sbar, text="체크한 상품으로 예약", command=self.on_schedule_add)
        self.btn_sched_add.pack(side="left", padx=(8, 0))
        self.btn_sched_cancel = ttk.Button(sbar, text="선택한 예약 취소", command=self.on_schedule_cancel)
        self.btn_sched_cancel.pack(side="left", padx=(6, 0))

        sbody = ttk.Frame(sched)
        sbody.pack(fill="x", padx=6, pady=(0, 6))
        scolumns = ("time", "action", "count", "status")
        self.sched_tree = ttk.Treeview(sbody, columns=scolumns, show="headings", height=3, selectmode="browse")
        self.sched_tree.heading("time", text="예약 시각")
        self.sched_tree.heading("action", text="작업")
        self.sched_tree.heading("count", text="대상")
        self.sched_tree.heading("status", text="상태")
        self.sched_tree.column("time", width=140, anchor="center", stretch=False)
        self.sched_tree.column("action", width=300, anchor="w")
        self.sched_tree.column("count", width=260, anchor="w")
        self.sched_tree.column("status", width=80, anchor="center", stretch=False)
        svsb = ttk.Scrollbar(sbody, orient="vertical", command=self.sched_tree.yview)
        self.sched_tree.configure(yscrollcommand=svsb.set)
        self.sched_tree.pack(side="left", fill="x", expand=True)
        svsb.pack(side="right", fill="y")

        # 하단: 진행률 + 상태 + 로그
        bottom = ttk.Frame(self.root)
        bottom.pack(fill="x", **pad)

        self.progress = ttk.Progressbar(bottom, mode="determinate")
        self.progress.pack(fill="x")

        self.status_var = tk.StringVar(value="준비됨")
        ttk.Label(bottom, textvariable=self.status_var).pack(anchor="w", pady=(4, 0))

        log_frame = ttk.LabelFrame(self.root, text="처리 로그")
        log_frame.pack(fill="both", expand=False, padx=8, pady=(0, 8))
        self.log_text = tk.Text(log_frame, height=8, wrap="word", state="disabled")
        log_vsb = ttk.Scrollbar(log_frame, orient="vertical", command=self.log_text.yview)
        self.log_text.configure(yscrollcommand=log_vsb.set)
        self.log_text.pack(side="left", fill="both", expand=True)
        log_vsb.pack(side="right", fill="y")

    # ------------------------------------------------------------------ #
    # 스레드 -> UI 메시지 처리
    # ------------------------------------------------------------------ #
    def _post(self, kind, **data):
        self.ui_queue.put((kind, data))

    def _drain_queue(self):
        try:
            while True:
                kind, data = self.ui_queue.get_nowait()
                self._handle_message(kind, data)
        except queue.Empty:
            pass
        self.root.after(100, self._drain_queue)

    def _handle_message(self, kind, data):
        if kind == "log":
            self._append_log(data["text"])
        elif kind == "status":
            self.status_var.set(data["text"])
        elif kind == "progress":
            self.progress["maximum"] = data.get("maximum", 100)
            self.progress["value"] = data.get("value", 0)
        elif kind == "ip":
            self.ip_var.set(data["ip"])
        elif kind == "products":
            self._fill_products(data["items"])
        elif kind == "done":
            self._set_busy(False)
            if data.get("summary"):
                messagebox.showinfo("완료", data["summary"])
        elif kind == "schedule_done":
            # 예약 실행은 사람이 없을 때 돌기 때문에 확인 창을 띄우지 않는다
            self.schedule_running = False
            self._set_busy(False)
            self.status_var.set(data.get("text", "예약 실행을 마쳤습니다."))
            self._refresh_schedule_view(force=True)
            # 위 상품 목록에 보이는 재고·상태도 예약 결과에 맞춘다
            for no, stock in data.get("stocks", []):
                self._update_tree_stock(no, stock)
                for p in self.products:
                    if str(p["channelProductNo"]) == str(no):
                        p["stockQuantity"] = stock
                        p["statusType"] = "OUTOFSTOCK" if stock == 0 else "SALE"
                iid = str(no)
                if self.tree.exists(iid):
                    vals = list(self.tree.item(iid, "values"))
                    vals[3] = self._status_label("OUTOFSTOCK" if stock == 0 else "SALE")
                    self.tree.item(iid, values=vals)
        elif kind == "error":
            self._set_busy(False)
            messagebox.showerror("오류", data["text"])

    def _append_log(self, text):
        self.log_text.configure(state="normal")
        self.log_text.insert("end", text + "\n")
        self.log_text.see("end")
        self.log_text.configure(state="disabled")

    def _fill_products(self, items):
        self.products = items
        self.checked_products = {str(it["channelProductNo"]) for it in items}
        self.tree.delete(*self.tree.get_children())
        for it in items:
            iid = str(it["channelProductNo"])
            self.tree.insert(
                "", "end", iid=iid,
                values=(
                    self._checked_text(),
                    it["channelProductNo"],
                    it["name"],
                    self._status_label(it.get("statusType")),
                    it["stockQuantity"],
                ),
            )
        self._sync_select_all_var()
        self.status_var.set(f"판매중/품절 상품 {len(items)}개 불러옴")

    @staticmethod
    def _status_label(status_type):
        labels = {
            "SALE": "판매중",
            "OUTOFSTOCK": "품절",
        }
        return labels.get(status_type, status_type or "")

    def _set_busy(self, busy):
        self.busy = busy
        state = "disabled" if busy else "normal"
        self.btn_load.configure(state=state)
        self.select_all_check.configure(state=state)
        has_products = bool(self.products)
        has_checked = bool(self.checked_products)
        action_state = "disabled" if (busy or not has_products or not has_checked) else "normal"
        self.btn_increase.configure(state=action_state)
        self.btn_zero.configure(state=action_state)
        self.btn_sched_add.configure(state=state)
        self.btn_sched_cancel.configure(state=state)

    # ------------------------------------------------------------------ #
    # 선택된 대상 계산
    # ------------------------------------------------------------------ #
    def _targets(self):
        """체크된 상품만 변경 대상으로 삼는다."""
        return [p for p in self.products if str(p["channelProductNo"]) in self.checked_products]

    @staticmethod
    def _checked_text():
        return "☑"

    @staticmethod
    def _unchecked_text():
        return "☐"

    def _set_row_checked(self, iid, checked):
        if checked:
            self.checked_products.add(iid)
            mark = self._checked_text()
        else:
            self.checked_products.discard(iid)
            mark = self._unchecked_text()

        if self.tree.exists(iid):
            vals = list(self.tree.item(iid, "values"))
            vals[0] = mark
            self.tree.item(iid, values=vals)

    def _sync_select_all_var(self):
        self.select_all_var.set(
            bool(self.products) and len(self.checked_products) == len(self.products)
        )

    def _refresh_action_buttons(self):
        if self.busy:
            return
        has_products = bool(self.products)
        has_checked = bool(self.checked_products)
        state = "normal" if has_products and has_checked else "disabled"
        self.btn_increase.configure(state=state)
        self.btn_zero.configure(state=state)

    def on_toggle_all(self):
        checked = self.select_all_var.get()
        for iid in self.tree.get_children():
            self._set_row_checked(iid, checked)
        self._refresh_action_buttons()

    def on_tree_click(self, event):
        if self.busy:
            return
        region = self.tree.identify_region(event.x, event.y)
        column = self.tree.identify_column(event.x)
        if region != "cell" or column != "#1":
            return
        iid = self.tree.identify_row(event.y)
        if not iid:
            return
        self._set_row_checked(iid, iid not in self.checked_products)
        self._sync_select_all_var()
        self._refresh_action_buttons()
        return "break"

    def on_tree_space(self, event):
        if self.busy:
            return "break"
        selected = self.tree.selection()
        if not selected:
            return "break"
        should_check = any(iid not in self.checked_products for iid in selected)
        for iid in selected:
            self._set_row_checked(iid, should_check)
        self._sync_select_all_var()
        self._refresh_action_buttons()
        return "break"

    # ------------------------------------------------------------------ #
    # 버튼 핸들러
    # ------------------------------------------------------------------ #
    # ------------------------------------------------------------------ #
    # 공인 IP (네이버 등록용)
    # ------------------------------------------------------------------ #
    def on_refresh_ip(self):
        self.ip_var.set("확인 중...")
        threading.Thread(target=self._ip_worker, daemon=True).start()

    def _ip_worker(self):
        ip = get_public_ip()
        self._post("ip", ip=ip if ip else "확인 실패")

    def on_copy_ip(self):
        ip = self.ip_var.get().strip()
        if ip and ip not in ("확인 중...", "확인 실패"):
            self.root.clipboard_clear()
            self.root.clipboard_append(ip)
            self.status_var.set(f"IP 복사됨: {ip}  (네이버 API센터에 붙여넣기)")
        else:
            self.status_var.set("복사할 IP가 없습니다. '다시 확인'을 눌러주세요.")

    def on_open_naver(self):
        webbrowser.open(NAVER_APICENTER_URL)

    def on_load(self):
        if self.busy:
            return
        self._set_busy(True)
        self.status_var.set("판매중/품절 상품을 불러오는 중...")
        threading.Thread(target=self._load_worker, daemon=True).start()

    def _load_worker(self):
        try:
            self._post("log", text="인증 토큰 발급 중...")
            self.client.test_connection()
            self._post("log", text="인증 성공. 판매중/품절 상품 조회 중...")

            def progress_cb(page, total_pages, count):
                tp = total_pages if total_pages else "?"
                self._post("status", text=f"조회 중... {page}/{tp} 페이지 (누적 {count}개)")

            items = self.client.list_selling_products(progress_cb=progress_cb)
            self._post("products", items=items)
            self._post("log", text=f"판매중/품절 상품 {len(items)}개 조회 완료.")
            self._post("done", summary=None)
        except NaverCommerceError as e:
            self._post("log", text=f"[실패] {e}")
            self._post("error", text=str(e))
        except Exception as e:  # 예상치 못한 오류
            self._post("log", text=f"[예외] {e}")
            self._post("error", text=f"예상치 못한 오류: {e}")

    def on_zero(self):
        self._start_change(mode="zero", amount=0)

    def on_increase(self):
        try:
            amount = int(self.amount_var.get())
        except (tk.TclError, ValueError):
            messagebox.showwarning("입력 오류", "증가 수량은 숫자여야 합니다.")
            return
        if amount <= 0:
            messagebox.showwarning("입력 오류", "증가 수량은 1 이상이어야 합니다.")
            return
        self._start_change(mode="increase", amount=amount)

    def _start_change(self, mode, amount):
        if self.busy:
            return
        targets = self._targets()
        if not targets:
            messagebox.showinfo("대상 없음", "재고를 변경할 상품을 체크해 주세요.")
            return

        if mode == "zero":
            msg = (f"판매중/품절 상품 {len(targets)}개의 재고를 모두 0으로 바꿉니다.\n"
                   f"(전시는 유지되고 주문만 막힙니다)\n\n진행할까요?")
        else:
            msg = (f"판매중/품절 상품 {len(targets)}개의 재고를 각각 +{amount} 증가시킵니다.\n"
                   f"(옵션 상품은 옵션마다 +{amount})\n\n진행할까요?")

        if not messagebox.askyesno("확인", msg):
            return

        self._set_busy(True)
        threading.Thread(
            target=self._change_worker, args=(targets, mode, amount), daemon=True
        ).start()

    def _change_worker(self, targets, mode, amount):
        total = len(targets)
        ok = 0
        fail = 0
        self._post("progress", maximum=total, value=0)
        label = "0으로 설정" if mode == "zero" else f"+{amount} 증가"
        self._post("log", text=f"===== 재고 {label} 시작 (대상 {total}개) =====")

        delay = self.config.get("request_delay_sec", 0.2)

        for idx, p in enumerate(targets, start=1):
            no = p["channelProductNo"]
            name = p.get("name", "")
            self._post("status", text=f"처리 중 {idx}/{total} : {name}")
            try:
                res = self.client.change_stock(no, mode=mode, amount=amount)
                ok += 1
                opt = " (옵션)" if res["has_option"] else ""
                self._post(
                    "log",
                    text=f"[성공] {name}{opt} : {res['before']} → {res['after']}",
                )
                # 목록의 표시 재고도 갱신
                p["stockQuantity"] = res["after"]
                self._update_tree_stock(no, res["after"])
            except NaverCommerceError as e:
                fail += 1
                self._post("log", text=f"[실패] {name} ({no}) : {e}")
            except Exception as e:
                fail += 1
                self._post("log", text=f"[예외] {name} ({no}) : {e}")

            self._post("progress", maximum=total, value=idx)
            if delay:
                time.sleep(delay)

        summary = f"완료: 성공 {ok}개 / 실패 {fail}개 (총 {total}개)"
        self._post("log", text=f"===== {summary} =====")
        self._post("status", text=summary)
        self._post("done", summary=summary)

    # ------------------------------------------------------------------ #
    # 예약 작업
    # ------------------------------------------------------------------ #
    def _refresh_schedule_view(self, force=False):
        jobs = scheduler.load_jobs()
        snapshot = json.dumps(jobs, ensure_ascii=False, sort_keys=True)
        if not force and snapshot == self._schedule_snapshot:
            return
        self._schedule_snapshot = snapshot
        selected = self.sched_tree.selection()
        self.sched_tree.delete(*self.sched_tree.get_children())
        # 대기 중인 예약을 위로, 그다음은 최근 것부터
        jobs = sorted(jobs, key=lambda j: j.get("run_at", ""), reverse=True)
        jobs.sort(key=lambda j: j.get("status") not in ("pending", "running"))
        for job in jobs:
            names = [t.get("name") or str(t.get("no")) for t in job.get("targets", [])]
            count = f"{len(names)}개"
            if names:
                count += " : " + ", ".join(names[:2]) + (" 외" if len(names) > 2 else "")
            self.sched_tree.insert(
                "", "end", iid=job["id"],
                values=(
                    scheduler.format_time(job["run_at"]),
                    scheduler.action_label(job),
                    count,
                    scheduler.STATUS_LABELS.get(job.get("status"), job.get("status")),
                ),
            )
        for iid in selected:
            if self.sched_tree.exists(iid):
                self.sched_tree.selection_set(iid)

    def _schedule_tick(self):
        """몇 초마다 예약 파일을 확인해, 실행할 시각이 된 예약이 있으면 실행한다."""
        try:
            self._refresh_schedule_view()
            if not self.busy and not self.schedule_running and scheduler.has_due():
                self.schedule_running = True
                self._set_busy(True)
                self.status_var.set("예약 작업 실행 중...")
                threading.Thread(target=self._schedule_worker, daemon=True).start()
        finally:
            self.root.after(5000, self._schedule_tick)

    def _schedule_worker(self):
        stocks = []
        try:
            changed = scheduler.run_due(
                self.client,
                log=lambda text: self._post("log", text=text),
                delay=self.config.get("request_delay_sec", 0.2),
            )
            parts = []
            for job in changed:
                stocks += [(r["no"], r["stock"]) for r in job.get("results", [])
                           if r.get("ok") and r.get("stock") is not None]
                label = scheduler.STATUS_LABELS.get(job.get("status"), job.get("status"))
                parts.append(f"{scheduler.format_time(job['run_at'])} {scheduler.action_label(job)} → {label}")
            text = "예약 실행: " + " / ".join(parts) if parts else "예약 실행을 마쳤습니다."
        except Exception as e:
            self._post("log", text=f"[예외] 예약 실행 중 오류: {e}")
            text = f"예약 실행 중 오류: {e}"
        self._post("schedule_done", text=text, stocks=stocks)

    def on_schedule_add(self):
        if self.busy:
            return
        targets = self._targets()
        if not targets:
            messagebox.showinfo(
                "대상 없음",
                "먼저 '① 판매중/품절 상품 불러오기'를 누르고, 예약할 상품만 체크해 주세요.",
            )
            return
        try:
            run_at = scheduler.parse_time(
                f"{self.sched_date_var.get().strip()} {self.sched_time_var.get().strip()}"
            )
        except ValueError:
            messagebox.showwarning("입력 오류", "날짜는 2026-11-23, 시각은 21:59 형식으로 적어 주세요.")
            return
        action = self.sched_action_labels[self.sched_action_var.get()]
        amount = 0
        if action == "increase":
            try:
                amount = int(self.amount_var.get())
            except (tk.TclError, ValueError):
                amount = 0
            if amount <= 0:
                messagebox.showwarning("입력 오류", "증가 수량은 1 이상이어야 합니다.")
                return

        names = [p.get("name", "") for p in targets]
        preview = "\n".join(f"  · {n}" for n in names[:8])
        if len(names) > 8:
            preview += f"\n  · 외 {len(names) - 8}개"
        label = self.sched_action_var.get() if action != "increase" else f"재고 +{amount} 증가"
        late = "\n\n※ 이미 지난 시각입니다. 예약하면 곧바로 실행됩니다." if run_at <= scheduler.now_kst() else ""
        msg = (f"{scheduler.format_time(run_at)} 에 아래 상품 {len(targets)}개를 예약합니다.\n"
               f"작업: {label}\n\n{preview}{late}\n\n"
               f"그 시각에 이 프로그램이 켜져 있어야 실행됩니다. 예약할까요?")
        if not messagebox.askyesno("예약 확인", msg):
            return
        scheduler.add_job(
            run_at, action,
            [{"no": p["channelProductNo"], "name": p.get("name", "")} for p in targets],
            amount=amount,
        )
        self._append_log(f"예약 추가: {scheduler.format_time(run_at)} {label} (대상 {len(targets)}개)")
        self._refresh_schedule_view(force=True)

    def on_schedule_cancel(self):
        if self.busy:
            return
        selected = self.sched_tree.selection()
        if not selected:
            messagebox.showinfo("선택 없음", "취소할 예약을 목록에서 선택해 주세요.")
            return
        job_id = selected[0]
        if not messagebox.askyesno("예약 취소", "선택한 예약을 취소할까요?"):
            return
        if scheduler.cancel_job(job_id):
            self._append_log(f"예약 취소: {job_id}")
        else:
            messagebox.showinfo("취소할 수 없음", "대기 중인 예약만 취소할 수 있습니다.")
        self._refresh_schedule_view(force=True)

    def _update_tree_stock(self, channel_product_no, new_stock):
        iid = str(channel_product_no)
        if self.tree.exists(iid):
            vals = list(self.tree.item(iid, "values"))
            vals[4] = new_stock
            self.tree.item(iid, values=vals)


def main():
    root = tk.Tk()
    # 한글 폰트가 기본으로 안 잡히는 환경 대비
    try:
        default_font = ("맑은 고딕", 10)
        root.option_add("*Font", default_font)
    except tk.TclError:
        pass
    StockManagerApp(root)
    root.mainloop()


if __name__ == "__main__":
    main()
