# DevCtl — Engineering Control Center Roadmap

Native Windows `.NET 8` WPF + CLI workstation built on one permanent tactile **Forge / Vector / Meridian** design system with least-privilege (`asInvoker`) security guardrails.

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

## Stage 7: Optional Ecosystem Bridges [optional]
- [ ] `TaskDash.Plugin.DevCtlBridge` bi-directional task sync
- [ ] Optional shadow system tray & OS toast notifications (deferred until needed)
