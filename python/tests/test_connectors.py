import copy
import json
import tempfile
import unittest
from pathlib import Path

from jarvis_ai.automation.service import AutomationService
from jarvis_ai.connectors.base import ConnectorError
from jarvis_ai.connectors.catalog import CONNECTOR_ORDER, ConnectorRegistry
from jarvis_ai.connectors.http_api import LinearConnector, NotionConnector, SlackConnector, TelegramBotConnector, TrelloConnector
from jarvis_ai.connectors.whatsapp import FAILURE_CASES, CallManager, WhatsAppConnector, WhatsAppState, classify_page
from jarvis_ai.providers import HttpTransport, HttpResponse
from jarvis_ai.voice import VoiceService


def page(text="", **flags):
    base = {"online": True, "readyState": "complete", "hasChatList": False, "hasQr": False, "hasIncomingCall": False, "hasOngoingCall": False, "popups": [], "hasLoginPrompt": False, "href": "https://web.whatsapp.com/"}
    base.update(flags)
    return {"href": base["href"], "url": base["href"], "text": text, "title": "WhatsApp", "flags": base}


class VoiceStub:
    def available(self):
        return False

    def call_audio_ready(self):
        return False


class FakeAutomation:
    def __init__(self, snapshot):
        self.snapshot = snapshot
        self.calls = []
        self.verify_result = {"verified": True, "checks": [{"name": "text_contains", "ok": True}], "evidence": {"url": "https://web.whatsapp.com/", "text_excerpt": "ok"}}

    def execute(self, method, args=None):
        args = args or {}
        self.calls.append((method, copy.deepcopy(args)))
        if method == "browser.open_tab":
            return {"tab_id": "tab-9", "url": args.get("url"), "title": "WhatsApp"}
        if method == "browser.diagnose":
            return copy.deepcopy(self.snapshot)
        if method == "browser.read":
            return {"tab_id": "tab-9", "url": self.snapshot.get("href"), "title": "WhatsApp", "text": self.snapshot.get("text", ""), "links": []}
        if method in ("browser.type", "browser.click"):
            return {"ok": True, "method": method, "target": args.get("name"), "tab_id": "tab-9", "url": self.snapshot.get("href"), "title": "WhatsApp", "detail": "done"}
        raise AssertionError(f"unexpected {method}")

    def verify(self, method, args=None):
        self.calls.append(("automation.verify", copy.deepcopy(args or {})))
        return copy.deepcopy(self.verify_result)

    def close(self):
        pass


def ready_page():
    return page("Chats\nSearch input textbox\nAlice\nType a message\nSend", hasChatList=True, hasSearch=True, hasMessageBox=True)


