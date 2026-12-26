"""Wire the C# host to providers, automation, connectors and voice."""
from __future__ import annotations

import argparse
import json
import os
import platform
import sys
import time
from pathlib import Path
from typing import Any

from . import __version__
from .automation.service import ActionError, AutomationService, platform_summary
from .bridge import BridgeError, BridgeServer
from .config import ConfigStore, jarvis_home
from .connectors.base import ConnectorError, ConnectorStatus
from .connectors.catalog import ConnectorRegistry
from .connectors.secrets import SecretStoreError
from .providers import ProviderError, ProviderService
from .voice import VoiceError, VoiceService

PROTOCOL_VERSION = 1


class Dispatcher:
    def __init__(self, home: Path | str | None = None, transport: Any = None, emit: Any = None):
        self.home = Path(home) if home is not None else jarvis_home()
        self.emit = emit or (lambda _n, _d: None)
        self.store = ConfigStore(self.home)
        self.providers = ProviderService(self.store, transport=transport, emit=self.emit)

        def openai_key() -> str | None:
            for p in self.providers.config.get("providers", []):
                if p.get("id") == "openai" and p.get("keys"):
                    return str(p["keys"][0].get("value") or "") or None
            return None

        self.automation = AutomationService(self.home, emit=self.emit)
        self.voice = VoiceService(openai_key, self.home, transport=transport)
        self.connectors = ConnectorRegistry(self.automation, self.voice, self.home, emit=self.emit, transport=transport)
        self.started_at = time.time()
        self._routes = {
            "ping": self.ping, "system.info": self.info,
            "providers.get": self.providers_get, "providers.configure": self.providers_configure,
            "providers.add_key": self.providers_add_key, "providers.remove_key": self.providers_remove_key,
            "providers.introspect": self.providers_introspect, "providers.quota": self.providers_quota,
            "providers.chat": self.providers_chat, "ai.chat": self.providers_chat,
            "automation.execute": self.automation_execute, "automation.verify": self.automation_verify,
            "automation.capabilities": self.automation_capabilities,
            "connectors.list": lambda p: self.connectors.list(),
            "connectors.status": lambda p: self.connectors.status(self._str(p, "connector_id")),
            "connectors.connect": lambda p: self.connectors.connect(self._str(p, "connector_id"), p.get("args") or {}),
            "connectors.disconnect": lambda p: self.connectors.disconnect(self._str(p, "connector_id")),
            "connectors.observe": lambda p: self.connectors.observe(self._str(p, "connector_id")),
            "connectors.act": lambda p: self.connectors.act(self._str(p, "connector_id"), self._str(p, "action"), p.get("args") or {}),
            "connectors.verify": lambda p: self.connectors.verify(self._str(p, "connector_id"), self._str(p, "action"), p.get("args") or {}, p.get("evidence") or {}),
            "connectors.recover": lambda p: self.connectors.recover(self._str(p, "connector_id")),
            "connectors.pause": lambda p: self.connectors.pause(self._str(p, "connector_id")),
            "connectors.resume": lambda p: self.connectors.resume(self._str(p, "connector_id")),
            "connectors.take_over": lambda p: self.connectors.take_over(self._str(p, "connector_id")),
            "connectors.hand_back": lambda p: self.connectors.hand_back(self._str(p, "connector_id")),
            "voice.status": lambda p: self.voice.status(), "voice.speak": lambda p: self.voice.speak(self._str(p, "text"), p.get("out_path")),
            "system.shutdown": self.shutdown,
        }

    @staticmethod
    def _str(p: dict[str, Any], name: str) -> str:
        value = p.get(name)
        if value is None or str(value) == "":
            raise BridgeError("bad_request", f"Missing parameter: {name}")
        return str(value)

    def dispatch(self, method: str, params: dict[str, Any]) -> Any:
        fn = self._routes.get(method)
        if fn is None:
            raise BridgeError("unknown_method", f"Unknown bridge method: {method}")
        try:
            return fn(params)
        except BridgeError:
            raise
        except ProviderError as exc:
            raise BridgeError(exc.code, exc.message, {"status": exc.status}) from exc
        except ConnectorError as exc:
            raise BridgeError(exc.code, exc.message, {"state": exc.state or "", "requires_user": bool(exc.requires_user)}) from exc
        except ActionError as exc:
            raise BridgeError(exc.code, exc.message) from exc
        except VoiceError as exc:
            raise BridgeError(exc.code, exc.message) from exc
        except SecretStoreError as exc:
            raise BridgeError("secret_store", str(exc)) from exc
        except (KeyError, TypeError, ValueError) as exc:
            raise BridgeError("bad_request", f"A parameter is missing or has the wrong type: {exc}") from exc

    # ---------- handlers ----------
    def ping(self, _p: dict[str, Any]) -> dict[str, Any]:
        return {"ok": True, "version": __version__, "protocol": PROTOCOL_VERSION, "python": platform.python_version(), "os": os.name}

    def info(self, _p: dict[str, Any]) -> dict[str, Any]:
        return {
            "version": __version__, "protocol": PROTOCOL_VERSION, "home": str(self.home),
            "python": platform.python_version(), "platform": platform.platform(),
            "automation": platform_summary(), "voice": self.voice.status(),
        }

    def providers_get(self, _p: dict[str, Any]) -> dict[str, Any]:
        return {"config": self.providers.list_redacted(), "quota": self.providers.quota(), "voice": self.voice.status(), "routing": self.providers.config.get("routing", {})}

    def providers_configure(self, p: dict[str, Any]) -> dict[str, Any]:
        pid = self._str(p, "provider_id")
        patch = p.get("patch") if isinstance(p.get("patch"), dict) else {}
        config = self.providers.configure(pid, patch)
        return {"config": config, "quota": self.providers.quota()}

    def providers_add_key(self, p: dict[str, Any]) -> dict[str, Any]:
        config = self.providers.add_key(self._str(p, "provider_id"), self._str(p, "key"), str(p.get("label") or ""))
        return {"config": config}

    def providers_remove_key(self, p: dict[str, Any]) -> dict[str, Any]:
        config = self.providers.remove_key(self._str(p, "provider_id"), self._str(p, "key_id"))
        return {"config": config}

    def providers_introspect(self, p: dict[str, Any]) -> dict[str, Any]:
        config = self.providers.introspect(self._str(p, "provider_id"))
        return {"config": config, "quota": self.providers.quota()}

    def providers_quota(self, _p: dict[str, Any]) -> dict[str, Any]:
        return {"quota": self.providers.quota()}

    def providers_chat(self, p: dict[str, Any]) -> dict[str, Any]:
        return self.providers.chat(p)

    def automation_execute(self, p: dict[str, Any]) -> dict[str, Any]:
        result = self.automation.execute(self._str(p, "method"), p.get("args") or {})
        return result if isinstance(result, dict) else {"ok": True, "result": result}

    def automation_verify(self, p: dict[str, Any]) -> dict[str, Any]:
        return self.automation.verify(self._str(p, "method"), p.get("args") or {})

    def automation_capabilities(self, _p: dict[str, Any]) -> dict[str, Any]:
        return platform_summary()

    def shutdown(self, _p: dict[str, Any]) -> dict[str, Any]:
        try:
            self.connectors.close()
        except Exception:
            pass
        return {"ok": True}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Jarvis Python sidecar")
    parser.add_argument("--home", default=None)
    parser.add_argument("--ping", action="store_true")
    args = parser.parse_args(argv)
    if args.ping:
        disp = Dispatcher(args.home)
        print(json.dumps(disp.ping({})))
        return 0
    server: BridgeServer | None = None

    def emit(event: str, data: Any) -> None:
        # All services keep this emitter; it forwards once the server exists.
        if server is not None:
            server.broadcast(event, data)

    disp = Dispatcher(args.home, emit=emit)
    server = BridgeServer(disp.dispatch, workers=8)
    server.serve_forever()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
