"""API-backed connectors. These use the user's own tokens; none are built in.

Covered here: Slack, Notion, Linear, Trello, Telegram Bot API.
"""
from __future__ import annotations

import json
import urllib.parse
from typing import Any

from ..providers import HttpTransport, ProviderError, UrllibTransport
from .base import Connector, ConnectorError, ConnectorStatus


class ApiConnector(Connector):
    build_level = "built"
    transport = "api"

    def __init__(self, transport: HttpTransport | None = None):
        super().__init__()
        # Keep the HTTP client off `self.transport`: that name is the status label (api/bot_api).
        self.http = transport or UrllibTransport()
        self._creds: dict[str, Any] = {}

    def _call(self, method: str, url: str, *, headers: dict[str, str] | None = None, body: Any = None, timeout: float = 30.0) -> Any:
        try:
            resp = self.http.request(method, url, headers=headers or {}, json_body=body, timeout=timeout)
        except ProviderError as exc:
            raise ConnectorError("network", "The service could not be reached.") from exc
        if not (200 <= resp.status < 300):
            msg = ""
            if isinstance(resp.payload, dict):
                msg = str(resp.payload.get("error") or resp.payload.get("message") or resp.payload.get("ok") or "")
                if isinstance(resp.payload.get("error"), dict):
                    msg = str(resp.payload["error"].get("message") or "")
            if resp.status in (401, 403):
                code, detail = "needs_auth", "The service rejected the credential. Reconnect it."
            elif resp.status == 429:
                code, detail = "rate_limited", "The service rate limit was reached. Try again later."
            else:
                code, detail = "api_error", (msg or f"The service returned status {resp.status}.")[:240]
            raise ConnectorError(code, detail, state="needs_auth" if code == "auth" else self._state)
        return resp.payload

    def _need(self, *names: str) -> None:
        missing = [n for n in names if not str(self._creds.get(n) or "").strip()]
        if missing:
            raise ConnectorError("needs_auth", f"Connect {self.name} first. Missing: {', '.join(missing)}.")


class SlackConnector(ApiConnector):
    id = "slack"
    name = "Slack"
    transport = "api"
    capabilities = ["list_channels", "read_messages", "send_message", "verify_sent"]
    missing = ["OAuth browser sign-in", "search", "files"]

    def connect(self, args: dict[str, Any]) -> ConnectorStatus:
        token = str(args.get("token") or "").strip()
        if not token:
            raise ConnectorError("needs_auth", "Paste a Slack user or bot token. Use your own Slack app.", state="needs_auth", requires_user=True)
        self._creds = {"token": token}
        data = self._call("POST", "https://slack.com/api/auth.test", headers={"Authorization": f"Bearer {token}"}, body={})
        if not isinstance(data, dict) or not data.get("ok"):
            self._creds = {}
            raise ConnectorError("needs_auth", str((data or {}).get("error") or "Slack rejected the token."), state="needs_auth", requires_user=True)
        self._account = str(data.get("user") or data.get("team") or "")
        return self._set("ready", f"Connected as {self._account}.", requires_user=False)

    def _api(self, method: str, body: dict[str, Any] | None = None) -> dict[str, Any]:
        self._need("token")
        data = self._call("POST", f"https://slack.com/api/{method}", headers={"Authorization": f"Bearer {self._creds['token']}"}, body=body or {})
        if not isinstance(data, dict) or not data.get("ok"):
            raise ConnectorError("api_error", str((data or {}).get("error") or "Slack returned an error."))
        return data

    def observe(self) -> dict[str, Any]:
        self._need("token")
        data = self._call("POST", "https://slack.com/api/auth.test", headers={"Authorization": f"Bearer {self._creds['token']}"}, body={})
        ok = isinstance(data, dict) and bool(data.get("ok"))
        self._set("ready" if ok else "needs_auth", "Slack is connected." if ok else "Slack needs a new token.", requires_user=not ok)
        return {"ok": ok, "detail": "ready" if ok else "needs_auth"}

    def act(self, action: str, args: dict[str, Any]) -> dict[str, Any]:
        self._require_ai(); self._need("token")
        if action == "list_channels":
            data = self._api("conversations.list", {"limit": min(200, int(args.get("limit") or 50)), "types": "public_channel,private_channel,im,mpim"})
            return {"ok": True, "channels": [{"id": c.get("id"), "name": c.get("name") or c.get("user") or ""} for c in data.get("channels", [])]}
        if action == "read_messages":
            channel = str(args.get("channel") or "").strip()
            if not channel:
                raise ConnectorError("bad_request", "A channel id is required.")
            data = self._api("conversations.history", {"channel": channel, "limit": min(100, int(args.get("limit") or 20))})
            return {"ok": True, "channel": channel, "messages": [{"ts": m.get("ts"), "user": m.get("user"), "text": m.get("text", "")} for m in data.get("messages", [])]}
        if action == "send_message":
            channel, text = str(args.get("channel") or "").strip(), str(args.get("text") or "").strip()
            if not channel or not text:
                raise ConnectorError("bad_request", "A channel and message text are required.")
            data = self._api("chat.postMessage", {"channel": channel, "text": text})
            return {"ok": True, "channel": channel, "ts": (data.get("ts") or data.get("message", {}).get("ts")), "text": text}
        raise ConnectorError("unsupported", f"Slack action '{action}' is not built.")

    def verify(self, action: str, args: dict[str, Any], evidence: dict[str, Any]) -> dict[str, Any]:
        if action == "send_message":
            data = self._api("conversations.history", {"channel": args["channel"], "limit": 20})
            target = str(evidence.get("ts") or "")
            found = next((m for m in data.get("messages", []) if str(m.get("ts")) == target or (str(m.get("text", "")) == str(args.get("text")) and not target)), None)
            return {"verified": found is not None, "detail": "Message is present in channel history." if found else "Message was not found in recent history.", "evidence": {"ts": (found or {}).get("ts")}}
        obs = self.observe()
        return {"verified": bool(obs.get("ok")), "detail": obs.get("detail", "")}


