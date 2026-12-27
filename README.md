# DevCtl

Native Windows `.NET 8` WPF + CLI **Project Manager, Environment Health Checker, and Antigravity Conversation Hub** for `C:\Users\Hp\dev`.

## Features

- **Workspace Discovery:** Auto-discovers projects across `C:\Users\Hp\dev\` (`systems/`, `web/`, `python/genai/`, `academic/`), detects tech stacks (`.NET 8`, `Python/ML`, `Web/Node`, `Systems`, `Research`), Git branch/dirty count/commit SHA, and repo governance flags (`AGENTS.md`, `prek`, `mlbridge`, tests).
- **Git Account Guard:** Flags personal (`KD-git-code`) vs academic (`24f2009374`) remote/identity mismatches and provides one-click `gsw personal` / `gsw academic` switching inside the UI.
- **Antigravity Conversation Hub:** Reads `~/.gemini/antigravity/conversation_summaries.db` in safe read-only mode, maps top-level conversations to each project, and provides one-click workspace launchers, brain directory explorer, and conversation ID copy.
- **Environment Doctor & Live Telemetry:** Displays real-time RAM, C:/D: SSD space, and RTX 4050 GPU/VRAM gauges alongside automated checks for PATH hygiene, `C:\Users\Hp\dev\.venv`, core CLI toolchain, local Obsidian vaults (`C:\Users\Hp\Vaults`), and `GEMINI.md`/skills.
- **Project Scaffolder:** `devctl new <name>` creates a canonical repo layout under `C:\Users\Hp\dev\` with `.gitignore`, `AGENTS.md`, `.pre-commit-config.yaml`, and Git initialized.

## Architecture

| Project | Role |
|---|---|
| `DevCtl.Core` | Pure domain models (`ProjectInfo`, `GitStatusInfo`, `AntigravityConversation`, `SystemHealthSnapshot`) |
| `DevCtl.Infrastructure` | `WorkspaceScanner`, `GitInspector`, `AntigravityReader` (SQLite read-only), `MlBridgeReader`, `SystemHealthService`, `AppLauncher`, `ProjectScaffolder` |
| `DevCtl.Cli` | Fast console entrypoint (`devctl` on `PATH`) |
| `DevCtl.UI` | Dark-theme `.NET 8` WPF dashboard (`DevCtl.UI.exe`) |
| `DevCtl.Tests` | xUnit unit tests covering Git identity validation, URI decoding, SQLite conversation reads, workspace scanning, and scaffolding |

## CLI Usage

```powershell
devctl                                   # Launch the WPF Dashboard UI
devctl ui                                # Launch the WPF Dashboard UI explicitly
devctl list                              # List all discovered projects in C:\Users\Hp\dev
devctl list --stack ml --dirty           # Filter by stack (ml|dotnet|web) and dirty Git state
devctl doctor                            # Run full system, PATH, Python, Vault & Git health checks
devctl convs                             # Show recent top-level Antigravity conversations
devctl convs RSNA --limit 10             # Filter Antigravity conversations for a project
devctl open task-dash --ide agy          # Open project in Antigravity (agy|code|wt|bash|explorer)
devctl new my-tool --stack python-ml     # Scaffold a new canonical project (--scope personal|academic)
```

## Build & Test

```powershell
dotnet build DevCtl.sln -c Release
dotnet test DevCtl.Tests\DevCtl.Tests.csproj
```
