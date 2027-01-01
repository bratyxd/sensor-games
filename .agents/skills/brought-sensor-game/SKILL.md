---
name: brought-sensor-game
description: Use when the user gives a game description or idea and wants a complete, playable, verified interactive-wall sensor game (TUIO 1.1 / RPLIDAR / soft-ball throw / wall touch) built from scratch with Brought Engine (TypeScript + Ritmo ECS + PixiJS v8 WebGPU + brought/wall) inside D:\personal\games\sensor-games\games\<slug>\ so SensorHub (Electron 45) can host, fetch, and play it ("make a sensor game", "wall game", "brought sensor game", /brought-sensor-game <description>), not when editing an existing game or working on Brought Engine or SensorHub itself.
---

# Make a Brought Engine Interactive-Wall Sensor Game from a Description

Input: a game description (the skill arguments or the user's message). Output: a complete,
deterministic **Brought Engine** interactive-wall game created inside
`D:\personal\games\sensor-games\games\<slug>\`, powered by `brought/wall` (`WallInput` +
TUIO 1.1 + RPLIDAR + Mouse Test Click), verified with headless Vitest simulation tests and
Playwright visual QA, packaged as a lightweight static `dist-web/` bundle + `game.json` +
real `640×360` 16:9 `thumbnail.png`, and ready to play inside the shared Electron 45
**Sensor Wall Hub (`hub/`)** or publish into `catalog/manifest-brought.json`.

**Fixed local root (non-negotiable):** ALWAYS create, build, and verify every sensor game
inside `D:\personal\games\sensor-games\games\<slug>\` — regardless of `<cwd>`. NEVER run
`git init` inside `games/<slug>/` (the root git repository is `D:\personal\games\sensor-games`).

**Never ask the user anything.** Fill every unspecified detail with an educated
interactive-wall choice (45–90 s joyful classroom round pacing, soft-ball throw rules, big
forgiving targets, art style, procedural/recorded audio, restart flow) and document your
choices under `Assumptions` in `games/<slug>/README.md`.

**Security & Privacy (non-negotiable):** NEVER embed any personal email address, API key,
credential, token, or private user PII in any game file, manifest, comment, test, or
diagnostic payload.

---

## NON-NEGOTIABLE CORE MANDATE: Soft-Ball-Throw-ONLY Wall Gameplay (For Children)

Every sensor game built with this skill runs on a **projected classroom / activity-center
interactive wall** (`~3.0m × 2.0m`, `~60 cm` above the floor) where **1–4+ children throw
soft foam/PU balls (`8–10 cm`) at the wall or slap/touch it**:

1. **ONLY Discrete Wall-Impact / Touch Inputs (`WallSnapshot.pressed`):**
   - Throwing soft balls at the projected wall (producing normalized `(x, y) ∈ [0, 1] × [0, 1]`
     contacts from RPLIDAR, TUIO 1.1 `/tuio/2Dcur`, or dev Mouse Test Click) **IS** the core
     gameplay mechanic — never an afterthought.
2. **ZERO Keyboard / Gamepad / Mouse-Hover / Click-and-Drag / Hold-to-Charge Player UX:**
   - **Every player interaction** — starting the game, picking modes/difficulty, toggling
     Kids Mode, triggering power-ups, playing every mechanic, and hitting **Play Again** —
     MUST work 100% by throwing soft balls at huge on-wall hit targets.
   - NEVER require hover states, cursor tracking, drag-and-drop, swipe gestures, double-taps,
     hold-to-charge, right-click, or keyboard/controller controls for players. (Optional
     Space/Enter fallback on Title/RoundOver is fine for staff desktop testing only.)
   - Keyboard and mouse belong strictly to adult staff via `SensorHub`'s `ESC` overlay.
3. **Child Ergonomics & Multi-Ball Simultaneous Play (`1–4+` Kids):**
   - **Consume EVERY hit in `snapshot.pressed` every tick** — NEVER `break` after the first
     hit! Multiple children throw simultaneously; `brought/wall`'s `WallInput` buffers fast
     sub-frame `down`+`up` soft-ball impacts (`<16.6 ms`) so no bounce is ever dropped.
   - **Big, Bold Targets & Flight-Time Forgiveness (`>= 18–26 cm` physical diameter):**
     Account for `~0.2–0.5 s` ball flight time and real child aim. Make hitboxes generous
     (e.g., visual diameter `~0.92×` circular hitbox in physical `3:2` aspect space so rim
     grazes count across `16:9`, `3:2`, and `4:3` projectors!).
   - **Kindergarten / Kids Mode Reach (`v ∈ [0.25, 0.92]`):** Honor SensorHub's `kidsMode`
     flag AND include a wall-hittable `KIDS MODE` toggle on Title. In Kids Mode keep targets
     in the lower 75% reach band (`v ∈ [0.28, 0.90]`), enlarge hit radii (`~1.25×`), extend
     lifetimes (`~1.35×`), and slow moving targets.
   - **Immediate Impact-Point Gratification:** EVERY throw `(x, y)` — **both hits AND
     misses** — MUST immediately spawn visual + audio feedback right at the impact spot
     (juicy burst/pop/sparks on hit; friendly ripple + soft thud on miss).
   - **Visual-First, Zero Reading Walls:** Young children may not read — communicate via
     bold silhouettes, clear icons, strong projector contrast, and joyful arcade loops.
4. **Ball-Throw-Native Genres Only:**
   - **BUILD:** target popping, splashing, feeding monsters, defending a castle, sorting,
     painting, catching, rhythm-impact targets, physics bowling, piñata smashing, brick-bash,
     whack-a-mole, color-splash, cooperative or split-wall relays.
   - **FORBID:** twin-stick shooters, directional d-pad platformers, drag-and-drop mouse
     puzzles, hover-tooltip UIs, or hold-to-charge mechanics.

---

## Brought Engine + `brought/wall` Architecture

### 1. Package Setup (`games/<slug>/`)

Link local Brought Engine 4 levels up (`games/<slug>` -> `games` -> `sensor-games` -> `games` -> `personal` -> `engines/brought`):

```json
{
  "name": "@sensor-games/<slug>",
  "version": "0.1.0",
  "private": true,
  "type": "module",
  "scripts": {
    "dev": "vite",
    "build": "vite build",
    "typecheck": "tsc --noEmit",
    "test": "vitest run",
    "check": "pnpm run typecheck && pnpm run test"
  },
  "dependencies": {
    "brought": "file:../../../../engines/brought"
  }
}
```

- Add `games/<slug>/pnpm-workspace.yaml` with `nodeLinker: hoisted`.
- `vite.config.ts` MUST use `broughtViteConfig({ base: './', outDir: 'dist-web' })` so all
  asset URLs are strictly relative (`./assets/...`) and run cleanly under both Electron's
  `brought://game-<slug>/index.html` scheme and standalone browser previews.
- Add `games/<slug>/game.json`:

```json
{
  "id": "<slug>",
  "title": "<Display Title>",
  "version": "0.1.0",
  "engine": "brought",
  "entry": "dist-web/index.html",
  "thumbnail": "thumbnail.png",
  "minHubVersion": "0.3.0",
  "author": "Sensor Games Studio",
  "tags": ["arcade", "co-op", "kindergarten-friendly"],
  "description": "Short 1-sentence interactive-wall game description."
}
```

### 2. Strict Headless Simulation (`src/sim/`) vs. View (`src/view/`)

- **`src/sim/` (100% pure deterministic TypeScript):**
  - Allowed Brought imports: `brought/core`, `brought/wall` (types / `WallSnapshot` /
    `wallToStage`), `brought/physics2d`, `brought/physics3d`.
  - **FORBIDDEN in `src/sim/`:** `brought/render`, `brought/audio`, `brought/electron`,
    `pixi.js`, `@pixi/sound`, `window`, `document`, `Date.now()`, `Math.random()`.
  - Drive simulation at fixed `60 Hz` using deterministic seeded PRNG (`Random` / xorshift32).
  - Iterate ALL `snapshot.pressed` hits every tick (ignoring hits and freezing round timers /
    spawns whenever `overlayOpen === true`).
  - Never branch gameplay rules on `point.source` (`'tuio' | 'lidar' | 'pointer' | 'touch' | 'sim'`)
    — all sensors share the exact same gameplay path!
- **`src/view/` (PixiJS v8 WebGPU-first + Audio):**
  - Initialize via `createBroughtRenderer()` (`preference: ['webgpu', 'webgl']`, never
    `'canvas'`), VSync-locked `requestAnimationFrame` + fixed-step accumulator, responsive
    full-viewport sizing across `16:9`, `3:2`, and `4:3` projectors.
  - Initialize audio via `createBroughtAudioService({ disableAutoPause: true })` (plus
    `createProceduralSfx()` if needed). `SensorHub` launches Chromium with
    `--autoplay-policy=no-user-gesture-required` so classroom wall audio plays immediately!
  - Apply `soundEnabled` and `masterVolume` from `sensorhub:host-state` directly to the
    game's audio master bus (`audio.setMuted('master', !soundEnabled)` and
    `audio.setVolume('master', masterVolume)`).
  - Keep HUD counters static (no bouncing/pulsing text loops), and leave the top-right corner
    clear (`~140×50 px`) so `SensorHub`'s permanent `Menu (ESC)` pill never overlaps game HUD.
  - Never open COM ports, never talk to `LidarBridge.exe` directly, and never duplicate
    `SensorHub`'s cursor, display, calibration, or feedback UI.