class ClassifyTests(unittest.TestCase):
    def test_every_state_has_a_failure_case(self):
        self.assertEqual(set(FAILURE_CASES), set(WhatsAppState))
        self.assertEqual(FAILURE_CASES[WhatsAppState.BANNED].recovery, "stop")
        self.assertTrue(FAILURE_CASES[WhatsAppState.TERMS_PROMPT].requires_human)
        self.assertFalse(FAILURE_CASES[WhatsAppState.RATE_LIMITED].requires_human)
        self.assertEqual(FAILURE_CASES[WhatsAppState.RATE_LIMITED].recovery, "wait")

    def test_real_world_states(self):
        cases = [
            (page("", online=False), WhatsAppState.NETWORK_LOST),
            (page("Your account was banned"), WhatsAppState.BANNED),
            (page("You are sending messages too quickly. Slow down."), WhatsAppState.RATE_LIMITED),
            (page("Please complete the security check"), WhatsAppState.VERIFICATION_REQUIRED),
            (page("This device was removed. Link a device to continue."), WhatsAppState.DEVICE_UNLINKED),
            (page("Scan this QR code", hasQr=True), WhatsAppState.QR_REQUIRED),
            (page("Updated Terms of Service. Accept and continue."), WhatsAppState.TERMS_PROMPT),
            (page("Update WhatsApp to continue"), WhatsAppState.UPDATE_REQUIRED),
            (page("Alice is calling you", hasChatList=True, hasIncomingCall=True), WhatsAppState.INCOMING_CALL),
            (page("Ongoing call 00:42", hasChatList=True, hasOngoingCall=True), WhatsAppState.IN_CALL),
            (page("", hasChatList=False, popups=["What's new in WhatsApp? Got it"]), WhatsAppState.POPUP_BLOCKING),
            (page("Keep your phone connected. Your phone appears to be offline."), WhatsAppState.PHONE_OFFLINE),
            (page("You have been logged out"), WhatsAppState.LOGGED_OUT),
            (page("Syncing chats... loading your chats"), WhatsAppState.SYNCING),
            (page("Unfamiliar interface without known controls"), WhatsAppState.LAYOUT_UNKNOWN),
            (ready_page(), WhatsAppState.READY),
            ({"href": "", "text": "", "flags": {}}, WhatsAppState.OPENING),
        ]
        for snap, expected in cases:
            with self.subTest(expected=expected):
                self.assertEqual(classify_page(snap)[0], expected)
        self.assertEqual(classify_page(page("logged in"))[0], WhatsAppState.LAYOUT_UNKNOWN)

    def test_blockers_win_over_calls_and_chat_list(self):
        snap = page("Your account was banned. Alice is calling you", hasChatList=True, hasIncomingCall=True)
        self.assertEqual(classify_page(snap)[0], WhatsAppState.BANNED)
        snap = page("Scan this QR code", hasQr=True, hasChatList=True)
        self.assertEqual(classify_page(snap)[0], WhatsAppState.DEVICE_UNLINKED if "Link a device" in snap["text"] else WhatsAppState.QR_REQUIRED)


class CallManagerTests(unittest.TestCase):
    def test_ring_then_accept_or_decline(self):
        events = []
        cm = CallManager(emit=lambda n, d: events.append((n, d["state"])))
        snap = cm.ring("Alice")
        self.assertEqual(snap["state"], "ringing")
        self.assertTrue(cm.ring("Bob")["peer"] == "Alice")
        with self.assertRaises(ConnectorError):
            cm.outgoing("Carol")
        snap = cm.established(ai_voice=False)
        self.assertEqual(snap["state"], "in_call")
        self.assertFalse(snap["ai_voice"])
        self.assertEqual(cm.end()["state"], "ended")
        cm.ring("Alice")
        self.assertEqual(cm.decline()["state"], "ended")
        self.assertGreaterEqual(len(events), 4)
        self.assertTrue(all(name == "connectors.whatsapp.call" for name, _ in events))


