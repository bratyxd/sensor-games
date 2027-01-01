import {
  copyFileSync,
  cpSync,
  existsSync,
  fsyncSync,
  mkdirSync,
  openSync,
  readdirSync,
  readFileSync,
  renameSync,
  rmSync,
  statSync,
  unlinkSync,
  writeSync,
  closeSync,
} from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { performance } from 'node:perf_hooks';
import {
  DEFAULT_CATALOG_URL,
  DEFAULT_FEEDBACK_URL,
  DEFAULT_TUIO_PORT,
  DEFAULT_TUIO_WS_PORT,
  HUB_APP_NAME,
  HUB_VERSION,
  type HubSettings,
  type HubStateData,
  type InstalledGameRecord,
  type InstalledGameStatus,
  type StartupCheckReport,
} from '../shared/types.js';
import { pruneOldLogFiles } from './logger.js';

export const SETTINGS_FILENAME = 'hub_settings.json';
export const STATE_FILENAME = 'hub_state.json';
export const REFRESH_LOCK_FILENAME = 'refresh.lock';
export const GAMES_DIR_NAME = 'games';
export const THUMBNAILS_DIR_NAME = 'thumbnails';
export const TMP_DIR_NAME = '_tmp';
export const STAGING_DIR_NAME = '_staging';
export const OLD_SUFFIX = '.old';

export function getDefaultDataDir(): string {
  const localAppData =
    process.env.LOCALAPPDATA ??
    (process.platform === 'win32'
      ? path.join(os.homedir(), 'AppData', 'Local')
      : path.join(os.homedir(), '.local', 'share'));
  return path.join(localAppData, HUB_APP_NAME);
}

export function getSettingsPath(dataDir: string): string {
  return path.join(dataDir, SETTINGS_FILENAME);
}

export function getStatePath(dataDir: string): string {
  return path.join(dataDir, STATE_FILENAME);
}

export function getRefreshLockPath(dataDir: string): string {
  return path.join(dataDir, REFRESH_LOCK_FILENAME);
}

export function getLogsDir(dataDir: string): string {
  return path.join(dataDir, 'Logs');
}

export function getGamesRootDir(dataDir: string): string {
  return path.join(dataDir, GAMES_DIR_NAME);
}

export function getThumbnailsDir(dataDir: string): string {
  return path.join(dataDir, THUMBNAILS_DIR_NAME);
}

export function getGameDir(dataDir: string, slug: string): string {
  return path.join(getGamesRootDir(dataDir), slug);
}

export function getTmpDir(dataDir: string): string {
  return path.join(getGamesRootDir(dataDir), TMP_DIR_NAME);
}

export function getStagingDir(dataDir: string): string {
  return path.join(getGamesRootDir(dataDir), STAGING_DIR_NAME);
}

export function isValidGameId(id: string | null | undefined): id is string {
  if (!id || id.length === 0 || id.length > 64) {
    return false;
  }
  return /^[a-z0-9][a-z0-9_-]*$/.test(id);
}

export function isValidSha256Hex(hex: string | null | undefined): hex is string {
  if (!hex || hex.length !== 64) {
    return false;
  }
  return /^[0-9a-fA-F]{64}$/.test(hex);
}

export function compareSemVer(a: string, b: string): number {
  const parse = (s: string): [number, number, number] => {
    const cleaned = s.trim().replace(/^v/i, '').split(/[-+]/)[0] ?? '';
    const parts = cleaned.split('.').map((p) => Number.parseInt(p, 10));
    return [
      Number.isFinite(parts[0]) ? parts[0]! : 0,
      Number.isFinite(parts[1]) ? parts[1]! : 0,
      Number.isFinite(parts[2]) ? parts[2]! : 0,
    ];
  };
  const [aMaj, aMin, aPat] = parse(a);
  const [bMaj, bMin, bPat] = parse(b);
  if (aMaj !== bMaj) return aMaj - bMaj;
  if (aMin !== bMin) return aMin - bMin;
  return aPat - bPat;
}

export function isVersionAtLeast(actual: string, minimum: string | undefined): boolean {
  if (!minimum || !minimum.trim()) {
    return true;
  }
  return compareSemVer(actual, minimum) >= 0;
}

// ── Atomic JSON persistence (.tmp -> fsync -> .bak -> rename) ─────────────

