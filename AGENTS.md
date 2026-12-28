# DevCtl — Project Agent Instructions

- **Repo Location:** `C:\Users\Hp\dev\systems\devctl` (Private repo `KD-git-code/devctl`; Personal Git identity: `Krishneal Dutta <krishnealdutta20@gmail.com>`).
- **Stack:** Native Windows `.NET 8` solution (`DevCtl.Core`, `DevCtl.Infrastructure`, `DevCtl.Cli`, `DevCtl.UI` WPF with DI + modular Forge/Vector/Meridian views, `DevCtl.Tests` xUnit).
- **Architectural & Security Mandates:**
  - **Unified Design System:** Use `DevCtl.UI\DesignSystem\` tokens (`ForgeTokens.xaml`, `Typography.xaml`, `Icons.xaml`, `Controls.xaml`) — Forge copper (`#C87D55`), Vector steel-blue (`#6E9BC2`), Meridian teal (`#52A69E`). Never add always-running background animation timers.
  - **Least Privilege:** Keep `DevCtl.UI\app.manifest` strictly `level="asInvoker"`. Never globally elevate.
  - **Process Execution:** Always use `DevCtl.Infrastructure.Execution.ProcessRunner` (`ProcessStartInfo.ArgumentList` only). Never use `cmd.exe /c`, flat `ProcessStartInfo.Arguments = ...`, or `pwsh -Command`.
  - **Guardrails & Redaction:** Gate repo-code execution and mutating actions with `TrustPolicy` + `PermissionPromptWindow`, pass all outputs/audit fields through `SecretRedactor`, validate paths/URLs via `PathGuard`, and log operations to `DevCtlDb` (`%LOCALAPPDATA%\DevCtl\devctl.db`, SQLite WAL).
  - **Isolated Git/GitHub Boundary:** Keep Git inspection and `gsw`/GitHub interactions confined to `DevCtl.Infrastructure\Git\`.
  - **External Read-Only Boundary:** Read Antigravity `conversation_summaries.db` and `mlbridge` `runs.db` strictly in `Mode=ReadOnly` — never mutate Antigravity internal state or `~/.gemini/config/config.json`.
  - **Never** delete user files or auto-prune `C:\Users\Hp\Downloads` or `WallpaperManager_AutoChange`.
- **Verification (Required Before Concluding Edits):**
  ```powershell
  dotnet build DevCtl.sln -c Release -p:TreatWarningsAsErrors=true
  dotnet test DevCtl.Tests\DevCtl.Tests.csproj -c Release --no-build
  pwsh -NoProfile -File scripts\security-check.ps1
  prek run --all-files
  ```
- **CLI Shim:** `C:\Users\Hp\.local\bin\devctl.cmd` invokes `DevCtl.Cli\bin\Release\net8.0-windows\devctl.exe`. Rebuild in `Release` whenever CLI or UI changes are made.
