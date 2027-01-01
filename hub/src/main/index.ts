import { existsSync, mkdirSync, statSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  BROUGHT_IPC_CHANNELS,
  createBroughtDesktopApp,
  createTuioUdpReceiver,
  createTuioWebSocketRelay,
  listBroughtDisplays,
  type BroughtDesktopAppHandle,
  type TuioUdpReceiver,
  type TuioWebSocketRelay,
} from 'brought/electron';
import type { BrowserWindow, WebFrameMain } from 'electron';
import {
  HUB_IPC,
  HUB_VERSION,
  type FeedbackSubmissionRequest,
  type HubAppMode,
  type HubBootstrapPayload,
  type HubGameViewModel,
  type HubSettings,
  type HubStateData,
  type TuioBridgeStatus,
} from '../shared/types.js';
import { CatalogRefreshService } from './catalog.js';
import { parseHubCliArgs } from './cli.js';
import { createCursorSyncController } from './cursorSync.js';
import { submitFeedback } from './feedback.js';
import { LidarSidecarSupervisor } from './lidarSidecar.js';
import { createHubLogger } from './logger.js';
import { createHubProtocolResolver } from './protocol.js';
import {
  getDefaultDataDir,
  getGamesRootDir,
  getThumbnailsDir,
  isVersionAtLeast,
  loadSettingsOrDefault,
  normalizeSettings,
  resolveEffectiveCatalogUrl,
  resolveEffectiveFeedbackAppId,
  resolveEffectiveFeedbackUrl,
  runOfflineStartupCheck,
  saveSettingsAtomic,
} from './storage.js';

const require = createRequire(import.meta.url);
const electron = require('electron') as typeof import('electron');
const { app, ipcMain, screen } = electron;

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
// dist/main/index.js -> hub package root is two levels up
const hubRootDir = path.resolve(__dirname, '..', '..');

const cli = parseHubCliArgs(process.argv.slice(1));
const dataDir = cli.dataDir ? path.resolve(cli.dataDir) : getDefaultDataDir();

const isPackaged = app.isPackaged;
const resourcesPath = process.resourcesPath ?? hubRootDir;

const bundledGamesDirs: string[] = isPackaged
  ? [path.join(resourcesPath, 'bundled-games')]
  : [path.resolve(hubRootDir, '..', 'games')];

const wallPulseDistWebDirs: string[] = isPackaged
  ? [path.join(resourcesPath, 'wall-pulse')]
  : [path.resolve(hubRootDir, '..', 'apps', 'wall-pulse', 'dist-web')];

const lidarCandidatePaths: string[] = isPackaged
  ? [path.join(resourcesPath, 'lidar-bridge', 'LidarBridge.exe')]
  : [path.resolve(hubRootDir, '..', 'services', 'lidar-bridge', 'dist', 'LidarBridge.exe')];

// ── Fast Offline --verify-startup (exits 0 with JSON summary, no window!) ──

if (cli.verifyStartup) {
  const { report } = runOfflineStartupCheck(dataDir, { bundledGamesDirs });
  console.log(JSON.stringify(report, null, 2));
  app.exit(0);
  process.exit(0);
}

// ── Normal Boot: Logger, Settings, Offline Startup Check ──────────────────

const logger = createHubLogger(dataDir, !isPackaged);
logger.info('boot', `SensorHub v${HUB_VERSION} starting (dataDir=${dataDir}, packaged=${isPackaged})`);

let settings: HubSettings = loadSettingsOrDefault(dataDir);
if (cli.tuioPort !== null) {
  settings.tuioPort = cli.tuioPort;
}
if (cli.noTuio) {
  settings.tuioEnabled = false;
}
if (cli.windowed) {
  settings.borderlessFullscreen = false;
}

const startupResult = runOfflineStartupCheck(dataDir, { bundledGamesDirs });
let hubState: HubStateData = startupResult.state;
const startupReport = startupResult.report;
logger.info(
  'boot',
  `Offline startup check completed in ${startupReport.elapsedMs}ms (games=${startupReport.totalGames}, healthy=${startupReport.healthyGames}, recovered=${startupReport.recoveredFromCrash})`,
);