export function writeFileAtomicSync(
  filePath: string,
  content: string | Uint8Array,
  options: { preserveExistingBackup?: boolean } = {},
): boolean {
  const tmpPath = `${filePath}.tmp`;
  const bakPath = `${filePath}.bak`;
  const data = typeof content === 'string' ? Buffer.from(content, 'utf8') : Buffer.from(content);

  try {
    mkdirSync(path.dirname(filePath), { recursive: true });
    const fd = openSync(tmpPath, 'w');
    try {
      writeSync(fd, data, 0, data.byteLength, 0);
      fsyncSync(fd);
    } finally {
      closeSync(fd);
    }

    if (existsSync(filePath) && !options.preserveExistingBackup) {
      try {
        copyFileSync(filePath, bakPath);
      } catch {
        // Best-effort backup creation before atomic replacement.
      }
    }

    renameSync(tmpPath, filePath);
    return true;
  } catch {
    try {
      if (existsSync(tmpPath)) {
        unlinkSync(tmpPath);
      }
    } catch {
      // Ignore cleanup error.
    }
    return false;
  }
}

// ── HubSettings ───────────────────────────────────────────────────────────

export function createDefaultSettings(): HubSettings {
  return {
    schemaVersion: 2,
    mouseCursorVisible: false,
    mouseTestClickEnabled: true,
    kidsMode: false,
    soundEnabled: true,
    masterVolume: 1.0,
    tuioEnabled: true,
    tuioPort: DEFAULT_TUIO_PORT,
    tuioWsRelayEnabled: false,
    tuioWsPort: DEFAULT_TUIO_WS_PORT,
    lidarPort: 'AUTO',
    debugOverlayEnabled: false,
    showCrosshairs: false,
    displayIndex: -1,
    borderlessFullscreen: true,
    catalogUrl: DEFAULT_CATALOG_URL,
    feedbackEndpointUrl: DEFAULT_FEEDBACK_URL,
    feedbackAppId: '',
  };
}

export function normalizeSettings(input: Partial<HubSettings> | null | undefined): HubSettings {
  const defaults = createDefaultSettings();
  const s = input ?? {};

  const clampPort = (value: unknown, fallback: number): number => {
    if (typeof value === 'number' && Number.isInteger(value) && value >= 1 && value <= 65535) {
      return value;
    }
    return fallback;
  };

  const rawVol = typeof s.masterVolume === 'number' && Number.isFinite(s.masterVolume)
    ? s.masterVolume
    : defaults.masterVolume;

  const rawCatalogUrl = typeof s.catalogUrl === 'string' && s.catalogUrl.trim()
    ? s.catalogUrl.trim()
    : defaults.catalogUrl;
  // Auto-upgrade legacy Bring manifest.json URL to manifest-brought.json while keeping custom URLs intact.
  const catalogUrl =
    rawCatalogUrl === 'https://bratyxd.github.io/sensor-games/manifest.json'
      ? DEFAULT_CATALOG_URL
      : rawCatalogUrl;

  return {
    schemaVersion:
      typeof s.schemaVersion === 'number' && s.schemaVersion >= 1 ? s.schemaVersion : 2,
    mouseCursorVisible: Boolean(s.mouseCursorVisible ?? defaults.mouseCursorVisible),
    mouseTestClickEnabled: Boolean(s.mouseTestClickEnabled ?? defaults.mouseTestClickEnabled),
    kidsMode: Boolean(s.kidsMode ?? defaults.kidsMode),
    soundEnabled: Boolean(s.soundEnabled ?? defaults.soundEnabled),
    masterVolume: Math.max(0, Math.min(1, rawVol)),
    tuioEnabled: Boolean(s.tuioEnabled ?? defaults.tuioEnabled),
    tuioPort: clampPort(s.tuioPort, defaults.tuioPort),
    tuioWsRelayEnabled: Boolean(s.tuioWsRelayEnabled ?? defaults.tuioWsRelayEnabled),
    tuioWsPort: clampPort(s.tuioWsPort, defaults.tuioWsPort),
    lidarPort:
      typeof s.lidarPort === 'string' && s.lidarPort.trim()
        ? s.lidarPort.trim().toUpperCase()
        : 'AUTO',
    debugOverlayEnabled: Boolean(s.debugOverlayEnabled ?? defaults.debugOverlayEnabled),
    showCrosshairs: Boolean(s.showCrosshairs ?? defaults.showCrosshairs),
    displayIndex:
      typeof s.displayIndex === 'number' && Number.isInteger(s.displayIndex) && s.displayIndex >= -1
        ? s.displayIndex
        : -1,
    borderlessFullscreen: Boolean(s.borderlessFullscreen ?? defaults.borderlessFullscreen),
    catalogUrl,
    feedbackEndpointUrl:
      typeof s.feedbackEndpointUrl === 'string' && s.feedbackEndpointUrl.trim()
        ? s.feedbackEndpointUrl.trim()
        : defaults.feedbackEndpointUrl,
    feedbackAppId: typeof s.feedbackAppId === 'string' ? s.feedbackAppId.trim() : '',
  };
}

