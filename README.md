# CoffeeMoon 스마트스토어 운영 도구

네이버 스마트스토어 **커피문** 운영을 돕는 Windows 프로그램 3종입니다. 재고를 일괄로 바꾸고, 리뷰 답글을 AI로 준비해 사람이 승인한 것만 올리고, Notion에서 검수한 원고를 상세페이지에 안전하게 반영합니다.

| 항목 | 내용 |
|---|---|
| 기간 | 2026.10.01 ~ 2026.11.26 (2026.11.28 재고 예약 기능 이관) |
| 구성 | 독립 실행 프로그램 3개 (공통 앱·공통 DB로 묶이지 않음) |
| 연동 | 네이버 커머스 API, 스마트스토어 판매자센터(전용 Chrome), Notion API, Ollama(로컬 AI), OpenAI API(선택) |
| 원칙 | 사람의 확인과 승인 우선, 기본값은 시험 실행(dry-run), 실패 시 자동 재전송 금지 |

## 프로그램 구성

| 프로그램 | 하는 일 | 기술 스택 |
|---|---|---|
| [재고 관리](marketStockManager/) `marketStockManager` | 판매 중단 없이 재고만 0으로 바꿔 주문 차단, 재고 일괄 증가, 정해 둔 시각에 예약 실행 | Python 3.9+, Tkinter, requests, bcrypt, 네이버 커머스 API |
| [리뷰 스튜디오](marketReviewManager/) `marketReviewManager` | 리뷰 수집, 기존 판매자 말투 분석, 사진까지 읽는 답글 초안 생성, 사용자 승인 후 한 건씩 등록 | Python 3.11+, Tkinter, Playwright·Chrome, SQLite, Ollama(Qwen3-VL·Qwen3), OpenAI Responses API, httpx, Pillow |
| [상세페이지 동기화](marketIntroductionPageManager/) `marketIntroductionPageManager` | Notion에서 검수 완료된 원고를 상세페이지의 관리 영역에만 반영 | C#/.NET 10, WPF, SQLite, DPAPI, Serilog, BCrypt.Net, Notion API, 네이버 커머스 API, xUnit, Inno Setup |

```mermaid
flowchart LR
    U(["운영자"])
    U --> S["재고 관리<br/>Python · Tkinter"]
    U --> R["리뷰 스튜디오<br/>Python · Tkinter"]
    U --> D["상세페이지 동기화<br/>C# · WPF"]
    S -- "재고·전시 변경" --> NC[("네이버 커머스 API")]
    D -- "상세페이지 본문만 변경" --> NC
    R -- "리뷰 조회·답글 등록" --> SC["판매자센터<br/>전용 Chrome"]
    R -- "사진 관찰·답글 초안" --> AI["Ollama 로컬 모델<br/>또는 OpenAI"]
    N[("Notion 원고 DB")] -- "검수 완료 원고" --> D
```

## 재고 관리 — `marketStockManager`

제작이 밀릴 때 상품을 내리지 않고 재고만 0으로 바꿔 주문을 막고, 여유가 생기면 재고를 한 번에 늘립니다.

- 네이버 커머스 API 인증: `client_id`와 timestamp 기반 bcrypt 서명으로 토큰을 발급하고, 만료되면 갱신합니다.
- 상품 전체 정보를 조회한 뒤 재고 필드만 바꿔 저장하므로 전시 상태는 그대로 유지됩니다. 옵션 상품은 옵션 조합별 재고와 합계를 함께 맞춥니다.
- 예약 작업: 한국 시간 기준으로 예약을 저장하고, 5초마다 확인해 실행합니다. 60분이 지나도록 실행하지 못한 예약은 "놓침"으로 표시하고, 상품마다 최대 3회 시도합니다.
- 전시를 켜면서 재고를 0으로 만드는 작업은 한 번의 요청으로 먼저 시도하고, 거부되면 재고 0 → 전시 켜기 순서로 나눠 안전하게 처리합니다.
- 공인 IP 확인·복사 기능으로 네이버 API센터의 허용 IP 등록을 돕습니다. GUI 외에 `list`, `zero`, `increase`, `myip`, `schedule` 명령줄 도구도 제공합니다.

## 리뷰 스튜디오 — `marketReviewManager`

최근 1개월의 미답변 리뷰에 대해, 기존 판매자 답글의 말투를 따라 답글 초안을 만들고 사람이 승인한 것만 올립니다.