class WhatsAppConnectorTests(unittest.TestCase):
    def setUp(self):
        self.auto = FakeAutomation(ready_page())
        self.conn = WhatsAppConnector(self.auto, VoiceStub())

    def test_connect_ready_and_chat_send_verified(self):
        st = self.conn.connect({})
        self.assertEqual(st.state, "ready")
        self.assertEqual(st.build_level, "beta")
        self.assertFalse(st.requires_user)
        result = self.conn.act("send_message", {"to": "Alice", "text": "Hello there, ship it tomorrow."})
        self.assertTrue(result["ok"])
        methods = [m for m, _ in self.auto.calls]
        self.assertIn("browser.type", methods)
        self.assertIn("browser.click", methods)
        typed = [a for m, a in self.auto.calls if m == "browser.type"]
        self.assertEqual(typed[0]["name"], "Search input textbox")
        self.assertEqual(typed[0]["text"], "Alice")
        self.assertEqual(typed[1]["name"], "Type a message")
        self.assertEqual(typed[1]["text"], "Hello there, ship it tomorrow.")
        clicked_names = [a["name"] for m, a in self.auto.calls if m == "browser.click"]
        self.assertEqual(clicked_names, ["Alice", "Send"])
        verdict = self.conn.verify("send_message", {"to": "Alice", "text": "Hello there, ship it tomorrow."}, result)
        self.assertTrue(verdict["verified"])
        verify_call = [a for m, a in self.auto.calls if m == "automation.verify"][-1]
        self.assertEqual(verify_call["expect"]["text_contains"], ["Hello there, ship it tomorrow."])

    def test_draft_only_is_typed_not_sent(self):
        self.conn.connect({})
        result = self.conn.act("send_message", {"to": "Alice", "text": "Draft message", "draft_only": True})
        self.assertTrue(result["draft_only"])
        clicked_names = [a["name"] for m, a in self.auto.calls if m == "browser.click"]
        self.assertNotIn("Send", clicked_names)
        verdict = self.conn.verify("send_message", {"text": "Draft message"}, result)
        self.assertTrue(verdict["verified"])
        self.assertTrue(verdict["unverifiable_send"])

    def test_qr_state_requires_user_and_blocks_ai(self):
        self.auto.snapshot = page("Scan this QR code", hasQr=True)
        st = self.conn.connect({})
        self.assertEqual(st.state, "qr_required")
        self.assertTrue(st.requires_user)
        self.assertEqual(st.extra["failure"]["recovery"], "human")
        with self.assertRaises(ConnectorError) as ctx:
            self.conn.act("send_message", {"to": "Alice", "text": "hi"})
        self.assertEqual(ctx.exception.code, "qr_required")
        self.assertTrue(ctx.exception.requires_user)

    def test_take_over_blocks_ai_and_hand_back_re_reads_state(self):
        self.conn.connect({})
        st = self.conn.take_over()
        self.assertEqual(st.mode, "human")
        with self.assertRaises(ConnectorError) as ctx:
            self.conn.act("open_chat", {"name": "Alice"})
        self.assertEqual(ctx.exception.code, "human_control")
        before = len(self.auto.calls)
        st = self.conn.hand_back()
        self.assertEqual(st.mode, "ai")
        self.assertEqual(self.auto.calls[before][0], "browser.diagnose")

    def test_rate_limit_pauses_sends(self):
        self.auto.snapshot = page("You are sending messages too quickly", hasChatList=True)
        self.conn.connect({})
        self.assertEqual(self.conn.whatsapp_state, WhatsAppState.RATE_LIMITED)
        with self.assertRaises(ConnectorError) as ctx:
            self.conn.act("send_message", {"to": "Alice", "text": "hi"})
        self.assertEqual(ctx.exception.code, "rate_limited")

    def test_incoming_call_preempts_chat_and_can_be_answered_for_manual_voice(self):
        self.auto.snapshot = page("Chats", hasChatList=True, hasIncomingCall=True)
        self.conn.connect({})
        self.assertEqual(self.conn.whatsapp_state, WhatsAppState.INCOMING_CALL)
        self.assertEqual(self.conn.calls.state, "ringing")
        with self.assertRaises(ConnectorError) as ctx:
            self.conn.act("send_message", {"to": "Alice", "text": "hello"})
        self.assertEqual(ctx.exception.code, "incoming_call")
        # User decides to answer. After Accept, the page shows an ongoing call.
        self.auto.snapshot = page("Ongoing call 00:01", hasChatList=True, hasOngoingCall=True, hasIncomingCall=False)
        result = self.conn.act("answer_call", {})
        self.assertTrue(result["ok"])
        self.assertEqual(result["call"]["state"], "in_call")
        self.assertFalse(result["call"]["ai_voice"])
        self.assertIn("take over", result["call"]["note"])
        verdict = self.conn.verify("answer_call", {}, result)
        self.assertTrue(verdict["verified"])
        # Hang up works while in call.
        self.auto.snapshot = ready_page()
        self.conn.act("hang_up", {})
        self.assertNotEqual(self.conn.calls.state, "in_call")

    def test_unconfirmed_send_is_not_reported_as_success(self):
        self.conn.connect({})
        self.auto.verify_result = {"verified": False, "evidence": {"text_excerpt": "not found"}}
        result = self.conn.act("send_message", {"to": "Alice", "text": "Uncertain text"})
        verdict = self.conn.verify("send_message", {"to": "Alice", "text": "Uncertain text"}, result)
        self.assertFalse(verdict["verified"])
        self.assertIn("Do not resend", verdict["detail"])

    def test_layout_change_stops_instead_of_guessing(self):
        self.conn.connect({})
        def missing(method, args=None):
            self.auto.calls.append((method, copy.deepcopy(args or {})))
            if method == "browser.diagnose":
                return copy.deepcopy(self.auto.snapshot)
            raise Exception("should be wrapped by connector")
        # Replace with an automation object that raises the connector-level missing target error.
        from jarvis_ai.automation.service import ActionError
        class NoSearch(FakeAutomation):
            def execute(self, method, args=None):
                if method in ("browser.type", "browser.click"):
                    self.calls.append((method, copy.deepcopy(args or {})))
                    raise ActionError("target_not_found", "not found")
                return super().execute(method, args)
        self.conn.automation = NoSearch(ready_page())
        with self.assertRaises(ConnectorError) as ctx:
            self.conn.act("open_chat", {"name": "Alice"})
        self.assertEqual(ctx.exception.code, "layout_unknown")
        self.assertEqual(self.conn.whatsapp_state, WhatsAppState.LAYOUT_UNKNOWN)
        v = self.conn.verify("open_chat", {"name": "Alice"}, {"ok": False})
        self.assertFalse(v["verified"])  # the failed open is never reported as success