function tryReadJsonFile(filePath: string): unknown | null {
  if (!existsSync(filePath)) {
    return null;
  }
  try {
    let text = readFileSync(filePath, 'utf8');
    if (text.charCodeAt(0) === 0xfeff) {
      text = text.slice(1);
    }
    const parsed: unknown = JSON.parse(text);
    if (typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed)) {
      return parsed;
    }
    return null;
  } catch {
    return null;
  }
}

export function loadSettingsOrDefault(dataDir: string): HubSettings {
  const settingsPath = getSettingsPath(dataDir);
  const primary = tryReadJsonFile(settingsPath);
  if (primary !== null) {
    return normalizeSettings(primary as Partial<HubSettings>);
  }
  const backup = tryReadJsonFile(`${settingsPath}.bak`);
  if (backup !== null) {
    return normalizeSettings(backup as Partial<HubSettings>);
  }
  return createDefaultSettings();
}

export function saveSettingsAtomic(dataDir: string, settings: HubSettings): boolean {
  const normalized = normalizeSettings(settings);
  return writeFileAtomicSync(getSettingsPath(dataDir), JSON.stringify(normalized, null, 2));
}

export function resolveEffectiveCatalogUrl(
  settings: HubSettings,
  cliOverride: string | null = null,
): string {
  if (cliOverride && cliOverride.trim()) {
    return cliOverride.trim();
  }
  return settings.catalogUrl.trim() || DEFAULT_CATALOG_URL;
}

export function resolveEffectiveFeedbackUrl(
  settings: HubSettings,
  cliOverride: string | null = null,
): string {
  if (cliOverride && cliOverride.trim()) {
    return cliOverride.trim();
  }
  const envUrl = process.env.SENSOR_HUB_FEEDBACK_URL?.trim();
  if (envUrl) {
    return envUrl;
  }
  return settings.feedbackEndpointUrl.trim() || DEFAULT_FEEDBACK_URL;
}

export function resolveEffectiveFeedbackAppId(settings: HubSettings): string {
  const envId = process.env.SENSOR_HUB_FEEDBACK_APP_ID?.trim();
  if (envId) {
    return envId;
  }
  return settings.feedbackAppId.trim();
}

// ── HubStateData ──────────────────────────────────────────────────────────

export function createEmptyState(): HubStateData {
  return {
    schemaVersion: 2,
    lastRefreshUtc: '',
    catalogUrl: DEFAULT_CATALOG_URL,
    games: [],
  };
}

