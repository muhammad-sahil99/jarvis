"""Model providers, model introspection, key pools and quota-aware routing.

All network calls go through HttpTransport so tests can use a fake provider.
"""
from __future__ import annotations

import json
import socket
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from dataclasses import dataclass, field
from typing import Any, Callable

from .config import ConfigStore, key_hint, redact
from .quota import QuotaTracker, number

ANTHROPIC_VERSION = "2023-06-01"


@dataclass
class HttpResponse:
    status: int
    headers: dict[str, str]
    payload: Any
    text: str


class ProviderError(Exception):
    def __init__(self, code: str, message: str, status: int = 0, headers: dict[str, str] | None = None, retry_after: float | None = None):
        super().__init__(message)
        self.code = code
        self.message = message
        self.status = status
        self.headers = headers or {}
        self.retry_after = retry_after


class HttpTransport:
    def request(self, method: str, url: str, headers: dict[str, str] | None = None, json_body: Any = None, timeout: float = 60.0) -> HttpResponse:
        raise NotImplementedError


class UrllibTransport(HttpTransport):
    def request(self, method: str, url: str, headers: dict[str, str] | None = None, json_body: Any = None, timeout: float = 60.0) -> HttpResponse:
        data = None
        hdrs = {"Accept": "application/json", "User-Agent": "Jarvis-Desktop/0.1"}
        hdrs.update(headers or {})
        if json_body is not None:
            data = json.dumps(json_body).encode("utf-8")
            hdrs.setdefault("Content-Type", "application/json")
        req = urllib.request.Request(url, data=data, headers=hdrs, method=method.upper())
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                raw = resp.read()
                status = int(resp.status)
                h = {k: v for k, v in resp.headers.items()}
        except urllib.error.HTTPError as exc:
            raw = exc.read() if exc.fp else b""
            status = int(exc.code)
            h = {k: v for k, v in (exc.headers.items() if exc.headers else [])}
        except (urllib.error.URLError, socket.timeout, TimeoutError, OSError) as exc:
            raise ProviderError("network", f"Could not reach the provider: {type(exc).__name__}") from exc
        text = raw.decode("utf-8", errors="replace")
        try:
            payload = json.loads(text) if text.strip() else None
        except ValueError:
            payload = None
        return HttpResponse(status, h, payload, text)


def _clean_error_message(payload: Any, text: str, keys: list[str]) -> str:
    message = ""
    if isinstance(payload, dict):
        err = payload.get("error")
        if isinstance(err, dict):
            message = str(err.get("message") or err.get("type") or "")
        elif isinstance(err, str):
            message = err
        elif payload.get("message"):
            message = str(payload["message"])
    if not message:
        message = (text or "").strip()[:240] or "Provider returned an error."
    for key in keys:
        if key:
            message = message.replace(key, "***")
    return " ".join(message.split())[:300]


def _retry_after(headers: dict[str, str]) -> float | None:
    low = {str(k).lower(): v for k, v in headers.items()}
    value = number(low.get("retry-after") or low.get("x-ratelimit-reset-requests") or low.get("x-ratelimit-reset-tokens"))
    return value