class FakeApiTransport(HttpTransport):
    def __init__(self):
        self.calls = []
        self.slack_messages = []

    def request(self, method, url, headers=None, json_body=None, timeout=60.0):
        self.calls.append({"method": method, "url": url, "headers": dict(headers or {}), "body": json_body})

        def out(payload, status=200):
            return HttpResponse(status, {}, payload, json.dumps(payload))

        if url.endswith("slack.com/api/auth.test"):
            return out({"ok": True, "user": "owner", "team": "T1"})
        if url.endswith("slack.com/api/chat.postMessage"):
            ts = f"1700.00{len(self.slack_messages) + 1}"
            self.slack_messages.append({"ts": ts, "text": json_body["text"], "user": "B1"})
            return out({"ok": True, "ts": ts, "message": {"ts": ts}})
        if url.endswith("slack.com/api/conversations.history"):
            return out({"ok": True, "messages": list(reversed(self.slack_messages[-20:]))})
        if url.endswith("slack.com/api/conversations.list"):
            return out({"ok": True, "channels": [{"id": "C1", "name": "general"}]})
        if url.endswith("api.notion.com/v1/users/me"):
            return out({"name": "Bot", "bot": {"owner": {"workspace": True}}})
        if url.endswith("api.notion.com/v1/pages"):
            return out({"id": "page-1", "url": "https://notion.so/page-1", "object": "page", "properties": {"title": {"type": "title", "title": [{"plain_text": json_body["properties"]["title"]["title"][0]["text"]["content"]}]}}})
        if url.endswith("api.notion.com/v1/pages/page-1") and method == "GET":
            return out({"id": "page-1", "url": "https://notion.so/page-1", "properties": {}})
        if url.endswith("api.linear.app/graphql"):
            q = json_body.get("query", "")
            if "viewer" in q:
                return out({"data": {"viewer": {"id": "u1", "name": "Owner", "email": "o@example.test"}}})
            if "issueCreate" in q:
                return out({"data": {"issueCreate": {"success": True, "issue": {"id": "iss-1", "identifier": "ENG-1", "title": json_body["variables"]["title"], "url": "https://linear.app/iss-1"}}}})
            if "issue(id:" in q:
                return out({"data": {"issue": {"id": "iss-1", "identifier": "ENG-1", "title": self.expected_linear_title if hasattr(self, "expected_linear_title") else "Fix login"}}})
            if "teams" in q:
                return out({"data": {"teams": {"nodes": [{"id": "team-1", "name": "Eng", "key": "ENG"}]}}})
        if "api.trello.com/1/members/me/boards" in url:
            return out([{"id": "b1", "name": "Roadmap", "url": "https://trello.com/b/b1"}])
        if "api.trello.com/1/members/me" in url and method == "GET":
            return out({"fullName": "Owner", "username": "owner"})
        if "api.trello.com/1/cards?" in url and method == "POST":
            return out({"id": "card-1", "name": "Ship it", "shortUrl": "https://trello.com/c/card-1"})
        if "api.trello.com/1/cards/card-1" in url and method == "GET":
            return out({"id": "card-1", "name": "Ship it", "shortUrl": "https://trello.com/c/card-1"})
        if "api.trello.com/1/boards/b1/lists" in url:
            return out([{"id": "list-1", "name": "Doing"}])
        if "api.telegram.org/bot" in url and url.endswith("/getMe"):
            return out({"ok": True, "result": {"id": 1, "is_bot": True, "username": "jarvis_test_bot"}})
        if "api.telegram.org/bot" in url and url.endswith("/sendMessage"):
            return out({"ok": True, "result": {"message_id": 42, "chat": {"id": 7}, "text": json_body["text"]}})
        if "api.telegram.org/bot" in url and url.endswith("/getUpdates"):
            return out({"ok": True, "result": [{"update_id": 1, "message": {"text": "hello"}}]})
        return out({"error": "unhandled"}, 500)