function normalizeGameRecord(raw: unknown): InstalledGameRecord | null {
  if (typeof raw !== 'object' || raw === null) {
    return null;
  }
  const obj = raw as Record<string, unknown>;
  const id = typeof obj.id === 'string' ? obj.id.trim().toLowerCase() : '';
  if (!isValidGameId(id)) {
    return null;
  }
  const title =
    (typeof obj.title === 'string' && obj.title.trim()) ||
    (typeof obj.name === 'string' && obj.name.trim()) ||
    id;
  const statusRaw = obj.status;
  let status: InstalledGameStatus = 'healthy';
  if (statusRaw === 'needs_refresh' || statusRaw === 'NeedsRefresh' || statusRaw === 1) {
    status = 'needs_refresh';
  } else if (statusRaw === 'missing' || statusRaw === 'Missing' || statusRaw === 2) {
    status = 'missing';
  }

  return {
    id,
    title,
    version: typeof obj.version === 'string' && obj.version.trim() ? obj.version.trim() : '0.1.0',
    engine: typeof obj.engine === 'string' && obj.engine.trim() ? obj.engine.trim() : 'brought',
    entry:
      typeof obj.entry === 'string' && obj.entry.trim()
        ? obj.entry.trim().replace(/\\/g, '/')
        : 'dist-web/index.html',
    description: typeof obj.description === 'string' ? obj.description.trim() : '',
    minHubVersion:
      typeof obj.minHubVersion === 'string' && obj.minHubVersion.trim()
        ? obj.minHubVersion.trim()
        : '0.3.0',
    author: typeof obj.author === 'string' ? obj.author.trim() : '',
    tags: Array.isArray(obj.tags)
      ? obj.tags.filter((t): t is string => typeof t === 'string' && t.trim().length > 0)
      : [],
    installedSha256:
      typeof obj.installedSha256 === 'string' ? obj.installedSha256.trim().toLowerCase() : '',
    gameJsonSizeBytes:
      typeof obj.gameJsonSizeBytes === 'number' && obj.gameJsonSizeBytes >= 0
        ? obj.gameJsonSizeBytes
        : 0,
    entryFileSizeBytes:
      typeof obj.entryFileSizeBytes === 'number' && obj.entryFileSizeBytes >= 0
        ? obj.entryFileSizeBytes
        : 0,
    thumbnailPath: typeof obj.thumbnailPath === 'string' ? obj.thumbnailPath.trim() : '',
    status,
    bundled: Boolean(obj.bundled),
    installedAtUtc: typeof obj.installedAtUtc === 'string' ? obj.installedAtUtc : '',
    lastCheckedUtc: typeof obj.lastCheckedUtc === 'string' ? obj.lastCheckedUtc : '',
  };
}

export function loadStateOrEmpty(dataDir: string): {
  state: HubStateData;
  restoredFromBackup: boolean;
} {
  const parseState = (raw: unknown): HubStateData | null => {
    if (typeof raw !== 'object' || raw === null) {
      return null;
    }
    const obj = raw as Record<string, unknown>;
    const games: InstalledGameRecord[] = [];
    if (Array.isArray(obj.games)) {
      for (const item of obj.games) {
        const rec = normalizeGameRecord(item);
        if (rec) {
          games.push(rec);
        }
      }
    }
    return {
      schemaVersion:
        typeof obj.schemaVersion === 'number' && obj.schemaVersion >= 1 ? obj.schemaVersion : 2,
      lastRefreshUtc: typeof obj.lastRefreshUtc === 'string' ? obj.lastRefreshUtc : '',
      catalogUrl:
        typeof obj.catalogUrl === 'string' && obj.catalogUrl.trim()
          ? obj.catalogUrl.trim()
          : DEFAULT_CATALOG_URL,
      games,
    };
  };

  const statePath = getStatePath(dataDir);
  const primary = tryReadJsonFile(statePath);
  if (primary !== null) {
    const parsed = parseState(primary);
    if (parsed) {
      return { state: parsed, restoredFromBackup: false };
    }
  }

  const backup = tryReadJsonFile(`${statePath}.bak`);
  if (backup !== null) {
    const parsed = parseState(backup);
    if (parsed) {
      return { state: parsed, restoredFromBackup: true };
    }
  }

  return { state: createEmptyState(), restoredFromBackup: false };
}

export function saveStateAtomic(
  dataDir: string,
  state: HubStateData,
  options: { preserveExistingBackup?: boolean } = {},
): boolean {
  return writeFileAtomicSync(getStatePath(dataDir), JSON.stringify(state, null, 2), options);
}

export function upsertGameRecord(state: HubStateData, record: InstalledGameRecord): void {
  const idx = state.games.findIndex((g) => g.id.toLowerCase() === record.id.toLowerCase());
  if (idx >= 0) {
    state.games[idx] = record;
  } else {
    state.games.push(record);
  }
}

export function writeRefreshLock(dataDir: string): void {
  mkdirSync(dataDir, { recursive: true });
  const payload = JSON.stringify({
    startedAt: new Date().toISOString(),
    pid: process.pid,
  });
  const lockPath = getRefreshLockPath(dataDir);
  const fd = openSync(lockPath, 'w');
  try {
    writeSync(fd, Buffer.from(payload, 'utf8'));
    fsyncSync(fd);
  } finally {
    closeSync(fd);
  }
}

export function clearRefreshLock(dataDir: string): void {
  const lockPath = getRefreshLockPath(dataDir);
  try {
    if (existsSync(lockPath)) {
      unlinkSync(lockPath);
    }
  } catch {
    // Ignore cleanup error.
  }
}

// ── Lightweight File Validation & Crash Recovery ──────────────────────────

