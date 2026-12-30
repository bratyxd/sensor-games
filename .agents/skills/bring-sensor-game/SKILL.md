---
name: bring-sensor-game
description: Use when the user gives a game description or idea and wants a complete, playable, verified interactive-wall sensor game (RPLIDAR / soft-ball throw / wall touch) built from scratch with Bring Engine using the shared sensor-game template and added/exported to D:\personal\games\sensor-games\games\<slug>\ so SensorHub clients can fetch and play it ("make a sensor game", "wall game", "bring sensor game", /bring-sensor-game <description>), not when editing an existing game or working on Bring Engine or SensorHub itself.
---

# Make a Bring Engine Interactive-Wall Sensor Game from a Description

Input: a game description (the skill arguments or the user's message). Output: a complete,
deterministic Bring Engine **sensor-game plugin** created inside
`D:\personal\games\sensor-games\games\<slug>\` from the shared template
(`D:\personal\games\sensor-games\template\sensor-game-template\`), verified with `SimTests`
and `SensorHub` headless + windowed playtests, given a real `640x360` representative
in-game gameplay screenshot captured via `scripts/capture_thumbnail.ps1 -Game <slug>` and
visually verified via `read_file`, exported via `scripts/export_game.ps1 -Game <slug>` into
`<slug>-v<ver>.zip` + `catalog/manifest.json` + `catalog/thumbnails/<slug>.png`, and ready to
publish to `bratyxd/sensor-games` so remote `SensorHub` installations can fetch, verify, and
play it.

**Fixed local root (non-negotiable):** ALWAYS create, build, verify, and export every sensor
game inside `D:\personal\games\sensor-games\games\<slug>\` — **regardless of the current
working directory (`<cwd>`)**. NEVER scaffold a sensor game under `bring-games\`, `<cwd>`, or
a standalone `.exe` repo, and NEVER run `git init` inside `games/<slug>/` (the root git
repository is `D:\personal\games\sensor-games`).

**Never ask the user anything.** The description is the whole brief. What it says is
binding; fill every gap with an educated interactive-wall guess (soft-ball throw rules,
45–90 s classroom round pacing, generous target sizing, art style, audio, win/lose/restart
flow) and list the guesses in `games/<slug>/README.md` under `Assumptions`. A thin
description means a focused, crisp wall game — not a question.

**Security & Privacy (non-negotiable):** NEVER embed any personal email address, API key,
credential, token, or private user PII in any game file, manifest, comment, test, or
diagnostic string.

---

## NON-NEGOTIABLE CORE MANDATE: Soft-Ball-Throw-ONLY Wall Gameplay (For Children)

Every sensor game built with this skill runs on a **projected classroom / activity-center
interactive wall** where **children throw soft foam/PU balls at the wall (or touch/slap it)**.
This physical reality is the **non-negotiable foundation** of every design, input, UI, and
engineering decision:

1. **ONLY Discrete Wall-Impact / Touch Inputs (`WallHitInput (u, v)`):**
   - Throwing soft balls at the projected wall (producing discrete point impacts `(u, v)`)
     **IS** the core gameplay mechanic — never an afterthought or thin wrapper around a
     desktop/console control scheme.
2. **ZERO Keyboard / Gamepad / Mouse-Hover / Click-and-Drag / Hold-to-Charge Gameplay:**
   - **Every single player interaction** — starting the game, choosing modes or difficulty,
     toggling Kindergarten mode, playing every mechanic, triggering power-ups, and hitting
     **"Play Again"** — MUST be **100% playable purely by throwing soft balls at large
     on-wall targets**.
   - **NEVER** assume hover states, continuous cursor tracking, click-and-drag gestures,
     swipe trails, double-taps, hold-to-charge actions, right-click, or keyboard/controller
     inputs for players.
   - Keyboard and mouse belong **strictly to adult staff** via `SensorHub`'s `ESC` overlay or
     dev **Mouse Test** mode (which itself maps clicks to discrete `WallHitInput (u, v)`).
3. **Designed Specifically for Children Throwing Soft Balls:**
   - **Ball Flight Time & Child Throw Accuracy:** Account for **`~0.2–0.5 s`** ball flight
     time and real child throw accuracy. Targets MUST be **big, bold, generously sized
     (`>= 18–26 cm` physical diameter)**, forgiving on speed and timing, high-contrast
     against projected walls, and unmistakable from **`2–3 meters`** away.
   - **Multi-Child Simultaneous Throws (`1–4+` Kids):** Multiple children regularly throw at
     the same wall together. **ALWAYS** process **EVERY** `WallHitInput` in `input.Hits`
     every tick (**NEVER `break` after the first hit**), design mechanics that thrive with
     **1–4+ kids throwing simultaneously**, and avoid single-cursor or single-avatar
     bottlenecks where kids collide over one pointer.
   - **Immediate Impact-Point Gratification:** **EVERY** throw impact `(u, v)` MUST trigger
     immediate visual + audio response right at the impact spot `(canvasX, canvasY)` — a
     juicy burst/pop/physics impulse on hit, AND a friendly ripple/spark + soft thud on miss
     so children immediately feel the wall reacting to every ball!
   - **Child-Height Reach & Kindergarten Ergonomics:** Keep core interactive targets and
     Start / Mode / Replay buttons easily reachable (**`v ∈ [0.25, 0.92]`** in
     `KindergartenMode`), never hiding mandatory targets near the top edge where small
     children cannot throw high enough to hit them.
   - **Visual-First, Zero Reading Walls, Joyful Arcade Pacing:** Young children may not read
     text — communicate rules through unmistakable visual cues, bold icons, expressive
     animated targets, and forgiving, joyful arcade loops instead of punishing fail states
     or text tutorials.
4. **Ball-Throw-Native Genre Fit (BUILD vs. FORBID):**
   - **BUILD ball-throw-native mechanics:** popping, splashing, feeding, defending, sorting,
     painting, catching, knocking, rhythm-impact targets, physics bowling, piñata smashing,
     breakout / brick-bash, whack-a-mole, monster-feed, color-splash, castle-toppling, and
     cooperative or split-wall target relays.
   - **EXPLICITLY FORBID** shoehorning **twin-stick shooters**, **platformers requiring
     directional d-pads**, **drag-and-drop mouse puzzles**, hover-tooltip strategy UIs, or
     hold-to-charge mechanics onto the wall! If a prompt names a traditional genre or theme,
     translate its fantasy into a pure discrete-throw wall mechanic (e.g., throw balls to
     smash obstacles, launch bounce pads, or bonk enemies ahead of an auto-running hero).

---

## Core Differences from `bring-game`

Every standard Bring Engine rule from `bring-game` still applies (Zero-OOP data-oriented
internals, Desktop CoreCLR `.NET 10`, zero-GC hot loops, native arenas, 3-folder
`raw_assets/` / `assets/` / `bundles/` layout, BC1/BC3 `.bpack` compression with zero loose
textures, authoring-first `.blevel.json`/`.ui.json`/`.look.json`/`.vfx.json`, `SimTests`,
smooth restrained Juice, static `TextAnimFlags.None` text). **Eight rules specifically differ
for interactive-wall sensor games:**

1. **Repo & Layout (`games/<slug>/`, not a standalone `.exe`):** Games live under
   `D:\personal\games\sensor-games\games\<slug>\` (copied from
   `D:\personal\games\sensor-games\template\sensor-game-template\`) and register in the root
   solution `D:\personal\games\sensor-games\SensorGames.sln`. They ship as lightweight plugin
   bundles (`dist/games/<slug>-v<ver>.zip`) fetched by `SensorHub`, NOT ~107 MB standalone `.exe`s.
2. **Plugin Contract (`SensorGame.Sdk` + `ISensorGamePlugin`):** Each game compiles as a
   CoreCLR class library (`games/<slug>/<GameName>.csproj`, `<OutputType>Library</OutputType>`,
   `~30–500 KB` `<GameName>.dll`) referencing `BringEngine` and `SensorGame.Sdk` with
   `<Private>false</Private>` and `<ExcludeAssets>runtime</ExcludeAssets>` so `SensorHub`
   loads and unloads it in-process inside a collectible `AssemblyLoadContext` (with
   Windows-safe shadow copy). Metadata lives in `game.json` (`SensorGameManifest`).
3. **Shared WallPulse Calibration & `WallHitInput` (Zero COM Ports in Games):** `SensorHub`
   exclusively owns the Slamtec RPLIDAR serial port (`COM*`), WallPulse detector, and
   `%LOCALAPPDATA%\InteractiveWall\lidar_calibration.json`. Games **NEVER** open COM ports
   directly; they consume unified zero-GC `WallHitInput { U, V, Source, TickOrTimestamp }`
   in normalized `[0, 1] x [0, 1]` wall space mapped to Bring Engine 720p ortho canvas
   coordinates (`canvasX = u * (720f * aspect)`, `canvasY = (1f - v) * 720f`).
4. **Wall-Hit / Soft-Ball-Throw-ONLY Child Ergonomics:** Designed for children throwing
   `8–10 cm` soft PU sponge balls from `1.8–2.5 m` at a `3.0m x 2.0m` projected wall
   (`~60 cm` above floor with a ball-return ramp): **ONLY** discrete `WallHitInput (u, v)`
   player interactions (ZERO keyboard/gamepad/mouse-hover/click-and-drag/double-tap/
   hold-to-charge gameplay), ball-throw-native genres only, big bold targets
   (**`>= 18–26 cm` physical diameter**) forgiving of `~0.2–0.5 s` ball flight time,
   multi-child `1–4+` simultaneous throws (process EVERY hit in `input.Hits`), immediate
   visual/audio gratification at `(canvasX, canvasY)` on both hits and misses, child-height
   reach (`v ∈ [0.25, 0.92]` in `KindergartenMode`), visual-first zero-reading-wall rules,
   and no visible OS cursor.
5. **Common Overlay & Settings Integration (`SensorHub`):** `SensorHub` renders a permanent
   common overlay on `DepthOrder = 110, LayerMask = 1u << 29` (ESC menu, Settings, Display
   Picker, WallPulse Calibration, Send Feedback, Back to Hub). Games MUST pause/ignore wall
   hits when `RuntimeFlags.IsOverlayOpen` (`OverlayOpen != 0`) is true, honor
   `IsSoundEnabled` (plus `IsKindergartenMode`/`IsReducedMotion` — do NOT multiply
   `PlayOneShot` volume by `MasterVolume`, since `SensorHub` already applies
   `AudioSystem.SetMasterVolume`/`SetMasterMuted` on the shared master bus), never render
   on layers `1u << 29` or `1u << 30`, and **never** duplicate cursor, display, calibration,
   or Feedback UI inside the game.
6. **Mandatory Debug & "Bug It Later" Hooks:** Every game MUST ship pure deterministic
   `src/Simulation/` + `tests/SimTests/SimTests.csproj`, zero-reflection `TryGetMetric`,
   zero-GC `WriteDiagnostics(Span<char>)` + clean high-signal `LogSystem` lifecycle/error
   logging (`SensorHub` attaches `WriteDiagnostics()` **plus the full current-session
   `engine.log` up to 512 KB** as a downloadable file attachment on Send Feedback emails!),
   `playtest/round.json` with deterministic `wall_hit (u, v)` steps verified via
   `SensorHub --headless --playtest-game games/<slug>` + windowed playtest, and explicit
   cleanup of game-owned `AudioSystem` clips/voices and custom `ShaderHandle`s in
   `Shutdown(in SensorGameHostContext)` so repeated Hub <-> Game switching leaks **0 native
   bytes**.
7. **Bring Engine Packing & Quality Gates Retained in Full:** Canonical 3-folder layout
   (`raw_assets/<bundle>/` -> `BringPacker` -> `bundles/<bundle>.bpack`), zero loose
   `.png`/`.jpg`/`.bmp`/`.tga` textures in exported packages, 0 GC hot loop,
   `NativeMemoryTracker.LiveBytes == 0`, art/silhouette/audio polish, and multimodal visual
   inspection of real screenshots.
8. **Hub Export, Representative In-Game Thumbnail & Catalog Publishing:** Register in
   `SensorGames.sln`, capture a real `640x360` (16:9) peak-action in-game gameplay screenshot
   via `scripts/capture_thumbnail.ps1 -Game <slug>` and visually inspect
   `games/<slug>/thumbnail.png` via `read_file` (NEVER a placeholder banner, drawn card, or
   empty title screen), run `scripts/export_game.ps1 -Game <slug>` (verifies zero loose
   textures, emits `<slug>-v<ver>.zip` + SHA-256, updates `catalog/manifest.json` +
   `catalog/thumbnails/<slug>.png`), verify inside `SensorHub` (headless + windowed +
   interactive switch test), and publish via `scripts/publish_game.ps1 -Game <slug>` (or
   PR/push to `bratyxd/sensor-games`).

---

## Workflow

Two roles. **Planning agent (`Neon xhigh`) plans and checks; implementer agent (`Neon high`)
implements.** You (running on **Neon xhigh**) do steps 1–6 and 8 yourself. Step 7 (the game,
its assets, its `SimTests` and `playtest/round.json`) goes to a **Neon high** subagent that
works from `games/<slug>/PLAN.md`. Do not write gameplay code yourself, and do not hand over
without a complete `PLAN.md`.

Commit inside `D:\personal\games\sensor-games` after every step that leaves the workspace
building and passing checks (scoped commits like `feat(<slug>): ...`, `assets(<slug>): ...`,
`playtest(<slug>): ...`). Never `git init` inside `games/<slug>/`.

1. **Read the brief twice.** List every concrete requirement (theme, ball-throw-native core
   mechanic — never a twin-stick shooter, d-pad platformer, or drag-and-drop puzzle —
   100% discrete `WallHitInput (u, v)` flow across start/modes/play/replay, multi-child
   `1–4+` simultaneous throw support, `>= 18–26 cm` targets with `~0.2–0.5 s` ball
   flight-time forgiveness, visual-first zero-reading-wall cues, child-height reach
   `v ∈ [0.25, 0.92]` in `KindergartenMode`, game modes such as Co-op / 1v1 / 2v2 / Relay /
   Kindergarten, round duration, counts, named references). That checklist is the acceptance
   gate in step 8.
2. **References.** For every game, sport, show, artist, style, or link the description names,
   search the web and read or inspect it before designing: what the mechanic is, how it feels
   when adapted to throwing soft balls at a 3m wall, and what it looks like. Record URLs and
   takeaways under `References` in `games/<slug>/README.md`. Keep the game's name, characters,
   art, audio, and layouts original.
3. **Sync SDK & inspect contracts.** Inside `D:\personal\games\sensor-games`:
   - Run `powershell -NoProfile -File scripts/get_sdk.ps1` to ensure Bring Engine SDK
     (`v0.26.0` or latest tag configured by the repo) is cached under `~/.bring/sdk/<tag>/`
     and `.bring-sdk.props` is live.
   - Read `sdk/SensorGame.Sdk/` contract source files (`ISensorGamePlugin.cs`,
     `SensorGameManifest.cs`, `SensorGameHostContext.cs`, `WallCalibration.cs`,
     `WallHitTypes.cs`, `DiagnosticsFormatter.cs`, `PlaytestScript.cs`) AND inspect
     `template/sensor-game-template/`, `scripts/capture_thumbnail.ps1`, and
     `scripts/export_game.ps1` so every symbol, field, and CLI flag in `PLAN.md` is verified
     against the real workspace, not remembered.
4. **Scaffold from the shared template.** Pick a short kebab-case `<slug>` and `PascalCase`
   `<GameName>`:
   - Copy `D:\personal\games\sensor-games\template\sensor-game-template\` into
     `D:\personal\games\sensor-games\games\<slug>\`.
   - Rename `GameTemplate.csproj` -> `<GameName>.csproj` at the game root (and optionally add
     `<GameName>.bproj` pointing `startup_scene` to `assets/scenes/<main>.blevel.json` with
     `engine_version` matching SDK `0.26.0`+ when using `BringEditor`; omit deprecated
     `assets_dir`/`raw_assets_dir` fields). Update `<AssemblyName>`, `<RootNamespace>`, and
     C# namespaces from `GameTemplate` to `<GameName>`.
   - Update `games/<slug>/game.json` (`id`: `<slug>`, `name`, `version`: `"0.1.0"`,
     `description`, `entryType`: `"<GameName>.View.<GameName>Plugin"`, `minHubVersion`:
     `"0.1.0"`, `author`, `tags`, `thumbnail`: `"thumbnail.png"`).
   - Register both `games/<slug>/<GameName>.csproj` and
     `games/<slug>/tests/SimTests/SimTests.csproj` in
     `D:\personal\games\sensor-games\SensorGames.sln` (`dotnet sln SensorGames.sln add ...`).
5. **Skeleton builds and passes headless smoke test.**
   - Run `dotnet build games/<slug>/<GameName>.csproj -c Release` and
     `dotnet test games/<slug>/tests/SimTests/SimTests.csproj -c Release` (zero warnings, zero
     errors).
   - Pack `raw_assets/main/` -> `bundles/main.bpack` via `BringPacker` and confirm
     `dotnet run --project hub/SensorHub/SensorHub.csproj -c Release -- --headless --playtest-game games/<slug>`
     loads the plugin, ticks cleanly, and shuts down with 0 native leaks.
   - Write `games/<slug>/README.md` (concept, wall-play rules, player modes/age suitability,
     tuning knobs, Assumptions, References). Commit scaffold.
6. **Plan.** Write `games/<slug>/PLAN.md` (see *The plan* below). Commit `PLAN.md`.
7. **Implement: hand `PLAN.md` to the `Neon high` implementer** (see *The implementer*). It
   builds the game feature by feature, creates/packs assets with `CREDITS.md`, authors
   `playtest/round.json` (including a peak-action `{ "cmd": "screenshot", "path": "thumbnail" }`
   cue), captures & visually inspects `games/<slug>/thumbnail.png` via
   `scripts/capture_thumbnail.ps1 -Game <slug>` + `read_file`, verifies `SimTests` +
   `SensorHub` playtests, and commits each working feature cleanly.
8. **Final gate, export & publish — run by you, not read from the implementer's report.**
   Verify every gate yourself inside `D:\personal\games\sensor-games`:
   - Every item from step 1 is implemented (or explicitly documented in `README.md` with the
     reason).
   - **Wall-Throw-Only & Child-Ergonomics Acceptance Gate:**
     - 100% of player flows (Title/Start -> Mode/Difficulty Select -> Core Gameplay &
       Power-ups -> Round End -> Play Again) operate strictly via discrete `WallHitInput
       (u, v)` ball throws with **ZERO** keyboard/gamepad/mouse-hover/click-and-drag/
       double-tap/hold-to-charge requirements (and no twin-stick/d-pad-platformer/
       drag-and-drop shoehorning).
     - `StepFixed` processes **EVERY** `WallHitInput` in `input.Hits` every tick (never
       `break`ing after the first hit) and thrives with 1–4+ children throwing simultaneously
       (no single-cursor/single-avatar bottleneck).
     - Targets are big, bold, and forgiving of `~0.2–0.5 s` ball flight time
       (`>= 18–26 cm` physical diameter), visually self-explanatory (zero reading walls),
       and mandatory targets/buttons stay inside child-height reach (`v ∈ [0.25, 0.92]` in
       `KindergartenMode`).
     - Every throw `(u, v)` — **both hits AND misses** — produces immediate visual + audio
       feedback right at `(canvasX, canvasY)`.
   - `dotnet build games/<slug>/<GameName>.csproj -c Release` and
     `dotnet test games/<slug>/tests/SimTests/SimTests.csproj -c Release` pass with **0
     warnings** (rules, `ComputeStateHash` determinism, 0 GC bytes, 0 native leaks, overlay
     pause behavior), and nothing under `games/<slug>/src/Simulation/` mentions `SDL3`,
     `BringEngine.Rendering`, `.View`, or `System.IO.Ports`.
   - `games/<slug>/<GameName>.csproj` sets `<Private>false</Private>` and
     `<ExcludeAssets>runtime</ExcludeAssets>` on `BringEngine` and `SensorGame.Sdk`, and
     nothing in the plugin opens a COM port or duplicates Hub settings/calibration/feedback UI.
   - Pack all bundles via `BringPacker` (`raw_assets/<bundle>` -> `bundles/<bundle>.bpack`,
     typically `raw_assets/main` -> `bundles/main.bpack`).
   - **Representative In-Game Gameplay Screenshot (`games/<slug>/thumbnail.png`) — Mandatory
     Before Export:**
     - `SensorHub` displays each game's `thumbnail.png` as a prominent **16:9 preview image**
       inside its Hub game card so players and staff can tell every game apart at a glance.
     - **Strict Rule:** `games/<slug>/thumbnail.png` MUST be a **real, distinctive,
       active-gameplay in-game screenshot (`640x360`, 16:9 PNG)** captured directly from the
       running game — **NEVER** a static placeholder banner, synthetic drawn card, or empty
       title screen!
     - Confirm `games/<slug>/playtest/round.json` includes a
       `{ "cmd": "screenshot", "path": "thumbnail" }` step at the single most visually
       distinctive peak-action moment (rich active entities/targets on screen, vivid arena
       backdrop, mid-action soft-ball hit splash/effect, readable HUD — NOT the blank startup
       frame, empty title screen, or game-over screen).
     - Run `powershell -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game <slug>`
       (builds the game, launches `SensorHub --hidden --playtest-game games/<slug>
       --capture-thumbnail games/<slug>/thumbnail.png` with Hub chrome hidden, executes
       `playtest/round.json` to the screenshot cue, and saves a crisp `640x360` 16:9 PNG
       directly to `games/<slug>/thumbnail.png`).
     - **Visually inspect `games/<slug>/thumbnail.png` via `read_file`** yourself to confirm
       it is bright, crisp, unmistakable, and free of overlap, clipping, or Hub chrome before
       running `scripts/export_game.ps1 -Game <slug>`.
   - Run `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/export_game.ps1 -Game <slug>` and confirm:
     - `BringPacker --verify-no-loose-textures` passes with exit code 0 (ZERO loose
       `.png`/`.jpg`/`.jpeg`/`.bmp`/`.tga` textures inside `assets/`, `bundles/`, or the
       exported zip).
     - `dist/games/<slug>-v<ver>.zip` and `dist/games/<slug>-v<ver>.sha256` exist, containing
       ONLY `game.json`, `<GameName>.dll`, `assets/**`, and `bundles/**/*.bpack` (NO
       `BringEngine.dll`, `SensorGame.Sdk.dll`, `SDL3*.dll`, or loose images).
     - SHA-256 and size are written to `catalog/manifest.json`, and
       `catalog/thumbnails/<slug>.png` is copied directly from the verified `640x360`
       active-gameplay screenshot `games/<slug>/thumbnail.png` for GitHub Pages and
       `SensorHub` refresh.
   - Run `SensorHub --headless --playtest-game games/<slug>` (and also verify an extracted
     copy of `dist/games/<slug>-v<ver>.zip` passes `--headless --playtest-game <extracted-dir>`):
     passes all `sim:*` assertions, logs `Native leaks: 0 bytes (0 blocks)`, no `LinearArena
     overflow`.
   - Run windowed `SensorHub --playtest-game games/<slug>` (or `--launch-game games/<slug>
     --windowed --frames N --screenshot <png>`) and **open every generated screenshot**:
     - Check `DRAWS` / `SETPASS` match `PLAN.md`'s rendering budget.
     - Inspect screenshot pairs two frames apart across a ball hit and a round/target
       destruction event: crisp immediate impact feedback at `(canvasX, canvasY)`, smooth
       restrained motion (`OutCubic`/`InOutSine`), static `TextAnimFlags.None` text, strong
       classroom-projector contrast, no HUD overlap with the Hub `Menu (ESC)` button
       (`TopRight`) or `ProfilerOverlay` (`TopLeft`, `480 x 236`).
     - Confirm `WriteDiagnostics` output includes game id/version, seed, tick, mode/phase,
       score, entity counts, and recent hits with zero PII, and confirm clean `LogSystem`
       lifecycle/error logging (which `SensorHub` attaches alongside `WriteDiagnostics()` as
       the full current-session `engine.log`, up to 512 KB, on Send Feedback emails).
   - Confirm Hub <-> Game <-> Hub plugin switching (or repeated playtest unload/reload) leaks
     **0 native bytes** (`Shutdown` explicitly unloads all game audio clips/voices & custom
     shaders).
   - Confirm `git status` is clean, commits are focused, no file under `$sdk` was edited, and
     no personal email/secret exists anywhere in `games/<slug>/`.
   - If publishing to `bratyxd/sensor-games`, run
     `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/publish_game.ps1 -Game <slug> -DryRun`
     first, then without `-DryRun` (or push/open PR per repo workflow).
   - Anything that fails goes back to the same implementer as a short fix list; then re-run
     the Final Gate. Report: game slug/version, exported zip & SHA-256, wall play summary,
     assumptions, measured `DRAWS`/`SETPASS`, and anything not verified.

---

## The Plan (`games/<slug>/PLAN.md`)

`PLAN.md` is everything the implementer knows about the game: it has not seen the brief, the
references, or this conversation. Write it ONLY after grepping `$sdk/src/BringEngine`,
`$sdk/docs/agents/`, and `D:\personal\games\sensor-games\sdk\SensorGame.Sdk\`. Its 8 parts,
in order:

1. **Brief.** The description word for word, plus the step 1 acceptance checklist.
2. **Interactive-Wall Design.** The game in a paragraph; **ball-throw-native mechanic**
   justification (popping/splashing/feeding/defending/sorting/painting/catching/knocking/
   rhythm-impact/bowling/piñata/breakout/whack-a-mole/monster-feed/color-splash — NEVER a
   twin-stick shooter, d-pad platformer, or drag-and-drop puzzle); ball-throw feel ("what
   does hitting the wall feel like on hit AND on miss?"); 100% discrete `WallHitInput (u, v)`
   player interaction map (Start, Mode/Difficulty Select, Power-ups, Play Again — ZERO
   keyboard/gamepad/hover/drag/double-tap/hold-to-charge); multi-child simultaneous-throw
   plan (`1–4+` kids throwing together, no single-cursor bottleneck); player modes (Co-op /
   1v1 / 2v2 / 3v3 / Relay) & joyful arcade round timer (45–90 s); physical hitbox sizes in
   cm & normalized wall units (**`>= 18–26 cm` diameter**, forgiving of `~0.2–0.5 s` ball
   flight time); child-height reach & `KindergartenMode` plan (**`v ∈ [0.25, 0.92]`**, no
   top-edge-only mandatory targets); visual-first zero-reading-wall communication plan;
   screens/phases (Title/Mode Select -> Active Round -> Round Summary + huge Play Again wall
   target); win/lose/restart rules; `input.RuntimeFlags.IsOverlayOpen` pause handling;
   reference takeaways; and assumptions.
3. **Data & Authoring.**
   - `game.json` (`SensorGameManifest` values) and optional `<GameName>.bproj`
     (`startup_scene`, when opening scenes in `BringEditor`).
   - Source assets under `raw_assets/<bundle>/` (sprites, `.rig2d.json`, `.glb`, `.ttf`,
     `pack.json` with 9-slice borders & explicit `"atlas": false` overrides) -> compiled
     `bundles/<bundle>.bpack` with canonical packed asset keys (`<bundle-rel-no-ext>`).
   - **Representative In-Game Gameplay Thumbnail (`games/<slug>/thumbnail.png`):** MUST be a
     **real, distinctive, active-gameplay `640x360` (16:9) in-game screenshot** captured from
     the running game via `scripts/capture_thumbnail.ps1 -Game <slug>` using a peak-action
     `{ "cmd": "screenshot", "path": "thumbnail" }` step in `playtest/round.json` and visually
     verified via `read_file` — **NEVER** a static placeholder banner, synthetic drawn card, or
     empty title screen! Stored at game root matching `game.json`'s `"thumbnail": "thumbnail.png"`
     (kept OUTSIDE gameplay `assets/` so `scripts/export_game.ps1` copies it to
     `catalog/thumbnails/<slug>.png` for GitHub Pages and `SensorHub` game-card display, and
     never packs loose images inside the game zip!).
   - Every editor-openable authoring file under `assets/`:
     - `assets/scenes/*.blevel.json` (static stage, props, lights, cameras, colliders,
       `LevelMarkerData` markers; same/similar `"objects"` grouped under shared
       `"kind": "Empty"` identity-transform parents via 0-based `"parentIndex"`),
     - `assets/ui/*.ui.json` (HUD frame, mode select, round summary — never duplicating Hub
       settings/calibration/feedback),
     - `assets/looks/*.look.json` (high-contrast projector-friendly lighting & Post-FX),
     - `assets/vfx/*.vfx.json` (ball-impact ripple/burst & target reaction presets),
     - `assets/shaders/*.hlsl` (only if needed; prefer built-in shaders to minimize teardown
       surface),
     - `assets/audio/*.wav` / `*.ogg` (punchy hit/miss/score/round SFX & optional music),
     - `assets/tuning.json` (every gameplay balance, hitbox size, timer, and juice value).
4. **Code & Plugin Contract.**
   - Plugin entry `<GameName>Plugin : ISensorGamePlugin` (thin cold-path facade holding
     unmanaged `GameSimState*`, `GameViewState*`, and `GameAllocators*` allocated in the
     per-game arena; delegates to `static unsafe` systems; explicit `Shutdown` cleanup of
     every `AudioClipHandle`/`AudioVoiceHandle`/`AudioStreamHandle` and custom `ShaderHandle`).
   - `src/Simulation/` (pure unmanaged structs + `static unsafe` `GameSimSystems`, `Fix32`/
     `FixVec2`/`FixVec3`/`DetMath`/`DetRng`, SoA arrays): `GameSimState`, `TuningConfig`,
     `SimEventKind`, `SimEvent`, recent-hit ring buffer (`WallHitBuffer` or fixed array),
     `StepFixed` consuming `input.Hits` (`ReadOnlySpan<WallHitInput>`, iterating **EVERY**
     hit in the tick — NEVER `break`ing after the first hit, ZERO required keyboard/gamepad/
     hover/drag player inputs — while respecting `input.RuntimeFlags.IsOverlayOpen` and
     `IsKindergartenMode`),
     `ComputeStateHash`, `TryGetMetric`, `WriteDiagnostics`, and every unit test in
     `tests/SimTests/SimTests.csproj`.
   - `src/View/`: `GameAssets` bundles (`bundles/main.bpack` + optional scene bundles),
     `GameViewState` handle pools, `GameViewSystems` (`OnLoad`, `OnUnload`, `OnViewSync`,
     `ExtractRender`), camera layer setup (Game HUD strictly `DepthOrder = 100, LayerMask =
     1u << 31`, leaving Hub overlay `DepthOrder = 110, LayerMask = 1u << 29` and
     `ProfilerOverlay` `DepthOrder = 1000, LayerMask = 1u << 30` completely untouched), and
     `WallCalibration.WallToCanvas` mapping.
   - Memory arenas & rendering budget (`DRAWS` and `SETPASS` targets, shared materials/atlas,
     SoA tables with capacities & arenas, any `JobSystem` background work + cancellation).
   - Exact Bring Engine & `SensorGame.Sdk` types/methods grepped from `$sdk` and
     `sdk/SensorGame.Sdk/`.
5. **Assets.** Required 2D HD art (`bring-2d-art` preset or custom Art Bible), rigged 2D
   characters (`text-to-2d-rig`), 3D `.glb` models, SFX/music, `.ttf` font, and CC0 sources.
6. **Juice.** A table mapping every `SimEventKind` (including **WallHitMiss**, **TargetHit**,
   **TargetDestroy**, **Combo/Bonus**, **HazardHit**, **ModeSelected**, **RoundStart**,
   **CountdownTick**, **RoundEnd/Win**) to smooth, immediate, event-proportional feedback
   across fitting channels (impact-point ripple/flash, `OutCubic`/`InOutSine` recoil/scale
   tween, modest `8–16` particles, infrequent light trauma `0.15f–0.25f` only on major
   impacts, `AudioSystem` pitch-varied SFX respecting `IsSoundEnabled` (passing clean base
   SFX gain; `SensorHub` already applies `MasterVolume` on the master bus), static
   `TextAnimFlags.None` floating score popups) + its `assets/tuning.json` row.
7. **Features, in build order.** One concrete line per feature (naming SoA fields, systems,
   tuning keys, `SimTests` check, and `SensorHub --playtest-game` metric/screenshot check).
   Each line = one clean commit.
8. **Play-test (`playtest/round.json`).** Step-by-step deterministic wall-hit script using
   **ONLY** discrete `wall_hit (u, v)` steps for player interactions (proving zero keyboard/
   gamepad/hover/drag reliance!) covering: start screen -> throw at mode button -> hit active
   target(s) including simultaneous multi-hit ticks -> **mandatory peak-action
   `{ "cmd": "screenshot", "path": "thumbnail" }` cue** (rich active entities/targets on screen,
   vivid arena backdrop, mid-action soft-ball hit splash/effect, readable HUD — NOT the blank
   startup frame, empty title screen, or game-over screen) for `scripts/capture_thumbnail.ps1`
   -> miss feedback check -> screenshot pairs 2 frames apart across hit & major event ->
   verify `input.RuntimeFlags.IsOverlayOpen` pause (in `SimTests`) -> finish round -> restart
   round via Play Again wall target, with exact `sim:*` and `engine:*` assertions.

---

## The Implementer

One subagent for the whole plan, running on **Neon high** (planner/reviewer runs on **Neon
xhigh**), invoked with `subagent_type: "general-purpose"`, `model: "neon-high"` (or the Neon
high option in your harness):

```
Implement the interactive-wall sensor game planned in D:\personal\games\sensor-games\games\<slug>\PLAN.md.
- Repo root: D:\personal\games\sensor-games. Work ONLY inside games\<slug>\ (do NOT edit sdk/, hub/, services/, template/, or other games/).
- Engine SDK: <$sdk>. Read AGENTS.md, src/ShowcaseGame/AGENT_README.md, and relevant docs/agents/*.md first.
- Sensor SDK: D:\personal\games\sensor-games\sdk\SensorGame.Sdk\. Read ISensorGamePlugin.cs, SensorGameHostContext.cs, SensorGameManifest.cs, WallCalibration.cs, WallHitTypes.cs, DiagnosticsFormatter.cs, and PlaytestScript.cs first. Grep real types/fields before writing code.
- Rules: read <absolute path of this SKILL.md> in full. All sections are binding, along with $sdk/AGENTS.md wherever this skill is silent.
- Build every feature in PLAN.md in order, committing inside D:\personal\games\sensor-games with specific `git add` paths after each working feature (never `git init` inside games/<slug>/). Verify `dotnet build`, `dotnet test games/<slug>/tests/SimTests/SimTests.csproj`, `BringPacker`, and `SensorHub --headless --playtest-game games/<slug>` at each feature; then add assets + CREDITS.md, full playtest/round.json (with a peak-action `{ "cmd": "screenshot", "path": "thumbnail" }` step), capture a real `640x360` (16:9) active-gameplay screenshot into `games/<slug>/thumbnail.png` via `powershell -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game <slug>` (NEVER a placeholder banner, synthetic drawn card, or empty title screen), and visually inspect `games/<slug>/thumbnail.png` via `read_file`.
- Core product mandate (NON-NEGOTIABLE): 100% soft-ball-throw-ONLY gameplay via discrete `WallHitInput (u, v)` for children! Process EVERY hit in `input.Hits` every tick (never `break` on first hit), support 1–4+ simultaneous kids, use big bold `>= 18–26 cm` targets forgiving of `~0.2–0.5 s` ball flight time, immediate impact-point visual+audio feedback on BOTH hits and misses, child-height reach (`v ∈ [0.25, 0.92]` in `KindergartenMode`), visual-first zero-reading-wall UX, and ZERO keyboard/gamepad/mouse-hover/drag/double-tap/hold-to-charge player controls.
- Never embed any personal email address or secret anywhere. Never open COM ports or duplicate Hub overlay/calibration/settings/feedback UI.
- Ask nothing. Where PLAN.md is wrong or silent, decide and log the decision under "Deviations" at the end of PLAN.md.
- Final message: features done, deviations, measured DRAWS/SETPASS, and anything not verified.
```

If it stops early, resume the same implementer agent. Do not spawn a duplicate implementer and
do not write gameplay code yourself.

---

## Plugin Contract (`SensorGame.Sdk`) & `SensorHub` Host Lifecycle

Always grep `D:\personal\games\sensor-games\sdk\SensorGame.Sdk\` for exact method signatures
and field names before writing code.

### 1. Project Reference Rules (`games/<slug>/<GameName>.csproj`)

- `<OutputType>Library</OutputType>` and `<CopyLocalLockFileAssemblies>false</CopyLocalLockFileAssemblies>`
  (CoreCLR `.NET 10`, inherits root `Directory.Build.props` with `AllowUnsafeBlocks=true`,
  `TreatWarningsAsErrors=true`, `Nullable=enable`, `Deterministic=true`, `ImplicitUsings=disable`).
- Reference `BringEngine` (`$(BringSdkDir)\src\BringEngine\BringEngine.csproj`) and
  `..\..\sdk\SensorGame.Sdk\SensorGame.Sdk.csproj` with **`<Private>false</Private>`** AND
  **`<ExcludeAssets>runtime</ExcludeAssets>`** so the plugin output contains ONLY
  `<GameName>.dll` (+ `game.json`, `assets/`, `bundles/*.bpack`), never duplicate copies of
  `BringEngine.dll`, `SDL3-CS.dll`, or `SensorGame.Sdk.dll`.
- **Zero-OOP Boundary Rule:** `ISensorGamePlugin` (typically `src/View/<GameName>Plugin.cs`,
  `entryType: "<GameName>.View.<GameName>Plugin"`) is the **only** interface/class boundary,
  used exclusively by `SensorHub`'s collectible `AssemblyLoadContext` to locate and drive the
  plugin. Inside `src/Simulation/` and `src/View/`, keep 100% Bring Engine Zero-OOP
  discipline: `[StructLayout(LayoutKind.Sequential)]` unmanaged structs, `public static unsafe
  class <Feature>System` methods, 32-bit generational handles, and `delegate*<...>` callbacks.

### 2. `ISensorGamePlugin` Required Methods

| Method | Thread / Path | Responsibility |
|---|---|---|
| `SensorGameManifest GetMetadata()` | Cold (load) | Returns manifest matching `game.json` (`id`, `name`, `version`, `entryType`, `minHubVersion`, etc.). |
| `bool Initialize(in SensorGameHostContext host, string gameRootDir)` | Main Thread (quiescent barrier) | Allocates simulation/view tables via `host.Allocators` (`GameAllocators*`), loads `assets/tuning.json` (`Utf8JsonReader`), registers bundles (`bundles/main.bpack` etc. on `host.Bundles`) & scenes (`host.Scenes`), loads authored `.blevel.json`/`.ui.json`/`.look.json`/`.vfx.json`, loads game `AudioSystem` clips (caching every `AudioClipHandle` for `Shutdown`), logs init via `host.LogInfo(...)`. |
| `void StepFixed(in SensorGameFrameInput input, float dt)` | Logic Thread (0 GC) | Pure deterministic `Fix32` simulation tick (`1/60s`). If `input.RuntimeFlags.IsOverlayOpen` is true, pause timers/spawns and ignore wall hits! Otherwise iterate **EVERY** `WallHitInput` in `input.Hits` (NEVER `break` after the first hit; **ZERO** keyboard/gamepad/hover/drag player gameplay inputs), honor `input.RuntimeFlags.IsKindergartenMode`, update rules, append `SimEvent`s (including miss-impact events for immediate wall gratification), and record recent hits in a fixed ring buffer for `WriteDiagnostics`. |
| `void ViewSync(in SensorGameHostContext host, float alpha)` | Logic Thread (0 GC) | Reads `GameSimState`, drains `SimEvent`s, drives handle-safe sprites/rigs/meshes/particles/tweens/SDF text in `host.World`, triggers `AudioSystem` SFX (checking `host.RuntimeFlags.IsSoundEnabled` as a fast skip and passing clean base SFX gain — do NOT multiply by `host.RuntimeFlags.MasterVolume`, since `SensorHub` already applies `AudioSystem.SetMasterVolume`/`SetMasterMuted` on the shared master bus), updates `SceneSystem.ViewSyncActiveScenes`. NEVER calls SDL3/GPU APIs. |
| `void ExtractRender(in SensorGameHostContext host, float alpha)` | Logic Thread (0 GC) | Pre-extraction hook executed after `ViewSync` and before Hub extracts the shared `RenderPacket`. Update `*host.ActiveLighting`, `*host.ActivePostFx`, `*host.ActiveClearColor`, or final render transforms on the game's cameras (`DepthOrder <= 100`, never `1u << 29` or `1u << 30`). |
| `bool TryGetMetric(ReadOnlySpan<char> field, out double value)` | Any (0 GC, 0 reflection) | Exposes `sim:tick`, `sim:score`, `sim:mode`, `sim:phase`, `sim:time_remaining`, `sim:hits_total`, `sim:hits`, `sim:misses`, `sim:active_targets`, and game-specific metrics (support both `sim:<name>` and `<name>`) for `SimTests` and `playtest/round.json`. |
| `int WriteDiagnostics(Span<char> destination)` | Cold / Feedback (0 GC) | Writes structured non-PII diagnostic text via `DiagnosticsWriter` / `DiagnosticsFormatter` (`SensorGame.Sdk.Debug`) or `Span<char>.TryWrite`: game `id`/`version`, RNG `seed`, `tick`, `mode`/`phase`, `score`, active entity counts, and last N `WallHitInput`s `(u, v, source, tick)`. When a user submits **Send Feedback**, `SensorHub` attaches this `WriteDiagnostics()` snapshot **plus the full current-session `engine.log` (up to 512 KB)** as a downloadable file attachment on feedback emails! |
| `void Shutdown(in SensorGameHostContext host)` | Main Thread (quiescent barrier) | **CRITICAL ZERO-LEAK CONTRACT:** Stop and unload ALL game-owned `AudioVoiceHandle`s, `AudioClipHandle`s, `AudioStreamHandle`s, and any custom `ShaderHandle`s; cancel & `Complete` any `JobSystem` handles; release any game-owned native allocations before `SensorHub` tears down `SceneManager`, `BundleManager`, `GameAllocators`, per-game arena, and collectible `AssemblyLoadContext` with **0 native bytes leaked**. |
| `void OnMainThreadSync(in SensorGameHostContext host)` *(optional default)* | Main Thread (quiescent barrier) | Optional hook for multi-scene transitions or deferred GPU uploads between frames. |

### 3. `game.json` (`SensorGameManifest`) Schema

Every game ships `games/<slug>/game.json` (copied into `dist/games/<slug>-v<ver>.zip`):

```json
{
  "schemaVersion": 1,
  "id": "castle-siege",
  "name": "Castle Siege",
  "version": "0.1.0",
  "description": "Throw soft balls to topple rival castles in chaotic 60-second physics duels.",
  "entryType": "CastleSiege.View.CastleSiegePlugin",
  "minHubVersion": "0.1.0",
  "author": "Sensor Games Studio",
  "tags": ["2v2", "physics", "action", "ages-6-14"],
  "thumbnail": "thumbnail.png"
}
```

Keep `id` strictly kebab-case matching the folder name `<slug>`, and bump semantic `version`
(`MAJOR.MINOR.PATCH`) on every exported release.

---

## WallPulse Calibration & Sensor Input

`SensorHub` shares machine-level LiDAR calibration with **WallPulse** at:
`%LOCALAPPDATA%\InteractiveWall\lidar_calibration.json` (`schemaVersion: 1`, crash-safe
atomic `.tmp` WriteThrough -> `File.Replace` + `.bak` fallback):

- `mountSide`: `0` (Top) or `1` (Bottom)
- `centerXMm`, `centerYMm`: wall center in raw sensor Cartesian mm
- `rightX`, `rightY`, `downX`, `downY`: orthonormal basis vectors (`WallCalibration.EnsureOrthonormal`)
- `wallWidthMm`, `wallHeightMm`: active wall dimensions in mm (default `3000 x 2000`, clamped `500..10000 x 400..8000`)
- `comPort`: `"AUTO"` or explicit `"COM3"`, etc.
- `bgCaptured`: `bool` + `bgMinDistMm[720]` (720 half-degree background bins)

### Hard Rules for Game Plugins

1. **NEVER open a COM port or read `lidar_calibration.json` directly in a game plugin.**
   Windows COM ports are exclusive; `SensorHub` keeps the RPLIDAR spinning continuously across
   Hub <-> Game switches (`LidarSerialSystem` + `RplidarProtocol` + `WallHitDetectorSystem`
   in `SensorGame.Sdk.Wall`) and delivers unified hits into `StepFixed` (`input.Hits`).
2. **Consume ONLY Unified Zero-GC `WallHitInput (u, v)` for Player Gameplay:**
   - Fields: `float U`, `float V`, `WallHitSource Source` (`Mouse = 0`, `Lidar = 1`,
     `Synthetic = 2`), `ulong TickOrTimestamp`.
   - Normalized wall coordinates `(u, v) ∈ [0, 1] x [0, 1]`: `(0, 0)` = top-left of projected
     active wall, `(1, 1)` = bottom-right.
   - LiDAR ball hits, dev `Mouse Test Click` (`MouseX / viewportW, MouseY / viewportH`), and
     headless `playtest/round.json` `wall_hit` commands all enter through the **exact same**
     `WallHitInput` pipeline — never branch gameplay rules on `Source`!
   - **ZERO non-wall player controls:** Never read keyboard keys, gamepads, mouse hover,
     drag states, double-taps, or hold-to-charge timers for player mechanics or menus.
     Keyboard/mouse exist strictly for adult staff (`SensorHub` `ESC` overlay) or dev Mouse
     Test mode.
3. **Iterate the Entire `input.Hits` Span Every Tick (Multi-Child Simultaneous Throws):**
   - **1–4+ (up to 6) kids** regularly throw soft balls at the same wall simultaneously;
     `StepFixed` receives `ReadOnlySpan<WallHitInput>` containing `0..N` hits on the same
     tick. **ALWAYS process EVERY `WallHitInput` in `input.Hits` in deterministic order —
     NEVER `break` after the first hit!** Design targets and game rules so multiple kids
     throwing concurrently all score and get instant feedback without fighting over a single
     cursor or single controllable avatar.
4. **Canonical 720p Ortho Coordinate Mapping:** Use
   `WallCalibration.WallToCanvas(u, v, aspect, out canvasX, out canvasY)`:
   - `uiW = 720f * aspect` (`aspect = viewportWidth / viewportHeight`, 1280 at 16:9, 1080 at 3:2)
   - `canvasX = u * uiW`
   - `canvasY = (1f - v) * 720f`
   - **Simulation coordinate recommendation:** Store gameplay coordinates either in normalized
     wall space (`Fix32` `[0, 1] x [0, 1]`, aspect-aware via wall physical aspect `3:2` or
     virtual `1280 x 720` mapped linearly from `(u, v)`) so `SimTests` runs identically
     regardless of monitor resolution! In `View`, project via `WallToCanvas` so `16:9`, `16:10`,
     and `3:2` projectors never stretch or misalign hitboxes with rendered visuals.
5. **Wall-Hit UI & Flow Rule (`UiSystem` Gotcha):** Bring Engine's `UiSystem.BeginFrame`
   reads `MouseX`/`MouseY`/`IsMouseDown(0)` + Keyboard/Gamepad — it does **NOT** natively
   read `WallHitInput` or `InputState.Touches`. Therefore, for **EVERY** in-game interactive
   control (Start, Mode/Difficulty Select, Kindergarten Toggle, Power-ups, Play Again):
   - **Mandatory:** Hit-test `WallHitInput (u, v)` directly against huge, generously spaced
     normalized button rects in `src/Simulation/` positioned inside child-height reach
     (`v ∈ [0.25, 0.92]`)! That makes every menu and flow transition 100% deterministic,
     throw-playable by children (zero hover/keyboard/cursor needed), Mouse-Test clickable,
     and verifiable in `SimTests` and `playtest/round.json`.
   - Use `assets/ui/*.ui.json` + `UiSystem` strictly for crisp visual layout, icons, and HUD
     rendering matching those exact rects — zero hover-only states and zero reading walls!

---

## Interactive-Wall Game Design Ergonomics

Every sensor game targets a real physical classroom / activity-center installation:
- **Projection Surface:** Short-throw ceiling projector displaying a **`3.0m x 2.0m`** active
  wall starting **`~60 cm` above the floor** (sloped soft ball-return ramp occupies the bottom
  60 cm dead zone so thrown balls roll back to players automatically).
- **Sensor:** Slamtec RPLIDAR A2M12 (Top or Bottom mount), 720-bin background mask, single-
  linkage blob clustering, spatial/temporal debounce (`~220 mm`, `~0.28 s`).
- **Projectile:** **`8–10 cm` bright matte soft PU sponge balls** (~30–60 g) thrown from a
  **`1.8–2.5 m`** throw line (kids stay out of projector beam -> zero shadows and zero LiDAR
  body occlusion).

Design every game around these binding child-and-wall physical constraints (Design Checklist):

1. **Big, Bold Targets & Ball Flight-Time Forgiveness (`>= 18–26 cm` physical diameter):**
   - Account for **`~0.2–0.5 s`** soft-ball flight time and child throw accuracy!
   - An `18–26 cm` target on a `3.0m x 2.0m` wall is `~0.06–0.087` of wall width
     (`~0.09–0.13` of wall height, i.e., `>= 80–110` virtual 720p units). Never create
     interactive targets smaller than `>= 18 cm` physical diameter, and make Start / Mode /
     Play Again wall targets huge (`>= 35–45 cm` wide, `>= 200 x 100` virtual units) with
     clear spacing (`>= 20 cm` apart) so adjacent choices are never accidentally hit by one
     throw or merged by the `220 mm` debounce radius.
   - Keep moving target speeds and reaction windows generous enough for children to lead a
     `0.2–0.5 s` ball throw comfortably, and add forgiving hitbox padding (`+15–25%` radius
     beyond the visual silhouette).
2. **High-Contrast Projected Readability & Visual-First Clarity (Zero Reading Walls):**
   - Ceiling projectors in lit rooms wash out subtle dark-on-dark palettes. Use vibrant,
     high-contrast foreground silhouettes with thick crisp outlines or rim contrast readable
     from **`2–3 meters`** away against clean, uncluttered backgrounds.
   - **Zero reading walls:** Young children may not read text — communicate rules, target
     affordances, and progress through unmistakable visual cues, bold icons, expressive
     animated targets, and color/shape signifiers instead of text tutorials or punishing
     fail states.
   - Keep HUD fonts large and legible from `2–3+ m` away (minimum `28–42 pt` virtual 720p for
     scores/timers, `48–72 pt` for titles/round results), strictly static
     (`TextAnimFlags.None`).
3. **Immediate Impact-Point Gratification (< 16 ms) on EVERY Throw (Hits AND Misses):**
   - **EVERY** `WallHitInput (u, v)` — **including misses!** — MUST trigger immediate visual
     + audio response right at exact `(canvasX, canvasY)`: a juicy burst/pop/physics impulse
     + celebratory SFX on hit, and a friendly ripple/spark + soft thud on miss so children
     immediately feel the wall reacting to every ball!
4. **Multi-Child Simultaneous Throws (`1–4+` Kids) & Joyful Arcade Classroom Pacing (45–90 s):**
   - Multiple children regularly throw at the same wall together. ALWAYS process **EVERY**
     `WallHitInput` in `input.Hits` every tick (**never `break` after the first hit**), design
     mechanics that thrive with **1–4+ kids throwing simultaneously** (Co-op, 1v1/2v2/3v3
     split-wall zones, or two-lane Relay Race), and avoid single-cursor or single-avatar
     bottlenecks.
   - School classes have 20–30 students rotating through. Default rounds to joyful, forgiving
     `45–90 s` arcade loops with escalating excitement in the final 10 seconds, clear
     celebration on round end (no harsh "Game Over" dead-ends), and a giant lower-wall
     **"PLAY AGAIN"** throw target so the next group starts with one throw (zero staff
     keyboard needed).
5. **Child-Height Reach & Kindergarten Ergonomics (`v ∈ [0.25, 0.92]`):**
   - Keep all mandatory menu/Start/Replay buttons and core gameplay targets easily reachable
     by small children (**`v ∈ [0.25, 0.92]`** in `KindergartenMode`, avoiding top-edge-only
     mandatory targets that young children cannot throw high enough to hit!).
   - Honor `input.RuntimeFlags.IsKindergartenMode` (and optionally offer a giant wall-hittable
     Kindergarten toggle) by scaling target hitboxes up (`+25%`) and restricting ALL
     interactive spawns strictly to `v ∈ [0.25, 0.92]` (ages 4–6 throwing from `~1 m` closer).
   - Reserve the upper strip (`v < 0.22`) strictly for scoreboards, timers, sky/spectacle,
     and optional high-skill bonus targets — never trap required buttons or mandatory goals
     at the top edge.
6. **Wall-Hit / Soft-Ball-Throw-ONLY Controls (ZERO Keyboard / Gamepad / Hover / Drag / Hold-to-Charge):**
   - Soft balls produce discrete point impacts (`WallHitInput (u, v)`), NOT continuous mouse
     hover or drag trails. **Every player interaction** (starting, choosing modes/difficulty,
     core mechanics, power-ups, and "Play Again") MUST work 100% by throwing soft balls at
     large on-wall targets.
   - **NEVER** require hover tooltips, continuous cursor tracking, drag gestures, double-taps,
     press-and-hold charging, right-click, keyboard/gamepad movement, or a visible OS cursor
     (`SensorHub` hides the OS cursor during play via
     `PlatformSystem.SetCursorVisible(ref window, false)` and never calls `SetMouseLock`).
   - Keyboard and mouse are **strictly for adult staff** via `SensorHub`'s `ESC` overlay or
     dev Mouse Test mode (never required for players).
7. **Ball-Throw-Native Genre Fit (BUILD vs. FORBID):**
   - **Prefer throw-native mechanics:** popping, splashing, feeding, defending, sorting,
     painting, catching, knocking, rhythm-impact targets, physics bowling, piñata smashing,
     breakout, whack-a-mole, monster-feed, color-splash, and physics castle-bashing.
   - **FORBID** shoehorning twin-stick shooters, platformers requiring directional d-pads,
     drag-and-drop mouse puzzles, or hover-heavy menus onto the projected wall.

---

## Common Overlay & `SensorHub` Settings Integration

`SensorHub` owns the permanent global shell above every loaded game plugin. Respect these
layer, input, and UX boundaries unconditionally:

### 1. Camera Layer & `DepthOrder` Contract

Within a single camera, Bring Engine's `BatchRenderer` draws **all sprites before all SDF
text**. To prevent z-fighting or text bleeding through modal overlays, camera layers are
strictly partitioned:

| Camera Owner | `DepthOrder` | `LayerMask` | `ClearFlags` | Notes |
|---|---|---|---|---|
| Game 3D / World | `0` | `1u << 0` (or `0..28`) | `Color \| Depth` | Optional 3D perspective or 2D world ortho |
| Game 2D / HUD | `100` | `1u << 31` | `None` | Fixed `OrthoHeight = 720f`, `uiW = 720f * aspect` |
| **`SensorHub` Common Overlay** | **`110`** | **`1u << 29`** | `None` | **RESERVED FOR HUB** (`TopRight` `Menu (ESC)` button, Settings, Calibration, Feedback, Back to Hub) |
| **`ProfilerOverlay`** | **`1000`** | **`1u << 30`** | `None` | **RESERVED FOR ENGINE** (`F1` toggle, `TopLeft` `480 x 236`) |

- NEVER render game sprites, meshes, particles, or SDF text on `LayerMask = 1u << 29` or
  `1u << 30`, and NEVER create a game camera with `DepthOrder >= 110`.
- Keep interactive game HUD widgets clear of the `TopLeft` `ProfilerOverlay` zone (`480 x
  236`) and the Hub's persistent `TopRight` `Menu (ESC)` button zone (check `hub/` or
  template safe-area margins — keep `TopLeft` `140 x 64` and `TopRight` `140 x 64` free of
  clickable game targets).

### 2. Respecting `host.RuntimeFlags` / `input.RuntimeFlags`

- **`IsOverlayOpen` (`OverlayOpen != 0`):** When true (Hub ESC menu, Settings, WallPulse
  Calibration, or Send Feedback is visible), **freeze gameplay simulation** (do NOT advance
  round timers, physics, AI, or spawn waves, and ignore all `WallHitInput`s). Continue
  rendering the frozen scene cleanly underneath the Hub's `DepthOrder 110` modal.
- **`IsSoundEnabled` & `MasterVolume`:** `SensorHub` already applies
  `AudioSystem.SetMasterVolume` and `AudioSystem.SetMasterMuted` on the shared master bus.
  Check `host.RuntimeFlags.IsSoundEnabled` as a fast skip before triggering SFX (and
  pause/skip active game loops when `IsSoundEnabled` flips to false if desired), passing
  clean base SFX gain (`0.50f–0.95f`) to `PlayOneShot` — **do NOT multiply `PlayOneShot`
  `volume` by `host.RuntimeFlags.MasterVolume`** (multiplying again causes quadratic
  `MasterVolume^2` attenuation!).
- **`IsKindergartenMode` & `IsReducedMotion`:** Honor `input.RuntimeFlags.IsKindergartenMode`
  (automatically engage lower-75% spawns + generous hitbox scaling alongside any in-game
  toggle) and `IsReducedMotion` (suppress camera trauma and strong flashes).
- **`IsDebugOverlayEnabled`:** When true, games may draw optional lightweight hitbox/safe-zone
  debug outlines on the game HUD layer (`1u << 31`) to aid on-wall tuning.
- **`IsMouseTestEnabled` & `LidarStatus`:** Managed by `SensorHub` (converts left-clicks to
  `WallHitInput` with `Source = Mouse`); games need no special handling.

### 3. Strictly Forbidden Duplication

NEVER implement any of the following inside a game plugin — `SensorHub` provides them once
for all games:
- OS cursor visibility toggles (`SetCursorVisible` / `SetMouseLock`)
- Display / projector selection or `F11` fullscreen management
- WallPulse LiDAR COM port scanning, calibration wizard, background capture, or 3x3 crosshair
  calibration overlay
- "Send Feedback" modal / HTTP submission UI
- "Back to Hub" / "Exit Application" / master volume settings screens (keep in-game controls
  focused strictly on the game's own modes, Kindergarten/difficulty toggle, and Play Again)

---

## Mandatory Debug & "Bug It Later" Hooks

Every sensor game MUST ship complete diagnostic and replayability hooks so any bug reported
from a real school wall can be reproduced locally in milliseconds without a physical RPLIDAR:

1. **Pure Deterministic `src/Simulation/` + Standalone `tests/SimTests/SimTests.csproj`:**
   - `tests/SimTests/SimTests.csproj` compiles ONLY `tests/SimTests/*.cs` +
     `src/Simulation/**/*.cs` (plus pure data/wall types from `SensorGame.Sdk`) with ZERO
     `View`, ZERO `SDL3`, ZERO GPU, and ZERO `System.IO.Ports`. Supports both `dotnet test`
     and `dotnet run`.
   - Must verify:
     1. Every gameplay rule (hit detection, hitbox boundary edges, multi-hit same-tick order,
        scoring/combos, mode switches, Kindergarten lower-75% bounds, timer end,
        win/lose/restart, AND `input.RuntimeFlags.IsOverlayOpen` freeze).
     2. Bit-exact determinism: two independent seeded runs fed the same `WallHitInput` stream
        produce identical `ComputeStateHash(in sim)`.
     3. Zero GC allocations: `GC.GetAllocatedBytesForCurrentThread() == 0` across the hot
        `StepFixed` loop.
     4. Zero native leaks: `NativeMemoryTracker.LiveBytes == 0` after `Dispose()`.
2. **Zero-Reflection `TryGetMetric(ReadOnlySpan<char> field, out double value)`:**
   - Must expose at minimum: `sim:tick`, `sim:score`, `sim:mode`, `sim:phase`,
     `sim:time_remaining`, `sim:hits_total`, `sim:hits`, `sim:misses`, `sim:active_targets`,
     plus game-specific counters needed by `playtest/round.json` assertions (accepting both
     `sim:<name>` and `<name>`).
3. **Zero-GC `WriteDiagnostics(Span<char> destination)` (Feedback Integration):**
   - Uses `DiagnosticsWriter`, `Utf8DiagnosticsWriter`, or `DiagnosticsFormatter` (from
     `SensorGame.Sdk.Debug`) or `Span<char>.TryWrite` — **0 GC bytes**, no interpolated
     `string` allocations, no personal PII.
   - Must emit a concise, reproducible snapshot containing:
     - Game `id` & `version`
     - Active RNG `seed`, `tick`, `mode`, `phase`, `time_remaining`, `score`
     - Active entity / target / pool counts
     - Last `N` (e.g. 8–16) `WallHitInput` entries from a fixed unmanaged ring buffer
       (`WallHitBuffer`, storing `tick, u, v, source`)
   - When a teacher or technician clicks **Send Feedback** in `SensorHub`, the Hub attaches
     the active game's `WriteDiagnostics()` snapshot **plus the full current-session
     `engine.log` (up to 512 KB)** as a downloadable file attachment on feedback emails (and
     extracts recent `[ERROR]`/`[WARN]` lines inline), so the exact failing throw sequence
     and session logs can be inspected and replayed in `playtest/round.json`!
4. **Selective High-Signal `LogSystem` Logging (Attached to Venue Feedback Emails):**
   - Use `host.LogInfo` / `host.LogWarn` / `host.LogError` (wrapping `host.Log`) on lifecycle
     transitions and anomalies: plugin `Initialize`, asset bundle load, round start
     (including RNG seed & mode), round end (final score), mode change, asset/config
     fallbacks, recoverable errors, and `Shutdown`.
   - Because `SensorHub` attaches the full current-session `engine.log` (up to 512 KB) as a
     downloadable file attachment alongside `WriteDiagnostics()` on feedback emails, clean,
     informative `LogSystem` lifecycle and error logging directly helps debug real venue bugs!
   - NEVER spam `LogSystem.Info` inside `StepFixed` or on every frame/wall hit (keep the
     512 KB session log high-signal and easy to read).
5. **Deterministic `playtest/round.json` (`SensorHub --headless --playtest-game games/<slug>`):**
   - Uses `SensorGame.Sdk.Debug.PlaytestScriptData` / `PlaytestScriptSystem` schema (`gameId`,
     `seed`, `steps[]`) supporting `wait_ticks` (alias `step`), `wall_hit` (`u`, `v`,
     `source`), `key_press` (alias `key_tap`), `key_down`/`key_up`, `mouse_move`/`mouse_down`/
     `mouse_up`, `gamepad_down`/`gamepad_up`/`gamepad_axis`, `screenshot`, `assert_metric`
     (alias `expect`), and `print`.
   - Must exercise the full happy path: start/mode selection via `wall_hit`, landing hits,
     **triggering `{ "cmd": "screenshot", "path": "thumbnail" }` at the single most visually
     distinctive peak-action gameplay moment** (used by `scripts/capture_thumbnail.ps1 -Game
     <slug>` to capture the real `640x360` Hub card screenshot), missing a shot, capturing
     screenshot pairs 2 frames apart across a hit and a major clear/explosion, reaching round
     end, asserting `sim:*` and `engine:*` metrics, and restarting cleanly.
6. **Zero-Leak `Shutdown(in SensorGameHostContext host)` Cleanup:**
   - Bring Engine's `AssetSystem.UnloadByBundle` frees Meshes, Textures, Materials, Fonts,
     glTFs, SpriteRegions, Animations, and Rig2D instances — **it does NOT auto-unload
     `AudioSystem` clips/voices or custom `ShaderHandle`s.**
   - Track every game-owned `AudioClipHandle`, `AudioVoiceHandle`, `AudioStreamHandle`, and
     custom `ShaderHandle` in `GameViewState` and explicitly stop/unload ALL of them inside
     `Shutdown` before returning to `SensorHub`. Verify 0-byte native leak delta across
     repeated load -> play -> shutdown cycles!

---

## Layout

```
D:\personal\games\sensor-games\
  SensorGames.sln                        Root solution (SensorGame.Sdk, SensorHub, template, games/*)
  Directory.Build.props                  net10.0, AllowUnsafeBlocks, TreatWarningsAsErrors, imports .bring-sdk.props
  .bring-sdk.props                       Gitignored; generated by scripts/get_sdk.ps1 -> ~/.bring/sdk/v0.26.0
  scripts/
    get_sdk.ps1                          Fetches Bring Engine SDK (v0.26.0+) & writes .bring-sdk.props
    build_hub.ps1                        Builds & publishes self-contained single-file SensorHub into dist/hub/ (pruning older versions so only latest remains)
    capture_thumbnail.ps1                Builds plugin & runs SensorHub --hidden --playtest-game ... --capture-thumbnail to save a real 640x360 16:9 gameplay screenshot to games/<slug>/thumbnail.png
    export_game.ps1                      Builds plugin DLL, verifies 0 loose textures, zips to dist/games/ (pruning older versions of <slug> so only latest remains), copies thumbnail.png -> catalog/thumbnails/<slug>.png & updates catalog/manifest.json
    publish_game.ps1                     Runs export + SimTests, stages SHA256SUMS.txt in temp (pruning stale -release/ dirs) & publishes GitHub Release game-<slug>-v<ver>
  sdk/SensorGame.Sdk/                    Shared plugin contract, WallPulse calibration/detector, diagnostics & playtest schema
  hub/SensorHub/                         Single-exe Bring Engine Hub host (owns COM3 RPLIDAR, overlay, catalog, Feedback)
  catalog/
    manifest.json                        Published game catalog (id, name, version, description, minHubVersion, author, tags, entryType, entryDll, expectedDllBytes, bundleFiles, sha256, sizeBytes, downloadUrl, thumbnailUrl, publishedAt)
    thumbnails/                          Exported 640x360 (16:9) representative in-game gameplay screenshots (<slug>.png) rendered in SensorHub game cards
  template/sensor-game-template/         Canonical starter template copied for every new game
  games/<slug>/                          <-- YOUR GAME LIVES HERE (never `git init` inside games/<slug>/)
    <GameName>.csproj                    Library DLL; <Private>false</Private> + <ExcludeAssets>runtime</ExcludeAssets> + <CopyLocalLockFileAssemblies>false</CopyLocalLockFileAssemblies>
    <GameName>.bproj                     Optional BringEditor project manifest (not required in template scaffold; add if editing in BringEditor)
    game.json                            SensorGameManifest (id, name, version, entryType, minHubVersion, author, tags, thumbnail)
    thumbnail.png                        MANDATORY 640x360 (16:9) real active-gameplay screenshot captured via scripts/capture_thumbnail.ps1 (copied to catalog/thumbnails/<slug>.png; NEVER a placeholder banner, drawn card, or empty title screen; NEVER packed into game zip)
    raw_assets/                          REQUIRED source media root (NEVER shipped in export zip; export_game.ps1 auto-packs every non-`meta`, non-`_` subdir):
      main/                              .png/.jpg/.glb/.rig2d.json/.ttf + pack.json (9-slice borders & standalone overrides)
    assets/                              REQUIRED authored runtime content (100% BringEditor-editable; ZERO loose PNG/JPGs; shipped):
      scenes/                            *.blevel.json (static stage, lights, cameras, markers grouped under identity Empty parents)
      ui/                                *.ui.json (title/mode select, round HUD, scoreboard — NO duplicated Hub settings/feedback)
      looks/                             *.look.json (high-contrast projector lighting & Post-FX presets)
      vfx/                               *.vfx.json (impact ripples, target bursts, celebration presets)
      shaders/                           custom *.hlsl shaders (optional; remember explicit unload in Shutdown!)
      audio/                             *.wav / *.ogg SFX & music (explicitly unloaded in Shutdown!)
      tuning.json                        All gameplay numbers, hitbox sizes, round timers & juice rows (never hardcoded in C#)
    bundles/                             Compiled compressed *.bpack bundles emitted by BringPacker (shipped alongside assets/):
      main.bpack                         BC1/BC3 atlases + Brotli/LZ4 models (canonical <bundle-rel-no-ext> keys)
    src/
      Simulation/                        ZERO SDL3/GPU/View/SerialPort! <Game>Tuning.cs, <Game>SimState.cs, <Game>SimSystems.cs
      View/                              <GameName>Plugin.cs (ISensorGamePlugin), <Game>ConfigLoader.cs, <Game>Assets.cs, <Game>ViewState.cs, <Game>ViewSystems.cs
    tests/SimTests/
      SimTests.csproj                    Compiles ONLY tests/SimTests/*.cs + src/Simulation/**/*.cs (zero View!; xUnit + dotnet run)
      <GameName>SimTests.cs              Rules, overlay pause, Kindergarten bounds, ComputeStateHash determinism, 0-GC, 0-leak audits
    playtest/
      round.json                         Deterministic wall_hit (u, v) round script with peak-action { "cmd": "screenshot", "path": "thumbnail" }, assert_metric & screenshots
    build/                               Local verification screenshots; ignored by git
    README.md  PLAN.md  CREDITS.md
```

- **Authoring-First Hybrid Scene Rule (`$sdk/docs/agents/29-authoring-data-and-bring-editor.md`):**
  Author every static stage, backdrop, lighting mood, VFX preset, and UI shell under
  `assets/{scenes,ui,looks,vfx}/` and load via `LevelDataSystem`, `UiLayoutSystem`,
  `LookDataSystem`, and `VfxDataSystem`. When editing scenes in `BringEditor`, add an
  optional `<GameName>.bproj` setting `startup_scene` to the primary `.blevel.json`.
- **Group `.blevel.json` `"objects"` Under Shared `"kind": "Empty"` Parents:**
  Collect same/similar objects under identity-transform (`position: [0,0,0]`,
  `rotationEulerDeg: [0,0,0]`, `scale: [1,1,1]`) `"kind": "Empty"` parent containers using
  0-based `"parentIndex"` (`-1` = root; parent listed before children; e.g. `Environment`,
  `Props`, `Characters`, `VFX`, `Lighting`, `Cameras`, `WorldText`), keeping `"colliders"`
  and `"markers"` in their top-level arrays.
- Put every gameplay number (hitbox sizes, speeds, wave cadence, round duration, scoring,
  juice curves/counts) in `assets/tuning.json`, never in hardcoded C# literals.

---

## Bring Engine SDK & Docs Reference

Never write Bring Engine or `SensorGame.Sdk` API calls or struct field names from memory:
grep `$sdk/src/BringEngine/`, `$sdk/docs/agents/`, and `sdk/SensorGame.Sdk/` first.

```powershell
$sdk = powershell -NoProfile -File "D:\personal\games\sensor-games\scripts\get_sdk.ps1"
```

Read in this order before writing `PLAN.md` or game code:

| File | What for |
|---|---|
| `sdk/SensorGame.Sdk/**/*.cs` | Exact `ISensorGamePlugin`, `SensorGameManifest`, `SensorGameHostContext`, `SensorGameFrameInput`, `HubRuntimeFlags`, `WallCalibration`, `WallHitInput`, `LidarSerialSystem`, `WallHitDetectorSystem`, `DiagnosticsFormatter`/`DiagnosticsWriter`/`Utf8DiagnosticsWriter`, `PlaytestScriptData`/`PlaytestScriptSystem` contracts |
| `template/sensor-game-template/` | Working reference plugin skeleton, `.csproj` `<Private>false</Private>` wiring, `game.json`, `SimTests`, and `playtest/round.json` |
| `$sdk/AGENTS.md` | Non-negotiable engine rules: Zero-OOP, Desktop CoreCLR `.NET 10`, native allocators, Sim/View split, 2-thread pipeline, Two-Zone async, logging, batching |
| `$sdk/src/ShowcaseGame/AGENT_README.md` | Canonical Bring Engine game blueprint & golden checklist |
| `$sdk/docs/agents/01-memory-and-allocators.md` | `EngineAllocators`, `LinearArena`, `NativeSparseSet`, `NativeHashMap`, `FixedString*`, `NativeMemoryTracker` |
| `$sdk/docs/agents/02-deterministic-math-and-data.md` | `Fix32`/`Fix64`/`FixVec2`/`FixVec3`, `DetMath`, `DetRng`, generational handles |
| `$sdk/docs/agents/03-ecs-world-and-systems.md` | `EntityTable`, `TransformTable`, `InputState`, custom SoA tables |
| `$sdk/docs/agents/04-scenes-and-asset-bundles.md` | Ref-counted `BundleManager` & `SceneManager` (`Single` vs `Additive`) |
| `$sdk/docs/agents/05-gltf-and-3d-rendering.md` | `GltfLoader`, `GlbBuilder`, instanced PBR batching, directional shadows |
| `$sdk/docs/agents/06-2d-sprites-in-3d-and-batching.md` | `SpriteData`, GPU batching rules, custom HLSL (`SDL_shadercross`) |
| `$sdk/docs/agents/07-text-fonts-and-text-effects.md` | `SdfFontLoader`, static `TextAnimFlags.None` world & HUD text |
| `$sdk/docs/agents/08-tweening-and-animation.md` | `TweenSystem` (`OutCubic`/`InOutSine`), skeletal & sprite flipbook animation |
| `$sdk/docs/agents/09-particles-and-shaders.md` | SoA `ParticleSystem` v2, bursts, flipbooks, `.vfx.json` compound presets |
| `$sdk/docs/agents/10-camera-and-headless-testing.md` | Multi-camera `DepthOrder`/`LayerMask`, `AddTrauma`, headless determinism |
| `$sdk/docs/agents/11-vsync-fps-cap-and-profiling.md` | Borderless fullscreen, 2-thread pipeline, VSync/60 FPS, `ProfilerOverlay` |
| `$sdk/docs/agents/12-multithreading-and-jobs.md` | `JobSystem` (`ParallelFor`, async DAGs, cancel, worker scratch, when NOT to parallelize) |
| `$sdk/docs/agents/13-asset-compression-atlases-and-9slice.md` | BC1/BC3 compression, `.bpack`, default atlasing, `BringPacker`, 9-slice UI |
| `$sdk/docs/agents/17-logging.md` | Zero-GC `LogSystem`, selective high-signal lifecycle logging |
| `$sdk/docs/agents/19-audio.md` | Zero-GC `AudioSystem` (WAV/`.bpack`, buses, pitch/pan/loop, explicit clip/voice cleanup) |
| `$sdk/docs/agents/20-2d-skeletal-rigging.md` | Zero-GC `Rig2D` skeletal & deformable 2D animation + `BringRig2D` (pair with `text-to-2d-rig`) |
| `$sdk/docs/agents/21-2d-hd-art-pipeline.md` | Style-locked HD hand-drawn 2D art pipeline (pair with `bring-2d-art`) |
| `$sdk/docs/agents/24-unicode-and-rich-text.md` | Unicode dynamic SDF fonts (important for Turkish / localized classroom UI!), `MeasureText` |
| `$sdk/docs/agents/25-ui-layout-and-widgets.md` | `UiSystem` Flexbox-lite layout, `.ui.json`, scissor clipping, sprite-before-text camera layering |
| `$sdk/docs/agents/26-collision-and-spatial-queries.md` | Deterministic `Fix32` 2D/3D collision shapes, MTV/SAT, raycasts, BVH |
| `$sdk/docs/agents/27-pbr-maps-postfx-and-audio-streaming.md` | HDR Bloom/Tone-Mapping Post-FX, OGG streaming (`AudioStreamHandle`) |
| `$sdk/docs/agents/28-safe-handles-and-cold-content.md` | Pointer-free View patterns, handle-safe setters/tweens, `ContentTable<T>`/`StringTable` |
| `$sdk/docs/agents/29-authoring-data-and-bring-editor.md` | 3-folder layout, `.bproj`, `.blevel.json`/`.ui.json`/`.look.json`/`.vfx.json`, canonical keys |
| `$sdk/docs/agents/30-multitouch-tuio-and-displays.md` | Multi-touch & multi-display projector context |
| `$sdk/docs/agents/31-html-ui-import-and-shaders.md` | `BringUiImport` & built-in UI shaders (`ui_rounded_panel`, `ui_sheen`, `ui_radial_fill`, `ui_gradient`) |

**Engine & Hub Changes Rule:** Do NOT patch files under `$sdk`, copy engine sources into a
game, or silently hack around a bug in `BringEngine` or `SensorHub`. First use what exists;
if `BringEngine` or `SensorGame.Sdk` has a genuine defect or missing capability, stop and
report/fix it cleanly in its proper repo/layer (never mixed into a game feature commit).

---

## Gameplay Separate from View, 2-Thread Pipeline, Performance & Memory

All core Bring Engine architecture guarantees are **binding**:

- **Strict Sim/View Split:**
  - `src/Simulation/`: pure unmanaged structs + `static unsafe` systems (`Fix32`/`FixVec2`/
    `FixVec3`, `DetMath`, `DetRng`, `LinearArena`, `NativeSparseSet<T>`). ZERO `SDL3`, ZERO
    `BringEngine.Rendering`, ZERO `View`, ZERO `System.IO.Ports`, ZERO `Random.Shared` /
    `DateTime.Now` / `MathF`.
  - `src/View/`: reads `GameSimState` and drains `sim.Events`; never mutates gameplay truth
    (score, HP, target state, timers, win/lose).
- **2-Thread Pipeline Safety:**
  - `StepFixed`, `ViewSync`, and `ExtractRender` run on the **Logic Thread** while the Main/
    Render Thread submits frames and polls SDL3/LiDAR.
  - NEVER call SDL3 or GPU APIs from `StepFixed` / `ViewSync` / `ExtractRender`.
  - NEVER load/unload scenes or bundles mid-`ViewSync`; set a byte flag and transition only
    at the Main-Thread quiescent barrier (`FlushBeforeSceneTransition`) via Hub/plugin hooks.
  - Use `JobSystem.ParallelFor` ONLY when profiling proves a heavy independent SoA loop
    (`>= 500–1000` items or `> 0.5 ms`), using disjoint writes, per-item `DetRng`, and
    `JobSystem.GetWorkerScratch`; cancel + `Complete` before arena reset or `Shutdown`.
- **Zero-GC Hot Loops & Explicit Native Arenas:**
  - Allocate all gameplay/view tables upfront in `GameAllocators` (`Persistent` / `Level` /
    `Frame`) and per-scene/per-bundle `LinearArena`s.
  - Call `gameAlloc.BeginFrame()` per tick and `gameAlloc.ResetLevel()` cleanly between rounds
    after clearing handles/pointers into it.
  - **0 bytes GC allocated** in `StepFixed` and `ViewSync`: no `new` objects, no boxing, no
    LINQ, no lambdas, no `$"..."` string interpolation! Format HUD numbers with
    `stackalloc char[128]` + `Span<char>.TryWrite(...)` + `FixedString256.From(...)`.
  - Resolve `AssetSystem.Find*` handles ONCE in `Initialize` / `OnLoad` and cache them in
    `GameViewState` — NEVER call `AssetSystem.Find*` inside `ViewSync`.
- **Draw Calls & Set Passes (`DRAWS` / `SETPASS`):**
  - Minimize `SETPASS` first (shared materials, shaders, BC1/BC3 sprite atlas, single SDF
    font), then `DRAWS` (instanced `.glb` meshes, 9-slice `DefaultUiSlicedPanel` UI panels on
    the shared atlas, shared particle atlas/blend mode).
  - Assign strictly distinct `OrderInLayer` values to overlapping 2D/UI sprites to avoid
    sort flicker.
  - Respect `SensorHub`'s VSync ON + 60 FPS cap defaults and built-in `ProfilerOverlay`
    (`F1`/`F2`/`F3`/`F11`); NEVER draw a duplicate hand-written FPS counter.

---

## Juice (Interactive-Wall Tuned, Smooth & Restrained)

A wall game feels magical when throwing a soft ball produces **crisp, instantaneous,
unmistakable tactile feedback** — while remaining smooth, clean, and easy to read on a 3m
projected classroom wall:

- **Nothing pops in or out:** Spawning targets, breaking props, collected bonuses, and ending
  rounds transition smoothly over `0.12–0.35 s` without freezing player input.
- **Immediate impact-point gratification:** Every `WallHitInput (u, v)` spawns an instant
  local response right at `(canvasX, canvasY)` — juicy burst/pop/physics impulse on hit, AND
  a friendly ripple/spark + soft thud on miss so children feel the wall react to every ball
  (distinct visual/audio cues for hit vs. miss vs. hazard).
- **Smooth, restrained, event-proportional channels:**
  - *Motion:* Smooth `TweenSystem` curves (`EaseType.OutCubic`, `EaseType.InOutSine`,
    `EaseType.OutQuad`) and clean scale/recoil punches (`1.06x–1.18x`) over chaotic elastic
    jitter unless cartoon squash-and-stretch is explicitly requested.
  - *Flash / Tint:* Short high-contrast flash (`TweenSystem.SpriteColor` or material tint)
    visible from 3m away on a projector.
  - *Particles:* Crisp `8–16` particle bursts for standard hits via `ParticleSystem.Burst`,
    reserving larger bursts (`24–48`) for major chain explosions, boss hits, or round victory.
  - *Camera trauma:* Keep wall-projection camera shake **extra restrained** (`0.10f–0.20f`
    brief trauma on major explosions/hazards ONLY — never on routine ball hits, because
    shaking a 3m projected wall constantly disorients kids aiming their next throw!).
  - *Audio:* Built-in `AudioSystem` (`PlayOneShot` with subtle pitch variation on
    `AudioBus.Sfx`/`AudioBus.Ui`, `PlayLoop` on `AudioBus.Music`), checking
    `host.RuntimeFlags.IsSoundEnabled` as a fast skip and passing clean base SFX gain (do NOT
    multiply `volume` by `host.RuntimeFlags.MasterVolume`, since `SensorHub` already applies
    `AudioSystem.SetMasterVolume`/`SetMasterMuted` on the shared master bus), with all handles
    explicitly released in `Shutdown`.
- **Static text by default (binding rule):** Keep scores, timers, prompts, buttons, and
  floating score popups **static (`TextAnimFlags.None`)** — NO `Wave`, `Rainbow`, `Bounce`,
  `Shake`, `ScalePop`, `GlowPulse`, or text tweens unless the user's description explicitly
  asks for animated text. Floating score numbers use static `TextAnimFlags.None` with a clean
  smooth upward drift + fade.
- **View-only, data-driven:** `Simulation/` updates truth immediately and emits `SimEvent`;
  `View/` drains `sim.Events` using a tuning table from `assets/tuning.json`. Pre-allocate all
  pooled impact ripples, floating-text slots, and particle emitters at load time.

---

## Assets & Packing (Zero Loose Textures)

Retain ALL `bring-game` art quality and compression standards:

- **AI-Generated HD Hand-Drawn 2D Art (`bring-2d-art`):**
  - For polished 2D interactive-wall games (vibrant classrooms, castles, underwater/space
    arenas, props, targets, 9-slice UI buttons, HUD icons, VFX flipbooks), follow the global
    **`bring-2d-art`** skill (`C:\Users\braty\.gemini\config\skills\bring-2d-art\SKILL.md`).
  - Lock ONE per-game `_art_workspace/art_bible.json` + Visual Style Anchors FIRST so all
    targets, backdrops, UI panels, and icons stay 100% cohesive and high-contrast for ceiling
    projection. Keep `_art_workspace/` outside `assets/` and exported zips (ignored by git).
  - Run `qa_board.py` side-by-side consistency inspection, emit `pack.json`, and compile via
    `BringPacker` into `bundles/<bundle>.bpack`.
- **AI-Generated HD 2D Rigged Characters (`Rig2D` + `text-to-2d-rig`):**
  - For reactive giant wall characters (sleeping dragon, hungry monster, cartoon knights,
    bosses), follow **`text-to-2d-rig`** (`$sdk/docs/agents/20-2d-skeletal-rigging.md`),
    passing the game's `art_bible.json` + character style anchor so rigged characters match
    the environment 100%. Place cleaned `parts/` + `<slug>.rig2d.json` under
    `raw_assets/<bundle>/` so `BringPacker` compiles them into `bundles/<bundle>.bpack`.
- **CC0 External Packs & Audio:**
  - Prefer CC0 sources (`TMHSDigital/Free-Game-Dev-Assets`, Quaternius, KayKit, Poly Haven,
    ambientCG, Kenney, SFXMint, Ninja Adventure; see `bring-game/free-game-assets.md` for the
    extended catalog). Verify every license on the source page; NEVER use NC (non-commercial)
    assets; NEVER redistribute raw Sonniss files in a public repo.
  - Record EVERY asset (including CC0 and AI-generated art) in `games/<slug>/CREDITS.md`
    (asset name, source URL or generation pipeline/style, license, author).
  - If external downloads fail, generate procedural `.glb` meshes via `GlbBuilder` and pack
    procedural sprites via `AtlasPacker` / `BringPacker` (still BC1/BC3 `.bpack`, zero loose
    textures) and note it in the final report.
- **Canonical Packing & Zero Loose Textures:**
  - Put raw `.png`/`.jpg`/`.glb`/`.rig2d.json`/`.ttf` + `pack.json` in `raw_assets/<bundle>/`.
  - Compile with `BringPacker`:
    ```powershell
    dotnet run --project "$sdk/tools/BringPacker/BringPacker.csproj" -c Release -- `
      --input "games/<slug>/raw_assets/main" `
      --output "games/<slug>/bundles/main.bpack" `
      --compression brotli
    ```
  - Address packed entries via canonical `<bundle-rel-no-ext>` keys (`FindSpriteRegion` for
    default atlased sprites, `FindTexture` ONLY for explicit `"atlas": false` standalone
    textures, `FindGltf`, `FindFont`, `Rig2DSystem.FindAsset`).
  - Keep `games/<slug>/thumbnail.png` strictly at game root (matching `"thumbnail":
    "thumbnail.png"` in `game.json`) — NEVER leave loose `.png`/`.jpg`/`.jpeg`/`.bmp`/`.tga`
    files inside `games/<slug>/assets/`, `bundles/`, or `dist/games/<slug>-v<ver>.zip`!

### Representative In-Game Gameplay Screenshot (`games/<slug>/thumbnail.png`)

- **Why this is mandatory:** `SensorHub` displays each game's `thumbnail.png` as a prominent
  **16:9 preview image inside its Hub game card** so players, teachers, and staff can tell
  every game apart at a glance (and `SensorHub` Refresh Games pulls the latest
  `catalog/thumbnails/<slug>.png` from GitHub Pages automatically).
- **Strict Rule (NON-NEGOTIABLE):** `games/<slug>/thumbnail.png` MUST be a **real,
  distinctive, active-gameplay in-game screenshot (`640x360`, 16:9 PNG)** captured directly
  from the running game — **NEVER** a static placeholder banner, synthetic drawn card,
  AI-generated poster, or empty title/startup/game-over screen!
- **How to capture & verify during development:**
  1. **Place the peak-action screenshot cue in `games/<slug>/playtest/round.json`:** Add a
     `{ "cmd": "screenshot", "path": "thumbnail" }` step at the single most visually
     distinctive peak-action moment of active gameplay — rich active entities/targets on
     screen, vivid arena backdrop, mid-action soft-ball hit splash/effect, and readable HUD
     (**NOT** the blank startup frame, empty title screen, or game-over screen!).
  2. **Capture directly from the running game:**
     ```powershell
     powershell -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game <slug>
     ```
     Under the hood this builds the game, launches
     `SensorHub --hidden --playtest-game games/<slug> --capture-thumbnail games/<slug>/thumbnail.png`
     with Hub chrome hidden (no corner `Menu (ESC)` pill or debug overlay), runs
     `playtest/round.json` deterministically to the screenshot cue, and saves a crisp
     **`640x360` (16:9) PNG** directly to `games/<slug>/thumbnail.png`.
  3. **Visually inspect `games/<slug>/thumbnail.png` via `read_file`:** Confirm it is bright,
     crisp, unmistakable at Hub card size, and free of overlap, clipping, or Hub chrome BEFORE
     running `scripts/export_game.ps1 -Game <slug>` (which copies `games/<slug>/thumbnail.png`
     to `catalog/thumbnails/<slug>.png` for GitHub Pages and `SensorHub` refresh). If the
     captured frame looks too empty, dark, or early, adjust the
     `{ "cmd": "screenshot", "path": "thumbnail" }` tick in `playtest/round.json` and
     re-capture until it looks unmistakable!

---

## Build, Verify, Export & Publish to `SensorHub` Catalog

All commands run from `D:\personal\games\sensor-games`:

```powershell
# 1. Resolve Bring Engine SDK (v0.26.0+) and write .bring-sdk.props
$sdk = powershell -NoProfile -ExecutionPolicy Bypass -File scripts/get_sdk.ps1

# 2. Register the new game & its SimTests in SensorGames.sln (once on scaffold)
dotnet sln SensorGames.sln add "games/<slug>/<GameName>.csproj" "games/<slug>/tests/SimTests/SimTests.csproj"

# 3. Pack raw_assets/<bundle>/ -> bundles/<bundle>.bpack (BC1/BC3 atlases + compressed GLB/Rig2D)
dotnet run --project "$sdk/tools/BringPacker/BringPacker.csproj" -c Release -- `
  --input "games/<slug>/raw_assets/main" `
  --output "games/<slug>/bundles/main.bpack" `
  --compression brotli

# 4. Run SimTests (pure Simulation: rules, IsOverlayOpen pause, Kindergarten bounds, determinism hash, 0 GC, 0 leaks)
dotnet test "games/<slug>/tests/SimTests/SimTests.csproj" -c Release

# 5. Build the plugin DLL cleanly (0 warnings; <Private>false</Private> + <ExcludeAssets>runtime</ExcludeAssets>)
dotnet build "games/<slug>/<GameName>.csproj" -c Release

# 6. Capture a real 640x360 (16:9) active-gameplay screenshot into games/<slug>/thumbnail.png
#    (builds game + launches SensorHub --hidden --playtest-game games/<slug> --capture-thumbnail
#    games/<slug>/thumbnail.png with Hub chrome hidden to the { "cmd": "screenshot", "path": "thumbnail" }
#    cue in playtest/round.json) — then VISUALLY INSPECT games/<slug>/thumbnail.png via read_file!
powershell -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game <slug>

# 7. Export game package: auto-packs non-meta/non-_ raw_assets/*, verifies ZERO loose textures,
#    builds dist/games/<slug>-v<ver>.zip + dist/games/<slug>-v<ver>.sha256, prunes older local
#    versions of <slug> in dist/games/ (keeping only latest), copies
#    games/<slug>/thumbnail.png -> catalog/thumbnails/<slug>.png, and updates catalog/manifest.json
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/export_game.ps1 -Game <slug>

# 8. Verify inside SensorHub (headless playtest + windowed real-GPU screenshot playtest)
dotnet run --project hub/SensorHub/SensorHub.csproj -c Release -- --headless --playtest-game "games/<slug>"
dotnet run --project hub/SensorHub/SensorHub.csproj -c Release -- --playtest-game "games/<slug>"
# (Or capture live frames directly: --launch-game "games/<slug>" --windowed --frames 30 --screenshot "games/<slug>/build/shot.png")

# 9. Publish to bratyxd/sensor-games (GitHub Release tag game-<slug>-v<ver> + temp-staged SHA256SUMS.txt + catalog)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/publish_game.ps1 -Game <slug> -DryRun
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/publish_game.ps1 -Game <slug>
```

### Verification Checklist Before Publish

- **Representative In-Game Gameplay Thumbnail (`games/<slug>/thumbnail.png`) — Mandatory:**
  `games/<slug>/playtest/round.json` has `{ "cmd": "screenshot", "path": "thumbnail" }` at the
  most visually distinctive peak-action moment (rich active entities/targets, vivid arena
  backdrop, mid-action soft-ball hit splash/effect, readable HUD — NOT blank startup, empty
  title screen, or game-over). `scripts/capture_thumbnail.ps1 -Game <slug>` exits `0` with
  `Native leaks: 0 bytes (0 blocks)` and writes a crisp `640x360` (16:9) PNG with Hub chrome
  hidden. **Visually inspected via `read_file`** (NEVER a placeholder banner, synthetic drawn
  card, or empty title screen; bright, crisp, unmistakable, free of overlap/clipping) BEFORE
  `scripts/export_game.ps1 -Game <slug>`.
- **Headless playtest (`--headless --playtest-game games/<slug>`):** Exits 0, passes every
  `sim:*` assertion, prints `Native leaks: 0 bytes (0 blocks)`, and produces no `LinearArena
  overflow`. Also verify extracting `dist/games/<slug>-v<ver>.zip` into a clean temp folder
  and running `--headless --playtest-game <extracted-dir>` passes with zero extra host DLLs.
- **Windowed playtest (`--playtest-game games/<slug>` or `--launch-game games/<slug> --windowed --frames N --screenshot <png>`):**
  Exits 0, logs real `FPS`, `DRAWS`, `SETPASS`, `PASSES`, and `Native leaks: 0 bytes (0
  blocks)`. **Open and visually inspect every captured PNG via `read_file`** (including
  `games/<slug>/thumbnail.png`, title/mode select, active gameplay, 2-frame hit feedback pair,
  major event/clear pair, and round summary).
- **Local Hub Interactive Check:** Launch `SensorHub` (or published `dist/hub/SensorHub-v<ver>-win-x64/SensorHub.exe` built via `scripts/build_hub.ps1`), confirm `<slug>` renders in
  the game catalog card with its crisp 16:9 real in-game gameplay screenshot thumbnail (zero
  stretching, clipping, or text overlap), launch the game, fire hits (Mouse Test Click or LiDAR),
  open the Hub ESC overlay (`--open-settings` / `ESC` — verify gameplay pauses & ignores hits),
  close overlay, return to Hub, and relaunch the game (confirm clean reset and 0 native leaks).
- **Catalog Export Sanity:** Confirm `catalog/thumbnails/<slug>.png` matches the verified
  `640x360` `games/<slug>/thumbnail.png` byte-for-byte, `catalog/manifest.json` contains the
  updated `<slug>` entry (`id`, `name`, `version`, `description`, `minHubVersion`, `author`,
  `tags`, `entryType`, `entryDll`, `expectedDllBytes`, `bundleFiles`, `sha256`, `sizeBytes`,
  `downloadUrl`, `thumbnailUrl`, `publishedAt`), and `dist/games/<slug>-v<ver>.zip` contains
  ONLY `game.json`, `<GameName>.dll`, `assets/**` (zero loose textures), and
  `bundles/**/*.bpack`.
- If a real display/GPU is unavailable on the current machine, state explicitly what could not
  be visually rendered instead of claiming it passed.

---

## Git Discipline

The single git repository is `D:\personal\games\sensor-games`. NEVER run `git init` inside
`games/<slug>/`.

- Commit one working feature at a time using scoped imperative subjects:
  `feat(<slug>): scaffold plugin and sim state`, `sim(<slug>): add multi-hit target collision`,
  `view(<slug>): add impact ripples and audio feedback`, `assets(<slug>): pack hd wall art`,
  `playtest(<slug>): add deterministic wall-hit round`, `catalog(<slug>): export v0.1.0`.
- `git add` specific paths only — NEVER `git add -A` or `git add .` (avoid accidentally
  staging `.bring-sdk.props`, `_art_workspace/`, `build/` screenshots, or temporary zips).
- Never commit broken builds or warnings; `dotnet test games/<slug>/tests/SimTests/SimTests.csproj`
  and `SensorHub --headless --playtest-game games/<slug>` must pass before every commit.
- Confirm zero personal emails or secrets exist in staged files before committing or pushing.

---

## Common Mistakes

| Mistake | Fix |
|---|---|
| Creating a standalone `.exe` under `bring-games\` or running `git init` inside `games/<slug>/` | Always scaffold inside `D:\personal\games\sensor-games\games\<slug>\` from `template/sensor-game-template/` and commit in the root repo |
| Forgetting `<Private>false</Private>` on `BringEngine` / `SensorGame.Sdk` in `<GameName>.csproj` | Keep `<Private>false</Private>` so the plugin DLL is tiny (~50–500 KB) and shares host types cleanly inside `SensorHub`'s `AssemblyLoadContext` |
| Opening a COM port (`SerialPort`) or reading `lidar_calibration.json` inside a game plugin | `SensorHub` exclusively owns RPLIDAR & WallPulse calibration; consume `WallHitInput` in `StepFixed` only |
| Assuming only 1 `WallHitInput` occurs per tick, `break`ing after the first hit, or building a single-cursor/single-avatar bottleneck | Iterate **EVERY** `WallHitInput` in `input.Hits` every `StepFixed` tick (never `break` on the first hit!) and design mechanics that thrive with 1–4+ children throwing simultaneously |
| Tiny targets, hover states, drag gestures, double-taps, hold-to-charge, or keyboard/gamepad controls for players | Design for children throwing 8–10 cm sponge balls (`~0.2–0.5 s` flight time): big bold hitboxes `>= 18–26 cm` physical diameter, discrete `WallHitInput (u, v)` impacts ONLY across every menu & mechanic, visual-first zero reading walls, zero cursor reliance |
| Shoehorning twin-stick shooters, d-pad platformers, or drag-and-drop mouse puzzles onto the wall | Build ball-throw-native mechanics only (popping, splashing, feeding, defending, sorting, painting, catching, knocking, rhythm-impact, bowling, piñata, breakout, whack-a-mole, monster-feed, color-splash) |
| Relying on `UiSystem` directly to receive `WallHitInput` clicks | `UiSystem.BeginFrame` reads Mouse/Keyboard/Gamepad only; hit-test `WallHitInput (u, v)` directly in `Simulation/` against huge, generously spaced button rects |
| Placing interactive buttons or mandatory targets in the top 20% of the wall, behind Hub/`ProfilerOverlay` corners, or hiding rules in text tutorials | Keep required buttons & primary targets inside child-height reach (`v ∈ [0.25, 0.92]` in `KindergartenMode`), leave `TopRight` Hub `Menu (ESC)` button & `TopLeft` `ProfilerOverlay` (`480 x 236`) clear, and communicate rules visually with zero reading walls |
| Rendering game UI/sprites on `LayerMask = 1u << 29` or `1u << 30`, or `DepthOrder >= 110` | Keep Game 2D/HUD strictly on `DepthOrder = 100, LayerMask = 1u << 31`; `110 / 1u<<29` is reserved for `SensorHub` overlay and `1000 / 1u<<30` for `ProfilerOverlay` |
| Advancing round timers or scoring hits while `input.RuntimeFlags.IsOverlayOpen` is true | Freeze simulation stepping and ignore `input.Hits` whenever `input.RuntimeFlags.IsOverlayOpen` is true (and check `host.RuntimeFlags` in `ViewSync`/`ExtractRender`) |
| Duplicating cursor toggle, display picker, LiDAR calibration, or Send Feedback UI inside a game | Never duplicate Hub features; rely on `SensorHub`'s permanent overlay and honor `host.RuntimeFlags` |
| Leaking `AudioSystem` clips/voices or custom `ShaderHandle`s on game exit | Explicitly stop/unload every game-owned audio clip/voice/stream and custom shader in `Shutdown(in SensorGameHostContext)` and verify 0-byte native leak delta across Hub switches |
| Skipping `WriteDiagnostics`, allocating GC strings inside it, or spamming/neglecting `LogSystem` | Implement zero-GC `WriteDiagnostics(Span<char>)` + clean high-signal `LogSystem` lifecycle/error logs (no PII, no per-tick spam) — `SensorHub` attaches `WriteDiagnostics()` **plus the full current-session `engine.log` (up to 512 KB)** as a downloadable email attachment on Send Feedback! |
| Putting any personal email address or secret into game files, docs, or diagnostics | Strictly forbidden; use generic non-PII labels only |
| Writing Bring Engine or `SensorGame.Sdk` APIs from memory | Grep `$sdk/src/BringEngine/`, `$sdk/docs/agents/`, and `sdk/SensorGame.Sdk/` first |
| Using classes, `virtual`, interfaces, LINQ, or `$"..."` string interpolation in hot loops | Keep `ISensorGamePlugin` as the thin cold boundary only; use unmanaged structs, `static unsafe` systems, `stackalloc char[]` + `Span<char>.TryWrite`, and 0 GC in `StepFixed`/`ViewSync` |
| Calling SDL3/GPU APIs from `StepFixed`/`ViewSync`/`ExtractRender` or `AssetSystem.Find*` per frame | Keep SDL3/GPU on Main Thread; resolve all asset handles once in `Initialize`/`OnLoad` and cache in `GameViewState` |
| Putting gameplay rules in `src/View/` or using `Random.Shared`/`DateTime.Now`/`MathF` in sim | Keep all rules in `src/Simulation/` with `Fix32`/`DetMath`/`DetRng`, verified by `tests/SimTests/SimTests.csproj` |
| Animating HUD/menu/world text or shaking the projected wall on every ball hit | Keep text strictly static (`TextAnimFlags.None`) unless requested; keep camera trauma rare and subtle (`0.10f–0.20f` on major impacts only) |
| Missing impact feedback on misses | Always spawn an instant visual/audio friendly ripple/spark + soft thud right at `(canvasX, canvasY)` on missed throws so children feel the wall react to every ball |
| Using a placeholder banner, synthetic drawn card, or empty title/startup/game-over screen for `games/<slug>/thumbnail.png` (or skipping `capture_thumbnail.ps1` / `read_file` inspection) | `games/<slug>/thumbnail.png` MUST be a real, distinctive, peak-action `640x360` (16:9) active-gameplay screenshot captured from the running game: put `{ "cmd": "screenshot", "path": "thumbnail" }` at the peak-action moment in `playtest/round.json`, run `powershell -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game <slug>`, and visually inspect `games/<slug>/thumbnail.png` via `read_file` before `scripts/export_game.ps1` |
| Shipping loose `.png`/`.jpg`/`.bmp`/`.tga` files inside `assets/` or `dist/games/<slug>-v<ver>.zip` | Keep source media in `raw_assets/<bundle>/` (and the captured `640x360` gameplay screenshot at `games/<slug>/thumbnail.png`), pack with `BringPacker` into `bundles/<bundle>.bpack`, and verify via `export_game.ps1` (`--verify-no-loose-textures`) |
| Hardcoding static scenes/UI in C# or leaving `.blevel.json` `"objects"` flat | Author `.blevel.json`/`.ui.json`/`.look.json`/`.vfx.json` under `assets/` (adding optional `<GameName>.bproj` if editing in `BringEditor`), and group scene `"objects"` under identity `"kind": "Empty"` parents via `"parentIndex"` |
| Skipping `capture_thumbnail.ps1`, `export_game.ps1`, windowed `SensorHub --playtest-game`, or `read_file` screenshot inspection | Always run the full Final Gate yourself, capture & visually inspect `games/<slug>/thumbnail.png` plus every playtest screenshot via `read_file`, and verify `DRAWS`/`SETPASS`, 0 leaks, `catalog/thumbnails/<slug>.png`, and `catalog/manifest.json` before reporting done |