class ApiConnectorTests(unittest.TestCase):
    def setUp(self):
        self.t = FakeApiTransport()

    def test_slack_send_and_verify(self):
        c = SlackConnector(self.t)
        self.assertEqual(c.connect({"token": "xoxb-test-token-12345"}).state, "ready")
        sent = c.act("send_message", {"channel": "C1", "text": "Standup at nine"})
        self.assertTrue(sent["ok"])
        v = c.verify("send_message", {"channel": "C1", "text": "Standup at nine"}, sent)
        self.assertTrue(v["verified"])
        self.assertEqual(c.act("list_channels", {})["channels"][0]["name"], "general")

    def test_notion_create_and_verify(self):
        c = NotionConnector(self.t)
        self.assertEqual(c.connect({"token": "secret_notion_test_12345"}).state, "ready")
        created = c.act("create_page", {"database_id": "db-1", "title": "Weekly notes"})
        self.assertEqual(created["id"], "page-1")
        self.assertTrue(c.verify("create_page", {"title": "Weekly notes"}, created)["verified"])
        create_call = next(c for c in self.t.calls if c["method"] == "POST" and c["url"].endswith("/pages"))
        self.assertIn("title", create_call["body"]["properties"])

    def test_linear_create_and_verify(self):
        c = LinearConnector(self.t)
        self.assertEqual(c.connect({"token": "lin_api_test_12345"}).state, "ready")
        issue = c.act("create_issue", {"team_id": "team-1", "title": "Fix login"})
        self.assertEqual(issue["identifier"], "ENG-1")
        self.assertTrue(c.verify("create_issue", {"title": "Fix login"}, issue)["verified"])
        # A different title must fail verification.
        self.assertFalse(c.verify("create_issue", {"title": "Different title"}, issue)["verified"])

    def test_trello_create_list_and_verify(self):
        c = TrelloConnector(self.t)
        self.assertEqual(c.connect({"key": "trello-key-123", "token": "trello-token-456"}).state, "ready")
        boards = c.act("list_boards", {})
        self.assertEqual(boards["boards"][0]["name"], "Roadmap")
        card = c.act("create_card", {"list_id": "list-1", "title": "Ship it"})
        self.assertEqual(card["id"], "card-1")
        self.assertTrue(c.verify("create_card", {"title": "Ship it"}, card)["verified"])
        self.assertNotIn("credential", json.dumps(c.status().dict()).lower())

    def test_telegram_bot_send_is_reported_unverifiable(self):
        c = TelegramBotConnector(self.t)
        self.assertEqual(c.connect({"token": "123456:TEST-token"}).state, "ready")
        sent = c.act("send_message", {"chat_id": "7", "text": "hello"})
        self.assertEqual(sent["message_id"], 42)
        v = c.verify("send_message", {"chat_id": "7", "text": "hello"}, sent)
        self.assertFalse(v["verified"])
        self.assertTrue(v["unverifiable"])

    def test_connector_errors_do_not_include_the_token(self):
        class Reject(FakeApiTransport):
            def request(self, *a, **k):
                return HttpResponse(401, {}, {"error": {"message": "bad token xoxb-super-secret-value"}}, "bad")
        c = SlackConnector(Reject())
        with self.assertRaises(ConnectorError) as ctx:
            c.connect({"token": "xoxb-super-secret-value"})
        self.assertEqual(ctx.exception.code, "needs_auth")
        self.assertNotIn("xoxb-super-secret-value", ctx.exception.message)


class RegistryTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.home = Path(self.tmp.name)
        self.t = FakeApiTransport()
        self.auto = FakeAutomation(ready_page())

    def tearDown(self):
        self.tmp.cleanup()

    def test_catalog_has_all_requested_connectors_with_honest_levels(self):
        reg = ConnectorRegistry(self.auto, VoiceStub(), self.home, transport=self.t)
        items = {x["id"]: x for x in reg.list()}
        for cid in ("whatsapp", "telegram", "instagram", "gmail", "drive", "calendar", "slack", "notion", "outlook", "linear", "trello"):
            self.assertIn(cid, items)
        self.assertEqual(CONNECTOR_ORDER[:2], ["whatsapp", "telegram"])
        self.assertEqual(items["whatsapp"]["build_level"], "beta")
        self.assertEqual(items["slack"]["build_level"], "built")
        self.assertEqual(items["notion"]["build_level"], "built")
        self.assertEqual(items["linear"]["build_level"], "built")
        self.assertEqual(items["trello"]["build_level"], "built")
        self.assertEqual(items["instagram"]["build_level"], "shell")
        self.assertIn("send email", " ".join(items["gmail"]["missing"]))
        self.assertTrue(items["whatsapp"]["extra"]["call"]["state"] == "idle")

    def test_api_credentials_are_saved_protected_and_restored(self):
        reg = ConnectorRegistry(self.auto, VoiceStub(), self.home, transport=self.t)
        st = reg.connect("slack", {"token": "xoxb-persisted-secret-98765"})
        self.assertEqual(st["state"], "ready")
        raw = (self.home / "connector-secrets.json").read_text()
        self.assertNotIn("xoxb-persisted-secret-98765", raw)
        self.assertNotIn("xoxb-persisted-secret-98765", json.dumps(reg.list()))
        # A fresh process/registry reconnects with the saved token.
        reg2 = ConnectorRegistry(self.auto, VoiceStub(), self.home, transport=self.t)
        self.assertEqual(reg2.status("slack")["state"], "ready")
        self.assertEqual(reg2.disconnect("slack")["state"], "disconnected")
        self.assertEqual((self.home / "connector-secrets.json").read_text().count("xoxb-"), 0)

    def test_whatsapp_registry_flow(self):
        reg = ConnectorRegistry(self.auto, VoiceStub(), self.home, transport=self.t)
        st = reg.connect("whatsapp", {})
        self.assertEqual(st["state"], "ready")
        sent = reg.act("whatsapp", "send_message", {"to": "Alice", "text": "Registry test message"})
        v = reg.verify("whatsapp", "send_message", {"to": "Alice", "text": "Registry test message"}, sent)
        self.assertTrue(v["verified"])
        self.assertEqual(reg.take_over("whatsapp")["mode"], "human")
        with self.assertRaises(ConnectorError):
            reg.act("whatsapp", "send_message", {"to": "Alice", "text": "blocked"})
        self.assertEqual(reg.hand_back("whatsapp")["mode"], "ai")


if __name__ == "__main__":
    unittest.main()
