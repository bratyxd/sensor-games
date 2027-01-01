import type { BroughtDisplayInfo, BroughtWindowMode } from 'brought/core';
import type { TuioBridgeStatus, TuioFrame } from 'brought/wall';

export const HUB_VERSION = '0.3.0';
export const HUB_APP_NAME = 'SensorHub';
export const DEFAULT_CATALOG_URL =
  'https://bratyxd.github.io/sensor-games/manifest-brought.json';
export const DEFAULT_FEEDBACK_URL =
  'https://sensor-games-feedback.bratyxd.workers.dev/v1/feedback';
export const DEFAULT_TUIO_PORT = 3333;
export const DEFAULT_TUIO_WS_PORT = 3334;

export type HubAppMode = 'hub' | 'game' | 'wallpulse';

export interface HubCliOptions {
  readonly mode: 'hub' | 'wallpulse';
  readonly launchGame: string | null;
  readonly windowed: boolean;
  readonly dataDir: string | null;
  readonly catalogUrl: string | null;
  readonly feedbackUrl: string | null;
  readonly tuioPort: number | null;
  readonly noTuio: boolean;
  readonly noLidar: boolean;
  readonly verifyStartup: boolean;
  readonly smokeFrames: number | null;
  readonly smokeMs: number | null;
  readonly screenshotPath: string | null;
}

export interface HubSettings {
  schemaVersion: number;
  mouseCursorVisible: boolean;
  mouseTestClickEnabled: boolean;
  kidsMode: boolean;
  soundEnabled: boolean;
  masterVolume: number;
  tuioEnabled: boolean;
  tuioPort: number;
  tuioWsRelayEnabled: boolean;
  tuioWsPort: number;
  lidarPort: string;
  debugOverlayEnabled: boolean;
  showCrosshairs: boolean;
  displayIndex: number;
  borderlessFullscreen: boolean;
  catalogUrl: string;
  feedbackEndpointUrl: string;
  feedbackAppId: string;
}

export type InstalledGameStatus = 'healthy' | 'needs_refresh' | 'missing';

export interface InstalledGameRecord {
  id: string;
  title: string;
  version: string;
  engine: string;
  entry: string;
  description: string;
  minHubVersion: string;
  author: string;
  tags: string[];
  installedSha256: string;
  gameJsonSizeBytes: number;
  entryFileSizeBytes: number;
  thumbnailPath: string;
  status: InstalledGameStatus;
  bundled: boolean;
  installedAtUtc: string;
  lastCheckedUtc: string;
}

export interface HubStateData {
  schemaVersion: number;
  lastRefreshUtc: string;
  catalogUrl: string;
  games: InstalledGameRecord[];
}

export interface StartupCheckReport {
  elapsedMs: number;
  recoveredFromCrash: boolean;
  restoredFromBackupState: boolean;
  seededBundledGames: string[];
  totalGames: number;
  healthyGames: number;
  prunedLogFiles: number;
  gamesNeedingRefresh: string[];
  restoredBackupGames: string[];
  cleanedTempArtifacts: string[];
  summaryBanner: string;
  dataDir: string;
  hubVersion: string;
}

export interface CatalogHubInfo {
  version: string;
  downloadUrl: string;
  releaseNotesUrl: string;
  publishedAt?: string;
}

export interface CatalogGameEntry {
  id: string;
  title: string;
  version: string;
  engine: string;
  entry: string;
  description: string;
  sha256: string;
  sizeBytes: number;
  downloadUrl: string;
  thumbnailUrl: string;
  minHubVersion: string;
  author: string;
  tags: string[];
  publishedAt: string;
}

export interface CatalogManifest {
  schemaVersion: number;
  engine: string;
  generatedAt: string;
  hub: CatalogHubInfo | null;
  games: CatalogGameEntry[];
}

export type RefreshPhase =
  | 'idle'
  | 'fetching_manifest'
  | 'comparing'
  | 'downloading'
  | 'verifying'
  | 'installing'
  | 'completed'
  | 'cancelled'
  | 'failed';

export type GameRefreshItemState =
  | 'pending'
  | 'up_to_date'
  | 'downloading'
  | 'verifying'
  | 'installing'
  | 'installed'
  | 'failed';

export interface GameRefreshItemStatus {
  id: string;
  title: string;
  version: string;
  state: GameRefreshItemState;
  detail: string;
  bytesReceived: number;
  totalBytes: number;
}

export interface RefreshProgressSnapshot {
  phase: RefreshPhase;
  isBlocking: boolean;
  currentGameId: string;
  currentGameTitle: string;
  currentGameIndex: number;
  totalGames: number;
  bytesReceived: number;
  totalBytes: number;
  overallProgress01: number;
  currentGameProgress01: number;
  statusMessage: string;
  errorMessage: string;
  installedCount: number;
  upToDateCount: number;
  failedCount: number;
  items: GameRefreshItemStatus[];
}

export interface RefreshResult {
  succeeded: boolean;
  cancelled: boolean;
  installedCount: number;
  upToDateCount: number;
  failedCount: number;
  errorMessage: string;
  updatedState: HubStateData;
  finalSnapshot: RefreshProgressSnapshot;
}

export interface FeedbackSubmissionRequest {
  title: string;
  description: string;
  includeDiagnostics: boolean;
  gameId?: string | null;
  gameVersion?: string | null;
  gameDiagnostics?: string | null;
}