class NotionConnector(ApiConnector):
    id = "notion"
    name = "Notion"
    transport = "api"
    capabilities = ["search", "create_page", "retrieve_page", "verify_page"]
    missing = ["OAuth browser sign-in", "update_page", "databases schema discovery"]

    _VERSION = "2022-06-28"

    def _headers(self) -> dict[str, str]:
        self._need("token")
        return {"Authorization": f"Bearer {self._creds['token']}", "Notion-Version": self._VERSION}

    def connect(self, args: dict[str, Any]) -> ConnectorStatus:
        token = str(args.get("token") or "").strip()
        if not token:
            raise ConnectorError("needs_auth", "Paste a Notion internal integration token.", state="needs_auth", requires_user=True)
        self._creds = {"token": token}
        data = self._call("GET", "https://api.notion.com/v1/users/me", headers=self._headers())
        self._account = str((data.get("bot") or {}).get("owner", {}).get("workspace") or data.get("name") or "")
        return self._set("ready", "Notion integration connected. Share pages or databases with it.", requires_user=False)

    def observe(self) -> dict[str, Any]:
        self._need("token")
        try:
            self._call("GET", "https://api.notion.com/v1/users/me", headers=self._headers())
            self._set("ready", "Notion is connected.")
            return {"ok": True, "detail": "ready"}
        except ConnectorError as exc:
            self._set("needs_auth" if exc.code == "needs_auth" else "error", exc.message, requires_user=exc.code == "needs_auth")
            return {"ok": False, "detail": exc.message}

    def act(self, action: str, args: dict[str, Any]) -> dict[str, Any]:
        self._require_ai()
        if action == "search":
            query = str(args.get("query") or "")
            data = self._call("POST", "https://api.notion.com/v1/search", headers=self._headers(), body={"query": query, "page_size": 20})
            return {"ok": True, "results": [{"id": r.get("id"), "type": r.get("object"), "url": r.get("url"), "title": self._title(r)} for r in data.get("results", [])]}
        if action == "create_page":
            database_id = str(args.get("database_id") or "").strip()
            title = str(args.get("title") or "").strip()
            if not database_id or not title:
                raise ConnectorError("bad_request", "A database id and page title are required.")
            properties = {"title": {"title": [{"text": {"content": title}}]}}
            body = {"parent": {"database_id": database_id}, "properties": properties}
            if isinstance(args.get("properties"), dict):
                body["properties"].update(args["properties"])
            page = self._call("POST", "https://api.notion.com/v1/pages", headers=self._headers(), body=body)
            return {"ok": True, "id": page.get("id"), "url": page.get("url"), "title": title}
        if action == "retrieve_page":
            pid = str(args.get("id") or "").strip()
            if not pid:
                raise ConnectorError("bad_request", "A page id is required.")
            page = self._call("GET", f"https://api.notion.com/v1/pages/{urllib.parse.quote(pid)}", headers=self._headers())
            return {"ok": True, "id": page.get("id"), "url": page.get("url"), "title": self._title(page)}
        raise ConnectorError("unsupported", f"Notion action '{action}' is not built.")

    @staticmethod
    def _title(obj: dict[str, Any]) -> str:
        props = obj.get("properties") or {}
        for value in props.values():
            if isinstance(value, dict) and value.get("type") == "title":
                return "".join(str(p.get("plain_text") or p.get("text", {}).get("content") or "") for p in value.get("title", []))
        if obj.get("object") == "database":
            return "".join(str(p.get("plain_text") or "") for p in (obj.get("title") or []))
        return ""

    def verify(self, action: str, args: dict[str, Any], evidence: dict[str, Any]) -> dict[str, Any]:
        if action == "create_page" and evidence.get("id"):
            try:
                page = self._call("GET", f"https://api.notion.com/v1/pages/{urllib.parse.quote(str(evidence['id']))}", headers=self._headers())
                return {"verified": page.get("id") == evidence.get("id"), "detail": "Page was read back from Notion.", "evidence": {"id": page.get("id"), "url": page.get("url")}}
            except ConnectorError as exc:
                return {"verified": False, "detail": exc.message}
        obs = self.observe()
        return {"verified": bool(obs.get("ok")), "detail": obs.get("detail", "")}


