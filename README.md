# Sensor Wall Games

Interactive-wall sensor games ecosystem powered by **Bring Engine (`v0.26.0`, .NET 10)**, featuring **Sensor Wall Hub (`SensorHub`)**, the shared **`SensorGame.Sdk`** plugin & WallPulse LiDAR library, a reusable starter template, exported game plugins, and a privacy-first Feedback relay service.

---

## Prerequisites

- **Windows 10/11 (`win-x64`)** (for interactive-wall deployment & `SensorHub` desktop builds)
- **.NET 10 SDK** (`10.0.x`)
- **GitHub CLI (`gh`)** authenticated (used by `scripts/get_sdk.ps1` and `scripts/publish_game.ps1`)
- **Node.js 24+** (only required for `services/feedback-worker` tests & Cloudflare Worker deployment)

---

## 1. Quick Start & SDK Setup

Fetch and cache Bring Engine SDK `v0.26.0` into `%USERPROFILE%\.bring\sdk\v0.26.0` and generate the local (gitignored) `.bring-sdk.props`:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/get_sdk.ps1
```

Build the entire solution (`SensorGame.Sdk`, `SensorHub`, tests, template, and games) and run automated tests:

```powershell
dotnet build SensorGames.sln -c Release
dotnet test tests/SensorHub.Tests/SensorHub.Tests.csproj -c Release
```

---

## 2. Building & Running SensorHub

### Run from Source (Development)

```powershell
# Launch windowed on a developer desktop (Mouse Test Click enabled when LiDAR is disconnected)
dotnet run --project hub/SensorHub/SensorHub.csproj -c Release -- --windowed

# Verify offline <10ms startup consistency check and print JSON report
dotnet run --project hub/SensorHub/SensorHub.csproj -c Release -- --verify-startup

# Run a game's deterministic playtest/round.json headless or windowed
dotnet run --project hub/SensorHub/SensorHub.csproj -c Release -- --headless --playtest-game target-pop
dotnet run --project hub/SensorHub/SensorHub.csproj -c Release -- --playtest-game target-pop

# Launch directly into a specific installed/local game
dotnet run --project hub/SensorHub/SensorHub.csproj -c Release -- --windowed --launch-game target-pop
```

Common `SensorHub` CLI options:

| Flag | Description |
|---|---|
| `--windowed` | Launch in a desktop window instead of borderless fullscreen |
| `--headless` | Run without creating a visible OS window (for automated playtests) |
| `--hidden` | Launch with a hidden GPU window (for offscreen screenshot capture) |
| `--data-dir <dir>` | Override Hub data directory (default: `%LOCALAPPDATA%\SensorHub`) |
| `--catalog-url <url>` | Override catalog manifest URL (default: `https://bratyxd.github.io/sensor-games/manifest.json`) |
| `--feedback-url <url>` | Override Feedback Worker base URL (also supports `SENSOR_HUB_FEEDBACK_URL` env var) |
| `--verify-startup` | Run fast offline startup check, print elapsed ms & JSON summary, and exit |
| `--playtest-game <slug-or-dir>` | Execute `playtest/round.json` (or `--playtest <script>`), assert metrics, print diagnostics, verify 0 native leaks |
| `--capture-thumbnail <png>` | Capture a clean 16:9 in-game gameplay screenshot (with Hub chrome hidden) at the playtest `"screenshot"` cue (`--thumb-width 640 --thumb-height 360`) |
| `--launch-game <slug-or-dir>` | Boot directly into the specified game plugin |
| `--open-settings` / `--open-feedback` / `--demo-refresh` | Open Settings overlay, Feedback modal, or demo blocking Refresh modal on launch |
| `--frames N --screenshot <png>` | Render `N` frames and save a screenshot PNG, then exit |

### Build Standalone Release Package (`win-x64`)

Publishes a self-contained single-file ReadyToRun package into `dist/hub/SensorHub-v<ver>-win-x64/`, creates a deterministic archive `dist/hub/sensor-hub-v<ver>-win-x64.zip`, writes `dist/hub/SHA256SUMS.txt`, and automatically prunes older local versions for the target runtime in `dist/hub/` so only the latest version is retained:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build_hub.ps1