export interface ParsedGameManifest {
  id: string;
  title: string;
  version: string;
  engine: string;
  entry: string;
  description: string;
  minHubVersion: string;
  author: string;
  tags: string[];
  thumbnail: string;
}

export function parseGameJsonFile(manifestPath: string): ParsedGameManifest | null {
  const raw = tryReadJsonFile(manifestPath);
  if (raw === null) {
    return null;
  }
  const obj = raw as Record<string, unknown>;
  const id = typeof obj.id === 'string' ? obj.id.trim().toLowerCase() : '';
  if (!isValidGameId(id)) {
    return null;
  }
  const title =
    (typeof obj.title === 'string' && obj.title.trim()) ||
    (typeof obj.name === 'string' && obj.name.trim()) ||
    id;
  return {
    id,
    title,
    version: typeof obj.version === 'string' && obj.version.trim() ? obj.version.trim() : '0.1.0',
    engine: typeof obj.engine === 'string' && obj.engine.trim() ? obj.engine.trim() : 'brought',
    entry:
      typeof obj.entry === 'string' && obj.entry.trim()
        ? obj.entry.trim().replace(/\\/g, '/')
        : 'dist-web/index.html',
    description: typeof obj.description === 'string' ? obj.description.trim() : '',
    minHubVersion:
      typeof obj.minHubVersion === 'string' && obj.minHubVersion.trim()
        ? obj.minHubVersion.trim()
        : '0.3.0',
    author: typeof obj.author === 'string' ? obj.author.trim() : '',
    tags: Array.isArray(obj.tags)
      ? obj.tags.filter((t): t is string => typeof t === 'string' && t.trim().length > 0)
      : [],
    thumbnail:
      typeof obj.thumbnail === 'string' && obj.thumbnail.trim()
        ? obj.thumbnail.trim().replace(/\\/g, '/')
        : 'thumbnail.png',
  };
}

export function resolveSafeRelativePath(rootDir: string, relativePath: string): string | null {
  if (!relativePath || relativePath.includes('\0')) {
    return null;
  }
  const cleaned = relativePath.replace(/\\/g, '/').trim();
  if (cleaned.startsWith('/') || /^[a-zA-Z]:/.test(cleaned)) {
    return null;
  }
  const segments = cleaned.split('/').filter((s) => s.length > 0);
  if (segments.length === 0) {
    return null;
  }
  for (const seg of segments) {
    if (seg === '.' || seg === '..' || /^[a-zA-Z]:/.test(seg)) {
      return null;
    }
  }
  const resolvedRoot = path.resolve(rootDir);
  const candidate = path.resolve(resolvedRoot, ...segments);
  const rel = path.relative(resolvedRoot, candidate);
  if (!rel || rel === '..' || rel.startsWith(`..${path.sep}`) || path.isAbsolute(rel)) {
    return null;
  }
  return candidate;
}

function checkFileNonEmptyAndSize(filePath: string, expectedSizeBytes: number): boolean {
  try {
    const st = statSync(filePath);
    if (!st.isFile() || st.size <= 0) {
      return false;
    }
    if (expectedSizeBytes > 0 && st.size !== expectedSizeBytes) {
      return false;
    }
    return true;
  } catch {
    return false;
  }
}

export function checkGameFilesLightweight(
  gamesRootDir: string,
  game: InstalledGameRecord,
  fallbackBundledDir?: string | null,
): boolean {
  if (!isValidGameId(game.id)) {
    return false;
  }

  const candidateRoots = [path.join(gamesRootDir, game.id)];
  if (game.bundled && fallbackBundledDir) {
    candidateRoots.push(path.join(fallbackBundledDir, game.id));
  }

  for (const gameDir of candidateRoots) {
    if (!existsSync(gameDir)) {
      continue;
    }
    const manifestPath = path.join(gameDir, 'game.json');
    if (!checkFileNonEmptyAndSize(manifestPath, game.gameJsonSizeBytes)) {
      continue;
    }
    const entryRel = game.entry || 'dist-web/index.html';
    const entryPath = resolveSafeRelativePath(gameDir, entryRel);
    if (entryPath && checkFileNonEmptyAndSize(entryPath, game.entryFileSizeBytes)) {
      return true;
    }
  }

  return false;
}

