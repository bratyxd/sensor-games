/**
 * Pure headless WallPulse simulation state, input frame, and event contracts.
 * Zero DOM/Pixi/WebAudio/Electron imports.
 */
import type { WallSnapshot } from 'brought/wall';
import type { MountSide, WallCalibration } from './calibration.ts';
import type { AlignStep, LidarBridgeCommand, LidarDebugDot } from './protocol.ts';

export const WALLPULSE_VERSION = '0.2.0' as const;
export const RIPPLE_POOL_CAPACITY = 64;
export const MENU_ROW_COUNT = 9;
export const BG_STEP_BACK_DURATION_SEC = 3.0;
export const BG_NO_REV_TIMEOUT_SEC = 8.0;
export const BG_CAPTURE_TARGET_REVS = 20;
export const FEEDBACK_BANNER_DURATION_SEC = 3.0;
export const RIPPLE_LIFETIME_SEC = 0.72;
export const RIPPLE_START_RADIUS_PX = 18;
export const RIPPLE_END_RADIUS_PX = 165;
export const FLASH_LIFETIME_SEC = 0.22;
export const FLASH_RADIUS_PX = 74;
export const HIT_PARTICLE_COUNT = 12;
export const MENU_REPEAT_DELAY_SEC = 0.26;
export const MENU_REPEAT_RATE_SEC = 0.1;
export const FINE_TUNE_MOVE_STEP_MM = 20;
export const FINE_TUNE_SCALE_FACTOR = 1.02;
export const FINE_TUNE_TILT_STEP_DEG = 0.5;

export type RippleColorKind = 'mouse' | 'lidar' | 'tuio' | 'align';

export type HitSourceKind = 'mouse' | 'lidar' | 'tuio';

export type StatusBannerKind =
  | 'none'
  | 'no_lidar'
  | 'bg_timeout'
  | 'bg_cancelled'
  | 'bg_complete'
  | 'align_saved';

export type WallPulseKey =
  | 'KeyO'
  | 'Escape'
  | 'Enter'
  | 'Space'
  | 'Backspace'
  | 'Digit1'
  | 'Digit2'
  | 'Digit3'
  | 'Digit4'
  | 'KeyT'
  | 'KeyB'
  | 'KeyL'
  | 'KeyR'
  | 'KeyW'
  | 'KeyA'
  | 'KeyS'
  | 'KeyD'
  | 'KeyQ'
  | 'KeyE'
  | 'ArrowUp'
  | 'ArrowDown'
  | 'ArrowLeft'
  | 'ArrowRight';

export type WallPulseUiAction =
  | { readonly kind: 'start_sync' }
  | { readonly kind: 'open_menu' }
  | { readonly kind: 'close_menu' }
  | { readonly kind: 'toggle_menu' }
  | { readonly kind: 'cancel_or_menu' }
  | { readonly kind: 'mount_click'; readonly mountSide: MountSide }
  | { readonly kind: 'mount_hover'; readonly mountSide: MountSide | null }
  | { readonly kind: 'bg_start_now' }
  | { readonly kind: 'bg_skip' }
  | { readonly kind: 'bg_offline_continue' }
  | { readonly kind: 'bg_back' }
  | { readonly kind: 'align_retry_pt1' }
  | { readonly kind: 'align_retouch' }
  | { readonly kind: 'align_reset' }
  | { readonly kind: 'align_save' }
  | { readonly kind: 'align_cancel' }
  | { readonly kind: 'menu_row_hover'; readonly row: number }
  | { readonly kind: 'menu_row_click'; readonly row: number }
  | { readonly kind: 'menu_row_adjust'; readonly row: number; readonly delta: number };

export interface WallPulseInputFrame {
  readonly wall: WallSnapshot;
  readonly keysPressed: ReadonlySet<WallPulseKey>;
  readonly keysDown: ReadonlySet<WallPulseKey>;
  readonly uiActions: readonly WallPulseUiAction[];
  readonly viewportWidth: number;
  readonly viewportHeight: number;
}

export interface RippleItem {
  readonly id: number;
  readonly u: number;
  readonly v: number;
  ageSec: number;
  readonly lifetimeSec: number;
  readonly colorKind: RippleColorKind;
}

