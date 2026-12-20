# Помошник (Pomoshnik) — voice desktop assistant for a blind Macedonian NVDA user

This file is the contract between the parts. Change it only together with every part that depends on it.

## What it does

1. The user holds **Right Ctrl** and speaks Macedonian. A short rising tone plays at the start and a falling tone at the end. Holding only records; the running turn is not touched until the transcript is back.
2. The audio (16 kHz, mono, 16-bit WAV) goes to **ElevenLabs Speech-to-Text** (`model_id=scribe_v2`, `language_code=mk`).
3. The text goes, as one user turn (with a context line, see below), to a long-lived **Claude Code** process (the user's own Claude subscription) running headless with:
   - `browser` = Playwright MCP, **connected over CDP to the app's own browser** (installed **Brave** with built-in Brave Shields ad blocking for YouTube/Facebook, or Google Chrome as automatic fallback; dedicated profile, started and watched by the app's `BrowserHost`)
   - `desktop` = Windows-MCP (UI Automation), for everything outside the browser
   - `pomoshnik` = the app's **own MCP server** (HTTP on 127.0.0.1, see below): Facebook reader, YouTube, contacts, profile, documents, weather, browser handoff
   - the built-in **WebSearch** and **WebFetch** tools (research without opening the browser)
   - the account's **claude.ai Google connectors** (Gmail, Google Calendar, Google Drive) if the helper connected them on claude.ai; every other connector is kept out
4. Claude's text is spoken **through NVDA** sentence by sentence as it streams in (see "Early speech"): through the app's own NVDA add-on "Pomoshnik Bridge" (a lower voice, and NVDA does not talk over the reply; see "NVDA bridge"), else nvdaControllerClient.dll. If NVDA is not running, it falls back to Windows SAPI (see "Speech without NVDA").
5. **The app is the gatekeeper for risky actions.** Every tool call is asked to the app over the stream-json permission protocol. Read-only and navigation tools are allowed at once; sending, posting, deleting, buying, paying (and the Google connector tools that send or change things) are read back to the user by the app itself, and the user's next utterance («да» / «не») decides. Shell escapes are always denied. Rules: `src/Pomoshnik/ToolRules.cs`. Claude's own read-back (`agent/system-prompt.md`) remains for anything the app does not gate.

## Repository layout

```
pomoshnik/
  ARCHITECTURE.md            this file
  agent/system-prompt.md     Claude's behaviour rules (replaces Claude Code's default system prompt)
  agent/mcp.template.json    MCP config with placeholders, filled in by the app at start-up
  agent/readers/facebook.js  repairable page script of the Facebook reader (selectors at the top, VERSION string)
  agent/readers/youtube.js   repairable page script of youtube_play / youtube_control
  nvda-addon/                the NVDA add-on "Pomoshnik Bridge" (manifest.ini, locale/mk/manifest.ini,
                             globalPlugins/pomoshnikBridge.py); build.ps1 packs it -> dist/pomoshnikBridge.nvda-addon
  src/Pomoshnik/             C# .NET 9 WinForms tray app (net9.0-windows, win-x64)
    BrowserHost.cs           owns the agent's browser (Brave with Chrome fallback, CDP port, restart, tab list, page JavaScript for the app)
    McpConfig.cs             writes mcp.json (+ servers registered in code) and the MCP server allowlist
    ToolRules.cs             the permission table, risky-word patterns and the narration phrases (edit here)
    FastCommands.cs          fast commands without Claude: phrase and program alias tables (edit here), parse, execute
    PermissionGate.cs        applies ToolRules to each can_use_tool request, builds the spoken summaries
    McpHttpServer.cs         the in-app MCP server (Streamable HTTP, JSON responses, bearer token)
    AppTools.cs              its tools; FacebookReader.cs, ReadingQueue.cs, SettingsController.cs, YouTubePlayer.cs,
                             UserFiles.cs (contacts/profile/helper line), NameMatcher.cs, Documents.cs, Weather.cs
                             implement them; PageScripts.cs loads agent/readers
    ContactsForm.cs          keyboard/NVDA-accessible WinForms editor for contacts.json and profile.json (with Notepad fallback)
    DocumentScope.cs         the one folder scope of find_documents / list_documents / read_document
    DocumentIndex.cs         find_documents: text cache, background indexer, matching and ranking (see "Document search")
    WindowsSearch.cs         the Windows Search index engine of find_documents (ADO, 2 s cap)
    WindowFocus.cs           foreground checks and restore (background mode), window listing/focus, the handoff
    NvdaBridge.cs            the named pipe server the NVDA add-on connects to; Speech.cs routes lines through it
    AudioDucker.cs           lowers other programs' audio while he talks / it speaks
    Recorder.cs              16 kHz mono WAV mic capture with ~450 ms rolling pre-buffer and muted-mic peak check
    Sentences.cs             where a complete sentence ends (early speech)
    ElevenLabsRealtimeStt.cs realtime STT over WebSocket (on by default, batch fallback; tray menu toggle)
    TestHooks.cs             hidden --test-* self-checks (including --test-safety-suite)
  installer/Pomoshnik.iss    Inno Setup 6 script -> dist/PomoshnikSetup.exe
  installer/install-deps.ps1 check-then-install dependencies (called by the installer)
  installer/build.ps1        one command: publish app, pack the NVDA add-on, fetch vendor files, compile installer
  vendor/nvda/               nvdaControllerClient.dll (x64), fetched by build.ps1, not committed
  dist/                      build output
```

## Installed layout (per-user, no admin needed for the app itself)

