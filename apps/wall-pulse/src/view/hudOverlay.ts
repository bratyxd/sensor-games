/**
 * Sleek high-contrast neon HUD, 4-Step Syncing Wizard modals/overlays,
 * full-screen 12px pulsing gold edge glow, and 9-row ESC Menu.
 */
import {
  BG_CAPTURE_TARGET_REVS,
  MOUNT_BOTTOM,
  MOUNT_LEFT,
  MOUNT_RIGHT,
  MOUNT_TOP,
  getAlignTarget1,
  getAlignTarget2,
  isSideMount,
  mountSideLabel,
  mountSideUpper,
  type MountSide,
  type WallPulseState,
  type WallPulseUiAction,
} from '../sim/index.ts';

export interface WallPulseHud {
  sync(state: WallPulseState): void;
  dispose(): void;
}

const HUD_STYLES = `
  .wp-hud {
    position: absolute;
    inset: 0;
    pointer-events: none;
    font-family: 'Segoe UI', 'Inter', system-ui, -apple-system, sans-serif;
    color: #eef6ff;
  }

  .wp-glass {
    background: linear-gradient(180deg, rgba(11, 20, 36, 0.92), rgba(7, 13, 24, 0.94));
    border: 1px solid rgba(56, 221, 248, 0.34);
    border-radius: 12px;
    box-shadow:
      0 10px 30px rgba(0, 0, 0, 0.45),
      inset 0 1px 0 rgba(125, 211, 252, 0.16);
    backdrop-filter: blur(10px);
  }

  /* Top-Left Status Card */
  .wp-status-card {
    position: absolute;
    top: 14px;
    left: 16px;
    padding: 9px 14px;
    display: flex;
    flex-direction: column;
    gap: 5px;
    pointer-events: auto;
  }

  .wp-status-row {
    display: flex;
    align-items: center;
    gap: 12px;
    flex-wrap: nowrap;
  }

  .wp-brand {
    font-size: 16px;
    font-weight: 800;
    letter-spacing: 0.12em;
    color: #38ddf8;
    text-shadow: 0 0 12px rgba(56, 221, 248, 0.45);
  }

  .wp-hits {
    font-size: 15px;
    font-weight: 700;
    letter-spacing: 0.05em;
    color: #ffd63d;
    font-variant-numeric: tabular-nums;
  }

  .wp-badge {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    font-size: 12px;
    font-weight: 600;
    letter-spacing: 0.04em;
    color: #a9c0d8;
    padding: 2px 9px;
    border-radius: 999px;
    background: rgba(15, 26, 46, 0.85);
    border: 1px solid rgba(100, 140, 180, 0.28);
    white-space: nowrap;
    flex-shrink: 0;
  }

  .wp-badge--live {
    color: #46ffbe;
    border-color: rgba(70, 255, 190, 0.45);
    background: rgba(10, 44, 38, 0.72);
  }

  .wp-badge--tuio {
    color: #f07dff;
    border-color: rgba(217, 70, 239, 0.55);
    background: rgba(54, 14, 66, 0.72);
  }

  .wp-badge-dot {
    width: 7px;
    height: 7px;
    border-radius: 50%;
    background: #647b96;
  }

  .wp-badge--live .wp-badge-dot {
    background: #34f5b8;
    box-shadow: 0 0 8px #34f5b8;
  }

  .wp-badge--tuio .wp-badge-dot {
    background: #d946ef;
    box-shadow: 0 0 8px #d946ef;
  }

  .wp-menu-hint-btn {
    appearance: none;
    border: 1px solid rgba(56, 221, 248, 0.35);
    background: rgba(14, 34, 56, 0.75);
    color: #5ee6ff;
    font-size: 12px;
    font-weight: 700;
    letter-spacing: 0.06em;
    padding: 2px 9px;
    border-radius: 7px;
    cursor: pointer;
    transition: background 0.14s ease, border-color 0.14s ease;
  }

  .wp-menu-hint-btn:hover {
    background: rgba(28, 72, 108, 0.9);
    border-color: rgba(103, 232, 249, 0.75);
  }

  /* Top-Right Sync Hint Pill */
  .wp-sync-pill {
    position: absolute;
    top: 14px;
    right: 16px;
    padding: 10px 18px;
    font-size: 15px;
    font-weight: 700;
    letter-spacing: 0.03em;
    color: #5ef0ff;
    border-color: rgba(56, 221, 248, 0.48);
    pointer-events: auto;
    cursor: pointer;
    transition: transform 0.12s ease, border-color 0.15s ease, box-shadow 0.15s ease;
  }

  .wp-sync-pill:hover {
    border-color: rgba(110, 238, 255, 0.85);
    box-shadow: 0 0 18px rgba(56, 221, 248, 0.35);
  }

  .wp-sync-pill--amber {
    color: #ffe066;
    border-color: rgba(255, 189, 56, 0.65);
    box-shadow: 0 0 18px rgba(255, 189, 56, 0.25);
  }

  .wp-sync-pill--mint {
    color: #46ffbe;
    border-color: rgba(52, 245, 184, 0.65);
    box-shadow: 0 0 18px rgba(52, 245, 184, 0.25);
  }

  /* Bottom-Left Status / Wizard / Confirmation Strip */
  .wp-bottom-bar {
    position: absolute;
    left: 16px;
    bottom: 16px;
    max-width: calc(100% - 32px);
    padding: 10px 16px;
    display: flex;
    align-items: center;
    gap: 14px;
    font-size: 13px;
    font-weight: 700;
    letter-spacing: 0.03em;
    color: #66f0d8;
    pointer-events: none;
  }

  .wp-bottom-bar--amber {
    color: #ffe066;
    border-color: rgba(255, 189, 56, 0.58);
  }

  .wp-bottom-bar--mint {
    color: #46ffbe;
    border-color: rgba(52, 245, 184, 0.68);
    box-shadow: 0 0 24px rgba(52, 245, 184, 0.28);
  }

  .wp-bottom-bar--warn {
    color: #ff8e47;
    border-color: rgba(255, 120, 60, 0.65);
  }

  .wp-mini-progress {
    width: 140px;
    height: 8px;
    border-radius: 999px;
    background: rgba(255, 255, 255, 0.12);
    overflow: hidden;
    flex-shrink: 0;
  }

  .wp-mini-progress-fill {
    height: 100%;
    width: 0%;
    background: linear-gradient(90deg, #ffb82e, #ffe066);
    transition: width 0.1s linear;
  }

  /* Full-Screen 12px Pulsing Gold Edge Glow (Step 1 ChooseMount) */
  @keyframes wpEdgePulse {
    0%, 100% {
      opacity: 0.78;
      filter: brightness(1);
    }
    50% {
      opacity: 1;
      filter: brightness(1.18);
    }
  }

  .wp-edge-glow {
    position: absolute;
    background: linear-gradient(90deg, #ffbf24, #ffe666, #ffbf24);
    box-shadow: 0 0 24px 6px rgba(255, 212, 60, 0.85);
    animation: wpEdgePulse 1.35s ease-in-out infinite;
    pointer-events: none;
    z-index: 40;
  }

  .wp-edge-glow--top {
    top: 0;
    left: 0;
    right: 0;
    height: 12px;
  }

  .wp-edge-glow--bottom {
    bottom: 0;
    left: 0;
    right: 0;
    height: 12px;
  }

  .wp-edge-glow--left {
    top: 0;
    bottom: 0;
    left: 0;
    width: 12px;
    background: linear-gradient(180deg, #ffbf24, #ffe666, #ffbf24);
  }

  .wp-edge-glow--right {
    top: 0;
    bottom: 0;
    right: 0;
    width: 12px;
    background: linear-gradient(180deg, #ffbf24, #ffe666, #ffbf24);
  }

  /* Step 1 ChooseMount Modal */
  .wp-modal-backdrop {
    position: absolute;
    inset: 0;
    background: rgba(5, 9, 18, 0.68);
    display: flex;
    align-items: center;
    justify-content: center;
    pointer-events: auto;
    z-index: 30;
  }

  .wp-mount-card {
    width: min(748px, calc(100vw - 48px));
    padding: 20px 26px 18px;
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 15px;
    border-color: rgba(56, 221, 248, 0.48);
  }

  .wp-modal-header {
    width: 100%;
    padding: 10px 16px;
    border-radius: 9px;
    background: linear-gradient(90deg, rgba(14, 54, 88, 0.92), rgba(11, 36, 62, 0.88));
    border: 1px solid rgba(56, 221, 248, 0.35);
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
  }

  .wp-modal-title {
    font-size: 16px;
    font-weight: 800;
    letter-spacing: 0.06em;
    color: #f4f9ff;
    white-space: nowrap;
  }

  .wp-modal-subtitle {
    font-size: 15px;
    font-weight: 500;
    color: #d6e7f8;
    text-align: center;
  }

  .wp-mount-mid-row {
    display: flex;
    align-items: center;
    justify-content: center;
    gap: 18px;
  }

  .wp-mount-btn {
    appearance: none;
    border: 1.5px solid rgba(72, 130, 178, 0.55);
    background: rgba(16, 28, 46, 0.95);
    color: #eaf4ff;
    border-radius: 10px;
    font-size: 16px;
    font-weight: 800;
    letter-spacing: 0.07em;
    cursor: pointer;
    transition: transform 0.1s ease, background 0.12s ease, border-color 0.12s ease, box-shadow 0.12s ease;
  }

  .wp-mount-btn--horiz {
    width: 224px;
    height: 46px;
  }

  .wp-mount-btn--vert {
    width: 170px;
    height: 66px;
  }

  .wp-mount-btn:hover {
    background: rgba(32, 82, 118, 0.96);
    border-color: rgba(120, 225, 255, 0.85);
  }

  .wp-mount-btn--selected {
    background: linear-gradient(180deg, rgba(34, 108, 152, 0.98), rgba(22, 74, 112, 0.98));
    border-color: #ffd63d;
    color: #fff27a;
    box-shadow: 0 0 20px rgba(255, 214, 61, 0.32);
  }

  .wp-wall-preview {
    position: relative;
    width: 256px;
    height: 152px;
    border-radius: 10px;
    background: linear-gradient(180deg, rgba(12, 24, 42, 0.96), rgba(8, 16, 30, 0.98));
    border: 1px solid rgba(86, 146, 196, 0.42);
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    gap: 6px;
    padding: 14px;
  }

  .wp-preview-edge {
    position: absolute;
    border-radius: 999px;
    background: rgba(56, 84, 118, 0.45);
    transition: background 0.12s ease, box-shadow 0.12s ease;
  }

  .wp-preview-edge--top {
    top: 6px;
    left: 16px;
    right: 16px;
    height: 7px;
  }

  .wp-preview-edge--bottom {
    bottom: 6px;
    left: 16px;
    right: 16px;
    height: 7px;
  }

  .wp-preview-edge--left {
    left: 6px;
    top: 16px;
    bottom: 16px;
    width: 7px;
  }

  .wp-preview-edge--right {
    right: 6px;
    top: 16px;
    bottom: 16px;
    width: 7px;
  }

  .wp-preview-edge--active {
    background: #ffd63d;
    box-shadow: 0 0 14px rgba(255, 214, 61, 0.9);
  }

  .wp-preview-heading {
    font-size: 11px;
    font-weight: 700;
    letter-spacing: 0.12em;
    color: #88b4d8;
  }

  .wp-preview-side {
    font-size: 14px;
    font-weight: 800;
    letter-spacing: 0.05em;
    color: #ffe26a;
  }

  .wp-preview-targets {
    font-size: 12px;
    font-weight: 700;
    letter-spacing: 0.05em;
    color: #66ecff;
  }

  .wp-modal-footer {
    font-size: 12px;
    font-weight: 600;
    letter-spacing: 0.03em;
    color: #93b0cb;
    text-align: center;
  }

  /* Step 2 Background Capture Card */
  .wp-step2-card {
    position: absolute;
    left: 50%;
    top: 50%;
    transform: translate(-50%, -50%);
    width: min(560px, calc(100vw - 48px));
    padding: 22px 26px;
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 14px;
    border-color: rgba(255, 189, 56, 0.62);
    pointer-events: auto;
    z-index: 25;
  }

  .wp-step2-pill {
    font-size: 12px;
    font-weight: 800;
    letter-spacing: 0.1em;
    padding: 4px 12px;
    border-radius: 999px;
    background: rgba(255, 189, 56, 0.16);
    border: 1px solid rgba(255, 189, 56, 0.62);
    color: #ffe066;
  }

  .wp-step2-title {
    font-size: 20px;
    font-weight: 800;
    color: #f6fbff;
    text-align: center;
  }

  .wp-step2-desc {
    font-size: 14px;
    color: #bdd4ea;
    text-align: center;
    line-height: 1.45;
  }

  .wp-step2-progress-wrap {
    width: 100%;
    display: flex;
    flex-direction: column;
    gap: 6px;
  }

  .wp-step2-progress-track {
    width: 100%;
    height: 14px;
    border-radius: 999px;
    background: rgba(255, 255, 255, 0.1);
    border: 1px solid rgba(255, 189, 56, 0.32);
    overflow: hidden;
  }

  .wp-step2-progress-fill {
    height: 100%;
    width: 0%;
    background: linear-gradient(90deg, #ff9f1c, #ffe066);
    box-shadow: 0 0 14px rgba(255, 214, 61, 0.65);
    transition: width 0.08s linear;
  }

  .wp-step2-progress-label {
    font-size: 13px;
    font-weight: 700;
    color: #ffe066;
    text-align: center;
    font-variant-numeric: tabular-nums;
  }

  .wp-btn-row {
    display: flex;
    align-items: center;
    justify-content: center;
    gap: 12px;
    flex-wrap: wrap;
  }

  .wp-action-btn {
    appearance: none;
    padding: 9px 18px;
    border-radius: 9px;
    font-size: 13px;
    font-weight: 800;
    letter-spacing: 0.05em;
    white-space: nowrap;
    cursor: pointer;
    border: 1.5px solid rgba(56, 221, 248, 0.55);
    background: rgba(16, 46, 74, 0.92);
    color: #eef8ff;
    transition: background 0.12s ease, border-color 0.12s ease;
  }

  .wp-action-btn:hover {
    background: rgba(28, 76, 114, 0.96);
    border-color: #70ecff;
  }

  .wp-action-btn--primary {
    border-color: #ffd63d;
    background: linear-gradient(180deg, rgba(168, 116, 16, 0.95), rgba(124, 82, 10, 0.95));
    color: #fff9d6;
  }

  .wp-action-btn--primary:hover {
    background: linear-gradient(180deg, rgba(202, 142, 22, 0.98), rgba(146, 98, 14, 0.98));
  }

  .wp-action-btn--save {
    border-color: #34f5b8;
    background: linear-gradient(180deg, rgba(16, 118, 86, 0.95), rgba(10, 86, 62, 0.95));
    color: #e8fff7;
  }

  .wp-action-btn--save:hover {
    background: linear-gradient(180deg, rgba(22, 146, 106, 0.98), rgba(14, 106, 76, 0.98));
  }

  .wp-action-btn--subtle {
    border-color: rgba(120, 150, 182, 0.42);
    background: rgba(16, 26, 42, 0.88);
    color: #bfd3e8;
  }

  /* Step 3 On-Target Floating Badges */
  .wp-target-badge {
    position: absolute;
    transform: translate(-50%, 0);
    padding: 6px 14px;
    border-radius: 999px;
    font-size: 13px;
    font-weight: 800;
    letter-spacing: 0.05em;
    white-space: nowrap;
    background: rgba(10, 18, 34, 0.9);
    border: 1.5px solid rgba(255, 214, 61, 0.82);
    color: #ffe678;
    box-shadow: 0 4px 18px rgba(0, 0, 0, 0.55);
    pointer-events: none;
  }

  .wp-target-badge--locking {
    border-color: rgba(52, 245, 184, 0.9);
    color: #5effc8;
  }

  .wp-target-badge--locked {
    border-color: rgba(52, 245, 184, 0.72);
    color: #46ffbe;
    font-size: 12px;
  }

  /* Step 4 FineTune Compact Action Pill (nested cleanly beneath Top-Right Sync Pill) */
  .wp-finetune-pill {
    position: absolute;
    top: 62px;
    right: 16px;
    padding: 7px 12px;
    display: flex;
    align-items: center;
    gap: 9px;
    border-color: rgba(52, 245, 184, 0.58);
    pointer-events: auto;
    white-space: nowrap;
    z-index: 20;
  }

  .wp-finetune-dims {
    font-size: 13px;
    font-weight: 800;
    color: #46ffbe;
    letter-spacing: 0.04em;
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
  }

  .wp-finetune-btn {
    padding: 5px 11px;
    font-size: 12px;
    white-space: nowrap;
  }

  /* Full 9-Row ESC Menu */
  .wp-menu-backdrop {
    position: absolute;
    inset: 0;
    background: rgba(5, 9, 18, 0.72);
    display: flex;
    align-items: center;
    justify-content: flex-start;
    padding-left: min(110px, 7vw);
    pointer-events: auto;
    z-index: 35;
  }

  .wp-menu-card {
    width: min(590px, calc(100vw - 48px));
    padding: 18px 22px 15px;
    display: flex;
    flex-direction: column;
    gap: 9px;
    border-color: rgba(56, 221, 248, 0.45);
  }

  .wp-menu-rows {
    display: flex;
    flex-direction: column;
    gap: 5px;
  }

  .wp-menu-row {
    width: 100%;
    height: 39px;
    padding: 0 14px;
    border-radius: 8px;
    border: 1px solid rgba(56, 98, 138, 0.35);
    background: rgba(16, 26, 44, 0.82);
    color: #dceaf7;
    display: flex;
    align-items: center;
    justify-content: space-between;
    font-size: 14px;
    font-weight: 700;
    cursor: pointer;
    transition: background 0.1s ease, border-color 0.1s ease;
  }

  .wp-menu-row:hover {
    background: rgba(24, 58, 92, 0.88);
  }

  .wp-menu-row--selected {
    background: linear-gradient(90deg, rgba(24, 96, 144, 0.96), rgba(18, 72, 114, 0.92));
    border-color: rgba(102, 232, 255, 0.85);
    color: #ffffff;
  }

  .wp-menu-row--quit {
    color: #ff8e8e;
  }

  .wp-menu-row--quit.wp-menu-row--selected {
    background: linear-gradient(90deg, rgba(148, 36, 52, 0.96), rgba(112, 24, 38, 0.92));
    border-color: rgba(255, 132, 142, 0.85);
    color: #fff2f2;
  }

  .wp-menu-val {
    color: #56e2ff;
    font-weight: 800;
    letter-spacing: 0.04em;
  }

  .wp-menu-row--selected .wp-menu-val {
    color: #ffe878;
  }

  .wp-menu-row--quit .wp-menu-val {
    color: #ff9c9c;
  }

  .wp-hidden {
    display: none !important;
  }
`;

