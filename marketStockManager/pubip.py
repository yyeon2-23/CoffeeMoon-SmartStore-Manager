# -*- coding: utf-8 -*-
"""현재 인터넷 요청이 나가는 공인 IP를 조회하는 공용 유틸."""

import requests

IP_SERVICES = (
    "https://api.ipify.org",
    "https://ifconfig.me/ip",
    "https://ipv4.icanhazip.com",
)


def get_public_ip(timeout=10):
    """공인 IPv4 주소 문자열을 반환. 실패 시 None."""
    for url in IP_SERVICES:
        try:
            r = requests.get(url, timeout=timeout)
            if r.status_code == 200 and r.text.strip():
                return r.text.strip()
        except requests.RequestException:
            continue
    return None
