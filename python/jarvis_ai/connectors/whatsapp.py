"""WhatsApp connector: real-world states, browser UI actions and call control.

Important limits, stated here so no caller can mistake them:
- Personal WhatsApp has no official API for chat plus voice-call control. This
  connector drives WhatsApp Web in the user's own isolated browser profile.
  WhatsApp can change the page at any time, and automation can trigger limits
  or bans. It is a beta path, not a guaranteed or officially supported one.
- The official WhatsApp Business Platform is a separate adapter (planned).
- The call state machine is built. Natural two-way speech in a call needs an
  audio route in the worker session and a configured neural voice provider.
  Without both, Jarvis answers for manual takeover and never uses a robotic
  fallback voice.
"""
from __future__ import annotations

import re
import threading
import time
from dataclasses import asdict, dataclass
from enum import Enum
from typing import Any

from ..automation.service import ActionError
from .base import Connector, ConnectorError, ConnectorStatus, ControlMode

WHATSAPP_URL = "https://web.whatsapp.com/"


class WhatsAppState(str, Enum):
    DISCONNECTED = "disconnected"
    OPENING = "opening"
    QR_REQUIRED = "qr_required"
    PAIRING = "pairing"
    SYNCING = "syncing"
    READY = "ready"
    PHONE_OFFLINE = "phone_offline"
    LOGGED_OUT = "logged_out"
    DEVICE_UNLINKED = "device_unlinked"
    BANNED = "banned"
    RATE_LIMITED = "rate_limited"
    NETWORK_LOST = "network_lost"
    UPDATE_REQUIRED = "update_required"
    TERMS_PROMPT = "terms_prompt"
    VERIFICATION_REQUIRED = "verification_required"
    POPUP_BLOCKING = "popup_blocking"
    LAYOUT_UNKNOWN = "layout_unknown"
    ENCRYPTED_MEDIA_UNAVAILABLE = "encrypted_media_unavailable"
    MEDIA_FAILED = "media_failed"
    TAB_CRASHED = "tab_crashed"
    INCOMING_CALL = "incoming_call"
    IN_CALL = "in_call"
    CALL_AUDIO_ERROR = "call_audio_error"
    MIC_DENIED = "mic_denied"
    SEND_FAILED = "send_failed"
    WRONG_ACCOUNT = "wrong_account"
    ERROR = "error"


@dataclass(frozen=True)
class FailureCase:
    state: WhatsAppState
    title: str
    recovery: str          # auto | wait | human | stop
    requires_human: bool
    what_jarvis_does: str


