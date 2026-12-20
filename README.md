# Помошник (Pomoshnik)

**Помошник** is a Macedonian voice desktop assistant for Windows built specifically for blind and low-vision **NVDA** users.

Hold **Right Ctrl**, speak naturally in Macedonian, and Pomoshnik handles everyday computer tasks — launching apps, reading and writing Word/PDF documents, browsing Facebook post-by-post, playing ad-free YouTube music via Brave, reading Gmail & Calendar, and answering web questions — while speaking back cleanly through NVDA (in a distinct deeper voice without NVDA talking over it).

- **Упатство на македонски (за корисници и семејства):** [UPATSTVO-MK.md](UPATSTVO-MK.md)
- **Setup & helper guide:** [README-SETUP.md](README-SETUP.md)
- **Technical architecture:** [ARCHITECTURE.md](ARCHITECTURE.md)

---

## Download & Install

Grab the latest **`PomoshnikSetup.exe`** from the [**Releases**](https://github.com/alekgj-dev/pomoshnik/releases/latest) page.

The installer automatically checks and installs all dependencies (Node.js, `uv`, Brave Browser, Claude Code, NVDA + Macedonian RHVoice Suze voice + the `Pomoshnik Bridge` NVDA add-on) and guides the sighted helper through the one-time API key and account sign-in steps.

---

## Key Features

- **One-button push-to-talk (Right Ctrl):** Hold to speak, tap to stop or repeat, tap/double-tap in reading mode for next/previous item. Any other key immediately hands control back to NVDA.
- **Instant no-AI fast commands (~1 s, zero quota):** Open any app, check time/date/weather, control YouTube playback, orient yourself (`«Каде сум?»`), read clipboard, adjust Pomoshnik & NVDA voice speed/pitch/volume, and switch verbosity levels locally.
- **NVDA Bridge add-on (`nvda-addon/`):** Speaks assistant replies in a distinct lower pitch, suppresses NVDA chatter during turns, restores NVDA immediately on any user keypress, and announces focus once when a turn finishes. Falls back cleanly to Windows SAPI (with rate & pitch) if NVDA is off.
- **Zero-token Facebook & Universal Reading Modes:** Tap Right Ctrl to move post-by-post through Facebook (skipping ads and carousels, supporting image description, comments, likes, and confirmed commenting) or chunk-by-chunk through long emails and documents.
- **Background Document Creation & Safe File Handling:** Search and read `.docx`, `.pdf` (including scanned PDFs via vision), `.txt`, and `.md` files; create or append structured Word documents in the background without stealing focus; delete files safely to Recycle Bin only after spoken confirmation.
- **Strict Safety Gate (`ToolRules.cs` & `PermissionGate.cs`):** Hard-blocks PowerShell, Registry, Process killing, and arbitrary page JS; always reads back and requires spoken confirmation before sending emails, posting comments, deleting to Recycle Bin, paying, or modifying contacts.
- **Accessible Tray Menu & Contacts UI:** Left-click or right-click the Pomoshnik tray icon to open Contacts & Profile editor, toggle realtime speech recognition, auto-listen, progress detail, start a new conversation, or open logs.

---

## Building from Source (Windows x64)

Requirements: [.NET 9 SDK](https://dotnet.microsoft.com/) and [Inno Setup 6](https://jrsoftware.org/isinfo.php) (only needed to build the installer).

```powershell
# Build the app
dotnet build src\Pomoshnik\Pomoshnik.csproj -c Release

# Run self-tests
.\src\Pomoshnik\bin\Release\net9.0-windows\win-x64\Pomoshnik.exe --test-fast-suite
.\src\Pomoshnik\bin\Release\net9.0-windows\win-x64\Pomoshnik.exe --test-safety-suite

# Build the NVDA add-on + single-file app + PomoshnikSetup.exe
powershell -ExecutionPolicy Bypass -File installer\build.ps1
```
