"""Multi-tab Chromium control with human-like motion and OpenSky-style target checks.

Playwright is an optional runtime dependency. Tests that do not launch Chromium
exercise the geometry, timing and safety helpers only.
"""
from __future__ import annotations

import asyncio
import random
import threading
import time
import urllib.parse
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable

from .humanize import DEFAULT_TIMING, Timing, bezier_path, reading_delay, scroll_plan, typing_plan
from .safety import InputPaused

LOCATOR_JS = (Path(__file__).with_name("locator.js")).read_text(encoding="utf-8")


class BrowserError(RuntimeError):
    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code
        self.message = message


def checked_url(raw: str) -> str:
    """Only ordinary web pages. No file:, javascript:, data: or credentials in the URL."""
    if not isinstance(raw, str) or len(raw) > 8192 or not raw.strip():
        raise BrowserError("bad_url", "Enter a web address.")
    if any(ch.isspace() or ord(ch) < 32 for ch in raw):
        raise BrowserError("bad_url", "The address contains spaces or control characters.")
    try:
        parsed = urllib.parse.urlsplit(raw.strip())
    except ValueError as exc:
        raise BrowserError("bad_url", "That web address is not valid.") from exc
    if parsed.scheme.lower() not in ("http", "https"):
        raise BrowserError("bad_url", "Only http and https addresses are allowed.")
    if not parsed.hostname or parsed.username or parsed.password:
        raise BrowserError("bad_url", "The address must name a site and must not contain a login.")
    return raw.strip()


class _Control:
    def __init__(self, session: Any, oid: str):
        self.session = session
        self.oid = oid

    async def _call(self, fn: str, *args: Any, by_value: bool = True) -> Any:
        answer = await self.session.send("Runtime.callFunctionOn", {
            "objectId": self.oid,
            "functionDeclaration": fn,
            "arguments": [{"value": a} for a in args],
            "returnByValue": by_value,
            "awaitPromise": True,
        })
        if answer.get("exceptionDetails"):
            raise BrowserError("page_error", "The page rejected the target check.")
        return (answer.get("result") or {}).get("value")

    async def ready(self) -> dict[str, Any] | None:
        return await self._call("async function () { return await this.ready(); }")

    async def current(self) -> bool:
        return bool(await self._call("function () { return this.current(); }"))

    async def commit(self, text: str | None = None) -> Any:
        return await self._call("function (text, until) { return this.commit(text, until); }", text, int(time.time() * 1000) + 500)

    async def read(self) -> Any:
        return await self._call("function () { return this.read(); }")

    async def release(self) -> None:
        try:
            await self._call("function () { this.release(); }")
        except Exception:
            pass


@dataclass
class Tab:
    id: str
    page: Any
    lock: asyncio.Lock


