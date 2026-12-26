"""Line-delimited JSON bridge over stdin/stdout pipes.

One request is one JSON line. Long calls run in a thread pool, so a model call
or slow page does not block status checks. The C# host uses the same framing.
"""
from __future__ import annotations

import json
import sys
import threading
import traceback
from concurrent.futures import ThreadPoolExecutor
from typing import Any, Callable


class BridgeError(Exception):
    def __init__(self, code: str, message: str, data: dict[str, Any] | None = None):
        super().__init__(message)
        self.code = code
        self.message = message
        self.data = data or {}


class BridgeServer:
    def __init__(self, dispatch: Callable[[str, dict[str, Any]], Any], inp: Any = None, out: Any = None, workers: int = 8):
        self.dispatch = dispatch
        self.inp = inp or sys.stdin
        self.out = out or sys.stdout
        self.pool = ThreadPoolExecutor(max_workers=workers, thread_name_prefix="jarvis-bridge")
        self._write_lock = threading.Lock()
        self._closed = False

    def _write(self, frame: dict[str, Any]) -> None:
        line = json.dumps(frame, ensure_ascii=False, separators=(",", ":")) + "\n"
        with self._write_lock:
            if self._closed:
                return
            try:
                self.out.write(line)
                self.out.flush()
            except (BrokenPipeError, ValueError, OSError):
                self._closed = True

    def broadcast(self, event: str, data: Any = None) -> None:
        self._write({"event": event, "data": data if data is not None else {}})

    def _handle(self, frame: dict[str, Any]) -> None:
        rid = frame.get("id")
        method = frame.get("method")
        params = frame.get("params") if isinstance(frame.get("params"), dict) else {}
        if not isinstance(method, str) or not method:
            self._write({"id": rid, "error": {"code": "bad_request", "message": "A method name is required.", "data": {}}})
            return
        try:
            result = self.dispatch(method, params)
            self._write({"id": rid, "result": result if result is not None else {}})
        except BridgeError as exc:
            self._write({"id": rid, "error": {"code": exc.code, "message": exc.message, "data": exc.data}})
        except Exception as exc:
            # Never send a traceback or secret values to the client.
            traceback.print_exc(file=sys.stderr)
            self._write({"id": rid, "error": {"code": "internal", "message": f"Internal error in the Python side ({type(exc).__name__}).", "data": {}}})

    def serve_forever(self) -> None:
        futures = []
        for line in self.inp:
            line = line.strip()
            if not line:
                continue
            try:
                frame = json.loads(line)
            except ValueError:
                self._write({"error": {"code": "bad_json", "message": "The request was not valid JSON.", "data": {}}})
                continue
            if not isinstance(frame, dict):
                self._write({"error": {"code": "bad_request", "message": "The request must be a JSON object.", "data": {}}})
                continue
            futures.append(self.pool.submit(self._handle, frame))
            if len(futures) > 512:
                futures = [f for f in futures if not f.done()]
        for f in futures:
            try:
                f.result()
            except Exception:
                pass
        self.pool.shutdown(wait=True, cancel_futures=False)
        self._closed = True
