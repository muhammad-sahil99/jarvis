import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


class BridgeProcessTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        env = os.environ.copy()
        env["PYTHONPATH"] = str(ROOT)
        env["JARVIS_HOME"] = self.tmp.name
        self.proc = subprocess.Popen([sys.executable, "-m", "jarvis_ai.sidecar"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, env=env, cwd=str(ROOT))
        self.events = []

    def tearDown(self):
        try:
            self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.proc.kill()
        self.tmp.cleanup()

    def send(self, rid, method, params=None):
        frame = {"id": rid, "method": method, "params": params or {}}
        self.proc.stdin.write(json.dumps(frame) + "\n")
        self.proc.stdin.flush()

    def read_until(self, rid, limit=60):
        for _ in range(limit):
            line = self.proc.stdout.readline()
            if not line:
                self.fail(f"sidecar closed stdout. stderr: {self.proc.stderr.read()}")
            frame = json.loads(line)
            if "event" in frame:
                self.events.append(frame)
                continue
            if frame.get("id") == rid:
                return frame
        self.fail(f"no reply for {rid}")

    def call(self, rid, method, params=None):
        self.send(rid, method, params)
        return self.read_until(rid)

    def test_ping_and_parallel_error_isolation(self):
        self.send("1", "ping")
        self.send("2", "providers.get")
        self.send("3", "connectors.list")
        self.send("4", "connectors.status", {})
        self.send("5", "nope.method")
        replies = {}
        for _ in range(5):
            frame = json.loads(self.proc.stdout.readline())
            if "event" in frame:
                self.events.append(frame)
                continue
            replies[frame["id"]] = frame
        self.assertEqual(replies["1"]["result"]["protocol"], 1)
        self.assertIn("config", replies["2"]["result"])
        ids = [c["id"] for c in replies["3"]["result"]]
        self.assertIn("whatsapp", ids)
        self.assertIn("slack", ids)
        self.assertEqual(replies["4"]["error"]["code"], "bad_request")
        self.assertEqual(replies["5"]["error"]["code"], "unknown_method")

    def test_provider_config_roundtrip_redacts_key(self):
        out = self.call("1", "providers.add_key", {"provider_id": "freellmapi", "key": "free-secret-key-123456"})
        self.assertEqual(out["result"]["config"]["providers"][0]["id"], "freellmapi")
        self.assertNotIn("free-secret-key-123456", json.dumps(out))
        out = self.call("2", "providers.get")
        self.assertNotIn("free-secret-key-123456", json.dumps(out))
        trust = next(p for p in out["result"]["config"]["providers"] if p["id"] == "freellmapi")
        self.assertEqual(trust["managed_quotas"], True)
        self.assertEqual(trust["models"], [])
        key_id = trust["keys"][0]["id"]
        self.assertIn("...", trust["keys"][0]["hint"])
        out = self.call("3", "providers.configure", {"provider_id": "freellmapi", "patch": {"base_url": "https://free.example/v1", "models": ["m1"]}})
        self.assertEqual(next(p for p in out["result"]["config"]["providers"] if p["id"] == "freellmapi")["models"], ["m1"])
        out = self.call("4", "providers.remove_key", {"provider_id": "freellmapi", "key_id": key_id})
        self.assertEqual(next(p for p in out["result"]["config"]["providers"] if p["id"] == "freellmapi")["keys"], [])

    def test_chat_without_provider_is_a_clean_error_then_shutdown(self):
        out = self.call("1", "ai.chat", {"messages": [{"role": "user", "content": "hello"}]})
        self.assertEqual(out["error"]["code"], "no_provider")
        out = self.call("2", "connectors.status", {"connector_id": "whatsapp"})
        self.assertEqual(out["result"]["build_level"], "beta")
        out = self.call("3", "voice.status")
        self.assertFalse(out["result"]["call_audio_ready"])
        out = self.call("4", "system.shutdown")
        self.assertTrue(out["result"]["ok"])


if __name__ == "__main__":
    unittest.main()