class HumanBrowser:
    """One persistent Chromium profile. Every tab has its own lock and can run in parallel."""

    def __init__(self, profile_dir: Path | str, headless: bool = False, timing: Timing = DEFAULT_TIMING, seed: int | None = None, max_tabs: int = 12):
        self.profile_dir = Path(profile_dir)
        self.headless = headless
        self.timing = timing
        self.max_tabs = max_tabs
        self._rng = random.Random(seed) if seed is not None else random.SystemRandom()
        self._loop: asyncio.AbstractEventLoop | None = None
        self._thread: threading.Thread | None = None
        self._stop = threading.Event()
        self._pw: Any = None
        self._ctx: Any = None
        self._tabs: dict[str, Tab] = {}
        self._sessions: dict[str, Any] = {}
        self._last_mouse: dict[str, tuple[float, float]] = {}
        self._counter = 0
        self._started = False
        self._closing = False

    # ---------- event loop thread ----------
    def _thread_main(self) -> None:
        loop = asyncio.new_event_loop()
        asyncio.set_event_loop(loop)
        self._loop = loop
        try:
            loop.run_forever()
        finally:
            pending = asyncio.all_tasks(loop)
            for task in pending:
                task.cancel()
            if pending:
                loop.run_until_complete(asyncio.gather(*pending, return_exceptions=True))
            loop.close()

    def _ensure_loop(self) -> None:
        if self._thread and self._thread.is_alive():
            return
        self._thread = threading.Thread(target=self._thread_main, name="jarvis-browser", daemon=True)
        self._thread.start()
        for _ in range(200):
            if self._loop:
                return
            time.sleep(0.01)
        raise BrowserError("browser_start", "The browser event loop did not start.")

    def _submit(self, coro: Any, timeout: float = 90.0) -> Any:
        self._ensure_loop()
        assert self._loop is not None
        future = asyncio.run_coroutine_threadsafe(coro, self._loop)
        return future.result(timeout=timeout)

    def _require(self) -> None:
        if not self._started:
            self._submit(self._start(), timeout=90.0)

    async def _start(self) -> None:
        if self._started:
            return
        try:
            from playwright.async_api import async_playwright
        except ImportError as exc:
            raise BrowserError("not_installed", "Browser control needs Playwright. Run the installer or: pip install playwright && playwright install chromium") from exc
        self.profile_dir.mkdir(parents=True, exist_ok=True)
        try:
            self._pw = await async_playwright().start()
            self._ctx = await self._pw.chromium.launch_persistent_context(
                str(self.profile_dir),
                headless=self.headless,
                viewport={"width": 1440, "height": 900},
                accept_downloads=False,
                args=[
                    "--disable-background-timer-throttling",
                    "--disable-renderer-backgrounding",
                    "--disable-backgrounding-occluded-windows",
                ],
            )
        except Exception as exc:
            await self._shutdown()
            raise BrowserError("browser_start", f"Chromium could not start: {type(exc).__name__}. Run the installer or install Chromium for Playwright.") from exc
        self._ctx.on("page", self._on_new_page)
        self._started = True
        # A fresh persistent context can open with one blank tab.
        for page in list(self._ctx.pages):
            self._register(page)

    def _on_new_page(self, page: Any) -> None:
        # Popups and target=_blank pages join the same managed tab pool.
        if self._closing:
            return
        try:
            self._register(page)
        except Exception:
            pass

    def _register(self, page: Any) -> str:
        for tab in self._tabs.values():
            if tab.page is page:
                return tab.id
        if len(self._tabs) >= self.max_tabs:
            raise BrowserError("too_many_tabs", f"The browser already has {self.max_tabs} tabs. Close one first.")
        self._counter += 1
        tid = f"tab-{self._counter}"
        self._tabs[tid] = Tab(tid, page, asyncio.Lock())
        page.on("close", lambda *_args, _tid=tid: self._forget(_tid))
        return tid

    def _forget(self, tab_id: str) -> None:
        self._tabs.pop(tab_id, None)
        self._sessions.pop(tab_id, None)
        self._last_mouse.pop(tab_id, None)

    def _tab(self, tab_id: str) -> Tab:
        tab = self._tabs.get(tab_id)
        if tab is None or tab.page.is_closed():
            raise BrowserError("missing_tab", f"Browser tab {tab_id} is not open.")
        return tab

    async def _shutdown(self) -> None:
        try:
            if self._ctx:
                await self._ctx.close()
        except Exception:
            pass
        try:
            if self._pw:
                await self._pw.stop()
        except Exception:
            pass
        self._ctx = self._pw = None
        self._tabs.clear()
        self._sessions.clear()

    def close(self) -> None:
        if not self._loop or not self._thread or not self._thread.is_alive():
            return
        self._closing = True
        try:
            self._submit(self._shutdown(), timeout=15.0)
        except Exception:
            pass
        if self._loop:
            self._loop.call_soon_threadsafe(self._loop.stop)
        self._thread.join(timeout=5.0)
        self._started = False
        self._loop = None
        self._thread = None

    # ---------- tabs ----------
    async def _describe(self, tab: Tab) -> dict[str, Any]:
        page = tab.page
        return {"tab_id": tab.id, "url": page.url, "title": await self._title(page)}

    @staticmethod
    async def _title(page: Any) -> str:
        try:
            return await page.title()
        except Exception:
            return ""

    async def _open(self, url: str, tab_id: str | None = None) -> dict[str, Any]:
        url = checked_url(url)
        if tab_id and tab_id in self._tabs:
            return await self._navigate(tab_id, url)
        if len(self._tabs) >= self.max_tabs:
            raise BrowserError("too_many_tabs", f"The browser already has {self.max_tabs} tabs. Close one first.")
        page = await self._ctx.new_page()
        tid = self._register(page)
        tab = self._tab(tid)
        async with tab.lock:
            try:
                await tab.page.goto(url, wait_until="domcontentloaded", timeout=45_000)
            except Exception as exc:
                raise BrowserError("navigation", f"The page did not load ({type(exc).__name__}).") from exc
        return await self._describe(tab)

    async def _navigate(self, tab_id: str, url: str) -> dict[str, Any]:
        url = checked_url(url)
        tab = self._tab(tab_id)
        async with tab.lock:
            try:
                await tab.page.goto(url, wait_until="domcontentloaded", timeout=45_000)
            except Exception as exc:
                raise BrowserError("navigation", f"The page did not load ({type(exc).__name__}).") from exc
        return await self._describe(tab)

    async def _list_tabs(self) -> list[dict[str, Any]]:
        out = []
        for tid in list(self._tabs):
            tab = self._tabs.get(tid)
            if tab and not tab.page.is_closed():
                out.append(await self._describe(tab))
        return out

    async def _close_tab(self, tab_id: str) -> dict[str, Any]:
        tab = self._tab(tab_id)
        async with tab.lock:
            try:
                await tab.page.close()
            except Exception:
                pass
        self._forget(tab_id)
        return {"closed": tab_id}

    # ---------- target lookup ----------
    async def _session(self, tab: Tab) -> Any:
        session = self._sessions.get(tab.id)
        if session is None:
            session = await tab.page.context.new_cdp_session(tab.page)
            self._sessions[tab.id] = session
        return session

    async def _locate(self, tab: Tab, action: str, name: str, scope: str | None = None, choice: str | None = None) -> tuple[_Control, dict[str, Any]]:
        if not str(name or "").strip():
            raise BrowserError("bad_target", "A control name is required.")
        session = await self._session(tab)
        try:
            tree = await session.send("Page.getFrameTree")
            frame_id = tree["frameTree"]["frame"]["id"]
            world = await session.send("Page.createIsolatedWorld", {"frameId": frame_id, "worldName": "Jarvis controls"})
            result = await session.send("Runtime.callFunctionOn", {
                "executionContextId": world["executionContextId"],
                "functionDeclaration": LOCATOR_JS,
                "arguments": [
                    {"value": action}, {"value": name}, {"value": scope}, {"value": choice if action == "select" else None},
                ],
                "returnByValue": False,
            })
        except BrowserError:
            raise
        except Exception as exc:
            raise BrowserError("page_error", "The page is not ready for a target check.") from exc
        if result.get("exceptionDetails") or not (result.get("result") or {}).get("objectId"):
            raise BrowserError("target_not_found", f"Could not find one visible control named '{name}'.")
        control = _Control(session, result["result"]["objectId"])
        info = await control.ready()
        if not info or not isinstance(info, dict):
            await control.release()
            raise BrowserError("target_not_found", f"Could not find one stable visible control named '{name}'.")
        return control, info

    async def _find_any(self, tab: Tab, action: str, name: str, scope: str | None, choice: str | None) -> tuple[_Control | None, dict[str, Any] | None]:
        try:
            return await self._locate(tab, action, name, scope, choice)
        except BrowserError as exc:
            if exc.code == "target_not_found":
                return None, None
            raise

    async def _move(self, tab: Tab, x: float, y: float) -> None:
        start = self._last_mouse.get(tab.id)
        if start is None:
            start = (max(0.0, x - 140.0) + self._rng.uniform(-10, 10), max(0.0, y - 70.0) + self._rng.uniform(-10, 10))
        for px, py in bezier_path(start, (x, y), self._rng):
            await tab.page.mouse.move(px, py)
            await asyncio.sleep(self._rng.uniform(*self.timing.move_step_ms) / 1000.0)
        self._last_mouse[tab.id] = (x, y)

    async def _human_click(self, tab: Tab, info: dict[str, Any], button: str = "left", clicks: int = 1, control: _Control | None = None) -> None:
        x = info["x"] + info["width"] / 2.0
        y = info["y"] + info["height"] / 2.0
        await asyncio.sleep(reading_delay(self._rng, self.timing))
        await self._move(tab, x, y)
        await asyncio.sleep(self._rng.uniform(*self.timing.hover_ms) / 1000.0)
        # Last check before the press. If the page moved the control while the pointer
        # travelled, stop without clicking.
        if control is not None and not await control.current():
            raise BrowserError("changed", "The control moved or the page changed before the click. Read the page again.")
        for i in range(clicks):
            await tab.page.mouse.down(button=button)
            await asyncio.sleep(self._rng.uniform(*self.timing.press_ms) / 1000.0)
            await tab.page.mouse.up(button=button)
            if i + 1 < clicks:
                await asyncio.sleep(self._rng.uniform(55, 110) / 1000.0)

    # ---------- actions ----------
    async def _click(self, tab_id: str, name: str, scope: str | None = None, *, button: str = "left", clicks: int = 1) -> dict[str, Any]:
        tab = self._tab(tab_id)
        async with tab.lock:
            control, info = await self._locate(tab, "click", name, scope)
            try:
                # A page can move the control while the pointer travels. The click
                # helper checks the target again right before the press.
                await self._human_click(tab, info, button=button, clicks=clicks, control=control)
                await asyncio.sleep(0.12)
            finally:
                await control.release()
        return {"ok": True, "method": "browser.click", "target": name, "role": info.get("role"), "tab_id": tab.id, "url": tab.page.url, "title": await self._title(tab.page), "detail": f"Clicked {name}."}

    async def _move_preview(self, tab: Tab, info: dict[str, Any]) -> None:
        # Read/hover delay before the target check, without sending input yet.
        await asyncio.sleep(reading_delay(self._rng, self.timing, 0.5))

    async def _dom_click(self, tab_id: str, name: str, scope: str | None = None) -> dict[str, Any]:
        """Fallback click path: activate the checked control inside its private CDP world.

        OpenSky uses this commit path. It is useful when the physical pointer path is
        blocked by hover overlays; it is a different method from a human-style click.
        """
        tab = self._tab(tab_id)
        async with tab.lock:
            control, info = await self._locate(tab, "click", name, scope)
            try:
                result = await control.commit(None)
                if result == "unconfirmed":
                    raise BrowserError("unconfirmed", "The page did not confirm the control's new state.")
                if result is not True:
                    raise BrowserError("changed", "The control or page changed before the click.")
                await asyncio.sleep(0.1)
            finally:
                await control.release()
        return {"ok": True, "method": "browser.dom_click", "target": name, "role": info.get("role"), "tab_id": tab.id, "url": tab.page.url, "title": await self._title(tab.page), "detail": f"Clicked {name} in its private page world."}

    async def _type(self, tab_id: str, name: str, text: str, scope: str | None = None) -> dict[str, Any]:
        if not isinstance(text, str) or len(text) > 10_000 or any(ch in text for ch in "\x00\r"):
            raise BrowserError("bad_text", "Text is empty, too long, or contains control characters.")
        tab = self._tab(tab_id)
        async with tab.lock:
            control, info = await self._locate(tab, "type", name, scope)
            try:
                await self._human_click(tab, info, control=control)
                await control.release()
                await asyncio.sleep(0.08)
                current = await self._active_editable(tab)
                if not current:
                    raise BrowserError("not_focused", "The field did not take keyboard focus.")
                await tab.page.keyboard.press("Control+A")
                await tab.page.keyboard.press("Backspace")
                for chunk, delay in typing_plan(text, self._rng, self.timing):
                    await asyncio.sleep(delay)
                    if chunk == "\n":
                        await tab.page.keyboard.press("Shift+Enter")
                    else:
                        await tab.page.keyboard.insert_text(chunk)
                await asyncio.sleep(0.1)
                value = await self._active_value(tab)
                expected = text.replace("\r\n", "\n").replace("\r", "\n")
                if value is not None and str(value).replace("\r\n", "\n") != expected:
                    raise BrowserError("unconfirmed", "The field does not contain the full text after typing.")
            finally:
                await control.release()
        return {"ok": True, "method": "browser.type", "target": name, "role": "field", "tab_id": tab.id, "url": tab.page.url, "title": await self._title(tab.page), "detail": f"Typed into {name}."}

    @staticmethod
    async def _active_editable(tab: Tab) -> bool:
        try:
            return bool(await tab.page.evaluate("() => { const e = document.activeElement; return !!e && (e.tagName === 'INPUT' || e.tagName === 'TEXTAREA' || e.isContentEditable); }"))
        except Exception:
            return False

    @staticmethod
    async def _active_value(tab: Tab) -> str | None:
        try:
            return await tab.page.evaluate("() => { const e = document.activeElement; if (!e) return null; return e.isContentEditable ? e.innerText : (e.value ?? null); }")
        except Exception:
            return None

    async def _select(self, tab_id: str, name: str, choice: str, scope: str | None = None) -> dict[str, Any]:
        if not str(choice or "").strip():
            raise BrowserError("bad_choice", "Choose an option by its displayed name.")
        tab = self._tab(tab_id)
        async with tab.lock:
            control, info = await self._locate(tab, "select", name, scope, choice)
            try:
                result = await control.commit(choice)
                if result == "unconfirmed":
                    raise BrowserError("unconfirmed", f"Could not confirm the selection '{choice}'.")
                if result is not True:
                    raise BrowserError("changed", "The page changed before the selection.")
            finally:
                await control.release()
        return {"ok": True, "method": "browser.select", "target": name, "role": "select", "tab_id": tab.id, "url": tab.page.url, "title": await self._title(tab.page), "detail": f"Selected {choice} in {name}."}

    async def _scroll(self, tab_id: str, distance_px: float) -> dict[str, Any]:
        tab = self._tab(tab_id)
        async with tab.lock:
            for notches in scroll_plan(distance_px, self._rng):
                await tab.page.mouse.wheel(0, notches * 100)
                await asyncio.sleep(self._rng.uniform(*self.timing.scroll_pause_ms) / 1000.0)
        return {"ok": True, "method": "browser.scroll", "target": "page", "tab_id": tab.id, "url": tab.page.url, "title": await self._title(tab.page), "detail": "Scrolled the page."}

    async def _press(self, tab_id: str, keys: str) -> dict[str, Any]:
        tab = self._tab(tab_id)
        async with tab.lock:
            try:
                await tab.page.keyboard.press(keys)
            except Exception as exc:
                raise BrowserError("bad_keys", "The key combination is not valid.") from exc
        return {"ok": True, "method": "browser.press", "target": keys, "tab_id": tab.id, "url": tab.page.url, "title": await self._title(tab.page), "detail": f"Pressed {keys}."}

    async def _read(self, tab_id: str) -> dict[str, Any]:
        tab = self._tab(tab_id)
        async with tab.lock:
            return await self._page_text(tab)

    async def _diagnose(self, tab_id: str) -> dict[str, Any]:
        """Read visible state flags used by browser-session connectors. Read-only."""
        tab = self._tab(tab_id)
        async with tab.lock:
            snap = await self._page_text(tab)
            js = """() => {
                const vis = (el) => !!(el && el.getClientRects().length && getComputedStyle(el).visibility !== 'hidden');
                const any = (sel) => Array.from(document.querySelectorAll(sel)).some(vis);
                const aria = (re) => Array.from(document.querySelectorAll('[aria-label]')).some(el => vis(el) && re.test(el.getAttribute('aria-label') || ''));
                const text = (document.body && document.body.innerText || '').slice(0, 30000);
                const popups = Array.from(document.querySelectorAll('[role=dialog], [role=alertdialog], dialog[open]')).filter(vis).map(el => (el.innerText || '').slice(0, 800));
                return {
                    online: navigator.onLine,
                    readyState: document.readyState,
                    hasQr: any('[data-testid="qrcode"]') || any('canvas[aria-label*="Scan" i]') || /scan this qr|link with phone number/i.test(text),
                    hasChatList: any('[data-testid="chat-list"]') || any('[aria-label="Chat list"]') || any('[aria-label*="Chat list" i]'),
                    hasSearch: any('input[aria-label*="Search" i]') || any('[data-testid="chat-list-search"]'),
                    hasMessageBox: any('[contenteditable="true"][data-tab]') || any('[aria-label="Type a message"]') || any('[aria-placeholder*="message" i]'),
                    hasIncomingCall: aria(/accept call|decline call/i) || /incoming (video |voice )?call|is calling you/i.test(text),
                    hasOngoingCall: aria(/end call|hang up|mute microphone|unmute microphone/i) || /ongoing call/i.test(text),
                    hasLoginPrompt: /log in|logged out|link a device|scan this qr|use whatsapp on your phone/i.test(text),
                    popups,
                    href: location.href,
                    title: document.title,
                };
            }"""
            try:
                flags = await tab.page.evaluate(js)
            except Exception:
                flags = {}
        return {**snap, "flags": flags}

    async def _page_text(self, tab: Tab) -> dict[str, Any]:
        try:
            text = await tab.page.inner_text("body", timeout=5000)
            links = await tab.page.evaluate("() => Array.from(document.querySelectorAll('a[href]')).slice(0, 80).map(a => ({text: (a.innerText || '').trim().slice(0, 120), href: a.href})).filter(x => /^https?:/.test(x.href))")
        except Exception:
            text, links = "", []
        return {"tab_id": tab.id, "url": tab.page.url, "title": await self._title(tab.page), "text": " ".join(str(text).split())[:12000], "links": links}

    async def _verify(self, tab_id: str, expect: dict[str, Any] | None) -> dict[str, Any]:
        tab = self._tab(tab_id)
        async with tab.lock:
            snap = await self._page_text(tab)
        expect = expect or {}
        checks: list[dict[str, Any]] = []
        text = snap.get("text", "")
        url = snap.get("url", "")
        title = snap.get("title", "")
        if expect.get("url_contains"):
            needle = str(expect["url_contains"])
            checks.append({"name": "url_contains", "ok": needle in url, "detail": needle})
        if expect.get("title_contains"):
            needle = str(expect["title_contains"])
            checks.append({"name": "title_contains", "ok": needle.lower() in title.lower(), "detail": needle})
        for needle in (expect.get("text_contains") or []):
            needle = " ".join(str(needle).split())
            checks.append({"name": "text_contains", "ok": needle.lower() in text.lower(), "detail": needle[:120]})
        for needle in (expect.get("text_absent") or []):
            needle = " ".join(str(needle).split())
            checks.append({"name": "text_absent", "ok": needle.lower() not in text.lower(), "detail": needle[:120]})
        if not checks:
            checks.append({"name": "page_open", "ok": bool(url and url != "about:blank"), "detail": url})
        verified = all(c["ok"] for c in checks)
        return {"verified": verified, "method": "browser.observe", "checks": checks, "evidence": {"url": url, "title": title, "text_excerpt": text[:500]}}

    async def _run_parallel(self, ops: list[dict[str, Any]], max_concurrency: int = 4) -> list[dict[str, Any]]:
        sem = asyncio.Semaphore(max(1, min(8, int(max_concurrency))))
        order = list(ops)

        async def one(op: dict[str, Any]) -> dict[str, Any]:
            async with sem:
                try:
                    return {"ok": True, "result": await self._dispatch(op)}
                except BrowserError as exc:
                    return {"ok": False, "error": {"code": exc.code, "message": exc.message}}

        return await asyncio.gather(*(one(op) for op in order))

    async def _dispatch(self, op: dict[str, Any]) -> dict[str, Any]:
        name = str(op.get("op") or "")
        args = op.get("args") or {}
        if name == "open_tab":
            return await self._open(args.get("url"), args.get("tab_id"))
        if name == "navigate":
            return await self._navigate(args["tab_id"], args["url"])
        if name == "read":
            return await self._read(args["tab_id"])
        if name == "click":
            if args.get("double"):
                return await self._click(args["tab_id"], args["name"], args.get("scope"), clicks=2)
            return await self._click(args["tab_id"], args["name"], args.get("scope"), button="right" if args.get("right") else "left")
        if name == "dom_click":
            return await self._dom_click(args["tab_id"], args["name"], args.get("scope"))
        if name == "type":
            return await self._type(args["tab_id"], args["name"], args["text"], args.get("scope"))
        if name == "select":
            return await self._select(args["tab_id"], args["name"], args["choice"], args.get("scope"))
        if name == "scroll":
            return await self._scroll(args["tab_id"], float(args.get("distance_px", 500)))
        if name == "press":
            return await self._press(args["tab_id"], str(args["keys"]))
        if name == "verify":
            return await self._verify(args["tab_id"], args.get("expect"))
        if name == "diagnose":
            return await self._diagnose(args["tab_id"])
        raise BrowserError("unknown_op", f"Unknown browser operation: {name}")

    async def _execute(self, op: dict[str, Any]) -> dict[str, Any]:
        self._require_async_started()
        return await self._dispatch(op)

    def _require_async_started(self) -> None:
        if not self._started:
            raise BrowserError("not_started", "The browser has not started.")

    def execute(self, op: dict[str, Any], timeout: float = 90.0) -> dict[str, Any]:
        self._require()
        return self._submit(self._execute(op), timeout=timeout)

    def verify(self, tab_id: str, expect: dict[str, Any] | None = None, timeout: float = 45.0) -> dict[str, Any]:
        self._require()
        return self._submit(self._verify(tab_id, expect), timeout=timeout)

    def run_parallel(self, ops: list[dict[str, Any]], max_concurrency: int = 4, timeout: float = 150.0) -> list[dict[str, Any]]:
        self._require()
        return self._submit(self._run_parallel(ops, max_concurrency), timeout=timeout)

    def list_tabs(self) -> list[dict[str, Any]]:
        self._require()
        return self._submit(self._list_tabs())

    def close_tab(self, tab_id: str) -> dict[str, Any]:
        self._require()
        return self._submit(self._close_tab(tab_id))
