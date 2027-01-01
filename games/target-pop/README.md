# Target Pop (Brought Engine)

High-contrast neon bullseye interactive wall arcade game built on **Brought Engine** (`brought`, `brought/wall`, `brought/render`, `brought/audio`) and Ritmo ECS.

## Features
- **100% wall-hittable flow**: `Title` (`THROW TO PLAY`, `KIDS MODE` toggle) -> `Playing` (60s round with 5-second countdown ticks) -> `RoundOver` (score/best/hits/accuracy/max-combo + `PLAY AGAIN`), with `Space`/`Enter` keyboard fallback.
- **Unified multi-ball wall input (`brought/wall`)**: Consumes all simultaneous `snapshot.pressed` impacts per 60 Hz tick from TUIO 1.1, RPLIDAR (via SensorHub `postMessage` or `?tuioWs=`), and pointer fallback (`mouseTestEnabled`).
- **3 Target Types** (3:2 physical aspect circular hitboxes, 0.92x forgiving visual rims across 16:9 / 3:2 / 4:3):
  - **Coral** (100 pts, static)
  - **Cyan** (150 pts, horizontal drift + wall bounce, slower in Kids Mode)
  - **Gold** (300 pts + `+2` combo)
- **Kindergarten Mode**: Lower-75% wall spawns (`v in [0.30, 0.88]`), `1.25x` hitbox radii, `1.35x` lifetimes, and slower cyan drift.
- **SensorHub Protocol**: `sensorhub:child-ready`, `sensorhub:host-state`, `sensorhub:command` (`get-diagnostics`, `reset`), `sensorhub:diagnostics`, and `sensorhub:hit-echo`.

## Scripts
```bash
pnpm install
pnpm run typecheck
pnpm run lint
pnpm test
pnpm run build
```
