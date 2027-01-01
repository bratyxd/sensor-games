import './styles.css';
import type { BroughtDesktopBridge } from 'brought/core';
import {
  HUB_IPC,
  HUB_VERSION,
  type BroughtDisplayInfo,
  type HubAppMode,
  type HubBootstrapPayload,
  type HubGameViewModel,
  type HubSettings,
  type LidarBridgeEvent,
  type LidarSidecarState,
  type RefreshProgressSnapshot,
  type TuioBridgeStatus,
  type TuioFrame,
} from '../shared/types.js';
import { DebugOverlayCanvas } from './debugCanvas.js';
import {
  createCommandMessage,
  createHostStateMessage,
  createLidarEventMessage,
  createLidarHitsPostMessage,
  createTuioPostMessage,
  HubInputUnifier,
  resolveWallPulseFallbackCommand,
  shouldPushTuioStatusToChild,
  type DebugHitSource,
} from './inputBridge.js';
import { FeedbackModal } from './ui/feedbackModal.js';
import { LauncherView } from './ui/launcher.js';
import { RefreshModal } from './ui/refreshModal.js';
import { SettingsDrawer } from './ui/settingsDrawer.js';

declare global {
  interface Window {
    readonly broughtDesktop?: BroughtDesktopBridge;
  }
}

class SensorHubApp {
  private readonly desktop = window.broughtDesktop;
  private readonly root: HTMLElement;
  private readonly appHost: HTMLElement;
  private readonly iframe: HTMLIFrameElement;
  private readonly cornerMenuBtn: HTMLButtonElement;
  private readonly debugCanvas: DebugOverlayCanvas;
  private readonly inputUnifier = new HubInputUnifier();

  private launcher!: LauncherView;
  private settingsDrawer!: SettingsDrawer;
  private refreshModal!: RefreshModal;
  private feedbackModal!: FeedbackModal;

  private mode: HubAppMode = 'hub';
  private activeGame: HubGameViewModel | null = null;
  private games: HubGameViewModel[] = [];
  private settings!: HubSettings;
  private displays: readonly BroughtDisplayInfo[] = [];
  private tuioStatus: TuioBridgeStatus = {
    enabled: false,
    listening: false,
    udpPort: null,
    udpHost: null,
    wsPort: null,
    packetsReceived: 0,
    framesEmitted: 0,
    activeCursors: 0,
    lastFrameAt: null,
  };
  private lidarState: LidarSidecarState = {
    available: false,
    running: false,
    disabled: false,
    binaryPath: null,
    status: null,
    calibration: null,
    ports: ['AUTO'],
    lastError: null,
  };
  private wallPulseAvailable = false;
  private wallPulseUrl = 'brought://wallpulse/index.html';
  private bannerText = '';
  private lastChildDiagnostics = '';
  private pendingDiagResolve: ((text: string) => void) | null = null;
  private focusRafId: number | null = null;
  private focusingChild = false;
  private lastTuioHostStatePushAtMs = 0;

