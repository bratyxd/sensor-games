import type {
  BroughtDisplayInfo,
  HubAppMode,
  HubSettings,
  LidarSidecarState,
  TuioBridgeStatus,
} from '../../shared/types.js';

export interface SettingsDrawerCallbacks {
  onClose(): void;
  onPatchSettings(patch: Partial<HubSettings>): void;
  onApplyTuio(enabled: boolean, port: number, wsEnabled: boolean): void;
  onSelectLidarPort(port: string): void;
  onRefreshLidarPorts(): void;
  onReloadWallPulse(): void;
  onCycleDisplay(): void;
  onLaunchWallPulse(): void;
  onOpenFeedback(): void;
  onReturnToHub(): void;
  onQuit(): void;
}

export interface SettingsDrawerState {
  open: boolean;
  mode: HubAppMode;
  settings: HubSettings;
  displays: readonly BroughtDisplayInfo[];
  tuioStatus: TuioBridgeStatus;
  lidarState: LidarSidecarState;
  wallPulseAvailable: boolean;
}

export class SettingsDrawer {
  public readonly element: HTMLElement;
  private readonly callbacks: SettingsDrawerCallbacks;
  private open = false;

  private readonly cursorToggle: HTMLInputElement;
  private readonly mouseTestToggle: HTMLInputElement;
  private readonly kidsToggle: HTMLInputElement;
  private readonly soundToggle: HTMLInputElement;
  private readonly volumeSlider: HTMLInputElement;
  private readonly volumeLabel: HTMLElement;
  private readonly tuioToggle: HTMLInputElement;
  private readonly tuioPortInput: HTMLInputElement;
  private readonly tuioWsToggle: HTMLInputElement;
  private readonly tuioStatsEl: HTMLElement;
  private readonly lidarPortSelect: HTMLSelectElement;
  private readonly lidarStatsEl: HTMLElement;
  private readonly debugToggle: HTMLInputElement;
  private readonly fullscreenToggle: HTMLInputElement;
  private readonly displayLabelEl: HTMLElement;
  private readonly wallPulseBtn: HTMLButtonElement;
  private readonly returnHubBtn: HTMLButtonElement;