FAILURE_CASES: dict[WhatsAppState, FailureCase] = {
    WhatsAppState.DISCONNECTED: FailureCase(WhatsAppState.DISCONNECTED, "Not connected", "human", True, "Wait for Connect, then open WhatsApp Web."),
    WhatsAppState.OPENING: FailureCase(WhatsAppState.OPENING, "Opening", "wait", False, "Wait for the page to load, then read its state."),
    WhatsAppState.QR_REQUIRED: FailureCase(WhatsAppState.QR_REQUIRED, "QR scan required", "human", True, "Stop and show the QR page. The user scans it on their phone."),
    WhatsAppState.PAIRING: FailureCase(WhatsAppState.PAIRING, "Pairing in progress", "wait", False, "Wait for the phone to finish linking."),
    WhatsAppState.SYNCING: FailureCase(WhatsAppState.SYNCING, "Syncing chats", "wait", False, "Wait for chat sync. Do not click or send yet."),
    WhatsAppState.READY: FailureCase(WhatsAppState.READY, "Ready", "auto", False, "Chats and calls can run."),
    WhatsAppState.PHONE_OFFLINE: FailureCase(WhatsAppState.PHONE_OFFLINE, "Phone offline", "wait", False, "Wait for the phone to reconnect. After one minute, ask the user to open WhatsApp on the phone."),
    WhatsAppState.LOGGED_OUT: FailureCase(WhatsAppState.LOGGED_OUT, "Logged out", "human", True, "Stop. The user signs in again by QR."),
    WhatsAppState.DEVICE_UNLINKED: FailureCase(WhatsAppState.DEVICE_UNLINKED, "Linked device removed", "human", True, "Stop. The user links this browser again from Linked Devices."),
    WhatsAppState.BANNED: FailureCase(WhatsAppState.BANNED, "Account restricted or banned", "stop", True, "Stop all WhatsApp work. Never retry, rotate numbers or attempt to bypass a restriction."),
    WhatsAppState.RATE_LIMITED: FailureCase(WhatsAppState.RATE_LIMITED, "Rate limited", "wait", False, "Stop sends, keep the task checkpoint and wait for the cooldown. No parallel retries."),
    WhatsAppState.NETWORK_LOST: FailureCase(WhatsAppState.NETWORK_LOST, "Network lost", "wait", False, "Wait and observe again with increasing gaps. Keep the task checkpoint."),
    WhatsAppState.UPDATE_REQUIRED: FailureCase(WhatsAppState.UPDATE_REQUIRED, "WhatsApp Web update required", "human", True, "Stop. Reload once at most; if the update screen remains, ask the user."),
    WhatsAppState.TERMS_PROMPT: FailureCase(WhatsAppState.TERMS_PROMPT, "Terms or policy prompt", "human", True, "Never accept legal terms for the user. Ask them to read and accept."),
    WhatsAppState.VERIFICATION_REQUIRED: FailureCase(WhatsAppState.VERIFICATION_REQUIRED, "Security check or CAPTCHA", "human", True, "Hand control to the user. Never solve or bypass a challenge."),
    WhatsAppState.POPUP_BLOCKING: FailureCase(WhatsAppState.POPUP_BLOCKING, "Popup blocks the page", "human", True, "Read the popup text to the user and wait. Do not click unknown dialogs."),
    WhatsAppState.LAYOUT_UNKNOWN: FailureCase(WhatsAppState.LAYOUT_UNKNOWN, "Page layout not recognised", "human", True, "Stop. WhatsApp may have changed its page. Do not click by guessed coordinates."),
    WhatsAppState.ENCRYPTED_MEDIA_UNAVAILABLE: FailureCase(WhatsAppState.ENCRYPTED_MEDIA_UNAVAILABLE, "Encrypted media cannot be read here", "human", True, "Tell the user the media key is not available on this device. Ask the sender to resend or use the phone."),
    WhatsAppState.MEDIA_FAILED: FailureCase(WhatsAppState.MEDIA_FAILED, "Media download failed", "human", True, "Try one reload; if it fails again, tell the user and move on."),
    WhatsAppState.TAB_CRASHED: FailureCase(WhatsAppState.TAB_CRASHED, "WhatsApp tab crashed or closed", "auto", False, "Reopen the tab once, re-read state, then resume from the task checkpoint."),
    WhatsAppState.INCOMING_CALL: FailureCase(WhatsAppState.INCOMING_CALL, "Incoming call", "human", True, "Pause chat actions at a safe checkpoint. Alert the user and wait for their answer or decline decision."),
    WhatsAppState.IN_CALL: FailureCase(WhatsAppState.IN_CALL, "Call in progress", "wait", False, "Do not start chat UI actions during a call. Use call controls only."),
    WhatsAppState.CALL_AUDIO_ERROR: FailureCase(WhatsAppState.CALL_AUDIO_ERROR, "Call audio route failed", "human", True, "Do not keep retrying. Hand the call to the user or use the official calling adapter when available."),
    WhatsAppState.MIC_DENIED: FailureCase(WhatsAppState.MIC_DENIED, "Microphone permission denied", "human", True, "Ask the user to allow the microphone in the worker browser, then test once."),
    WhatsAppState.SEND_FAILED: FailureCase(WhatsAppState.SEND_FAILED, "Message not confirmed", "human", True, "Do not resend automatically. Read the chat and ask the user before another send."),
    WhatsAppState.WRONG_ACCOUNT: FailureCase(WhatsAppState.WRONG_ACCOUNT, "Wrong WhatsApp account", "human", True, "Stop. Show which account is linked and let the user reconnect the right one."),
    WhatsAppState.ERROR: FailureCase(WhatsAppState.ERROR, "Unknown page state", "human", True, "Stop and report the observed text. Do not guess or loop."),
}

DEFAULT_NAMES: dict[str, list[str]] = {
    "search": ["Search input textbox", "Search or start new chat", "Search"],
    "message_box": ["Type a message", "Type a message to", "Message"],
    "send": ["Send", "Send message"],
    "accept_call": ["Accept call", "Answer call", "Accept"],
    "decline_call": ["Decline call", "Reject call", "Decline"],
    "end_call": ["End call", "Hang up"],
    "voice_call": ["Voice call", "Call"],
}


