# DevCtl

Native Windows `.NET 8` WPF + CLI **Project Hub, Environment Doctor, and Antigravity Control Center** for `C:\Users\Hp\dev`.

## Highlights (v0.2.0)

- **TaskDash-Aligned Design System:** Custom frameless Windows 11 chrome, Lucide vector icons, 6 live animated color themes (`Obsidian Violet`, `Midnight Indigo`, `Nordic Slate`, `Ocean Depth`, `Arctic Glow`, `Soft Dawn`), WCAG contrast guarantees, smooth scroll, and slide-in toast notifications.
- **Command Center Overview:** Live animated radial SVG ring gauges (RAM, Drive C:, Drive D:, RTX 4050 GPU/VRAM), "Jump Back In" pinned/recent projects, Attention signals, and recent Antigravity chats.
- **Projects Hub + Slide-Out Inspector:** Filter chips (`All Active`, `★ Pinned`, `Python / ML`, `.NET 8`, `Web / Node`, `Dirty`, `Archived`), sorting, persistent per-project scratchpad notes, dirty working-tree file previews, one-click launchers (`Antigravity`, `VS Code`, `PW7`, `Git Bash`, `LazyGit`, `Explorer`, `GitHub ↗`), and an **interactive verification runner** (`Tests`, `Lint/Build`, `prek`, `Git Fetch`) with embedded console output.
- **Command Palette (`Ctrl+K`) & New Project Wizard (`N`):** Instant fuzzy jump across all projects, Antigravity conversations, views, actions, and themes.
- **MLBridge & Antigravity Integration:** Dedicated views for `~/.local/share/mlbridge/runs.db` and read-only `conversation_summaries.db`.
- **Archive / Ignore Support:** Mute retired or academic repos (`emission-handler`, `verc-test`, etc.) from active lists and Doctor warnings while keeping them toggleable anytime.

## CLI Usage

```powershell
devctl                                   # Launch the WPF Dashboard UI
devctl list [--stack ml|dotnet|web] [--dirty] [--pinned] [--all]
devctl doctor                            # Telemetry progress bars + environment checks
devctl convs [project] [--limit N]       # Antigravity conversation history
devctl runs [project] [--limit N]        # MLBridge Kaggle & experiment runs
devctl open <project> [--ide agy|code|wt|bash|lazygit|explorer|github]
devctl run <project> <test|lint|prek|fetch|status>
devctl pin|unpin <project>               # Star favorites (synced with UI)
devctl ignore|unignore <project>         # Archive/restore retired projects
devctl new <name> [--stack python-ml|dotnet|web] [--scope personal|academic]
```

## Keyboard Shortcuts (UI)

| Key | Action |
|---|---|
| `Ctrl+K` | Open Command Palette |
| `1` – `6` | Switch Views (`Overview`, `Projects`, `AG Chats`, `ML Runs`, `Doctor`, `Settings`) |
| `N` | New Project Wizard |
| `F` or `/` | Focus active search input |
| `R` | Refresh workspace & telemetry |
| `Esc` | Close slide-out Inspector Drawer |

## Build & Test

```powershell
dotnet build DevCtl.sln -c Release
dotnet test DevCtl.Tests\DevCtl.Tests.csproj -c Release
```