class LinearConnector(ApiConnector):
    id = "linear"
    name = "Linear"
    transport = "api"
    capabilities = ["list_teams", "create_issue", "search_issues", "verify_issue"]
    missing = ["OAuth browser sign-in", "update_issue", "comments"]

    _URL = "https://api.linear.app/graphql"

    def _headers(self) -> dict[str, str]:
        self._need("token")
        return {"Authorization": self._creds["token"]}

    def _gql(self, query: str, variables: dict[str, Any] | None = None) -> dict[str, Any]:
        data = self._call("POST", self._URL, headers=self._headers(), body={"query": query, "variables": variables or {}})
        if data.get("errors"):
            raise ConnectorError("api_error", str(data["errors"][0].get("message") or "Linear rejected the request."))
        return data.get("data") or {}

    def connect(self, args: dict[str, Any]) -> ConnectorStatus:
        token = str(args.get("token") or "").strip()
        if not token:
            raise ConnectorError("needs_auth", "Paste a Linear personal API key.", state="needs_auth", requires_user=True)
        self._creds = {"token": token}
        data = self._gql("{ viewer { id name email } }")
        viewer = data.get("viewer") or {}
        self._account = str(viewer.get("name") or viewer.get("email") or "")
        return self._set("ready", f"Connected as {self._account}.", requires_user=False)

    def observe(self) -> dict[str, Any]:
        self._need("token")
        try:
            self._gql("{ viewer { id } }")
            self._set("ready", "Linear is connected.")
            return {"ok": True, "detail": "ready"}
        except ConnectorError as exc:
            self._set("needs_auth" if exc.code == "auth" else "error", exc.message, requires_user=exc.code == "auth")
            return {"ok": False, "detail": exc.message}

    def act(self, action: str, args: dict[str, Any]) -> dict[str, Any]:
        self._require_ai()
        if action == "list_teams":
            data = self._gql("{ teams(first: 50) { nodes { id name key } } }")
            return {"ok": True, "teams": (data.get("teams") or {}).get("nodes", [])}
        if action == "create_issue":
            team_id, title = str(args.get("team_id") or "").strip(), str(args.get("title") or "").strip()
            if not team_id or not title:
                raise ConnectorError("bad_request", "A team id and issue title are required.")
            mutation = "mutation($teamId: String!, $title: String!, $description: String) { issueCreate(input: {teamId: $teamId, title: $title, description: $description}) { success issue { id identifier title url } } }"
            data = self._gql(mutation, {"teamId": team_id, "title": title, "description": args.get("description") or None})
            created = (data.get("issueCreate") or {}).get("issue") or {}
            if not (data.get("issueCreate") or {}).get("success"):
                raise ConnectorError("api_error", "Linear did not create the issue.")
            return {"ok": True, **created}
        if action == "search_issues":
            term = str(args.get("query") or "").strip()
            if not term:
                raise ConnectorError("bad_request", "A search term is required.")
            data = self._gql("query($term: String!) { searchIssues(term: $term, first: 20) { nodes { id identifier title url } } }", {"term": term})
            return {"ok": True, "issues": (data.get("searchIssues") or {}).get("nodes", [])}
        if action == "retrieve_issue":
            issue_id = str(args.get("id") or "").strip()
            if not issue_id:
                raise ConnectorError("bad_request", "An issue id is required.")
            data = self._gql("query($id: String!) { issue(id: $id) { id identifier title url } }", {"id": issue_id})
            return {"ok": True, **(data.get("issue") or {})}
        raise ConnectorError("unsupported", f"Linear action '{action}' is not built.")

    def verify(self, action: str, args: dict[str, Any], evidence: dict[str, Any]) -> dict[str, Any]:
        if action == "create_issue" and evidence.get("id"):
            try:
                data = self._gql("query($id: String!) { issue(id: $id) { id title } }", {"id": evidence["id"]})
                issue = data.get("issue") or {}
                return {"verified": bool(issue.get("id")) and issue.get("title") == args.get("title"), "detail": "Issue was read back from Linear.", "evidence": issue}
            except ConnectorError as exc:
                return {"verified": False, "detail": exc.message}
        obs = self.observe()
        return {"verified": bool(obs.get("ok")), "detail": obs.get("detail", "")}


