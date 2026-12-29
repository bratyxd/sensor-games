# Sensor Game Template

Canonical starter template for Bring Engine v0.26.0 interactive-wall sensor games loaded in-process by `SensorHub` via `SensorGame.Sdk`.

## Layout

- `GameTemplate.csproj`: Plugin class library (`<OutputType>Library</OutputType>`) referencing `BringEngine` and `SensorGame.Sdk` with `<Private>false</Private>` and `<ExcludeAssets>runtime</ExcludeAssets>`.
- `game.json`: Valid `SensorGameManifest` (`schemaVersion: 1`).
- `src/Simulation/`: Pure deterministic `Fix32` + `DetRng` simulation (zero SDL, GPU, Audio, View, or serial-port imports).
- `src/View/`: `ISensorGamePlugin` entry, `.bpack` bundle registration, Game 2D camera (`DepthOrder 100`, `LayerMask 1u << 31`), `WallCalibration.WallToCanvas` projection, and explicit zero-leak audio/shader cleanup in `Shutdown`.
- `raw_assets/main/` + `pack.json`: Source PNGs compiled by `BringPacker` into `bundles/main.bpack` (zero loose textures under `assets/` or `bundles/`).
- `assets/tuning.json`: Shipped data-driven tuning parameters.
- `tests/SimTests/SimTests.csproj`: Compiles `src/Simulation/` alone; supports both `dotnet test` and `dotnet run`.
- `playtest/round.json`: Deterministic `wall_hit (u, v)`, `wait_ticks`, and `assert_metric` playtest script.
- `thumbnail.png`: 640x360 (16:9) Hub catalog card in-game screenshot kept at game root (outside `assets/` and `bundles/`).
