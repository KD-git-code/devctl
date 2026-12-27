# DevCtl — Project Agent Instructions

- **Repo Location:** `C:\Users\Hp\dev\systems\devctl` (Personal Git identity: `KD-git-code` / `krishnealdutta20@gmail.com`).
- **Stack:** Native Windows `.NET 8` solution (`DevCtl.Core`, `DevCtl.Infrastructure`, `DevCtl.Cli`, `DevCtl.UI` WPF, `DevCtl.Tests` xUnit).
- **Design Rules:**
  - Local-first and lightweight (target low RAM footprint on 16 GB VICTUS laptop).
  - Read Antigravity SQLite databases (`conversation_summaries.db`) and `mlbridge` SQLite (`runs.db`) strictly in `Mode=ReadOnly` — never mutate Antigravity internal state files or `~/.gemini/config/config.json`.
  - Never delete user files or auto-prune `C:\Users\Hp\Downloads` or `WallpaperManager_AutoChange`.
- **Verification:** Before concluding changes, run:
  ```powershell
  dotnet build DevCtl.sln -c Release
  dotnet test DevCtl.Tests\DevCtl.Tests.csproj
  prek run --all-files
  ```
- **CLI Shim:** `C:\Users\Hp\.local\bin\devctl.cmd` invokes `DevCtl.Cli\bin\Release\net8.0-windows\devctl.exe`. Rebuild in `Release` whenever CLI or UI changes are made.