def _matches(text: str, pattern: str) -> bool:
    return re.search(pattern, text, re.IGNORECASE) is not None


def classify_page(snapshot: dict[str, Any]) -> tuple[WhatsAppState, str]:
    """Map an observed page to one explicit state. Pure and testable.

    The order matters: blockers win over actions; an incoming call wins over
    ordinary work but not over a sign-in wall, restriction or security check.
    """
    flags = snapshot.get("flags") if isinstance(snapshot.get("flags"), dict) else {}
    text = " ".join(str(snapshot.get("text") or "").split())
    popups = " ".join(" ".join(str(p).split()) for p in (flags.get("popups") or []))
    all_text = f"{text} {popups}"
    url = str(snapshot.get("href") or snapshot.get("url") or "")
    if not url:
        return WhatsAppState.OPENING, "The page is opening."
    if flags.get("online") is False:
        return WhatsAppState.NETWORK_LOST, "The browser is offline."
    if _matches(all_text, r"account\s+(has been\s+|was\s+|is\s+)?banned|your account (was|has been) banned|banned from using whatsapp|account restricted"):
        return WhatsAppState.BANNED, "WhatsApp reports a restriction on this account."
    if _matches(all_text, r"too many messages|rate limit|temporarily blocked|sending messages too quickly|slow down"):
        return WhatsAppState.RATE_LIMITED, "WhatsApp reports a sending limit."
    if _matches(all_text, r"captcha|verify (that )?you are human|confirm you'?re human|security check|unusual activity|complete the security challenge"):
        return WhatsAppState.VERIFICATION_REQUIRED, "WhatsApp asks for a human security check."
    if _matches(all_text, r"device (has been |was )?(removed|unlinked)|logged out on another device|unlinked from") or flags.get("deviceUnlinked"):
        return WhatsAppState.DEVICE_UNLINKED, "This browser was unlinked as a WhatsApp device."
    if flags.get("hasQr") or _matches(all_text, r"scan this qr|scan the qr code|link with phone number"):
        return WhatsAppState.QR_REQUIRED, "Scan the QR code with WhatsApp on the phone."
    if _matches(all_text, r"terms of service|privacy policy.{0,30}(update|accept)|accept and continue|review the terms|updated terms|new terms"):
        return WhatsAppState.TERMS_PROMPT, "WhatsApp shows a terms or policy prompt."
    if _matches(all_text, r"update whatsapp|whatsapp web.{0,40}(out of date|update)|new version.{0,30}available|update your browser"):
        return WhatsAppState.UPDATE_REQUIRED, "WhatsApp Web asks for an update."
    if flags.get("hasIncomingCall") or _matches(all_text, r"incoming (video |voice )?call|is calling you"):
        return WhatsAppState.INCOMING_CALL, "A call is ringing."
    if flags.get("hasOngoingCall") or _matches(all_text, r"ongoing call|call in progress"):
        return WhatsAppState.IN_CALL, "A call is active."
    if popups and not flags.get("hasChatList"):
        return WhatsAppState.POPUP_BLOCKING, f"WhatsApp shows a dialog: {popups[:160]}"
    if _matches(all_text, r"phone.{0,40}(offline|not connected|unreachable|not reachable)|keep your phone connected|internet connection on your phone"):
        return WhatsAppState.PHONE_OFFLINE, "The linked phone appears to be offline."
    if _matches(all_text, r"logged out|you have been logged out"):
        return WhatsAppState.LOGGED_OUT, "This browser is logged out."
    if flags.get("hasChatList"):
        return WhatsAppState.READY, "Chat list is visible."
    if _matches(all_text, r"syncing|loading your chats|connecting to whatsapp|pairing") or flags.get("pairing"):
        return WhatsAppState.SYNCING, "WhatsApp is syncing or connecting."
    if flags.get("hasLoginPrompt") or _matches(all_text, r"log in to whatsapp|use whatsapp on your phone"):
        return WhatsAppState.LOGGED_OUT, "WhatsApp shows its login or link screen."
    if flags.get("readyState") == "complete" and "web.whatsapp.com" in url:
        return WhatsAppState.LAYOUT_UNKNOWN, "WhatsApp loaded, but the chat list was not recognised."
    return WhatsAppState.ERROR, "The page is not in a known WhatsApp state."


