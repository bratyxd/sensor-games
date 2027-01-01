/**
 * Pure TypeScript protocol definitions shared by WallPulse sim & SensorHub host bridge.
 * Matches `LidarBridge.exe` NDJSON contract (board #70 / `BridgeSession.cs`) and
 * SensorHub `postMessage` host contract byte-for-byte.
 * Zero DOM/Pixi/Node imports.
 */
import type { MountSide, WallCalibration } from './calibration.ts';

export type AlignStep =
  | 'none'
  | 'choose_mount'
  | 'bg_capture'
  | 'touch1'
  | 'touch2'
  | 'fine_tune';

export interface LidarDebugDot {
  readonly u: number;
  readonly v: number;
  readonly fg: boolean;
}

export interface WireWallCalibration {
  readonly schemaVersion?: number;
  readonly mountSide: number;
  readonly centerXMm: number;
  readonly centerYMm: number;
  readonly rightX: number;
  readonly rightY: number;
  readonly downX: number;
  readonly downY: number;
  readonly wallWidthMm: number;
  readonly wallHeightMm: number;
  readonly comPort?: string;
  readonly bgCaptured?: boolean;
}

export type LidarBridgeEvent =
  | {
      readonly type: 'ready';
      readonly version: string;
      readonly calibration: WireWallCalibration;
      readonly ports: readonly string[];
    }
  | {
      readonly type: 'status';
      readonly connected: boolean;
      readonly port: string;
      readonly resolvedPort: string | null;
      readonly baud: number;
      readonly scanHz: number;
      readonly bgCaptured: boolean;
      readonly bgProgress: number;
      readonly bgCapturing: boolean;
      readonly mountSide: number;
      readonly wallWidthMm: number;
      readonly wallHeightMm: number;
      readonly alignStep: AlignStep;
      readonly alignLockProgress: number;
      readonly lastMessage: string;
    }
  | {
      readonly type: 'hits';
      readonly hits: readonly {
        readonly id: number;
        readonly u: number;
        readonly v: number;
        readonly source: 'lidar' | 'synthetic' | 'mouse';
        readonly timestampMs: number;
      }[];
    }
  | {
      readonly type: 'debug_dots';
      readonly dots: readonly LidarDebugDot[];
    }
  | {
      readonly type: 'calibration';
      readonly calibration: WireWallCalibration;
      readonly saved: boolean;
      readonly message: string;
    }
  | {
      readonly type: 'align_event';
      readonly event:
        | 'bg_complete'
        | 'bg_timeout'
        | 'pt1_locked'
        | 'pt2_solved'
        | 'saved'
        | 'cancelled';
      readonly step: AlignStep;
      readonly calibration: WireWallCalibration;
      readonly message: string;
    }
  | {
      readonly type: 'ports';
      readonly ports: readonly string[];
    };

export type LidarBridgeCommand =
  | { readonly cmd: 'align_begin'; readonly aspect: number }
  | { readonly cmd: 'align_choose_mount'; readonly mountSide: MountSide; readonly aspect: number }
  | { readonly cmd: 'align_start_bg' }
  | { readonly cmd: 'align_skip_bg' }
  | { readonly cmd: 'align_retry_pt1' }
  | { readonly cmd: 'align_offline_click'; readonly u: number; readonly v: number; readonly aspect: number }
  | {
      readonly cmd: 'align_nudge';
      readonly dxMm?: number;
      readonly dyMm?: number;
      readonly scaleMul?: number;
      readonly tiltDeg?: number;
      readonly aspect: number;
    }
  | { readonly cmd: 'align_reset_mount'; readonly aspect: number }
  | { readonly cmd: 'align_retouch' }
  | { readonly cmd: 'align_save' }
  | { readonly cmd: 'align_cancel' }
  | { readonly cmd: 'start_bg_capture' }
  | { readonly cmd: 'cancel_bg_capture' }
  | { readonly cmd: 'set_debug_dots'; readonly enabled: boolean }
  | { readonly cmd: 'set_port'; readonly port: string }
  | { readonly cmd: 'list_ports' }
  | { readonly cmd: 'reload_calibration' }
  | { readonly cmd: 'set_mount_side'; readonly mountSide: MountSide; readonly aspect: number };

export interface SensorHubTuioStatus {
  readonly enabled?: boolean;
  readonly listening?: boolean;
  readonly udpPort?: number | null;
  readonly packetsReceived?: number;
  readonly activeCursors?: number;
}

export interface SensorHubHostState {
  readonly overlayOpen?: boolean;
  readonly soundEnabled?: boolean;
  readonly masterVolume?: number;
  readonly mouseTestEnabled?: boolean;
  readonly debugOverlay?: boolean;
  readonly debugOverlayEnabled?: boolean;
  readonly tuioEnabled?: boolean;
  readonly tuioConnected?: boolean;
  readonly tuioPort?: number;
  readonly tuioPackets?: number;
  readonly tuioActiveCursors?: number;
  readonly tuioStatus?: SensorHubTuioStatus | null;
  readonly embedded?: boolean;
}

export type SensorHubCommandName =
  | 'get-diagnostics'
  | 'reset'
  | 'start-sync'
  | 'align-begin'
  | 'toggle-menu'
  | 'cancel-or-menu';

export type SensorHubIncomingMessage =
  | ({ readonly type: 'sensorhub:host-state' } & SensorHubHostState)
  | { readonly type: 'sensorhub:lidar-event'; readonly event: LidarBridgeEvent }
  | { readonly type: 'sensorhub:command'; readonly command: SensorHubCommandName };

export interface WallPulseDiagnostics {
  readonly appId: 'wall-pulse';
  readonly version: '0.2.0';
  readonly tick: number;
  readonly totalHits: number;
  readonly hitsBySource: {
    readonly mouse: number;
    readonly lidar: number;
    readonly tuio: number;
  };
  readonly activeRipples: number;
  readonly alignStep: AlignStep;
  readonly mountSide: MountSide;
  readonly menuOpen: boolean;
  readonly wantCursorVisible: boolean;
  readonly lidarConnected: boolean;
  readonly lidarPort: string;
  readonly lidarBgCaptured: boolean;
  readonly tuioConnected: boolean;
  readonly tuioPackets: number;
  readonly debugOverlay: boolean;
  readonly mouseTestEnabled: boolean;
  readonly soundEnabled: boolean;
  readonly calibration: WallCalibration;
}

export type SensorHubOutgoingMessage =
  | { readonly type: 'sensorhub:child-ready'; readonly appId: 'wall-pulse'; readonly version: '0.2.0' }
  | { readonly type: 'sensorhub:lidar-cmd'; readonly payload: LidarBridgeCommand }
  | { readonly type: 'sensorhub:cursor'; readonly visible: boolean }
  | { readonly type: 'sensorhub:nav'; readonly action: 'return-to-hub' | 'quit' }
  | { readonly type: 'sensorhub:hit-echo'; readonly u: number; readonly v: number; readonly source: 'pointer' }
  | {
      readonly type: 'sensorhub:diagnostics';
      readonly appId: 'wall-pulse';
      readonly version: '0.2.0';
      readonly state: WallPulseDiagnostics;
    };
