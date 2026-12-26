"""Connector contract: observe, act, verify, pause, human takeover and hand-back."""
from __future__ import annotations

import threading
import time
from dataclasses import asdict, dataclass, field
from enum import Enum
from typing import Any


class ControlMode(str, Enum):
    AI_ACTIVE = "ai"
    PAUSED = "paused"
    HUMAN_CONTROL = "human"
    RE_SYNC = "resync"


class ConnectorError(RuntimeError):
    def __init__(self, code: str, message: str, *, state: str | None = None, requires_user: bool = False):
        super().__init__(message)
        self.code = code
        self.message = message
        self.state = state
        self.requires_user = requires_user


@dataclass
class ConnectorStatus:
    id: str
    name: str
    state: str = "disconnected"
    mode: str = ControlMode.AI_ACTIVE.value
    detail: str = ""
    build_level: str = "planned"       # built | beta | shell | planned
    transport: str = "none"            # browser | api | bot_api | mixed
    capabilities: list[str] = field(default_factory=list)
    missing: list[str] = field(default_factory=list)
    requires_user: bool = False
    account: str = ""
    last_error: str = ""
    updated_at: float = field(default_factory=time.time)
    extra: dict[str, Any] = field(default_factory=dict)

    def dict(self) -> dict[str, Any]:
        return asdict(self)


class Connector:
    id = "base"
    name = "Base"
    build_level = "planned"
    transport = "none"
    capabilities: list[str] = []
    missing: list[str] = []

    def __init__(self):
        self._lock = threading.RLock()
        self._state = "disconnected"
        self._mode = ControlMode.AI_ACTIVE
        self._detail = ""
        self._requires_user = False
        self._last_error = ""
        self._account = ""
        self._extra: dict[str, Any] = {}

    def status(self) -> ConnectorStatus:
        with self._lock:
            return ConnectorStatus(
                id=self.id, name=self.name, state=self._state, mode=self._mode.value, detail=self._detail,
                build_level=self.build_level, transport=self.transport, capabilities=list(self.capabilities),
                missing=list(self.missing), requires_user=self._requires_user, account=self._account,
                last_error=self._last_error, updated_at=getattr(self, "_updated", time.time()), extra=dict(self._extra),
            )

    def _set(self, state: str, detail: str = "", *, requires_user: bool | None = None, error: str = "") -> ConnectorStatus:
        with self._lock:
            self._state = state
            self._detail = detail
            self._updated = time.time()
            if requires_user is not None:
                self._requires_user = requires_user
            if error:
                self._last_error = error
            return self.status()

    def _require_ai(self) -> None:
        """Refuse model actions while paused, under human control, or waiting for a person."""
        with self._lock:
            if self._mode == ControlMode.HUMAN_CONTROL:
                raise ConnectorError("human_control", "You have manual control of this connector. Hand it back before the AI acts.")
            if self._mode == ControlMode.PAUSED:
                raise ConnectorError("paused", "This connector is paused.")
            if self._mode == ControlMode.RE_SYNC:
                raise ConnectorError("resync", "The connector is re-reading its state after hand-back.")
            if self._requires_user:
                raise ConnectorError("needs_user", self._detail or "This connector needs you before it can continue.", state=self._state, requires_user=True)

    def connect(self, args: dict[str, Any]) -> ConnectorStatus:
        raise ConnectorError("not_ready", f"{self.name} is not built yet.")

    def observe(self) -> dict[str, Any]:
        raise ConnectorError("not_ready", f"{self.name} is not built yet.")

    def act(self, action: str, args: dict[str, Any]) -> dict[str, Any]:
        raise ConnectorError("not_ready", f"{self.name} does not support actions yet.")

    def verify(self, action: str, args: dict[str, Any], evidence: dict[str, Any]) -> dict[str, Any]:
        result = self.observe()
        return {"verified": bool(result.get("ok", False)), "detail": result.get("detail", "")}

    def pause(self) -> ConnectorStatus:
        with self._lock:
            if self._mode != ControlMode.HUMAN_CONTROL:
                self._mode = ControlMode.PAUSED
            self._updated = time.time()
            return self.status()

    def take_over(self) -> ConnectorStatus:
        """A human takes direct control of this connector. The AI must not send input."""
        with self._lock:
            self._mode = ControlMode.HUMAN_CONTROL
            self._updated = time.time()
            return self.status()

    def hand_back(self) -> ConnectorStatus:
        """Hand control back. Re-read the real state before the AI may act again."""
        with self._lock:
            self._mode = ControlMode.RE_SYNC
            self._updated = time.time()
        try:
            self.observe()
        except ConnectorError as exc:
            with self._lock:
                self._last_error = exc.message
        with self._lock:
            self._mode = ControlMode.AI_ACTIVE
            self._updated = time.time()
            return self.status()

    def resume(self) -> ConnectorStatus:
        with self._lock:
            if self._mode == ControlMode.PAUSED:
                self._mode = ControlMode.AI_ACTIVE
                self._updated = time.time()
            return self.status()

    def disconnect(self) -> ConnectorStatus:
        with self._lock:
            self._state = "disconnected"
            self._detail = "Disconnected."
            self._requires_user = False
            self._mode = ControlMode.AI_ACTIVE
            self._updated = time.time()
            return self.status()
