"""Small user-only secret store for connector tokens.

Windows: DPAPI (CryptProtectData) tied to the signed-in Windows account.
Non-Windows development fallback: file mode 0600. Never a source file.
"""
from __future__ import annotations

import base64
import ctypes
import ctypes.wintypes as wt
import json
import os
import tempfile
from pathlib import Path
from typing import Any


class SecretStoreError(RuntimeError):
    pass


class _DATA_BLOB(ctypes.Structure):
    _fields_ = [("cbData", wt.DWORD), ("pbData", ctypes.POINTER(ctypes.c_ubyte))]


def _dpapi(data: bytes, encrypt: bool) -> bytes:
    crypt32 = ctypes.windll.crypt32
    kernel32 = ctypes.windll.kernel32
    buf = (ctypes.c_ubyte * len(data)).from_buffer_copy(data)
    in_blob = _DATA_BLOB(len(data), buf)
    out_blob = _DATA_BLOB()
    fn = crypt32.CryptProtectData if encrypt else crypt32.CryptUnprotectData
    if not fn(ctypes.byref(in_blob), None, None, None, None, 0, ctypes.byref(out_blob)):
        raise SecretStoreError("Windows could not protect the connector secrets.")
    try:
        return ctypes.string_at(out_blob.pbData, out_blob.cbData)
    finally:
        kernel32.LocalFree(out_blob.pbData)


class SecretStore:
    def __init__(self, path: Path | str):
        self.path = Path(path)

    def _load(self) -> dict[str, Any]:
        if not self.path.exists():
            return {}
        try:
            raw = json.loads(self.path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return {}
        try:
            blob = base64.b64decode(raw.get("blob") or "")
            if raw.get("protected") is True and os.name == "nt":
                blob = _dpapi(blob, encrypt=False)
            data = json.loads(blob.decode("utf-8"))
            return data if isinstance(data, dict) else {}
        except Exception:
            return {}

    def _save(self, data: dict[str, Any]) -> None:
        payload = json.dumps(data).encode("utf-8")
        protected = os.name == "nt"
        if protected:
            payload = _dpapi(payload, encrypt=True)
        record = {"version": 1, "protected": protected, "blob": base64.b64encode(payload).decode("ascii")}
        self.path.parent.mkdir(parents=True, exist_ok=True)
        fd, tmp = tempfile.mkstemp(prefix="connector-secrets-", dir=str(self.path.parent))
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as handle:
                json.dump(record, handle)
            try:
                os.chmod(tmp, 0o600)
            except OSError:
                pass
            os.replace(tmp, self.path)
        finally:
            if os.path.exists(tmp):
                os.unlink(tmp)

    def get(self, connector_id: str) -> dict[str, Any]:
        value = self._load().get(connector_id)
        return dict(value) if isinstance(value, dict) else {}

    def set(self, connector_id: str, creds: dict[str, Any]) -> None:
        data = self._load()
        data[connector_id] = creds
        self._save(data)

    def delete(self, connector_id: str) -> None:
        data = self._load()
        if connector_id in data:
            data.pop(connector_id, None)
            self._save(data)