def _estimate_tokens(messages: list[dict[str, Any]]) -> int:
    chars = sum(len(str(m.get("content", ""))) for m in messages)
    return max(1, chars // 4)


def _vision_heuristic(model: str) -> bool:
    m = model.lower()
    terms = ("vision", "gemini", "gpt-4o", "gpt-4.1", "gpt-5", "claude-3", "claude-4", "claude-sonnet-4", "claude-opus-4", "claude-haiku-4", "vl", "-omni", "pixtral", "llava", "qwen2.5-vl", "qwen3-vl")
    return any(t in m for t in terms)


def _context_heuristic(model: str) -> int:
    m = model.lower()
    if any(t in m for t in ("128k", "sonnet-4", "gpt-4.1", "gpt-4o", "gemini-2.5", "gemini-3")):
        return 128_000
    if any(t in m for t in ("32k", "haiku", "mini")):
        return 32_000
    if "claude" in m:
        return 200_000
    return 32_000


class KeyPool:
    """Least-recently-used key choice. Health and order live in the quota ledger."""

    def __init__(self, tracker: QuotaTracker):
        self.tracker = tracker

    def candidates(self, provider: dict[str, Any], model: str, est_tokens: int, now: float | None = None) -> list[dict[str, Any]]:
        keys = provider.get("keys") or []
        if not keys:
            if provider.get("requires_key", True):
                return []
            keys = [{"id": "__none__", "value": "", "label": "local"}]
        if not self.tracker.model_available(provider["id"], model):
            return []
        out = []
        for key in keys:
            kid = str(key.get("id", "__none__"))
            if not self.tracker.is_available(provider, kid, model, now, est_tokens):
                continue
            h = self.tracker.ledger.health.get(self.tracker.hkey(provider["id"], kid))
            out.append({"key": key, "last_used": h.last_used if h else 0.0, "score": self.tracker.remaining_score(provider, kid, model)})
        out.sort(key=lambda k: (-k["score"], k["last_used"]))
        return out


class ProviderService:
    def __init__(self, store: ConfigStore, transport: HttpTransport | None = None, tracker: QuotaTracker | None = None, clock: Callable[[], float] = time.time, emit: Callable[[str, dict[str, Any]], None] | None = None):
        self.store = store
        self.transport = transport or UrllibTransport()
        self.tracker = tracker or QuotaTracker(store.home / "quota_state.json", clock=clock)
        self.clock = clock
        self.emit = emit or (lambda _name, _data: None)
        self.config = self.store.load()
        self.keys = KeyPool(self.tracker)

    # ---------- configuration ----------
    def reload(self) -> dict[str, Any]:
        self.config = self.store.load()
        return self.config

    def _provider(self, provider_id: str) -> dict[str, Any]:
        pid = provider_id.strip().lower()
        for p in self.config["providers"]:
            if p["id"] == pid:
                return p
        raise ProviderError("unknown_provider", f"Unknown provider: {provider_id}")

    def list_redacted(self) -> dict[str, Any]:
        return redact(self.config)

    def configure(self, provider_id: str, patch: dict[str, Any]) -> dict[str, Any]:
        pid = provider_id.strip().lower()
        if not pid:
            raise ProviderError("bad_request", "Provider id is required.")
        existing = next((p for p in self.config["providers"] if p["id"] == pid), None)
        if existing is None:
            if not patch.get("type"):
                raise ProviderError("unknown_provider", f"Unknown provider: {provider_id}")
            p = {"id": pid, "label": patch.get("label") or pid, "type": "openai_compatible", "base_url": "", "models": [], "enabled": True, "priority": 50, "managed_quotas": False, "requires_key": True, "keys": [], "model_info": {}, "extra": {}, "models_path": "/models"}
            self.config["providers"].append(p)
            existing = p
        allowed = {"label", "type", "base_url", "models_path", "models", "enabled", "priority", "managed_quotas", "requires_key", "limits", "model_info", "extra"}
        for name in allowed:
            if name not in patch:
                continue
            value = patch[name]
            if name == "base_url":
                value = str(value or "").strip().rstrip("/")
                if value and not (value.startswith("https://") or value.startswith("http://127.0.0.1") or value.startswith("http://localhost")):
                    raise ProviderError("bad_request", "Base URL must use https, or http on localhost.")
            if name == "models_path":
                value = "/" + str(value or "/models").strip().lstrip("/")
            if name == "models":
                seen: set[str] = set()
                value = [str(m).strip() for m in (value or []) if str(m).strip() and not (str(m).strip() in seen or seen.add(str(m).strip()))]
            if name in ("priority", "enabled", "managed_quotas", "requires_key"):
                if name == "priority":
                    value = max(0, min(1000, int(value)))
                else:
                    value = bool(value)
            existing[name] = value
        existing["type"] = str(existing.get("type") or "openai_compatible").strip().lower()
        if existing["type"] not in ("openai_compatible", "gemini", "anthropic"):
            raise ProviderError("bad_request", "Provider type must be openai_compatible, gemini or anthropic.")
        self.config = self.store.save(self.config)
        return redact(self.config)

    def add_key(self, provider_id: str, value: str, label: str = "") -> dict[str, Any]:
        p = self._provider(provider_id)
        value = (value or "").strip()
        if len(value) < 4 or any(ch.isspace() for ch in value):
            raise ProviderError("bad_request", "Enter a valid key without spaces.")
        duplicate = next((k for k in p["keys"] if k.get("value") == value), None)
        if duplicate is None:
            p["keys"].append({"id": uuid.uuid4().hex[:8], "value": value, "label": (label or "").strip()[:60]})
            self.config = self.store.save(self.config)
            self.emit("providers.keys", {"provider_id": p["id"], "count": len(p["keys"])})
        return redact(self.config)

    def remove_key(self, provider_id: str, key_id: str) -> dict[str, Any]:
        p = self._provider(provider_id)
        p["keys"] = [k for k in p["keys"] if k.get("id") != key_id]
        self.config = self.store.save(self.config)
        return redact(self.config)

    # ---------- model discovery ----------
    def _require_key(self, p: dict[str, Any]) -> dict[str, Any]:
        if p.get("keys"):
            return p["keys"][0]
        if p.get("requires_key", True):
            raise ProviderError("no_key", f"Add a key for {p.get('label') or p['id']} first.")
        return {"id": "__none__", "value": ""}

    def _discover_request(self, p: dict[str, Any], key: dict[str, Any]) -> tuple[str, dict[str, str]]:
        base = str(p.get("base_url") or "").rstrip("/")
        if not base:
            raise ProviderError("no_base_url", "Set the provider base URL first.")
        typ = p.get("type", "openai_compatible")
        if typ == "anthropic":
            return base + "/models?limit=100", {"x-api-key": key["value"], "anthropic-version": ANTHROPIC_VERSION}
        if typ == "gemini":
            sep = "&" if "?" in base else "?"
            return f"{base}/models{sep}key={urllib.parse.quote(key['value'])}{sep}pageSize=200", {}
        path = "/" + str(p.get("models_path") or "/models").lstrip("/")
        headers = {"Authorization": f"Bearer {key['value']}"} if key["value"] else {}
        return base + path, headers

    @staticmethod
    def _parse_models(payload: Any, typ: str) -> list[str]:
        items: list[Any] = []
        if isinstance(payload, dict):
            for field_name in ("data", "models", "items"):
                if isinstance(payload.get(field_name), list):
                    items = payload[field_name]
                    break
        elif isinstance(payload, list):
            items = payload
        found: list[str] = []
        for item in items:
            if isinstance(item, str):
                name = item
            elif isinstance(item, dict):
                methods = item.get("supportedGenerationMethods") or item.get("supported_generation_methods")
                if typ == "gemini" and isinstance(methods, list) and methods and "generateContent" not in methods:
                    continue
                name = str(item.get("id") or item.get("name") or item.get("model") or "").strip()
            else:
                continue
            if name.startswith("models/"):
                name = name[len("models/"):]
            if name and name not in found:
                found.append(name)
        return sorted(found)[:2000]

    def introspect(self, provider_id: str) -> dict[str, Any]:
        p = self._provider(provider_id)
        key = self._require_key(p)
        url, headers = self._discover_request(p, key)
        try:
            resp = self.transport.request("GET", url, headers=headers, timeout=30)
        except ProviderError as exc:
            raise ProviderError(exc.code, _clean_error_message(None, exc.message, [key["value"]])) from exc
        if not (200 <= resp.status < 300):
            kind = "auth" if resp.status in (401, 403) else "rate_limit" if resp.status == 429 else "http"
            raise ProviderError(kind, _clean_error_message(resp.payload, resp.text, [key["value"]]), resp.status, resp.headers, _retry_after(resp.headers))
        models = self._parse_models(resp.payload, p.get("type", "openai_compatible"))
        if not models:
            raise ProviderError("empty_model_list", "The endpoint returned no models. Check the URL and model-list path.")
        p["models"] = models
        self.config = self.store.save(self.config)
        self.emit("providers.models", {"provider_id": p["id"], "count": len(models)})
        return redact(self.config)

    # ---------- routing ----------
    def model_info(self, p: dict[str, Any], model: str) -> dict[str, Any]:
        raw = (p.get("model_info") or {}).get(model) or {}
        return {
            "vision": bool(raw.get("vision", _vision_heuristic(model))),
            "context": int(raw.get("context", _context_heuristic(model))),
            "tools": bool(raw.get("tools", True)),
            "input_per_million": float(raw.get("input_per_million", 0.0) or 0.0),
            "output_per_million": float(raw.get("output_per_million", 0.0) or 0.0),
        }

    def candidates(self, params: dict[str, Any]) -> list[dict[str, Any]]:
        needs = params.get("needs") or {}
        purpose = str(params.get("purpose") or "chef")
        routing = self.config.get("routing") or {}
        wanted_model = params.get("model")
        wanted_provider = str(params.get("provider_id") or "").strip().lower()
        preferred = (routing.get("model_preferences") or {}).get(purpose)
        prompt_tokens = _estimate_tokens(params.get("messages") or [])
        max_tokens = int(params.get("max_tokens") or 1024)
        allow_paid = routing.get("allow_paid", True)
        now = self.clock()
        out: list[dict[str, Any]] = []
        for p in self.config["providers"]:
            if not p.get("enabled", True):
                continue
            if wanted_provider and p["id"] != wanted_provider:
                continue
            if not allow_paid and not (p.get("managed_quotas") or p["id"] == "ollama"):
                continue
            models = list(p.get("models") or [])
            if wanted_model:
                models = [m for m in models if m == wanted_model]
            for model in models:
                if needs.get("vision") and not self.model_info(p, model)["vision"]:
                    continue
                if needs.get("min_context") and self.model_info(p, model)["context"] < int(needs["min_context"]):
                    continue
                if needs.get("tools") and not self.model_info(p, model)["tools"]:
                    continue
                for key_c in self.keys.candidates(p, model, prompt_tokens + max_tokens, now):
                    latency = self.tracker.ledger.latency.get(f"{p['id']}\x1f{model}", 2.0)
                    bonus = 0
                    if wanted_model:
                        bonus += 1000
                    if wanted_provider:
                        bonus += 500
                    if preferred and model == preferred:
                        bonus += 300
                    # Managed provider goes first, then user priority. Quota health
                    # and latency break ties, so exhausted models move aside.
                    out.append({
                        "provider": p,
                        "model": model,
                        "key": key_c["key"],
                        "score": (bonus + int(p.get("priority", 50)), round(key_c["score"] * 10, 3), -round(latency, 3), -key_c["last_used"]),
                    })
        out.sort(key=lambda c: c["score"], reverse=True)
        return out

    # ---------- model calls ----------
    def chat(self, params: dict[str, Any]) -> dict[str, Any]:
        messages = params.get("messages")
        if not isinstance(messages, list) or not messages or any(not isinstance(m, dict) or "role" not in m for m in messages):
            raise ProviderError("bad_request", "messages must be a non-empty list of role/content objects.")
        candidates = self.candidates(params)
        if not candidates:
            ready = [p for p in self.config["providers"] if p.get("enabled") and (p.get("keys") or not p.get("requires_key", True)) and p.get("models")]
            if not ready:
                raise ProviderError("no_provider", "No model provider is ready. Open Models and add a provider key or freellmapi URL.")
            raise ProviderError("no_route", "No provider with quota and the needed model capability is available. Check Models and Usage, or wait for a quota reset.")
        max_attempts = min(len(candidates), max(1, int((self.config.get("routing") or {}).get("max_attempts", 4))))
        last_error: ProviderError | None = None
        attempts: list[dict[str, Any]] = []
        for cand in candidates[:max_attempts]:
            p: dict[str, Any] = cand["provider"]
            model: str = cand["model"]
            key: dict[str, Any] = cand["key"]
            kid = str(key.get("id", "__none__"))
            self.tracker.begin(p["id"], kid)
            started = time.perf_counter()
            try:
                result = self._call(p, key, model, messages, params)
            except ProviderError as exc:
                last_error = exc
                delay = self._cooldown_for(exc, p)
                if exc.code == "rate_limit":
                    self.tracker.record_failure(p["id"], kid, model, "rate_limit", delay or exc.retry_after or 60)
                elif exc.code in ("quota", "auth", "model_unavailable"):
                    self.tracker.record_failure(p["id"], kid, model, exc.code, delay)
                elif exc.code in ("network", "server", "timeout"):
                    self.tracker.record_failure(p["id"], kid, model, exc.code, delay)
                else:
                    # Bad prompt or unsupported request: another provider will not fix it.
                    self.tracker.record_failure(p["id"], kid, model, exc.code, 0)
                    if exc.code in ("bad_request", "cancelled"):
                        raise
                if exc.code == "model_unavailable":
                    self.tracker.cooldown_model(p["id"], model, 300, "model unavailable")
                attempts.append({"provider_id": p["id"], "model": model, "key_id": kid, "ok": False, "error": exc.code, "status": exc.status})
                self.emit("providers.fallback", {"from": p["id"], "model": model, "code": exc.code, "next": len(attempts) < max_attempts})
                continue
            latency = time.perf_counter() - started
            usage = result.get("usage") or {}
            in_tok = int(usage.get("input_tokens") or 0)
            out_tok = int(usage.get("output_tokens") or 0)
            info = self.model_info(p, model)
            cost = (in_tok * info["input_per_million"] + out_tok * info["output_per_million"]) / 1_000_000.0
            self.tracker.record_success(p["id"], kid, model, in_tok, out_tok, cost, latency)
            attempts.append({"provider_id": p["id"], "model": model, "key_id": kid, "ok": True})
            response = {
                "content": result.get("content", ""),
                "provider_id": p["id"],
                "provider": p.get("label") or p["id"],
                "model": model,
                "key_id": kid,
                "usage": {"input_tokens": in_tok, "output_tokens": out_tok, "cost_usd": round(cost, 8)},
                "latency_ms": round(latency * 1000, 1),
                "attempts": attempts,
            }
            self.emit("providers.used", {"provider_id": p["id"], "model": model, "latency_ms": response["latency_ms"]})
            return response
        if last_error:
            raise ProviderError(last_error.code, last_error.message, last_error.status)
        raise ProviderError("no_route", "All provider attempts failed.")

    def _cooldown_for(self, exc: ProviderError, p: dict[str, Any]) -> float:
        if exc.code == "rate_limit":
            if exc.retry_after:
                return max(1.0, min(86400.0, exc.retry_after))
            reset = _retry_after(exc.headers)
            return max(1.0, min(86400.0, reset)) if reset else 60.0
        if exc.code == "quota":
            return 3600.0
        if exc.code == "auth":
            return 900.0
        if exc.code == "model_unavailable":
            return 0.0
        if exc.code in ("network", "timeout"):
            return 20.0
        if exc.code == "server":
            return 10.0
        return 0.0

    def _request(self, p: dict[str, Any], key: dict[str, Any], method: str, url: str, headers: dict[str, str], body: Any, timeout: float, model: str = "") -> HttpResponse:
        try:
            resp = self.transport.request(method, url, headers=headers, json_body=body, timeout=timeout)
        except ProviderError as exc:
            raise ProviderError(exc.code, _clean_error_message(None, exc.message, [key.get("value", "")])) from exc
        if 200 <= resp.status < 300:
            self.tracker.note_headers(p, str(key.get("id", "__none__")), model, resp.headers)
            return resp
        msg = _clean_error_message(resp.payload, resp.text, [key.get("value", "")])
        if resp.status == 429:
            raise ProviderError("rate_limit", msg or "Provider rate limit reached.", resp.status, resp.headers, _retry_after(resp.headers))
        if resp.status == 402:
            raise ProviderError("quota", msg or "Provider quota is exhausted.", resp.status, resp.headers, _retry_after(resp.headers))
        if resp.status in (401, 403):
            raise ProviderError("auth", msg or "The provider rejected the key.", resp.status, resp.headers)
        if resp.status == 404:
            raise ProviderError("model_unavailable", msg or "The model or endpoint was not found.", resp.status, resp.headers)
        if resp.status >= 500:
            raise ProviderError("server", msg or "The provider had a server error.", resp.status, resp.headers, _retry_after(resp.headers))
        raise ProviderError("bad_request", msg or "The provider rejected the request.", resp.status, resp.headers)

    def _call(self, p: dict[str, Any], key: dict[str, Any], model: str, messages: list[dict[str, Any]], params: dict[str, Any]) -> dict[str, Any]:
        typ = p.get("type", "openai_compatible")
        timeout = float(params.get("timeout") or 60)
        max_tokens = int(params.get("max_tokens") or 1024)
        temperature = params.get("temperature")
        base = str(p.get("base_url") or "").rstrip("/")
        if not base:
            raise ProviderError("bad_request", "The provider has no base URL.")
        try:
            if typ == "anthropic":
                url = base + "/messages"
                headers = {"x-api-key": key["value"], "anthropic-version": ANTHROPIC_VERSION}
                system = "\n\n".join(str(m.get("content", "")) for m in messages if m.get("role") == "system")
                turns: list[dict[str, str]] = []
                for m in messages:
                    role = "assistant" if m.get("role") == "assistant" else "user"
                    text = str(m.get("content", ""))
                    if turns and turns[-1]["role"] == role:
                        turns[-1]["content"] += "\n\n" + text
                    else:
                        turns.append({"role": role, "content": text})
                if not turns or turns[0]["role"] != "user":
                    turns.insert(0, {"role": "user", "content": "(continue)"})
                body: dict[str, Any] = {"model": model, "max_tokens": max_tokens, "messages": turns}
                if system:
                    body["system"] = system
                if temperature is not None and (p.get("extra") or {}).get("supports_temperature", True):
                    body["temperature"] = float(temperature)
                resp = self._request(p, key, "POST", url, headers, body, timeout, model)
                data = resp.payload or {}
                content = "\n".join(str(part.get("text", "")) for part in data.get("content", []) if isinstance(part, dict) and part.get("type") == "text")
                usage = data.get("usage") or {}
                return {"content": content, "usage": {"input_tokens": usage.get("input_tokens", 0), "output_tokens": usage.get("output_tokens", 0)}}
            if typ == "gemini":
                url = f"{base}/models/{urllib.parse.quote(model, safe='-._~')}:generateContent?key={urllib.parse.quote(key['value'])}"
                contents: list[dict[str, Any]] = []
                system_parts: list[str] = []
                for m in messages:
                    if m.get("role") == "system":
                        system_parts.append(str(m.get("content", "")))
                        continue
                    role = "model" if m.get("role") == "assistant" else "user"
                    text = str(m.get("content", ""))
                    if contents and contents[-1]["role"] == role:
                        contents[-1]["parts"].append({"text": text})
                    else:
                        contents.append({"role": role, "parts": [{"text": text}]})
                if not contents or contents[0]["role"] != "user":
                    contents.insert(0, {"role": "user", "parts": [{"text": "(continue)"}]})
                generation: dict[str, Any] = {"maxOutputTokens": max_tokens}
                if temperature is not None:
                    generation["temperature"] = float(temperature)
                body = {"contents": contents, "generationConfig": generation}
                if system_parts:
                    body["systemInstruction"] = {"parts": [{"text": "\n\n".join(system_parts)}]}
                resp = self._request(p, key, "POST", url, {}, body, timeout, model)
                data = resp.payload or {}
                candidates = data.get("candidates") or []
                parts = (((candidates[0] if candidates else {}).get("content") or {}).get("parts") or [])
                content = "\n".join(str(part.get("text", "")) for part in parts if isinstance(part, dict) and "text" in part)
                usage = data.get("usageMetadata") or {}
                return {"content": content, "usage": {"input_tokens": usage.get("promptTokenCount", 0), "output_tokens": usage.get("candidatesTokenCount", 0)}}
            # OpenAI-compatible (OpenAI, freellmapi, OpenRouter, Groq, Ollama, ...)
            url = base + "/chat/completions"
            headers = {"Authorization": f"Bearer {key['value']}"} if key["value"] else {}
            body = {"model": model, "messages": [{k: m.get(k) for k in ("role", "content") if k in m} for m in messages]}
            field_name = str((p.get("extra") or {}).get("max_tokens_field", "max_tokens"))
            if field_name.lower() != "none":
                body[field_name] = max_tokens
            if temperature is not None and (p.get("extra") or {}).get("supports_temperature", True):
                body["temperature"] = float(temperature)
            resp = self._request(p, key, "POST", url, headers, body, timeout, model)
            data = resp.payload or {}
            choices = data.get("choices") or []
            message = (choices[0] if choices else {}).get("message") or {}
            content = message.get("content")
            if isinstance(content, list):
                content = "\n".join(str(part.get("text", "")) for part in content if isinstance(part, dict))
            usage = data.get("usage") or {}
            return {"content": str(content or ""), "usage": {"input_tokens": usage.get("prompt_tokens", 0), "output_tokens": usage.get("completion_tokens", 0)}}
        except ValueError as exc:
            raise ProviderError("bad_response", "The provider returned a malformed response.") from exc

    def quota(self) -> list[dict[str, Any]]:
        return self.tracker.snapshot(self.config)