const effectiveCatalogUrl = resolveEffectiveCatalogUrl(settings, cli.catalogUrl);
const effectiveFeedbackUrl = resolveEffectiveFeedbackUrl(settings, cli.feedbackUrl);

// ── Runtime State & Services ──────────────────────────────────────────────

let desktopHandle: BroughtDesktopAppHandle | null = null;
let activeMode: HubAppMode = cli.launchGame
  ? 'game'
  : cli.mode === 'wallpulse'
    ? 'wallpulse'
    : 'hub';
let overlayOpen = false;
let childCursorRequested = false;

let tuioReceiver: TuioUdpReceiver | null = null;
let tuioWsRelay: TuioWebSocketRelay | null = null;
let tuioStatusTimer: ReturnType<typeof setInterval> | null = null;
let notifiedFirstTuioPacket = false;

const refreshService = new CatalogRefreshService();

const sendHub = (channel: string, payload?: unknown): void => {
  desktopHandle?.sendHubMessage(channel, payload);
};

const lidarSidecar = new LidarSidecarSupervisor({
  candidatePaths: lidarCandidatePaths,
  disabled: cli.noLidar,
  initialPort: settings.lidarPort,
  logger,
  onEvent: (event) => {
    sendHub(HUB_IPC.evLidarEvent, event);
  },
  onStateChange: (lidarState) => {
    sendHub(HUB_IPC.evLidarState, lidarState);
  },
});

function getTuioStatus(): TuioBridgeStatus {
  if (!tuioReceiver) {
    return {
      enabled: settings.tuioEnabled && !cli.noTuio,
      listening: false,
      udpPort: null,
      udpHost: null,
      wsPort: tuioWsRelay?.getPort() ?? null,
      packetsReceived: 0,
      framesEmitted: 0,
      activeCursors: 0,
      lastFrameAt: null,
    };
  }
  return {
    ...tuioReceiver.getStatus(),
    wsPort: tuioWsRelay?.getPort() ?? null,
  };
}

async function stopTuio(): Promise<void> {
  if (tuioStatusTimer !== null) {
    clearInterval(tuioStatusTimer);
    tuioStatusTimer = null;
  }
  const rx = tuioReceiver;
  const ws = tuioWsRelay;
  tuioReceiver = null;
  tuioWsRelay = null;
  await Promise.all([rx?.stop(), ws?.stop()]);
}

async function configureTuio(): Promise<TuioBridgeStatus> {
  await stopTuio();

  if (!settings.tuioEnabled || cli.noTuio) {
    const status = getTuioStatus();
    sendHub(HUB_IPC.evTuioStatus, status);
    return status;
  }

  if (settings.tuioWsRelayEnabled) {
    try {
      tuioWsRelay = createTuioWebSocketRelay({
        port: settings.tuioWsPort,
        host: '127.0.0.1',
        onError: (err) => logger.warn('tuio-ws', err.message),
      });
      const wsInfo = await tuioWsRelay.start();
      logger.info('tuio-ws', `TUIO WebSocket relay listening at ${wsInfo.url}`);
    } catch (err) {
      logger.warn(
        'tuio-ws',
        `Could not start TUIO WS relay on port ${settings.tuioWsPort}: ${err instanceof Error ? err.message : String(err)}`,
      );
      tuioWsRelay = null;
    }
  }

  try {
    notifiedFirstTuioPacket = false;
    tuioReceiver = createTuioUdpReceiver({
      port: settings.tuioPort,
      host: '0.0.0.0',
      onFrame: (frame) => {
        const win = desktopHandle?.getWindow();
        if (win && !win.isDestroyed()) {
          win.webContents.send(BROUGHT_IPC_CHANNELS.tuioFrame, frame);
        }
        tuioWsRelay?.broadcastFrame(frame);
        if (!notifiedFirstTuioPacket) {
          notifiedFirstTuioPacket = true;
          sendHub(HUB_IPC.evTuioStatus, getTuioStatus());
        }
      },
      onError: (err) => logger.warn('tuio', err.message),
    });
    const info = await tuioReceiver.start();
    logger.info('tuio', `TUIO 1.1 UDP receiver listening on ${info.host}:${info.port}`);
  } catch (err) {
    logger.error(
      'tuio',
      `Failed to bind TUIO UDP port ${settings.tuioPort}: ${err instanceof Error ? err.message : String(err)}`,
    );
    tuioReceiver = null;
  }

  tuioStatusTimer = setInterval(() => {
    sendHub(HUB_IPC.evTuioStatus, getTuioStatus());
  }, 1000);
  tuioStatusTimer.unref();

  const status = getTuioStatus();
  sendHub(HUB_IPC.evTuioStatus, status);
  return status;
}