function formatLidarShort(state: WallPulseState): { readonly text: string; readonly live: boolean } {
  if (state.lidarConnected) {
    const portLabel = state.lidarResolvedPort ?? state.lidarPort;
    return { text: `LIDAR: ${portLabel} LIVE`, live: true };
  }
  return {
    text: state.mouseTestEnabled ? 'LIDAR: OFFLINE (MOUSE ON)' : 'LIDAR: OFFLINE',
    live: false,
  };
}

function formatTuioShort(state: WallPulseState): { readonly text: string; readonly live: boolean } {
  if (!state.tuioEnabled) {
    return { text: 'TUIO: OFF', live: false };
  }
  const active =
    state.tuioConnected ||
    state.tuioPackets > 0 ||
    state.tuioRecentActivityTimerSec > 0;
  if (active) {
    return { text: `TUIO: LIVE (:${state.tuioPort})`, live: true };
  }
  return { text: `TUIO: :${state.tuioPort}`, live: false };
}

function formatMenuRowValue(state: WallPulseState, row: number): string {
  switch (row) {
    case 0:
      return 'ESC / ENTER';
    case 1:
      return 'O / ENTER';
    case 2:
      return mountSideLabel(state.calibration.mountSide);
    case 3:
      if (state.standaloneBgActive || state.lidarBgCapturing) {
        if (state.bgCountdownSec > 0) {
          return `STEP BACK ${Math.max(1, Math.min(3, Math.ceil(state.bgCountdownSec)))}s`;
        }
        const revs = Math.round(state.lidarBgProgress * BG_CAPTURE_TARGET_REVS);
        return `CAPTURING ${revs}/${BG_CAPTURE_TARGET_REVS}`;
      }
      if (!state.lidarConnected) {
        if (state.statusBannerKind === 'no_lidar' && state.statusBannerTimerSec > 0) {
          return 'NO LIDAR!';
        }
        return state.lidarBgCaptured ? 'READY (NO LIDAR)' : 'NO LIDAR';
      }
      return state.lidarBgCaptured ? 'READY (ENTER)' : 'ENTER';
    case 4:
      return state.debugOverlay ? 'ON' : 'OFF';
    case 5:
      return state.mouseTestEnabled ? 'ON' : 'OFF';
    case 6:
      return state.lidarPort || 'AUTO';
    case 7:
      return state.soundEnabled ? 'ON' : 'OFF';
    case 8:
      return 'ENTER';
    default:
      return '';
  }
}