class CallManager:
    """Call state for one WhatsApp connector. One call at a time, like a real line."""

    def __init__(self, emit=None):
        self._lock = threading.RLock()
        self._state = "idle"  # idle | ringing | accepting | dialing | in_call | ended | failed
        self.call_id = ""
        self.peer = ""
        self.since = time.time()
        self.events: list[dict[str, Any]] = []
        self.ai_voice = False
        self.note = ""
        self._emit = emit or (lambda _n, _d: None)

    @property
    def state(self) -> str:
        with self._lock:
            return self._state

    def snapshot(self) -> dict[str, Any]:
        with self._lock:
            return {"state": self._state, "call_id": self.call_id, "peer": self.peer, "since": self.since, "ai_voice": self.ai_voice, "note": self.note, "recent_events": self.events[-8:]}

    def _go(self, state: str, note: str = "") -> dict[str, Any]:
        with self._lock:
            self._state = state
            self.note = note
            self.since = time.time()
            if not self.call_id:
                self.call_id = f"call-{int(self.since * 1000)}"
            event = {"call_id": self.call_id, "peer": self.peer, "state": state, "note": note, "at": self.since}
            self.events.append(event)
            if len(self.events) > 50:
                self.events = self.events[-50:]
        self._emit("connectors.whatsapp.call", event)
        return self.snapshot()

    def ring(self, peer: str = "") -> dict[str, Any]:
        with self._lock:
            if self._state in ("ringing", "in_call", "accepting", "dialing"):
                return self.snapshot()
            self.call_id = ""
            self.peer = peer
            self.ai_voice = False
        return self._go("ringing", "Incoming call. Chat actions stop at a safe checkpoint. Ask the user: answer or decline?")

    def outgoing(self, peer: str) -> dict[str, Any]:
        with self._lock:
            if self._state in ("ringing", "in_call", "accepting", "dialing"):
                raise ConnectorError("call_busy", "A call is already active.")
            self.call_id = ""
            self.peer = peer
        return self._go("dialing", "Calling.")

    def established(self, ai_voice: bool = False, note: str = "") -> dict[str, Any]:
        with self._lock:
            self.ai_voice = ai_voice
        return self._go("in_call", note or ("Jarvis voice is handling the call." if ai_voice else "Call is active. Natural voice is not configured; the user can take over."))

    def answered_by_user(self) -> dict[str, Any]:
        with self._lock:
            self.ai_voice = False
        return self._go("in_call", "The user answered the call and has manual control.")

    def decline(self) -> dict[str, Any]:
        return self._go("ended", "Call declined by the user.")

    def end(self, reason: str = "Call ended.") -> dict[str, Any]:
        with self._lock:
            self.ai_voice = False
        return self._go("ended", reason)

    def fail(self, reason: str) -> dict[str, Any]:
        with self._lock:
            self.ai_voice = False
        return self._go("failed", reason)


