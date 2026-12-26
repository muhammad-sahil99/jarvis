# Plan notes (short)

Architecture: C# host (Core + WinForms cockpit) owns tasks, agents, policy, verification and memory; Python sidecar owns model calls, quota ledger, provider config, automation, connectors and voice hooks. Bridge = newline JSON over stdin/stdout with concurrent handlers on both sides. State in `%LOCALAPPDATA%\Jarvis` (`providers.json`, `quota_state.json`, `memory\jarvis.db`, `connector-secrets.json`, `browser-profiles\`, `logs\agents.jsonl`).

Construction order and current state:

1. **Layout + bridge + GUI shell** — done in code. C# Core, Python package, WinForms cockpit (Chat, Agents, Teams, Connectors, Models, Usage, Activity, approval strip, Take over/Hand back). App cross-compiles on Linux; UI unrun.
2. **Providers, keys, quotas, routing** — done. freellmapi managed URL/key, direct providers, multi-key pools, header quota observation, cooldown, score-based fallback; secret redaction. Tested (Python + C# against sidecar).
3. **Chef, named agents, messages, teams, memory** — done. Actors with inboxes; Chef-only user channel; team leader and board; live snapshots/`AskStatus`; SQLite short/long-term memory with namespaces; scripted-agent tests pass. Real LLM conversation quality depends on the user's provider key.
4. **Verified action layer** — done. Policy/approval, execute → independent read-back, method ladder, no repeated failed fingerprints, leases, help escalation from blocked worker to leader. Tested.
5. **Browser multi-tab + virtual desktop isolation** — code done, not live-tested. OpenSky-style isolated control world locator and fallback click; persistent profile per session; desktop Win32 ctypes driver; `browser.parallel` exists in Python but agents intentionally use one verified action per tab (parallel actions are not auto-verified as a batch).
6. **Connectors** — WhatsApp beta; Slack/Notion/Linear/Trello/Telegram Bot API logic built (fake-service tests); Gmail/Drive/Calendar/Outlook/Instagram/Telegram personal are shells. Call audio routing not built. See `CONNECTORS.md`.
7. **Installer + docs** — `src\Jarvis.Setup\Setup.cs` (C# 5, per-user, payload zip, uninstaller), `windows\package.ps1` (embeddable Python + Playwright + Chromium + self-contained Jarvis.exe + csc build), `windows\INSTALL.md`, README, notices. C# 5 compile check passes on Linux; packaging and installer run are Windows-only and unverified here.

Next after Windows verification:

- Run `windows\package.ps1`, test installer/uninstaller, cockpit rendering and first-run flow from `windows\INSTALL.md`.
- Live-test browser automation, WhatsApp page flows, and API connectors with real accounts; fix selectors/states as found.
- If call audio is required: add a real duplex audio bridge (capture/playback + streaming STT/TTS) — not started.
- Further build-out: API adapters for Gmail/Drive/Calendar/Outlook; domain flows for Telegram personal/Instagram; optional per-chat model override in the UI.