# Also update the "hub" section of catalog/manifest.json:
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build_hub.ps1 -UpdateManifest
```

---

## 3. WallPulse LiDAR Calibration Path

`SensorHub` exclusively manages Slamtec RPLIDAR hardware and shares calibration seamlessly with **WallPulse** at:

```text
%LOCALAPPDATA%\InteractiveWall\lidar_calibration.json
```

- Uses `schemaVersion: 1` with atomic write-through saves and `.bak` fallback (`SensorGame.Sdk.Wall.WallCalibrationStorage`).
- Game plugins **never** open COM ports directly; they receive normalized `WallHitInput (U, V)` coordinates from `SensorHub`.
- Press `ESC` (or click the top-right Menu button) inside `SensorHub` or any running game to open the permanent overlay for **Reload WallPulse Settings**, **3x3 Calibration Crosshairs**, **Mouse Cursor / Test Click**, **Display Picker**, **Sound**, **Send Feedback**, and **Return to Hub**.

---

## 4. Creating a New Sensor Game

### Option A: Agent Skill (`/bring-sensor-game`)

This repository includes the repo-local **`bring-sensor-game`** skill at [`.agents/skills/bring-sensor-game/SKILL.md`](./.agents/skills/bring-sensor-game/SKILL.md). Invoke:

```text
/bring-sensor-game <describe your interactive-wall game idea>
```

The skill scaffolds under `games/<slug>/` from `template/sensor-game-template/`, enforces soft-ball wall ergonomics, builds deterministic `Simulation/` + `SimTests`, packs BC1/BC3 `.bpack` bundles, verifies inside `SensorHub`, and exports into `catalog/manifest.json`.

### Option B: Manual Scaffold from Template

1. Copy `template/sensor-game-template/` to `games/<slug>/` (never run `git init` inside `games/<slug>/`).
2. Rename the plugin `.csproj`, update `<AssemblyName>`, `<RootNamespace>`, and `game.json` (`id`, `name`, `version`, `entryType`, `minHubVersion`, `tags`, `thumbnail`).
3. Keep `<Private>false</Private>` and `<ExcludeAssets>runtime</ExcludeAssets>` on `BringEngine` and `SensorGame.Sdk` references so the exported plugin DLL stays lightweight.
4. Register the game `.csproj` and its `SimTests.csproj` in `SensorGames.sln`:
   ```powershell
   dotnet sln SensorGames.sln add games/<slug>/<GameName>.csproj games/<slug>/tests/SimTests/SimTests.csproj
   ```
5. Place source art/textures in `games/<slug>/raw_assets/<bundle>/` (never loose `.png`/`.jpg` in `assets/` or `bundles/`), add deterministic assertions plus a peak-action `{ "cmd": "screenshot", "path": "thumbnail" }` cue in `games/<slug>/playtest/round.json`, and capture a real 16:9 in-game card thumbnail (`games/<slug>/thumbnail.png`) rendered directly inside `SensorHub` game cards:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game <slug>
   # Also supports capturing the canonical starter template:
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game template
   ```

---

## 5. Exporting & Publishing a Game

### Capture In-Game Thumbnail & Export Locally

First capture (or refresh) the game's representative 640x360 16:9 active-gameplay screenshot (`games/<slug>/thumbnail.png`) directly from the running game via `scripts/capture_thumbnail.ps1` and inspect it visually.

Then run `scripts/export_game.ps1` to pack `raw_assets/` into `bundles/*.bpack` via `BringPacker`, enforce **zero loose textures** in `assets/` and `bundles/`, compile the Release plugin DLL, stage a minimal plugin package, build deterministic `dist/games/<slug>-v<ver>.zip` + `.sha256`, prune older local versions of `<slug>` in `dist/games/` so only the latest version is retained, copy `games/<slug>/thumbnail.png` to `catalog/thumbnails/<slug>.png` (displayed inside `SensorHub` game cards), and update `catalog/manifest.json`:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game target-pop
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/export_game.ps1 -Game target-pop
```

### Publish a GitHub Release

Executes the game's `SimTests` suite first (ensuring Bring SDK is present), then runs `export_game.ps1`, stages `SHA256SUMS.txt` in a temporary directory (pruning any stale local `<slug>-v*-release/` folders so `dist/games/` retains only the latest version), and creates/updates the GitHub Release `game-<slug>-v<ver>` uploading `<slug>-v<ver>.zip` and `SHA256SUMS.txt`:

```powershell
# Preview without calling GitHub:
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/publish_game.ps1 -Game target-pop -DryRun

# Publish release:
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/publish_game.ps1 -Game target-pop
```

Then commit and push `catalog/manifest.json` and `catalog/thumbnails/<slug>.png` to `main` so GitHub Actions deploys the updated static catalog to GitHub Pages.

### Automated GitHub Actions Workflows

- **CI (`.github/workflows/ci.yml`)**: Runs on push/PR to `main` — builds `SensorGames.sln`, runs `SensorHub.Tests` + all `SimTests`, runs `services/feedback-worker` (`npm ci`, `tsc --noEmit`, `npm test`), enforces zero loose textures, validates PowerShell AST & catalog JSON, and runs a privacy/secret leak scan.
- **Publish Game (`.github/workflows/publish-game.yml`)**: Triggered by pushing tag `game-<slug>-v<version>` or manual `workflow_dispatch` (`game_slug`). Exports, tests, publishes GitHub Release, and triggers Pages deployment.
- **Release Hub (`.github/workflows/release-hub.yml`)**: Triggered by pushing tag `hub-v<version>` or manual `workflow_dispatch`. Builds `SensorHub` `win-x64` ReadyToRun and publishes GitHub Release.
- **Deploy Catalog Pages (`.github/workflows/pages-manifest.yml`)**: Validates `catalog/manifest.json` and deploys `manifest.json`, `thumbnails/`, and a status `index.html` to GitHub Pages.

---

## 6. Deploying the Feedback Service

Sensor Wall Hub's **Send Feedback** modal relays bug reports and optional diagnostics through a $0/month Cloudflare Worker + D1 + Resend service (`services/feedback-worker/`) that assigns atomic Feedback IDs (`#1`, `#2`, ...) while keeping the recipient email strictly inside server-side Cloudflare Secrets (`FEEDBACK_TO_EMAIL`).

Deploy in one interactive command:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/deploy_feedback_worker.ps1
```

Then configure `SensorHub` with your deployed Worker URL via Hub Settings (`feedbackEndpointUrl`), `--feedback-url`, or the `SENSOR_HUB_FEEDBACK_URL` environment variable.

For manual steps, local testing, and the full API contract, see **[docs/feedback-deploy.md](./docs/feedback-deploy.md)**.

---

## Documentation

- [Architecture & Technical Specification](./docs/architecture.md)
- [Feedback Service 5-Minute Deployment Guide](./docs/feedback-deploy.md)
- [`bring-sensor-game` Authoring Skill](./.agents/skills/bring-sensor-game/SKILL.md)
