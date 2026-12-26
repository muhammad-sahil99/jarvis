# Building and installing JARVIS on Windows

This workspace is Linux: the WinForms app and installer were **compiled** (cross-targeted), never run on Windows. The steps below are the intended path; follow the "First test on Windows" list before relying on an installer.

## 1. Build the one-file installer (on Windows 10/11 x64)

Build machine needs:

- 64-bit Windows 10 (2004+) or Windows 11
- .NET 10 SDK
- 64-bit Python 3.12 (for pip wheels and the Playwright Chromium downloader); `py -3.12` or pass `-BuildPython C:\Path\python.exe`
- Internet access at build time
- `csc.exe` from .NET Framework 4.8 (present at `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`)

```powershell
git clone <your repo> jarvis   # or use your existing checkout
cd jarvis
powershell -ExecutionPolicy Bypass -File windows\package.ps1
```

Result: `dist\release\JARVIS-Setup-<version>.exe` (version comes from `Directory.Build.props`).

What the script does:

1. Downloads the Python 3.12 embeddable runtime (`python-<version>-embed-amd64.zip`, cached in `dist\cache`) into the payload's `python\` folder.
2. Copies `python\jarvis_ai` next to the runtime and patches `python3xx._pth` to enable `Lib\site-packages` and `import site`.
3. Installs `playwright==1.55.0` (plus `greenlet`, `pyee`) into the bundled runtime's `Lib\site-packages`.
4. Downloads Playwright Chromium for win-x64 into `browsers\` (unless `-SkipBrowser`).
5. Publishes `src\Jarvis.App` as a self-contained single-file win-x64 `Jarvis.exe` (no .NET install needed on the target PC).
6. Copies docs and builds `Uninstall.exe` with `csc.exe`.
7. Zips the payload into the installer as `payload.zip` and compiles `src\Jarvis.Setup\Setup.cs` with `csc.exe` into `JARVIS-Setup-<version>.exe`.

Options: `-SkipBrowser` (smaller, no Chromium), `-PythonVersion`, `-PlaywrightVersion`, `-BuildPython`. The script throws on non-Windows because it needs `csc.exe` and a Windows Chromium build.

The installer is unsigned, so SmartScreen may show a warning. Code signing is not configured.

## 2. What the installer does

Same idea as ITACHI's per-user bootstrapper, adapted for JARVIS:

- Installs to `%LOCALAPPDATA%\Programs\JARVIS` by default (no admin rights). It refuses to mix into a non-empty folder that it does not own.
- Extracts the payload, writes `installed.txt`, creates Start menu (and optional desktop / startup) shortcuts and an entry in Windows' "Apps & features" (`HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\JARVIS`).
- If JARVIS is already installed there, asks running processes from that folder to close, then replaces files and removes stale ones.
- User data stays in `%LOCALAPPDATA%\Jarvis` and survives uninstall unless `/ALL` is passed.
- Silent modes: `JARVIS-Setup.exe /S [/D=folder] [/N]` (`/N` skips shortcuts and the uninstall registry entry).
- Uninstall: from Windows Settings, or `Uninstall.exe [/S] [/ALL]` (`/ALL` also deletes `%LOCALAPPDATA%\Jarvis`: memory, provider keys, connector tokens, browser profiles, logs).

Layout after install:

```
%LOCALAPPDATA%\Programs\JARVIS\
  Jarvis.exe              C# WinForms cockpit (self-contained)
  python\                 embedded Python 3.12 + jarvis_ai + playwright + greenlet + pyee
  browsers\               Playwright Chromium (when not built with -SkipBrowser)
  Uninstall.exe
  docs\                   INSTALL.md, CONNECTORS.md, PLAN.md
  NOTICE.md, THIRD_PARTY_NOTICES.md, README.md
%LOCALAPPDATA%\Jarvis\    user data: providers.json, quota_state.json, memory\jarvis.db,
                          connector-secrets.json, browser-profiles\, logs\agents.jsonl