  constructor(callbacks: SettingsDrawerCallbacks) {
    this.callbacks = callbacks;
    this.element = document.createElement('div');
    this.element.className = 'drawer-scrim hidden';
    this.element.innerHTML = `
      <aside class="settings-drawer" role="dialog" aria-label="SensorHub Settings">
        <div class="drawer-header">
          <h2>STAFF MENU &amp; SETTINGS</h2>
          <button type="button" class="btn" data-action="close">Close (ESC)</button>
        </div>

        <div class="drawer-body">
          <div class="settings-section">
            <h3>Play &amp; Ergonomics</h3>
            <label class="setting-row">
              <span>Show Mouse Cursor in Play</span>
              <input type="checkbox" class="toggle-switch" data-field="mouseCursorVisible" />
            </label>
            <label class="setting-row">
              <span>Mouse Test Click (Simulate Wall Hits)</span>
              <input type="checkbox" class="toggle-switch" data-field="mouseTestClickEnabled" />
            </label>
            <label class="setting-row">
              <span>Kids Mode (Lower Reach &amp; Bigger Targets)</span>
              <input type="checkbox" class="toggle-switch" data-field="kidsMode" />
            </label>
          </div>

          <div class="settings-section">
            <h3>Audio</h3>
            <label class="setting-row">
              <span>Sound Enabled</span>
              <input type="checkbox" class="toggle-switch" data-field="soundEnabled" />
            </label>
            <div class="setting-row">
              <span>Master Volume (<span data-role="volume-label">100%</span>)</span>
              <input type="range" min="0" max="100" step="1" class="range-slider" data-field="masterVolume" />
            </div>
          </div>

          <div class="settings-section">
            <h3>TUIO 1.1 Sensor (UDP)</h3>
            <label class="setting-row">
              <span>TUIO Enabled</span>
              <input type="checkbox" class="toggle-switch" data-field="tuioEnabled" />
            </label>
            <div class="setting-row">
              <span>TUIO UDP Port</span>
              <div class="setting-controls">
                <input type="number" min="1" max="65535" class="input-dark input-port" data-field="tuioPort" />
                <button type="button" class="btn" data-action="apply-tuio">Apply</button>
              </div>
            </div>
            <label class="setting-row">
              <span>Local WS Relay (:3334)</span>
              <input type="checkbox" class="toggle-switch" data-field="tuioWsRelayEnabled" />
            </label>
            <div class="setting-sub" data-role="tuio-stats">Listening: — · Packets: 0</div>
          </div>

          <div class="settings-section">
            <h3>RPLIDAR &amp; WallPulse</h3>
            <div class="setting-row">
              <span>LiDAR Port</span>
              <div class="setting-controls">
                <select class="select-dark" data-field="lidarPort"></select>
                <button type="button" class="btn" data-action="refresh-ports" title="Rescan COM ports">Scan</button>
              </div>
            </div>
            <div class="setting-sub" data-role="lidar-stats">Status: Offline</div>
            <div class="drawer-actions-grid">
              <button type="button" class="btn" data-action="reload-wallpulse">Reload WallPulse Settings</button>
              <button type="button" class="btn btn-wallpulse" data-action="launch-wallpulse">WallPulse Calibration (O)</button>
            </div>
          </div>

          <div class="settings-section">
            <h3>Display &amp; Debug</h3>
            <label class="setting-row">
              <span>Debug Crosshairs &amp; LiDAR Dots</span>
              <input type="checkbox" class="toggle-switch" data-field="debugOverlayEnabled" />
            </label>
            <div class="setting-row">
              <div>
                <div>Projector Display</div>
                <div class="setting-sub" data-role="display-label">Primary Display</div>
              </div>
              <button type="button" class="btn" data-action="cycle-display">Cycle Display</button>
            </div>
            <label class="setting-row">
              <span>Borderless Fullscreen (F11)</span>
              <input type="checkbox" class="toggle-switch" data-field="borderlessFullscreen" />
            </label>
          </div>

          <div class="settings-section">
            <h3>Hub Navigation</h3>
            <div class="drawer-actions-grid">
              <button type="button" class="btn" data-action="feedback">Send Feedback</button>
              <button type="button" class="btn btn-primary" data-action="return-hub">Return to Hub</button>
            </div>
            <button type="button" class="btn btn-danger" data-action="quit">Quit SensorHub</button>
          </div>
        </div>
      </aside>
    `;

    this.cursorToggle = this.element.querySelector('[data-field="mouseCursorVisible"]')!;
    this.mouseTestToggle = this.element.querySelector('[data-field="mouseTestClickEnabled"]')!;
    this.kidsToggle = this.element.querySelector('[data-field="kidsMode"]')!;
    this.soundToggle = this.element.querySelector('[data-field="soundEnabled"]')!;
    this.volumeSlider = this.element.querySelector('[data-field="masterVolume"]')!;
    this.volumeLabel = this.element.querySelector('[data-role="volume-label"]')!;
    this.tuioToggle = this.element.querySelector('[data-field="tuioEnabled"]')!;
    this.tuioPortInput = this.element.querySelector('[data-field="tuioPort"]')!;
    this.tuioWsToggle = this.element.querySelector('[data-field="tuioWsRelayEnabled"]')!;
    this.tuioStatsEl = this.element.querySelector('[data-role="tuio-stats"]')!;
    this.lidarPortSelect = this.element.querySelector('[data-field="lidarPort"]')!;
    this.lidarStatsEl = this.element.querySelector('[data-role="lidar-stats"]')!;
    this.debugToggle = this.element.querySelector('[data-field="debugOverlayEnabled"]')!;
    this.fullscreenToggle = this.element.querySelector('[data-field="borderlessFullscreen"]')!;
    this.displayLabelEl = this.element.querySelector('[data-role="display-label"]')!;
    this.wallPulseBtn = this.element.querySelector('[data-action="launch-wallpulse"]')!;
    this.returnHubBtn = this.element.querySelector('[data-action="return-hub"]')!;

    this.element.addEventListener('click', (event) => {
      if (event.target === this.element) {
        this.callbacks.onClose();
        return;
      }
      const btn = (event.target as HTMLElement | null)?.closest<HTMLElement>('[data-action]');
      if (!btn) return;
      switch (btn.dataset.action) {
        case 'close':
          this.callbacks.onClose();
          break;
        case 'apply-tuio': {
          const parsedPort = Number.parseInt(this.tuioPortInput.value, 10);
          const safePort = Number.isInteger(parsedPort) && parsedPort >= 1 && parsedPort <= 65535 ? parsedPort : 3333;
          this.callbacks.onApplyTuio(this.tuioToggle.checked, safePort, this.tuioWsToggle.checked);
          break;
        }
        case 'refresh-ports':
          this.callbacks.onRefreshLidarPorts();
          break;
        case 'reload-wallpulse':
          this.callbacks.onReloadWallPulse();
          break;
        case 'launch-wallpulse':
          this.callbacks.onLaunchWallPulse();
          break;
        case 'cycle-display':
          this.callbacks.onCycleDisplay();
          break;
        case 'feedback':
          this.callbacks.onOpenFeedback();
          break;
        case 'return-hub':
          this.callbacks.onReturnToHub();
          break;
        case 'quit':
          this.callbacks.onQuit();
          break;
        default:
          break;
      }
    });

    this.cursorToggle.addEventListener('change', () => {
      this.callbacks.onPatchSettings({ mouseCursorVisible: this.cursorToggle.checked });
    });
    this.mouseTestToggle.addEventListener('change', () => {
      this.callbacks.onPatchSettings({ mouseTestClickEnabled: this.mouseTestToggle.checked });
    });
    this.kidsToggle.addEventListener('change', () => {
      this.callbacks.onPatchSettings({ kidsMode: this.kidsToggle.checked });
    });
    this.soundToggle.addEventListener('change', () => {
      this.callbacks.onPatchSettings({ soundEnabled: this.soundToggle.checked });
    });
    this.volumeSlider.addEventListener('input', () => {
      const pct = Math.max(0, Math.min(100, Number(this.volumeSlider.value) || 0));
      this.volumeLabel.textContent = `${pct}%`;
      this.callbacks.onPatchSettings({ masterVolume: pct / 100 });
    });
    this.tuioToggle.addEventListener('change', () => {
      const port = Number.parseInt(this.tuioPortInput.value, 10) || 3333;
      this.callbacks.onApplyTuio(this.tuioToggle.checked, port, this.tuioWsToggle.checked);
    });
    this.tuioWsToggle.addEventListener('change', () => {
      const port = Number.parseInt(this.tuioPortInput.value, 10) || 3333;
      this.callbacks.onApplyTuio(this.tuioToggle.checked, port, this.tuioWsToggle.checked);
    });
    this.lidarPortSelect.addEventListener('change', () => {
      this.callbacks.onSelectLidarPort(this.lidarPortSelect.value);
    });
    this.debugToggle.addEventListener('change', () => {
      this.callbacks.onPatchSettings({
        debugOverlayEnabled: this.debugToggle.checked,
        showCrosshairs: this.debugToggle.checked,
      });
    });
    this.fullscreenToggle.addEventListener('change', () => {
      this.callbacks.onPatchSettings({ borderlessFullscreen: this.fullscreenToggle.checked });
    });
  }

