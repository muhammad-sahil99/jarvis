import json
import tempfile
import unittest
from pathlib import Path

from jarvis_ai.config import ConfigStore
from jarvis_ai.providers import HttpTransport, HttpResponse, ProviderError, ProviderService
from jarvis_ai.quota import QuotaTracker


class Clock:
    def __init__(self, now=1_800_000_000.0):
        self.now = now

    def __call__(self):
        return self.now

    def advance(self, seconds):
        self.now += seconds


class FakeTransport(HttpTransport):
    def __init__(self, handler):
        self.handler = handler
        self.calls = []

    def request(self, method, url, headers=None, json_body=None, timeout=60.0):
        self.calls.append({"method": method, "url": url, "headers": dict(headers or {}), "body": json_body})
        return self.handler(method, url, dict(headers or {}), json_body)


def ok(payload, headers=None, status=200):
    return HttpResponse(status, headers or {}, payload, json.dumps(payload))


class ProviderTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.home = Path(self.tmp.name)
        self.store = ConfigStore(self.home)
        self.clock = Clock()
        self.tracker = QuotaTracker(self.home / "quota_state.json", clock=self.clock)

    def tearDown(self):
        self.tmp.cleanup()

    def service(self, handler):
        transport = FakeTransport(handler)
        svc = ProviderService(self.store, transport=transport, tracker=self.tracker, clock=self.clock)
        return svc, transport

    def test_keys_are_multiple_redacted_and_never_in_status(self):
        svc, _ = self.service(lambda *a: ok({}))
        svc.add_key("openai", "sk-first-secret-value", "primary")
        cfg = svc.add_key("openai", "sk-second-secret-value", "backup")
        svc.add_key("openai", "sk-first-secret-value", "duplicate")
        p = next(x for x in cfg["providers"] if x["id"] == "openai")
        self.assertEqual(len(p["keys"]), 2)
        text = json.dumps(svc.list_redacted())
        self.assertNotIn("sk-first-secret-value", text)
        self.assertNotIn("sk-second-secret-value", text)
        self.assertTrue(all("hint" in k for k in p["keys"]))
        self.assertEqual(self.store.path.stat().st_mode & 0o777, 0o600)
        with self.assertRaises(ProviderError):
            svc.add_key("openai", "bad key with spaces")

    def test_freellmapi_introspection_uses_url_key_and_models_path(self):
        svc, transport = self.service(lambda m, u, h, b: ok({"data": [{"id": "fast-1"}, {"id": "vision-vl"}, {"id": "fast-1"}]}))
        svc.configure("freellmapi", {"base_url": "https://llm.example.test/v1", "models_path": "/catalog"})
        with self.assertRaises(ProviderError) as ctx:
            svc.introspect("freellmapi")
        self.assertEqual(ctx.exception.code, "no_key")
        svc.add_key("freellmapi", "free-key-123456")
        cfg = svc.introspect("freellmapi")
        p = next(x for x in cfg["providers"] if x["id"] == "freellmapi")
        self.assertEqual(p["models"], ["fast-1", "vision-vl"])
        call = transport.calls[-1]
        self.assertEqual(call["method"], "GET")
        self.assertEqual(call["url"], "https://llm.example.test/v1/catalog")
        self.assertEqual(call["headers"]["Authorization"], "Bearer free-key-123456")

    def test_base_url_must_be_https_or_localhost(self):
        svc, _ = self.service(lambda *a: ok({}))
        with self.assertRaises(ProviderError):
            svc.configure("openai", {"base_url": "http://evil.example"})
        svc.configure("ollama", {"base_url": "http://127.0.0.1:11434/v1"})

    def test_freellmapi_429_on_first_key_falls_to_second_key(self):
        calls = {"n": 0}

        def handler(method, url, headers, body):
            calls["n"] += 1
            if calls["n"] == 1:
                return ok({"error": {"message": "Too many requests"}}, {"Retry-After": "30"}, 429)
            return ok({"choices": [{"message": {"content": "hello from backup"}}], "usage": {"prompt_tokens": 10, "completion_tokens": 3}}, {"x-ratelimit-remaining-requests": "9"})

        svc, transport = self.service(handler)
        svc.configure("freellmapi", {"base_url": "https://free.example/v1", "models": ["fast-1"]})
        svc.add_key("freellmapi", "first-key-0001")
        svc.add_key("freellmapi", "second-key-0002")
        result = svc.chat({"messages": [{"role": "user", "content": "hi"}], "max_tokens": 20})
        self.assertEqual(result["content"], "hello from backup")
        self.assertEqual(result["model"], "fast-1")
        self.assertEqual(len(result["attempts"]), 2)
        self.assertEqual(result["attempts"][0]["error"], "rate_limit")
        self.assertFalse(result["attempts"][0]["ok"])
        # First key tried once, second key tried next; never retried in a loop.
        self.assertEqual(len(transport.calls), 2)
        rows = svc.quota()
        cooled = [r for r in rows if r["provider_id"] == "freellmapi" and r["cooldown_until"] > self.clock.now]
        self.assertEqual(len(cooled), 1)
        self.assertEqual(cooled[0]["cooldown_reason"], "rate_limit")
        # The next call goes straight to the healthy key.
        calls["n"] = 10
        second = svc.chat({"messages": [{"role": "user", "content": "again"}], "max_tokens": 20})
        self.assertEqual(second["content"], "hello from backup")
        self.assertEqual(len(second["attempts"]), 1)

    def test_all_keys_exhausted_marks_cooldown_then_recovers_after_clock(self):
        state = {"fail": True}

        def handler(method, url, headers, body):
            if state["fail"]:
                return ok({"error": {"message": "Rate limit"}}, {"Retry-After": "30"}, 429)
            return ok({"choices": [{"message": {"content": "back"}}], "usage": {"prompt_tokens": 5, "completion_tokens": 1}})

        svc, _ = self.service(handler)
        svc.configure("freellmapi", {"base_url": "https://free.example/v1", "models": ["fast-1"]})
        svc.add_key("freellmapi", "first-key-0001")
        svc.add_key("freellmapi", "second-key-0002")
        with self.assertRaises(ProviderError) as ctx:
            svc.chat({"messages": [{"role": "user", "content": "hi"}]})
        self.assertEqual(ctx.exception.code, "rate_limit")
        with self.assertRaises(ProviderError) as ctx:
            svc.chat({"messages": [{"role": "user", "content": "hi"}]})
        self.assertEqual(ctx.exception.code, "no_route")
        state["fail"] = False
        self.clock.advance(31)
        result = svc.chat({"messages": [{"role": "user", "content": "hi"}]})
        self.assertEqual(result["content"], "back")

    def test_header_remaining_zero_routes_around_provider_without_manual_quota(self):
        def handler(method, url, headers, body):
            if "free.example" in url:
                return ok({"choices": [{"message": {"content": "free"}}], "usage": {}}, {"x-ratelimit-remaining-requests": "0"})
            return ok({"choices": [{"message": {"content": "paid direct"}}], "usage": {"prompt_tokens": 4, "completion_tokens": 2}})

        svc, transport = self.service(handler)
        svc.configure("freellmapi", {"base_url": "https://free.example/v1", "models": ["fast-1"]})
        svc.add_key("freellmapi", "free-key-123456")
        svc.add_key("openai", "sk-openai-123456")
        svc.configure("openai", {"models": ["gpt-4.1-mini"]})
        first = svc.chat({"messages": [{"role": "user", "content": "hi"}]})
        self.assertEqual(first["provider_id"], "freellmapi")
        second = svc.chat({"messages": [{"role": "user", "content": "hi"}]})
        self.assertEqual(second["provider_id"], "openai")
        self.assertEqual(second["content"], "paid direct")
        self.assertTrue(second["attempts"][0]["ok"])
        # No manual limit was needed: freellmapi had no limits configured.
        free_rows = [r for r in svc.quota() if r["provider_id"] == "freellmapi"]
        self.assertTrue(all(r["limit_requests"] is None and r["limit_tokens"] is None for r in free_rows))

    def test_vision_requirement_skips_text_only_model(self):
        def handler(method, url, headers, body):
            return ok({"choices": [{"message": {"content": body["model"]}}], "usage": {}})

        svc, _ = self.service(handler)
        svc.configure("freellmapi", {"base_url": "https://free.example/v1", "models": ["plain-text"], "model_info": {"plain-text": {"vision": False}}})
        svc.add_key("freellmapi", "free-key-123456")
        svc.add_key("openai", "sk-openai-123456")
        svc.configure("openai", {"models": ["gpt-4o"], "model_info": {"gpt-4o": {"vision": True}}})
        # The text-only freellmapi model is skipped and the vision request uses OpenAI.
        result = svc.chat({"messages": [{"role": "user", "content": "look"}], "needs": {"vision": True}})
        self.assertEqual((result["provider_id"], result["model"]), ("openai", "gpt-4o"))
        cands = svc.candidates({"messages": [{"role": "user", "content": "look"}], "needs": {"vision": True}})
        self.assertEqual([(c["provider"]["id"], c["model"]) for c in cands], [("openai", "gpt-4o")])
        # With no vision-capable model ready, the error is explicit.
        svc.configure("openai", {"enabled": False})
        with self.assertRaises(ProviderError) as ctx:
            svc.chat({"messages": [{"role": "user", "content": "look"}], "needs": {"vision": True}})
        self.assertEqual(ctx.exception.code, "no_route")

    def test_no_provider_gives_actionable_error(self):
        svc, _ = self.service(lambda *a: ok({}))
        with self.assertRaises(ProviderError) as ctx:
            svc.chat({"messages": [{"role": "user", "content": "hi"}]})
        self.assertEqual(ctx.exception.code, "no_provider")
        self.assertIn("Models", ctx.exception.message)

    def test_anthropic_gemini_and_openai_adapters(self):
        seen = []

        def handler(method, url, headers, body):
            seen.append((url, headers, body))
            if ":generateContent" in url:
                return ok({"candidates": [{"content": {"parts": [{"text": "gemini says hi"}]}}], "usageMetadata": {"promptTokenCount": 7, "candidatesTokenCount": 2}})
            if url.endswith("/messages"):
                return ok({"content": [{"type": "text", "text": "claude says hi"}], "usage": {"input_tokens": 6, "output_tokens": 3}})
            return ok({"choices": [{"message": {"content": "openai says hi"}}], "usage": {"prompt_tokens": 4, "completion_tokens": 2}})

        svc, _ = self.service(handler)
        svc.add_key("anthropic", "sk-ant-test-123456")
        svc.add_key("gemini", "AIza-test-123456")
        svc.add_key("openai", "sk-openai-test-123456")
        messages = [{"role": "system", "content": "be brief"}, {"role": "user", "content": "hello"}]
        a = svc.chat({"messages": messages, "provider_id": "anthropic", "model": "claude-haiku-4-5", "max_tokens": 50})
        g = svc.chat({"messages": messages, "provider_id": "gemini", "model": "gemini-2.5-flash", "max_tokens": 50})
        o = svc.chat({"messages": messages, "provider_id": "openai", "model": "gpt-4.1-mini", "max_tokens": 50})
        self.assertEqual(a["content"], "claude says hi")
        self.assertEqual(g["content"], "gemini says hi")
        self.assertEqual(o["content"], "openai says hi")
        self.assertEqual(a["usage"]["output_tokens"], 3)
        self.assertEqual(g["usage"]["input_tokens"], 7)
        self.assertTrue(seen[0][1]["x-api-key"].startswith("sk-ant"))
        self.assertIn("key=AIza-test-123456", seen[1][0])
        self.assertIn("be brief", seen[0][2]["system"])
        self.assertEqual(seen[2][2]["messages"][0]["role"], "system")

    def test_bad_request_is_not_retried_on_another_provider(self):
        svc, transport = self.service(lambda *a: ok({"error": {"message": "Bad model"}}, {}, 400))
        svc.configure("freellmapi", {"base_url": "https://free.example/v1", "models": ["fast-1"]})
        svc.add_key("freellmapi", "free-key-123456")
        svc.add_key("openai", "sk-openai-123456")
        svc.configure("openai", {"models": ["gpt-4.1-mini"]})
        with self.assertRaises(ProviderError) as ctx:
            svc.chat({"messages": [{"role": "user", "content": "hi"}]})
        self.assertEqual(ctx.exception.code, "bad_request")
        self.assertEqual(len(transport.calls), 1)


if __name__ == "__main__":
    unittest.main()