export interface FeedbackSubmitResult {
  ok: boolean;
  feedbackId: number;
  httpStatusCode: number;
  retryAfterSeconds: number;
  userMessage: string;
  validationDetails: string[];
}

// ── LidarBridge.exe NDJSON Contract (#70) ─────────────────────────────────

export interface LidarCalibrationPayload {
  schemaVersion: number;
  mountSide: 0 | 1 | 2 | 3;
  centerXMm: number;
  centerYMm: number;
  rightX: number;
  rightY: number;
  downX: number;
  downY: number;
  wallWidthMm: number;
  wallHeightMm: number;
  comPort: string;
  bgCaptured: boolean;
}

export type LidarAlignStep =
  | 'none'
  | 'choose_mount'
  | 'bg_capture'
  | 'touch1'
  | 'touch2'
  | 'fine_tune';

export interface LidarStatusEvent {
  type: 'status';
  connected: boolean;
  port: string;
  resolvedPort: string | null;
  baud: number;
  scanHz: number;
  bgCaptured: boolean;
  bgProgress: number;
  bgCapturing: boolean;
  mountSide: 0 | 1 | 2 | 3;
  wallWidthMm: number;
  wallHeightMm: number;
  alignStep: LidarAlignStep;
  alignLockProgress: number;
  lastMessage: string;
}

export interface LidarReadyEvent {
  type: 'ready';
  version: string;
  calibration: LidarCalibrationPayload;
  ports: string[];
}

export interface LidarHitItem {
  id: number;
  u: number;
  v: number;
  source: 'lidar' | 'synthetic' | 'mouse';
  timestampMs: number;
}

export interface LidarHitsEvent {
  type: 'hits';
  hits: LidarHitItem[];
}

export interface LidarDebugDot {
  u: number;
  v: number;
  fg: boolean;
}

export interface LidarDebugDotsEvent {
  type: 'debug_dots';
  dots: LidarDebugDot[];
}

export interface LidarCalibrationEvent {
  type: 'calibration';
  calibration: LidarCalibrationPayload;
  saved: boolean;
  message: string;
}

export interface LidarAlignEvent {
  type: 'align_event';
  event:
    | 'bg_complete'
    | 'bg_timeout'
    | 'pt1_locked'
    | 'pt2_solved'
    | 'saved'
    | 'cancelled';
  step: LidarAlignStep;
  calibration: LidarCalibrationPayload;
  message: string;
}

export interface LidarPortsEvent {
  type: 'ports';
  ports: string[];
}

export type LidarBridgeEvent =
  | LidarReadyEvent
  | LidarStatusEvent
  | LidarHitsEvent
  | LidarDebugDotsEvent
  | LidarCalibrationEvent
  | LidarAlignEvent
  | LidarPortsEvent;

export interface LidarSidecarState {
  available: boolean;
  running: boolean;
  disabled: boolean;
  binaryPath: string | null;
  status: LidarStatusEvent | null;
  calibration: LidarCalibrationPayload | null;
  ports: string[];
  lastError: string | null;
}

// ── Hub IPC Contracts (window.broughtDesktop.hub) ─────────────────────────

export interface HubGameViewModel extends InstalledGameRecord {
  playable: boolean;
  compatibleWithHub: boolean;
  thumbnailUrl: string | null;
  gameUrl: string;
}

export interface HubBootstrapPayload {
  hubVersion: string;
  initialMode: HubAppMode;
  initialGameSlug: string | null;
  settings: HubSettings;
  state: HubStateData;
  games: HubGameViewModel[];
  startupReport: StartupCheckReport;
  displays: readonly BroughtDisplayInfo[];
  windowMode: BroughtWindowMode;
  tuioStatus: TuioBridgeStatus;
  lidarState: LidarSidecarState;
  wallPulseAvailable: boolean;
  wallPulseUrl: string;
  effectiveCatalogUrl: string;
  effectiveFeedbackUrl: string;
}

export const HUB_IPC = {
  // Renderer -> Main invoke channels
  bootstrap: 'hub:bootstrap',
  getGames: 'hub:get-games',
  updateSettings: 'hub:update-settings',
  setActiveMode: 'hub:set-active-mode',
  setOverlayOpen: 'hub:set-overlay-open',
  setChildCursorRequest: 'hub:set-child-cursor',
  refreshStart: 'hub:refresh-start',
  refreshCancel: 'hub:refresh-cancel',
  refreshStatus: 'hub:refresh-status',
  submitFeedback: 'hub:submit-feedback',
  lidarCmd: 'hub:lidar-cmd',
  lidarState: 'hub:lidar-state',
  tuioStatus: 'hub:tuio-status',
  reconfigureTuio: 'hub:reconfigure-tuio',
  cycleDisplay: 'hub:cycle-display',
  logClientError: 'hub:log-client-error',

  // Main -> Renderer push channels
  evLidarEvent: 'hub:ev:lidar-event',
  evLidarState: 'hub:ev:lidar-state',
  evTuioStatus: 'hub:ev:tuio-status',
  evRefreshProgress: 'hub:ev:refresh-progress',
  evGamesUpdated: 'hub:ev:games-updated',
  evSettingsUpdated: 'hub:ev:settings-updated',
  evShortcut: 'hub:ev:shortcut',
} as const;

export type { BroughtDisplayInfo, BroughtWindowMode, TuioBridgeStatus, TuioFrame };
