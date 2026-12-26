# Connector status

Labels come straight from the sidecar (`connectors.list`) and are shown in **Connectors**:

- **built** — API logic exists and is tested against a fake service here; **not** tested against a live account. Needs the user's own token.
- **beta** — browser/UI automation; needs live testing and can break when the site changes.
- **shell** — opens the site in an isolated browser profile with generic page tools only (open, read, click by name, type by name, manual takeover). Domain actions are listed as missing/planned.
- **planned** — not present.

| Connector | Transport | Level | What exists now | Missing / planned |
| --- | --- | --- | --- | --- |
| **WhatsApp** (personal) | Browser (Playwright) | **beta** | Persistent profile; open/search/start chat by name; read chat; send message through the real page (text verified in chat afterward); Send-button → Enter-key fallback; 24+ page-state classifier (logged out, QR, loading, chat list, chat open, search, rate limited, incoming call, call ringing/active/ended, etc.); `CallManager` start/answer/end/decline via page controls; pause/human takeover/hand-back/resync; recover; lease-friendly. | Official WhatsApp Business API adapter (not included; personal WhatsApp has no official full-control API). Two-way call audio routing is **not built**: calls can be started/answered/ended and TTS prompts spoken, but JARVIS cannot listen and reply on the line. Live page flows untested here. |
| **Telegram Bot** | Bot API | **built** (API logic only) | `send_message` via the user's bot token; `observe` via `getMe`. | Bot API has no independent read-back, so sends are reported as unverified. No chats listing/history in the connector. |
| **Telegram (personal)** | Browser | **shell** | Generic page open/read/type/click + takeover on web.telegram.org. | Chat-by-name send flow, calls, channels admin, scheduled sends. |
| **Slack** | API | **built** (API logic only) | Token connect via `auth.test`; list channels; read messages; send message; verify via channel history read-back; observe. | OAuth browser sign-in, search, files. Needs a user/bot token from the user's own Slack app. |
| **Notion** | API | **built** (API logic only) | Token connect; search; read page; create page with content; verify created page by read-back. | OAuth sign-in, update/delete pages, databases UI. |
| **Linear** | API | **built** (API logic only) | Token connect (viewer); list teams; create issue; verify issue by read-back. | OAuth sign-in, search, updates/comments, workflow states. |
| **Trello** | API | **built** (API logic only) | Key + token connect (member); list boards/lists; read cards; create card; verify card by read-back. | OAuth sign-in, moves/updates/attachments. |
| **Gmail** | Browser | **shell** | Gmail opens in its isolated browser profile; generic page tools + takeover. | Reading inbox as data, send email, search, labels, attachments. |
| **Google Drive** | Browser | **shell** | Drive opens in its isolated profile; generic page tools + takeover. | Search files, upload, download, share. |
| **Google Calendar** | Browser | **shell** | Calendar opens in its isolated profile; generic page tools + takeover. | List/create/move events, invite guests. |
| **Outlook** | Browser | **shell** | Outlook web opens in its isolated profile; generic page tools + takeover. | Read mail as data, send email, calendar events. |
| **Instagram** | Browser | **shell** | Instagram Direct opens in its isolated profile; generic page tools + takeover. | Send DM, posts, comments, calls. |

## Notes that apply to all connectors

- **Secrets only from the user.** API connector tokens are passed to `connectors.connect` once, kept in the sidecar's protected store (`connector-secrets.json`: DPAPI on Windows, mode-0600 fallback on Linux) and never returned to the UI. `providers.json` holds model-provider keys the same way.
- **One driver per account.** Use the lease (`connector:<id>` resources) so two agents never send input to the same account at once. The browser connector also uses per-tab locks.
- **Human takeover.** `take_over` stops AI input for that connector (`human` mode); `hand_back` re-observes the page before resuming (`resync`). Actions made while paused or under human control are refused.
- **No stealth or anti-bot evasion.** "Human-like" means curved pointer paths, varied timing, reading pauses and read-before-click. That does not guarantee a site will accept automation.
- **Verification.** API sends are verified by reading the service back (Slack history, Notion page, Linear issue, Trello card). Telegram Bot sends are explicitly marked unverifiable. Browser actions verify by reading the page back.
- **Build level is deliberately blunt.** "built" here means fake-service unit tests pass. Live token calls, Telegram/Instagram page flows, WhatsApp and every browser shell still need real-account testing on Windows.
