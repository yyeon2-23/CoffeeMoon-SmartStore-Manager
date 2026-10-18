"""Visible UI adapter. No private Naver endpoints, cookies from other profiles, or guessed selectors."""
from __future__ import annotations

import json
import re
import time
from pathlib import Path
from urllib.parse import urlsplit

from .domain import Review, month_start, normalize, now_kst

PICKER = r"""async ({label, rootSelector, repeat}) => {
  const root = rootSelector ? document.querySelector(rootSelector) : document.body;
  if (!root) throw new Error('기준 리뷰 행을 찾지 못했습니다.');
  return await new Promise(resolve => {
    const panel = document.createElement('div');
    Object.assign(panel.style, {position:'fixed',top:'12px',right:'12px',zIndex:'2147483647',background:'#102e2b',color:'white',padding:'20px',borderRadius:'12px',font:'15px sans-serif',width:'330px',boxShadow:'0 8px 40px #0005'});
    const title = document.createElement('strong'); title.textContent=label; panel.append(title);
    const help=document.createElement('p'); help.textContent='대상 요소를 클릭하세요. 필요하면 상위 요소를 선택한 뒤 확정하세요.'; panel.append(help);
    const preview=document.createElement('p'); panel.append(preview);
    let selected=null, previous='';
    const restore=()=>{if(selected) selected.style.outline=previous;};
    const select=el=>{restore();selected=el;previous=el.style.outline;el.style.outline='3px solid #00bf91';preview.textContent=el.tagName+' · '+(el.innerText||el.getAttribute('aria-label')||el.getAttribute('src')||'').slice(0,100);};
    let timer;
    const finish=value=>{clearTimeout(timer);restore();document.removeEventListener('click',handler,true);panel.remove();resolve(value);};
    function segment(el, positional=true) {
      const tag=el.tagName.toLowerCase();
      if(!positional) {
        const classes=[...el.classList].filter(x=>!/active|selected|hover|focus|odd|even|ng-|^is-/.test(x));
        return tag+classes.map(c=>'.'+CSS.escape(c)).join('');
      }
      const siblings=[...el.parentElement.children].filter(x=>x.tagName===el.tagName);
      return tag+(siblings.length>1?':nth-of-type('+(siblings.indexOf(el)+1)+')':'');
    }
    function path(el, stop) {
      const parts=[];
      while(el && el!==stop && el!==document.documentElement) {
        if(!stop && el.id){parts.unshift('#'+CSS.escape(el.id));break;}
        parts.unshift(segment(el));el=el.parentElement;
      }
      return parts.join(' > ');
    }
    const button=(name, fn)=>{const b=document.createElement('button');b.textContent=name;Object.assign(b.style,{padding:'8px',marginRight:'6px',marginTop:'8px',cursor:'pointer'});b.onclick=fn;panel.append(b);};
    button('상위 요소',()=>{if(selected && selected.parentElement && selected.parentElement!==document.body && (selected!==root || !rootSelector)) select(selected.parentElement);});
    button('선택 확정',()=>{
      if(!selected)return;
      if(repeat)finish(path(selected.parentElement,null)+' > '+segment(selected,false));
      else finish(selected===root?':scope':path(selected,rootSelector?root:null));
    });
    button('취소',()=>finish(null));
    function handler(event){
      if(panel.contains(event.target))return;
      event.preventDefault();event.stopImmediatePropagation();
      if(root.contains(event.target))select(event.target);
    }
    document.body.append(panel);document.addEventListener('click',handler,true);
    timer=setTimeout(()=>finish(null),180000);
  });
}"""


