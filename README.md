# DevCtl — Engineering Control Center

Native Windows `.NET 8` WPF + CLI **Engineering Control Center** for `C:\Users\Hp\dev`.

## Architecture & Visual Identity (v0.7.0 — Phase 4)

DevCtl uses **one permanent tactile visual system** (0% idle CPU — static GPU-cached machined micro-texture, brushed metallic tonal depth, cross-fading contextual accents, and configurable transition speed in Settings) across three contextual workspace identities:

- **FORGE** (Warm obsidian charcoal + brushed satin copper `#D2865C`): Global Control Deck, Morning Sync, Repository directory, smooth-resizing Universal Command Palette (`Ctrl+K`), collapsible Operations Drawer (`Ctrl+J`), and bottom telemetry strip.
- **VECTOR** (Brushed steel-blue `#74A1C8` accent): Dedicated full-page Project Workspaces featuring:
  - **Isolated Git Workbench:** Vertical commit DAG with drag-to-pan + Newest/Chronological toggle, inline native **`git-delta`** ANSI diff viewer, Working Tree explorer, stdin-safe `git commit -F -`, branch switcher/creator, live `.git` watcher, and dual-context `gsw` author + `gh`/GCM pre-push guard.
  - **MLBridge Control Deck:** Spec-compliant `.mlbridge.toml` parsing (`Tomlyn`), local synced assets & notebooks inventory, guarded `Dry Run`, `Push Dataset`, `Push Kernel`, `Pull Outputs`, and project `runs.db` history.
  - **Implementation Roadmap Editor:** Auto-detects `ProjectStage.md` / `ROADMAP.md` with structured stage cards, interactive checkboxes, stage priority reordering (`▲`/`▼`), status cycling, non-destructive prose preservation, and Raw Markdown editing.
  - **Project Task List:** Calm, grouped checklist persisted in `devctl.db` (`project_tasks`) with GUID + `taskdash_id` sync schema ready for TaskDash Plugin API v1.0.
- **MERIDIAN** (Mineral teal `#59AFA7` accent): Systems Observatory, Environment Doctor (RAM, NVMe drives, RTX 4050 GPU/VRAM, PATH, Python `.venv`, 14-tool CLI suite, Obsidian vaults, Antigravity rules, Git hygiene), and filterable SQLite Audit Log.

## Universal Command Registry & Async Operations Center

- **Universal Command Registry (`ICommandRegistry`):** Powers `Ctrl+K`, UI actions, hotkeys, and CLI dispatch from one catalog with context-aware boosting (Vector project commands rise automatically when inside a project), MRU frequency ranking (`command_usage`), risk badges (`READ` / `WRITE` / `DESTRUCTIVE`), trailing-token auto-fill (`gsw academic`, `open rsna`), and inline parameter prompts.
- **Async Operations Center (`OperationExecutor`):** Tracks background operations with live redacted streaming output, individual & global cancellation, collapsible Bottom Operations Drawer (`Ctrl+J`), dedicated Operations Center view (`5`), and automatic SQLite audit logging.
- **Morning Sync (`git.fetch-all` / `devctl sync`):** Fetches all active Git repositories concurrently (bounded parallelism) with live progress and per-repo summaries.

## Security & Guardrails Foundation

- **Least-Privilege Execution (`asInvoker`):** Enforced via `DevCtl.UI\app.manifest` and CI static checks. DevCtl never elevates globally.
- **Zero Shell Injection:** `ProcessRunner` strictly uses `ProcessStartInfo.ArgumentList` with zero `cmd.exe /c` or `pwsh -Command` string interpolation, and invokes `node.exe + npm-cli.js` directly for Node actions.
- **Repository Trust Boundary & Permission Prompts:** Repositories default to `Untrusted` in `%LOCALAPPDATA%\DevCtl\devctl.db`. Executing repo code, tests, builds, hooks, or mutating commands triggers `PermissionPromptWindow` (`Allow Once` / `Trust Repo & Run` / `Cancel`) in the UI or blocks cleanly in the CLI until approved via `devctl trust <project>`.
- **Mandatory Secret Redaction (`SecretRedactor`):** Masks GitHub PATs, Google/Gemini/OpenAI/Anthropic keys, AWS keys, Bearer/Basic headers, embedded URL credentials, `KEY=value` secrets, and multi-line PEM private key blocks across live streams, Operations Center logs, crash logs, and SQLite audit history.

## CLI Usage

```powershell
devctl                                   # Launch the WPF Workstation UI
devctl ui [--view doctor|ops|audit]      # Deep-link into a specific workstation view
devctl ui --project <name>               # Deep-link directly into a Vector Project Workspace
devctl --version                         # Print version & privilege mode
devctl list [--stack ml|dotnet|web] [--dirty] [--pinned] [--all]
devctl doctor                            # Meridian telemetry + environment checks
devctl commands [search]                 # Inspect Universal Command Registry catalog
devctl sync                              # Morning Sync: fetch all active Git repos
devctl convs [project] [--limit N]       # Antigravity conversation history
devctl runs [project] [--limit N]        # MLBridge Kaggle & experiment runs
devctl audit [--limit N] [--search Q]    # Redacted SQLite operational audit log
devctl open <project> [--ide agy|code|wt|bash|lazygit|explorer|github]
devctl run <project> <test|lint|prek|fetch|status>
devctl trust|untrust <project>           # Manage repository execution trust boundary
devctl pin|unpin <project>               # Star favorites (synced with UI)
devctl ignore|unignore <project>         # Archive/restore retired projects
devctl new <name> [--stack python-ml|dotnet|web] [--scope personal|academic]
```

## Keyboard Shortcuts (UI)

| Key | Action |
|---|---|
| `Ctrl+K` | Open Universal Command Palette |
| `Ctrl+J` | Toggle Bottom Operations Drawer |
| `1` – `8` | Switch Views (`Dashboard`, `Repositories`, `AG Chats`, `ML Runs`, `Operations`, `Doctor`, `Audit Log`, `Settings`) |
| `Alt+←` | Return from Vector Project Workspace to Repositories |
| `N` | New Project Wizard |
| `F` or `/` | Focus active search input |
| `R` | Refresh workspace & telemetry |

## Build, Test & CI/CD

GitHub Actions (`.github/workflows/ci.yml`) runs two jobs on every push/PR to `main`:
1. `build-and-test`: `dotnet build -c Release -p:TreatWarningsAsErrors=true` + `dotnet test` (xUnit + security + command/ops tests).
2. `security-guardrails`: `scripts/security-check.ps1` static guardrail verification (also hooked locally via `prek`).

```powershell
dotnet build DevCtl.sln -c Release -p:TreatWarningsAsErrors=true
dotnet test DevCtl.Tests\DevCtl.Tests.csproj -c Release --no-build
pwsh -NoProfile -File scripts\security-check.ps1
prek run --all-files
```
