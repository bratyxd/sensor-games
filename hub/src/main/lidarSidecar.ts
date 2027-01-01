import { spawn, type ChildProcessWithoutNullStreams } from 'node:child_process';
import { existsSync } from 'node:fs';
import path from 'node:path';
import type {
  LidarBridgeEvent,
  LidarCalibrationPayload,
  LidarSidecarState,
  LidarStatusEvent,
} from '../shared/types.js';
import type { HubLogger } from './logger.js';

export interface LidarSidecarOptions {
  readonly candidatePaths: readonly string[];
  readonly disabled?: boolean;
  readonly initialPort?: string;
  readonly logger?: HubLogger;
  readonly onEvent?: (event: LidarBridgeEvent) => void;
  readonly onStateChange?: (state: LidarSidecarState) => void;
}

const VALID_EVENT_TYPES = new Set<string>([
  'ready',
  'status',
  'hits',
  'debug_dots',
  'calibration',
  'align_event',
  'ports',
]);

export function parseLidarNdjsonLine(line: string): LidarBridgeEvent | null {
  const trimmed = line.trim();
  if (!trimmed || !trimmed.startsWith('{')) {
    return null;
  }
  try {
    const parsed: unknown = JSON.parse(trimmed);
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
      return null;
    }
    const obj = parsed as Record<string, unknown>;
    if (typeof obj.type !== 'string' || !VALID_EVENT_TYPES.has(obj.type)) {
      return null;
    }
    return obj as unknown as LidarBridgeEvent;
  } catch {
    return null;
  }
}

/**
 * Supervises the bundled `LidarBridge.exe` RPLIDAR sidecar:
 * - Parses stdout UTF-8 NDJSON events (`ready`, `status`, `hits`, `debug_dots`, `calibration`, `align_event`, `ports`).
 * - Routes inbound commands from Hub / WallPulse to sidecar stdin.
 * - Automatically restarts on unexpected crashes with capped backoff.
 * - Sends `{"cmd":"shutdown"}` cleanly on `stop()` so the COM port is released before exit.
 */
export class LidarSidecarSupervisor {
  private readonly options: LidarSidecarOptions;
  private child: ChildProcessWithoutNullStreams | null = null;
  private stdoutBuffer = '';
  private stopping = false;
  private restartTimer: ReturnType<typeof setTimeout> | null = null;
  private restartDelayMs = 1000;
  private currentPort: string;
  private debugDotsWanted = false;

  private binaryPath: string | null = null;
  private status: LidarStatusEvent | null = null;
  private calibration: LidarCalibrationPayload | null = null;
  private ports: string[] = ['AUTO'];
  private lastError: string | null = null;

  constructor(options: LidarSidecarOptions) {
    this.options = options;
    this.currentPort = options.initialPort?.trim() || 'AUTO';
    this.binaryPath = this.resolveBinaryPath();
  }

  private resolveBinaryPath(): string | null {
    for (const candidate of this.options.candidatePaths) {
      if (candidate && existsSync(candidate)) {
        return path.resolve(candidate);
      }
    }
    return null;
  }

  public getState(): LidarSidecarState {
    return {
      available: this.binaryPath !== null,
      running: this.child !== null && this.child.exitCode === null,
      disabled: this.options.disabled === true,
      binaryPath: this.binaryPath,
      status: this.status,
      calibration: this.calibration,
      ports: [...this.ports],
      lastError: this.lastError,
    };
  }

  public start(): void {
    this.stopping = false;
    if (this.options.disabled) {
      this.options.logger?.info('lidar', 'LidarBridge sidecar disabled via --no-lidar.');
      this.emitState();
      return;
    }

    this.binaryPath = this.resolveBinaryPath();
    if (!this.binaryPath) {
      this.lastError = 'LidarBridge.exe not found.';
      this.options.logger?.warn('lidar', `LidarBridge.exe not found in candidates: ${this.options.candidatePaths.join(', ')}`);
      this.emitState();
      return;
    }

    this.spawnSidecar();
  }

