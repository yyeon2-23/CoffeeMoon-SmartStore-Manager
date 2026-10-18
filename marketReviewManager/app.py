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


if __name__ == '__main__':
    App().mainloop()