class TrelloConnector(ApiConnector):
    id = "trello"
    name = "Trello"
    transport = "api"
    capabilities = ["list_boards", "list_lists", "create_card", "verify_card"]
    missing = ["OAuth browser sign-in", "move_card", "comments", "attachments"]

    _BASE = "https://api.trello.com/1"

    def _query(self, extra: dict[str, Any] | None = None) -> str:
        self._need("key", "token")
        q = {"key": self._creds["key"], "token": self._creds["token"]}
        q.update(extra or {})
        return urllib.parse.urlencode(q)

    def connect(self, args: dict[str, Any]) -> ConnectorStatus:
        key, token = str(args.get("key") or "").strip(), str(args.get("token") or "").strip()
        if not key or not token:
            raise ConnectorError("needs_auth", "Enter a Trello API key and token from your own Trello Power-Up.", state="needs_auth", requires_user=True)
        self._creds = {"key": key, "token": token}
        member = self._call("GET", f"{self._BASE}/members/me?{self._query()}")
        self._account = str(member.get("fullName") or member.get("username") or "")
        return self._set("ready", f"Connected as {self._account}.", requires_user=False)

    def observe(self) -> dict[str, Any]:
        self._need("key", "token")
        try:
            self._call("GET", f"{self._BASE}/members/me?{self._query()}")
            self._set("ready", "Trello is connected.")
            return {"ok": True, "detail": "ready"}
        except ConnectorError as exc:
            self._set("needs_auth" if exc.code in ("auth", "needs_auth") else "error", exc.message, requires_user=exc.code in ("auth", "needs_auth"))
            return {"ok": False, "detail": exc.message}

    def act(self, action: str, args: dict[str, Any]) -> dict[str, Any]:
        self._require_ai()
        if action == "list_boards":
            boards = self._call("GET", f"{self._BASE}/members/me/boards?{self._query({'fields': 'name,url'})}")
            return {"ok": True, "boards": [{"id": b.get("id"), "name": b.get("name"), "url": b.get("url")} for b in (boards or [])]}
        if action == "list_lists":
            board_id = str(args.get("board_id") or "").strip()
            if not board_id:
                raise ConnectorError("bad_request", "A board id is required.")
            lists = self._call("GET", f"{self._BASE}/boards/{urllib.parse.quote(board_id)}/lists?{self._query({'fields': 'name'})}")
            return {"ok": True, "lists": [{"id": l.get("id"), "name": l.get("name")} for l in (lists or [])]}
        if action == "create_card":
            list_id, title = str(args.get("list_id") or "").strip(), str(args.get("title") or "").strip()
            if not list_id or not title:
                raise ConnectorError("bad_request", "A list id and card title are required.")
            extra = {"idList": list_id, "name": title}
            if args.get("description"):
                extra["desc"] = str(args["description"])
            card = self._call("POST", f"{self._BASE}/cards?{self._query(extra)}")
            return {"ok": True, "id": card.get("id"), "name": card.get("name"), "url": card.get("shortUrl") or card.get("url")}
        if action == "retrieve_card":
            card_id = str(args.get("id") or "").strip()
            if not card_id:
                raise ConnectorError("bad_request", "A card id is required.")
            card = self._call("POST", f"{self._BASE}/cards/{urllib.parse.quote(card_id)}?{self._query({'fields': 'name,url'})}")
            return {"ok": True, "id": card.get("id"), "name": card.get("name"), "url": card.get("shortUrl") or card.get("url")}
        raise ConnectorError("unsupported", f"Trello action '{action}' is not built.")

    def verify(self, action: str, args: dict[str, Any], evidence: dict[str, Any]) -> dict[str, Any]:
        if action == "create_card" and evidence.get("id"):
            try:
                card = self._call("GET", f"{self._BASE}/cards/{urllib.parse.quote(str(evidence['id']))}?{self._query({'fields': 'name'})}")
                return {"verified": card.get("id") == evidence.get("id") and card.get("name") == args.get("title"), "detail": "Card was read back from Trello.", "evidence": {"id": card.get("id"), "name": card.get("name")}}
            except ConnectorError as exc:
                return {"verified": False, "detail": exc.message}
        obs = self.observe()
        return {"verified": bool(obs.get("ok")), "detail": obs.get("detail", "")}


