# DevCtl — Engineering Control Center Roadmap

Cross-platform `.NET 10` LTS workstation (`DevCtl.UI` native WPF on Windows, `DevCtl.UI.Avalonia` cross-platform Linux/macOS/Windows UI, and `devctl` CLI) built on one permanent tactile **Forge / Vector / Meridian** design system with least-privilege (`asInvoker`) security guardrails.

## Stage 1: Core Architecture, Security Gate & Forge Shell [done]
- [x] Unified warm-charcoal & copper design system (`ForgeTokens`, `Typography`, `Controls`)
- [x] Eliminate `cmd.exe /c` shell interpolation (`ProcessRunner` `ArgumentList` only)
- [x] SQLite WAL store (`devctl.db`), `SecretRedactor`, `PathGuard`, Trust Gate & `PermissionPromptWindow`
- [x] Local `prek` security hooks + GitHub Actions CI (`windows-latest`)

## Stage 2: Universal Command Registry & Async Operations Center [done]
- [x] Context-aware `ICommandRegistry` with MRU ranking & trailing-token parameter auto-fill
- [x] Async `OperationExecutor` with live streaming redaction, cancellation & Bottom Ops Drawer
- [x] Brushed satin copper metallic depth & GPU-cached machined micro-texture

## Stage 3: Isolated Vector Git Workbench [done]
- [x] Vertical interactive commit DAG graph (Newest/Oldest toggle + drag-to-pan)
- [x] Inline native `git-delta` UTF-8 diff viewer (`AnsiParser`)
- [x] Working-tree staging, stdin-safe `git commit -F -`, branch management & dual-context `gsw` guard

## Stage 4: Vector Productivity Suite [done]
- [x] First-class MLBridge Control Deck (`Tomlyn` `.mlbridge.toml` parser, assets, dry-run/push/pull)
- [x] Editable `ProjectStage.md` Implementation Roadmap with priority reordering & Raw Markdown mode
- [x] Calm Project Task List backed by `devctl.db` (`IProjectTaskStore`, TaskDash API v1.0 ready)

## Stage 5: Meridian Systems Observatory & Environment Manager [done]
- [x] Live `ScottPlot 5` RAM, Commit, CPU, VRAM, and GPU temperature timelines (paused when hidden/minimized)
- [x] Decorated Forge/Meridian 4-deck animated carousel with Azimuth Compass & Remediation Inspector
- [x] Python Environment Manager (`dev\.venv` + uv tools + project venvs) with guarded `uv` install/upgrade/uninstall
- [x] Kaggle Live Bridge (`kaggle kernels list/status/logs -f` + `mlbridge watch`) & lightweight Dynamic Auto-Updater
- [x] Toolchain Matrix & Masked Environment Variable Vault (`SecretRedactor` + User PATH integrity)

## Stage 6A: Caching, Persistent State, Customizable gsw & UI Modernization [done]
- [x] Native `.NET 8` 2-tier cache (L1 RAM + L2 SQLite `cache_entries` in `devctl.db`) & zero-reset MSO view-state persistence
- [x] Per-repository allowlisted Build-Cache Sweeper (`bin/`, `obj/`, `__pycache__/`, `.ruff_cache/`, `.next/`) with guarded cleanup
- [x] Customizable multi-account `gsw` profile registry (`~/.config/gsw/accounts.json`) shared across CLI & DevCtl UI
- [x] Concept A ("Aperture Dial") multi-res `.ico` + animated titlebar emblem, full-bleed Forge Dashboard + 5-pill KPI strip & animated resizable `Ctrl+J` drawer

## Stage 6B: Intelligence — Draggable Dependency & Impact Canvas [done]
- [x] Dedicated unobstructed `Intelligence` view with free-form draggable nodes (persisted in `devctl.db`), pan/zoom & seamless click-focus camera glide
- [x] Animated directional "depends on" / reverse-impact flowing pulse edges & floating interactive Probe Widgets beside the selected node
- [x] Direct `.dist-info/METADATA` + `pyproject.toml`/static Python imports/`.csproj`/`package.json` dependency graph with dynamic `uv` tooling
- [x] Cross-project reverse impact blast-radius preview before modifying shared `dev\.venv` packages & manual-trigger 24h-cached OSV.dev advisory badges

