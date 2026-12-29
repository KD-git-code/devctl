# DevCtl — Cross-Platform Engineering Control Center (`v1.0.0`)

Cross-platform **`.NET 10` LTS** Engineering Control Center — native **WPF** desktop UI on Windows (`DevCtl.UI`), native **Avalonia 11** cross-platform desktop UI on Linux/macOS/Windows (`DevCtl.UI.Avalonia`), and unified **`devctl`** CLI.

## Installation (`v1.0.0`)

### Windows (`win-x64`)
1. Download **`DevCtl-Setup-v1.0.0-win-x64.exe`** and **`SHA256SUMS-v1.0.0.txt`** from GitHub Releases.
2. Verify checksum:
   ```powershell
   Get-FileHash .\DevCtl-Setup-v1.0.0-win-x64.exe -Algorithm SHA256
   ```
3. Run the installer — installs per-user into `%LOCALAPPDATA%\Programs\DevCtl` (`PrivilegesRequired=lowest`, zero UAC elevation), registers `devctl` and bundled `gsw` shims on User `PATH`, and launches the 6-step First-Run Setup Wizard.

### Linux (`linux-x64`)
1. Download **`DevCtl-v1.0.0-linux-x64.tar.gz`** and **`SHA256SUMS-v1.0.0.txt`** from GitHub Releases.
2. Verify checksum and install per-user (zero `sudo` required):
   ```bash
   sha256sum -c SHA256SUMS-v1.0.0.txt --ignore-missing
   tar -xzf DevCtl-v1.0.0-linux-x64.tar.gz
   bash linux-x64/install-linux.sh
   ```
   Installs into `~/.local/opt/devctl`, symlinks `devctl` and `devctl-gui` into `~/.local/bin`, and installs the desktop launcher into `~/.local/share/applications/devctl.desktop`.

## Architecture & Visual Identity

DevCtl shares one permanent tactile **Forge / Vector / Meridian** visual system across Windows WPF and Linux Avalonia:

- **FORGE** (Warm charcoal + copper `#D2865C`): Dynamic Hardware Dashboard (auto-detecting RAM, all mounted drives, and NVIDIA/AMD/Intel GPUs), Top 6 Recent Repo Cards, 5-KPI strip, Universal Command Palette (`Ctrl+K`), collapsible Live Operations Drawer (`Ctrl+J`), and 6-step First-Run Setup Wizard (`--onboarding`).
- **VECTOR** (Steel blue `#74A1C8`): Full 5-tab Project Workspaces featuring:
  - **Isolated Git Workbench:** Vertical commit DAG, inline `git-delta` ANSI diff viewer, Working Tree stage/unstage, stdin-safe `git commit -F -`, branch switching/creation, `.git` URL cloning, and multi-account `gsw` identity guard (with Native Git GCM opt-out).
  - **MLBridge Control Deck:** `.mlbridge.toml` parsing, dataset/kernel sync, `Dry Run` + 1-click safe `ruff --fix`, and `runs.db` history.
  - **Implementation Roadmap Editor:** Interactive `ProjectStage.md` / `ROADMAP.md` checklists + Raw Markdown mode.
  - **Project Task List:** SQLite-backed task tracking in `devctl.db`.
- **MERIDIAN** (Mineral teal `#59AFA7`): 4-deck Systems Observatory:
  - **Deck 01:** Live `ScottPlot 5` RAM/Commit/CPU/GPU oscilloscope (0% idle when hidden/minimized) + dynamic storage bars + filterable Doctor checks.
  - **Deck 02:** Python Environment Manager (`dev/.venv` + project venvs) + ABI-aware Scoped `.venv` Creator (`requirements.txt` import) + outdated `↑` badges + selective `uv` updates.
  - **Deck 03:** Optional Kaggle Live Bridge (`-f` streaming logs, `🔒 Lock` stream + Secondary Peek console, `mlbridge pull`, and Connector Gate).
  - **Deck 04:** CLI Toolchain Matrix, Masked Environment Variable Vault, and allowlisted Build-Cache Sweeper (`bin/`, `obj/`, `__pycache__/`, `.ruff_cache/`, `.next/`).
- **INTELLIGENCE CANVAS:** Interactive pan/zoom/drag Dependency & Cross-Project Impact Graph (persisted positions in `devctl.db`, manual-trigger 24h-cached OSV.dev vulnerability scanner + findings drawer, `↑` outdated indicators, Cluster Counts widget) AND **Repo File Constellation** (double-click any repo node for a radial folder/file explorer with distinct silhouettes and Deeper Heuristics cross-module arcs).

## Security & Guardrails Foundation

- **Least-Privilege Execution (`asInvoker`):** Never requests global admin/root elevation on Windows or Linux.
- **Zero Shell Injection:** `ProcessRunner` strictly uses `ProcessStartInfo.ArgumentList` with zero `cmd.exe /c`, `pwsh -Command`, or `/bin/sh -c` interpolation.
- **Repository Trust Boundary & Permission Prompts:** Repositories default to `Untrusted` in `devctl.db`. Executing project code or mutating/destructive commands triggers a deadlock-free permission guardrail (`Allow Once` / `Allow & Trust Project` / `Cancel`).
- **Mandatory Secret Redaction (`SecretRedactor`):** Masks GitHub PATs, API keys, Bearer/Basic headers, embedded URL credentials, `KEY=value` secrets, and multi-line PEM private key blocks across live streams, Operations Center, and SQLite audit history.
- **Transient Lock Immunity:** Read-only Git calls use `--no-optional-locks`, mutating Git calls serialize per-repo via `SemaphoreSlim` with transient backoff, and SQLite runs in WAL mode with `busy_timeout=5000`.

## CLI Usage

```bash
devctl                                   # Launch Desktop UI
devctl version                           # Print version & platform info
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

## Build, Verification & Dual-OS CI/CD

GitHub Actions (`.github/workflows/ci.yml`) runs three gates on every push/PR to `main`:
1. **`build-and-test` (`windows-latest`):** `.NET 10` Release build (`TreatWarningsAsErrors=true`) + 110 xUnit/security tests.
2. **`build-and-test-linux` (`ubuntu-latest`):** Cross-platform `.NET 10` Release build (Core, Infrastructure, CLI, `DevCtl.UI.Avalonia`, Tests) + 110 Linux tests + `build-linux.sh` `tar.gz` bundle smoke verification + artifact upload.
3. **`security-guardrails` (`windows-latest`):** Static guardrail audit (`scripts/security-check.ps1`).

```powershell
# Local Windows verification + installer packaging
pwsh -NoProfile -File build-installer.ps1
pwsh -NoProfile -File scripts\verify-clean-machine.ps1
prek run --all-files
```
