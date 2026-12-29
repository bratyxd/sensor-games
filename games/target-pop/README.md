# Target Pop!

High-contrast neon arcade bullseye game built for a `3.0m x 2.0m` interactive projection wall with Slamtec RPLIDAR + `8-10 cm` soft PU sponge balls.

## Gameplay & Interactive-Wall Ergonomics

- **Throw to Play**: Hit the glowing **THROW TO PLAY** wall target on the title screen to start a 60-second round (or toggle **KIDS MODE** right on the wall).
- **Target Types** (generous physical hitboxes `>= 22-26 cm`, spaced apart to respect LiDAR's `220 mm` debounce radius):
  - **Neon Coral Bullseye**: `100` base pts, steady.
  - **Electric Cyan Target**: `150` base pts, gently drifting.
  - **Golden Bonus Star**: `300` base pts + `+2` combo boost, shorter lifetime.
- **Combo Multiplier**: Chain hits to climb from `x1` -> `x2` -> `x3` -> `x4` -> `x5` (resets on miss or after 4 s idle).
- **Instant Impact Feedback**: Every ball impact renders immediate visual + synthesized WAV audio confirmation right at `(u, v)` — expanding neon splash rings, radial spark bursts, and floating static score popups on hit; subtle cool-blue ripples and soft thuds on miss.
- **Kindergarten Mode**: When Hub's `RuntimeFlags.KindergartenMode` or the wall **KIDS MODE** toggle is enabled, spawns stay strictly inside the lower 75% of the wall (`v ∈ [0.30, 0.88]`), hitboxes enlarge by `+25%`, and target lifetimes extend by `+35%`.
- **Zero-Operator Replay**: At round end, throw any ball at the lower-wall **PLAY AGAIN** button to start the next group immediately.

## Build & Verification

- Plugin build: `dotnet build games/target-pop/TargetPop.csproj -c Release`
- Simulation unit tests: `dotnet test games/target-pop/tests/SimTests/SimTests.csproj -c Release` (or `dotnet run`)
- Deterministic playtest script: `games/target-pop/playtest/round.json`