export type SimEvent =
  | { readonly kind: 'wall_hit'; readonly u: number; readonly v: number; readonly source: HitSourceKind }
  | { readonly kind: 'align_point_locked'; readonly u: number; readonly v: number; readonly pointIndex: 1 | 2 }
  | { readonly kind: 'align_solved'; readonly widthMm: number; readonly heightMm: number }
  | { readonly kind: 'align_saved'; readonly widthMm: number; readonly heightMm: number; readonly mountSide: MountSide }
  | { readonly kind: 'align_cancelled' }
  | { readonly kind: 'align_step_changed'; readonly step: AlignStep }
  | { readonly kind: 'bg_capture_start' }
  | { readonly kind: 'bg_capture_complete' }
  | { readonly kind: 'bg_capture_cancelled' }
  | { readonly kind: 'bg_capture_failed'; readonly reason: 'no_lidar' | 'bg_timeout' }
  | { readonly kind: 'menu_toggle'; readonly open: boolean }
  | { readonly kind: 'menu_move'; readonly cursor: number }
  | { readonly kind: 'menu_adjust'; readonly row: number }
  | { readonly kind: 'lidar_cmd'; readonly payload: LidarBridgeCommand }
  | { readonly kind: 'cursor_visibility'; readonly visible: boolean }
  | { readonly kind: 'nav_action'; readonly action: 'return-to-hub' | 'quit' };

export interface WallPulseState {
  tick: number;
  elapsedSec: number;
  totalHits: number;
  hitsMouse: number;
  hitsLidar: number;
  hitsTuio: number;
  lastHitU: number;
  lastHitV: number;
  lastHitSource: HitSourceKind;
  hasLastHit: boolean;

  ripples: RippleItem[];
  nextRippleId: number;

  // Calibration & 4-Step Syncing Wizard
  calibration: WallCalibration;
  alignBackupCalibration: WallCalibration;
  bgCapturedBackup: boolean;
  alignStep: AlignStep;
  alignMountCursor: MountSide;
  alignHoverMount: MountSide | null;
  wantCursorVisible: boolean;
  alignBgStartedCapture: boolean;
  alignPoint1SxMm: number;
  alignPoint1SyMm: number;
  alignPoint2SxMm: number;
  alignPoint2SyMm: number;
  hasAlignPoint1: boolean;
  alignLockProgress: number;

  // Standalone & Wizard BG capture timers
  standaloneBgActive: boolean;
  bgCountdownSec: number;
  bgNoRevTimerSec: number;
  bgLastObservedProgress: number;

  // 3s status confirmation banner
  statusBannerKind: StatusBannerKind;
  statusBannerTimerSec: number;

  // 9-row ESC Menu
  menuOpen: boolean;
  menuCursor: number;
  hostOverlayOpen: boolean;

  // Repeat timers (deterministic fixed-step accumulators)
  navRepeatTimerV: number;
  navRepeatTimerH: number;
  fineTuneScaleRepeatTimer: number;
  fineTuneTiltRepeatTimer: number;

  // Preferences
  mouseTestEnabled: boolean;
  debugOverlay: boolean;
  soundEnabled: boolean;
  masterVolume: number;

  // Live hardware status mirror (populated by LidarBridge & SensorHub host-state)
  lidarBridgePresent: boolean;
  lidarConnected: boolean;
  lidarPort: string;
  lidarResolvedPort: string | null;
  lidarScanHz: number;
  lidarBgCaptured: boolean;
  lidarBgCapturing: boolean;
  lidarBgProgress: number;
  lidarLastMessage: string;
  availablePorts: string[];
  selectedPortIndex: number;
  debugDots: LidarDebugDot[];
  lastDebugDotsRequested: boolean;

  // Live TUIO status mirror
  tuioEnabled: boolean;
  tuioConnected: boolean;
  tuioPort: number;
  tuioPackets: number;
  tuioActiveCursors: number;
  tuioRecentActivityTimerSec: number;

  // Host integration flag
  embeddedInHub: boolean;
  quitRequested: boolean;
  returnToHubRequested: boolean;

  // Outbound event queue drained each tick by presentation & bridge
  events: SimEvent[];
}