- 판매자센터 리뷰 상세창을 순서대로 따라가며 수집하고, 다른 스토어 화면이나 세션 만료가 감지되면 멈춥니다. 로그인은 CoffeeMoon 전용 Chrome 프로필에 보관해 다시 사용합니다.
- 기존 답글에서 이모지 사용률, 길이, 해요체/합니다체, 평점대별 표현을 분석해 생성에 반영합니다. AI가 만든 답글은 분석 표본에서 뺍니다.
- 기본 생성 방식은 로컬 Ollama입니다. `qwen3-vl:2b-instruct`가 사진을 관찰하고, `qwen3:4b-instruct-2507-q4_K_M`이 한국어 답글을 씁니다. 로컬 주소만 허용하고 클라우드 모델은 거부합니다.
- 불만, 누락, 안전 문제, 사진 확인 실패는 검토 대상으로 표시합니다. 연락처는 가리고, 근거 없는 주장이 있으면 걸러 냅니다.
- **자동·일괄 등록은 없습니다.** 사용자가 확인한 한 건만 등록합니다. 등록 직전에 원문과 미답변 상태를 다시 비교하고, 등록 후 재조회로 같은 내용이 저장됐는지 확인합니다. 등록 응답을 확인하지 못하면 자동으로 다시 보내지 않습니다.

## 상세페이지 동기화 — `marketIntroductionPageManager` (StoreSync)

Notion 표에서 "검수 완료 · 스토어 반영 요청" 상태인 원고만 골라 상세페이지에 반영하는 트레이 앱입니다.

- 상세페이지에서 앵커로 표시한 **관리 영역만** 원고로 바꿉니다. 관리 영역 밖이 외부에서 수정됐거나 앵커가 모호하면 중단합니다.
- 전체 상품 데이터를 비교해, 상세 본문 외에 가격·재고·옵션·상품명·대표 이미지가 바뀌는 요청은 보내기 전에 막습니다.
- 기본은 시험 실행(dry-run)이라 조회·백업·차이 확인만 합니다. 실제 반영 후에는 다시 조회해 본문과 이미지를 검증한 뒤에야 Notion을 "완료"로 바꿉니다.
- 반영 전 상품 전체를 백업하고, SQLite 작업 기록으로 중단된 반영을 복구합니다. 이미 반영됐는지 먼저 확인해 같은 요청을 두 번 보내지 않습니다.
- 인증정보는 Windows DPAPI로 암호화해 저장하고, 로그에서는 토큰과 시크릿을 가립니다. 원고는 허용된 태그와 주소만 남기는 HTML로 변환합니다.
- 5단계 설정 마법사, 60초 주기 확인, 수동 동기화·일시정지, 변경 내용 미리보기, Inno Setup 설치 프로그램과 GitHub Actions CI를 갖추고 있습니다.

## 실행 방법

| 프로그램 | 실행 | 자세한 안내 |
|---|---|---|
| 재고 관리 | `marketStockManager/config.json`에 API 키를 넣고 `run.bat` 실행 | [README](marketStockManager/README.md) |
| 리뷰 스튜디오 | Ollama 모델 2개를 받은 뒤 `run.bat` 실행 (Python 3.11+, Chrome 필요) | [README](marketReviewManager/README.md) |
| 상세페이지 동기화 | .NET 10 SDK로 빌드하거나 설치 프로그램 사용, 첫 실행 시 설정 마법사 진행 | [README_KO](marketIntroductionPageManager/README_KO.md), [설정 안내](marketIntroductionPageManager/docs/SETUP_KO.md) |

`marketStockManager/config.json`에는 자리표시 값만 들어 있습니다. 실제 키를 넣은 뒤에는 커밋하지 마세요. 필요하면 `git update-index --skip-worktree marketStockManager/config.json`으로 로컬 변경을 Git에서 제외할 수 있습니다.

## 테스트

| 프로그램 | 테스트 |
|---|---|
| 재고 관리 | `test_scheduler.py` 13개 (예약 시간, 중복 실행, 유예, 취소, 옵션 재고, 실패 재시도) |
| 리뷰 스튜디오 | `tests/` 58개 (수집, 문체, 분류, Ollama, 승인 절차, GUI). README에 전체 통과 기록이 있으며, 실제 게시 검증과는 별개입니다. |
| 상세페이지 동기화 | xUnit 테스트 메서드 208개 (Notion·네이버 모의 HTTP, HTML, 이미지, 서명, 스키마, 안전 가드, 반영·복구) |

## 저장소에 포함하지 않은 것

- 상세페이지 동기화의 빌드 결과물(`artifacts/publish/`): 빌드나 릴리스 workflow로 다시 만들 수 있습니다.
- 실행 중에 생기는 데이터: 리뷰 DB, 전용 Chrome 프로필, 예약 파일(`schedule.json`), 인증정보, 로그, 백업. 리뷰 스튜디오와 StoreSync는 이 데이터를 `%LOCALAPPDATA%` 아래에 저장합니다.

## 한계

- 실제 스마트스토어 운영 환경에서 하는 설치·반영 검증은 따로 필요합니다.
- 리뷰 수집과 답글 등록은 판매자센터 화면을 사용하므로, 네이버 화면 구조가 바뀌면 다시 맞춰야 합니다.
- 소형 로컬 모델은 사진 해석이나 표현이 틀릴 수 있어서, 검토 표시와 관찰 근거를 확인한 뒤 승인해야 합니다.
