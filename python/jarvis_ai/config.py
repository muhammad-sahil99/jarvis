"""User-owned configuration. No key is ever shipped in source."""
from __future__ import annotations

import copy
import json
import os
import tempfile
import uuid
from pathlib import Path
from typing import Any


def jarvis_home() -> Path:
    override = os.environ.get("JARVIS_HOME")
    if override:
        return Path(override).expanduser()
    if os.name == "nt":
        base = os.environ.get("LOCALAPPDATA") or str(Path.home() / "AppData" / "Local")
        return Path(base) / "Jarvis"
    return Path(os.environ.get("XDG_CONFIG_HOME", str(Path.home() / ".config"))) / "jarvis"


DEFAULT_PROVIDERS: list[dict[str, Any]] = [
    {
        "id": "freellmapi",
        "label": "freellmapi",
        "type": "openai_compatible",
        "base_url": "",
        "models_path": "/models",
        "models": [],
        "enabled": True,
        "priority": 100,
        "managed_quotas": True,
        "requires_key": True,
        "keys": [],
        "model_info": {},
        "extra": {},
    },
    {
        "id": "gemini",
        "label": "Google Gemini",
        "type": "gemini",
        "base_url": "https://generativelanguage.googleapis.com/v1beta",
        "models": ["gemini-2.5-flash", "gemini-2.5-pro"],
        "enabled": True,
        "priority": 60,
        "managed_quotas": False,
        "requires_key": True,
        "keys": [],
        "model_info": {},
        "extra": {},
    },
    {
        "id": "anthropic",
        "label": "Anthropic Claude",
        "type": "anthropic",
        "base_url": "https://api.anthropic.com/v1",
        "models": ["claude-sonnet-4-5", "claude-haiku-4-5"],
        "enabled": True,
        "priority": 60,
        "managed_quotas": False,
        "requires_key": True,
        "keys": [],
        "model_info": {},
        "extra": {},
    },
    {
        "id": "openai",
        "label": "OpenAI",
        "type": "openai_compatible",
        "base_url": "https://api.openai.com/v1",
        "models": ["gpt-4.1", "gpt-4.1-mini", "gpt-4o"],
        "enabled": True,
        "priority": 60,
        "managed_quotas": False,
        "requires_key": True,
        "keys": [],
        "model_info": {},
        "extra": {},
    },
    {
        "id": "openrouter",
        "label": "OpenRouter",
        "type": "openai_compatible",
        "base_url": "https://openrouter.ai/api/v1",
        "models": [],
        "enabled": True,
        "priority": 50,
        "managed_quotas": False,
        "requires_key": True,
        "keys": [],
        "model_info": {},
        "extra": {},
    },
    {
        "id": "groq",
        "label": "Groq",
        "type": "openai_compatible",
        "base_url": "https://api.groq.com/openai/v1",
        "models": [],
        "enabled": True,
        "priority": 50,
        "managed_quotas": False,
        "requires_key": True,
        "keys": [],
        "model_info": {},
        "extra": {},
    },
    {
        "id": "deepseek",
        "label": "DeepSeek",
        "type": "openai_compatible",
        "base_url": "https://api.deepseek.com/v1",
        "models": [],
        "enabled": True,
        "priority": 50,
        "managed_quotas": False,
        "requires_key": True,
        "keys": [],
        "model_info": {},
        "extra": {},
    },
    {
        "id": "mistral",
        "label": "Mistral",
        "type": "openai_compatible",
        "base_url": "https://api.mistral.ai/v1",
        "models": [],
        "enabled": True,
        "priority": 50,
        "managed_quotas": False,
        "requires_key": True,
        "keys": [],
        "model_info": {},
        "extra": {},
    },
    {
        "id": "xai",
        "label": "xAI",
        "type": "openai_compatible",
        "base_url": "https://api.x.ai/v1",
        "models": [],
        "enabled": True,
        "priority": 50,
        "managed_quotas": False,
        "requires_key": True,
        "keys": [],
        "model_info": {},
        "extra": {},
    },
    {
        "id": "ollama",
        "label": "Ollama (local)",
        "type": "openai_compatible",
        "base_url": "http://127.0.0.1:11434/v1",
        "models": [],
        "enabled": True,
        "priority": 40,
        "managed_quotas": False,
        "requires_key": False,
        "keys": [],
        "model_info": {},
        "extra": {},
    },
]