// ── Cursor Visibility (Main Frame + Child brought:// Iframes) ─────────────

function computeEffectiveCursorVisible(): boolean {
  if (overlayOpen || activeMode === 'hub' || childCursorRequested) {
    return true;
  }
  return settings.mouseCursorVisible;
}

async function applyCursorToSubframes(win: BrowserWindow, visible: boolean): Promise<void> {
  try {
    const frames: readonly WebFrameMain[] = win.webContents.mainFrame.framesInSubtree;
    for (const frame of frames) {
      if (frame === win.webContents.mainFrame) {
        continue;
      }
      if (!frame.url.startsWith('brought://')) {
        continue;
      }
      const script = visible
        ? `(() => { const el = document.getElementById('__sensorhub_cursor'); if (el) el.remove(); })()`
        : `(() => { if (!document.getElementById('__sensorhub_cursor')) { const st = document.createElement('style'); st.id = '__sensorhub_cursor'; st.textContent = 'html, body, *, canvas { cursor: none !important; }'; (document.head || document.documentElement).appendChild(st); } })()`;
      await frame.executeJavaScript(script, false).catch(() => {});
    }
  } catch {
    // Ignore disposed frame errors.
  }
}

const cursorSync = createCursorSyncController({
  computeVisible: computeEffectiveCursorVisible,
  setDesktopCursorVisible: async (visible) => {
    await desktopHandle?.setCursorVisible(visible);
  },
  applySubframesCursorVisible: async (visible) => {
    const win = desktopHandle?.getWindow();
    if (win && !win.isDestroyed()) {
      await applyCursorToSubframes(win, visible);
    }
  },
});

function syncCursorVisibility(): Promise<void> {
  return cursorSync.sync();
}

// ── Game View Model Resolution ────────────────────────────────────────────

function resolveGameThumbnailUrl(slug: string): string | null {
  const cachedThumb = path.join(getThumbnailsDir(dataDir), `${slug}.png`);
  if (existsSync(cachedThumb)) {
    const mtime = Math.floor(statSync(cachedThumb).mtimeMs);
    return `brought://thumbnails/${slug}.png?v=${mtime}`;
  }

  const installedRootThumb = path.join(getGamesRootDir(dataDir), slug, 'thumbnail.png');
  if (existsSync(installedRootThumb)) {
    const mtime = Math.floor(statSync(installedRootThumb).mtimeMs);
    return `brought://game-meta-${slug}/thumbnail.png?v=${mtime}`;
  }

  const installedWebThumb = path.join(getGamesRootDir(dataDir), slug, 'dist-web', 'thumbnail.png');
  if (existsSync(installedWebThumb)) {
    const mtime = Math.floor(statSync(installedWebThumb).mtimeMs);
    return `brought://game-${slug}/thumbnail.png?v=${mtime}`;
  }

  for (const bundledRoot of bundledGamesDirs) {
    const bundledRootThumb = path.join(bundledRoot, slug, 'thumbnail.png');
    if (existsSync(bundledRootThumb)) {
      const mtime = Math.floor(statSync(bundledRootThumb).mtimeMs);
      return `brought://game-meta-${slug}/thumbnail.png?v=${mtime}`;
    }
    const bundledWebThumb = path.join(bundledRoot, slug, 'dist-web', 'thumbnail.png');
    if (existsSync(bundledWebThumb)) {
      const mtime = Math.floor(statSync(bundledWebThumb).mtimeMs);
      return `brought://game-${slug}/thumbnail.png?v=${mtime}`;
    }
  }

  return null;
}

