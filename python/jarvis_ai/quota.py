"""Usage ledger, limits, cooldowns and routing health.

freellmapi stays the authority for its quotas. When it is the provider, Jarvis
never asks for manual limits: it learns limits from response metadata and 429s.
"""
from __future__ import annotations

import json
import os
import tempfile
import time
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable


def utc_day(ts: float) -> str:
    return datetime.fromtimestamp(ts, tz=timezone.utc).strftime("%Y-%m-%d")


@dataclass
class Usage:
    requests: int = 0
    failed_requests: int = 0
    input_tokens: int = 0
    output_tokens: int = 0
    cost_usd: float = 0.0
    day: str = ""
    observed_remaining_requests: int | None = None
    observed_remaining_tokens: int | None = None
    observed_reset_at: float | None = None


@dataclass
class KeyHealth:
    cooldown_until: float = 0.0
    reason: str = ""
    last_used: float = 0.0
    last_error: str = ""
    success_streak: int = 0


@dataclass
class QuotaLedger:
    usage: dict[str, Usage] = field(default_factory=dict)
    health: dict[str, KeyHealth] = field(default_factory=dict)
    latency: dict[str, float] = field(default_factory=dict)

    def to_dict(self) -> dict[str, Any]:
        return {
            "usage": {k: asdict(v) for k, v in self.usage.items()},
            "health": {k: asdict(v) for k, v in self.health.items()},
            "latency": self.latency,
        }

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> "QuotaLedger":
        ledger = cls()
        for k, v in (raw.get("usage") or {}).items():
            try:
                ledger.usage[k] = Usage(**v)
            except TypeError:
                pass
        for k, v in (raw.get("health") or {}).items():
            try:
                ledger.health[k] = KeyHealth(**v)
            except TypeError:
                pass
        ledger.latency = {str(k): float(v) for k, v in (raw.get("latency") or {}).items()}
        return ledger


def _limit(provider: dict[str, Any], model: str, field_name: str) -> float | None:
    """Manual limits are optional for direct providers and ignored for managed quotas."""
    if provider.get("managed_quotas"):
        return None
    limits = provider.get("limits") or {}
    model_limits = (limits.get("models") or {}).get(model) or {}
    value = model_limits.get(field_name, limits.get(field_name))
    try:
        return float(value) if value is not None else None
    except (TypeError, ValueError):
        return None


def number(value: Any) -> float | None:
    if value is None:
        return None
    text = str(value).strip().split(",")[0]
    had_s = text.endswith("s")
    if had_s:
        text = text[:-1]
    try:
        n = float(text)
    except ValueError:
        # "1m30s", "2h" and similar simple compound forms.
        total = 0.0
        for part, mult in (("ms", 0.001), ("s", 1.0), ("m", 60.0), ("h", 3600.0), ("d", 86400.0)):
            if text.endswith(part):
                try:
                    total = float(text[: -len(part)]) * mult
                except ValueError:
                    return None
                return total
        return None
    return n