def default_config() -> dict[str, Any]:
    return {
        "version": 1,
        "providers": copy.deepcopy(DEFAULT_PROVIDERS),
        "routing": {
            "default_purpose": "chef",
            "allow_paid": True,
            "max_attempts": 4,
            "model_preferences": {},
        },
    }


def _merge_provider(base: dict[str, Any], new: dict[str, Any]) -> dict[str, Any]:
    merged = copy.deepcopy(base)
    merged.update(new or {})
    merged["id"] = str(merged.get("id", "")).strip().lower()
    merged["models"] = [str(m) for m in (merged.get("models") or []) if str(m).strip()]
    merged["keys"] = list(merged.get("keys") or [])
    merged["model_info"] = dict(merged.get("model_info") or {})
    merged["extra"] = dict(merged.get("extra") or {})
    return merged


def normalize_config(raw: dict[str, Any] | None) -> dict[str, Any]:
    """Merge a user file with defaults. Unknown providers are kept."""
    out = default_config()
    raw = raw or {}
    if isinstance(raw.get("routing"), dict):
        out["routing"].update(raw["routing"])
    by_id = {p["id"]: p for p in out["providers"]}
    incoming = raw.get("providers") or []
    if isinstance(incoming, dict):
        incoming = list(incoming.values())
    for item in incoming:
        if not isinstance(item, dict):
            continue
        pid = str(item.get("id", "")).strip().lower()
        if not pid:
            continue
        base = by_id.get(pid, {
            "id": pid, "label": pid, "type": "openai_compatible",
            "base_url": "", "models": [], "enabled": True, "priority": 50,
            "managed_quotas": False, "requires_key": True, "keys": [],
            "model_info": {}, "extra": {},
        })
        merged = _merge_provider(base, item)
        by_id[pid] = merged
    out["providers"] = list(by_id.values())
    for p in out["providers"]:
        seen = set()
        clean_keys = []
        for k in p.get("keys", []):
            if isinstance(k, str):
                k = {"id": uuid.uuid4().hex[:8], "value": k, "label": ""}
            if not isinstance(k, dict) or not k.get("value"):
                continue
            key_id = str(k.get("id") or uuid.uuid4().hex[:8])
            if key_id in seen:
                key_id = uuid.uuid4().hex[:8]
            seen.add(key_id)
            clean_keys.append({"id": key_id, "value": str(k["value"]), "label": str(k.get("label", ""))})
        p["keys"] = clean_keys
    return out


class ConfigStore:
    def __init__(self, home: Path | str | None = None):
        self.home = Path(home) if home is not None else jarvis_home()
        self.path = self.home / "providers.json"

    def load(self) -> dict[str, Any]:
        if not self.path.exists():
            return default_config()
        raw = json.loads(self.path.read_text(encoding="utf-8"))
        return normalize_config(raw)

    def save(self, config: dict[str, Any]) -> dict[str, Any]:
        clean = normalize_config(config)
        self.home.mkdir(parents=True, exist_ok=True)
        fd, tmp = tempfile.mkstemp(prefix="providers-", suffix=".json", dir=str(self.home))
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as handle:
                json.dump(clean, handle, indent=2)
            try:
                os.chmod(tmp, 0o600)
            except OSError:
                pass
            os.replace(tmp, self.path)
        finally:
            if os.path.exists(tmp):
                os.unlink(tmp)
        return clean


def key_hint(value: str) -> str:
    if len(value) <= 8:
        return "****"
    return f"{value[:3]}...{value[-4:]}"


def redact(config: dict[str, Any]) -> dict[str, Any]:
    out = copy.deepcopy(config)
    for p in out.get("providers", []):
        keys = []
        for k in p.get("keys", []):
            keys.append({"id": k["id"], "label": k.get("label", ""), "hint": key_hint(k["value"])})
        p["keys"] = keys
        p.pop("api_key", None)
    return out