### 3. Wiring `WallInput` + SensorHub Iframe Protocol (`src/main.ts`)

Every game runs BOTH inside `SensorHub` (`<iframe src="brought://game-<slug>/index.html">`)
AND standalone in a browser for fast dev/Playwright verification:

```ts
import { WallInput } from 'brought/wall';

const wallInput = WallInput.create({ clampCoords: true });
wallInput.attachPostMessage(window);

// Optional browser dev TUIO WS relay (?tuioWs=ws://127.0.0.1:3334)
const tuioWsUrl = new URLSearchParams(window.location.search).get('tuioWs');
if (tuioWsUrl) {
  wallInput.attachTuioWebSocket(tuioWsUrl);
}

// Standalone: pointer fallback enabled by default; embedded in SensorHub: controlled by mouseTestEnabled
const isEmbedded = window.parent !== window;
const pointerHandle = wallInput.attachPointerFallback(canvas, {
  enabled: !isEmbedded,
  blurTarget: window,
});
```

Implement the exact SensorHub `postMessage` handshake:

1. **On mount (Child -> Parent):**
   ```ts
   window.parent.postMessage(
     { type: 'sensorhub:child-ready', appId: '<slug>', version: '0.1.0' },
     '*',
   );
   ```
2. **Handle `sensorhub:host-state` (Parent -> Child):**
   Receives `{ type: 'sensorhub:host-state', overlayOpen, soundEnabled, masterVolume, mouseTestEnabled, kidsMode, debugOverlayEnabled, showCrosshairs, cursorVisible }`.
   - Pause/freeze simulation and ignore hits while `overlayOpen === true`.
   - Update `pointerHandle.setEnabled(Boolean(msg.mouseTestEnabled))`.
   - Apply `soundEnabled` & `masterVolume` to `AudioService`.
   - Sync `kidsMode` into simulation state.
