from __future__ import annotations

import base64
import io
import json
import os
import queue
import re
import time
import tkinter as tk
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from tkinter import messagebox, ttk

from PIL import Image, ImageTk

from review_manager.analysis import analyze, report
from review_manager.domain import month_start, now_kst
from review_manager.generation import Generator
from review_manager.ollama_generation import DEFAULT_MODEL, DEFAULT_TEXT_MODEL, OllamaGenerator, download_image
from review_manager.service import ReviewService
from review_manager.smartstore import SmartStoreAdapter
from review_manager.storage import Database, data_dir

BG, WHITE, INK, MUTED, GREEN, LINE = '#f2f5f1', '#ffffff', '#203c33', '#748279', '#176b50', '#dde5dd'
STATUS = {'ready': '승인 대기', 'review': '확인 후 승인', 'published': '등록 완료',
          'publishing': '등록 확인 중', 'uncertain': '등록 결과 확인 필요', 'stale': '원문 변경 · 다시 준비 중', 'conflict': '기존 답글 있음'}


class App(tk.Tk):
    def __init__(self, *, auto_start=True):
        super().__init__()
        self.title('커피문 · 리뷰 스튜디오')
        width, height = min(1440, self.winfo_screenwidth()-80), min(920, self.winfo_screenheight()-80)
        self.geometry(f'{width}x{height}')
        self.minsize(1000, 680)
        self.configure(bg=BG)
        self.folder = data_dir()
        self.db = Database(self.folder / 'reviews.sqlite3')
        self.events = queue.Queue()
        self.browser_pool = ThreadPoolExecutor(max_workers=1, thread_name_prefix='review-browser')
        self.ai_pool = ThreadPoolExecutor(max_workers=1, thread_name_prefix='review-ai')
        self.photo_pool = ThreadPoolExecutor(max_workers=2, thread_name_prefix='review-photo')
        self.service = ReviewService(self.db, self.log)
        self.browser = SmartStoreAdapter(self.folder, self.log)
        self.closed, self.auto_start = False, auto_start
        self.jobs = {'browser': None, 'ai': None}
        self.pending_approval = None
        self.pending_regen = None
        self.retry_at = {}
        self.next_sync = 0
        self.selected_id = None
        self.display_key = None
        self.display_version = None
        self.editor_buffers = {}
        self.photo_cache, self.photo_loading, self.photo_widgets = {}, set(), []
        self.photo_errors = set()
        self.logs = []
        self.settings_window = None
        self.show_done = tk.BooleanVar(value=False)
        self.provider = tk.StringVar(value=self.db.meta('ai_provider') or 'Ollama')
        self.model = tk.StringVar(value=self.db.meta('openai_model') or 'gpt-4.1-mini')
        self.ollama_model = tk.StringVar(value=self.db.meta('ollama_model') or DEFAULT_MODEL)
        self.ollama_text_model = tk.StringVar(value=self.db.meta('ollama_text_model') or DEFAULT_TEXT_MODEL)
        key = os.environ.get('OPENAI_API_KEY', '')
        key_file = Path(__file__).resolve().parent / 'config' / 'openAPI.txt'
        if not key and key_file.is_file():
            try:
                match = re.search(r'(?<![A-Za-z0-9_-])sk-[A-Za-z0-9_-]+', key_file.read_text(encoding='utf-8-sig'))
                key = match.group() if match else ''
            except (OSError, UnicodeError):
                pass
        self.api_key = tk.StringVar(value=key)
        self.status = tk.StringVar(value='리뷰와 답글을 준비합니다. 완성된 답글을 확인하고 승인해주세요.')
        self.connection = tk.StringVar(value='네이버 자동 연결 준비 중' if auto_start else '미리보기 · 자동 작업 없음')
        self._build()
        self.refresh()
        self.after(120, self.pump)
        if auto_start:
            self.after(800, self.tick)
        self.protocol('WM_DELETE_WINDOW', self.close)

    def label(self, parent, text='', size=10, color=INK, bold=False, **kwargs):
        return tk.Label(parent, text=text, bg=parent.cget('bg'), fg=color,
                        font=('맑은 고딕', size, 'bold' if bold else 'normal'), **kwargs)

    def _build(self):
        style = ttk.Style()
        style.theme_use('clam')
        style.configure('TButton', font=('맑은 고딕', 10), padding=(12, 10), background=WHITE, foreground=INK, bordercolor=LINE)
        style.map('TButton', background=[('active', '#edf3ed')], foreground=[('disabled', '#a2aba5')])
        style.configure('Approve.TButton', background=GREEN, foreground=WHITE, font=('맑은 고딕', 11, 'bold'), borderwidth=0)
        style.map('Approve.TButton', background=[('disabled', '#dce5de'), ('active', '#10583f')], foreground=[('disabled', '#94a399')])
        style.configure('Treeview', rowheight=64, font=('맑은 고딕', 10), background=WHITE, fieldbackground=WHITE, borderwidth=0, foreground=INK)
        style.map('Treeview', background=[('selected', '#e5f0e8')], foreground=[('selected', '#15553d')])
        style.configure('TCheckbutton', background=WHITE, foreground=MUTED, font=('맑은 고딕', 9))
        header = tk.Frame(self, bg='#153f33', padx=26, pady=17)
        header.pack(fill='x')
        heading = tk.Frame(header, bg=header.cget('bg'))
        heading.pack(side='left')
        self.label(heading, 'COFFEE MOON   /   REVIEW STUDIO', 9, '#a5c9b4', True).pack(anchor='w')
        self.label(heading, '답글은 준비해둘게요. 확인하고 올려주세요.', 19, WHITE, True).pack(anchor='w', pady=(5, 0))
        ttk.Button(header, text='설정 · 기록', command=self.open_settings).pack(side='right', padx=(16, 0))
        self.summary = self.label(header, '', 10, '#d5e6db', justify='right')
        self.summary.pack(side='right')
        banner = tk.Frame(self, bg=BG, padx=26, pady=12)
        banner.pack(fill='x')
        self.label(banner, '●', 11, GREEN).pack(side='left', padx=(0, 8))
        self.label(banner, size=10, textvariable=self.connection).pack(side='left')
        self.label(banner, '자동 수집 → 답글 준비 → 사용자 승인 → 등록', 9, MUTED).pack(side='right')
        footer = tk.Frame(self, bg=BG, padx=26, pady=10)
        footer.pack(side='bottom', fill='x')
        self.label(footer, size=9, color=MUTED, textvariable=self.status, anchor='w', wraplength=1050).pack(side='left', fill='x', expand=True)
        self.activity = ttk.Progressbar(footer, mode='indeterminate', length=85)
        self.activity.pack(side='right', padx=(12, 0))
        pane = tk.PanedWindow(self, orient='horizontal', bg=BG, sashwidth=10, borderwidth=0)
        pane.pack(fill='both', expand=True, padx=24, pady=(0, 4))
        left = tk.Frame(pane, bg=WHITE, highlightbackground=LINE, highlightthickness=1)
        center = tk.Frame(pane, bg=WHITE, highlightbackground=LINE, highlightthickness=1)
        right = tk.Frame(pane, bg=WHITE, highlightbackground=LINE, highlightthickness=1)
        pane.add(left, minsize=205, width=270, stretch='never')
        pane.add(center, minsize=285, width=475, stretch='always')
        pane.add(right, minsize=330, stretch='always')
        queue_head = tk.Frame(left, bg=WHITE, padx=17, pady=18)
        queue_head.pack(fill='x')
        self.queue_title = self.label(queue_head, '확인할 리뷰', 14, bold=True)
        self.queue_title.pack(anchor='w')
        self.label(queue_head, '답글을 올리면 다음 리뷰로 이동합니다.', 9, MUTED).pack(anchor='w', pady=(6, 10))
        ttk.Checkbutton(queue_head, text='등록한 리뷰도 보기', variable=self.show_done, command=self.refresh).pack(anchor='w')
        list_frame = tk.Frame(left, bg=WHITE)
        list_frame.pack(fill='both', expand=True)
        self.tree = ttk.Treeview(list_frame, show='tree', selectmode='browse')
        self.tree.column('#0', width=235, minwidth=100, stretch=True)
        scroll = ttk.Scrollbar(list_frame, orient='vertical', command=self.tree.yview)
        self.tree.configure(yscrollcommand=scroll.set)
        scroll.pack(side='right', fill='y')
        self.tree.pack(side='left', fill='both', expand=True)
        self.tree.bind('<<TreeviewSelect>>', self.select_review)
        self.label(left, '최근 1개월 미답변 리뷰\n새 리뷰는 10분마다 자동 확인', 9, MUTED, justify='left', padx=17, pady=14).pack(anchor='w')
        source = tk.Frame(center, bg=WHITE, padx=20, pady=18)
        source.pack(fill='both', expand=True)
        self.label(source, '고객이 남긴 이야기', 14, bold=True).pack(anchor='w')
        self.review_meta = self.label(source, '', 10, GREEN, True)
        self.review_meta.pack(anchor='w', pady=(16, 7))
        self.product_label = self.label(source, '', 10, MUTED, anchor='w', justify='left', wraplength=370)
        self.product_label.pack(fill='x', pady=(0, 12))
        self.review_text = self.text_area(source, height=6)
        self.review_text.pack(fill='both', expand=True)
        self.photo_title = self.label(source, '리뷰 사진', 10, bold=True)
        self.photo_title.pack(anchor='w', pady=(16, 9))
        self.photo_canvas = tk.Canvas(source, height=164, bg='#f6f8f4', highlightthickness=0)
        self.photo_canvas.pack(fill='x')
        self.photo_strip = tk.Frame(self.photo_canvas, bg='#f6f8f4')
        self.photo_canvas.create_window(0, 0, window=self.photo_strip, anchor='nw')
        self.photo_strip.bind('<Configure>', lambda _: self.photo_canvas.configure(scrollregion=self.photo_canvas.bbox('all')))
        photo_scroll = ttk.Scrollbar(source, orient='horizontal', command=self.photo_canvas.xview)
        self.photo_canvas.configure(xscrollcommand=photo_scroll.set)
        photo_scroll.pack(fill='x')
        self.label(source, '사진을 누르면 크게 볼 수 있어요.', 9, MUTED).pack(anchor='w', pady=(7, 0))
        source.bind('<Configure>', lambda e: self.product_label.configure(wraplength=max(200, e.width-40)))
        composer = tk.Frame(right, bg=WHITE, padx=22, pady=18)
        composer.pack(fill='both', expand=True)
        title_row = tk.Frame(composer, bg=WHITE)
        title_row.pack(fill='x')
        self.label(title_row, '이 답글, 어떠세요?', 14, bold=True).pack(side='left')
        self.version_label = self.label(title_row, '', 9, GREEN)
        self.version_label.pack(side='right')
        self.label(composer, '원문과 사진을 보고 확인해주세요. 문구를 직접 다듬어도 됩니다.', 9, MUTED, wraplength=360, justify='left').pack(anchor='w', pady=(8, 14))
        action_area = tk.Frame(composer, bg=WHITE)
        action_area.pack(side='bottom', fill='x')
        self.label(action_area, '승인한 이 답글 한 건만 네이버에 등록합니다.', 9, MUTED, anchor='w').pack(fill='x', pady=(14, 8))
        self.approve_button = ttk.Button(action_area, text='승인해서 올리기', style='Approve.TButton', command=self.approve)
        self.approve_button.pack(fill='x', pady=(0, 8))
        self.regen_button = ttk.Button(action_area, text='다시 생성', command=self.regenerate)
        self.regen_button.pack(fill='x')
        self.label(action_area, '원본 리뷰 + 모든 사진 + 지금 답글을 다시 검토해 개선합니다.', 9, MUTED, wraplength=355, justify='left').pack(anchor='w', pady=(9, 0))
        self.concern = tk.Label(composer, text='', bg='#fff5df', fg='#86632c', font=('맑은 고딕', 10), anchor='w', justify='left', padx=12, pady=10, wraplength=335)
        self.concern.pack(fill='x', pady=(0, 12))
        self.reply_text = self.text_area(composer, height=6, editable=True, bg='#f8faf6')
        self.reply_text.pack(fill='both', expand=True)
        self.reply_text.widget.bind('<<Modified>>', self.on_edit)
        metadata = tk.Frame(composer, bg=WHITE)
        metadata.pack(fill='x', pady=(9, 0))
        self.reply_count = self.label(metadata, '0 / 600자', 9, MUTED)
        self.reply_count.pack(side='left')
        self.previous_link = self.label(metadata, '이전 답글 보기', 9, GREEN, cursor='hand2')
        self.previous_link.pack(side='right')
        self.previous_link.bind('<Button-1>', self.show_previous)
        composer.bind('<Configure>', lambda e: self.concern.configure(wraplength=max(240, e.width-70)))

    def text_area(self, parent, height, editable=False, bg=WHITE):
        frame = tk.Frame(parent, bg=bg)
        widget = tk.Text(frame, wrap='word', relief='flat', bg=bg, fg=INK, font=('맑은 고딕', 12),
                         padx=13, pady=13, spacing1=3, spacing3=7, height=height, width=10,
                         undo=editable, insertbackground=GREEN, state='normal' if editable else 'disabled')
        scroll = ttk.Scrollbar(frame, orient='vertical', command=widget.yview)
        widget.configure(yscrollcommand=scroll.set)
        scroll.pack(side='right', fill='y')
        widget.pack(side='left', fill='both', expand=True)
        frame.widget = widget
        return frame

    @staticmethod
    def put_text(frame, value, editable=False):
        frame.widget.configure(state='normal')
        frame.widget.delete('1.0', 'end')
        frame.widget.insert('1.0', value)
        frame.widget.edit_modified(False)
        frame.widget.configure(state='normal' if editable else 'disabled')

    def reply_value(self):
        return self.reply_text.widget.get('1.0', 'end-1c').strip()

    def on_edit(self, event=None):
        if self.reply_text.widget.edit_modified():
            self.reply_text.widget.edit_modified(False)
            if self.selected_id and self.display_version:
                self.editor_buffers[(self.selected_id, self.display_version)] = self.reply_value()
            self.update_actions()

    def log(self, message):
        self.events.put(('log', str(message)))

    def submit(self, lane, kind, fn, review_id=None):
        if self.closed or self.jobs[lane]:
            return False
        self.jobs[lane] = (kind, review_id)
        self.activity.start(14)
        def work():
            try:
                value, error = fn(), None
            except Exception as exc:
                value = None
                error = str(exc) if type(exc) is ValueError else f'{type(exc).__name__}: 연결 상태를 확인하고 잠시 후 다시 시도합니다.'
            self.events.put(('job', (lane, kind, review_id, value, error)))
        (self.browser_pool if lane == 'browser' else self.ai_pool).submit(work)
        self.update_actions()
        return True

    def generator(self):
        if self.provider.get() == 'Ollama':
            return OllamaGenerator(self.ollama_model.get(), text_model=self.ollama_text_model.get(), log=self.log)
        return Generator(self.api_key.get(), self.model.get())

    def tick(self):
        if self.closed:
            return
        timestamp = time.monotonic()
        if not self.jobs['browser']:
            if self.pending_approval:
                rid, version, text = self.pending_approval
                self.pending_approval = None
                self.submit('browser', 'publish', lambda r=rid, v=version, t=text: self.service.approve_and_publish(self.browser, r, v, t), rid)
            elif timestamp >= self.next_sync:
                self.next_sync = timestamp + 600
                self.connection.set('네이버에서 최근 리뷰를 확인하고 있어요')
                self.submit('browser', 'sync', lambda: self.service.sync(self.browser))
        if not self.jobs['ai']:
            task = self.pending_regen
            self.pending_regen = None
            if task:
                rid, version, text = task
                try:
                    generator = self.generator()
                    self.submit('ai', 'regenerate', lambda g=generator, r=rid, t=text, v=version: self.service.generate_one(g, r, previous_reply=t, expected_version=v), rid)
                except ValueError as exc:
                    self.status.set(str(exc))
            else:
                pending = [r for r in self.reviews if r.eligible() and self.drafts.get(r.id, {}).get('status') in (None, 'stale') and self.retry_at.get(r.id, 0) <= timestamp]
                pending.sort(key=lambda r: (r.id != self.selected_id, r.created_at))
                if pending:
                    item = pending[0]
                    try:
                        generator = self.generator()
                        self.submit('ai', 'generate', lambda g=generator, r=item.id: self.service.generate_one(g, r), item.id)
                    except ValueError as exc:
                        self.retry_at[item.id] = timestamp + 300
                        self.status.set(str(exc))
        self.update_actions()
        self.after(800, self.tick)

    def pump(self):
        while not self.events.empty():
            kind, value = self.events.get_nowait()
            if kind == 'log':
                self.logs.append(f'{now_kst():%H:%M:%S}  {value}')
                self.logs = self.logs[-200:]
                self.status.set(value)
            elif kind == 'photo':
                url, data = value
                self.photo_loading.discard(url)
                if data:
                    self.photo_cache[url] = data
                else:
                    self.photo_errors.add(url)
                self.render_photos()
            elif kind == 'job':
                lane, action, rid, result, error = value
                self.jobs[lane] = None
                if error:
                    self.status.set(error[:400])
                    self.logs.append(error[:400])
                    if lane == 'ai':
                        self.retry_at[rid] = time.monotonic() + 300
                    if action == 'sync':
                        self.connection.set('연결 확인 중 · 최초 로그인 또는 만료 시 열린 Chrome에서 로그인해주세요')
                        self.next_sync = time.monotonic() + 30
                    elif action == 'publish':
                        self.next_sync = time.monotonic() + 15
                    # Recoverable background errors stay inline; no repeated modal dialogs.
                elif action == 'sync':
                    if result and result.get('complete_query'):
                        self.connection.set(f'네이버 연결됨 · {now_kst():%H:%M} 동기화 · 새 리뷰 자동 확인 중')
                    else:
                        self.connection.set('일부 리뷰만 확인됐습니다. 자동으로 다시 확인합니다.')
                        self.next_sync = time.monotonic() + 30
                elif action == 'publish' and result and result.get('published'):
                    self.selected_id = None
                    self.status.set('등록 완료 · 다음 리뷰를 확인해주세요.')
                elif lane == 'ai':
                    self.status.set('답글이 준비됐습니다. 확인 후 승인해서 올려주세요.')
                self.refresh()
                if not any(self.jobs.values()):
                    self.activity.stop()
        if not self.closed:
            self.after(120, self.pump)

    def refresh(self):
        self.reviews = self.db.reviews()
        self.drafts = self.db.drafts()
        pending = [r for r in self.reviews if r.eligible()]
        completed = sum(d.get('status') == 'published' for d in self.drafts.values())
        self.summary.configure(text=f'확인할 리뷰  {len(pending)}건   ·   등록 완료  {completed}건\nAI  {self.provider.get()}  ·  기존 말투 자동 반영')
        self.queue_title.configure(text=f'확인할 리뷰  {len(pending)}')
        rows = pending if not self.show_done.get() else [r for r in self.reviews if r.eligible() or r.id in self.drafts]
        rows.sort(key=lambda r: (not r.eligible(), r.created_at))
        current_ids = set(self.tree.get_children())
        new_ids = {r.id for r in rows}
        for rid in current_ids - new_ids:
            self.tree.delete(rid)
        for index, item in enumerate(rows):
            draft = self.drafts.get(item.id, {})
            state = STATUS.get(draft.get('status'), '답글 준비 대기')
            title = item.text.replace('\n', ' ')[:22] or '(사진 리뷰)'
            text = f'{title}\n{item.created_at[:10]}   ★ {item.rating}   ·   {state}'
            if item.id in current_ids:
                self.tree.item(item.id, text=text)
                self.tree.move(item.id, '', index)
            else:
                self.tree.insert('', index, iid=item.id, text=text)
        if self.selected_id not in new_ids:
            self.selected_id = rows[0].id if rows else None
        if self.selected_id:
            self.tree.selection_set(self.selected_id)
            self.tree.see(self.selected_id)
        self.render_selection()

    def select_review(self, event=None):
        chosen = self.tree.selection()
        if chosen:
            self.selected_id = chosen[0]
            self.render_selection()

    def selected_review(self):
        return next((r for r in self.reviews if r.id == self.selected_id), None)

    def render_selection(self):
        item = self.selected_review()
        draft = self.drafts.get(self.selected_id, {})
        key = (self.selected_id, draft.get('version'), item.fingerprint() if item else None)
        if key != self.display_key:
            self.display_key = key
            self.display_version = draft.get('version')
            if item:
                self.review_meta.configure(text=f'★ {item.rating} / 5   ·   {item.created_at[:10]}   ·   리뷰 {item.id}')
                self.product_label.configure(text=item.product or '상품명이 없는 리뷰')
                body = item.text or '(작성된 글 없이 사진만 남긴 리뷰입니다.)'
                if item.related_text:
                    body += '\n\n함께 확인할 이전 리뷰\n' + item.related_text
                self.put_text(self.review_text, body)
                self.put_text(self.reply_text, self.editor_buffers.get((item.id, self.display_version), draft.get('reply') or item.reply or ''), editable=item.eligible() and draft.get('status') in {'ready', 'review'})
                reasons = draft.get('reasons', [])
                note = '확인할 내용\n' + ' · '.join(reasons) if reasons else '원문과 사진을 확인한 뒤 승인해주세요.'
                if draft.get('status') in {'uncertain', 'publishing', 'conflict', 'stale'}:
                    note = STATUS[draft['status']] + '\n' + ('자동 재전송하지 않습니다. 네이버 동기화로 확인합니다.' if draft['status'] != 'stale' else '변경된 원문으로 새 답글을 준비합니다.')
                self.concern.configure(text=note)
                self.version_label.configure(text=f"{draft.get('generation_index', 1)}번째 초안" if draft else '준비 중')
            else:
                self.review_meta.configure(text='모든 답글을 확인했어요')
                self.product_label.configure(text='새 리뷰가 들어오면 자동으로 여기에 준비해둘게요.')
                self.put_text(self.review_text, '수집과 초안 생성은 자동으로 진행됩니다.\n\n처음이거나 로그인이 만료된 경우에만 전용 Chrome에서 로그인해주세요.')
                self.put_text(self.reply_text, '')
                self.concern.configure(text='승인할 답글이 준비되면 버튼이 활성화됩니다.')
                self.version_label.configure(text='')
            self.render_photos()
        self.update_actions()

    def render_photos(self):
        if self.closed:
            return
        item = self.selected_review()
        urls = item.images if item else []
        self.photo_title.configure(text=f'리뷰 사진  {len(urls)}장')
        for widget in self.photo_strip.winfo_children():
            widget.destroy()
        self.photo_widgets = []
        if not urls:
            self.label(self.photo_strip, '첨부된 사진이 없습니다.', 10, MUTED, padx=20, pady=55).pack()
        for index, url in enumerate(urls):
            box = tk.Frame(self.photo_strip, bg='#f6f8f4', width=156, height=162)
            box.pack(side='left', padx=5)
            box.pack_propagate(False)
            if url in self.photo_cache:
                with Image.open(io.BytesIO(self.photo_cache[url])) as image:
                    thumb = image.copy()
                thumb.thumbnail((146, 132))
                photo = ImageTk.PhotoImage(thumb)
                self.photo_widgets.append(photo)
                label = tk.Label(box, image=photo, bg='#f6f8f4', cursor='hand2')
                label.pack(expand=True)
                label.bind('<Button-1>', lambda event, u=url: self.enlarge_photo(u))
            else:
                self.label(box, '사진을 불러올 수 없어요' if url in self.photo_errors else '사진 불러오는 중…', 9, MUTED, wraplength=140).pack(expand=True)
                if url not in self.photo_loading and url not in self.photo_errors:
                    self.photo_loading.add(url)
                    def load_photo(u=url):
                        try:
                            value = base64.b64decode(download_image(u))
                        except Exception:
                            value = None
                        self.events.put(('photo', (u, value)))
                    self.photo_pool.submit(load_photo)
            self.label(box, f'{index+1} / {len(urls)}', 9, MUTED).pack(pady=3)

    def enlarge_photo(self, url):
        window = tk.Toplevel(self)
        window.title('리뷰 사진')
        window.configure(bg=BG)
        with Image.open(io.BytesIO(self.photo_cache[url])) as source:
            photo = source.copy()
        photo.thumbnail((min(1000, self.winfo_screenwidth()-120), self.winfo_screenheight()-160))
        image = ImageTk.PhotoImage(photo)
        label = tk.Label(window, image=image, bg=BG)
        label.image = image
        label.pack(padx=15, pady=15)

    def update_actions(self):
        if not hasattr(self, 'approve_button'):
            return
        item = self.selected_review()
        draft = self.drafts.get(self.selected_id, {}) if hasattr(self, 'drafts') else {}
        text = self.reply_value()
        self.reply_count.configure(text=f'{len(text)} / 600자', fg='#b34b37' if len(text) > 600 else MUTED)
        valid = bool(item and item.eligible() and draft.get('status') in {'ready', 'review'} and 1 <= len(text) <= 600 and self.display_version == draft.get('version'))
        selected_ai = self.jobs['ai'] and self.jobs['ai'][1] == self.selected_id
        selected_regen = self.pending_regen and self.pending_regen[0] == self.selected_id
        publishing = self.jobs['browser'] and self.jobs['browser'][0] == 'publish'
        locked = selected_ai or selected_regen or self.pending_approval or publishing
        self.approve_button.configure(state='normal' if valid and not locked else 'disabled',
                                      text='등록 확인 중…' if publishing else ('승인한 답글 등록 대기 중…' if self.pending_approval else '승인해서 올리기'))
        self.regen_button.configure(state='normal' if valid and not locked and not self.pending_regen else 'disabled',
                                   text='원문과 사진으로 다시 만드는 중…' if selected_ai or selected_regen else '다시 생성')
        selected_publish = publishing and self.jobs['browser'][1] == self.selected_id
        selected_approval = self.pending_approval and self.pending_approval[0] == self.selected_id
        if selected_ai or selected_regen or selected_publish or selected_approval:
            self.reply_text.widget.configure(state='disabled')
        elif valid:
            self.reply_text.widget.configure(state='normal')

    def approve(self):
        if str(self.approve_button.cget('state')) == 'disabled':
            return
        self.pending_approval = (self.selected_id, self.display_version, self.reply_value())
        self.status.set('승인한 답글 한 건을 등록합니다. 네이버의 최신 원문과 미답변 상태를 다시 확인합니다.')
        self.update_actions()

    def regenerate(self):
        if str(self.regen_button.cget('state')) == 'disabled':
            return
        self.pending_regen = (self.selected_id, self.display_version, self.reply_value())
        self.status.set('기존 사진·리뷰·지금 답글을 함께 검토해 더 나은 답글을 준비합니다.')
        self.update_actions()

    def show_previous(self, event=None):
        text = self.drafts.get(self.selected_id, {}).get('previous_reply')
        if text:
            self.show_text('이전 답글', text)

    def show_text(self, title, text):
        window = tk.Toplevel(self)
        window.title(title)
        window.geometry('760x560')
        window.configure(bg=WHITE)
        area = self.text_area(window, 20)
        area.pack(fill='both', expand=True, padx=20, pady=20)
        self.put_text(area, text)

    def open_settings(self):
        if self.settings_window and self.settings_window.winfo_exists():
            self.settings_window.lift()
            return
        window = tk.Toplevel(self)
        self.settings_window = window
        window.title('리뷰 스튜디오 · 설정과 기록')
        window.geometry('690x610')
        window.configure(bg=BG)
        area = tk.Frame(window, bg=BG, padx=26, pady=22)
        area.pack(fill='both', expand=True)
        self.label(area, '연결은 자동으로, 설정은 필요할 때만', 16, bold=True).pack(anchor='w', pady=(0, 16))
        for label, variable, choices in (('사용할 AI', self.provider, ['Ollama', 'OpenAI']), ('사진 모델', self.ollama_model, None),
                                        ('한국어 답글 모델', self.ollama_text_model, None), ('OpenAI 모델', self.model, None), ('OpenAI API 키', self.api_key, None)):
            row = tk.Frame(area, bg=BG)
            row.pack(fill='x', pady=7)
            self.label(row, label, width=17, anchor='w').pack(side='left')
            if choices:
                ttk.Combobox(row, textvariable=variable, values=choices, state='readonly').pack(side='left', fill='x', expand=True)
            else:
                ttk.Entry(row, textvariable=variable, show='•' if variable is self.api_key else '').pack(side='left', fill='x', expand=True)
        ttk.Button(area, text='설정 저장', command=self.save_settings).pack(anchor='e', pady=12)
        self.label(area, 'Ollama는 이 PC에서 사진과 답글을 처리합니다.\nOpenAI는 API 크레딧이 필요하며 리뷰·사진·기존 답글 예시가 전송됩니다.\n네이버 최초 로그인과 추가 인증은 열린 전용 Chrome에서 진행해주세요.', 10, MUTED, justify='left', wraplength=620).pack(anchor='w', pady=(4, 18))
        ttk.Button(area, text='수집한 기존 말투 분석 보기', command=lambda: self.show_text('기존 말투 분석', report(analyze(self.db.reviews(), self.db.meta('expected_total'))))).pack(fill='x', pady=5)
        ttk.Button(area, text='작업 기록 보기', command=lambda: self.show_text('작업 기록', '\n'.join(self.logs) or '아직 기록이 없습니다.')).pack(fill='x', pady=5)
        self.label(area, '앱을 열면 최근 리뷰를 자동으로 수집하고 초안을 준비합니다.\n승인 버튼을 누르기 전에는 답글을 등록하지 않습니다.', 10, GREEN, justify='left').pack(anchor='w', pady=(18, 0))

    def save_settings(self):
        if not self.ollama_model.get().strip() or not self.ollama_text_model.get().strip() or self.provider.get() not in {'Ollama', 'OpenAI'}:
            messagebox.showerror('설정 확인', 'AI 종류와 모델 이름을 확인해주세요.', parent=self.settings_window)
            return
        for key, value in (('ai_provider', self.provider.get()), ('openai_model', self.model.get().strip()),
                           ('ollama_model', self.ollama_model.get().strip()), ('ollama_text_model', self.ollama_text_model.get().strip())):
            self.db.meta(key, value)
        self.retry_at.clear()
        self.status.set('설정을 저장했습니다. 다음 생성부터 적용합니다.')
        self.refresh()

    def close(self):
        if self.closed:
            return
        self.closed = True
        for timer in self.tk.splitlist(self.tk.call('after', 'info')):
            self.after_cancel(timer)
        self.service.cancel.set()
        self.pending_approval = self.pending_regen = None
        self.browser_pool.submit(self.browser.close)
        self.browser_pool.shutdown(wait=False)
        self.ai_pool.shutdown(wait=False, cancel_futures=True)
        self.photo_pool.shutdown(wait=False, cancel_futures=True)
        self.destroy()


if __name__ == '__main__':
    App().mainloop()