  public isOpen(): boolean {
    return this.open;
  }

  public render(state: SettingsDrawerState): void {
    this.open = state.open;
    this.element.classList.toggle('hidden', !state.open);

    const s = state.settings;
    this.cursorToggle.checked = s.mouseCursorVisible;
    this.mouseTestToggle.checked = s.mouseTestClickEnabled;
    this.kidsToggle.checked = s.kidsMode;
    this.soundToggle.checked = s.soundEnabled;

    const volPct = Math.round(s.masterVolume * 100);
    if (document.activeElement !== this.volumeSlider) {
      this.volumeSlider.value = String(volPct);
    }
    this.volumeLabel.textContent = `${volPct}%`;

    this.tuioToggle.checked = s.tuioEnabled;
    this.tuioWsToggle.checked = s.tuioWsRelayEnabled;
    if (document.activeElement !== this.tuioPortInput) {
      this.tuioPortInput.value = String(s.tuioPort);
    }

    const t = state.tuioStatus;
    this.tuioStatsEl.textContent = t.listening
      ? `UDP :${t.udpPort} · Packets: ${t.packetsReceived} · Frames: ${t.framesEmitted} · Active: ${t.activeCursors}${t.wsPort ? ` · WS :${t.wsPort}` : ''}`
      : t.enabled
        ? 'TUIO UDP not bound (check port conflict)'
        : 'TUIO UDP disabled';

    const ports = Array.from(new Set(['AUTO', ...state.lidarState.ports, s.lidarPort]));
    const currentOpts = Array.from(this.lidarPortSelect.options).map((o) => o.value);
    if (currentOpts.join(',') !== ports.join(',')) {
      this.lidarPortSelect.innerHTML = '';
      for (const p of ports) {
        const opt = document.createElement('option');
        opt.value = p;
        opt.textContent = p;
        this.lidarPortSelect.appendChild(opt);
      }
    }
    this.lidarPortSelect.value = s.lidarPort;

    const ls = state.lidarState.status;
    if (state.lidarState.disabled) {
      this.lidarStatsEl.textContent = 'Sidecar disabled (--no-lidar)';
    } else if (ls?.connected) {
      this.lidarStatsEl.textContent = `Connected on ${ls.resolvedPort || ls.port} · ${ls.scanHz.toFixed(1)} Hz · Wall ${Math.round(ls.wallWidthMm)}x${Math.round(ls.wallHeightMm)}mm · BG ${ls.bgCaptured ? 'Captured' : 'Not Captured'}`;
    } else if (state.lidarState.running) {
      this.lidarStatsEl.textContent = ls?.lastMessage || 'Searching for RPLIDAR...';
    } else {
      this.lidarStatsEl.textContent = state.lidarState.lastError || 'LidarBridge sidecar offline';
    }

    this.debugToggle.checked = s.debugOverlayEnabled || s.showCrosshairs;
    this.fullscreenToggle.checked = s.borderlessFullscreen;

    const disp =
      s.displayIndex >= 0 && s.displayIndex < state.displays.length
        ? state.displays[s.displayIndex]
        : state.displays.find((d) => d.primary) ?? state.displays[0];
    this.displayLabelEl.textContent = disp
      ? `Display ${disp.index + 1}${disp.primary ? ' (Primary)' : ''} · ${disp.bounds.width}×${disp.bounds.height}`
      : 'Primary Display';

    this.wallPulseBtn.disabled = !state.wallPulseAvailable;
    this.returnHubBtn.disabled = state.mode === 'hub';
  }
}
