# Kiro

A local-first Windows 10/11 desktop AI companion built in **.NET 8 (WPF + WinForms)**. Bring your own endpoints and keys — everything runs on your machine, secrets stay encrypted in Windows DPAPI, and there is zero telemetry.

---

## What it does

- **Floating Visor-Orb Presence (`PresenceWindow`):** Docks cleanly to your monitor corner, tracks runtime state (`Idle`, `Listening`, `Thinking`, `Searching`, `ReadingPage`, `CapturingScreen`, `Speaking`, `AwaitingApproval`), and shows live activity or speech-aligned captions.
- **Quick Panel (`Ctrl+Alt+Space`):** Compact glass popup with Markdown rendering, inline step logs, screenshot attachments, push-to-talk voice input, and inline folder-permission approval cards.
- **Live Screen Call (`ScreenWatchService`):** Breathing border glow around any monitor or window (`ScreenBorderOverlay`), floating non-activating call capsule (`LiveCallCapsule`), silent ~3.5s local pixel-diff rolling vision (`LiveFrameChangeDetector`), adaptive ambient VAD, and voice or orb-click barge-in.
- **Brokered PC & Browser Tools:**
  - Sandboxed filesystem tools with 3 permission modes (`AskEverything`, `AutoReadAskWrite`, `AutonomousApproved`) and ReadOnly / ReadWrite folder grants.
  - Dynamic headless / headed Playwright browser automation (`PlaywrightBrowserAdapter`).
  - DPI-aware Win32 screen capture (`ScreenContextAdapter`) and Windows UI Automation inspection (`WindowsUiAutomationInspector`).
- **Cross-Session SQLite Memory (`AgentStore`):** Local SQLite WAL + FTS5 index across past conversations and durable memories, complete with an inline **Session Inspector** in Command Centre linking saved facts back to source chats.
- **BYOK Provider Vault (`CommandCentreWindow`):** Plug in any OpenAI-compatible LLM/Vision endpoint (local or cloud), optional Groq Whisper STT, Cartesia Sonic TTS, and Tavily / SearXNG / DuckDuckGo search — all encrypted locally via Windows DPAPI with rotating key pools.

---

## Prerequisites

- **Windows 10 / 11 (x64)**
- **[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)**

---

## Quick Start

```powershell
git clone https://github.com/abdullahaamuda-code/kiro.git
cd kiro
dotnet build PersonalPcAgent.sln -c Debug --verbosity minimal
dotnet test tests\PersonalPcAgent.Tests\PersonalPcAgent.Tests.csproj --no-build --verbosity minimal
dotnet run --project src\PersonalPcAgent.Desktop\PersonalPcAgent.Desktop.csproj
```

*(Pass `--tray` to start minimized in the system tray.)*

### First-Run Setup

1. Right-click the tray icon or floating orb (or press `Ctrl+Alt+Space` → Command Centre icon) and open **AI, Voice & Search**.
2. Enter your OpenAI-compatible LLM base URL, model ID, and API key (or leave the key empty for local keyless endpoints).
3. Optionally add a **Vision** model/endpoint, **Groq** key (for voice input), **Cartesia** key + voice ID (for spoken replies), and **Tavily** / **SearXNG** search config.
4. All local state (`agent.db`, DPAPI secrets, logs, backups, and `ui-state.json`) is stored outside the repo under `%LOCALAPPDATA%\PersonalPcAgent\`.

---

## Project Structure

- `src/PersonalPcAgent.Core/` — Domain models, `RuntimeStateMachine`, tool contracts, interfaces
- `src/PersonalPcAgent.Security/` — `DpapiSecretStore`, `DefaultPolicyEngine`, `PathSafetyGuard`, `SensitiveDataRedactor`
- `src/PersonalPcAgent.Memory/` — SQLite WAL + FTS5 store, migrations, `VACUUM INTO` backups, `AppDataPaths`
- `src/PersonalPcAgent.Execution/` — `ToolRegistry` and `ExecutionBroker`
- `src/PersonalPcAgent.Providers/` — OpenAI-compatible LLM/Vision, Groq Whisper STT, Cartesia TTS, Web Search, Playwright, Win32 Screen & UIA adapters
- `src/PersonalPcAgent.Runtime/` — `AgentRuntime`, `LiveFrameChangeDetector`, context resolution/assembly, `MemoryToolHandlers`, `TaskOrchestrator`
- `src/PersonalPcAgent.Desktop/` — WPF + WinForms UI (`PresenceWindow`, `QuickPanelWindow`, `CommandCentreWindow`, `LiveCallCapsule`, `ScreenBorderOverlay`, `TargetPickerWindow`, `Themes/`)
- `prompts/` — System prompt (`kiro-system.md`)
- `tests/PersonalPcAgent.Tests/` — xUnit test suite

---

## License

[MIT](LICENSE)
