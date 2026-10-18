from __future__ import annotations

from datetime import timedelta
from threading import Event

from .analysis import analyze
from .domain import month_start, normalize, now_kst
from .generation import emoji_allocation


class ReviewService:
    def __init__(self, db, log=lambda message: None):
        self.db, self.log = db, log
        self.cancel = Event()

    def publish(self, browser, now=None):
        raise ValueError('일괄 자동 등록은 사용하지 않습니다. 각 답글을 확인하고 승인해서 올리기를 눌러주세요.')