```

`Jarvis.exe` starts `python\python.exe -m jarvis_ai.sidecar` with `JARVIS_HOME=%LOCALAPPDATA%\Jarvis`, `PYTHONPATH=<install>\python`, `PLAYWRIGHT_BROWSERS_PATH=<install>\browsers`, and `PYTHONDONTWRITEBYTECODE=1`.

## 3. First run

1. Launch **JARVIS** from the Start menu. If startup fails, a dialog shows the reason; installer errors in silent mode go to `%TEMP%\JARVIS-setup-error.txt`.
2. Open **Models**. `freellmapi` is pre-configured as managed-quota; add its URL (if different from the default) and a key, or add a key to a direct provider (OpenAI, Gemini, Claude, …). Use **INTROSPECT** to load models. Keys are stored by the sidecar; the window only shows hints.
3. Optional: open **Connectors**, paste a Slack/Notion/Linear/Telegram token or Trello key + token, press **Connect**. For WhatsApp or browser-site shells, press **Connect** and sign in inside the opened browser profile; use **TAKE OVER** / **HAND BACK** to pause AI input while you work.
4. Open **Chat** and send a message. Use **Agents** to inspect any agent or press **ASK STATUS**; **Teams** shows teams and their boards; **Usage** shows local quota rows; **Activity** shows chat, bridge events, approvals and connector calls.

No provider key is needed to start the app or open the UI; model calls fail with a clear `no_provider` message until a provider has a key and at least one model.

## 4. First test on Windows (do this before trusting the build)

- [ ] `windows\package.ps1` completes and prints the installer path and size.
- [ ] Installer UI opens, installs to the default folder, and creates a Start menu shortcut and an "Apps & features" entry.
- [ ] `Jarvis.exe` launches, the dark cockpit draws correctly (no clipped controls at 100% and 150% DPI, 1920×1080 and 1366×768), and closing it exits cleanly without leaving `python.exe` behind (check Task Manager).
- [ ] **Models**: add a key, INTROSPECT, SAVE PROVIDER, chat. Check `%LOCALAPPDATA%\Jarvis\providers.json` contains the key and the UI never displays it.
- [ ] **Chat**: a direct answer; a team request (agents appear in the roster, Working → Idle, board fills in Teams). Deny a risky action and confirm the agent reports it was not approved; approve one and confirm it runs and is read back.
- [ ] **Connectors**: list loads all 12 entries, build labels match `docs/CONNECTORS.md`, connect/observe/take-over/hand-back work for WhatsApp (requires sign-in) and API connectors with valid tokens.
- [ ] **Browser**: with bundled Chromium, `browser.open_tab`, `click`, `type` work on a simple public page; check the browser stays in the isolated profile under `%LOCALAPPDATA%\Jarvis\browser-profiles`.
- [ ] **Uninstall**: normal uninstall removes program files and shortcuts but keeps `%LOCALAPPDATA%\Jarvis`; `/ALL` removes data as well.
- [ ] Re-run `package.ps1 -SkipBrowser` and confirm browser actions report the `not_installed` state with setup instructions instead of crashing.

## 5. Development run without the installer

```powershell
py -3.12 -m pip install -r python\requirements.txt
py -3.12 -m playwright install chromium
dotnet run --project src\Jarvis.App\Jarvis.App.csproj
```

The app searches for `python\jarvis_ai\sidecar.py`: first `%JARVIS_PYTHONPATH%`, then `<app>\python`, `<app>\app\python`, then parent folders (repo layout). It uses `%JARVIS_PYTHON%` if set, else a bundled `python.exe`, else `python` on PATH. In dev, set `JARVIS_PYTHON` / `JARVIS_PYTHONPATH` if your interpreter is not `python`.

## 6. What was actually verified in this workspace (Linux, no Windows)

Passed here:

- `PYTHONPATH=python python3 -m unittest discover -s python/tests` → 44 tests OK.
- `dotnet test tests/Jarvis.Core.Tests` → 17 tests OK, including bridge round-trips against the real Python sidecar process, harness fallback/no-repeat/policy/lease tests, memory secret refusal, and scripted Chef/team/help-escalation flows.
- `dotnet build src/Jarvis.App -p:EnableWindowsTargeting=true` → compiles with 0 warnings (WinForms not executed).
- `dotnet build src/Jarvis.Setup/Jarvis.Setup.csproj` → `Setup.cs` compiles with C# 5 against net48 reference assemblies (installer UI not executed).

Not verified here (must be checked on Windows):

- `windows\package.ps1` end-to-end, including Python embeddable download, pip target installs and Chromium download.
- `JARVIS-Setup-*.exe` and `Uninstall.exe` runtime behaviour, shortcuts, registry, silent flags.
- Every WinForms screen's rendering and interaction.
- Real browser automation (Playwright/Chromium was not installed here), WhatsApp page classification on the live site, live API connector calls, voice output, desktop Win32 input, and anything involving audio calls.

## 7. Troubleshooting

- `no_python` / app will not start: confirm `<install>\python\python.exe` and `<install>\python\jarvis_ai\sidecar.py` exist; reinstall. In dev set `JARVIS_PYTHONPATH`.
- Browser actions say `not_installed`: the build used `-SkipBrowser`, or Chromium is missing from `<install>\browsers`. Install Playwright Chromium (build script) or use dev setup.
- `no_provider` / `no_route`: open **Models**; add a key and at least one model (INTROSPECT), or wait for a cooldown shown in **Usage**.
- Sidecar problems: see **Activity**, `%LOCALAPPDATA%\Jarvis\logs\agents.jsonl`, and any Python traceback lines the app surfaces.
- WhatsApp shows `qr_required`, `incoming_call`, `rate_limited`, etc.: those are real states surfaced from the sidecar; use **RECOVER**, finish the sign-in/call in the opened browser, then **HAND BACK**.