export function createWallPulseHud(
  root: HTMLElement,
  dispatchUiAction: (action: WallPulseUiAction) => void,
): WallPulseHud {
  const styleEl = document.createElement('style');
  styleEl.textContent = HUD_STYLES;
  document.head.appendChild(styleEl);

  const container = document.createElement('div');
  container.className = 'wp-hud';
  container.innerHTML = `
    <!-- Top-Left Status Card -->
    <div class="wp-glass wp-status-card" data-testid="hud-status-card">
      <div class="wp-status-row">
        <span class="wp-brand">WALLPULSE</span>
        <span class="wp-hits" data-testid="hud-hits">HITS: 0</span>
      </div>
      <div class="wp-status-row">
        <span class="wp-badge" data-testid="badge-lidar">
          <span class="wp-badge-dot"></span>
          <span data-role="lidar-text">LIDAR: OFFLINE (MOUSE ON)</span>
        </span>
        <span class="wp-badge" data-testid="badge-tuio">
          <span class="wp-badge-dot"></span>
          <span data-role="tuio-text">TUIO: :3333</span>
        </span>
        <button type="button" class="wp-menu-hint-btn" data-testid="btn-open-menu">[ESC] MENU</button>
      </div>
    </div>

    <!-- Top-Right Sync Hint Pill -->
    <button type="button" class="wp-glass wp-sync-pill" data-testid="hud-sync-pill">
      Press O to start syncing
    </button>

    <!-- Bottom-Left Wizard / Debug / 3s Confirmation Strip -->
    <div class="wp-glass wp-bottom-bar wp-hidden" data-testid="hud-bottom-bar">
      <span data-role="bottom-text"></span>
      <div class="wp-mini-progress wp-hidden" data-role="bottom-progress-wrap">
        <div class="wp-mini-progress-fill" data-role="bottom-progress-fill"></div>
      </div>
    </div>

    <!-- Full-Screen 12px Pulsing Gold Edge Glow Bars (Step 1) -->
    <div class="wp-edge-glow wp-edge-glow--top wp-hidden" data-testid="edge-glow-top"></div>
    <div class="wp-edge-glow wp-edge-glow--bottom wp-hidden" data-testid="edge-glow-bottom"></div>
    <div class="wp-edge-glow wp-edge-glow--left wp-hidden" data-testid="edge-glow-left"></div>
    <div class="wp-edge-glow wp-edge-glow--right wp-hidden" data-testid="edge-glow-right"></div>

    <!-- Step 1: Choose Sensor Mount Modal -->
    <div class="wp-modal-backdrop wp-hidden" data-testid="step1-modal">
      <div class="wp-glass wp-mount-card">
        <div class="wp-modal-header">
          <span class="wp-modal-title">SYNC WALL &nbsp;—&nbsp; STEP 1/4: SENSOR MOUNT</span>
          <span class="wp-badge" data-role="step1-lidar-badge">
            <span class="wp-badge-dot"></span>
            <span data-role="step1-lidar-text">LIDAR: OFFLINE</span>
          </span>
        </div>
        <div class="wp-modal-subtitle">Which edge of the wall is the LiDAR sensor mounted on?</div>

        <button type="button" class="wp-mount-btn wp-mount-btn--horiz" data-mount="0" data-testid="btn-mount-top">[1] &nbsp;TOP</button>

        <div class="wp-mount-mid-row">
          <button type="button" class="wp-mount-btn wp-mount-btn--vert" data-mount="2" data-testid="btn-mount-left">[3] &nbsp;LEFT</button>

          <div class="wp-wall-preview" data-testid="mount-wall-preview">
            <div class="wp-preview-edge wp-preview-edge--top" data-preview-edge="0"></div>
            <div class="wp-preview-edge wp-preview-edge--bottom" data-preview-edge="1"></div>
            <div class="wp-preview-edge wp-preview-edge--left" data-preview-edge="2"></div>
            <div class="wp-preview-edge wp-preview-edge--right" data-preview-edge="3"></div>
            <span class="wp-preview-heading">PROJECTION WALL</span>
            <span class="wp-preview-side" data-testid="preview-side-label">SENSOR: TOP EDGE</span>
            <span class="wp-preview-targets" data-testid="preview-targets-label">2-PT: LEFT -&gt; RIGHT</span>
          </div>

          <button type="button" class="wp-mount-btn wp-mount-btn--vert" data-mount="3" data-testid="btn-mount-right">[4] &nbsp;RIGHT</button>
        </div>

        <button type="button" class="wp-mount-btn wp-mount-btn--horiz" data-mount="1" data-testid="btn-mount-bottom">[2] &nbsp;BOTTOM</button>

        <div class="wp-modal-footer">
          CLICK a side &nbsp;•&nbsp; 1/2/3/4 or T/B/L/R &nbsp;•&nbsp; ARROWS / WASD + ENTER &nbsp;•&nbsp; ESC Cancel
        </div>
      </div>
    </div>

    <!-- Step 2: Background Capture / Offline Test Mode Card -->
    <div class="wp-glass wp-step2-card wp-hidden" data-testid="step2-card">
      <div class="wp-step2-pill" data-testid="step2-badge">STEP 2/4 • BACKGROUND BASELINE</div>
      <div class="wp-step2-title" data-testid="step2-title">LIDAR OFFLINE — TEST MODE</div>
      <div class="wp-step2-desc" data-testid="step2-desc"></div>
      <div class="wp-step2-progress-wrap wp-hidden" data-role="step2-progress-wrap">
        <div class="wp-step2-progress-track">
          <div class="wp-step2-progress-fill" data-role="step2-progress-fill"></div>
        </div>
        <div class="wp-step2-progress-label" data-role="step2-progress-label">0 / 20 revs (0%)</div>
      </div>
      <div class="wp-btn-row">
        <button type="button" class="wp-action-btn wp-action-btn--primary" data-testid="btn-step2-primary">Continue to Step 3 (ENTER)</button>
        <button type="button" class="wp-action-btn wp-action-btn--subtle" data-testid="btn-step2-back">← Change Mount (BACKSPACE)</button>
      </div>
    </div>

    <!-- Step 3: On-Target Floating Badges -->
    <div class="wp-target-badge wp-hidden" data-testid="step3-target-badge"></div>
    <div class="wp-target-badge wp-target-badge--locked wp-hidden" data-testid="step3-locked-badge">POINT 1 LOCKED ✓</div>

    <!-- Step 4: Compact FineTune Action Bar -->
    <div class="wp-glass wp-finetune-pill wp-hidden" data-testid="step4-pill">
      <span class="wp-finetune-dims" data-testid="step4-dims">3000 × 1688 mm • TOP</span>
      <button type="button" class="wp-action-btn wp-action-btn--save wp-finetune-btn" data-testid="btn-step4-save">Save &amp; Done (ENTER)</button>
      <button type="button" class="wp-action-btn wp-action-btn--subtle wp-finetune-btn" data-testid="btn-step4-retouch">Re-touch (BACKSPACE)</button>
      <button type="button" class="wp-action-btn wp-action-btn--subtle wp-finetune-btn" data-testid="btn-step4-cancel">Cancel (ESC)</button>
    </div>

    <!-- Full 9-Row ESC Menu -->
    <div class="wp-menu-backdrop wp-hidden" data-testid="esc-menu">
      <div class="wp-glass wp-menu-card">
        <div class="wp-modal-header">
          <span class="wp-modal-title">WALLPULSE MENU</span>
          <span class="wp-badge" data-role="menu-lidar-badge">
            <span class="wp-badge-dot"></span>
            <span data-role="menu-lidar-text">LIDAR: OFFLINE</span>
          </span>
        </div>
        <div class="wp-menu-rows" data-role="menu-rows"></div>
        <div class="wp-modal-footer">
          UP/DOWN Select &nbsp;•&nbsp; LEFT/RIGHT Adjust &nbsp;•&nbsp; ENTER Activate &nbsp;•&nbsp; O Sync &nbsp;•&nbsp; ESC Close
        </div>
      </div>
    </div>
  `;
  root.appendChild(container);

  const q = <T extends HTMLElement>(sel: string): T => {
    const el = container.querySelector<T>(sel);
    if (!el) throw new Error(`WallPulse HUD missing element: ${sel}`);
    return el;
  };

  const statusCard = q<HTMLDivElement>('[data-testid="hud-status-card"]');
  const hitsEl = q<HTMLSpanElement>('[data-testid="hud-hits"]');
  const lidarBadge = q<HTMLSpanElement>('[data-testid="badge-lidar"]');
  const lidarTextEl = q<HTMLSpanElement>('[data-role="lidar-text"]');
  const tuioBadge = q<HTMLSpanElement>('[data-testid="badge-tuio"]');
  const tuioTextEl = q<HTMLSpanElement>('[data-role="tuio-text"]');
  const openMenuBtn = q<HTMLButtonElement>('[data-testid="btn-open-menu"]');

  const syncPill = q<HTMLButtonElement>('[data-testid="hud-sync-pill"]');

  const bottomBar = q<HTMLDivElement>('[data-testid="hud-bottom-bar"]');
  const bottomText = q<HTMLSpanElement>('[data-role="bottom-text"]');
  const bottomProgWrap = q<HTMLDivElement>('[data-role="bottom-progress-wrap"]');
  const bottomProgFill = q<HTMLDivElement>('[data-role="bottom-progress-fill"]');

  const edgeGlows: Record<MountSide, HTMLDivElement> = {
    [MOUNT_TOP]: q<HTMLDivElement>('[data-testid="edge-glow-top"]'),
    [MOUNT_BOTTOM]: q<HTMLDivElement>('[data-testid="edge-glow-bottom"]'),
    [MOUNT_LEFT]: q<HTMLDivElement>('[data-testid="edge-glow-left"]'),
    [MOUNT_RIGHT]: q<HTMLDivElement>('[data-testid="edge-glow-right"]'),
  };

  const step1Modal = q<HTMLDivElement>('[data-testid="step1-modal"]');
  const step1LidarBadge = q<HTMLSpanElement>('[data-role="step1-lidar-badge"]');
  const step1LidarText = q<HTMLSpanElement>('[data-role="step1-lidar-text"]');
  const previewSideLabel = q<HTMLSpanElement>('[data-testid="preview-side-label"]');
  const previewTargetsLabel = q<HTMLSpanElement>('[data-testid="preview-targets-label"]');

  const mountBtns: Record<MountSide, HTMLButtonElement> = {
    [MOUNT_TOP]: q<HTMLButtonElement>('[data-mount="0"]'),
    [MOUNT_BOTTOM]: q<HTMLButtonElement>('[data-mount="1"]'),
    [MOUNT_LEFT]: q<HTMLButtonElement>('[data-mount="2"]'),
    [MOUNT_RIGHT]: q<HTMLButtonElement>('[data-mount="3"]'),
  };

  const previewEdges: Record<MountSide, HTMLDivElement> = {
    [MOUNT_TOP]: q<HTMLDivElement>('[data-preview-edge="0"]'),
    [MOUNT_BOTTOM]: q<HTMLDivElement>('[data-preview-edge="1"]'),
    [MOUNT_LEFT]: q<HTMLDivElement>('[data-preview-edge="2"]'),
    [MOUNT_RIGHT]: q<HTMLDivElement>('[data-preview-edge="3"]'),
  };

  const step2Card = q<HTMLDivElement>('[data-testid="step2-card"]');
  const step2Badge = q<HTMLDivElement>('[data-testid="step2-badge"]');
  const step2Title = q<HTMLDivElement>('[data-testid="step2-title"]');
  const step2Desc = q<HTMLDivElement>('[data-testid="step2-desc"]');
  const step2ProgWrap = q<HTMLDivElement>('[data-role="step2-progress-wrap"]');
  const step2ProgFill = q<HTMLDivElement>('[data-role="step2-progress-fill"]');
  const step2ProgLabel = q<HTMLDivElement>('[data-role="step2-progress-label"]');
  const step2PrimaryBtn = q<HTMLButtonElement>('[data-testid="btn-step2-primary"]');
  const step2BackBtn = q<HTMLButtonElement>('[data-testid="btn-step2-back"]');

  const step3TargetBadge = q<HTMLDivElement>('[data-testid="step3-target-badge"]');
  const step3LockedBadge = q<HTMLDivElement>('[data-testid="step3-locked-badge"]');

  const step4Pill = q<HTMLDivElement>('[data-testid="step4-pill"]');
  const step4Dims = q<HTMLSpanElement>('[data-testid="step4-dims"]');
  const step4SaveBtn = q<HTMLButtonElement>('[data-testid="btn-step4-save"]');
  const step4RetouchBtn = q<HTMLButtonElement>('[data-testid="btn-step4-retouch"]');
  const step4CancelBtn = q<HTMLButtonElement>('[data-testid="btn-step4-cancel"]');

  const escMenu = q<HTMLDivElement>('[data-testid="esc-menu"]');
  const menuLidarBadge = q<HTMLSpanElement>('[data-role="menu-lidar-badge"]');
  const menuLidarText = q<HTMLSpanElement>('[data-role="menu-lidar-text"]');
  const menuRowsEl = q<HTMLDivElement>('[data-role="menu-rows"]');

  // Build 9 menu row buttons once
  const MENU_BASE_LABELS = [
    'Resume',
    'Sync / Align Wall (O)',
    'Mount Side',
    'Capture Background',
    'Debug & Crosshairs',
    'Mouse Test Click',
    'LiDAR Port',
    'Sound',
    'Quit',
  ];

  const menuRowBtns: HTMLButtonElement[] = [];
  const menuRowKeyEls: HTMLSpanElement[] = [];
  const menuRowValEls: HTMLSpanElement[] = [];

  for (let i = 0; i < 9; i++) {
    const rowBtn = document.createElement('button');
    rowBtn.type = 'button';
    rowBtn.className = i === 8 ? 'wp-menu-row wp-menu-row--quit' : 'wp-menu-row';
    rowBtn.dataset.testid = `menu-row-${i}`;
    rowBtn.innerHTML = `<span>${MENU_BASE_LABELS[i]}</span><span class="wp-menu-val"></span>`;
    const keySpan = rowBtn.children[0] as HTMLSpanElement;
    const valSpan = rowBtn.children[1] as HTMLSpanElement;

    rowBtn.addEventListener('mouseenter', () => {
      dispatchUiAction({ kind: 'menu_row_hover', row: i });
    });
    rowBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      dispatchUiAction({ kind: 'menu_row_click', row: i });
    });

    menuRowsEl.appendChild(rowBtn);
    menuRowBtns.push(rowBtn);
    menuRowKeyEls.push(keySpan);
    menuRowValEls.push(valSpan);
  }

  // Wire interactive HUD buttons
  openMenuBtn.addEventListener('click', (e) => {
    e.stopPropagation();
    dispatchUiAction({ kind: 'open_menu' });
  });

  syncPill.addEventListener('click', (e) => {
    e.stopPropagation();
    if (syncPill.dataset.mode === 'idle') {
      dispatchUiAction({ kind: 'start_sync' });
    } else {
      dispatchUiAction({ kind: 'align_cancel' });
    }
  });

  const mountList: readonly MountSide[] = [MOUNT_TOP, MOUNT_BOTTOM, MOUNT_LEFT, MOUNT_RIGHT];
  for (const side of mountList) {
    const btn = mountBtns[side];
    btn.addEventListener('mouseenter', () => {
      dispatchUiAction({ kind: 'mount_hover', mountSide: side });
    });
    btn.addEventListener('mouseleave', () => {
      dispatchUiAction({ kind: 'mount_hover', mountSide: null });
    });
    btn.addEventListener('click', (e) => {
      e.stopPropagation();
      dispatchUiAction({ kind: 'mount_click', mountSide: side });
    });
  }

  let currentStep2PrimaryAction: WallPulseUiAction = { kind: 'bg_offline_continue' };
  step2PrimaryBtn.addEventListener('click', (e) => {
    e.stopPropagation();
    dispatchUiAction(currentStep2PrimaryAction);
  });
  step2BackBtn.addEventListener('click', (e) => {
    e.stopPropagation();
    dispatchUiAction({ kind: 'bg_back' });
  });

  step4SaveBtn.addEventListener('click', (e) => {
    e.stopPropagation();
    dispatchUiAction({ kind: 'align_save' });
  });
  step4RetouchBtn.addEventListener('click', (e) => {
    e.stopPropagation();
    dispatchUiAction({ kind: 'align_retouch' });
  });
  step4CancelBtn.addEventListener('click', (e) => {
    e.stopPropagation();
    dispatchUiAction({ kind: 'align_cancel' });
  });

  // Prevent focus retention on HUD buttons so subsequent Enter/Space never double-triggers a click
  container.addEventListener('click', (e) => {
    const target = e.target;
    if (target instanceof HTMLButtonElement) {
      target.blur();
    }
  });

  // Close ESC menu when clicking dim backdrop outside the card
  escMenu.addEventListener('click', (e) => {
    if (e.target === escMenu) {
      dispatchUiAction({ kind: 'close_menu' });
    }
  });

  const sync = (state: WallPulseState): void => {
    const showMountModal = state.alignStep === 'choose_mount';
    const lidar = formatLidarShort(state);
    const tuio = formatTuioShort(state);
    const mountUpper = mountSideUpper(state.calibration.mountSide);
    const sideMount = isSideMount(state.calibration.mountSide);
    const wMm = Math.round(state.calibration.wallWidthMm);
    const hMm = Math.round(state.calibration.wallHeightMm);

    // 1. Top-left Status Card
    statusCard.classList.toggle('wp-hidden', showMountModal);
    hitsEl.textContent = `HITS: ${state.totalHits}`;
    lidarTextEl.textContent = lidar.text;
    lidarBadge.classList.toggle('wp-badge--live', lidar.live);
    tuioTextEl.textContent = tuio.text;
    tuioBadge.classList.toggle('wp-badge--tuio', tuio.live);

    // 2. Top-right Sync Hint Pill
    const showSyncPill =
      !state.menuOpen &&
      !state.standaloneBgActive &&
      state.alignStep !== 'choose_mount';
    syncPill.classList.toggle('wp-hidden', !showSyncPill);
    if (showSyncPill) {
      syncPill.classList.remove('wp-sync-pill--amber', 'wp-sync-pill--mint');
      switch (state.alignStep) {
        case 'bg_capture':
          syncPill.textContent = 'SYNCING (STEP 2/4)  •  ESC Cancel';
          syncPill.classList.add('wp-sync-pill--amber');
          syncPill.dataset.mode = 'syncing';
          break;
        case 'touch1':
        case 'touch2':
          syncPill.textContent = 'SYNCING (STEP 3/4)  •  ESC Cancel';
          syncPill.classList.add('wp-sync-pill--amber');
          syncPill.dataset.mode = 'syncing';
          break;
        case 'fine_tune':
          syncPill.textContent = 'SYNCING (STEP 4/4)  •  ESC Cancel';
          syncPill.classList.add('wp-sync-pill--mint');
          syncPill.dataset.mode = 'syncing';
          break;
        default:
          syncPill.textContent = 'Press O to start syncing';
          syncPill.dataset.mode = 'idle';
          break;
      }
    }

    // 3. Step 1 Modal + Pulsing 12px Gold Full-Screen Edge Glow
    step1Modal.classList.toggle('wp-hidden', !showMountModal);
    const activePreviewMount: MountSide =
      state.alignHoverMount !== null ? state.alignHoverMount : state.alignMountCursor;

    for (const side of mountList) {
      const isSelected = showMountModal && side === activePreviewMount;
      edgeGlows[side].classList.toggle('wp-hidden', !isSelected);
      previewEdges[side].classList.toggle('wp-preview-edge--active', side === activePreviewMount);
      mountBtns[side].classList.toggle('wp-mount-btn--selected', side === activePreviewMount);
    }

    if (showMountModal) {
      step1LidarText.textContent = lidar.text;
      step1LidarBadge.classList.toggle('wp-badge--live', lidar.live);
      previewSideLabel.textContent = `SENSOR: ${mountSideUpper(activePreviewMount)} EDGE`;
      previewTargetsLabel.textContent = isSideMount(activePreviewMount)
        ? '2-PT: TOP -> BOTTOM'
        : '2-PT: LEFT -> RIGHT';
    }

    // 4. Step 2 Guided BG Capture / Offline Test Mode Card
    const showStep2 = state.alignStep === 'bg_capture';
    step2Card.classList.toggle('wp-hidden', !showStep2);
    if (showStep2) {
      if (state.lidarConnected) {
        const portName = state.lidarResolvedPort ?? state.lidarPort;
        if (state.bgCountdownSec > 0) {
          const secs = Math.max(1, Math.min(3, Math.ceil(state.bgCountdownSec)));
          step2Badge.textContent = `STEP 2/4 • ${mountUpper} MOUNT • ${portName} LIVE`;
          step2Title.textContent = `STEP BACK FROM WALL — ${secs}s`;
          step2Desc.textContent =
            'Clear the projection wall so RPLIDAR can capture a clean 20-revolution (720-bin) empty-wall baseline.';
          step2ProgWrap.classList.add('wp-hidden');
          step2PrimaryBtn.textContent = 'Start Capture Now (ENTER)';
          currentStep2PrimaryAction = { kind: 'bg_start_now' };
        } else {
          const pct = Math.round(state.lidarBgProgress * 100);
          const revs = Math.round(state.lidarBgProgress * BG_CAPTURE_TARGET_REVS);
          step2Badge.textContent = `STEP 2/4 • ${mountUpper} MOUNT • ${portName} LIVE`;
          step2Title.textContent = 'CAPTURING EMPTY WALL BASELINE…';
          step2Desc.textContent =
            'Keep the wall clear while 720-bin background distances lock in. Advances automatically when complete.';
          step2ProgWrap.classList.remove('wp-hidden');
          step2ProgFill.style.width = `${pct}%`;
          step2ProgLabel.textContent = `${revs} / ${BG_CAPTURE_TARGET_REVS} revs (${pct}%)`;
          step2PrimaryBtn.textContent = 'Skip Background (ENTER)';
          currentStep2PrimaryAction = { kind: 'bg_skip' };
        }
      } else {
        step2Badge.textContent = `STEP 2/4 • ${mountUpper} MOUNT`;
        step2Title.textContent = 'LIDAR OFFLINE — TEST MODE';
        step2Desc.textContent =
          'No live RPLIDAR connected. Continue to Step 3 to test 2-point wall alignment with mouse clicks or ENTER.';
        step2ProgWrap.classList.add('wp-hidden');
        step2PrimaryBtn.textContent = 'Continue to Step 3 (ENTER / CLICK)';
        currentStep2PrimaryAction = { kind: 'bg_offline_continue' };
      }
    }

    // 5. Step 3 On-Target Floating Badges
    const touching = state.alignStep === 'touch1' || state.alignStep === 'touch2';
    step3TargetBadge.classList.toggle('wp-hidden', !touching);
    step3LockedBadge.classList.toggle('wp-hidden', state.alignStep !== 'touch2');
    if (touching) {
      const target =
        state.alignStep === 'touch1'
          ? getAlignTarget1(state.calibration.mountSide)
          : getAlignTarget2(state.calibration.mountSide);
      const isBottomTarget = target.v > 0.65;
      step3TargetBadge.style.left = `${(target.u * 100).toFixed(1)}%`;
      step3TargetBadge.style.top = isBottomTarget
        ? `calc(${(target.v * 100).toFixed(1)}% - 110px)`
        : `calc(${(target.v * 100).toFixed(1)}% + 78px)`;

      const pct = Math.round(state.alignLockProgress * 100);
      const targetName =
        state.alignStep === 'touch1'
          ? sideMount
            ? 'TARGET 1/2 — TOP (50%, 20%)'
            : 'TARGET 1/2 — LEFT (20%, 50%)'
          : sideMount
            ? 'TARGET 2/2 — BOTTOM (50%, 80%)'
            : 'TARGET 2/2 — RIGHT (80%, 50%)';

      step3TargetBadge.classList.toggle('wp-target-badge--locking', pct > 0);
      if (pct > 0) {
        step3TargetBadge.textContent = `HOLD STEADY — ${pct}%`;
      } else if (state.lidarConnected) {
        step3TargetBadge.textContent = `${targetName} • HOLD BALL HERE`;
      } else {
        step3TargetBadge.textContent = `${targetName} • CLICK OR PRESS ENTER`;
      }

      if (state.alignStep === 'touch2') {
        const t1 = getAlignTarget1(state.calibration.mountSide);
        step3LockedBadge.style.left = `${(t1.u * 100).toFixed(1)}%`;
        step3LockedBadge.style.top = `calc(${(t1.v * 100).toFixed(1)}% + 58px)`;
      }
    }

    // 6. Step 4 Compact FineTune Bar
    const inFineTune = state.alignStep === 'fine_tune';
    step4Pill.classList.toggle('wp-hidden', !inFineTune);
    if (inFineTune) {
      step4Dims.textContent = `${wMm} × ${hMm} mm  •  ${mountUpper}`;
    }

    // 7. Bottom-Left Status / Wizard / 3s Confirmation Strip
    const showBottom =
      !showMountModal &&
      (state.alignStep !== 'none' ||
        state.standaloneBgActive ||
        state.debugOverlay ||
        (state.statusBannerTimerSec > 0 && state.statusBannerKind !== 'none'));
    bottomBar.classList.toggle('wp-hidden', !showBottom);

    if (showBottom) {
      bottomBar.classList.remove(
        'wp-bottom-bar--amber',
        'wp-bottom-bar--mint',
        'wp-bottom-bar--warn',
      );
      bottomProgWrap.classList.add('wp-hidden');

      if (state.alignStep === 'bg_capture') {
        bottomBar.classList.add('wp-bottom-bar--amber');
        if (state.lidarConnected) {
          const portName = state.lidarResolvedPort ?? state.lidarPort;
          if (state.bgCountdownSec > 0) {
            const secs = Math.max(1, Math.min(3, Math.ceil(state.bgCountdownSec)));
            bottomText.textContent = `STEP 2/4 [${mountUpper} • ${portName} LIVE]: STEP BACK ${secs}s…  •  ENTER Start Now  •  BACKSPACE Mount  •  ESC Cancel`;
          } else {
            const revs = Math.round(state.lidarBgProgress * BG_CAPTURE_TARGET_REVS);
            bottomText.textContent = `STEP 2/4 [${mountUpper} • ${portName} LIVE]: KEEP WALL CLEAR (BG ${revs}/${BG_CAPTURE_TARGET_REVS})  •  ENTER Skip  •  ESC Cancel`;
            bottomProgWrap.classList.remove('wp-hidden');
            bottomProgFill.style.width = `${Math.round(state.lidarBgProgress * 100)}%`;
          }
        } else {
          bottomText.textContent = `STEP 2/4 [${mountUpper} • LIDAR OFFLINE — TEST MODE]: Press ENTER / SPACE or CLICK to continue  •  BACKSPACE Mount  •  ESC Cancel`;
        }
      } else if (state.alignStep === 'touch1') {
        const ptName = sideMount ? 'TOP TARGET (50%, 20%)' : 'LEFT TARGET (20%, 50%)';
        const ptShort = sideMount ? 'TOP TARGET' : 'LEFT TARGET';
        if (state.lidarConnected && !state.lidarBgCaptured) {
          bottomBar.classList.add('wp-bottom-bar--warn');
          bottomText.textContent = `STEP 3/4 [${mountUpper}]: CAPTURE BACKGROUND FIRST FOR LIVE LIDAR (DO NOT SKIP STEP 2)  •  ESC Cancel`;
        } else if (state.alignLockProgress > 0) {
          bottomBar.classList.add('wp-bottom-bar--mint');
          const pct = Math.round(state.alignLockProgress * 100);
          bottomText.textContent = `STEP 3/4 [${mountUpper}]: HOLD STEADY AT ${ptShort} (${pct}%)  •  R Retry  •  ESC Cancel`;
        } else {
          bottomBar.classList.add('wp-bottom-bar--amber');
          bottomText.textContent = `STEP 3/4 [${mountUpper}]: TOUCH / HOLD BALL AT ${ptName}  •  ENTER/CLICK Test  •  ESC Cancel`;
        }
      } else if (state.alignStep === 'touch2') {
        const ptName = sideMount ? 'BOTTOM TARGET (50%, 80%)' : 'RIGHT TARGET (80%, 50%)';
        const ptShort = sideMount ? 'BOTTOM TARGET' : 'RIGHT TARGET';
        if (state.lidarConnected && !state.lidarBgCaptured) {
          bottomBar.classList.add('wp-bottom-bar--warn');
          bottomText.textContent = `STEP 3/4 [${mountUpper}]: CAPTURE BACKGROUND FIRST FOR LIVE LIDAR (DO NOT SKIP STEP 2)  •  ESC Cancel`;
        } else if (state.alignLockProgress > 0) {
          bottomBar.classList.add('wp-bottom-bar--mint');
          const pct = Math.round(state.alignLockProgress * 100);
          bottomText.textContent = `STEP 3/4 [${mountUpper}]: HOLD STEADY AT ${ptShort} (${pct}%)  •  R/BACKSPACE Retry Pt 1  •  ESC Cancel`;
        } else {
          bottomBar.classList.add('wp-bottom-bar--amber');
          bottomText.textContent = `STEP 3/4 [${mountUpper}]: TOUCH / HOLD BALL AT ${ptName}  •  R/BACKSPACE Retry Pt 1  •  ENTER/CLICK Test  •  ESC Cancel`;
        }
      } else if (state.alignStep === 'fine_tune') {
        bottomBar.classList.add('wp-bottom-bar--mint');
        bottomText.textContent = `STEP 4/4 [${wMm}x${hMm}mm • ${mountUpper}]: ARROWS Move (20mm)  •  W/S Scale (±2%)  •  Q/E Tilt (±0.5°)  •  R Reset  •  BACKSPACE Re-touch  •  ENTER Save  •  ESC Cancel`;
      } else if (state.standaloneBgActive) {
        bottomBar.classList.add('wp-bottom-bar--amber');
        if (state.bgCountdownSec > 0) {
          const secs = Math.max(1, Math.min(3, Math.ceil(state.bgCountdownSec)));
          bottomText.textContent = `CAPTURE BG — STEP BACK: ${secs}s…  [ENTER/SPACE START NOW]  [ESC CANCEL]`;
        } else {
          const revs = Math.round(state.lidarBgProgress * BG_CAPTURE_TARGET_REVS);
          bottomText.textContent = `CAPTURING BACKGROUND (${revs}/${BG_CAPTURE_TARGET_REVS}) — KEEP WALL CLEAR  [ESC CANCEL]`;
          bottomProgWrap.classList.remove('wp-hidden');
          bottomProgFill.style.width = `${Math.round(state.lidarBgProgress * 100)}%`;
        }
      } else if (state.statusBannerTimerSec > 0 && state.statusBannerKind !== 'none') {
        switch (state.statusBannerKind) {
          case 'no_lidar':
            bottomBar.classList.add('wp-bottom-bar--warn');
            bottomText.textContent =
              'NO LIDAR STREAMING — CONNECT RPLIDAR BEFORE CAPTURING BACKGROUND';
            break;
          case 'bg_timeout':
            bottomBar.classList.add('wp-bottom-bar--warn');
            bottomText.textContent =
              'BACKGROUND CAPTURE TIMED OUT (NO LIDAR DATA) — PREVIOUS BG RESTORED';
            break;
          case 'bg_cancelled':
            bottomBar.classList.add('wp-bottom-bar--amber');
            bottomText.textContent = 'BACKGROUND CAPTURE CANCELLED — PREVIOUS BG RESTORED';
            break;
          case 'bg_complete':
            bottomBar.classList.add('wp-bottom-bar--mint');
            bottomText.textContent = 'BACKGROUND CAPTURED & SAVED (720 BINS READY)';
            break;
          case 'align_saved':
            bottomBar.classList.add('wp-bottom-bar--mint');
            bottomText.textContent = `WALL SYNCED & SAVED (${wMm}x${hMm}mm • ${mountUpper})`;
            break;
        }
      } else {
        const bgName = state.lidarBgCaptured ? 'READY' : 'DEFAULT';
        if (state.hasLastHit) {
          const srcName = state.lastHitSource.toUpperCase();
          bottomText.textContent = `LAST (${srcName}): u=${state.lastHitU.toFixed(2)} v=${state.lastHitV.toFixed(2)}  •  DOTS: ${state.debugDots.length}  •  BG: ${bgName}  •  ${wMm}x${hMm}mm  •  ${mountUpper}`;
        } else {
          bottomText.textContent = `LAST (--): --  •  DOTS: ${state.debugDots.length}  •  BG: ${bgName}  •  ${wMm}x${hMm}mm  •  ${mountUpper}`;
        }
      }
    }

    // 8. Full 9-Row ESC Menu
    escMenu.classList.toggle('wp-hidden', !state.menuOpen);
    if (state.menuOpen) {
      menuLidarText.textContent = lidar.text;
      menuLidarBadge.classList.toggle('wp-badge--live', lidar.live);

      menuRowKeyEls[8].textContent = state.embeddedInHub ? 'Return to Hub' : 'Quit';
      for (let i = 0; i < 9; i++) {
        menuRowBtns[i].classList.toggle('wp-menu-row--selected', state.menuCursor === i);
        menuRowValEls[i].textContent = formatMenuRowValue(state, i);
      }
    }
  };

  const dispose = (): void => {
    container.remove();
    styleEl.remove();
  };

  return { sync, dispose };
}
