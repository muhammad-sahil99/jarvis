"""Action execution and independent verification for desktop and browser control."""
from __future__ import annotations

import os
import threading
from pathlib import Path
from typing import Any

from .browser import BrowserError, HumanBrowser
from .desktop_win import DesktopError, WindowsDesktopDriver
from .geometry import GeometryError
from .safety import InputPaused


class ActionError(RuntimeError):
    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code
        self.message = message


class AutomationService:
    def __init__(self, home: Path | str, emit: Any = None):
        self.home = Path(home)
        self.emit = emit or (lambda _n, _d: None)
        self._lock = threading.Lock()
        self._desktop: WindowsDesktopDriver | None = None
        self._browsers: dict[str, HumanBrowser] = {}

    def desktop(self) -> WindowsDesktopDriver:
        with self._lock:
            if self._desktop is None:
                try:
                    self._desktop = WindowsDesktopDriver()
                except DesktopError:
                    raise
                except Exception as exc:
                    raise ActionError("desktop_unavailable", f"The desktop driver could not start: {type(exc).__name__}") from exc
            return self._desktop

    def browser(self, profile: str = "default", headless: bool = False) -> HumanBrowser:
        profile = "".join(ch for ch in (profile or "default") if ch.isalnum() or ch in "-_") or "default"
        with self._lock:
            if profile not in self._browsers:
                self._browsers[profile] = HumanBrowser(self.home / "browser-profiles" / profile, headless=headless)
            return self._browsers[profile]

    def execute(self, method: str, args: dict[str, Any] | None = None) -> dict[str, Any]:
        args = args or {}
        try:
            if method.startswith("browser."):
                return self._browser_action(method, args)
            if method.startswith("desktop."):
                return self._desktop_action(method, args)
            raise ActionError("unknown_action", f"Unknown action method: {method}")
        except ActionError:
            raise
        except BrowserError as exc:
            raise ActionError(exc.code, exc.message) from exc
        except DesktopError as exc:
            raise ActionError(exc.code, exc.message) from exc
        except InputPaused as exc:
            raise ActionError("input_paused", str(exc)) from exc
        except GeometryError as exc:
            raise ActionError("bad_geometry", str(exc)) from exc

    def verify(self, method: str, args: dict[str, Any] | None = None) -> dict[str, Any]:
        args = args or {}
        try:
            if method == "browser" or method.startswith("browser."):
                browser = self.browser(str(args.get("profile") or "default"))
                result = browser.verify(str(args.get("tab_id") or ""), args.get("expect") or {})
                return {"verified": bool(result.get("verified")), "method": "browser.observe", "checks": result.get("checks", []), "evidence": result.get("evidence", {})}
            if method == "desktop" or method.startswith("desktop."):
                d = self.desktop()
                fg = d.foreground()
                expect = args.get("expect") or {}
                checks: list[dict[str, Any]] = []
                if expect.get("title_contains"):
                    needle = str(expect["title_contains"])
                    checks.append({"name": "title_contains", "ok": needle.lower() in fg.get("title", "").lower(), "detail": needle})
                if not checks:
                    checks.append({"name": "window_open", "ok": bool(fg.get("hwnd")), "detail": fg.get("title", "")})
                verified = all(c["ok"] for c in checks)
                evidence: dict[str, Any] = dict(fg)
                if expect.get("screenshot") or args.get("screenshot"):
                    try:
                        shot = d.screenshot()
                        evidence["screenshot"] = shot.get("path")
                        evidence["screen_size"] = [shot.get("width"), shot.get("height")]
                    except Exception as exc:
                        checks.append({"name": "screenshot", "ok": False, "detail": type(exc).__name__})
                        verified = False
                return {"verified": verified, "method": "desktop.observe", "checks": checks, "evidence": evidence}
            raise ActionError("unknown_action", f"Cannot verify method: {method}")
        except ActionError:
            raise
        except (BrowserError, DesktopError, InputPaused, GeometryError) as exc:
            raise ActionError(getattr(exc, "code", "verify_failed"), getattr(exc, "message", str(exc))) from exc

    def close(self) -> None:
        for browser in list(self._browsers.values()):
            try:
                browser.close()
            except Exception:
                pass
        self._browsers.clear()

    # ---------- browser dispatch ----------
    def _browser_action(self, method: str, args: dict[str, Any]) -> dict[str, Any]:
        browser = self.browser(str(args.get("profile") or "default"), headless=bool(args.get("headless", False)))
        op = method.split(".", 1)[1]
        if op == "open_tab":
            op, args = "open_tab", {k: args.get(k) for k in ("url", "tab_id") if args.get(k) is not None}
        elif op == "navigate":
            op, args = "navigate", {"tab_id": args.get("tab_id"), "url": args.get("url")}
        elif op in ("click", "double_click", "right_click"):
            op = "click"
            args = {"tab_id": args.get("tab_id"), "name": args.get("name"), "scope": args.get("scope"), "double": method.endswith("double_click"), "right": method.endswith("right_click")}
        elif op == "dom_click":
            args = {"tab_id": args.get("tab_id"), "name": args.get("name"), "scope": args.get("scope")}
        elif op == "type":
            args = {"tab_id": args.get("tab_id"), "name": args.get("name"), "text": args.get("text", ""), "scope": args.get("scope")}
        elif op == "select":
            args = {"tab_id": args.get("tab_id"), "name": args.get("name"), "choice": args.get("choice") or args.get("text", ""), "scope": args.get("scope")}
        elif op == "scroll":
            args = {"tab_id": args.get("tab_id"), "distance_px": args.get("distance_px", 500)}
        elif op == "press":
            args = {"tab_id": args.get("tab_id"), "keys": args.get("keys")}
        elif op == "read":
            args = {"tab_id": args.get("tab_id")}
        elif op == "diagnose":
            args = {"tab_id": args.get("tab_id")}
        elif op == "verify":
            result = browser.verify(str(args.get("tab_id") or ""), args.get("expect") or {})
            return {"ok": bool(result.get("verified")), **result}
        elif op == "parallel":
            ops = args.get("ops") or []
            if not isinstance(ops, list) or not ops:
                raise ActionError("bad_request", "Parallel browser work needs a non-empty list of operations.")
            results = browser.run_parallel(ops, int(args.get("max_concurrency") or 4), timeout=float(args.get("timeout") or 150))
            return {"ok": all(r.get("ok") for r in results), "results": results}
        elif op == "list_tabs":
            return {"ok": True, "tabs": browser.list_tabs()}
        elif op == "close_tab":
            return {"ok": True, **browser.close_tab(str(args.get("tab_id") or ""))}
        else:
            raise ActionError("unknown_action", f"Unknown browser action: {method}")
        return browser.execute({"op": op, "args": args})

    # ---------- desktop dispatch ----------
    def _desktop_action(self, method: str, args: dict[str, Any]) -> dict[str, Any]:
        d = self.desktop()
        op = method.split(".", 1)[1]
        if op in ("click", "double_click", "right_click"):
            x, y = float(args.get("x", 500)), float(args.get("y", 500))
            res = d.click_grid(x, y, button="right" if op == "right_click" else "left", clicks=2 if op == "double_click" else 1)
            return {"ok": True, "method": "desktop.click", "action": op, "target": f"{x:g},{y:g}", **res}
        if op == "move":
            res = d.move_grid(float(args.get("x", 500)), float(args.get("y", 500)))
            return {"ok": True, "method": "desktop.move", "target": f"{res['x']},{res['y']}", **res}
        if op == "scroll":
            res = d.scroll(int(args.get("dy", 3)))
            return {"ok": True, "method": "desktop.scroll", "target": "window", **res}
        if op == "press":
            res = d.press(str(args.get("keys") or ""))
            return {"ok": True, "method": "desktop.press", "target": res["keys"], **res}
        if op == "type":
            res = d.type_text(str(args.get("text") or ""), expected_hwnd=args.get("expected_hwnd"), rhythm=bool(args.get("rhythm", True)))
            return {"ok": True, "method": "desktop.type", "target": "foreground window", **res}
        if op == "focus":
            res = d.focus(str(args.get("title_contains") or ""))
            return {"ok": True, "method": "desktop.focus", "target": args.get("title_contains", ""), **res}
        if op == "screenshot":
            res = d.screenshot()
            return {"ok": True, "method": "desktop.screenshot", "target": "screen", **res}
        if op == "observe":
            fg = d.foreground()
            out: dict[str, Any] = {"ok": True, "method": "desktop.observe", **fg}
            if args.get("screenshot"):
                try:
                    shot = d.screenshot()
                    out.update({"screenshot": shot["path"], "screen_size": [shot["width"], shot["height"]]})
                except Exception as exc:
                    out["screenshot_error"] = type(exc).__name__
            return out
        raise ActionError("unknown_action", f"Unknown desktop action: {method}")


def platform_summary() -> dict[str, Any]:
    return {"os": os.name, "desktop_driver": "built" if os.name == "nt" else "available only on Windows", "browser_driver": "needs Playwright + Chromium at runtime"}