class QuotaTracker:
    def __init__(self, state_path: Path | str | None = None, clock: Callable[[], float] = time.time):
        self.state_path = Path(state_path) if state_path else None
        self.clock = clock
        self.ledger = self._load()

    def _load(self) -> QuotaLedger:
        if self.state_path and self.state_path.exists():
            try:
                return QuotaLedger.from_dict(json.loads(self.state_path.read_text(encoding="utf-8")))
            except (OSError, ValueError):
                pass
        return QuotaLedger()

    def save(self) -> None:
        if not self.state_path:
            return
        self.state_path.parent.mkdir(parents=True, exist_ok=True)
        fd, tmp = tempfile.mkstemp(prefix="quota-", suffix=".json", dir=str(self.state_path.parent))
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as handle:
                json.dump(self.ledger.to_dict(), handle, indent=2)
            os.replace(tmp, self.state_path)
        finally:
            if os.path.exists(tmp):
                os.unlink(tmp)

    @staticmethod
    def ukey(provider_id: str, key_id: str, model: str) -> str:
        return f"{provider_id}\x1f{key_id}\x1f{model}"

    @staticmethod
    def hkey(provider_id: str, key_id: str) -> str:
        return f"{provider_id}\x1f{key_id}"

    def _usage(self, provider_id: str, key_id: str, model: str) -> Usage:
        k = self.ukey(provider_id, key_id, model)
        u = self.ledger.usage.get(k)
        if u is None:
            u = Usage(day=utc_day(self.clock()))
            self.ledger.usage[k] = u
        today = utc_day(self.clock())
        if u.day != today:
            # Keep lifetime fields if someone edits limits; reset the daily counters.
            u.requests = u.failed_requests = u.input_tokens = u.output_tokens = 0
            u.cost_usd = 0.0
            u.day = today
        return u

    def health(self, provider_id: str, key_id: str) -> KeyHealth:
        return self.ledger.health.setdefault(self.hkey(provider_id, key_id), KeyHealth())

    def is_available(self, provider: dict[str, Any], key_id: str, model: str, now: float | None = None, est_tokens: int = 512) -> bool:
        now = self.clock() if now is None else now
        h = self.ledger.health.get(self.hkey(provider["id"], key_id))
        if h and h.cooldown_until > now:
            return False
        u = self._usage(provider["id"], key_id, model)
        if u.observed_reset_at is not None and u.observed_reset_at <= now:
            u.observed_remaining_requests = None
            u.observed_remaining_tokens = None
            u.observed_reset_at = None
        if u.observed_remaining_requests is not None and u.observed_remaining_requests <= 0:
            return False
        if u.observed_remaining_tokens is not None and u.observed_remaining_tokens < est_tokens:
            return False
        limit_requests = _limit(provider, model, "requests")
        limit_tokens = _limit(provider, model, "tokens")
        if limit_requests is not None and u.requests >= limit_requests:
            return False
        if limit_tokens is not None and u.input_tokens + u.output_tokens + est_tokens > limit_tokens:
            return False
        return True

    def remaining_score(self, provider: dict[str, Any], key_id: str, model: str) -> float:
        """0..1 headroom estimate. Unknown managed quotas start optimistic."""
        u = self.ledger.usage.get(self.ukey(provider["id"], key_id, model))
        h = self.ledger.health.get(self.hkey(provider["id"], key_id))
        score = 1.0
        if h:
            score += 0.02 * min(10, h.success_streak)
            if h.reason:
                score -= 0.1
        if u and u.observed_remaining_requests is not None:
            base = _limit(provider, model, "requests")
            if base and base > 0:
                score = min(score, max(0.0, u.observed_remaining_requests / base))
            elif u.observed_remaining_requests <= 0:
                score = 0.0
        limit_requests = _limit(provider, model, "requests")
        if limit_requests and limit_requests > 0 and u:
            score = min(score, max(0.0, 1.0 - u.requests / limit_requests))
        limit_tokens = _limit(provider, model, "tokens")
        if limit_tokens and limit_tokens > 0 and u:
            score = min(score, max(0.0, 1.0 - (u.input_tokens + u.output_tokens) / limit_tokens))
        return max(0.0, min(1.0, score))

    def begin(self, provider_id: str, key_id: str) -> None:
        self.health(provider_id, key_id).last_used = self.clock()

    def record_success(self, provider_id: str, key_id: str, model: str, input_tokens: int, output_tokens: int, cost_usd: float = 0.0, latency_s: float | None = None) -> None:
        u = self._usage(provider_id, key_id, model)
        u.requests += 1
        u.input_tokens += max(0, int(input_tokens))
        u.output_tokens += max(0, int(output_tokens))
        u.cost_usd += max(0.0, float(cost_usd))
        h = self.health(provider_id, key_id)
        h.success_streak += 1
        h.last_error = ""
        if latency_s is not None:
            k = f"{provider_id}\x1f{model}"
            old = self.ledger.latency.get(k)
            self.ledger.latency[k] = latency_s if old is None else (0.8 * old + 0.2 * latency_s)
        self.save()

    def record_failure(self, provider_id: str, key_id: str, model: str, reason: str, cooldown_s: float = 0.0, count_request: bool = True) -> None:
        if count_request and model:
            u = self._usage(provider_id, key_id, model)
            u.failed_requests += 1
        h = self.health(provider_id, key_id)
        h.last_error = reason[:200]
        h.success_streak = 0
        if cooldown_s > 0:
            h.cooldown_until = max(h.cooldown_until, self.clock() + cooldown_s)
            h.reason = reason[:80]
        self.save()

    def cooldown_model(self, provider_id: str, model: str, seconds: float, reason: str) -> None:
        """Model-wide cooldown: all keys of that model are cooled by a marker health row."""
        h = self.health(provider_id, f"__model__{model}")
        h.cooldown_until = max(h.cooldown_until, self.clock() + seconds)
        h.reason = reason[:80]
        self.save()

    def model_available(self, provider_id: str, model: str) -> bool:
        h = self.ledger.health.get(self.hkey(provider_id, f"__model__{model}"))
        return not h or h.cooldown_until <= self.clock()

    def note_headers(self, provider: dict[str, Any], key_id: str, model: str, headers: dict[str, str]) -> None:
        low = {str(k).lower(): str(v) for k, v in (headers or {}).items()}
        rem_req = number(low.get("x-ratelimit-remaining-requests") or low.get("x-rate-limit-remaining-requests"))
        rem_tok = number(low.get("x-ratelimit-remaining-tokens") or low.get("x-rate-limit-remaining-tokens"))
        reset = number(low.get("x-ratelimit-reset-requests") or low.get("x-ratelimit-reset-tokens") or low.get("x-rate-limit-reset"))
        # Some providers send epoch seconds for reset.
        reset_at = None
        if reset is not None:
            reset_at = reset if reset > 1_000_000_000 else self.clock() + reset
        if rem_req is None and rem_tok is None and reset_at is None:
            return
        u = self._usage(provider["id"], key_id, model)
        if rem_req is not None:
            u.observed_remaining_requests = int(rem_req)
        if rem_tok is not None:
            u.observed_remaining_tokens = int(rem_tok)
        if reset_at is not None:
            u.observed_reset_at = reset_at
        self.save()

    def reset_at_for(self, provider: dict[str, Any], key_id: str, model: str) -> float | None:
        u = self.ledger.usage.get(self.ukey(provider["id"], key_id, model))
        return u.observed_reset_at if u else None

    def snapshot(self, config: dict[str, Any] | None = None) -> list[dict[str, Any]]:
        """Return usage per provider, key and model, including keys with no calls yet."""
        now = self.clock()
        rows: dict[str, dict[str, Any]] = {}
        for p in (config or {}).get("providers", []):
            for key in p.get("keys", []) or [{"id": "__none__"}]:
                kid = key.get("id", "__none__")
                if kid.startswith("__model__"):
                    continue
                for model in (p.get("models") or [])[:50] or [""]:
                    k = self.ukey(p["id"], kid, model)
                    u = self.ledger.usage.get(k)
                    h = self.ledger.health.get(self.hkey(p["id"], kid))
                    if u is None and h is None:
                        continue
                    rows[k] = self._row(p, kid, model, u, h, now)
        # Include ledger entries whose provider/key was removed from config.
        for k, u in self.ledger.usage.items():
            if k in rows:
                continue
            parts = k.split("\x1f")
            if len(parts) == 3:
                pid, kid, model = parts
                rows[k] = self._row({"id": pid, "managed_quotas": False}, kid, model, u, self.ledger.health.get(self.hkey(pid, kid)), now)
        return sorted(rows.values(), key=lambda r: (r["provider_id"], r["key_id"], r["model"]))

    def _row(self, provider: dict[str, Any], key_id: str, model: str, u: Usage | None, h: KeyHealth | None, now: float) -> dict[str, Any]:
        u = u or Usage(day=utc_day(now))
        return {
            "provider_id": provider["id"],
            "key_id": key_id,
            "model": model,
            "requests": u.requests,
            "failed_requests": u.failed_requests,
            "input_tokens": u.input_tokens,
            "output_tokens": u.output_tokens,
            "cost_usd": round(u.cost_usd, 6),
            "day": u.day,
            "cooldown_until": h.cooldown_until if h and h.cooldown_until > now else 0,
            "cooldown_reason": h.reason if h and h.cooldown_until > now else "",
            "remaining_requests": u.observed_remaining_requests,
            "remaining_tokens": u.observed_remaining_tokens,
            "managed": bool(provider.get("managed_quotas")),
            "limit_requests": _limit(provider, model, "requests"),
            "limit_tokens": _limit(provider, model, "tokens"),
        }
