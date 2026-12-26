# JARVIS — Windows desktop cockpit

A local-first JARVIS-style assistant for Windows 10/11. The hot path, UI, orchestration, policy and memory live in **C# (.NET 10 WinForms)**. Model calls, provider quotas, browser/desktop automation, connectors and voice hooks live in **Python (`jarvis_ai`)**. They talk over a small newline-delimited JSON bridge on stdin/stdout, with concurrent request handling on both sides.

> Honest status: all non-UI code is tested here on Linux; the WinForms cockpit, the installer executable and real browser/WhatsApp automation have **not** been run in this workspace (no Windows, desktop, browser or audio devices here). See [windows/INSTALL.md](windows/INSTALL.md) for exactly what was verified and what to test first on Windows.

## What is in the repo

| Path | Role |
| --- | --- |
| `src/Jarvis.Core/` | C# core: bridge client, provider client, SQLite memory (short + long term), verified action harness with method fallback and approval broker, leases, agent actor system, teams, LLM brain |
| `src/Jarvis.App/` | WinForms cockpit (`Jarvis.exe`): Chat with reactor HUD, live agent roster, Agents, Teams, Connectors, Models, Usage, Activity, approval strip, takeover controls |
| `python/jarvis_ai/` | Python sidecar: providers + quota routing, bridge, browser automation (OpenSky technique), Windows desktop driver, connectors, voice hooks |
| `python/tests/`, `tests/Jarvis.Core.Tests/` | 44 Python unit tests + 17 C# tests (including tests against the real Python sidecar) |
| `src/Jarvis.Setup/` | C# 5 installer/uninstaller source compiled by `csc.exe` into a single `JARVIS-Setup.exe` (no admin, no separate .NET/Python install) |
| `windows/package.ps1`, `windows/INSTALL.md` | One-command Windows packaging script and honest build/run instructions |
| `docs/` | Connector status table and short plan notes |

## Quick start for development (Windows)

```powershell
# prerequisites: .NET 10 SDK, 64-bit Python 3.12
py -3.12 -m pip install -r python\requirements.txt
py -3.12 -m playwright install chromium

dotnet run --project src\Jarvis.App\Jarvis.App.csproj
```

The app finds `python\jarvis_ai` in the repo and starts it as a sidecar. If your Python is not `python` on PATH, set `JARVIS_PYTHON` to the interpreter and `JARVIS_PYTHONPATH` to the folder that contains `jarvis_ai`. First run: open **Models**, add keys (or the freeLLMAPI URL + key), then **Chat**.

Build the zero-setup installer with `powershell -ExecutionPolicy Bypass -File windows\package.ps1`; see [windows/INSTALL.md](windows/INSTALL.md).

## How the important parts work

**Model routing.** `providers.json` and `quota_state.json` belong to the Python sidecar under `%LOCALAPPDATA%\Jarvis` (or `JARVIS_HOME`). freellmapi is a managed-quota OpenAI-compatible provider; direct keys are supported for OpenAI, Gemini, Claude and others. Multiple keys per provider sit in one pool. Candidates are scored by priority, quota health, latency and recency; a 429/quota/auth/network failure puts that key/model aside and falls through to the next candidate. `400`/cancelled requests do not retry. The UI only ever sees key hints. Secrets are never hardcoded.

**Chef, agents and teams.** Chef is the only agent that speaks to you. Every agent is an async actor with an inbox (non-blocking typed messages), its own short-term trace, a private memory namespace (`agent:<name>`), and access to `shared` and `team:<id>` namespaces. For bigger work Chef forms a team with a named leader (up to six workers). The leader delegates, the board tracks assigned/done/blocked tasks, and results flow back as messages. Chef can call `AskStatus` / inspect any agent's live snapshot at any time. Memory is SQLite with FTS5 where available and a deterministic local 128-dim hashed embedding; memory refuses API-key-like secrets.

**Verified actions.** The LLM only proposes `PlannedAction`s. `TaskHarness` checks policy, executes through the sidecar (or local memory), then asks for an **independent read-back** (page text/url/title checks, desktop window check, connector history/page check). Success is reported only when that read-back passes. On failure the harness tries a genuinely different method from a ladder (e.g. `browser.click` → `browser.dom_click` → `desktop.click` when a fallback point is given; WhatsApp Send button → Enter key). Failed fingerprints (method + target + args) are never repeated. Risky actions (`send`, `call`, `delete`, `spend`, `publish`) wait for an approval card; if no UI is listening they are refused. A lease serializes one resource (e.g. the personal WhatsApp account) across agents.

**Browser and desktop.** `automation/browser.py` follows the OpenSky technique: a persistent Playwright profile per site/session, multiple tabs with per-tab locks, real pointer movement along curved paths with reading pauses, natural key timing, and a CDP isolated "control world" locator that checks the right control before dispatching a click. `browser.dom_click` is the OpenSky-style commit fallback. `automation/desktop_win.py` is a Win32 ctypes driver (foreground window, SendInput, cursor confinement, GDI screenshots) for a worker desktop. Virtual-desktop isolation is implemented as an isolated browser profile plus a separate desktop/session target for desktop input — full Windows virtual desktop creation is not automated.

**Connectors.** WhatsApp is first and browser-driven (beta). Slack, Notion, Linear, Trello and Telegram Bot use the user's own tokens through the API layer (logic tested against fake services, not live accounts). Gmail, Drive, Google Calendar, Outlook, Instagram and personal Telegram are browser-page **shells** only. Details and limits: [docs/CONNECTORS.md](docs/CONNECTORS.md).

## Tests and checks run in this workspace (Linux)

```bash
PYTHONPATH=python python3 -m compileall -q python/jarvis_ai
PYTHONPATH=python python3 -m unittest discover -s python/tests      # 44 tests, pass
dotnet test tests/Jarvis.Core.Tests/Jarvis.Core.Tests.csproj          # 17 tests, pass (incl. real sidecar over stdio)
dotnet build src/Jarvis.App/Jarvis.App.csproj -p:EnableWindowsTargeting=true   # cross-compiles, not run
dotnet build src/Jarvis.Setup/Jarvis.Setup.csproj                     # C# 5 compile check against net48 refs
```

The C# tests cover the harness ladder/no-repeat/policy/lease logic, memory actions and secret refusal, scripted-agent Chef/team/help-escalation flows, and bridge/provider round-trips against the real Python sidecar. They do **not** cover WinForms rendering or live third-party sites.

## Not built / limits you should know

- No Windows GUI, browser, audio, RDP or installer execution was possible here. Run `windows/INSTALL.md` on Windows before trusting the installer or the cockpit visuals.
- Personal WhatsApp has no official full-control API. The browser connector is beta, can break when WhatsApp changes its page, and can trigger account limits; no stealth or anti-bot evasion is attempted.
- Automatic two-way call audio routing is **not** built. `CallManager` classifies call states, can start/answer/end/decline via browser controls, and voice prompts use neural OpenAI TTS when available; it cannot hold a real conversation on the line.
- Browser "human-like" means curved motion, varied timing and read-before-click. It is not a guarantee of passing bot checks.
- Gmail/Drive/Calendar/Outlook/Instagram/personal Telegram connectors are shells; only generic page open/read/click/type + manual takeover exist.
- No Windows virtual-desktop API orchestration beyond the isolated browser profile and worker desktop target.
- Installer is unsigned; SmartScreen may warn. Code signing is not set up.