function isGameDistWebAvailable(slug: string): boolean {
  const installedIndex = path.join(getGamesRootDir(dataDir), slug, 'dist-web', 'index.html');
  if (existsSync(installedIndex)) {
    return true;
  }
  for (const dir of bundledGamesDirs) {
    if (existsSync(path.join(dir, slug, 'dist-web', 'index.html'))) {
      return true;
    }
  }
  return false;
}

function buildGameViewModels(): HubGameViewModel[] {
  return hubState.games.map((g) => {
    const compatibleWithHub = isVersionAtLeast(HUB_VERSION, g.minHubVersion);
    const hasFiles = isGameDistWebAvailable(g.id);
    return {
      ...g,
      compatibleWithHub,
      playable: compatibleWithHub && hasFiles && g.status === 'healthy',
      thumbnailUrl: resolveGameThumbnailUrl(g.id),
      gameUrl: `brought://game-${g.id}/index.html`,
    };
  });
}

function isWallPulseAvailable(): boolean {
  return wallPulseDistWebDirs.some((dir) => existsSync(path.join(dir, 'index.html')));
}

// ── Automated GPU Smoke Harness (--smoke-frames / --smoke-ms / --screenshot)

function attachHubSmokeHarness(win: BrowserWindow): void {
  if (cli.smokeFrames === null && cli.smokeMs === null && cli.screenshotPath === null) {
    return;
  }

  const errors: string[] = [];
  let finished = false;

  const finish = async (ok: boolean): Promise<void> => {
    if (finished) return;
    finished = true;
    try {
      if (cli.screenshotPath && !win.isDestroyed()) {
        const outPath = path.resolve(cli.screenshotPath);
        mkdirSync(path.dirname(outPath), { recursive: true });
        const img = await win.webContents.capturePage();
        writeFileSync(outPath, img.toPNG());
      }
    } catch (err) {
      errors.push(`screenshot failed: ${err instanceof Error ? err.message : String(err)}`);
    }

    const report = {
      ok: ok && errors.length === 0,
      hubVersion: HUB_VERSION,
      mode: activeMode,
      gamesCount: hubState.games.length,
      tuio: getTuioStatus(),
      lidar: {
        available: lidarSidecar.getState().available,
        running: lidarSidecar.getState().running,
        connected: lidarSidecar.getState().status?.connected ?? false,
      },
      screenshotPath: cli.screenshotPath ? path.resolve(cli.screenshotPath) : null,
      errors,
    };
    console.log(`[SENSORHUB_SMOKE] ${JSON.stringify(report)}`);
    await Promise.all([stopTuio(), lidarSidecar.stop()]);
    app.exit(report.ok ? 0 : 1);
  };

  win.webContents.on('console-message', (details) => {
    if (details.level === 'error') {
      errors.push(`console.error: ${details.message}`);
    }
  });
  win.webContents.on('render-process-gone', (_e, details) => {
    errors.push(`render-process-gone: ${details.reason}`);
  });

  const delayMs = cli.smokeMs ?? 1500;
  const framesTarget = cli.smokeFrames ?? 0;

  const runAfterLoad = async (): Promise<void> => {
    if (delayMs > 0) {
      await new Promise((r) => setTimeout(r, delayMs));
    }
    if (framesTarget > 0 && !win.isDestroyed()) {
      await Promise.race([
        win.webContents
          .executeJavaScript(
            `new Promise((resolve) => {
              let left = ${framesTarget};
              const step = () => { if (--left <= 0) resolve(true); else requestAnimationFrame(step); };
              requestAnimationFrame(step);
            })`,
            true,
          )
          .catch(() => {}),
        new Promise((r) => setTimeout(r, 3000)),
      ]);
    }
    await finish(true);
  };

  // onReady executes after `await win.loadURL(startUrl)` has already finished main-frame loading.
  void runAfterLoad();
}

// ── Launch Brought Electron Desktop Shell ─────────────────────────────────

const protocolResolver = createHubProtocolResolver({
  hubDistWebDir: path.join(hubRootDir, 'dist-web'),
  wallPulseDistWebDirs,
  dataDir,
  bundledGamesDirs,
});

let isQuittingCleanly = false;

