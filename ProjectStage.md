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

## Stage 6: Dependency Intelligence & Impact Graph [upcoming]
- [ ] Direct `.dist-info/METADATA` + `pyproject.toml`/`.csproj`/`package.json` dependency graph (`QuikGraph`)
- [ ] Cross-project reverse impact preview before modifying shared `dev\.venv` packages
- [ ] Interactive zoom/pan progressive dependency canvas + cached OSV.dev advisory checks

## Stage 7: Optional Ecosystem Bridges [upcoming]
- [ ] `TaskDash.Plugin.DevCtlBridge` bi-directional task sync
- [ ] System tray & global `Win+Alt+D` quick-summon palette
- [ ] Per-project build-cache footprint inspector & guarded cleanup