export function parseOldBackupFolderName(folderName: string): string | null {
  if (!folderName) {
    return null;
  }
  const lower = folderName.toLowerCase();
  if (lower.endsWith(OLD_SUFFIX)) {
    return folderName.slice(0, -OLD_SUFFIX.length);
  }
  const marker = `${OLD_SUFFIX}.`;
  const idx = lower.lastIndexOf(marker);
  if (idx > 0 && idx + marker.length < folderName.length) {
    return folderName.slice(0, idx);
  }
  return null;
}

function inferGameIdFromTmpFileName(fileName: string): string {
  const lower = fileName.toLowerCase();
  for (const suffix of ['.zip.tmp', '.zip', '.tmp']) {
    if (lower.endsWith(suffix)) {
      const id = fileName.slice(0, -suffix.length);
      return isValidGameId(id) ? id : '';
    }
  }
  return isValidGameId(fileName) ? fileName : '';
}

function safeRemovePath(targetPath: string): void {
  try {
    rmSync(targetPath, { recursive: true, force: true });
  } catch {
    // Best-effort cleanup.
  }
}

/**
 * Seeds bundled default games (e.g. `target-pop`) into `%LOCALAPPDATA%\SensorHub\games\<slug>`
 * on first run when the library is empty or a bundled game isn't installed yet.
 * Works 100% offline with zero network calls.
 */
export function seedBundledGamesOffline(
  dataDir: string,
  state: HubStateData,
  bundledGamesDirs: readonly string[],
): string[] {
  const seeded: string[] = [];
  const gamesRoot = getGamesRootDir(dataDir);

  for (const bundledRoot of bundledGamesDirs) {
    if (!bundledRoot || !existsSync(bundledRoot)) {
      continue;
    }

    let entries: string[] = [];
    try {
      entries = readdirSync(bundledRoot, { withFileTypes: true })
        .filter((d) => d.isDirectory())
        .map((d) => d.name);
    } catch {
      continue;
    }

    for (const dirName of entries) {
      if (!isValidGameId(dirName)) {
        continue;
      }

      const sourceDir = path.join(bundledRoot, dirName);
      const manifestPath = path.join(sourceDir, 'game.json');
      const manifest = parseGameJsonFile(manifestPath);
      if (!manifest) {
        continue;
      }

      const sourceEntryPath = resolveSafeRelativePath(sourceDir, manifest.entry);
      const hasBuiltBundle = sourceEntryPath !== null && existsSync(sourceEntryPath);

      const existing = state.games.find((g) => g.id === manifest.id);
      if (existing && checkGameFilesLightweight(gamesRoot, existing, bundledRoot)) {
        continue;
      }

      const destDir = path.join(gamesRoot, manifest.id);
      let entrySize = 0;
      let gameJsonSize = statSync(manifestPath).size;
      let thumbRel = '';

      if (hasBuiltBundle && sourceEntryPath) {
        // Copy bundled dist-web + game.json + thumbnail.png into %LOCALAPPDATA%\SensorHub\games\<slug>
        try {
          mkdirSync(destDir, { recursive: true });
          copyFileSync(manifestPath, path.join(destDir, 'game.json'));
          const srcDistWeb = path.join(sourceDir, 'dist-web');
          if (existsSync(srcDistWeb)) {
            cpSync(srcDistWeb, path.join(destDir, 'dist-web'), { recursive: true, force: true });
          }
          const srcThumb = resolveSafeRelativePath(sourceDir, manifest.thumbnail);
          if (srcThumb && existsSync(srcThumb)) {
            copyFileSync(srcThumb, path.join(destDir, 'thumbnail.png'));
            thumbRel = 'thumbnail.png';
          }
          const destEntry = resolveSafeRelativePath(destDir, manifest.entry);
          entrySize = destEntry && existsSync(destEntry) ? statSync(destEntry).size : statSync(sourceEntryPath).size;
          gameJsonSize = statSync(path.join(destDir, 'game.json')).size;
        } catch {
          entrySize = statSync(sourceEntryPath).size;
        }
      } else {
        const srcThumb = resolveSafeRelativePath(sourceDir, manifest.thumbnail);
        if (srcThumb && existsSync(srcThumb)) {
          thumbRel = manifest.thumbnail;
        }
      }

      const nowIso = new Date().toISOString();
      upsertGameRecord(state, {
        id: manifest.id,
        title: manifest.title,
        version: manifest.version,
        engine: manifest.engine,
        entry: manifest.entry,
        description: manifest.description,
        minHubVersion: manifest.minHubVersion,
        author: manifest.author,
        tags: manifest.tags,
        installedSha256: existing?.installedSha256 ?? '',
        gameJsonSizeBytes: gameJsonSize,
        entryFileSizeBytes: entrySize,
        thumbnailPath: thumbRel,
        status: hasBuiltBundle ? 'healthy' : 'needs_refresh',
        bundled: true,
        installedAtUtc: existing?.installedAtUtc || nowIso,
        lastCheckedUtc: nowIso,
      });
      seeded.push(manifest.id);
    }
  }

  return seeded;
}