| What | Path |
|---|---|
| App files | `%LOCALAPPDATA%\Programs\Pomoshnik\` : `Pomoshnik.exe`, `nvdaControllerClient.dll`, `agent\system-prompt.md`, `agent\mcp.template.json`, `agent\readers\*.js` |
| Settings | `%APPDATA%\Pomoshnik\settings.json` |
| His contacts and profile (written by a helper or by voice) | `%APPDATA%\Pomoshnik\contacts.json`, `%APPDATA%\Pomoshnik\profile.json` (JSON with // comments allowed; `--edit-contacts` / `--edit-profile` and Start menu shortcuts «Помошник – контакти», «Помошник – податоци за него» open the accessible WinForms `ContactsForm` editor, with a button to open raw JSON in Notepad) |
| Saved volumes while ducked | `%LOCALAPPDATA%\Pomoshnik\workspace\duck-state.json` (restored at the next start if the app died while ducking) |
| Claude working dir + generated MCP config | `%LOCALAPPDATA%\Pomoshnik\workspace\` (`mcp.json` written at every Claude start; `connectors.json` = connectors seen at the last start; `.playwright-mcp\` = Playwright snapshot files, capped at 50 MB) |
| Browser profile used by the agent | `%LOCALAPPDATA%\Pomoshnik\brave-profile\` (or `%LOCALAPPDATA%\Pomoshnik\chrome-profile\` when falling back to Google Chrome) (+ `pomoshnik-devtools-port.txt`, the CDP port the app started the browser with) |
| Logs and transcripts | `%LOCALAPPDATA%\Pomoshnik\logs\` (`YYYY-MM-DD.log` = operational log, privacy-safe `[N chars]` transcript summaries, 14-day retention; `transcripts-YYYY-MM-DD.log` = full spoken transcripts, 3-day retention; cleaned automatically at start-up; never log the API key) |
| Document search cache | `%LOCALAPPDATA%\Pomoshnik\docindex\` : `catalog.bin` (path, size, modification time, status and words of every document in scope), `texts\<hash>.cache` (extracted text, first 200,000 characters). Local, not roaming; safe to delete (rebuilt in the background). |
| Autostart | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` value `Pomoshnik` = `"<app>\Pomoshnik.exe"` |
| NVDA add-on | `<NVDA config>\addons\pomoshnikBridge\` (`%APPDATA%\nvda`, or `%LOCALAPPDATA%\nvda` when NVDA was installed with configInLocalAppData); the package is kept in `<app>\setup\pomoshnikBridge.nvda-addon`. The app writes `workspace\nvda-bridge.json` (connected, versions, pid) for `--check`. |

Test overrides (environment): `POMOSHNIK_NVDA_CONFIG_DIR` (the NVDA config folder of a test NVDA started with `--config-path`; where the app and `--check` look for the add-on), `POMOSHNIK_BRIDGE_TEST_INJECTED_KEYS=1` (self-tests only: the add-on counts injected keys as his, so SendInput can stand in for him), `POMOSHNIK_AGENT_DIR` (agent folder), `POMOSHNIK_CHROME_PROFILE` (throwaway profile), `POMOSHNIK_MODEL` (cheaper model), `POMOSHNIK_DATA_DIR` (one folder replaces both `%LOCALAPPDATA%\Pomoshnik` and `%APPDATA%\Pomoshnik`: settings, contacts, profile, workspace, logs; the single-instance mutex then gets a name derived from it, so a dev instance runs next to the installed one; if `<data>\documents` exists, it is the document tools' only root (its `Downloads`, `Documents`, `Desktop` subfolders get their Macedonian place names) instead of his real folders).

## settings.json

```json
{
  "elevenLabsKeyProtected": "<base64 of DPAPI CurrentUser-protected UTF-8 key>",
  "model": "sonnet",
  "effort": "low",
  "sttLanguage": "mk",
  "pushToTalkKey": "RControlKey",
  "googleConnectors": true,
  "duckLevel": 15,
  "sttRealtime": true,
  "sttRealtimeModel": "scribe_v2_realtime",
  "fastCommands": true,
  "assistantVoice": "pitch",
  "assistantPitchOffset": -12,
  "assistantRateOffset": 0,
  "announceFocusAfterTurn": true,
  "earconVolume": 100,
  "autoListenAfterQuestion": false,
  "idleResetMinutes": 25
}
```
Missing fields take the defaults shown. Unknown fields are kept. `fastCommands: false` = every utterance goes to Claude (see "Fast commands"). `googleConnectors: false` = browser only (adds `--strict-mcp-config` and `ENABLE_CLAUDEAI_MCP_SERVERS=false`). `duckLevel` 0–100 = other programs' volume while ducked, in percent of their own volume; 100 = ducking off. `earconVolume` 0–100 = volume of earcon tones (0 = muted). `sttRealtime: true` (default) = stream to ElevenLabs realtime STT first, falling back to batch STT on any failure. `assistantVoice` (`pitch` | `same`), `assistantPitchOffset` (−40…40), `assistantRateOffset` (−40…40) and `announceFocusAfterTurn` are sent to the NVDA bridge add-on on connect and pushed live whenever changed via `SettingsController` (no restart needed). `autoListenAfterQuestion: true` briefly opens the mic automatically after the assistant ends a reply with a question (off by default). `idleResetMinutes` (0–240, default 25; 0 = off) automatically resets the Claude conversation after that many idle minutes to keep context small and fast (browser tabs and music stay).

## Pomoshnik.exe command line (the installer depends on these)

| Command | Behaviour | Exit code |
|---|---|---|
| *(none)* | Start the tray app (single instance via named mutex `Local\Pomoshnik`; a second start just exits 0). Starts the agent's browser (Brave, or Chrome fallback). | 0 |
| `--set-elevenlabs-key <key>` | Validate with `GET https://api.elevenlabs.io/v1/user` (header `xi-api-key`); on success save DPAPI-protected to settings.json | 0 ok, 2 key rejected, 3 network error |
| `--open-browser-profile` | Open Gmail, Facebook and YouTube in the agent's browser (Brave, or Chrome fallback) so a sighted helper can log in once. If the app's browser is running, the tabs open in it (CDP `/json/new`); otherwise the browser is started exactly as BrowserHost starts it (same profile and port), so the tray app can use it afterwards. The browser does not have to be closed afterwards. Logins work because this is a normal Brave/Chrome window, not a Playwright-launched one. | 0 (1 if neither Brave nor Chrome is installed) |
| `--text "<command>" [--answer "<utterance>"] [--then <s> "<utterance>"] [--no-wait]` | Developer/test mode: skip mic and STT, send the text to the agent, print every spoken line to stdout (and speak it), exit when the turn ends. Test hooks: `--answer` is said when the app asks to confirm; `--then` is said `<s>` seconds after the start (e.g. `стоп`). It first waits until the MCP servers are connected (prints `WARM mcp_ready=<ms> ms after start`, like the tray app where the process starts long before he speaks); `--no-wait` sends at once (cold start). Prints a `TIMING` line per turn. The browser is left running. The in-app MCP server runs in this mode too. | 0 |
| `--set-profile key=value ...` | Write allowed string fields (`helperName`, `helperPhone`, `name`, `city`) into `profile.json` in place while preserving `//` comments (used by the installer's helper/city page; empty values are skipped) | 0 ok, 1 bad key, 3 I/O error |
| `--edit-contacts` / `--edit-profile` | Open the accessible WinForms `ContactsForm` editor on the Contacts or Profile tab (with a button to open the raw JSON file in Notepad; runs next to the tray app) | 0 |
| `--check` | Print a status line for each dependency (claude, logged in, node/npx, uvx, browser (Brave / Chrome), NVDA running, ElevenLabs key, agent files), an `NVDA bridge add-on: connected / installed / missing` line (`OK` / `WARN`, never fails the check: without it the DLL path works; "connected" is found by hosting the pipe for up to 3.5 s, or from the running tray app's `nvda-bridge.json`), a `Windows Macedonian voice: present / missing` line (`OK` / `WARN`, never fails the check: only needed with NVDA off) and an `INFO` line for the Google connectors seen at the last start | 0 all ok, 1 otherwise |

Hidden self-checks (no agent turns): `--test-reader [posts]` (Facebook reader on the agent's browser: start, read N posts, diagnostics; exit 2 if the start failed), `--test-tool <name> [json]` (call one in-app tool over real HTTP), `--test-browser` (background mode, his other browser instances, YouTube in the background and minimized, ducking values), `--test-webfetch <url>…` (the WebFetch gate's verdicts), `--test-sentences "<text>"` (sentence chunks of early speech), `--test-stt-realtime <wav>` (realtime STT on a 16 kHz mono WAV, then batch for comparison), `--test-weather [place] [day]` (the weather tool against Open-Meteo), `--test-narration` (narration phrase per sample tool call), `--test-browser-race` (browser start serialization with a fake launcher and a temp profile; never starts the browser; exit 1 on a failed scenario), `--test-fast "<utterance>"` (the fast command it would run and what that would do; nothing is executed), `--test-fast-suite` (table-driven check of the fast command patterns, positives and must-go-to-Claude negatives; exit 1 on a failure), `--test-safety-suite` (offline regression suite for `Utterances.IsYes` positives & Macedonian subjunctive negatives, `PermissionGate.Decide` array shortcuts / shell escapes / draft deletion / voice settings / browser snapshot ref checks, and `ProfileSetter.SetField` comment preservation; never launches the browser; exit 1 on a failure), `--test-find "<query>" [after] [before] [--cold]` (find_documents with each engine, combined / own cache / Windows index, with timings and the text Claude gets; `--cold` deletes the cache first), `--test-find-suite [--cold]` (the document search test table: hit@1 and hit@3 per engine, timings, cold first query and time to read everything; exit 1 if the combined engine misses a top-3 hit or returns the excluded document).

## BrowserHost (the app owns Brave, with Chrome fallback)

- **Browser selection & profile:** Prefers installed **Brave** (`brave.exe`) with its dedicated profile `%LOCALAPPDATA%\Pomoshnik\brave-profile\`, so Brave Shields automatically blocks YouTube and Facebook ads with no extensions needed. If Brave is not installed, automatically falls back to Google Chrome (`chrome.exe`) with `%LOCALAPPDATA%\Pomoshnik\chrome-profile\`.
- Started by the tray app at start-up (and lazily before any browser tool call if the browser was closed, also in `--text` mode). Command: `brave.exe` (or `chrome.exe`) `--user-data-dir=<brave-profile|chrome-profile> --remote-debugging-port=<port> --no-first-run --no-default-browser-check --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --disable-background-timer-throttling --autoplay-policy=no-user-gesture-required`, started with CreateProcess (no inherited handles, `SW_SHOWNOACTIVATE`; ShellExecute as fallback). The extra flags keep a covered/unfocused window rendering, running timers and playing media, and let YouTube start without a click.
- **Background mode: it never takes his focus.** Chromium still activates its first window despite `SW_SHOWNOACTIVATE`, so for 3 s after the start the app gives the foreground back whenever the agent's browser took it. New tabs open with `Target.createTarget {background:true}` on the browser WebSocket (`/json/new` as fallback). Every app-side tab activation (`/json/activate`, needed because Chromium does not load media or render in a tab that was never visible) is followed by the same restore. `WindowFocus.RestoreIfAgentChromeTook(previous, pid)` acts only when the new foreground window belongs to the agent's browser process (found by WMI: the `brave.exe`/`chrome.exe` with our `--user-data-dir` and no `--type=`), so a window he opened himself is never pushed back. The Assistant also records the foreground window at the start of a turn and restores it after each browser tool result and at the end of the turn, unless the turn was a handoff. **The only way the agent's browser comes to the front is the handoff** (`focus_browser_tab`: activate the tab, then bring its window forward with SetForegroundWindow after an injected unassigned key, VK 0xE8).
- **His own everyday browser** (Chrome, Brave, Edge, etc.) is a separate process (different user-data-dir, so Chromium never merges the two). The app never enumerates, attaches to or focuses windows of other browser processes.
- Port: if the browser is answering on the port in the profile's `DevToolsActivePort` or the one saved in `pomoshnik-devtools-port.txt`, reuse it; else reuse that saved port if it is free; else a random free port, **saved at once**. The choice is made under the profile's cross-process start lock (named mutex `Local\Pomoshnik-Chrome-<hash of the profile path>`), so the tray app (autostart) and `--open-browser-profile` (installer) starting at the same moment agree on one port. (Seen in a real log before this: two browser launches 110 ms apart on two random ports and the same profile, handed off to each other and both exited; neither port opened.)
- Start: `EnsureRunning` is serialized in the process (lock) and across processes (the same named mutex); after taking it, it checks the port again, so concurrent callers share one launch (`EnsureRunning` returns whether this call started the browser; `--open-browser-profile` opens its sign-in tabs in the running browser otherwise). A browser process on our profile that does not answer on our port (stuck, or started some other way) would swallow the launch: after 3 s it is killed (only processes whose command line has our `--user-data-dir`). A launch that does not open the port within 20 s, or whose process exits without opening it (handed off), is retried once; then `ChromeBlockedLine`. The port stays fixed for the app's lifetime, so after the browser is closed and restarted, Playwright MCP reconnects by itself on its next tool call (verified with 0.0.88). The browser binds the port to 127.0.0.1 only (its default; checked with netstat).
- **Risk:** any local process running as this user can drive the logged-in browser through this port (read his mail, act as him). Mitigations: 127.0.0.1 only, random port, a separate profile. Do not expose it further.
- Restarting or killing the Claude process (crash, «нов разговор») leaves the browser and every tab running: Playwright MCP 0.0.88 in `--cdp-endpoint` mode does not close tabs when it disconnects (verified). The app does not close the browser when it exits.
- If the browser is already open on the profile without our port (started some other way), it cannot be attached: the user hears «Прелистувачот на помошникот е веќе отворен на друг начин. Затворете го прелистувачот и обидете се повторно.»
- `ListTabs()` (CDP `/json/list`, pages only), `OpenTab(url)` (background tab), `ActivateTab`, `FocusTab` (handoff), `CallAsync(tab, method, params)` (any CDP command over the tab's own WebSocket) and `EvaluateAsync(tab, js)` are there for the app itself (context line, Gmail compose read-back, reader mode, YouTube); they use no AI tokens. `browser_evaluate` stays forbidden for the agent.

## Repairable page scripts (agent/readers/*.js)

Each file is one JavaScript expression (an arrow-function IIFE) that returns an object of functions. The app evaluates `(<file text>).<function>(<JSON args>)` in a tab (`PageScripts.CallAsync`) and reads the file again whenever its modification time changes: a reader broken by a site redesign is fixed by editing the SELECTORS at the top of the file and raising VERSION, without rebuilding or restarting. Every result carries `version` and `diagnostics` (counts of candidates, parsed items, skipped ads…), which the app logs.

- `facebook.js`: `extract(knownKeys, maxNew)` → `{version, status: ok|logged_out|no_feed, posts:[{key, author, time, text, images, video, alts, sponsored…}], diagnostics}`; `hasMore`, `scrollTo(key)`, `loadMore`, `imageArea(key)` (rect for Page.captureScreenshot), `comments(key)`, `like(key)`, `focusCommentBox(key)`, `activeBoxText`, `snapshot(maxChars)` (the article elements only, as plain text, for the AI fallback). Selectors cover the English and Macedonian Facebook UI.
- `youtube.js`: `search(query, max)` (fast path: fetches `/results?search_query=` from inside any youtube.com page and reads `ytInitialData`: `videoRenderer` and video `lockupViewModel` entries; ad slots, Shorts and Mixes/playlists are skipped), `results(max)` (fallback: scrapes the rendered results page), `state()`, `ensurePlaying()` (skip ad, unmute, play), `control(action)`.

## In-app MCP server `pomoshnik`

`McpHttpServer` listens on `http://127.0.0.1:<random port>/mcp` (TcpListener; also in `--text` mode) and is registered with `McpConfig.Register("pomoshnik", {"type":"http","url":…,"headers":{"Authorization":"Bearer <random token>"}})`. Protocol: MCP Streamable HTTP with plain JSON responses (POST only; GET → 405; notifications → 202; wrong token → 403); methods `initialize` (echoes a supported protocol version), `ping`, `tools/list` (with `readOnlyHint`), `tools/call` (2 minute timeout). Tool names reach Claude as `mcp__pomoshnik__<name>`. All tools only read, except the reader, YouTube and handoff actions, and `facebook_post_like` / `facebook_post_comment` (the comment is confirmed by PermissionGate).

| Tool | What it does |
|---|---|
| `facebook_reader_start` / `facebook_reader_stop` | Reader mode (below) |
| `facebook_post_image`, `facebook_post_comments`, `facebook_post_like`, `facebook_post_comment(text)` | Act on the current post: element screenshot (≤ 1100 px) + Facebook's alt text; first comments; like; comment (Input.insertText into the post's box, Enter, verified) |
| `youtube_play(query, pick=1)` | Background tab; results through `youtube.js search` (fallback: render and scrape the results page); navigate to result `pick` (cached per query, so «друга» costs no new search); make the tab visible without focus; unmute, play, skip ads until `currentTime` advances; returns title, channel, duration and 3 alternatives |
| `youtube_control(action)` | pause, play, next, previous, volume_up, volume_down, mute, forward, back (10 s), status, on the playing YouTube tab, without bringing it forward |
| `focus_browser_tab(url_or_title)` | The handoff: the tab (opened if it is a URL and no tab matches) comes to the front |
| `weather(place?, day?)` | Open-Meteo, no key: geocoding (`language=mk`, a result in North Macedonia preferred) then `/v1/forecast` (current + 7 days: weather_code, min/max, precipitation probability, wind; `timezone=auto`); 5 s timeout per call. Default place: `city` from profile.json, else Skopje. day: денес, утре, задутре, a weekday, викенд, yyyy-MM-dd. Returns short Macedonian lines, WMO codes as words (ведро, облачно, дожд, снег, магла, грмежи…), the asked-for day first. |
| `find_contact(name)` | Fuzzy match in contacts.json (Cyrillic→Latin transliteration, j/y→i, doubled letters, Levenshtein, nicknames; threshold 0.72; a clear winner leads by ≥ 0.12, otherwise up to 5 candidates for Claude to ask about) |
| `about_user()` | profile.json without the helper fields |
| `find_documents(query, modified_after?, modified_before?, kind?)` | Documents by content or name anywhere in the document scope; up to 5 results, best first, each with name, spoken place («Документи › Работа › 2025»), date, a ~150-character excerpt and the full path (see "Document search") |
| `list_documents(folder?, query?)` / `read_document(path_or_name, part=1)` | Same scope as find_documents (`DocumentScope`: junctions, symbolic links, hidden and excluded folders rejected on every path). PDF (PdfPig), .docx (OpenXml), .odt (content.xml), .rtf (own parser), .txt / .md (UTF-8, UTF-16, Windows-1251). Parts of 2,500 characters; scanned PDFs with almost no text layer support page-image vision reading (returning rendered page images for Claude to read aloud); a OneDrive file that is only in the cloud is not read. |
| `open_app(name)` | Open a Windows program in one fast step via `FastCommands.LaunchByName` (alias table or Start Menu shortcuts, same shell/uninstaller exclusions) and bring its window to the front for NVDA. Preferred over `mcp__desktop__App`. |
| `list_windows()` | Instant (~5 ms) list of visible open top-level windows with titles, process names and `[активен]` marker (`WindowFocus.ListWindows`), avoiding slow desktop snapshots when checking open windows. |
| `focus_window(query)` | Bring an already-open window matching by title or process name to the front and hand keyboard/NVDA focus over (`WindowFocus.FocusWindowByQuery`). |
| `read_queue_start(title, text)` / `read_queue_stop()` | Universal tap-to-read mode (`ReadingQueue.cs`): splits long emails, web articles or document excerpts into natural ~260–380 character chunks along paragraph/sentence boundaries; Right Ctrl tap advances, double tap goes back, holding Ctrl lets him ask Claude about the current chunk with zero AI latency per chunk. |
| `get_status()` | Concise Macedonian summary (`SettingsController.GetStatusSummary`): NVDA bridge status, assistant voice pitch/rate, realtime STT, auto-listen, ducking, model/effort, profile city/helper, and quota/rate-limit info. |
| `change_setting(action, key?, value?, name?, nicknames?, emails?, phones?, note?)` | Safe voice control (`SettingsController.cs`) with a 10-step undo history: `set`, `undo`, `reset_voice`, `add_contact`, `update_contact`, `delete_contact`. Safe preference/voice/NVDA keys apply live; risky keys (`model`, `effort`, `helperName`, `helperPhone`) and contact edits are confirmed by `PermissionGate`; secrets/keys are denied. |

## Document search (find_documents)

«најди го документот за договорот со Марко од минатата недела» is one fixed tool call (the model has no shell and must not search with Explorer or the desktop tools): `find_documents(query, modified_after?, modified_before?, kind?)`. The model computes the ISO dates from the context line's date; `kind` = word (.docx .odt .rtf), pdf, text (.txt .md) or any.

- **Scope** (`DocumentScope.cs`, shared by find_documents, list_documents and read_document): his whole user profile recursively (Documents, Desktop, Downloads, OneDrive*, Pictures, Music, Videos and any other folder), known folders redirected outside it, and every other fixed non-system drive from its root. Never entered: AppData, hidden folders, system folders (except his known folders, which may carry the system flag), Windows, Program Files, ProgramData, $Recycle.Bin, System Volume Information, node_modules, bin, obj, packages, __pycache__, site-packages, and every folder starting with "." or "$". Junctions and symbolic links are never followed (OneDrive cloud placeholders are not links and are followed; a cloud-only file is matched by name but not downloaded). read_document re-checks every folder between the root and the file.
- **Engine 1, the app's own text cache** (`DocumentIndex.cs`, always works): a catalog of every supported file (path, size, modification time, status, its distinct words as `NameMatcher.Key`s) in `<local data>\docindex\catalog.bin`, and the extracted text (first 200,000 characters; files up to 50 MB; `Documents.ExtractText`, PDFs with PdfPig word extraction without layout analysis) in `docindex\texts\<hash>.cache`. A background thread (below-normal priority, started when the in-app MCP server is created) loads the catalog, walks the scope (known folders first), reads new and changed files newest first, then follows FileSystemWatcher events and walks again every 30 minutes. A query first reads the files the watcher marked; if the cache is cold (no catalog, or more than 20 files unread) it waits up to 2.5 s for the walk, reads the Windows index's hits first (most terms, Word/text before PDF, small files first), then files whose names match, then the newest, until about 3.8 s, and says «Сè уште ги читам документите на компјутерот (прочитани X од Y), па можеби има уште.».
- **Engine 2, the Windows Search index** (`WindowsSearch.cs`): `Search.CollatorDSO` through ADO (COM late binding, no package), one `CONTAINS` query per term on its own thread and connection, `SCOPE` = the roots, `System.FileExtension` and `System.DateModified` filters. A stem of 5+ letters is a prefix (`"догов*" OR "dogov*"`), a shorter one its inflected forms («стан», «станот», «станови»…; `стан*` would match стандард). The caller waits at most 2 s (1.3 s on a warm cache) and takes what arrived; a query still running makes the next one report busy, an error rests the engine for a minute, the row loop is bounded. Hits outside the scope are dropped; hits the cache has not read are read on the spot when there is time.
- **Matching**: each query word becomes a key (Cyrillic, Latin-transliterated and English spellings meet), stop-words go (за, од, на, со, документ…, фајл, најди, минатата, недела, the, my, file…), and one or two Macedonian endings are stripped (-от, -та/-то/-те only after a vowel, -ите, -ата, -ови, -иот, -а, -о…: договорот → договор, Марковиот → Марко, писмото → писм). A stem of 5+ letters matches every word starting with it minus its last two letters (at least 5); a shorter stem must equal the word's own stem.
- **Ranking**: 10 × distinct terms matched (content, file name or folder names) + 4 × each matched term's rarity weight (0.5–1.5, IDF) + 3 per term in the name + 3 when all terms match + recency (≤ 1.5, 60-day decay); then for the best 25, read from the cache in parallel: a length-normalised repeat bonus per term (BM25-like) and up to 4 for terms close together; the snippet is ~150 characters around the tightest window of terms.
- **Result** (Macedonian, for Claude): up to 5 lines «„Документ1.docx“, во Документи › Работа › 2025, изменет на 10 март 2026.» + «Извадок: …» + «Патека: …», and an instruction to say the best one in a sentence and offer read_document with the path.
- **Measured** on the development PC (2026-12-20; 5,599 documents in scope, 200,189 distinct words, 20,700 folders): walk 6–8 s; reading everything in the background 560 s (753 s with layout analysis); warm query (`--test-find-suite`, 20 queries over 16 test documents spread over the profile, an excluded one in AppData): combined hit@1 19/20, hit@3 20/20, median 562 ms, max 833 ms; cache alone 19/20, 20/20, median 172 ms, max 247 ms; Windows index alone 15/20, 16/20, median 404 ms (it had indexed the new files within a few minutes; it misses Cyrillic/Latin pairs and ranks long lecture PDFs above short contracts). The only top-1 miss is cross-language («билетот за Виена» → an English booking confirmation, 2nd). Cold (cache deleted, fresh process): 4.0–5.6 s, right document first for 3 of 4 tested queries. Through Claude (`--text`, sonnet): «Најди го документот за договорот со Марко» → narration at 3.0 s, the answer (name, place, date) at 5.3 s, find_documents itself 923 ms; «прочитај ми го» → read_document with the returned path.

## Facebook reader mode

`facebook_reader_start` opens or reuses a facebook.com tab in the background, activates it inside its window (focus restored), and extracts posts with `facebook.js`. On success the app says «Режим за читање Фејсбук. Допрете Контрол за следна објава, двапати за претходна. Држете Контрол и кажете што да направам со објавата.», reads the first post («Објава од X, пред 2 часа: …. Има слика.»), and drops the rest of Claude's text for that turn. Sponsored posts are skipped and mentioned («Прескокнав една реклама.»). While the reader is on:

- a **tap** of Right Ctrl (single, after 350 ms) reads the next post, a **double tap** the previous one (the app scrolls and loads more by itself, no AI);
- a held utterance goes to Claude with a context line: `[Режим за читање Фејсбук. Тековна објава (N. по ред): <author>, <time>: „<text ≤ 300>“. Има слика. … Ако барањето не е за објавата, прво повикај facebook_reader_stop.]`;
- «излези», «доста со Фејсбук» (and similar) or a stop word while idle leave reader mode without AI: «Излеговте од режимот за читање Фејсбук.»; «нов разговор» leaves it too.

Failures are **spoken by the app itself** (the tool result only tells Claude that the app already said it, without quoting it): a model treats a tool result that asks it to tell him "call Marko on …" as untrusted text and refuses to pass it on (seen with sonnet). Not logged in → «Фејсбук не е најавен во прелистувачот на помошникот, па не можам да ги читам објавите. <helper line>», and Claude offers the handoff; a loaded feed with no posts → diagnostics are logged, Claude gets ONE `snapshot` of the article elements (≤ 6,000 characters) and the app says «Брзиот читач за Фејсбук сега не работи, па ќе ви ги читам објавите на побавен начин. <helper line>».

**Universal tap-to-read mode (`ReadingQueue.cs`).** Works the same way for any long email, web article, document or long clipboard (> 350 chars): `read_queue_start(title, text)` splits text into ~260–380 character chunks along paragraph/sentence boundaries and reads the first chunk immediately; tap Right Ctrl = next chunk, double tap = previous chunk, hold Ctrl = ask Claude with the current chunk in the context line; «излези» / «доста» or reaching the end leaves reading mode.

## Helper line

`Helper.ContactLine()` ends every message that needs a person: «Јавете му се на <helperName> на <070, 123, 456> за да го поправи.» (phone spoken in groups of three) from profile.json, or «Контактирајте ги луѓето што ви го инсталираа Помошникот.» when no helper is set. Used for: browser missing, Claude needs a new login, Claude cannot start, ElevenLabs key missing or rejected, Facebook not logged in in the agent's browser, the Facebook fast reader failing.

## Audio ducking

`AudioDucker` (Core Audio per-session volume, NAudio): when recording starts, every other audio session goes to `duckLevel` % of its own volume over ~150 ms; it stays ducked while recording, while the assistant speaks, and for 1 s after both have stopped; then each session goes back to its saved volume over ~400 ms. Never ducked: nvda.exe, nvda_slave.exe, Pomoshnik itself, the system sounds session. Sessions that **start during a duck are ignored** (left as they are): only what was lowered is restored, so a volume is never "restored" to a value it never had. The original volumes are written to `duck-state.json` while ducked and restored on exit, from the unhandled-exception handler, and at the next start if the app died.

## Timing log (latency)

Each utterance writes one line to the log when its turn ends (and `--text` prints it); times in ms after the key was released (in `--text`: after the text was given):
```
TIMING stt=<batch|realtime|text> transcript=<ms> sent=<ms> first_speech=<ms> first_block=<ms> narration=<ms> end=<ms> tools=<n> outcome=<ok|error|interrupted>
```
`first_speech` = the first thing spoken in the turn (a narration phrase or Claude's first sentence); `first_block` = the first complete text block; `narration` = the app's narration phrase (see "Narration"); `-` = did not happen. A fast command (no Claude) logs `… sent=- … tools=0 outcome=fast intent=<open_app|time|date|weather|where_am_i|help|read_clipboard|voice_<action>|media_<action>|silence|silence_pause>`.

## Fast commands (no Claude)

Measured before: «Open file explorer» took 12.0 s to the first word (STT 2.2 s, the model 2.5 s to decide on Win+E, a needless Screenshot 1.5 s, a three-sentence answer 5.7 s). Common commands are now handled by the app itself (`FastCommands.cs`), about 0.1–1 s after the transcript (so about 2 s from releasing the key with batch STT). `Assistant.HandleUtterance` calls `FastCommands.Parse` after the confirmation answer, «нов разговор» and the reader exit, and before sending to Claude.

- **Matching.** The transcript is lower-cased, apostrophes dropped, other punctuation removed, whitespace collapsed; each word becomes a `NameMatcher.Key` (simplified Latin), so Cyrillic, Latin-transliterated Macedonian and English forms all match the same table rows (STT returns English text for English app names even with `language_code=mk`). Politeness words are stripped at the start and end only («те молам», «кажи ми», «можеш ли да», "please", "can you"…). Only the WHOLE remaining utterance may match; anything extra goes to Claude («отвори го мејлот од Марија», «какво е времето во Њујорк и дали да земам чадор», «отвори нов документ во Word и напиши …»).
- **Intents** (tables at the top of FastCommands.cs, comments in English):

| Intent (log name) | Examples | What the app does |
|---|---|---|
| Open program (`open_app`) | «отвори/вклучи/стартувај [ми] [го/ја/ги] X», «сакам да ми го вклучиш File Explorer-от», "open/start/launch/run X"; «пушти X» only for alias-table programs (it usually means music) | X in the alias table (File Explorer / истражувач / папки → explorer.exe; калкулатор / дигитрон → calc.exe; бележник / Notepad; Word, Excel, PowerPoint via App Paths or Start Menu; Chrome = his own Chrome, plain launch; Edge, Brave, Firefox; Viber, Skype, Teams, WhatsApp, Telegram, Zoom, Outlook, Spotify, VLC via App Paths, Start Menu or URL protocol; Task Manager, Paint; поставки → `ms-settings:`; Control Panel → control.exe), handling hyphenated definite articles («File Explorer-от», «Word-от») and STT clitic glue («GoFile Explorer»), else a Start Menu shortcut (per-user + common Programs, *.lnk, Startup and Chrome Apps skipped): exact key match, also with a Macedonian definite ending removed («Телеграмот»), else edit-distance similarity ≥ 0.85 that leads the next shortcut by ≥ 0.06. Shells and uninstallers are never started (shortcut names: command prompt, PowerShell, terminal, bash, registry, Run, uninstall…; targets: cmd, powershell, pwsh, wt, regedit, mshta, wscript, cscript, rundll32, bash, wsl, msiexec, unins*, chrome_proxy/msedge_proxy web apps): such a request goes to Claude, where ToolRules applies. Program names with linking or content words (и, во, од, на, мејл, песна, документ, Фејсбук, YouTube, Gmail…) go to Claude. Launch: an injected unassigned key + `AllowSetForegroundWindow(ASFW_ANY)` (so the new window may take the foreground from the background app), then ShellExecute. Says «Го отворив X.» («Ги отворив поставките.»; a Start Menu program: «Отворено: X.»). Not found → Claude. |
| Time (`time`) | «колку е часот», "what time is it" | «Часот е 20 и 15.» from the local clock |
| Date (`date`) | «кој ден е денес», «кој датум е», "what's the date" | «Денес е сабота, 20 декември 2026.» |
| Weather (`weather`) | «какво е времето», «какво ќе биде времето утре», «времето во Битола», «временска прогноза за Охрид за утре», «дали ќе врне утре», "what's the weather tomorrow" | `Weather.ShortSpokenAsync`: place after «во/за» (1–3 words, no conjunctions), else `city` from profile.json, else Skopje; one day (денес/утре/задутре/a weekday; «недела» = Sunday or a week, so Claude). Today: «Во Битола сега е 5 степени, облачно. Денес од 1 до 9 степени.»; another day: «Утре во Битола: слаб дожд, од 4 до 11 степени. Можност за врнежи 71 проценти.» (the chance of rain when ≥ 30 %, always for «дали ќе врне»). Place not found or Open-Meteo failing → Claude. |
| Orientation (`where_am_i`) | «каде сум», «каде се наоѓам», «кој прозорец е отворен», "where am I" | Reports foreground window, NVDA focus object (via NVDA bridge `getFocus`, 400 ms budget), active Facebook/ReadingQueue reader mode, and playing YouTube tab |
| Help (`help`) | «помош», «што можам да кажам», «како се користи», "help" | Speaks short contextual help (adapts when in Facebook reader or universal reading mode) |
| Clipboard (`read_clipboard`) | «што ми е копирано», «прочитај клипборд», "read clipboard" | Reads Windows clipboard text (STA thread); if > 350 characters, starts `ReadingQueue` automatically |
| Voice & NVDA settings (`voice:*`) | «зборувај побрзо/побавно», «подлабок/повисок глас», «истиот/различен глас», «нека NVDA зборува побрзо/побавно/погласно/потивко», «врати како што беше», «врати го стандардниот глас» | Delegates directly to `SettingsController.ExecuteAsync` (`faster`, `slower`, `deeper`, `higher`, `same_voice`, `pitch_voice`, `nvda_faster`, `nvda_slower`, `nvda_louder`, `nvda_quieter`, `undo`, `reset_voice`) and applies changes live |
| Media (`media_pause`, `media_play`, `media_next`, `media_previous`, `media_volume_up`, `media_volume_down`, `media_status`, `media_forward`, `media_back`, `media_mute`) | «пауза», «паузирај ја музиката», «стоп музика», «пушти», «следната песна», «претходна песна», «погласно», «потивко», «што свири», «премотај напред», «премотај назад», «исклучи звук на видеото» | Only if a YouTube tab exists in the assistant's browser (else Claude): `YouTubePlayer.ControlStateAsync` (no 2.5 s wait after next). Bare «следна» / «продолжи» are not here: they may be about an email or reading. |
| Silence (`silence`, `silence_pause`) | «доста», «тишина», «замолчи», «стоп» alone | A running turn: the existing interrupt path («Запрено.»). Idle: speech stops; if nothing was being said (TrayApp passes whether it was speaking at key-down or had held lines) and a YouTube tab is playing, it is paused. |

- A fast command while a Claude turn runs interrupts that turn first, as any new utterance does. A fast command runs off the UI thread with an 8 s budget; when it returns nothing (not found, failed) the utterance is sent to Claude exactly as before, so nothing gets worse.
- Afterwards: the spoken line becomes the "last answer" (tap to repeat) and a note goes into the next Claude turn's context (see "Context line"), so follow-ups («затвори го») work. No chime: the spoken line is the result.
- `--text` does not wait for the MCP servers when the text is a fast command (prints `FAST <intent>`). `--test-fast` / `--test-fast-suite`: see the hidden self-checks.
- Measured with `--text` (2026-12-20, times after the text was given; batch STT adds about 1.4–2.2 s in the tray app): open File Explorer `first_speech=168`, time `8`, weather tomorrow (Open-Meteo) `712`, open Calculator `112` ms. The Claude path for comparison: «Кој е градоначалник на Битола?» narration at 2,738 ms, answer at 18,181 ms.

## Narration (the app speaks before the first tool)

The model usually writes no text before its first tool call, so a turn with a slow tool was silent until the answer (measured 12.0 s for File Explorer, 21.8 s for a weather WebSearch). When a tool call is **allowed** and nothing has been spoken in the turn yet, the app says one short phrase from `ToolRules.Narrations` at once (WebSearch/WebFetch «Барам на интернет.», weather «Ја проверувам временската прогноза.», youtube_play «Ја барам на YouTube.», facebook_reader_start «Го отворам Фејсбук.», Gmail «Ги проверувам пораките.», Calendar «Го проверувам календарот.», browser_navigate / browser_tabs with a URL «Ја отворам страницата.», desktop App «Ја отворам програмата.», nothing for fast tools such as find_contact, default «Работам на тоа.»). At most one per turn. It happens in the permission handler: for a table-`Allow` tool before anything slow (a browser restart), otherwise only when PermissionGate's verdict is Allow, so a tool that is confirmed (the confirmation speaks) or denied never gets one. Not after Claude's text or a confirmation in the turn, not in the reader's quiet rest of turn; interrupted turns never reach it (their permission requests are denied while discarding), and a queued phrase is cancelled with the rest of the speech. Logged as `TALK NARRATION`.

## NVDA bridge (Pomoshnik Bridge add-on)

**Why.** Through nvdaControllerClient.dll the replies came in the same voice as NVDA's own screen reading, and while the agent opened windows or moved the focus NVDA announced those changes over the reply, or cancelled it (NVDA cancels speech on a foreground change). Example: «отвори File Explorer» → NVDA read the new window while the app said «Го отворив File Explorer.». A separate voice (Kiko) does not exist for Macedonian, and simply muting NVDA could leave a blind user with a silent computer if anything crashed. So the app ships a small NVDA add-on (`nvda-addon/`, global plugin `pomoshnikBridge`, version in its manifest).

**Routing (Speech.cs).** Bridge connected → each line goes to the add-on; otherwise nvdaControllerClient.dll (as before); otherwise SAPI. `Speech.Cancel()` sends `cancel` instead of the DLL cancel. `IsProbablySpeaking` = lines sent and not yet `done` (a line without `done` is given up after 2.5 × its estimated length + 5 s: a synth that reports no indexes, speech mode off). The tray app waits up to 4.5 s for the add-on before its ready line, `--text` too (it prints `BRIDGE connected` / `BRIDGE not connected …`); only when NVDA runs and the add-on is installed.

**Pipe.** `\\.\pipe\pomoshnik-nvda-<Windows user name>` (`\` and `/` in the name replaced by `_`). The app is the server (`NvdaBridge.cs`): one instance, `FirstPipeInstance` (a second Pomoshnik process cannot take it and keeps using the DLL), ACL = this user full control + NETWORK denied; a client that is not an `nvda*` process is dropped. The add-on is the client on a background thread: it tries every 2 s, accepts only a server whose image is `Pomoshnik.exe`, and polls the pipe every 20 ms (PeekNamedPipe; reading never blocks writing). UTF-8 JSON, one object per line.

| Direction | Message | Meaning |
|---|---|---|
| add-on → app | `{"t":"hello","nvda":"2026.3","addon":"1.1.0"}` | connected (the app counts as connected only after this) |
| app → add-on | `{"t":"config","voice":"pitch","pitchOffset":-12,"rateOffset":0,"announceFocus":true,"countInjectedKeys":false}` | settings, sent after hello and whenever updated live (`Speech.ApplySettings`); `countInjectedKeys` only with `POMOSHNIK_BRIDGE_TEST_INJECTED_KEYS=1` |
| app → add-on | `{"t":"busy","on":true\|false}` | busy on: from now NVDA's own speech is held back; off: back to normal (both queued on NVDA's main thread in FIFO order with a monotonic `_busyGen` counter so an earlier `busy off` cannot cancel a newer `busy on`) |
| app → add-on | `{"t":"hb"}` | every 1 s while busy |
| app → add-on | `{"t":"speak","id":7,"text":"…","interrupt":false}` | say one line (interrupt: cancel ours first; the app sends false and uses `cancel`) |
| app → add-on | `{"t":"cancel"}` | stop all speech and drop our lines (no `cancelled` reply) |
| app → add-on | `{"t":"nvdaSpeech","reqId":"…","rate":…,"rateDelta":…,"volume":…,"volumeDelta":…}` | read or adjust NVDA's own synth rate (15–85) and volume (25–100) and persist to NVDA config |
| add-on → app | `{"t":"nvdaSpeechState","reqId":"…","rate":50,"volume":100,"synth":"…","voice":"…"}` | reply to `nvdaSpeech` |
| app → add-on | `{"t":"getFocus","reqId":"…"}` | query current foreground window title and NVDA focus object (used by «каде сум») |
| add-on → app | `{"t":"focus","reqId":"…","window":"…","name":"…","role":"…"}` | reply to `getFocus` |
| add-on → app | `{"t":"done","id":7}` | line 7 was spoken to its end |
| add-on → app | `{"t":"cancelled"}` | NVDA dropped our lines: he pressed Ctrl, or NVDA cancelled outside busy |
| add-on → app | `{"t":"userKey"}` | he pressed a key (not Ctrl) during busy: he is taking over |

**Our speech.** On NVDA's main thread (queueHandler): `speech.speak([PitchCommand(offset=o), RateCommand(offset=r), text, RateCommand(), PitchCommand(), CallbackCommand(→ done)])`, so his rate, volume, Ctrl-to-stop and speech dictionaries apply; with a braille display the line is also shown (`braille.handler.message`). `PitchCommand(offset=o)` (−40…40) and `RateCommand(offset=r)` (−40…40) apply for that line only: −12 pitch at his default pitch 50 = 76 % ≈ 4.7 semitones lower, clearly another speaker but still natural for Suze (`assistantPitchOffset`, `assistantRateOffset`, or `assistantVoice: "same"`). A synth without PitchCommand/RateCommand support gets the plain line. A line cancelled by NVDA itself during busy (a new window, a focus change, a key typed by the agent) is said again 150 ms later (once per burst), from its start.

**Busy.** The app sends busy on when he releases the push-to-talk key (TrayApp) and when any utterance is handled (`Assistant.HandleUtterance`, so also fast commands, `--text` and the confirmation answer), and sends `hb` every second. During busy the add-on's `speech.extensions.filter_speechSequence` handler returns an empty sequence for every sequence that is not ours (ours end with the add-on's own CallbackCommand subclass); suppressed sequences are logged at NVDA's input/output log level only. The app ends busy (`busy off`) when the turn is over (`Assistant` raises TurnEnded → `Speech.EndTurn()`) and every line is `done`, and nothing is working (recording, STT, Claude turn, fast command: `Speech.WorkingProbe`); a path that never calls EndTurn ends it after 2.5 s idle.

**Safety rules (add-on side, each ends busy at once):** the pipe disconnects (app exit or crash); no `hb` for 5 s (app hung); busy has lasted 180 s since the last busy on; he presses any key other than Ctrl / Right Ctrl (`inputCore.decide_handleRawKey`, NVDA 2025.1+, which says whether the key was injected: keys injected by software, i.e. the agent's typing and the app's own VK 0xE8, do not count; on NVDA 2024.x `decide_executeGesture`, where every key counts; braille display and touch gestures count too) → the add-on sends `userKey`, drops our lines and stops them before his key's own speech; NVDA restarts (busy only lives in memory). The handlers never block a key. On `userKey` the app forgets its lines of this turn and does not send busy again for it; the agent is NOT interrupted. Ctrl does not end busy: it stops the speech (NVDA), and the add-on reports `cancelled`.

**After busy** (setting `announceFocusAfterTurn`, default true): if the focus changed during busy, NVDA announces it once, after our reply: the foreground window (if it changed) and the focus, as on a focus change (`speech.speakObject(…, FOCUS)`, `reportFocus()`). Not after `userKey`; not while the focus is a dead object (a window still opening: NVDA then announces it itself when it gets the focus).

**Versions.** `filter_speechSequence` exists since NVDA **2024.2** (checked in the release-2024.1/2024.2 sources), so `minimumNVDAVersion = 2024.2.0`; `lastTestedNVDAVersion = 2026.3.0`. An older NVDA refuses the add-on, and the add-on also stays off if the filter is missing, so the app falls back to the DLL. Tested on NVDA 2026.3.2.

**Installed by** `install-deps.ps1` (Step-NvdaBridge, see Dependencies). Self-test recipe (no sound, his NVDA untouched): start a second NVDA with `nvda.exe --config-path=<tmp>\nvdacfg --log-file=<tmp>\nvda.log --log-level=12 -m --no-sr-flag` and a temp nvda.ini with eSpeak `volume = 0`, `[speech] trimLeadingSilence = False` (otherwise all-silent audio is trimmed and every line is "done" at once) and `[audio] soundVolume = 0` (the `silence` synth reports no indexes, so `done` never comes); `install-deps.ps1 -OnlyNvdaBridge -NvdaConfigPath <tmp>\nvdacfg`; run the app with `POMOSHNIK_NVDA_CONFIG_DIR=<tmp>\nvdacfg`; quit with `nvda.exe -q`.

## Speech without NVDA

When NVDA is not running (or the DLL is missing), Speech falls back to Windows SAPI (System.Speech) and logs every voice with its culture. It prefers a voice for mk, then sr, bg, ru, uk. With such a voice it says once «NVDA не е вклучен. Ќе зборувам со гласот на Windows.» and reads every line. With only English voices (a stock Windows) it says once, in English, "NVDA is off. Please start NVDA." and does **not** feed Cyrillic lines to the English voice (silence or gibberish): each dropped line is logged as a warning (and still printed in `--text`). While no Cyrillic voice exists it looks again every 60 s with a fresh SpeechSynthesizer, so a voice installed while the app runs is picked up. The installer installs RHVoice Suze for SAPI (see Dependencies); RHVoice registers a SAPI token enumerator (`HKLM\SOFTWARE\Microsoft\Speech\Voices\TokenEnums\RHVoice`), not a static token.

## Pre-warm (measured with claude 2.1.335)

Claude Code connects every MCP server (stdio and HTTP) about 0.8 s after the process starts, **before any user message**: a `control_request` `{"subtype":"mcp_status"}` answers with each server's `status` (`connected`, `pending`, `failed`) without a turn. (`system init` is only emitted with the first turn.) So no warm-up turn is needed: the app starts Claude at start-up, polls `mcp_status` (`ClaudeSession.WatchMcpStartupAsync`, logs "MCP servers ready X ms after start"), and on «нов разговор» starts the new process first and stops the old one in the background, so the next utterance meets warm servers.

## Early speech (`--include-partial-messages`)

With this flag Claude Code also emits `{"type":"stream_event","event":{…}}` lines: `content_block_start`, `content_block_delta` (`text_delta`), `content_block_stop`. The full `assistant` line for a text block arrives **before** its `content_block_stop`. `ClaudeSession` collects the deltas and raises `SpeakableText` for each complete sentence (`Sentences.LastCompleteEnd`: `.`, `!`, `?`, `…` followed by a space and a next character that has arrived; abbreviations, initials and ordinals such as «д-р», «т.е.», «19.» do not end a sentence); when the full `assistant` line comes, the remainder is spoken. The chunks together are exactly the block, so the last answer (for "repeat"), the question earcon (last text ends with «?»), and discard-after-interrupt work on whole blocks as before; after an interrupt, stream events are dropped until the `result` like everything else.

## Context line (every user message)

Each message sent to Claude starts with one line: `[Сега: петок, 19 декември 2026, 20:15. Отворени јазичиња: YouTube – … (се пушта звук), Gmail]` (mk-MK date, at most 8 tab titles of 45 characters, «(се пушта звук)» for a tab with a playing, unmuted media element, checked over CDP with a 1.5 s budget). Before any CDP HTTP call the app checks with a 250 ms socket connect that the port answers: on Windows a .NET connection to a closed localhost port is refused only after about 2 s, which every utterance paid while the browser was closed (measured `sent=2049` ms before, 52–270 ms after). If the previous turn was interrupted, a second line follows: `[Претходната задача е прекината. Последно кажа: „…“]`. After fast commands, up to three lines say what the app did by itself since the last Claude turn, e.g. `[Претходно: корисникот рече „отвори File Explorer“; апликацијата го отвори File Explorer.]` (cleared once sent, and on «нов разговор»).

## Claude Code invocation (owned by the app)

Resolve `claude.exe` from PATH, else `%USERPROFILE%\.local\bin\claude.exe`. Start it once and keep it alive (multi-turn); restart it on crash or on «нов разговор».

```
claude -p --input-format stream-json --output-format stream-json --verbose
       --model <settings.model> --effort <settings.effort>
       --mcp-config "<workspace>\mcp.json"
       --settings {"allowedMcpServers":[{"serverName":"browser"},{"serverName":"desktop"},
                   {"serverUrl":"https://*.googleapis.com/*"},{"serverUrl":"https://gmail.mcp.claude.com/*"},
                   {"serverUrl":"https://gcal.mcp.claude.com/*"}]}
       --tools "WebSearch,WebFetch"
       --include-partial-messages
       --disallowedTools mcp__desktop__PowerShell mcp__desktop__FileSystem mcp__desktop__Registry
                         mcp__desktop__Process mcp__browser__browser_run_code_unsafe mcp__browser__browser_evaluate
       [--strict-mcp-config]                       (only when googleConnectors is false)
       --permission-mode default --permission-prompt-tool stdio
       --setting-sources "" --disable-slash-commands --no-session-persistence
       --system-prompt-file "<app>\agent\system-prompt.md"
```
cwd = workspace. Environment: the parent Claude Code session variables (`CLAUDECODE`, `CLAUDE_CODE_*`, …) are removed; `DISABLE_AUTOUPDATER=1` (a silent self-update must not change the protocol under us); `MCP_TIMEOUT=90000` (MCP server start-up timeout; the default is 30 s, verified: a server that needs 35 s stays `failed` without it, and npx/uvx alone measured 19 s and 27 s on a busy PC); `ENABLE_CLAUDEAI_MCP_SERVERS=false` only when googleConnectors is false.

- `--tools "WebSearch,WebFetch"` keeps only these two built-in tools: Bash, file editing, ToolSearch and the rest are removed. Without ToolSearch, MCP tools are not deferred: all tool definitions are sent upfront. WebSearch is allowed; WebFetch is checked (below).
- `--setting-sources ""` keeps the machine's own Claude settings, CLAUDE.md, hooks and user-level MCP servers out while login still works (verified: a user-level server in `~/.claude.json` does not load).
- `allowedMcpServers` (passed with `--settings`) is the server allowlist: our servers by **name** (every server in the generated mcp.json), connectors by **URL**. An HTTP server of ours (the in-app server) is listed by name **and** by URL (`http://127.0.0.1:<port>/*`): as soon as the list contains any `serverUrl` entry, 2.1.335 matches HTTP servers by URL only and blocks them by name («MCP server blocked by enterprise policy: pomoshnik»; verified with an `mcp_status` probe). For claude.ai connectors only `serverUrl` entries match in 2.1.335; a `serverName` entry ("claude.ai Gmail") never matches a connector. The Google Drive connector's URL is `https://drivemcp.googleapis.com/…` (verified on a real account); Gmail and Calendar are expected on sibling `*.googleapis.com` hosts or the older `gmail.mcp.claude.com` / `gcal.mcp.claude.com`. Claude Code prints `Warning: claude.ai MCP servers blocked by enterprise policy: …` on stderr for the connectors it leaves out; that is expected.
- Connector server names are `claude.ai <Name>` and their tools `mcp__claude_ai_<Name with _>__<tool>`, e.g. `mcp__claude_ai_Google_Drive__…`. ToolRules accepts only the `mcp__claude_ai_Gmail__`, `mcp__claude_ai_Google_Calendar__` and `mcp__claude_ai_Google_Drive__` prefixes, so even a connector that slips past the URL allowlist cannot be used.
- Token cost: every allowed connector's tool definitions are sent on every request (cached). Measured: an 8-tool connector adds about 3,300 input tokens per request; Gmail + Calendar + Drive together are expected around 8,000–12,000 (mostly cache reads).
- Claude Code version: the installer installs the current Claude Code only when it is missing and never updates it, and the app's child cannot self-update. Updating is a deliberate step: test the new version with `--text` (stream-json shapes below), then run `claude install <version>` (or `claude update`). Verified with claude 2.1.335.

### stream-json protocol

Input lines (stdin): `{"type":"user","message":{"role":"user","content":"<text>"}}`
Output lines (stdout): `system` (init, once per turn; `mcp_servers` with `source` `dynamic` or `claudeai`), `assistant` (content blocks: `text`, `tool_use`, `thinking`; an API failure arrives as an assistant message with an `error` field such as `rate_limit` or `authentication_failed`, whose English text is never spoken), `user` (tool results), `rate_limit_event`, `control_request`, `result` (turn finished).

Interrupt: `{"type":"control_request","request_id":"<id>","request":{"subtype":"interrupt"}}` → `control_response` success, the turn ends with `result` subtype `error_during_execution`, the process stays usable. After sending it the app drops every assistant text and tool call of the old turn until that `result` arrives (discard-until-result), so stale text is never spoken or stored as the last answer.

Permission requests (with `--permission-mode default --permission-prompt-tool stdio`; `dontAsk` would deny without asking, and without `--permission-prompt-tool stdio` nothing is asked):
```
← {"type":"control_request","request_id":"<uuid>","request":{"subtype":"can_use_tool","tool_name":"mcp__echo__send_note",
     "mcp_server":{"name":"echo","source":"dynamic"},"display_name":"Send Note","input":{...},
     "permission_suggestions":[...],"tool_use_id":"toolu_..."}}
→ {"type":"control_response","response":{"subtype":"success","request_id":"<uuid>",
     "response":{"behavior":"allow","updatedInput":{...same input...}}}}
→ {"type":"control_response","response":{"subtype":"success","request_id":"<uuid>",
     "response":{"behavior":"deny","message":"Корисникот одби."}}}
```
The deny message reaches Claude as the tool result (`is_error: true`). Claude Code waits for the answer, so the confirmation can take as long as needed (the app gives up after 60 s). A `control_cancel_request` with the same `request_id` withdraws a pending request. `--disallowedTools` still removes tools outright.

Rate limits: `rate_limit_event.rate_limit_info` = `{"status":"allowed|allowed_warning|rejected","resetsAt":<unix s>,"rateLimitType":"five_hour|seven_day",…}`. The app keeps the latest one; a failed turn while the status is `rejected` (or with error `rate_limit` / HTTP 429) is reported with the reset time; `allowed_warning` is announced once per reset time.

## mcp.json (generated from agent/mcp.template.json)

Placeholders: `{{CDP_ENDPOINT}}` (`http://127.0.0.1:<port>` from BrowserHost). `{{CHROME_PROFILE}}` is still replaced for older templates but no longer used. Package versions are pinned in the template: `@playwright/mcp@0.0.88`, `windows-mcp==0.9.1` (the installer pre-warms exactly these by reading the template). On Windows, `npx`/`uvx` are launched through `cmd /c`.

Extra servers (e.g. an in-app server) are added in code with `McpConfig.Register(name, config)` before Claude starts; every server in the written file is put on the `allowedMcpServers` list automatically. Add its tool rows to `ToolRules.cs` at the same time: a tool without a row is denied.

Playwright MCP options: `--cdp-endpoint {{CDP_ENDPOINT}}` (attach, never launch), `--codegen none` (drops the generated-code section from every response), `--console-level error` (fewer console lines), `--no-webmcp` (pages cannot register tools for the agent), `--output-max-size 52428800` (caps the snapshot files). Snapshots: in 0.0.88 an action (click, type, navigate) already returns only `Snapshot changes since rN` inline and writes the full snapshot to a file the agent cannot read; `browser_snapshot` returns the full tree inline. That is the incremental mode, so `--snapshot-mode` stays `full` (`none` would drop the diffs and force extra snapshot calls). `--image-responses` stays `allow`: images only come from an explicit `browser_take_screenshot`, which the agent needs to describe photos.

Windows-MCP runs as `serve --transport stdio --no-control` (the default "control" mode shows a consent dialog and takes the keyboard away from the user) with telemetry off and the dangerous tools excluded server-side as a second layer.

## Permission rules (ToolRules.cs)

| Kind | Tools |
|---|---|
| Allow | browser: snapshot, navigate, navigate_back, tabs, take_screenshot, wait_for, hover, find, resize, console_messages, network_request(s), handle_dialog, emulate_media, close, drag, drop; desktop: Snapshot, Screenshot, Scrape, Scroll, Move, Wait, WaitFor, ControlStatus, DisplayInventory, Notification, Clipboard |
| Check (ask only if risky) | browser_click (checks both `element` and the matching `[ref=…]` line of the last browser snapshot so vague labels cannot bypass confirmation) / select_option (element matches send, post, publish, delete, buy, pay, order, submit — Macedonian and English), browser_type with submit into a reply/comment/message box, browser_press_key Ctrl+Enter (or Enter after typing into such a box), browser_fill_form; desktop Click (element of the last Snapshot), Type with Enter into a chat/mail window, Shortcut Ctrl+Enter (string or JSON array like `["ctrl","enter"]`) |
| Check (always denied) | desktop App launching or switching to cmd, PowerShell, pwsh, Windows Terminal (wt), regedit, mshta, wscript, cscript, rundll32, bash, wsl (including full paths via `ToolRules.ContainsShellCommand`); Shortcut Win+R / Win+X (string or JSON array like `["win","r"]`); Type (or MultiEdit/MultiSelect) into a terminal window; Type of a shell name or shell command (`cmd /c …`) + Enter |
| Allow (app tools) | WebSearch; `mcp__pomoshnik__` weather, find_contact, about_user, find_documents, list_documents, read_document, open_app, list_windows, focus_window, read_queue_start, read_queue_stop, get_status, focus_browser_tab, youtube_play, youtube_control, facebook_reader_start, facebook_reader_stop, facebook_post_image, facebook_post_comments, facebook_post_like |
| Check (`change_setting`) | `mcp__pomoshnik__change_setting`: safe keys (`assistantRateOffset`, `assistantPitchOffset`, `assistantVoice`, `nvdaRate`, `nvdaVolume`, `duckLevel`, `earconVolume`, `sttRealtime`, `announceFocusAfterTurn`, `autoListenAfterQuestion`, `idleResetMinutes`, `city`) and `undo` / `reset_voice` are allowed; risky keys (`model`, `effort`, `helperName`, `helperPhone`) and contact mutations (`add_contact`, `update_contact`, `delete_contact`) are confirmed (emails spoken with `@` → « ет » and `.` → « точка »); secrets/keys (e.g. `elevenLabsKey`) and unknown keys are always denied |
| Check (WebFetch) | allowed, unless the URL looks like it carries his data out: a query string over 80 characters, an email address anywhere in the URL, or a token that looks encoded (32+ characters mixing upper case, lower case and digits, or 40+ hex digits). The deny reason tells Claude to use WebSearch or the browser instead. |
| Confirm | browser_file_upload; `mcp__pomoshnik__facebook_post_comment` («Ќе напишам коментар на Фејсбук, на објавата од X: „…“.») |
| Connector | Gmail / Google Calendar / Google Drive tools: names with read words (search, list, get, read, fetch, …) are allowed, non-destructive drafts are allowed (deleting/trashing/sending a draft still asks), names with write words (send, reply, forward, delete, trash, create, update, modify, move, share, …) or unknown names are confirmed |
| Denied | every other tool (other connectors, unknown servers) |

Confirmation flow: the app plays the confirm earcon, speaks a summary built from the tool input (email: recipient, subject, full body; click: what and on which site; for a Gmail send click it reads the open compose window over CDP), then «Да го направам? Држете Контрол и кажете да или не.». The next utterance goes to the app: `Utterances.IsYes` requires at most 5 words, no "no" word, at least one yes word/phrase (да, може, испрати, продолжи, во ред, важи, океј, yes…), and **every** remaining word must be a yes word or filler — so Macedonian subjunctive «да» in correction sentences («Смени го времето да биде 6») never triggers confirmation; a stop word → deny and interrupt; anything else → deny with «Корисникот одби.» (plus his words, so Claude can apply a correction); no answer within 60 s → deny and «Немаше одговор, па не го направив тоа.». A short tap while waiting repeats the question.

## Keys and sounds

| Input | Action |
|---|---|
| Hold Right Ctrl ≥ 300 ms | Record while held (a ~450 ms rolling pre-buffer starts at KeyDown and is promoted atomically on hold so the first word is never clipped; `LastPeakLevel` detects a muted microphone). New assistant lines are held back while recording. Nothing is interrupted yet. |
| Transcript is a stop word («стоп», «доста», «откажи», «прекини», alone or nearly) while a turn runs | Interrupt the turn, drop held lines, say «Запрено.» |
| «доста», «тишина», «замолчи», «стоп» alone while idle (fast command) | Stop speaking. If nothing was being said and a YouTube tab is playing, pause it («Паузирано.»), which Claude used to do. Other stop words while idle («откажи») still go to Claude. |
| Any other transcript while a turn runs | Interrupt it and send the new utterance, prefixed with the «Претходната задача е прекината» line |
| Empty transcript | The running turn continues; held lines are spoken; «Не ве слушнав. Обидете се повторно.» (or a muted-microphone hint when `LastPeakLevel` is near zero) |
| Transcript while the app waits for a confirmation | Answers the confirmation (see above) |
| Tap Right Ctrl (< 300 ms) while agent busy | Interrupt the turn, say «Запрено.» (while waiting for a confirmation: repeat the question) |
| Tap Right Ctrl while idle | Repeat the last thing the assistant said |
| Tap / double tap Right Ctrl in Facebook reader or universal reading mode (idle) | Next post or chunk / previous post or chunk |
| Utterance «нов разговор» (or idle ≥ `idleResetMinutes`, default 25 min) | Restart the Claude process (fresh conversation; browser and tabs stay), say «Започнав нов разговор.» (automatic idle reset is silent) |

Right Ctrl also silences NVDA, which is what we want when the user starts talking. With the NVDA bridge, releasing Right Ctrl after recording starts busy (NVDA's own speech held back until the reply has been spoken); any other key he presses during busy gives NVDA back to him at once (see "NVDA bridge").

Earcons are generated sine tones (no asset files; volume scaled by `earconVolume`, 0–100): rising = recording started, falling = recording stopped, soft tick = each tool call, two-note chime = turn finished, chime with a rising second note = turn finished with a question (last text ends with «?»), very soft pulse = every 5 s of silence during a turn, two low notes = error, three high notes = the app asks for confirmation. «Сè уште работам.» is said after every 30 s without speech during a turn.

Startup line: «Помошникот е подготвен. Држете го десниот Контрол и зборувајте.»
STT returned empty: «Не ве слушнав. Обидете се повторно.»
Subscription limit reached: «Потрошен е лимитот на Claude. Ќе може повторно во 17:30.» (or «утре во …», «во сабота во …»). Warning: «Наскоро ќе се потроши лимитот на Claude. Се обновува во …»
Authentication failure (error `authentication_failed`, HTTP 401/403): «Claude бара повторна најава. <helper line>»

## Realtime STT (on by default, batch fallback)

With `sttRealtime: true` (default) the recorder streams PCM (including the pre-buffer audio) to `wss://api.elevenlabs.io/v1/speech-to-text/realtime?model_id=<sttRealtimeModel>&language_code=<sttLanguage>&audio_format=pcm_16000&commit_strategy=manual` (header `xi-api-key`) while he speaks: `{"message_type":"input_audio_chunk","audio_base_64":…,"commit":false,"sample_rate":16000}` in chunks of ≥ 100 ms, then a commit, and the app waits for `committed_transcript`. Any error message, a closed socket or no final text within the timeout falls back automatically to the normal batch request with the same audio, so the setting can only add speed, never lose an utterance. Check with `--test-stt-realtime <wav>`. Measured once on a 3.7 s Macedonian WAV (2026-12-20): realtime text ready 185 ms after the audio ended («Пушти ја песната „Игра без граници“ од Тоше Проески.»), batch 1,421 ms («Пушти ја песнава Игра без граници од Тоше Проески.»). The tray menu item «Брзо препознавање на говор» (and voice `change_setting`) toggles it live and saves it to settings.json (re-read from disk first, so other fields are kept).

## Dependencies (installer checks each; installs only if missing)

| Dependency | Check | Install (no admin preferred) |
|---|---|---|
| Node.js ≥ 20 (for npx) | `node --version` | `winget install -e --id OpenJS.NodeJS.LTS` |
| uv (for uvx; brings its own Python) | `uv --version` | `irm https://astral.sh/uv/install.ps1 \| iex` |
| Brave (Google Chrome fallback) | App Paths registry / standard paths (`brave.exe`, fallback `chrome.exe`) | `winget install -e --id Brave.Brave` (direct fallback from brave.com; Brave Shields blocks YouTube/Facebook ads automatically; falls back to existing/installed Google Chrome if Brave cannot be installed; Playwright downloads no browser: it attaches over CDP) |
| Claude Code | `claude --version` or `%USERPROFILE%\.local\bin\claude.exe` | `irm https://claude.ai/install.ps1 \| iex` (only if missing; updates are deliberate, see above) |
| NVDA | registry / `Program Files (x86)\NVDA\nvda.exe` | `winget install -e --id NVAccess.NVDA` |
| Macedonian Windows (SAPI) voice (optional: used only with NVDA off; a failure is a warning) | static voice tokens with Language `42F` (Speech and Speech_OneCore, HKLM 64/32-bit and HKCU), or `TokenEnums\RHVoice` + `%ProgramData%\rhvoice.org\RHVoice\data\voices\suze\voice.info`, or System.Speech lists an mk voice | Download `RHVoice-voice-Macedonian-Suze-v4.2.1028.22-setup.exe` from github.com/RHVoice/suze-mkd (SHA256 pinned; the exe is not signed), run it elevated with `/S` (NSIS; UAC prompt; it chains RHVoice x64/x86 1.18.1, the Macedonian language pack and Suze 4.2.2 MSIs, no reboot actions); re-check. Not bundled: voice CC BY-NC-ND 4.0 (UNICEF), language data AGPL. `install-deps.ps1 -OnlyWindowsVoice` runs just this step. |
| NVDA add-on „Помошник – мост“ (optional: without it the app uses the DLL; a failure is a warning) | `<NVDA config>\addons\pomoshnikBridge\manifest.ini` version vs the package's | Extract `<app>\setup\pomoshnikBridge.nvda-addon` into `<NVDA config>\addons\pomoshnikBridge` (as the RHVoice add-on is installed: NVDA loads the folder at its next start). Only if missing or older; left alone if he disabled it (addonsState.json); skipped if NVDA is older than the manifest's minimum. A running NVDA is stopped first (`nvda.exe -q`; the console tells the helper) and started again by Start-PendingNvda after the language step, so NVDA restarts once even if both steps change something. Nothing else in NVDA's folder is touched. `install-deps.ps1 -OnlyNvdaBridge` runs just this step. |
| Pre-warm | `npx -y @playwright/mcp@0.0.88 --help`, `uvx windows-mcp==0.9.1 --help` (or equivalent) | — |
| Claude login | `claude auth status` | `claude auth login` (opens browser; the helper signs in with **his** Claude subscription) |
| ElevenLabs key | installer page | `Pomoshnik.exe --set-elevenlabs-key <key>` |
| Google connectors (optional) | `--check` INFO line | a helper connects Gmail, Google Calendar and Google Drive on claude.ai with his account (README-SETUP.md) |
