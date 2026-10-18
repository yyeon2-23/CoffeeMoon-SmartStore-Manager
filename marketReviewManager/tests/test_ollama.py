import base64
import io
import json
import unittest
from unittest.mock import patch

import httpx
from PIL import Image

from review_manager.analysis import analyze
from review_manager.domain import Review
from review_manager.ollama_generation import MAX_IMAGE_BYTES, OllamaGenerator, download_image


def review(**kwargs):
    return Review(**{"id": "local-test", "created_at": "2026-10-15", "rating": 5,
                     "text": "포장이 예뻐요", **kwargs})


def plan(**kwargs):
    return {"reply": "예쁘게 봐주셔서 감사해요.", "topics": ["포장"],
            "text_evidence": ["포장이 예뻐요"], "visual_observations": ["하얀 상자"],
            "image_text_consistent": True, "confidence": 0.95, "needs_human": False,
            "reasons": [], **kwargs}


class OllamaTests(unittest.TestCase):
    def setUp(self):
        self.history = [review(id="old", reply="감사해요 😊")]
        self.profile = analyze(self.history)
        self.requests = []

    def generator(self, *, capabilities=None, body=None, image_loader=lambda url: "aW1hZ2U=", remote=False, clear=True):
        def handle(request):
            self.requests.append(request)
            if request.url.path == "/api/show":
                return httpx.Response(200, json={"capabilities": capabilities if capabilities is not None else ["vision", "completion"],
                                                 **({"remote_host": "https://ollama.com"} if remote else {})})
            if any(message.get("images") for message in json.loads(request.content).get("messages", [])):
                return httpx.Response(200, json={"done": True, "done_reason": "stop", "message": {
                    "content": json.dumps({"description": "A white box on a table.", "clear": clear})}})
            return httpx.Response(200, json=body if body is not None else {
                "done": True, "done_reason": "stop", "message": {"content": json.dumps(plan())}})
        return OllamaGenerator(transport=httpx.MockTransport(handle), image_loader=image_loader)

    def generate(self, generator, item=None):
        return generator.generate(item or review(images=["https://phinf.pstatic.net/a.jpg"]),
                                  self.history, self.profile, True)

    def test_local_request_contains_inline_images_and_schema_without_credentials(self):
        result = self.generate(self.generator())
        request = next(r for r in self.requests if r.url.path == "/api/chat")
        body = json.loads(request.content)
        self.assertEqual(request.url.host, "127.0.0.1")
        self.assertNotIn("authorization", request.headers)
        self.assertEqual(body["messages"][1]["images"], ["aW1hZ2U="])
        self.assertEqual(body["format"]["type"], "object")
        self.assertFalse(body["stream"])
        self.assertEqual(result["provider"], "ollama")
        self.assertEqual(result["image_count"], 1)
        self.assertFalse(result["needs_human"])
        text_request = json.loads(self.requests[-1].content)
        self.assertNotIn("images", text_request["messages"][1])
        self.assertIn("A white box on a table.", text_request["messages"][1]["content"])
        self.assertEqual(result["visual_observations"], ["A white box on a table."])

    def test_unclear_vision_result_overrides_confident_reply(self):
        result = self.generate(self.generator(clear=False))
        self.assertTrue(result["needs_human"])
        self.assertEqual(result["emoji_count"], 0)
        self.assertIn("사진의 주요 내용을 명확하게 확인하지 못함", result["reasons"])

    def test_text_only_or_cloud_model_is_rejected_before_photo_download(self):
        def forbidden(url):
            self.fail("Images must not be fetched for an unsupported model")
        for generator in (self.generator(capabilities=["completion"], image_loader=forbidden),
                          self.generator(capabilities=["completion", "vision", "thinking"], image_loader=forbidden),
                          self.generator(remote=True, image_loader=forbidden)):
            with self.assertRaises(ValueError):
                self.generate(generator)

    def test_download_failure_stays_under_review(self):
        def fail(url):
            raise httpx.ConnectError("unavailable")
        result = self.generate(self.generator(image_loader=fail))
        self.assertTrue(result["needs_human"])
        self.assertEqual(result["image_count"], 0)
        self.assertEqual(result["emoji_count"], 0)
        self.assertIn("사진 다운로드 실패 · 원본 확인 필요", result["reasons"])

    def test_all_photos_included_and_missing_delivery_stays_under_review(self):
        item = review(images=[f"https://phinf.pstatic.net/{i}.jpg" for i in range(5)])
        result = self.generate(self.generator(), item)
        self.assertEqual(result["image_count"], 5)
        self.assertFalse(result["needs_human"])
        result = self.generate(self.generator(), review(text="한가지만 안오구 나머지들 잘도착했습니다"))
        self.assertTrue(result["needs_human"])
        self.assertEqual(result["emoji_count"], 0)

    def test_regeneration_rechecks_every_photo_and_includes_prior_reply(self):
        loaded = []
        source = review(images=[f'https://phinf.pstatic.net/{i}.jpg' for i in range(5)])
        generator = self.generator(image_loader=lambda u: loaded.append(u) or 'aW1hZ2U=')
        generator.generate(source, self.history, self.profile, False,
                           previous_reply='이전 답글입니다.', revision_reasons=['너무 딱딱함'])
        self.assertEqual(loaded, source.images)
        chats = [json.loads(r.content) for r in self.requests if r.url.path == '/api/chat']
        for photo_request in chats[:-1]:
            self.assertIn(source.text, photo_request['messages'][1]['content'])
            self.assertIn('이전 답글입니다.', photo_request['messages'][1]['content'])
            self.assertTrue(photo_request['messages'][1]['images'])
        data = json.loads(chats[-1]['messages'][1]['content'])
        self.assertEqual(data['review'], source.text)
        self.assertEqual(data['revision']['previous_reply'], '이전 답글입니다.')
        self.assertEqual(data['revision']['issues'], ['너무 딱딱함'])
        self.assertEqual(len(data['photo_observations']), 5)

    def test_incomplete_invalid_and_truncated_output_cannot_be_saved(self):
        for body in ({"done": False}, {"done": True, "done_reason": "length", "message": {"content": json.dumps(plan())}},
                     {"done": True, "done_reason": "stop", "message": {"content": "not JSON"}},
                     {"done": True, "done_reason": "stop", "message": {"content": "[]"}}):
            with self.subTest(body=body), self.assertRaises(ValueError):
                self.generate(self.generator(body=body))


