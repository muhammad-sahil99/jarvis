"""Generic browser-session connectors for sites without a built API adapter yet.

These open the site in a persistent isolated browser profile, so a user can sign
in once and take manual control. They expose only generic page tools. They do
not claim domain actions such as "send Gmail" or "create event". Those need an
API adapter or a tested browser flow and are listed in `missing`.
"""
from __future__ import annotations

from typing import Any

from ..automation.service import ActionError
from .base import Connector, ConnectorError, ConnectorStatus


class BrowserSiteConnector(Connector):
    build_level = "shell"
    transport = "browser"

    def __init__(self, automation, *, id: str, name: str, url: str, capabilities: list[str] | None = None, missing: list[str] | None = None, emit=None):
        super().__init__()
        self.id = id
        self.name = name
        self.url = url
        self.automation = automation
        self.emit = emit or (lambda _n, _d: None)
        self.capabilities = ["open", "read_page", "click_by_name", "type_by_name", "manual_takeover"] + (capabilities or [])
        self.missing = missing or ["domain actions are planned"]
        self.profile = id
        self.tab_id: str | None = None

    def status(self) -> ConnectorStatus:
        st = super().status()
        st.extra.update({"tab_id": self.tab_id, "profile": self.profile, "site_url": self.url})
        return st

    def _call(self, op: str, args: dict[str, Any] | None = None) -> dict[str, Any]:
        payload = {"profile": self.profile, "tab_id": self.tab_id, **(args or {})}
        try:
            return self.automation.execute(f"browser.{op}", payload)
        except ActionError as exc:
            raise ConnectorError(exc.code, exc.message) from exc

    def connect(self, args: dict[str, Any]) -> ConnectorStatus:
        url = str(args.get("url") or self.url)
        try:
            info = self._call("open_tab", {"url": url, "tab_id": self.tab_id})
            self.tab_id = str(info.get("tab_id") or "")
            self._account = str(info.get("title") or "")
        except ConnectorError as exc:
            return self._set("error", f"The page did not open: {exc.message}", requires_user=False, error=exc.message)
        return self._set("ready", "Browser page open. Sign in or use it manually if asked. Generic page tools only.", requires_user=False)

    def observe(self) -> dict[str, Any]:
        if not self.tab_id:
            self._set("disconnected", "Connect the browser page first.")
            return {"ok": False, "detail": "Not connected."}
        try:
            data = self._call("read")
        except ConnectorError as exc:
            self._set("error", exc.message, error=exc.message)
            return {"ok": False, "detail": exc.message}
        self._account = str(data.get("title") or self._account)
        self._set("ready", "Page read completed.", requires_user=False)
        return {"ok": True, "url": data.get("url"), "title": data.get("title"), "text": str(data.get("text") or "")[:8000]}

    def act(self, action: str, args: dict[str, Any]) -> dict[str, Any]:
        self._require_ai()
        if not self.tab_id:
            raise ConnectorError("disconnected", "Connect the browser page first.")
        if action == "open":
            url = str(args.get("url") or "")
            if not url:
                raise ConnectorError("bad_request", "A URL is required.")
            try:
                return {"ok": True, **self._call("navigate", {"url": url})}
            except ConnectorError as exc:
                if exc.code == "bad_url":
                    raise ConnectorError("bad_url", "The browser connector can only open ordinary web addresses, not other sites through this call.") from exc
                raise
        if action == "read_page":
            data = self._call("read")
            return {"ok": True, "text": str(data.get("text") or "")[:8000], "title": data.get("title"), "url": data.get("url")}
        if action == "click":
            name = str(args.get("name") or "").strip()
            if not name:
                raise ConnectorError("bad_request", "A control name is required.")
            return self._call("click", {"name": name, "scope": args.get("scope")})
        if action == "type":
            name, text = str(args.get("name") or "").strip(), str(args.get("text") or "")
            if not name or text == "":
                raise ConnectorError("bad_request", "A field name and text are required.")
            return self._call("type", {"name": name, "text": text, "scope": args.get("scope")})
        raise ConnectorError("unsupported", f"{self.name}: action '{action}' is not built. Missing: {', '.join(self.missing)}.")

    def verify(self, action: str, args: dict[str, Any], evidence: dict[str, Any]) -> dict[str, Any]:
        if action in ("click", "type", "open") and self.tab_id:
            try:
                result = self.automation.verify("browser", {"profile": self.profile, "tab_id": self.tab_id, "expect": args.get("expect") or ({'text_contains': [str(args.get('text'))[:120]]} if action == "type" else {})})
                return {"verified": bool(result.get("verified")), "detail": "Page read-back completed." if result.get("verified") else "Page read-back did not confirm the expected change.", "evidence": result.get("evidence", {})}
            except ActionError as exc:
                return {"verified": False, "detail": exc.message}
        data = self.observe()
        return {"verified": bool(data.get("ok")), "detail": "Page read completed." if data.get("ok") else data.get("detail", "")}

    def disconnect(self) -> ConnectorStatus:
        if self.tab_id:
            try:
                self._call("close_tab")
            except ConnectorError:
                pass
        self.tab_id = None
        return super().disconnect()


BROWSER_SITES = [
    ("telegram_personal", "Telegram (personal, browser)", "https://web.telegram.org/", ["open_chat_by_name", "send_message_by_name"], ["scheduled sends, calls, channels admin"]),
    ("instagram", "Instagram", "https://www.instagram.com/direct/inbox/", [], ["send DM", "posts", "comments", "calls"]),
    ("gmail", "Gmail", "https://mail.google.com/", [], ["read inbox as data", "send email", "search email", "labels", "attachments"]),
    ("drive", "Google Drive", "https://drive.google.com/", [], ["search files", "upload", "download", "share"]),
    ("calendar", "Google Calendar", "https://calendar.google.com/", [], ["list events", "create event", "move event", "invite guests"]),
    ("outlook", "Outlook", "https://outlook.office.com/mail/", [], ["read mail as data", "send email", "calendar events"]),
]