desktopHandle = createBroughtDesktopApp(
  {
    id: 'sensor-hub',
    name: 'Sensor Wall Hub',
    version: HUB_VERSION,
    desktop: {
      title: `Sensor Wall Hub v${HUB_VERSION}`,
      appId: 'com.bratyxd.sensorhub',
      windowMode: cli.windowed || !settings.borderlessFullscreen ? 'windowed' : 'borderless',
      width: 1280,
      height: 720,
      minWidth: 960,
      minHeight: 540,
      resizable: true,
      backgroundColor: '#070B14',
      toggleFullscreenKey: 'F11',
      scheme: 'brought',
      crossOriginIsolated: false,
      autoplayPolicy: 'no-user-gesture-required',
      display: settings.displayIndex >= 0 ? settings.displayIndex : 'primary',
      hideCursor: false,
      tuio: { enabled: false }, // Managed dynamically by SensorHub below
    },
  },
  {
    projectDir: hubRootDir,
    distWebDir: path.join(hubRootDir, 'dist-web'),
    startUrl: 'brought://hub/index.html',
    protocolResolver,

    onHubInvoke: async (channel, payload) => {
      switch (channel) {
        case HUB_IPC.bootstrap: {
          const payloadOut: HubBootstrapPayload = {
            hubVersion: HUB_VERSION,
            initialMode: activeMode,
            initialGameSlug: cli.launchGame,
            settings: { ...settings },
            state: hubState,
            games: buildGameViewModels(),
            startupReport,
            displays: listBroughtDisplays(screen),
            windowMode: desktopHandle?.getWindowMode() ?? 'windowed',
            tuioStatus: getTuioStatus(),
            lidarState: lidarSidecar.getState(),
            wallPulseAvailable: isWallPulseAvailable(),
            wallPulseUrl: 'brought://wallpulse/index.html',
            effectiveCatalogUrl,
            effectiveFeedbackUrl,
          };
          return payloadOut;
        }

        case HUB_IPC.getGames:
          return buildGameViewModels();

        case HUB_IPC.updateSettings: {
          const patch =
            typeof payload === 'object' && payload !== null
              ? (payload as Partial<HubSettings>)
              : {};
          const prevTuioEnabled = settings.tuioEnabled;
          const prevTuioPort = settings.tuioPort;
          const prevTuioWsEnabled = settings.tuioWsRelayEnabled;
          const prevTuioWsPort = settings.tuioWsPort;
          const prevLidarPort = settings.lidarPort;
          const prevDebug = settings.debugOverlayEnabled;
          const prevFullscreen = settings.borderlessFullscreen;

          settings = normalizeSettings({ ...settings, ...patch });
          saveSettingsAtomic(dataDir, settings);

          if (
            settings.tuioEnabled !== prevTuioEnabled ||
            settings.tuioPort !== prevTuioPort ||
            settings.tuioWsRelayEnabled !== prevTuioWsEnabled ||
            settings.tuioWsPort !== prevTuioWsPort
          ) {
            await configureTuio();
          }

          if (settings.lidarPort !== prevLidarPort) {
            lidarSidecar.sendCommand({ cmd: 'set_port', port: settings.lidarPort });
          }

          if (settings.debugOverlayEnabled !== prevDebug) {
            lidarSidecar.sendCommand({
              cmd: 'set_debug_dots',
              enabled: settings.debugOverlayEnabled,
            });
          }

          if (settings.borderlessFullscreen !== prevFullscreen && desktopHandle) {
            desktopHandle.setWindowMode(settings.borderlessFullscreen ? 'borderless' : 'windowed');
          }

          await syncCursorVisibility();
          sendHub(HUB_IPC.evSettingsUpdated, settings);
          return settings;
        }

        case HUB_IPC.setActiveMode: {
          const req = payload as { mode?: HubAppMode } | undefined;
          if (req?.mode === 'hub' || req?.mode === 'game' || req?.mode === 'wallpulse') {
            activeMode = req.mode;
            if (activeMode !== 'wallpulse') {
              childCursorRequested = false;
            }
            await syncCursorVisibility();
          }
          return { mode: activeMode };
        }

        case HUB_IPC.setOverlayOpen: {
          const req = payload as { open?: boolean } | undefined;
          overlayOpen = Boolean(req?.open);
          await syncCursorVisibility();
          return { open: overlayOpen };
        }

        case HUB_IPC.setChildCursorRequest: {
          const req = payload as { visible?: boolean } | undefined;
          childCursorRequested = Boolean(req?.visible);
          await syncCursorVisibility();
          return { visible: computeEffectiveCursorVisible() };
        }

        case HUB_IPC.refreshStart: {
          if (refreshService.isRunning()) {
            return refreshService.getSnapshot();
          }
          const url = resolveEffectiveCatalogUrl(settings, cli.catalogUrl);
          logger.info('catalog', `Manual catalog refresh started (${url})`);
          void refreshService
            .refresh(dataDir, url, hubState, (snap) => {
              sendHub(HUB_IPC.evRefreshProgress, snap);
            })
            .then((result) => {
              hubState = result.updatedState;
              sendHub(HUB_IPC.evGamesUpdated, buildGameViewModels());
              logger.info(
                'catalog',
                `Catalog refresh finished: succeeded=${result.succeeded} installed=${result.installedCount} upToDate=${result.upToDateCount} failed=${result.failedCount}`,
              );
            });
          return refreshService.getSnapshot();
        }

        case HUB_IPC.refreshCancel:
          refreshService.cancel();
          return refreshService.getSnapshot();

        case HUB_IPC.refreshStatus:
          return refreshService.getSnapshot();

        case HUB_IPC.submitFeedback: {
          const req = payload as FeedbackSubmissionRequest;
          const url = resolveEffectiveFeedbackUrl(settings, cli.feedbackUrl);
          const appId = resolveEffectiveFeedbackAppId(settings);
          logger.info('feedback', `Submitting feedback (includeDiagnostics=${req.includeDiagnostics})`);
          const result = await submitFeedback(url, req, {
            appId,
            logFilePath: logger.logFilePath,
            diagnosticsOpts: {
              activeGameId: req.gameId,
              activeGameVersion: req.gameVersion,
              gameDiagnostics: req.gameDiagnostics,
              lidarStatus: lidarSidecar.getState().status,
              calibration: lidarSidecar.getState().calibration,
              tuioStatus: getTuioStatus(),
            },
          });
          logger.info(
            'feedback',
            `Feedback result: ok=${result.ok} id=${result.feedbackId} http=${result.httpStatusCode}`,
          );
          return result;
        }

        case HUB_IPC.lidarCmd: {
          if (typeof payload === 'object' && payload !== null && !Array.isArray(payload)) {
            const cmdObj = payload as Record<string, unknown>;
            if (cmdObj.cmd === 'set_port' && typeof cmdObj.port === 'string') {
              settings.lidarPort = cmdObj.port.trim().toUpperCase() || 'AUTO';
              saveSettingsAtomic(dataDir, settings);
              sendHub(HUB_IPC.evSettingsUpdated, settings);
            }
            return { sent: lidarSidecar.sendCommand(cmdObj) };
          }
          return { sent: false };
        }

        case HUB_IPC.lidarState:
          return lidarSidecar.getState();

        case HUB_IPC.tuioStatus:
          return getTuioStatus();

        case HUB_IPC.reconfigureTuio: {
          const req = payload as Partial<Pick<HubSettings, 'tuioEnabled' | 'tuioPort' | 'tuioWsRelayEnabled' | 'tuioWsPort'>> | undefined;
          if (req) {
            settings = normalizeSettings({ ...settings, ...req });
            saveSettingsAtomic(dataDir, settings);
            sendHub(HUB_IPC.evSettingsUpdated, settings);
          }
          return await configureTuio();
        }

        case HUB_IPC.cycleDisplay: {
          const displays = listBroughtDisplays(screen);
          if (displays.length === 0) {
            return { display: null, displays, settings };
          }
          const currentIdx = settings.displayIndex;
          const nextIdx = currentIdx < 0 ? 0 : (currentIdx + 1) % displays.length;
          settings = normalizeSettings({ ...settings, displayIndex: nextIdx });
          saveSettingsAtomic(dataDir, settings);
          const moved = (await desktopHandle?.moveToDisplay(nextIdx)) ?? null;
          sendHub(HUB_IPC.evSettingsUpdated, settings);
          return { display: moved, displays, settings };
        }

        default:
          throw new Error(`Unknown SensorHub IPC channel: ${channel}`);
      }
    },

    onHubMessage: (channel, payload) => {
      if (channel === HUB_IPC.lidarCmd && typeof payload === 'object' && payload !== null) {
        lidarSidecar.sendCommand(payload as Record<string, unknown>);
      } else if (channel === HUB_IPC.logClientError && typeof payload === 'string') {
        logger.error('renderer', payload);
      }
    },

    onReady: async (win) => {
      // Override brought's default tuioGetStatus IPC so it always reflects our live dynamic TUIO receiver.
      ipcMain.removeHandler(BROUGHT_IPC_CHANNELS.tuioGetStatus);
      ipcMain.handle(BROUGHT_IPC_CHANNELS.tuioGetStatus, () => getTuioStatus());

      // Always log renderer warnings/errors, crashes, and load failures to hub.log in production.
      win.webContents.on('console-message', (details) => {
        const loc = details.sourceId ? ` (${details.sourceId}:${details.lineNumber})` : '';
        if (details.level === 'error') {
          logger.error('renderer', `${details.message}${loc}`);
        } else if (details.level === 'warning') {
          logger.warn('renderer', `${details.message}${loc}`);
        }
      });

      win.webContents.on('render-process-gone', (_event, details) => {
        logger.error(
          'renderer',
          `render-process-gone: reason=${details.reason} exitCode=${details.exitCode}`,
        );
      });

      win.webContents.on(
        'did-fail-load',
        (_event, errorCode, errorDescription, validatedURL, isMainFrame) => {
          logger.error(
            'renderer',
            `did-fail-load: code=${errorCode} desc=${errorDescription} url=${validatedURL} mainFrame=${isMainFrame}`,
          );
        },
      );

      // Intercept global hotkeys reliably even when keyboard focus is inside a cross-origin game iframe.
      win.webContents.on('before-input-event', (event, input) => {
        if (input.type !== 'keyDown' || input.isAutoRepeat) {
          return;
        }
        const key = input.key;
        if (key === 'Escape') {
          if (activeMode === 'wallpulse' && !overlayOpen) {
            // Let Escape flow cleanly to the focused WallPulse iframe (and parent fallback if parent held focus).
            return;
          }
          event.preventDefault();
          sendHub(HUB_IPC.evShortcut, { key: 'Escape' });
        } else if (
          (key === 'o' || key === 'O') &&
          activeMode === 'hub' &&
          !overlayOpen &&
          !input.control &&
          !input.alt &&
          !input.meta
        ) {
          sendHub(HUB_IPC.evShortcut, { key: 'O' });
        }
      });

      win.webContents.on('did-start-navigation', (_event, _url, _isInPlace, isMainFrame) => {
        if (isMainFrame) {
          cursorSync.resetDesktopCursorState(true);
        }
      });

      win.webContents.on('did-frame-finish-load', () => {
        void syncCursorVisibility();
      });

      // Start sensor subsystems cleanly.
      await configureTuio();
      lidarSidecar.start();
      if (settings.debugOverlayEnabled) {
        lidarSidecar.sendCommand({ cmd: 'set_debug_dots', enabled: true });
      }
      // Mark main window ready only after loadURL/did-finish-load completed so desktop
      // insertCSS/removeInsertedCSS can never race with brought/electron's did-finish-load hook.
      cursorSync.markReady();
      await syncCursorVisibility();

      attachHubSmokeHarness(win);
    },

    onWillQuit: async () => {
      await Promise.all([stopTuio(), lidarSidecar.stop()]);
    },
  },
);

// Ensure clean async shutdown of LidarBridge.exe ({"cmd":"shutdown"}) + TUIO sockets before process exits.
app.on('before-quit', (event) => {
  if (isQuittingCleanly) {
    return;
  }
  event.preventDefault();
  isQuittingCleanly = true;
  logger.info('boot', 'Shutting down SensorHub sensors and sidecar...');
  void Promise.all([stopTuio(), lidarSidecar.stop()]).finally(() => {
    app.quit();
  });
});
