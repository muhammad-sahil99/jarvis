"""Natural speech hooks. No robotic SAPI fallback anywhere in Jarvis.

The text-to-speech path uses a neural provider voice (OpenAI's speech model by
default). Two-way realtime conversation and WhatsApp call audio need more than
HTTP speech calls; those parts are scaffolded here and are not claimed as live.
"""
from __future__ import annotations

import json
import urllib.error
import urllib.request
import uuid
from pathlib import Path
from typing import Any, Callable

from .providers import HttpTransport, ProviderError, UrllibTransport

DEFAULT_VOICE = "marin"
DEFAULT_MODEL = "gpt-4o-mini-tts"


class VoiceError(RuntimeError):
    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code
        self.message = message


class VoiceService:
    """Neural text-to-speech through the user's OpenAI key. No key means no voice."""

    def __init__(self, key_getter: Callable[[], str | None], home: Path | str, transport: HttpTransport | None = None, voice: str = DEFAULT_VOICE, model: str = DEFAULT_MODEL):
        self._key_getter = key_getter
        self.home = Path(home)
        self.transport = transport or UrllibTransport()
        self.voice = voice
        self.model = model
        self._call_audio_ready = False  # set only by a working CallAudioRoute in the worker session

    def available(self) -> bool:
        return bool(self._key_getter())

    def call_audio_ready(self) -> bool:
        return bool(self._call_audio_ready and self.available())

    def status(self) -> dict[str, Any]:
        return {
            "available": self.available(), "natural_voice": True, "voice": self.voice, "model": self.model,
            "call_audio_ready": self.call_audio_ready(),
            "note": "Neural TTS is configured when available. The two-way call audio route is a separate Windows worker-session component and is not built yet.",
        }

    def speak(self, text: str, out_path: Path | str | None = None) -> dict[str, Any]:
        text = str(text or "").strip()
        if not text:
            raise VoiceError("bad_request", "There is no text to speak.")
        key = self._key_getter()
        if not key:
            raise VoiceError("no_voice_provider", "Natural voice needs an OpenAI key in Models. Jarvis will not fall back to a robotic Windows voice.")
        target = Path(out_path) if out_path else self.home / "voice" / f"speech-{uuid.uuid4().hex[:10]}.mp3"
        target.parent.mkdir(parents=True, exist_ok=True)
        body = json.dumps({"model": self.model, "voice": self.voice, "input": text[:4096], "format": "mp3"}).encode("utf-8")
        req = urllib.request.Request("https://api.openai.com/v1/audio/speech", data=body, method="POST", headers={"Authorization": f"Bearer {key}", "Content-Type": "application/json", "Accept": "audio/mpeg", "User-Agent": "Jarvis-Desktop/0.1"})
        try:
            with urllib.request.urlopen(req, timeout=60) as resp:
                audio = resp.read()
        except urllib.error.HTTPError as exc:
            raise VoiceError("voice_failed", f"The voice provider returned status {exc.code}.") from exc
        except (urllib.error.URLError, OSError) as exc:
            raise VoiceError("network", "The voice provider could not be reached.") from exc
        if not audio:
            raise VoiceError("voice_failed", "The voice provider returned no audio.")
        target.write_bytes(audio)
        return {"ok": True, "path": str(target), "bytes": len(audio), "voice": self.voice, "model": self.model, "natural": True}


class CallAudioRoute:
    """Contract for sending Jarvis speech into a call and reading the remote voice.

    A Windows worker-session implementation needs a virtual audio endpoint or a
    tested WebRTC media bridge. This base class refuses to pretend it works.
    """

    name = "unconfigured"

    def available(self) -> bool:
        return False

    def start(self, call_id: str) -> None:
        raise VoiceError("audio_route_unavailable", "No call audio route is installed in the worker session. The call needs manual takeover or the official calling adapter.")

    def stop(self, call_id: str) -> None:
        return None

    def send_agent_audio(self, pcm16: bytes) -> None:
        raise VoiceError("audio_route_unavailable", "No call audio route is installed.")

    def remote_audio(self) -> bytes:
        return b""
