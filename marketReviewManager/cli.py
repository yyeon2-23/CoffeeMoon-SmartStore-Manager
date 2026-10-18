import argparse
import json
from pathlib import Path

from review_manager.analysis import analyze, report
from review_manager.importer import load_reviews
from review_manager.storage import Database, data_dir


def main():
    parser = argparse.ArgumentParser(description="커피문 리뷰 데이터 가져오기·분석 (등록은 GUI에서 실행)")
    commands = parser.add_subparsers(dest="command", required=True)
    importer = commands.add_parser("import", help="CSV/JSON/TSV 누적 가져오기")
    importer.add_argument("file", type=Path)
    analyzer = commands.add_parser("analyze", help="수집된 전체 리뷰의 기존 판매자 답글 분석")
    analyzer.add_argument("--expected-total", type=int)
    analyzer.add_argument("--output", type=Path)
    commands.add_parser("status", help="저장된 건수 확인")
    args = parser.parse_args()
    db = Database(data_dir() / "reviews.sqlite3")
    if args.command == "import":
        print(f"{db.save_reviews(load_reviews(args.file))}건을 가져왔습니다.")
    elif args.command == "analyze":
        if args.expected_total is not None:
            if args.expected_total <= 0:
                parser.error("--expected-total은 양의 정수여야 합니다.")
            db.meta("expected_total", args.expected_total)
        text = report(analyze(db.reviews(), db.meta("expected_total")))
        if args.output:
            args.output.write_text(text, encoding="utf-8-sig")
            print(f"보고서 저장: {args.output}")
        else:
            print(text)
    else:
        reviews = db.reviews()
        print(json.dumps({"reviews": len(reviews), "human_replies": sum(bool(r.reply) and r.reply_source == "human" for r in reviews), "unanswered_last_month": sum(r.eligible() for r in reviews), "drafts": len(db.drafts())}, ensure_ascii=False))


if __name__ == "__main__":
    main()