## Stage 6C: Stabilization, 60 FPS Performance, Custom Clusters & Scoped `.venv` [done]
- [x] Eliminate all transient `.git/index.lock`, SQLite `SQLITE_BUSY`, JSON `.tmp`, and overlapping refresh collisions (`--no-optional-locks`, per-repo `SemaphoreSlim` + backoff, pooled WAL + `busy_timeout=5000`)
- [x] Force UTF-8 Python stdio (`PYTHONUTF8=1`) and non-interactive Git/GCM (`GCM_INTERACTIVE=never`) with deterministic `\academic\` / personal fallback + 1-click Pin All Unpinned Repos
- [x] 60 FPS razor-sharp Intelligence Canvas (zero scaled `DropShadowEffect`, frozen brushes, hover/focus-only pulses, inter-cluster gaps, toggleable OSV & Cluster Count widgets, outdated `↑` + selective `uv` update)
- [x] Customizable Project Clusters (Primary + optional Secondary tags, random unique colors, Settings manager, New Project inline creator)
- [x] ABI-aware Scoped `.venv` Creator (`[Package Name] [Version]` appendable rows + `Import requirements.txt` syntax validator + `.pth` global pool inheritance)
- [x] Smart change-triggered batched Kaggle Live Bridge (`mlbridge kernels --statuses N --json`), Forge Dashboard Top 6 Recent Repo Cards, global smooth scrolling & `devctl-ag` skill

## Stage 7: Distribution, Wizard & Cross-Platform Port (`v1.0.0`)
- [x] **Phase 0 (`v0.9.5`):** Code Health, Security & Redundancy Audit (ReDoS timeouts, symlink blocks, XXE guard, OSV caps, CTS leak fixes)
- [x] **Phase 1 (`v0.9.6`):** Dynamic Multi-Drive/GPU Hardware, De-Hardcoded Workspace Roots (`DEVCTL_DATA_DIR`, dynamic root heuristics), Standalone `gsw` Repo + Native GCM Opt-Out, Optional Connectors (`mlbridge devctl-init` handshake, Kaggle/Antigravity/Obsidian toggles) & Folder Account Pinning
- [x] **Phase 2 (`v0.9.7`):** Intelligence Repo Visualizer (Radial Constellation expandable folder/file canvas + Deeper Heuristics intra-repo dependency/config/test-target toggle)
- [x] **Phase 3 (`v0.9.8`):** Inno Setup 6 Windows Installer (`PrivilegesRequired=lowest`, `asInvoker`, User PATH + bundled `gsw` shim) + C# 6-Step Phase 2 First-Run Onboarding Wizard (`--onboarding` & `DEVCTL_DATA_DIR`)
- [x] **Phase 4A (`v0.9.9`):** `.NET 10` LTS Upgrade (patched SQLite `10.0.16`), Cross-Platform `PlatformEnv` (`/proc/meminfo`, `/proc/stat`, `/sys/class/drm`, XDG paths, POSIX PATH & venvs), Native Linux CLI & Cloud Dual-OS CI (`windows-latest` + `ubuntu-latest`)
- [x] **Phase 4B (`v1.0.0`):** Cross-Platform `DevCtl.UI.Avalonia` Desktop UI (`Avalonia 11.3.24` + `ScottPlot.Avalonia` live oscilloscope + Radial Repo Visualizer) + Linux Packaging (`build-linux.sh` tar.gz/AppImage & `devctl.desktop`) verified on `ubuntu-latest` CI
- [x] **Phase 5 (`v1.0.0`):** Clean-Machine & Cross-Platform Verification Matrix (multi-drive/Linux hardware tests, clean-slate `DEVCTL_DATA_DIR` verification script, Windows Sandbox `.wsb`, and live `ubuntu-latest` Linux `tar.gz` bundle verification)
- [x] **Phase 6 (`v1.0.0` Release Gate):** Full Avalonia UI Cross-Platform Parity (Command Palette, Live Operations Drawer, 5-Tab Vector Project Workspace & Git Workbench, 4-Deck Meridian Observatory, 6-Step Onboarding Modal, Draggable OSV/Silhouettes Intelligence Canvas, Deadlock-Free Async Permission Guardrail) -> Dual Windows + Linux `v1.0.0` GitHub Release

## Stage 8: Optional Ecosystem Bridges [optional]
- [ ] `TaskDash.Plugin.DevCtlBridge` bi-directional task sync
- [ ] Optional shadow system tray & OS toast notifications (deferred until needed)