export interface StartupCheckOptions {
  readonly bundledGamesDirs?: readonly string[];
  readonly logRetentionDays?: number;
}

/**
 * Fast offline startup check (sub-50ms, ZERO network calls, ZERO SHA-256 hashing of healthy games).
 * Recovers interrupted `refresh.lock`, `.old` backups, `_staging`, `_tmp`, auto-seeds bundled games
 * when missing, validates lightweight file existence + sizes, and prunes logs >30 days old.
 */
export function runOfflineStartupCheck(
  dataDir: string,
  options: StartupCheckOptions = {},
): { report: StartupCheckReport; state: HubStateData } {
  const t0 = performance.now();

  mkdirSync(dataDir, { recursive: true });
  const loaded = loadStateOrEmpty(dataDir);
  const state = loaded.state;
  const restoredFromBackup = loaded.restoredFromBackup;
  let stateDirty = restoredFromBackup;

  const lockPath = getRefreshLockPath(dataDir);
  const gamesDir = getGamesRootDir(dataDir);
  const tmpDir = getTmpDir(dataDir);
  const stagingDir = getStagingDir(dataDir);

  const hadLock = existsSync(lockPath);
  let recoveredCrash = hadLock;

  const affectedByRecovery = new Set<string>();
  const restoredBackupGames: string[] = [];
  const cleanedArtifacts: string[] = [];

  if (existsSync(gamesDir)) {
    // 1. Scan for leftover *.old / *.old.<id> backup folders from atomic swaps.
    const oldBackupsByGame = new Map<string, string[]>();
    for (const entry of readdirSync(gamesDir, { withFileTypes: true })) {
      if (!entry.isDirectory()) {
        continue;
      }
      const gameId = parseOldBackupFolderName(entry.name);
      if (gameId === null) {
        continue;
      }
      const dirPath = path.join(gamesDir, entry.name);
      if (!gameId.trim()) {
        if (hadLock) recoveredCrash = true;
        safeRemovePath(dirPath);
        cleanedArtifacts.push(entry.name);
        continue;
      }
      const list = oldBackupsByGame.get(gameId) ?? [];
      list.push(dirPath);
      oldBackupsByGame.set(gameId, list);
    }

    for (const [gameId, backupDirs] of oldBackupsByGame) {
      backupDirs.sort((a, b) => {
        try {
          return statSync(b).mtimeMs - statSync(a).mtimeMs;
        } catch {
          return 0;
        }
      });

      const targetDir = path.join(gamesDir, gameId);
      const targetLooksPresent =
        existsSync(targetDir) && existsSync(path.join(targetDir, 'game.json'));

      if (!targetLooksPresent) {
        recoveredCrash = true;
        let restored = false;
        for (const oldDirPath of backupDirs) {
          const folderName = path.basename(oldDirPath);
          if (!restored && existsSync(path.join(oldDirPath, 'game.json'))) {
            try {
              if (existsSync(targetDir)) {
                safeRemovePath(targetDir);
              }
              renameSync(oldDirPath, targetDir);
              restoredBackupGames.push(gameId);
              affectedByRecovery.add(gameId);
              restored = true;
              continue;
            } catch {
              affectedByRecovery.add(gameId);
            }
          }
          safeRemovePath(oldDirPath);
          cleanedArtifacts.push(folderName);
        }
        if (!restored) {
          affectedByRecovery.add(gameId);
        }
      } else if (hadLock) {
        recoveredCrash = true;
        for (const oldDirPath of backupDirs) {
          safeRemovePath(oldDirPath);
          cleanedArtifacts.push(path.basename(oldDirPath));
        }
        affectedByRecovery.add(gameId);
      } else {
        // Completed swap with stale .old backup (e.g. AV lock): clean quietly without demoting healthy game.
        for (const oldDirPath of backupDirs) {
          safeRemovePath(oldDirPath);
          cleanedArtifacts.push(path.basename(oldDirPath));
        }
      }
    }

    // 2. Clean leftover _staging/* entries.
    if (existsSync(stagingDir)) {
      for (const name of readdirSync(stagingDir)) {
        recoveredCrash = true;
        if (isValidGameId(name)) {
          affectedByRecovery.add(name);
        }
        cleanedArtifacts.push(`${STAGING_DIR_NAME}/${name}`);
        safeRemovePath(path.join(stagingDir, name));
      }
    }

    // 3. Clean leftover _tmp/* files.
    if (existsSync(tmpDir)) {
      for (const name of readdirSync(tmpDir)) {
        recoveredCrash = true;
        const inferred = inferGameIdFromTmpFileName(name);
        if (inferred) {
          affectedByRecovery.add(inferred);
        }
        cleanedArtifacts.push(`${TMP_DIR_NAME}/${name}`);
        safeRemovePath(path.join(tmpDir, name));
      }
    }
  }

  if (hadLock) {
    clearRefreshLock(dataDir);
    cleanedArtifacts.push(REFRESH_LOCK_FILENAME);
  }

  // 4. Auto-seed bundled default games on first run / when library is empty or bundled game missing.
  const bundledDirs = options.bundledGamesDirs ?? [];
  const seededBundledGames =
    state.games.length === 0
      ? seedBundledGamesOffline(dataDir, state, bundledDirs)
      : [];
  if (seededBundledGames.length > 0) {
    stateDirty = true;
  }

  // 5. Lightweight O(N) existence + byte-size verification (ZERO SHA-256 hashing!).
  const fallbackBundledDir = bundledDirs.find((d) => d && existsSync(d)) ?? null;
  const gamesNeedingRefresh: string[] = [];
  let healthyGames = 0;

  for (const game of state.games) {
    const prevStatus = game.status;
    const intact = checkGameFilesLightweight(gamesDir, game, fallbackBundledDir);
    if (!intact) {
      game.status = 'needs_refresh';
      gamesNeedingRefresh.push(game.id);
    } else if (affectedByRecovery.has(game.id)) {
      game.status = 'needs_refresh';
      gamesNeedingRefresh.push(game.id);
    } else if (game.status === 'healthy') {
      healthyGames += 1;
    } else {
      gamesNeedingRefresh.push(game.id);
    }
    if (game.status !== prevStatus) {
      stateDirty = true;
    }
  }

  for (const id of affectedByRecovery) {
    if (!state.games.some((g) => g.id === id) && isValidGameId(id)) {
      gamesNeedingRefresh.push(id);
    }
  }

  if (stateDirty) {
    saveStateAtomic(dataDir, state, { preserveExistingBackup: restoredFromBackup });
  }

  // 6. Prune rotated logs older than 30 days (never touches active hub.log).
  const prunedLogFiles = pruneOldLogFiles(getLogsDir(dataDir), options.logRetentionDays ?? 30);

  const summaryBanner = buildStartupBanner(
    recoveredCrash,
    restoredFromBackup,
    gamesNeedingRefresh,
    restoredBackupGames,
  );
  const elapsedMs = Math.round((performance.now() - t0) * 1000) / 1000;

  const report: StartupCheckReport = {
    elapsedMs,
    recoveredFromCrash: recoveredCrash,
    restoredFromBackupState: restoredFromBackup,
    seededBundledGames,
    totalGames: state.games.length,
    healthyGames,
    prunedLogFiles,
    gamesNeedingRefresh,
    restoredBackupGames,
    cleanedTempArtifacts: cleanedArtifacts,
    summaryBanner,
    dataDir,
    hubVersion: HUB_VERSION,
  };

  return { report, state };
}

function buildStartupBanner(
  recoveredCrash: boolean,
  restoredFromBackup: boolean,
  needsRefresh: readonly string[],
  restoredBackups: readonly string[],
): string {
  const parts: string[] = [];
  if (recoveredCrash) {
    parts.push('Recovered from an interrupted game refresh.');
  }
  if (restoredFromBackup) {
    parts.push('Restored library state from backup.');
  }
  if (restoredBackups.length > 0) {
    parts.push(`Restored previous copy of: ${restoredBackups.join(', ')}.`);
  }
  if (needsRefresh.length > 0) {
    parts.push(`Click Refresh Games to repair: ${needsRefresh.join(', ')}.`);
  }
  return parts.join(' ');
}