class BrowserAdapter:
    def __init__(self, folder: Path, log=lambda message: None):
        self.folder, self.log = folder, log
        self.profile_dir = folder / "chrome-profile"
        self.pw = self.browser = self.context = self.page = None
        self.mapping_file = folder / "browser_mapping.json"
        self.mapping = json.loads(self.mapping_file.read_text("utf-8")) if self.mapping_file.exists() else {}

    def open(self):
        from playwright.sync_api import Error, sync_playwright
        if self.page and not self.page.is_closed():
            return
        self.close()
        self.profile_dir.mkdir(parents=True, exist_ok=True)
        try:
            self.pw = sync_playwright().start()
            self.context = self.pw.chromium.launch_persistent_context(
                user_data_dir=str(self.profile_dir), channel="chrome", headless=False,
                locale="ko-KR", timezone_id="Asia/Seoul",
            )
            self.browser = self.context.browser
            self.page = self.context.pages[0] if self.context.pages else self.context.new_page()
        except Error:
            self.close()
            raise ValueError("전용 Chrome을 열지 못했습니다. 다른 리뷰 스튜디오의 전용 Chrome이 열려 있다면 닫고 다시 연결하세요. Chrome 설치 상태도 확인하세요.") from None
        self.page.set_default_timeout(15000)
        start, end = month_start(), now_kst()
        self.page.goto(f"https://sell.smartstore.naver.com/#/review/search?fromDate={start:%Y.%m.%d}&toDate={end:%Y.%m.%d}")
        self.log("로그인 상태를 보관하는 전용 Chrome을 열었습니다. 저장된 로그인이 유효하면 그대로 사용합니다. 처음이거나 로그인이 만료된 경우에만 Chrome에서 로그인하세요.")

    def close(self):
        context, pw = self.context, self.pw
        self.pw = self.browser = self.context = self.page = None
        try:
            if context:
                context.close()
        finally:
            if pw:
                pw.stop()

    def guard(self, require_mapping=True):
        if not self.page or self.page.is_closed():
            self.open()
        if urlsplit(self.page.url).hostname != "sell.smartstore.naver.com" or "/review/" not in self.page.url:
            raise ValueError("전용 Chrome에서 판매자센터 리뷰 관리 화면을 열어주세요. 최초 로그인 또는 세션 만료 시에만 직접 로그인이 필요합니다.")
        if not require_mapping:
            return
        if not self.mapping.get("row") or not self.mapping.get("store"):
            raise ValueError("먼저 화면 연결 설정을 완료하세요.")
        store = self.page.locator(self.mapping["store"])
        if store.count() != 1 or normalize(store.inner_text()) != self.mapping["store_text"]:
            raise ValueError("스토어 표시가 달라졌습니다. 다른 계정에서는 실행하지 않습니다.")
        if not any(word in normalize(store.inner_text()).lower().replace(" ", "") for word in ("coffeemoon", "커피문")):
            raise ValueError("커피문 스토어를 확인할 수 없습니다.")

    def pick(self, label: str, root_selector=None, repeat=False):
        self.guard(False)
        self.log(f"Chrome에서 선택: {label}")
        value = self.page.evaluate(PICKER, {"label": label, "rootSelector": root_selector, "repeat": repeat})
        if not value:
            raise ValueError("화면 연결 설정을 취소했습니다.")
        return value

    def calibrate_list(self):
        result = dict(self.mapping)
        result["store"] = self.pick("스토어 이름이 표시된 요소 (커피문)")
        store = self.page.locator(result["store"])
        if store.count() != 1:
            raise ValueError("스토어 이름은 하나만 선택해야 합니다.")
        result["store_text"] = normalize(store.inner_text())
        if not any(w in result["store_text"].lower().replace(" ", "") for w in ("coffeemoon", "커피문")):
            raise ValueError("커피문 스토어 이름을 선택하세요.")
        result["row"] = self.pick("리뷰 한 건 전체를 감싸는 행/카드 (상위 요소 버튼 이용)", repeat=True)
        if not self.page.locator(result["row"]).count():
            raise ValueError("리뷰 행을 찾지 못했습니다.")
        for field, label in (("id", "고유 리뷰번호 값"), ("created_at", "리뷰 작성일 값"), ("rating", "리뷰 평점 숫자"), ("text", "리뷰 본문 전체"), ("product", "상품명"), ("reply", "판매자 답글 내용 셀 (미답변이면 빈 셀)"), ("open_reply", "답글 작성 버튼")):
            result[field] = self.pick(label, result["row"])
        previous_mapping = self.mapping
        self.mapping = result
        try:
            sample = self.collect_visible()
        except Exception:
            self.mapping = previous_mapping
            raise
        if not sample:
            raise ValueError("읽을 리뷰가 없습니다.")
        self.save_mapping()
        self.log(f"리뷰 {len(sample)}건 읽기 연결 확인. 현재 화면을 수집한 뒤 원문·답글 열이 맞는지 확인하세요.")

    def calibrate_next(self):
        self.mapping["next"] = self.pick("바로 다음 한 페이지로 이동하는 버튼 (다음 10페이지 버튼 제외)")
        self.save_mapping()

    def calibrate_editor(self):
        self.guard()
        result = dict(self.mapping)
        result["editor_root"] = self.pick("열린 답글 편집창 전체 (리뷰번호와 입력칸을 함께 포함하는 영역)")
        result["editor_id"] = self.pick("편집창 안의 고유 리뷰번호 값", result["editor_root"])
        result["editor_input"] = self.pick("답글 입력칸", result["editor_root"])
        result["editor_submit"] = self.pick("답글 등록 버튼 (선택만 하고 등록하지 않습니다)", result["editor_root"])
        self.mapping = result
        self.save_mapping()
        self.log("편집창 연결을 저장했습니다. 열린 편집창은 직접 취소한 뒤 실행하세요.")

    def save_mapping(self):
        self.mapping_file.write_text(json.dumps(self.mapping, ensure_ascii=False, indent=2), encoding="utf-8")

    def field(self, row, name):
        locator = row if self.mapping[name] == ":scope" else row.locator(self.mapping[name])
        if locator.count() != 1:
            raise ValueError(f"{name} 항목이 한 개가 아닙니다. 화면 연결 설정을 다시 확인하세요.")
        return locator

    def read_row(self, row) -> Review:
        values = {name: self.field(row, name).inner_text().strip() for name in ("id", "created_at", "rating", "text", "product", "reply")}
        if not re.fullmatch(r"[A-Za-z0-9_-]+", values["id"]):
            raise ValueError("리뷰번호 값만 선택하세요. 전체 셀의 라벨이 포함되면 등록할 수 없습니다.")
        rating = re.fullmatch(r"([1-5])(?:\.0)?(?:\s*점)?", values["rating"])
        if not rating:
            raise ValueError("평점 숫자 셀을 선택하세요.")
        values["rating"] = int(rating[1])
        # Text content may contain <img>; photos elsewhere in the row require an explicit scope mapping.
        photo_scope = self.field(row, "photos") if self.mapping.get("photos") else self.field(row, "text")
        images = photo_scope.locator("img").evaluate_all("els => els.map(e=>e.currentSrc||e.src).filter(Boolean)")
        values["images"] = list(dict.fromkeys(images))
        if values["reply"] in {"미답변", "미등록", "답글 없음", "-"}:
            values["reply"] = ""
        return Review(**values)

    def calibrate_photos(self):
        self.mapping["photos"] = self.pick("리뷰 사진만 포함하는 영역 (상품 대표 이미지 제외)", self.mapping.get("row"))
        self.save_mapping()

    def collect_visible(self) -> list[Review]:
        self.guard()
        rows = self.page.locator(self.mapping["row"])
        data = [self.read_row(rows.nth(i)) for i in range(rows.count())]
        ids = [r.id for r in data]
        if len(set(ids)) != len(ids):
            raise ValueError("리뷰번호가 중복됩니다. 행/리뷰번호 연결을 확인하세요.")
        return data

    def next_page(self, previous_ids: set[str]) -> bool:
        self.guard()
        if not self.mapping.get("next"):
            return False
        locator = self.page.locator(self.mapping["next"])
        if locator.count() != 1:
            raise ValueError("다음 페이지 버튼을 확인할 수 없습니다. 전체 수집으로 간주하지 않습니다.")
        disabled = locator.evaluate("el => el.disabled || el.getAttribute('aria-disabled')==='true' || !!el.closest('.disabled,[aria-disabled=true]')")
        if disabled:
            return False
        locator.click()
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            self.page.wait_for_timeout(300)
            try:
                items = self.collect_visible()
                if items and {r.id for r in items} != previous_ids:
                    return True
            except ValueError:
                pass
        raise ValueError("페이지 전환을 확인하지 못했습니다. 수집을 중단했습니다.")

    def collect(self, consume, cancel, all_pages=False):
        seen, pages = set(), 0
        while not cancel.is_set():
            data = self.collect_visible()
            ids = {r.id for r in data}
            if seen & ids:
                raise ValueError("반복 페이지/중복 리뷰를 감지했습니다. 다음 페이지 연결을 확인하세요.")
            consume(data)
            seen.update(ids)
            pages += 1
            self.log(f"{pages}페이지 · 누적 {len(seen)}건 수집")
            if not all_pages or not data or not self.next_page(ids):
                break
            if pages >= 10000:
                raise ValueError("수집 페이지 상한에 도달했습니다.")
        return {"collected": len(seen), "pages": pages, "cancelled": cancel.is_set(), "scope": "current_query_only"}

    def find_row(self, review_id):
        self.guard()
        rows = self.page.locator(self.mapping["row"])
        matches = [rows.nth(i) for i in range(rows.count()) if self.field(rows.nth(i), "id").inner_text().strip() == review_id]
        if len(matches) != 1:
            raise ValueError("대상 리뷰를 한 건으로 특정할 수 없습니다.")
        return matches[0]

    def publish_one(self, expected: Review, reply: str) -> Review:
        self.guard()
        if not all(self.mapping.get(k) for k in ("editor_root", "editor_id", "editor_input", "editor_submit")):
            raise ValueError("답글 편집창 연결 설정이 필요합니다.")
        row = self.find_row(expected.id)
        current = self.read_row(row)
        if current.fingerprint() != expected.fingerprint() or not current.eligible():
            raise ValueError("리뷰가 변경됐거나 최근 1개월 미답변이 아닙니다.")
        self.field(row, "open_reply").click()
        editor = self.page.locator(self.mapping["editor_root"])
        editor.wait_for(state="visible")
        identity = editor.locator(self.mapping["editor_id"])
        if identity.count() != 1 or identity.inner_text().strip() != expected.id:
            raise ValueError("편집창의 리뷰번호가 일치하지 않습니다.")
        field = editor.locator(self.mapping["editor_input"])
        if field.count() != 1 or field.input_value().strip():
            raise ValueError("답글 입력칸이 비어 있지 않습니다.")
        field.fill(reply)
        self.guard()
        if identity.inner_text().strip() != expected.id or field.input_value() != reply:
            raise ValueError("등록 직전 대상/내용이 달라졌습니다.")
        submit = editor.locator(self.mapping["editor_submit"])
        if submit.count() != 1:
            raise ValueError("등록 버튼을 하나로 특정할 수 없습니다.")
        submit.click()
        # No automatic handling of unexpected confirms, login screens, or captchas.
        self.page.wait_for_function(
            "({rows,idField,replyField,id,text}) => [...document.querySelectorAll(rows)].some(r => (r.querySelector(idField)?.innerText||'').trim()===id && (r.querySelector(replyField)?.innerText||'').replace(/\\s+/g,' ').trim()===text)",
            arg={"rows": self.mapping["row"], "idField": self.mapping["id"], "replyField": self.mapping["reply"], "id": expected.id, "text": normalize(reply)}, timeout=15000,
        )
        self.page.reload(wait_until="domcontentloaded")
        self.page.locator(self.mapping["row"]).first.wait_for(state="visible")
        verified = self.read_row(self.find_row(expected.id))
        if normalize(verified.reply) != normalize(reply):
            raise ValueError("새로고침 후 실제 등록 내용을 확인하지 못했습니다.")
        return verified