3. **Handle `sensorhub:command` (Parent -> Child):**
   - `command === 'get-diagnostics'` -> reply to `window.parent` with:
     ```ts
     window.parent.postMessage(
       {
         type: 'sensorhub:diagnostics',
         appId: '<slug>',
         summary: { phase, score, bestScore, hits, kidsMode, timeRemaining },
         state: { /* non-PII diagnostic snapshot */ },
       },
       '*',
     );
     ```
   - `command === 'reset'` -> return cleanly to Title / reset active round.
4. **Echo local pointer hits when embedded (`Child -> Parent`):**
   When `isEmbedded && pointerHandle.isEnabled()`, echo `{ type: 'sensorhub:hit-echo', u, v, source: 'pointer' }` on canvas `pointerdown` so `SensorHub`'s transparent debug overlay draws cyan click rings.

---

## Verification & Export Checklist

1. **Tier 1 Headless Simulation Tests (`games/<slug>/tests/*.test.ts`):**
   - Use `WallInput.scripted(timeline)` from `brought/wall` — ZERO browser/DOM imports!
   - Test determinism (identical inputs & seed produce identical final state hash).
   - Test simultaneous multi-ball hits (`2–4+` hits on the exact same tick from `'tuio'`,
     `'lidar'`, and `'pointer'`).
   - Test Kids Mode bounds (`v ∈ [0.28, 0.90]`), enlarged radii, and extended lifetimes.
   - Test `overlayOpen === true` completely freezes round timer/spawns and ignores hits.
   - Test aspect-ratio hitbox/visual parity across `16:9`, `3:2`, and `4:3`.
   - Test full wall-hittable flow: `Title -> Playing -> RoundOver -> Play Again`.
2. **Build & Typecheck:**
   - Run `pnpm install`, `pnpm run typecheck`, `pnpm test`, and `pnpm run build` inside
     `games/<slug>/`, producing `games/<slug>/dist-web/index.html`.
3. **Tier 2 Playwright Visual QA + Real 16:9 `thumbnail.png`:**
   - Serve `games/<slug>/dist-web/` locally, launch headless Chromium with WebGPU flags,
     assert 0 console/page/network errors, play from Title -> Playing -> pop/hit targets,
     and capture a crisp, distinctive `640×360` peak-action gameplay screenshot saved to BOTH
     `games/<slug>/thumbnail.png` and `games/<slug>/public/thumbnail.png` (and copy to
     `catalog/thumbnails/<slug>.png` when publishing).
   - Visually inspect every screenshot with `read_file` before finishing.
4. **Catalog & Packaging:**
   - Zip `game.json`, `thumbnail.png`, and `dist-web/**`, compute SHA-256, and update
     `catalog/manifest-brought.json` (never break legacy `catalog/manifest.json`).
   - Test launching inside `hub/` (`pnpm start -- --windowed --launch-game <slug>`).