  private spawnSidecar(): void {
    if (this.stopping || !this.binaryPath) {
      return;
    }

    if (this.restartTimer !== null) {
      clearTimeout(this.restartTimer);
      this.restartTimer = null;
    }

    const args: string[] = [];
    if (this.currentPort && this.currentPort.toUpperCase() !== 'AUTO') {
      args.push('--port', this.currentPort);
    }

    try {
      this.options.logger?.info('lidar', `Spawning ${this.binaryPath} ${args.join(' ')}`.trim());
      const proc = spawn(this.binaryPath, args, {
        stdio: ['pipe', 'pipe', 'pipe'],
        windowsHide: true,
      });
      this.child = proc;
      this.stdoutBuffer = '';
      this.lastError = null;
      this.emitState();

      proc.stdout.setEncoding('utf8');
      proc.stdout.on('data', (chunk: string) => {
        this.stdoutBuffer += chunk;
        let nlIdx = this.stdoutBuffer.indexOf('\n');
        while (nlIdx !== -1) {
          const line = this.stdoutBuffer.slice(0, nlIdx);
          this.stdoutBuffer = this.stdoutBuffer.slice(nlIdx + 1);
          this.handleStdoutLine(line);
          nlIdx = this.stdoutBuffer.indexOf('\n');
        }
      });

      proc.stderr.setEncoding('utf8');
      proc.stderr.on('data', (chunk: string) => {
        const trimmed = chunk.trim();
        if (trimmed) {
          this.options.logger?.warn('lidar-stderr', trimmed);
        }
      });

      proc.on('error', (err) => {
        this.lastError = err.message;
        this.options.logger?.error('lidar', `LidarBridge process error: ${err.message}`);
        if (this.child === proc) {
          this.child = null;
        }
        this.emitState();
        this.scheduleRestart();
      });

      proc.on('exit', (code, signal) => {
        this.options.logger?.info(
          'lidar',
          `LidarBridge exited (code=${String(code)}, signal=${String(signal)}).`,
        );
        if (this.child === proc) {
          this.child = null;
        }
        if (!this.stopping) {
          this.lastError = `Sidecar exited unexpectedly (code=${String(code)})`;
          if (this.status) {
            this.status = {
              ...this.status,
              connected: false,
              scanHz: 0,
              lastMessage: 'LidarBridge reconnecting...',
            };
          }
          this.emitState();
          this.scheduleRestart();
        } else {
          this.emitState();
        }
      });
    } catch (err) {
      this.lastError = err instanceof Error ? err.message : String(err);
      this.options.logger?.error('lidar', `Failed to spawn LidarBridge: ${this.lastError}`);
      this.child = null;
      this.emitState();
      this.scheduleRestart();
    }
  }

  private handleStdoutLine(line: string): void {
    const ev = parseLidarNdjsonLine(line);
    if (!ev) {
      return;
    }

    // Successful traffic resets backoff.
    this.restartDelayMs = 1000;

    if (ev.type === 'ready') {
      this.calibration = ev.calibration;
      this.ports = Array.isArray(ev.ports) && ev.ports.length > 0 ? ev.ports : ['AUTO'];
      this.lastError = null;
      if (this.debugDotsWanted) {
        this.sendCommand({ cmd: 'set_debug_dots', enabled: true });
      }
      this.emitState();
    } else if (ev.type === 'status') {
      this.status = ev;
      this.emitState();
    } else if (ev.type === 'calibration') {
      this.calibration = ev.calibration;
      this.emitState();
    } else if (ev.type === 'align_event') {
      this.calibration = ev.calibration;
      this.emitState();
    } else if (ev.type === 'ports') {
      this.ports = Array.isArray(ev.ports) && ev.ports.length > 0 ? ev.ports : ['AUTO'];
      this.emitState();
    }

    this.options.onEvent?.(ev);
  }

  private scheduleRestart(): void {
    if (this.stopping || this.options.disabled || this.restartTimer !== null) {
      return;
    }
    const delay = this.restartDelayMs;
    this.restartDelayMs = Math.min(5000, this.restartDelayMs * 2);
    this.restartTimer = setTimeout(() => {
      this.restartTimer = null;
      if (!this.stopping) {
        this.spawnSidecar();
      }
    }, delay);
  }

  private emitState(): void {
    this.options.onStateChange?.(this.getState());
  }

  public sendCommand(payload: Record<string, unknown>): boolean {
    if (payload.cmd === 'set_port' && typeof payload.port === 'string') {
      this.currentPort = payload.port.trim() || 'AUTO';
    }
    if (payload.cmd === 'set_debug_dots' && typeof payload.enabled === 'boolean') {
      this.debugDotsWanted = payload.enabled;
    }

    const proc = this.child;
    if (!proc || proc.exitCode !== null || !proc.stdin.writable) {
      return false;
    }

    try {
      proc.stdin.write(`${JSON.stringify(payload)}\n`);
      return true;
    } catch (err) {
      this.options.logger?.warn(
        'lidar',
        `Failed to write command to LidarBridge stdin: ${err instanceof Error ? err.message : String(err)}`,
      );
      return false;
    }
  }

  public async stop(): Promise<void> {
    this.stopping = true;
    if (this.restartTimer !== null) {
      clearTimeout(this.restartTimer);
      this.restartTimer = null;
    }

    const proc = this.child;
    if (!proc || proc.exitCode !== null) {
      this.child = null;
      this.emitState();
      return;
    }

    await new Promise<void>((resolve) => {
      let settled = false;
      const done = (): void => {
        if (settled) return;
        settled = true;
        clearTimeout(killTimer);
        if (this.child === proc) {
          this.child = null;
        }
        resolve();
      };

      const killTimer = setTimeout(() => {
        try {
          proc.kill();
        } catch {
          // Ignore kill errors.
        }
        done();
      }, 1500);

      proc.once('exit', done);

      try {
        if (proc.stdin.writable) {
          proc.stdin.write('{"cmd":"shutdown"}\n');
          proc.stdin.end();
        }
      } catch {
        try {
          proc.kill();
        } catch {
          // Ignore.
        }
      }
    });

    this.emitState();
  }
}
