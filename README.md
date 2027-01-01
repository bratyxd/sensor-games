# Sensor Wall Games

Interactive-wall sensor games ecosystem powered by **Brought Engine** (TypeScript, Ritmo ECS, PixiJS v8 WebGPU-first, `brought/wall` TUIO 1.1 + RPLIDAR) and a single shared **Electron 45 `SensorHub` (`v0.3.0`)** shell hosting interactive wall games, **WallPulse** 4-step calibration, the native **`LidarBridge.exe`** RPLIDAR sidecar, and a privacy-first Cloudflare Worker feedback relay.

> **Legacy Bring Engine (.NET 10 / v0.2.0) Note:** The previous Bring Engine C# codebase is preserved at git tag `bring-legacy`, and [`catalog/manifest.json`](./catalog/manifest.json) remains untouched so legacy Bring `SensorHub v0.2.0` installations continue working uninterrupted. New Brought Engine clients consume [`catalog/manifest-brought.json`](./catalog/manifest-brought.json).

---

## Architecture Overview

| Component | Path | Tech Stack | Role |
|---|---|---|---|
| **Sensor Wall Hub** | [`hub/`](./hub/) | Electron 45 + `brought/electron` + `brought/wall` + Vite 8 | Shared kiosk/wall desktop shell, `brought://` multi-host protocol, TUIO 1.1 UDP receiver, RPLIDAR sidecar supervisor, offline-first library & crash recovery, permanent `ESC` staff overlay, Refresh Games & Send Feedback modals |
| **WallPulse** | [`apps/wall-pulse/`](./apps/wall-pulse/) | Brought Engine (`brought/wall`, PixiJS v8) | Interactive ripple test wall + `O`-key 4-step guided RPLIDAR calibration wizard (Top/Bottom/Left/Right mounts, 720-bin BG capture, 2-point align, live FineTune) + TUIO/LiDAR/Mouse visualizer |
| **Target Pop** | [`games/target-pop/`](./games/target-pop/) | Brought Engine (`brought/wall`, PixiJS v8) | Bundled default neon bullseye wall game (multi-ball 60 s rounds, Coral/Cyan/Gold targets, combos, Kids Mode) |
| **RPLIDAR Sidecar** | [`services/lidar-bridge/`](./services/lidar-bridge/) | Standalone .NET 10 AOT/self-contained `LidarBridge.exe` | Zero-GPU Slamtec RPLIDAR COM driver, 720-bin background mask, BFS blob clustering, 16-slot multi-ball debounce, 2-point solver, NDJSON stdin/stdout protocol |
| **Feedback Relay** | [`services/feedback-worker/`](./services/feedback-worker/) | Cloudflare Worker + D1 + Resend | Privacy-first bug report & redacted `hub.log` attachment relay (`POST /v1/feedback`) |

---

## Prerequisites

- **Node.js 22.19+** & **pnpm 10+** (`pnpm@12.x` recommended)
- **Windows 10/11 (`win-x64`)** for interactive-wall deployment, RPLIDAR COM ports, and Electron Windows packaging
- **.NET 10 SDK** (only needed if rebuilding `services/lidar-bridge/dist/LidarBridge.exe`)
- Local Brought Engine checkout at `D:\personal\engines\brought` (linked via `file:` in `package.json`)

---

## 1. Building & Running SensorHub

```powershell
cd hub
pnpm install
pnpm run typecheck
pnpm test
pnpm run build

# Fast offline startup check (prints JSON summary, exits 0 without opening a window)
pnpm run verify:startup

# Launch windowed in development
pnpm start -- --windowed

# Launch straight into WallPulse calibration mode (same flag used by WallPulse.lnk)
pnpm start -- --mode wallpulse

# Launch straight into a game
pnpm start -- --windowed --launch-game target-pop
```

### Packaging Standalone Windows Unpacked App (`hub/release/win-unpacked/SensorHub.exe`)

After building `apps/wall-pulse` (`dist-web/`) and `games/target-pop` (`dist-web/`), plus ensuring `services/lidar-bridge/dist/LidarBridge.exe` exists:

```powershell
cd hub
pnpm run package:win
```

`electron-builder` bundles `LidarBridge.exe`, `wall-pulse/dist-web`, and `bundled-games/target-pop` inside `resources/` so `SensorHub.exe` runs 100% offline on day one.

### SensorHub CLI Flags

| Flag | Description |
|---|---|
| `--mode hub\|wallpulse` | Start in Launcher (`hub`, default) or directly in WallPulse (`wallpulse`) |
| `--launch-game <slug>` | Jump straight into an installed or bundled game (e.g. `target-pop`) |
| `--windowed` | Launch as a `1280×720` resizable window instead of borderless fullscreen |
| `--data-dir <path>` | Override Hub data directory (default: `%LOCALAPPDATA%\SensorHub`) |
| `--catalog-url <url>` | Override catalog manifest URL (default: `https://bratyxd.github.io/sensor-games/manifest-brought.json`) |
| `--feedback-url <url>` | Override Feedback Worker URL (also supports `SENSOR_HUB_FEEDBACK_URL`) |
| `--tuio-port <port>` | Override TUIO 1.1 UDP port (default: `3333`) |
| `--no-tuio` | Disable the TUIO 1.1 UDP receiver |
| `--no-lidar` | Disable spawning the `LidarBridge.exe` sidecar |
| `--verify-startup` | Run fast offline startup & crash-recovery check, print JSON report, and exit `0` |
| `--smoke-frames <N>` / `--smoke-ms <ms>` / `--screenshot <path>` | Automated Electron GPU smoke verification & screenshot capture |

---

## 2. Sensors & Calibration

- **TUIO 1.1 (UDP `:3333`)**: Built directly into `SensorHub`'s Electron main process via `brought/electron` (`createTuioUdpReceiver`), toggleable with configurable port + optional local WebSocket relay (`:3334`) in the `ESC` Staff Settings drawer. Drives both the Hub Launcher and embedded games/WallPulse.
- **Slamtec RPLIDAR (`LidarBridge.exe`)**: Exclusively managed by `SensorHub` via NDJSON stdin/stdout and shared with WallPulse calibration at:
  ```text
  %LOCALAPPDATA%\InteractiveWall\lidar_calibration.json
  ```
- **Permanent Staff `ESC` Overlay**: Press `ESC` (or click the top-right `Menu (ESC)` pill) anytime to toggle cursor visibility, Mouse Test Click, Kids Mode, Sound/Volume, TUIO port, LiDAR port, Reload WallPulse Settings, 3×3 Debug Crosshairs & Live LiDAR Dots, Projector Display cycler, Borderless Fullscreen (`F11`), Launch WallPulse (`O`), Send Feedback, Return to Hub, or Quit.

---

## 3. Creating New Interactive-Wall Games

Use the repo-local **`brought-sensor-game`** skill at [`.agents/skills/brought-sensor-game/SKILL.md`](./.agents/skills/brought-sensor-game/SKILL.md):

```text
/brought-sensor-game <describe your interactive-wall game idea>
```

Games live under `games/<slug>/`, use `brought/wall` (`WallInput`) for unified TUIO + RPLIDAR + Mouse soft-ball play, and ship as compact static `dist-web/` bundles hosted via `brought://game-<slug>/index.html`.

---

## 4. Feedback Service

`SensorHub`'s **Send Feedback** modal posts non-PII bug reports, game diagnostics, and redacted session logs (`hub.log` <= 512 KB, total payload <= 768 KB) to `https://sensor-games-feedback.bratyxd.workers.dev/v1/feedback`. See [`docs/feedback-deploy.md`](./docs/feedback-deploy.md) for deployment details.