class TelegramBotConnector(ApiConnector):
    id = "telegram"
    name = "Telegram (Bot API)"
    transport = "bot_api"
    capabilities = ["send_message", "read_updates", "bot_info"]
    missing = ["personal-account chats (use browser shell)"]

    def _url(self, method: str) -> str:
        self._need("token")
        return f"https://api.telegram.org/bot{self._creds['token']}/{method}"

    def connect(self, args: dict[str, Any]) -> ConnectorStatus:
        token = str(args.get("token") or "").strip()
        if not token:
            raise ConnectorError("needs_auth", "Paste a Telegram bot token from BotFather. Personal accounts need a separate browser sign-in.", state="needs_auth", requires_user=True)
        self._creds = {"token": token}
        data = self._call("POST", self._url("getMe"), body={})
        result = (data or {}).get("result") or {}
        if not (data or {}).get("ok"):
            self._creds = {}
            raise ConnectorError("needs_auth", "Telegram rejected the bot token.", state="needs_auth", requires_user=True)
        self._account = str(result.get("username") or "")
        return self._set("ready", f"Bot @{self._account} is connected.", requires_user=False)

    def observe(self) -> dict[str, Any]:
        self._need("token")
        data = self._call("POST", self._url("getMe"), body={})
        ok = bool((data or {}).get("ok"))
        self._set("ready" if ok else "needs_auth", "Telegram bot is connected." if ok else "Telegram needs a new bot token.", requires_user=not ok)
        return {"ok": ok, "detail": "ready" if ok else "needs_auth"}

    def act(self, action: str, args: dict[str, Any]) -> dict[str, Any]:
        self._require_ai()
        if action == "send_message":
            chat_id, text = str(args.get("chat_id") or "").strip(), str(args.get("text") or "").strip()
            if not chat_id or not text:
                raise ConnectorError("bad_request", "A chat id and message text are required.")
            data = self._call("POST", self._url("sendMessage"), body={"chat_id": chat_id, "text": text})
            result = (data or {}).get("result") or {}
            if not (data or {}).get("ok"):
                raise ConnectorError("api_error", "Telegram did not send the message.")
            return {"ok": True, "message_id": result.get("message_id"), "chat_id": chat_id, "text": text}
        if action == "read_updates":
            data = self._call("POST", self._url("getUpdates"), body={"timeout": 0, "limit": min(100, int(args.get("limit") or 20))})
            return {"ok": True, "updates": (data or {}).get("result", [])}
        raise ConnectorError("unsupported", f"Telegram Bot action '{action}' is not built. Personal chats are not in the bot API.")

    def verify(self, action: str, args: dict[str, Any], evidence: dict[str, Any]) -> dict[str, Any]:
        # The Bot API has no read-back by message id; getUpdates does not include bot-sent messages.
        # Report that limit honestly instead of claiming a verified send.
        if action == "send_message":
            return {"verified": False, "detail": "Telegram Bot API accepted the send, but it has no independent read-back. Treat as unverified.", "unverifiable": True}
        obs = self.observe()
        return {"verified": bool(obs.get("ok")), "detail": obs.get("detail", "")}