class WhatsAppConnector(Connector):
    id = "whatsapp"
    name = "WhatsApp"
    build_level = "beta"
    transport = "browser"
    capabilities = ["open_chat", "send_message", "read_chat", "make_voice_call", "answer_incoming_call", "decline_call", "hang_up", "manual_takeover"]
    missing = ["official Business Cloud API adapter", "automatic two-way call audio route", "media send/download", "group management", "status/updates"]

    def __init__(self, automation, voice=None, emit=None, profile: str = "whatsapp", headless: bool = False):
        super().__init__()
        self.automation = automation
        self.voice = voice
        self.emit = emit or (lambda _n, _d: None)
        self.profile = profile
        self.headless = headless
        self.tab_id: str | None = None
        self.names = {k: list(v) for k, v in DEFAULT_NAMES.items()}
        self.calls = CallManager(self.emit)
        self._whatsapp_state = WhatsAppState.DISCONNECTED
        self._snapshot: dict[str, Any] = {}
        self._last_observed = 0.0
        self._rate_limited_until = 0.0
        self._reopen_attempts = 0

    @property
    def whatsapp_state(self) -> WhatsAppState:
        return self._whatsapp_state

    def status(self) -> ConnectorStatus:
        st = super().status()
        st.extra.update({"whatsapp_state": self._whatsapp_state.value, "failure": asdict(FAILURE_CASES[self._whatsapp_state]), "call": self.calls.snapshot(), "tab_id": self.tab_id, "profile": self.profile})
        return st

    def _apply_state(self, state: WhatsAppState, detail: str) -> None:
        case = FAILURE_CASES[state]
        self._whatsapp_state = state
        with self._lock:
            self._detail = detail
            self._updated = time.time()
            if state == WhatsAppState.READY:
                self._state = "ready"; self._requires_user = False
            elif state == WhatsAppState.IN_CALL:
                self._state = "in_call"; self._requires_user = False
            else:
                self._state = state.value
                self._requires_user = case.requires_human
            if state == WhatsAppState.READY:
                self._reopen_attempts = 0
            if state == WhatsAppState.RATE_LIMITED:
                self._rate_limited_until = max(self._rate_limited_until, time.monotonic() + 60.0)
                self._last_error = detail
            elif state not in (WhatsAppState.READY, WhatsAppState.IN_CALL, WhatsAppState.SYNCING):
                self._last_error = detail
        if state == WhatsAppState.INCOMING_CALL:
            self.calls.ring(self._peer_from_snapshot())
        elif state == WhatsAppState.IN_CALL and self.calls.state in ("dialing", "ringing", "accepting"):
            self.calls.established(ai_voice=bool(self.voice and getattr(self.voice, "available", lambda: False)()), note="Call connected.")
        elif state not in (WhatsAppState.INCOMING_CALL, WhatsAppState.IN_CALL) and self.calls.state not in ("idle", "ended", "failed"):
            self.calls.end("Call is no longer visible in WhatsApp.")

    def _peer_from_snapshot(self) -> str:
        text = str(self._snapshot.get("text") or "")
        m = re.search(r"([A-Za-z0-9 ._+\-()]{2,60})\s+is calling you", text, re.IGNORECASE)
        return m.group(1).strip() if m else "unknown caller"

    def _browser(self, op: str, args: dict[str, Any] | None = None) -> dict[str, Any]:
        payload = {"profile": self.profile, "headless": self.headless}
        payload.update(args or {})
        try:
            return self.automation.execute(f"browser.{op}", payload)
        except ActionError as exc:
            if exc.code in ("missing_tab", "page_error", "navigation", "browser_start", "not_installed"):
                raise ConnectorError("tab_crashed" if exc.code in ("missing_tab", "page_error") else exc.code, exc.message, state=WhatsAppState.TAB_CRASHED.value if exc.code in ("missing_tab", "page_error") else WhatsAppState.ERROR.value) from exc
            raise ConnectorError(exc.code, exc.message) from exc

    def _observe_page(self) -> dict[str, Any]:
        if not self.tab_id:
            self._apply_state(WhatsAppState.DISCONNECTED, "Connect WhatsApp first.")
            return {"ok": False, "state": WhatsAppState.DISCONNECTED.value, "detail": "Connect WhatsApp first."}
        try:
            snap = self._browser("diagnose", {"tab_id": self.tab_id})
        except ConnectorError as exc:
            state = WhatsAppState.TAB_CRASHED if exc.code == "tab_crashed" else WhatsAppState.ERROR
            self._apply_state(state, exc.message)
            return {"ok": False, "state": state.value, "detail": exc.message, "recovery": FAILURE_CASES[state].recovery}
        self._snapshot = snap if isinstance(snap, dict) else {}
        state, detail = classify_page(self._snapshot)
        self._last_observed = time.time()
        self._apply_state(state, detail)
        case = FAILURE_CASES[state]
        return {"ok": state == WhatsAppState.READY, "state": state.value, "detail": detail, "title": case.title, "recovery": case.recovery, "requires_human": case.requires_human, "what_jarvis_does": case.what_jarvis_does, "call": self.calls.snapshot(), "observed_at": self._last_observed}

    def connect(self, args: dict[str, Any]) -> ConnectorStatus:
        url = str(args.get("url") or WHATSAPP_URL)
        if args.get("names") and isinstance(args["names"], dict):
            for k, v in args["names"].items():
                if isinstance(v, list) and v:
                    self.names[str(k)] = [str(x) for x in v]
        try:
            info = self._browser("open_tab", {"url": url, "tab_id": args.get("tab_id") or self.tab_id})
            self.tab_id = str(info.get("tab_id") or "")
        except ConnectorError as exc:
            state = WhatsAppState.NETWORK_LOST if exc.code in ("navigation", "network") else WhatsAppState.ERROR
            self._apply_state(state, exc.message)
            return self.status()
        self._apply_state(WhatsAppState.OPENING, "WhatsApp Web opened. Reading the page.")
        self._observe_page()
        return self.status()

    def observe(self) -> dict[str, Any]:
        return self._observe_page()

    def recover(self) -> dict[str, Any]:
        """One safe recovery attempt for states that permit it. Never loops."""
        case = FAILURE_CASES[self._whatsapp_state]
        if case.recovery != "auto":
            return {"ok": False, "state": self._whatsapp_state.value, "detail": case.what_jarvis_does, "recovery": case.recovery}
        if self._whatsapp_state == WhatsAppState.TAB_CRASHED:
            if self._reopen_attempts >= 1:
                return {"ok": False, "state": self._whatsapp_state.value, "detail": "The tab failed again after one reopen. Ask the user.", "recovery": "human"}
            self._reopen_attempts += 1
            self.tab_id = None
            self.connect({"url": WHATSAPP_URL})
            return {"ok": self._whatsapp_state == WhatsAppState.READY, "state": self._whatsapp_state.value, "detail": self._detail, "recovery": FAILURE_CASES[self._whatsapp_state].recovery}
        return self._observe_page()

    def _ensure_ready(self, allow_in_call: bool = False) -> None:
        # Raise the specific blocker state (qr_required, incoming_call, ...) instead of
        # a generic needs_user, so the caller knows what to tell the user.
        self._require_call_control()
        if self._whatsapp_state == WhatsAppState.IN_CALL and allow_in_call:
            return
        if self._whatsapp_state == WhatsAppState.RATE_LIMITED and time.monotonic() < self._rate_limited_until:
            raise ConnectorError("rate_limited", FAILURE_CASES[WhatsAppState.RATE_LIMITED].what_jarvis_does, state="rate_limited")
        if self._whatsapp_state != WhatsAppState.READY:
            case = FAILURE_CASES[self._whatsapp_state]
            raise ConnectorError(self._whatsapp_state.value, f"{case.title}: {case.what_jarvis_does}", state=self._whatsapp_state.value, requires_user=case.requires_human)

    def _first(self, op: str, logical: str, **kwargs: Any) -> dict[str, Any]:
        """Try the configured accessible names in order. If the page is changing, stop; do not guess."""
        last: ConnectorError | None = None
        for name in self.names.get(logical, []):
            try:
                return self._browser(op, {"tab_id": self.tab_id, "name": name, **kwargs})
            except ConnectorError as exc:
                if exc.code in ("target_not_found", "target_not_found"):
                    last = exc
                    continue
                raise
        self._apply_state(WhatsAppState.LAYOUT_UNKNOWN, f"No control named {self.names.get(logical)} was found on WhatsApp Web.")
        raise ConnectorError("layout_unknown", FAILURE_CASES[WhatsAppState.LAYOUT_UNKNOWN].what_jarvis_does, state="layout_unknown", requires_user=True)

    def _open_chat(self, name: str) -> dict[str, Any]:
        name = str(name or "").strip()
        if not name:
            raise ConnectorError("bad_request", "A chat name is required.")
        self._first("type", "search", text=name)
        time.sleep(0.35)
        # Click the chat result by its accessible name using the normal click map.
        clicked = self._click_any_name([name])
        return {"ok": True, "chat": name, "method": "browser.click", **clicked}

    def _click_any_name(self, names: list[str]) -> dict[str, Any]:
        last: ConnectorError | None = None
        for name in names:
            try:
                return self._browser("click", {"tab_id": self.tab_id, "name": name})
            except ConnectorError as exc:
                if exc.code == "target_not_found":
                    last = exc
                    continue
                raise
        raise ConnectorError("target_not_found", f"No chat or control named {names[0]} was found.", state=self._whatsapp_state.value)

    def _require_call_control(self) -> None:
        # Call buttons are available during a ring or an active call. Chat work is not.
        if self._mode == ControlMode.HUMAN_CONTROL:
            raise ConnectorError("human_control", "You have manual control of this connector. Hand it back before the AI acts.")
        if self._mode == ControlMode.PAUSED:
            raise ConnectorError("paused", "This connector is paused.")
        if self._mode == ControlMode.RE_SYNC:
            raise ConnectorError("resync", "The connector is re-reading its state after hand-back.")

    def act(self, action: str, args: dict[str, Any]) -> dict[str, Any]:
        call_actions = ("answer_call", "decline_call", "hang_up")
        if action in call_actions:
            self._require_call_control()
        else:
            self._ensure_ready()
        if action == "open_chat":
            return self._open_chat(str(args.get("name") or args.get("chat") or ""))
        if action == "read_chat":
            if args.get("name") or args.get("chat"):
                self._open_chat(str(args.get("name") or args.get("chat")))
            data = self._browser("read", {"tab_id": self.tab_id})
            return {"ok": True, "title": data.get("title", ""), "url": data.get("url", ""), "text": str(data.get("text") or "")[:8000]}
        if action == "send_message":
            to, text = str(args.get("to") or args.get("chat") or "").strip(), str(args.get("text") or "")
            if not to or not text.strip():
                raise ConnectorError("bad_request", "A chat name and message text are required.")
            if len(text) > 8000:
                raise ConnectorError("bad_request", "The message is too long.")
            if args.get("draft_only"):
                if not args.get("in_current_chat"):
                    self._open_chat(to)
                self._first("type", "message_box", text=text)
                return {"ok": True, "draft_only": True, "to": to, "text": text, "note": "Draft is in the message box. It was not sent."}
            if not args.get("in_current_chat"):
                self._open_chat(to)
            self._first("type", "message_box", text=text)
            time.sleep(float(args.get("review_pause_s") or 0.35))
            if args.get("via_enter"):
                # Alternate submission method after the Send-button path fails.
                self._browser("press", {"tab_id": self.tab_id, "keys": "Enter"})
                clicked = {}
                sent_via = "Enter key"
            else:
                clicked = self._first("click", "send")
                sent_via = "Send button"
            return {"ok": True, "to": to, "text": text, "tab_id": self.tab_id, "sent_via": sent_via, **{k: v for k, v in clicked.items() if k in ("url", "title")}}
        if action == "make_voice_call":
            to = str(args.get("to") or args.get("chat") or "").strip()
            if not to:
                raise ConnectorError("bad_request", "A chat name is required for a call.")
            self._open_chat(to)
            self.calls.outgoing(to)
            self._first("click", "voice_call")
            time.sleep(float(args.get("ring_check_s") or 1.8))
            result = self._observe_page()
            if self._whatsapp_state == WhatsAppState.IN_CALL:
                return {"ok": True, "call": self.calls.snapshot(), "state": self._whatsapp_state.value}
            state = self._whatsapp_state
            self.calls.fail(f"Call did not connect. WhatsApp state: {state.value}.")
            if state in (WhatsAppState.READY, WhatsAppState.INCOMING_CALL):
                # Ringing screen may not be recognised. Do not press call again.
                self._apply_state(WhatsAppState.CALL_AUDIO_ERROR, "The call screen was not recognised. Check manually; Jarvis will not retry.")
            raise ConnectorError("call_failed", f"The call did not connect. {FAILURE_CASES[self._whatsapp_state].what_jarvis_does}", state=self._whatsapp_state.value, requires_user=FAILURE_CASES[self._whatsapp_state].requires_human)
        if action == "answer_call":
            if self._whatsapp_state != WhatsAppState.INCOMING_CALL or self.calls.state != "ringing":
                raise ConnectorError("no_incoming_call", "There is no incoming call to answer.")
            self._first("click", "accept_call")
            time.sleep(1.5)
            self._observe_page()
            if self._whatsapp_state == WhatsAppState.IN_CALL or self.calls.state == "in_call":
                ai_voice = bool(self.voice and getattr(self.voice, "available", lambda: False)() and getattr(self.voice, "call_audio_ready", lambda: False)())
                snap = self.calls.established(ai_voice=ai_voice, note="Jarvis voice is handling the call." if ai_voice else "Call answered. Natural automatic voice is not configured; the user must take over to speak.")
                if not ai_voice:
                    self._mode = self._mode  # AI chat actions remain blocked by IN_CALL state
                return {"ok": True, "call": snap, "state": self._whatsapp_state.value}
            self._apply_state(WhatsAppState.CALL_AUDIO_ERROR, "The call did not open its audio screen after Answer.")
            self.calls.fail("Answer was pressed, but the call did not become active.")
            raise ConnectorError("call_failed", FAILURE_CASES[WhatsAppState.CALL_AUDIO_ERROR].what_jarvis_does, state="call_audio_error", requires_user=True)
        if action == "decline_call":
            if self.calls.state == "ringing":
                self._first("click", "decline_call")
                self.calls.decline()
                time.sleep(0.5)
                self._observe_page()
                return {"ok": True, "call": self.calls.snapshot()}
            return {"ok": True, "call": self.calls.snapshot(), "note": "No ringing call was tracked."}
        if action == "hang_up":
            if self._whatsapp_state not in (WhatsAppState.IN_CALL, WhatsAppState.CALL_AUDIO_ERROR):
                return {"ok": True, "call": self.calls.snapshot(), "note": "No active call was tracked."}
            self._first("click", "end_call")
            time.sleep(0.8)
            self.calls.end("Call ended by Jarvis or the user.")
            self.observe()
            return {"ok": True, "call": self.calls.snapshot(), "state": self._whatsapp_state.value}
        raise ConnectorError("unsupported", f"WhatsApp action '{action}' is not built. Missing: {', '.join(self.missing)}.")

    def verify(self, action: str, args: dict[str, Any], evidence: dict[str, Any]) -> dict[str, Any]:
        """Independent read-back after the action. Never assume the send worked."""
        if action == "send_message" and evidence.get("draft_only"):
            return {"verified": True, "detail": "Draft was typed into the message box; it was not sent.", "unverifiable_send": True}
        if action == "send_message":
            try:
                result = self.automation.verify("browser", {"profile": self.profile, "tab_id": self.tab_id, "expect": {"text_contains": [str(args.get("text") or "")[:200]]}})
            except ActionError as exc:
                return {"verified": False, "detail": exc.message}
            if not result.get("verified"):
                return {"verified": False, "detail": "The sent text was not found in the chat after sending. Do not resend automatically; ask the user.", "evidence": result.get("evidence", {})}
            return {"verified": True, "detail": "The message text is present in the chat after pressing Send.", "evidence": result.get("evidence", {})}
        if action == "read_chat" or action == "open_chat":
            return {"verified": bool(evidence.get("ok")), "detail": "Page read completed."}
        if action in ("make_voice_call", "answer_call", "decline_call", "hang_up"):
            obs = self._observe_page()
            snapshot = self.calls.snapshot()
            if action == "hang_up":
                ok = snapshot["state"] in ("ended", "failed", "idle") and self._whatsapp_state not in (WhatsAppState.IN_CALL,)
                return {"verified": ok, "detail": "Call ended and WhatsApp no longer shows a call." if ok else "WhatsApp still shows a call.", "evidence": {"whatsapp_state": self._whatsapp_state.value, "call": snapshot}}
            if action == "make_voice_call":
                ok = snapshot["state"] == "in_call"
                detail = "Call is connected and visible in WhatsApp." if ok else f"Call is not connected. State: {snapshot['state']}."
                return {"verified": ok, "detail": detail, "evidence": {"whatsapp_state": obs.get("state"), "call": snapshot}}
            if action == "answer_call":
                ok = snapshot["state"] == "in_call"
                return {"verified": ok, "detail": "Call is active." if ok else "Call did not become active.", "evidence": {"whatsapp_state": obs.get("state"), "call": snapshot}}
            ok = snapshot["state"] in ("ended", "failed")
            return {"verified": ok, "detail": "Call was declined." if ok else "Call state is unclear.", "evidence": {"whatsapp_state": obs.get("state"), "call": snapshot}}
        obs = self._observe_page()
        return {"verified": bool(obs.get("ok")), "detail": str(obs.get("detail", "")), "evidence": {"whatsapp_state": obs.get("state")}}

    def take_over(self) -> ConnectorStatus:
        """Human takes direct control. For a ringing call, that means the user answers in the worker browser."""
        return super().take_over()

    def hand_back(self) -> ConnectorStatus:
        st = super().hand_back()
        return st

    def disconnect(self) -> ConnectorStatus:
        self.tab_id = None
        self._whatsapp_state = WhatsAppState.DISCONNECTED
        return super().disconnect()