  constructor(mountEl: HTMLElement) {
    this.root = document.createElement('div');
    this.root.className = 'hub-root';
    mountEl.appendChild(this.root);

    // Embedded active app iframe host (game or WallPulse)
    this.appHost = document.createElement('div');
    this.appHost.className = 'app-host hidden';
    this.iframe = document.createElement('iframe');
    this.iframe.className = 'app-iframe';
    this.iframe.allow = 'autoplay; fullscreen';
    this.appHost.appendChild(this.iframe);
    this.root.appendChild(this.appHost);

    // Transparent pointer-events:none debug overlay canvas
    const canvasEl = document.createElement('canvas');
    canvasEl.className = 'debug-canvas';
    this.root.appendChild(canvasEl);
    this.debugCanvas = new DebugOverlayCanvas(canvasEl);

    // Permanent corner Menu (ESC) pill (never bleeds clicks into iframe)
    this.cornerMenuBtn = document.createElement('button');
    this.cornerMenuBtn.type = 'button';
    this.cornerMenuBtn.className = 'corner-menu-pill pos-launcher';
    this.cornerMenuBtn.innerHTML = '<span>Menu</span><span class="kbd">ESC</span>';
    this.cornerMenuBtn.addEventListener('pointerdown', (e) => e.stopPropagation());
    this.cornerMenuBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      this.toggleSettingsDrawer();
    });
    this.root.appendChild(this.cornerMenuBtn);
  }

  public async init(): Promise<void> {
    if (!this.desktop?.hub) {
      this.root.innerHTML = `<div class="empty-library"><h2>SensorHub Desktop Bridge Missing</h2><p>Launch SensorHub via Electron.</p></div>`;
      return;
    }

    const bootstrap = await this.desktop.hub.invoke<HubBootstrapPayload>(HUB_IPC.bootstrap);
    this.settings = bootstrap.settings;
    this.games = bootstrap.games;
    this.displays = bootstrap.displays;
    this.tuioStatus = bootstrap.tuioStatus;
    this.lidarState = bootstrap.lidarState;
    this.wallPulseAvailable = bootstrap.wallPulseAvailable;
    this.wallPulseUrl = bootstrap.wallPulseUrl;
    this.bannerText = bootstrap.startupReport.summaryBanner;

    this.launcher = new LauncherView(bootstrap.hubVersion || HUB_VERSION, {
      onPlayGame: (slug) => this.launchGame(slug),
      onLaunchWallPulse: () => this.launchWallPulse(),
      onRefreshGames: () => void this.openRefreshModal(),
      onOpenSettings: () => this.setSettingsDrawerOpen(true),
      onOpenFeedback: () => void this.openFeedbackModal(),
      onDismissBanner: () => {
        this.bannerText = '';
        this.renderLauncher();
      },
    });
    this.root.appendChild(this.launcher.element);

    this.settingsDrawer = new SettingsDrawer({
      onClose: () => this.setSettingsDrawerOpen(false),
      onPatchSettings: (patch) => void this.patchSettings(patch),
      onApplyTuio: (enabled, port, wsEnabled) =>
        void this.patchSettings({
          tuioEnabled: enabled,
          tuioPort: port,
          tuioWsRelayEnabled: wsEnabled,
        }),
      onSelectLidarPort: (port) => void this.patchSettings({ lidarPort: port }),
      onRefreshLidarPorts: () => this.sendLidarCmd({ cmd: 'list_ports' }),
      onReloadWallPulse: () => this.sendLidarCmd({ cmd: 'reload_calibration' }),
      onCycleDisplay: () => void this.cycleDisplay(),
      onLaunchWallPulse: () => {
        this.setSettingsDrawerOpen(false);
        this.launchWallPulse();
      },
      onOpenFeedback: () => {
        this.setSettingsDrawerOpen(false);
        void this.openFeedbackModal();
      },
      onReturnToHub: () => {
        this.setSettingsDrawerOpen(false);
        this.returnToHub();
      },
      onQuit: () => void this.desktop?.quit(),
    });
    this.root.appendChild(this.settingsDrawer.element);

    this.refreshModal = new RefreshModal({
      onCancel: () => void this.desktop?.hub?.invoke(HUB_IPC.refreshCancel),
      onRetry: () => void this.startRefresh(),
      onClose: () => {
        this.refreshModal.close();
        this.syncOverlayState();
      },
    });
    this.root.appendChild(this.refreshModal.element);

    this.feedbackModal = new FeedbackModal({
      onClose: () => {
        this.feedbackModal.close();
        this.syncOverlayState();
      },
      onSubmit: async (req) => {
        const gameDiagnostics = await this.collectChildDiagnostics();
        return this.desktop!.hub!.invoke(HUB_IPC.submitFeedback, {
          ...req,
          gameId: this.mode === 'game' ? this.activeGame?.id : this.mode === 'wallpulse' ? 'wall-pulse' : null,
          gameVersion: this.mode === 'game' ? this.activeGame?.version : this.mode === 'wallpulse' ? '0.2.0' : null,
          gameDiagnostics,
        });
      },
    });
    this.root.appendChild(this.feedbackModal.element);

    this.bindDesktopEvents();
    this.bindIframeBridge();
    this.bindParentFocusAndKeyboardFallback();
    this.bindLauncherPointerFeedback();
    this.applyDebugOverlayOptions();
    this.renderLauncher();
    this.renderSettingsDrawer();

    // Honor CLI startup mode (--mode wallpulse or --launch-game <slug>)
    if (bootstrap.initialMode === 'game' && bootstrap.initialGameSlug) {
      this.launchGame(bootstrap.initialGameSlug);
    } else if (bootstrap.initialMode === 'wallpulse') {
      this.launchWallPulse();
    } else {
      this.returnToHub();
    }
  }

  private isAnyOverlayOpen(): boolean {
    return (
      this.settingsDrawer.isOpen() ||
      this.refreshModal.isOpen() ||
      this.feedbackModal.isOpen()
    );
  }

  private syncOverlayState(): void {
    const open = this.isAnyOverlayOpen();
    void this.desktop?.hub?.invoke(HUB_IPC.setOverlayOpen, { open });
    this.postHostStateToChild();
    if (!open && this.mode !== 'hub') {
      this.focusActiveChild();
    }
  }

  private focusActiveChild(): void {
    if (this.mode === 'hub' || this.isAnyOverlayOpen() || this.focusingChild) {
      return;
    }

    const focusNow = (): void => {
      if (this.mode === 'hub' || this.isAnyOverlayOpen()) {
        return;
      }
      this.focusingChild = true;
      try {
        if (
          document.activeElement instanceof HTMLElement &&
          document.activeElement !== this.iframe &&
          document.activeElement !== document.body
        ) {
          document.activeElement.blur();
        }
        this.iframe.focus({ preventScroll: true });
        this.iframe.contentWindow?.focus();
      } catch {
        // Ignore cross-origin / detached iframe focus races during navigation.
      } finally {
        this.focusingChild = false;
      }
    };

    focusNow();
    if (this.focusRafId !== null) {
      cancelAnimationFrame(this.focusRafId);
    }
    this.focusRafId = requestAnimationFrame(() => {
      this.focusRafId = null;
      focusNow();
    });
  }

  private updateCornerMenuButton(): void {
    if (this.mode === 'wallpulse') {
      this.cornerMenuBtn.innerHTML = '<span>Hub Settings</span>';
      this.cornerMenuBtn.title = 'Open SensorHub Settings';
      this.cornerMenuBtn.classList.remove('pos-launcher');
      this.cornerMenuBtn.classList.add('pos-bottom-right');
    } else if (this.mode === 'game') {
      this.cornerMenuBtn.innerHTML = '<span>Menu</span><span class="kbd">ESC</span>';
      this.cornerMenuBtn.title = 'Open SensorHub Menu (ESC)';
      this.cornerMenuBtn.classList.remove('pos-bottom-right', 'pos-launcher');
    } else {
      this.cornerMenuBtn.innerHTML = '<span>Menu</span><span class="kbd">ESC</span>';
      this.cornerMenuBtn.title = 'Open SensorHub Menu (ESC)';
      this.cornerMenuBtn.classList.remove('pos-bottom-right');
      this.cornerMenuBtn.classList.add('pos-launcher');
    }
  }

  private setSettingsDrawerOpen(open: boolean): void {
    if (this.refreshModal.isBlocking()) {
      return;
    }
    this.settingsDrawer.render({
      open,
      mode: this.mode,
      settings: this.settings,
      displays: this.displays,
      tuioStatus: this.tuioStatus,
      lidarState: this.lidarState,
      wallPulseAvailable: this.wallPulseAvailable,
    });
    this.syncOverlayState();
  }

  private toggleSettingsDrawer(): void {
    if (this.feedbackModal.isOpen()) {
      this.feedbackModal.close();
      this.syncOverlayState();
      return;
    }
    if (this.refreshModal.isOpen()) {
      if (!this.refreshModal.isBlocking()) {
        this.refreshModal.close();
        this.syncOverlayState();
      }
      return;
    }
    this.setSettingsDrawerOpen(!this.settingsDrawer.isOpen());
  }

  private async openRefreshModal(): Promise<void> {
    this.setSettingsDrawerOpen(false);
    this.refreshModal.open();
    this.syncOverlayState();
    await this.startRefresh();
  }

  private async startRefresh(): Promise<void> {
    const snap = await this.desktop!.hub!.invoke<RefreshProgressSnapshot>(HUB_IPC.refreshStart);
    this.refreshModal.render(snap);
  }

  private async openFeedbackModal(): Promise<void> {
    const context =
      this.mode === 'game' && this.activeGame
        ? `${this.activeGame.title} v${this.activeGame.version}`
        : this.mode === 'wallpulse'
          ? 'WallPulse Calibration'
          : 'SensorHub Launcher';
    this.feedbackModal.open(context);
    this.syncOverlayState();
  }

  private async patchSettings(patch: Partial<HubSettings>): Promise<void> {
    const updated = await this.desktop!.hub!.invoke<HubSettings>(HUB_IPC.updateSettings, patch);
    this.settings = updated;
    this.applyDebugOverlayOptions();
    this.renderSettingsDrawer();
    this.postHostStateToChild();
  }

  private async cycleDisplay(): Promise<void> {
    const res = await this.desktop!.hub!.invoke<{
      displays: readonly BroughtDisplayInfo[];
      settings: HubSettings;
    }>(HUB_IPC.cycleDisplay);
    this.displays = res.displays;
    this.settings = res.settings;
    this.renderSettingsDrawer();
  }

  private sendLidarCmd(payload: Record<string, unknown>): void {
    this.desktop?.hub?.send(HUB_IPC.lidarCmd, payload);
  }

  private applyDebugOverlayOptions(): void {
    const showCrosshairs = this.settings.debugOverlayEnabled || this.settings.showCrosshairs;
    this.debugCanvas.setOptions({
      showCrosshairs,
      showDots: this.settings.debugOverlayEnabled,
    });
  }

  private renderLauncher(): void {
    this.launcher.render({
      hubVersion: HUB_VERSION,
      games: this.games,
      lidarState: this.lidarState,
      tuioStatus: this.tuioStatus,
      wallPulseAvailable: this.wallPulseAvailable,
      bannerText: this.bannerText,
    });
  }

  private renderSettingsDrawer(): void {
    this.settingsDrawer.render({
      open: this.settingsDrawer.isOpen(),
      mode: this.mode,
      settings: this.settings,
      displays: this.displays,
      tuioStatus: this.tuioStatus,
      lidarState: this.lidarState,
      wallPulseAvailable: this.wallPulseAvailable,
    });
  }

  // ── Mode Switching (Hub <-> Game <-> WallPulse) ─────────────────────────

  private returnToHub(): void {
    if (this.focusRafId !== null) {
      cancelAnimationFrame(this.focusRafId);
      this.focusRafId = null;
    }
    this.mode = 'hub';
    this.activeGame = null;
    this.lastChildDiagnostics = '';
    this.iframe.src = 'about:blank';
    this.appHost.classList.add('hidden');
    this.launcher.setVisible(true);
    this.updateCornerMenuButton();
    void this.desktop?.hub?.invoke(HUB_IPC.setActiveMode, { mode: 'hub' });
    this.renderLauncher();
    this.renderSettingsDrawer();
  }

  private launchGame(slug: string): void {
    const game = this.games.find((g) => g.id.toLowerCase() === slug.toLowerCase());
    if (!game || !game.playable) {
      this.bannerText = game
        ? `Cannot launch ${game.title}: click Refresh Games to repair.`
        : `Game "${slug}" is not installed.`;
      this.renderLauncher();
      return;
    }

    this.mode = 'game';
    this.activeGame = game;
    this.lastChildDiagnostics = '';
    this.launcher.setVisible(false);
    this.appHost.classList.remove('hidden');
    this.updateCornerMenuButton();
    this.iframe.src = game.gameUrl;
    void this.desktop?.hub?.invoke(HUB_IPC.setActiveMode, { mode: 'game' });
    this.renderSettingsDrawer();
    this.focusActiveChild();
  }

  private launchWallPulse(): void {
    if (!this.wallPulseAvailable) {
      this.bannerText = 'WallPulse calibration app is not bundled yet.';
      this.renderLauncher();
      return;
    }

    this.mode = 'wallpulse';
    this.activeGame = null;
    this.lastChildDiagnostics = '';
    this.launcher.setVisible(false);
    this.appHost.classList.remove('hidden');
    this.updateCornerMenuButton();
    this.iframe.src = this.wallPulseUrl;
    void this.desktop?.hub?.invoke(HUB_IPC.setActiveMode, { mode: 'wallpulse' });
    this.renderSettingsDrawer();
    this.focusActiveChild();
  }

  // ── Parent <-> Child Iframe Protocol ────────────────────────────────────

  private postToChild(message: unknown): void {
    if (this.mode === 'hub') {
      return;
    }
    const target = this.iframe.contentWindow;
    if (!target) {
      return;
    }
    try {
      target.postMessage(message, '*');
    } catch {
      // Ignore postMessage race while iframe navigates.
    }
  }

  private postHostStateToChild(): void {
    if (this.mode === 'hub') {
      return;
    }
    this.lastTuioHostStatePushAtMs = performance.now();
    this.postToChild(
      createHostStateMessage({
        overlayOpen: this.isAnyOverlayOpen(),
        settings: this.settings,
        cursorVisible: this.isAnyOverlayOpen() || this.settings.mouseCursorVisible,
        tuioStatus: this.tuioStatus,
        lidarState: this.lidarState,
      }),
    );
  }

  private hydrateWallPulseLidarState(): void {
    if (this.mode !== 'wallpulse') {
      return;
    }
    if (this.lidarState.calibration) {
      this.postToChild(
        createLidarEventMessage({
          type: 'ready',
          version: '1.0.0',
          calibration: this.lidarState.calibration,
          ports: this.lidarState.ports,
        }),
      );
    }
    if (this.lidarState.status) {
      this.postToChild(createLidarEventMessage(this.lidarState.status));
    }
  }

  private async collectChildDiagnostics(): Promise<string> {
    if (this.mode === 'hub') {
      return '';
    }
    return new Promise<string>((resolve) => {
      const timer = setTimeout(() => {
        if (this.pendingDiagResolve === finish) {
          this.pendingDiagResolve = null;
        }
        resolve(this.lastChildDiagnostics);
      }, 450);

      const finish = (text: string): void => {
        clearTimeout(timer);
        this.pendingDiagResolve = null;
        resolve(text);
      };

      this.pendingDiagResolve = finish;
      this.postToChild(createCommandMessage('get-diagnostics'));
    });
  }

  private bindIframeBridge(): void {
    this.iframe.addEventListener('load', () => {
      if (this.mode !== 'hub') {
        this.postHostStateToChild();
        this.hydrateWallPulseLidarState();
        this.focusActiveChild();
      }
    });

    window.addEventListener('message', (event: MessageEvent) => {
      if (this.mode === 'hub' || event.source !== this.iframe.contentWindow) {
        return;
      }
      const data = event.data;
      if (typeof data !== 'object' || data === null) {
        return;
      }
      const msg = data as Record<string, unknown>;
      const type = msg.type;

      if (type === 'sensorhub:child-ready') {
        this.postHostStateToChild();
        this.hydrateWallPulseLidarState();
        this.focusActiveChild();
      } else if (type === 'sensorhub:lidar-cmd') {
        const payload = msg.payload;
        if (typeof payload === 'object' && payload !== null && !Array.isArray(payload)) {
          this.sendLidarCmd(payload as Record<string, unknown>);
        }
      } else if (type === 'sensorhub:cursor') {
        void this.desktop?.hub?.invoke(HUB_IPC.setChildCursorRequest, {
          visible: Boolean(msg.visible),
        });
      } else if (type === 'sensorhub:nav') {
        const action = typeof msg.action === 'string' ? msg.action.toLowerCase() : '';
        if (action === 'return-to-hub' || action === 'hub') {
          this.returnToHub();
        } else if (action === 'quit') {
          void this.desktop?.quit();
        } else if (action === 'wallpulse') {
          this.launchWallPulse();
        } else if (action === 'settings') {
          this.setSettingsDrawerOpen(true);
        } else if (action === 'feedback') {
          void this.openFeedbackModal();
        }
      } else if (type === 'sensorhub:diagnostics') {
        const diagText =
          typeof msg.text === 'string'
            ? msg.text
            : JSON.stringify(
                {
                  appId: msg.appId,
                  summary: msg.summary,
                  state: msg.state,
                },
                null,
                2,
              );
        this.lastChildDiagnostics = diagText;
        this.pendingDiagResolve?.(diagText);
      } else if (type === 'sensorhub:hit-echo') {
        const u = typeof msg.u === 'number' ? msg.u : typeof msg.x === 'number' ? msg.x : null;
        const v = typeof msg.v === 'number' ? msg.v : typeof msg.y === 'number' ? msg.y : null;
        if (u !== null && v !== null) {
          const src: DebugHitSource =
            msg.source === 'tuio' ? 'tuio' : msg.source === 'lidar' ? 'lidar' : 'pointer';
          this.debugCanvas.pushHitRing(u, v, src);
        }
      }
    });
  }

  // ── Desktop IPC & Sensor Routing (TUIO + RPLIDAR + Mouse) ──────────────

  private bindDesktopEvents(): void {
    const desktop = this.desktop!;

    desktop.onWindowModeChange((winMode) => {
      const nextFs = winMode !== 'windowed';
      if (this.settings.borderlessFullscreen !== nextFs) {
        this.settings = { ...this.settings, borderlessFullscreen: nextFs };
        this.renderSettingsDrawer();
      }
    });

    desktop.tuio?.onFrame((frame: TuioFrame) => {
      this.handleTuioFrame(frame);
    });

    desktop.hub?.onMessage((msg) => {
      switch (msg.channel) {
        case HUB_IPC.evLidarEvent:
          this.handleLidarEvent(msg.payload as LidarBridgeEvent);
          break;
        case HUB_IPC.evLidarState:
          this.lidarState = msg.payload as LidarSidecarState;
          this.launcher.updateSensors(this.lidarState, this.tuioStatus);
          if (this.settingsDrawer.isOpen()) {
            this.renderSettingsDrawer();
          }
          break;
        case HUB_IPC.evTuioStatus: {
          const prevTuio = this.tuioStatus;
          const nextTuio = msg.payload as TuioBridgeStatus;
          this.tuioStatus = nextTuio;
          this.launcher.updateSensors(this.lidarState, this.tuioStatus);
          if (this.settingsDrawer.isOpen()) {
            this.renderSettingsDrawer();
          }
          const nowMs = performance.now();
          if (
            this.mode !== 'hub' &&
            shouldPushTuioStatusToChild(prevTuio, nextTuio, this.lastTuioHostStatePushAtMs, nowMs)
          ) {
            this.postHostStateToChild();
          }
          break;
        }
        case HUB_IPC.evRefreshProgress:
          this.refreshModal.render(msg.payload as RefreshProgressSnapshot);
          break;
        case HUB_IPC.evGamesUpdated:
          this.games = msg.payload as HubGameViewModel[];
          this.renderLauncher();
          break;
        case HUB_IPC.evSettingsUpdated:
          this.settings = msg.payload as HubSettings;
          this.applyDebugOverlayOptions();
          this.renderSettingsDrawer();
          this.postHostStateToChild();
          break;
        case HUB_IPC.evShortcut: {
          const key = (msg.payload as { key?: string } | undefined)?.key;
          if (key === 'Escape') {
            this.toggleSettingsDrawer();
          } else if (key === 'O' && this.mode === 'hub' && !this.isAnyOverlayOpen()) {
            this.launchWallPulse();
          }
          break;
        }
        default:
          break;
      }
    });
  }

  private bindParentFocusAndKeyboardFallback(): void {
    window.addEventListener('focus', () => {
      if (this.mode !== 'hub' && !this.isAnyOverlayOpen()) {
        this.focusActiveChild();
      }
    });

    window.addEventListener('keydown', (event: KeyboardEvent) => {
      if (this.mode === 'hub' || this.isAnyOverlayOpen()) {
        return;
      }
      if (event.ctrlKey || event.altKey || event.metaKey) {
        return;
      }

      // If a key somehow landed on the parent Hub document instead of the embedded child iframe,
      // immediately restore OOPIF focus and forward WallPulse's critical O / ESC commands.
      this.focusActiveChild();

      if (this.mode !== 'wallpulse' || event.repeat) {
        return;
      }
      const command = resolveWallPulseFallbackCommand(event.code, event.key);
      if (command) {
        event.preventDefault();
        this.postToChild(createCommandMessage(command));
      }
    });
  }

  private bindLauncherPointerFeedback(): void {
    window.addEventListener('pointerdown', (event) => {
      if (this.mode !== 'hub' || !this.settings) return;
      if (this.settings.debugOverlayEnabled) {
        const u = window.innerWidth > 0 ? event.clientX / window.innerWidth : 0;
        const v = window.innerHeight > 0 ? event.clientY / window.innerHeight : 0;
        this.debugCanvas.pushHitRing(u, v, 'pointer');
      }
    });
  }

  private handleTuioFrame(frame: TuioFrame): void {
    const newHits = this.inputUnifier.ingestTuioFrame(frame);

    for (const hit of newHits) {
      this.debugCanvas.pushHitRing(hit.u, hit.v, 'tuio', this.mode === 'hub');
    }

    if (this.mode === 'hub') {
      if (!this.isAnyOverlayOpen()) {
        for (const hit of newHits) {
          this.triggerLauncherWallHit(hit.u, hit.v);
        }
      }
      return;
    }

    // Forward full atomic TUIO frame to active game or WallPulse unless staff overlay is open.
    if (!this.isAnyOverlayOpen()) {
      this.postToChild(createTuioPostMessage(frame));
    }
  }

  private handleLidarEvent(event: LidarBridgeEvent): void {
    if (!event) return;

    if (event.type === 'debug_dots') {
      this.debugCanvas.setLidarDots(event.dots);
    }

    if (event.type === 'hits' && Array.isArray(event.hits) && event.hits.length > 0) {
      const hits = this.inputUnifier.ingestLidarHits(event.hits);
      for (const h of hits) {
        this.debugCanvas.pushHitRing(h.u, h.v, h.source, this.mode === 'hub');
      }

      if (this.mode === 'hub') {
        if (!this.isAnyOverlayOpen()) {
          for (const h of hits) {
            this.triggerLauncherWallHit(h.u, h.v);
          }
        }
      } else if (!this.isAnyOverlayOpen()) {
        this.postToChild(createLidarHitsPostMessage(event.hits));
      }
    }

    // WallPulse receives full raw LidarBridge events (status, alignment, calibration, debug_dots, ports).
    if (this.mode === 'wallpulse') {
      this.postToChild(createLidarEventMessage(event));
    }
  }

  /**
   * Drives wall-hittable Launcher buttons & game cards directly from normalized RPLIDAR / TUIO hits.
   */
  private triggerLauncherWallHit(u: number, v: number): void {
    const px = u * window.innerWidth;
    const py = v * window.innerHeight;
    const stack = document.elementsFromPoint(px, py);
    for (const el of stack) {
      if (!(el instanceof HTMLElement)) continue;
      const target = el.closest<HTMLElement>('[data-wall-hit]');
      if (target && !target.hasAttribute('disabled')) {
        this.launcher.flashHitElement(target);
        target.click();
        return;
      }
    }
  }
}

const mountEl = document.getElementById('app');
if (mountEl) {
  const appInstance = new SensorHubApp(mountEl);
  void appInstance.init();
}