class ImageDownloadTests(unittest.TestCase):
    def download(self, handler):
        client = httpx.Client(transport=httpx.MockTransport(handler))
        with patch("review_manager.ollama_generation.httpx.Client", return_value=client):
            return download_image("https://phinf.pstatic.net/photo.jpg")

    def test_redirect_to_unapproved_host_is_never_fetched(self):
        calls = []
        def handle(request):
            calls.append(str(request.url))
            return httpx.Response(302, headers={"location": "https://example.org/photo.jpg"})
        with self.assertRaises(ValueError):
            self.download(handle)
        self.assertEqual(len(calls), 1)

    def test_html_response_is_not_passed_as_an_image(self):
        with self.assertRaises(ValueError):
            self.download(lambda request: httpx.Response(200, content=b"<html>Login required</html>"))

    def test_real_image_bytes_encoded_and_size_limit_enforced(self):
        output = io.BytesIO()
        Image.new("RGB", (1600, 800), "red").save(output, format="PNG")
        encoded = self.download(lambda request: httpx.Response(200, content=output.getvalue()))
        with Image.open(io.BytesIO(base64.b64decode(encoded))) as normalized:
            self.assertEqual(normalized.size, (1024, 512))
            self.assertEqual(normalized.format, "JPEG")
        with self.assertRaises(ValueError):
            self.download(lambda request: httpx.Response(200, content=b"x" * (MAX_IMAGE_BYTES + 1)))


if __name__ == "__main__":
    unittest.main()
