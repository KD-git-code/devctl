# DevCtl — Engineering Control Center

Native Windows `.NET 8` WPF + CLI **Engineering Control Center** for `C:\Users\Hp\dev`.

## Architecture & Visual Identity (v0.4.0 — Phase 1)

DevCtl uses **one permanent unified visual system** across three contextual workspace identities:

- **FORGE** (Deep warm charcoal + muted copper `#C87D55`): Global Control Deck, Repository directory, Command Palette (`Ctrl+K`), and bottom workstation telemetry strip.
- **VECTOR** (Steel-blue `#6E9BC2` accent): Dedicated full-page Project Workspaces with Git status, isolated `gsw` dual-context identity guard (commit author, `gh` CLI account, and Git Credential Manager alignment), guarded live-streaming Run & Verify deck, linked Antigravity conversations, and MLBridge runs preview.
- **MERIDIAN** (Desaturated teal `#52A69E` accent): Systems Observatory, Environment Doctor (RAM, NVMe drives, RTX 4050 GPU/VRAM, PATH, Python `.venv`, 14-tool CLI suite, Obsidian vaults, Antigravity rules, Git hygiene), and redacted SQLite Audit Log.

## Security & Guardrails Foundation

- **Least-Privilege Execution (`asInvoker`):** Enforced via `DevCtl.UI\app.manifest` and CI static checks. DevCtl never elevates globally.
- **Zero Shell Injection:** `ProcessRunner` strictly uses `ProcessStartInfo.ArgumentList` with zero `cmd.exe /c` or `pwsh -Command` string interpolation, and invokes `node.exe + npm-cli.js` directly for Node actions.
- **Repository Trust Boundary & Permission Prompts:** Repositories default to `Untrusted` in `%LOCALAPPDATA%\DevCtl\devctl.db`. Executing repo code, tests, builds, hooks, or Git account switches triggers `PermissionPromptWindow` (`Allow Once` / `Trust Repo & Run` / `Cancel`) in the UI or blocks cleanly in the CLI until approved via `devctl trust <project>`.
- **Mandatory Secret Redaction (`SecretRedactor`):** Masks GitHub PATs, Google/Gemini/OpenAI/Anthropic keys, AWS keys, Bearer/Basic headers, embedded URL credentials, `KEY=value` secrets, and multi-line PEM private key blocks across live streams, crash logs, and SQLite audit history.
- **Path & File Allowlist (`PathGuard`):** Blocks directory traversal, unsafe URI schemes (`file://`, `javascript:`), and executable file launches.

## CLI Usage

```powershell
devctl                                   # Launch the WPF Workstation UI
devctl ui [--view doctor|repos|audit]    # Deep-link into a specific workstation view
devctl ui --project <name>               # Deep-link directly into a Vector Project Workspace
devctl --version                         # Print version & privilege mode
devctl list [--stack ml|dotnet|web] [--dirty] [--pinned] [--all]
devctl doctor                            # Meridian telemetry + environment checks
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
| `Ctrl+K` | Open Command Palette |
| `1` – `7` | Switch Views (`Dashboard`, `Repositories`, `AG Chats`, `ML Runs`, `Doctor`, `Audit Log`, `Settings`) |
| `Alt+←` | Return from Vector Project Workspace to Repositories |
| `N` | New Project Wizard |
| `F` or `/` | Focus active search input |
| `R` | Refresh workspace & telemetry |

## Build, Test & CI/CD

GitHub Actions (`.github/workflows/ci.yml`) runs two jobs on every push/PR to `main`:
1. `build-and-test`: `dotnet build -c Release -p:TreatWarningsAsErrors=true` + `dotnet test` (xUnit + security tests).
2. `security-guardrails`: `scripts/security-check.ps1` static guardrail verification (also hooked locally via `prek`).

```powershell
dotnet build DevCtl.sln -c Release -p:TreatWarningsAsErrors=true
dotnet test DevCtl.Tests\DevCtl.Tests.csproj -c Release --no-build
pwsh -NoProfile -File scripts\security-check.ps1
prek run --all-files
```
