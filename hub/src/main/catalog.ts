import { randomUUID } from 'node:crypto';
import {
  copyFileSync,
  existsSync,
  mkdirSync,
  renameSync,
  rmSync,
  statSync,
  unlinkSync,
  writeFileSync,
} from 'node:fs';
import path from 'node:path';
import type {
  CatalogGameEntry,
  CatalogHubInfo,
  CatalogManifest,
  GameRefreshItemStatus,
  HubStateData,
  InstalledGameRecord,
  RefreshProgressSnapshot,
  RefreshResult,
} from '../shared/types.js';
import {
  checkGameFilesLightweight,
  clearRefreshLock,
  getGamesRootDir,
  getStagingDir,
  getThumbnailsDir,
  getTmpDir,
  isValidGameId,
  isValidSha256Hex,
  OLD_SUFFIX,
  parseGameJsonFile,
  resolveSafeRelativePath,
  saveStateAtomic,
  upsertGameRecord,
  writeFileAtomicSync,
  writeRefreshLock,
} from './storage.js';
import { computeFileSha256Hex, extractZipSafely } from './zip.js';

const MAX_MANIFEST_BYTES = 4 * 1024 * 1024;
const MAX_THUMBNAIL_BYTES = 2 * 1024 * 1024;
const MAX_GAME_ZIP_BYTES = 512 * 1024 * 1024;

export type FetchLike = (input: string, init?: RequestInit) => Promise<Response>;

export function createIdleRefreshSnapshot(): RefreshProgressSnapshot {
  return {
    phase: 'idle',
    isBlocking: false,
    currentGameId: '',
    currentGameTitle: '',
    currentGameIndex: 0,
    totalGames: 0,
    bytesReceived: 0,
    totalBytes: 0,
    overallProgress01: 0,
    currentGameProgress01: 0,
    statusMessage: '',
    errorMessage: '',
    installedCount: 0,
    upToDateCount: 0,
    failedCount: 0,
    items: [],
  };
}

export function parseCatalogManifest(
  rawText: string,
): { ok: true; manifest: CatalogManifest } | { ok: false; error: string } {
  const cleaned = rawText.charCodeAt(0) === 0xfeff ? rawText.slice(1) : rawText;
  if (!cleaned.trim()) {
    return { ok: false, error: 'Catalog manifest JSON is empty.' };
  }

  let parsed: unknown;
  try {
    parsed = JSON.parse(cleaned);
  } catch (err) {
    return {
      ok: false,
      error: `Malformed catalog manifest JSON: ${err instanceof Error ? err.message : String(err)}`,
    };
  }

  if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
    return { ok: false, error: 'Catalog manifest root must be a JSON object.' };
  }

  const root = parsed as Record<string, unknown>;
  const schemaVersion =
    typeof root.schemaVersion === 'number' && Number.isInteger(root.schemaVersion)
      ? root.schemaVersion
      : 1;
  if (schemaVersion < 1) {
    return { ok: false, error: `Unsupported catalog schemaVersion: ${schemaVersion}.` };
  }

  let hub: CatalogHubInfo | null = null;
  if (typeof root.hub === 'object' && root.hub !== null && !Array.isArray(root.hub)) {
    const h = root.hub as Record<string, unknown>;
    hub = {
      version:
        (typeof h.version === 'string' && h.version.trim()) ||
        (typeof h.latestVersion === 'string' && h.latestVersion.trim()) ||
        '',
      downloadUrl: typeof h.downloadUrl === 'string' ? h.downloadUrl.trim() : '',
      releaseNotesUrl: typeof h.releaseNotesUrl === 'string' ? h.releaseNotesUrl.trim() : '',
      publishedAt: typeof h.publishedAt === 'string' ? h.publishedAt.trim() : undefined,
    };
  }

  if (!Array.isArray(root.games)) {
    return { ok: false, error: "Catalog manifest 'games' must be a JSON array." };
  }

  const games: CatalogGameEntry[] = [];
  for (const rawItem of root.games) {
    if (typeof rawItem !== 'object' || rawItem === null || Array.isArray(rawItem)) {
      continue;
    }
    const item = rawItem as Record<string, unknown>;
    const id = typeof item.id === 'string' ? item.id.trim().toLowerCase() : '';
    const title =
      (typeof item.title === 'string' && item.title.trim()) ||
      (typeof item.name === 'string' && item.name.trim()) ||
      '';
    const version = typeof item.version === 'string' ? item.version.trim() : '';
    const sha256 = typeof item.sha256 === 'string' ? item.sha256.trim().toLowerCase() : '';
    const downloadUrl = typeof item.downloadUrl === 'string' ? item.downloadUrl.trim() : '';

    if (!isValidGameId(id)) {
      return { ok: false, error: `Invalid catalog game id '${id}'.` };
    }
    if (!title) {
      return { ok: false, error: `Catalog game '${id}' is missing 'title'/'name'.` };
    }
    if (!version) {
      return { ok: false, error: `Catalog game '${id}' is missing 'version'.` };
    }
    if (!isValidSha256Hex(sha256)) {
      return {
        ok: false,
        error: `Catalog game '${id}' has invalid sha256 (must be 64 hex chars).`,
      };
    }
    if (!downloadUrl) {
      return { ok: false, error: `Catalog game '${id}' is missing 'downloadUrl'.` };
    }

    games.push({
      id,
      title,
      version,
      engine:
        typeof item.engine === 'string' && item.engine.trim() ? item.engine.trim() : 'brought',
      entry:
        typeof item.entry === 'string' && item.entry.trim()
          ? item.entry.trim().replace(/\\/g, '/')
          : 'dist-web/index.html',
      description: typeof item.description === 'string' ? item.description.trim() : '',
      sha256,
      sizeBytes:
        typeof item.sizeBytes === 'number' && Number.isFinite(item.sizeBytes) && item.sizeBytes >= 0
          ? item.sizeBytes
          : 0,
      downloadUrl,
      thumbnailUrl: typeof item.thumbnailUrl === 'string' ? item.thumbnailUrl.trim() : '',
      minHubVersion:
        typeof item.minHubVersion === 'string' && item.minHubVersion.trim()
          ? item.minHubVersion.trim()
          : '0.3.0',
      author: typeof item.author === 'string' ? item.author.trim() : '',
      tags: Array.isArray(item.tags)
        ? item.tags.filter((t): t is string => typeof t === 'string' && t.trim().length > 0)
        : [],
      publishedAt: typeof item.publishedAt === 'string' ? item.publishedAt.trim() : '',
    });
  }

  return {
    ok: true,
    manifest: {
      schemaVersion,
      engine: typeof root.engine === 'string' ? root.engine.trim() : 'brought',
      generatedAt: typeof root.generatedAt === 'string' ? root.generatedAt.trim() : '',
      hub,
      games,
    },
  };
}

function resolveRelativeUrl(baseUrl: string, targetUrl: string): string {
  try {
    return new URL(targetUrl, baseUrl).toString();
  } catch {
    return targetUrl;
  }
}

function formatByteProgress(received: number, total: number): string {
  const fmt = (n: number): string => {
    if (n >= 1024 * 1024) return `${(n / (1024 * 1024)).toFixed(1)} MB`;
    if (n >= 1024) return `${(n / 1024).toFixed(0)} KB`;
    return `${n} B`;
  };
  return total > 0 ? `${fmt(received)} / ${fmt(total)}` : fmt(received);
}

function cloneState(state: HubStateData): HubStateData {
  return {
    schemaVersion: state.schemaVersion,
    lastRefreshUtc: state.lastRefreshUtc,
    catalogUrl: state.catalogUrl,
    games: state.games.map((g) => ({ ...g, tags: [...g.tags] })),
  };
}

function safeRm(targetPath: string): void {
  try {
    rmSync(targetPath, { recursive: true, force: true });
  } catch {
    // Best-effort cleanup.
  }
}

function safeUnlink(filePath: string): void {
  try {
    if (existsSync(filePath)) {
      unlinkSync(filePath);
    }
  } catch {
    // Best-effort cleanup.
  }
}

/**
 * Atomic directory swap: `final -> .old.<id>`, `staging -> final`, then remove `.old.<id>`.
 * If moving `staging -> final` fails, restores `.old.<id> -> final`.
 */
function swapStagingIntoFinal(stagingDir: string, finalDir: string, oldDir: string): void {
  const hadFinal = existsSync(finalDir);
  if (hadFinal) {
    renameSync(finalDir, oldDir);
  }
  try {
    renameSync(stagingDir, finalDir);
  } catch (err) {
    if (hadFinal && existsSync(oldDir) && !existsSync(finalDir)) {
      try {
        renameSync(oldDir, finalDir);
      } catch {
        // Leave .old for startup crash recovery.
      }
    }
    throw err;
  }
  if (hadFinal) {
    safeRm(oldDir);
  }
}

export class CatalogRefreshService {
  private readonly fetchFn: FetchLike;
  private snapshot: RefreshProgressSnapshot = createIdleRefreshSnapshot();
  private activeController: AbortController | null = null;
  private running = false;

  constructor(fetchFn?: FetchLike) {
    this.fetchFn = fetchFn ?? ((input, init) => fetch(input, init));
  }

  public getSnapshot(): RefreshProgressSnapshot {
    return { ...this.snapshot, items: this.snapshot.items.map((item) => ({ ...item })) };
  }

  public isRunning(): boolean {
    return this.running;
  }

  public cancel(): void {
    this.activeController?.abort();
  }

  public async refresh(
    dataDir: string,
    catalogUrl: string,
    currentState: HubStateData,
    onProgress?: (snapshot: RefreshProgressSnapshot) => void,
  ): Promise<RefreshResult> {
    if (this.running) {
      throw new Error('A catalog refresh is already in progress.');
    }

    this.running = true;
    const controller = new AbortController();
    this.activeController = controller;
    const state = cloneState(currentState);

    const gamesDir = getGamesRootDir(dataDir);
    const tmpDir = getTmpDir(dataDir);
    const stagingDir = getStagingDir(dataDir);

    let items: GameRefreshItemStatus[] = [];
    let installedCount = 0;
    let upToDateCount = 0;
    let failedCount = 0;
    const errors: string[] = [];

    const publish = (next: RefreshProgressSnapshot): void => {
      this.snapshot = next;
      onProgress?.(this.getSnapshot());
    };

    try {
      mkdirSync(dataDir, { recursive: true });
      mkdirSync(gamesDir, { recursive: true });
      mkdirSync(tmpDir, { recursive: true });
      mkdirSync(stagingDir, { recursive: true });

      writeRefreshLock(dataDir);

      publish({
        ...createIdleRefreshSnapshot(),
        phase: 'fetching_manifest',
        isBlocking: true,
        statusMessage: `Fetching catalog manifest from ${catalogUrl}...`,
        overallProgress01: 0.02,
      });

      const manifestBytes = await this.downloadBytesBounded(
        catalogUrl,
        MAX_MANIFEST_BYTES,
        controller.signal,
      );
      const parsed = parseCatalogManifest(Buffer.from(manifestBytes).toString('utf8'));
      if (!parsed.ok) {
        return this.finishFailure(
          dataDir,
          state,
          items,
          installedCount,
          upToDateCount,
          1,
          `Invalid catalog manifest: ${parsed.error}`,
          publish,
        );
      }

      const manifest = parsed.manifest;
      state.catalogUrl = catalogUrl;

      const total = manifest.games.length;
      items = manifest.games.map((g) => ({
        id: g.id,
        title: g.title,
        version: g.version,
        state: 'pending',
        detail: 'Waiting...',
        bytesReceived: 0,
        totalBytes: g.sizeBytes,
      }));

      publish({
        ...createIdleRefreshSnapshot(),
        phase: 'comparing',
        isBlocking: true,
        totalGames: total,
        statusMessage:
          total === 0
            ? 'Catalog is empty.'
            : `Checking ${total} game(s) against local installation...`,
        overallProgress01: total === 0 ? 1 : 0.05,
        items: items.map((x) => ({ ...x })),
      });

      for (let i = 0; i < total; i++) {
        if (controller.signal.aborted) {
          throw new DOMException('Aborted', 'AbortError');
        }

        const entry = manifest.games[i]!;
        const existing = state.games.find((g) => g.id === entry.id);
        const upToDate =
          existing !== undefined &&
          existing.status === 'healthy' &&
          existing.installedSha256.toLowerCase() === entry.sha256.toLowerCase() &&
          checkGameFilesLightweight(gamesDir, existing);

        if (upToDate && existing) {
          if (entry.thumbnailUrl) {
            const thumbUrl = resolveRelativeUrl(catalogUrl, entry.thumbnailUrl);
            await this.tryDownloadThumbnail(thumbUrl, dataDir, entry.id, null, controller.signal);
          }

          existing.title = entry.title;
          existing.description = entry.description;
          existing.minHubVersion = entry.minHubVersion;
          existing.tags = [...entry.tags];
          existing.lastCheckedUtc = new Date().toISOString();
          upToDateCount += 1;

          items[i] = {
            id: entry.id,
            title: entry.title,
            version: entry.version,
            state: 'up_to_date',
            detail: 'Up to date (SHA-256 matches)',
            bytesReceived: entry.sizeBytes,
            totalBytes: entry.sizeBytes,
          };

          publish({
            phase: 'comparing',
            isBlocking: true,
            currentGameId: entry.id,
            currentGameTitle: entry.title,
            currentGameIndex: i + 1,
            totalGames: total,
            bytesReceived: entry.sizeBytes,
            totalBytes: entry.sizeBytes,
            overallProgress01: (i + 1) / total,
            currentGameProgress01: 1,
            statusMessage: `${entry.title} is already up to date.`,
            errorMessage: '',
            installedCount,
            upToDateCount,
            failedCount,
            items: items.map((x) => ({ ...x })),
          });
          continue;
        }

        const zipTmpPath = path.join(tmpDir, `${entry.id}.zip.tmp`);
        const gameStagingDir = path.join(stagingDir, entry.id);
        const finalGameDir = path.join(gamesDir, entry.id);
        const oldGameDir = `${finalGameDir}${OLD_SUFFIX}.${randomUUID().replace(/-/g, '').slice(0, 8)}`;

        try {
          safeUnlink(zipTmpPath);
          safeRm(gameStagingDir);

          const downloadUrl = resolveRelativeUrl(catalogUrl, entry.downloadUrl);
          const expectedBytes = entry.sizeBytes;

          items[i] = {
            id: entry.id,
            title: entry.title,
            version: entry.version,
            state: 'downloading',
            detail: 'Downloading...',
            bytesReceived: 0,
            totalBytes: expectedBytes,
          };

          publish({
            phase: 'downloading',
            isBlocking: true,
            currentGameId: entry.id,
            currentGameTitle: entry.title,
            currentGameIndex: i + 1,
            totalGames: total,
            bytesReceived: 0,
            totalBytes: expectedBytes,
            overallProgress01: i / total,
            currentGameProgress01: 0,
            statusMessage: `Downloading ${entry.title} v${entry.version}...`,
            errorMessage: '',
            installedCount,
            upToDateCount,
            failedCount,
            items: items.map((x) => ({ ...x })),
          });

          const downloadedBytes = await this.downloadFileWithProgress(
            downloadUrl,
            zipTmpPath,
            expectedBytes,
            (received, totalLen) => {
              const denom = totalLen > 0 ? totalLen : expectedBytes;
              const curFrac = denom > 0 ? Math.min(1, received / denom) : 0;
              const overallFrac = Math.min(1, (i + curFrac * 0.75) / total);
              const detail = formatByteProgress(received, denom);

              items[i] = {
                id: entry.id,
                title: entry.title,
                version: entry.version,
                state: 'downloading',
                detail,
                bytesReceived: received,
                totalBytes: denom,
              };

              publish({
                phase: 'downloading',
                isBlocking: true,
                currentGameId: entry.id,
                currentGameTitle: entry.title,
                currentGameIndex: i + 1,
                totalGames: total,
                bytesReceived: received,
                totalBytes: denom,
                overallProgress01: overallFrac,
                currentGameProgress01: curFrac,
                statusMessage: `Downloading ${entry.title}: ${detail}`,
                errorMessage: '',
                installedCount,
                upToDateCount,
                failedCount,
                items: items.map((x) => ({ ...x })),
              });
            },
            controller.signal,
          );

          // Verify SHA-256 BEFORE extraction!
          items[i] = {
            id: entry.id,
            title: entry.title,
            version: entry.version,
            state: 'verifying',
            detail: 'Verifying SHA-256...',
            bytesReceived: downloadedBytes,
            totalBytes: downloadedBytes,
          };

          publish({
            phase: 'verifying',
            isBlocking: true,
            currentGameId: entry.id,
            currentGameTitle: entry.title,
            currentGameIndex: i + 1,
            totalGames: total,
            bytesReceived: downloadedBytes,
            totalBytes: downloadedBytes,
            overallProgress01: Math.min(1, (i + 0.8) / total),
            currentGameProgress01: 0.85,
            statusMessage: `Verifying SHA-256 for ${entry.title}...`,
            errorMessage: '',
            installedCount,
            upToDateCount,
            failedCount,
            items: items.map((x) => ({ ...x })),
          });

          const actualSha = await computeFileSha256Hex(zipTmpPath);
          if (actualSha.toLowerCase() !== entry.sha256.toLowerCase()) {
            throw new Error(
              `SHA-256 mismatch for '${entry.id}' (expected ${entry.sha256.slice(0, 12)}..., got ${actualSha.slice(0, 12)}...).`,
            );
          }

          items[i] = {
            id: entry.id,
            title: entry.title,
            version: entry.version,
            state: 'installing',
            detail: 'Extracting & validating...',
            bytesReceived: downloadedBytes,
            totalBytes: downloadedBytes,
          };

          publish({
            phase: 'installing',
            isBlocking: true,
            currentGameId: entry.id,
            currentGameTitle: entry.title,
            currentGameIndex: i + 1,
            totalGames: total,
            bytesReceived: downloadedBytes,
            totalBytes: downloadedBytes,
            overallProgress01: Math.min(1, (i + 0.9) / total),
            currentGameProgress01: 0.95,
            statusMessage: `Installing ${entry.title}...`,
            errorMessage: '',
            installedCount,
            upToDateCount,
            failedCount,
            items: items.map((x) => ({ ...x })),
          });

          extractZipSafely(zipTmpPath, gameStagingDir);

          // Validate game.json + entry HTML exist inside staging dir.
          const stagedManifestPath = path.join(gameStagingDir, 'game.json');
          const gameManifest = parseGameJsonFile(stagedManifestPath);
          if (!gameManifest) {
            throw new Error(`Extracted game.json is missing or invalid for '${entry.id}'.`);
          }
          if (gameManifest.id !== entry.id) {
            throw new Error(
              `Extracted game.json id '${gameManifest.id}' does not match catalog id '${entry.id}'.`,
            );
          }

          const entryRel = gameManifest.entry || entry.entry || 'dist-web/index.html';
          const stagedEntryPath = resolveSafeRelativePath(gameStagingDir, entryRel);
          if (!stagedEntryPath || !existsSync(stagedEntryPath)) {
            throw new Error(`Entry file '${entryRel}' not found in extracted package for '${entry.id}'.`);
          }

          const gameJsonSize = statSync(stagedManifestPath).size;
          const entrySize = statSync(stagedEntryPath).size;

          let thumbnailRel = '';
          if (entry.thumbnailUrl) {
            const thumbUrl = resolveRelativeUrl(catalogUrl, entry.thumbnailUrl);
            thumbnailRel = await this.tryDownloadThumbnail(
              thumbUrl,
              dataDir,
              entry.id,
              gameStagingDir,
              controller.signal,
            );
          } else {
            const stagedThumb = resolveSafeRelativePath(gameStagingDir, gameManifest.thumbnail);
            if (stagedThumb && existsSync(stagedThumb)) {
              thumbnailRel = gameManifest.thumbnail;
            }
          }

          // Atomic directory swap into final location.
          swapStagingIntoFinal(gameStagingDir, finalGameDir, oldGameDir);
          safeUnlink(zipTmpPath);

          const nowIso = new Date().toISOString();
          const record: InstalledGameRecord = {
            id: entry.id,
            title: gameManifest.title || entry.title,
            version: gameManifest.version || entry.version,
            engine: gameManifest.engine || entry.engine || 'brought',
            entry: entryRel,
            description: gameManifest.description || entry.description,
            minHubVersion: gameManifest.minHubVersion || entry.minHubVersion,
            author: gameManifest.author || entry.author,
            tags: entry.tags.length > 0 ? [...entry.tags] : [...gameManifest.tags],
            installedSha256: entry.sha256.toLowerCase(),
            gameJsonSizeBytes: gameJsonSize,
            entryFileSizeBytes: entrySize,
            thumbnailPath: thumbnailRel,
            status: 'healthy',
            bundled: false,
            installedAtUtc: nowIso,
            lastCheckedUtc: nowIso,
          };

          upsertGameRecord(state, record);
          saveStateAtomic(dataDir, state);
          installedCount += 1;

          items[i] = {
            id: entry.id,
            title: record.title,
            version: record.version,
            state: 'installed',
            detail: `Installed v${record.version}`,
            bytesReceived: downloadedBytes,
            totalBytes: downloadedBytes,
          };

          publish({
            phase: 'installing',
            isBlocking: true,
            currentGameId: entry.id,
            currentGameTitle: record.title,
            currentGameIndex: i + 1,
            totalGames: total,
            bytesReceived: downloadedBytes,
            totalBytes: downloadedBytes,
            overallProgress01: (i + 1) / total,
            currentGameProgress01: 1,
            statusMessage: `Installed ${record.title} v${record.version}.`,
            errorMessage: '',
            installedCount,
            upToDateCount,
            failedCount,
            items: items.map((x) => ({ ...x })),
          });
        } catch (err) {
          safeUnlink(zipTmpPath);
          safeRm(gameStagingDir);

          if (controller.signal.aborted || (err instanceof Error && err.name === 'AbortError')) {
            throw err;
          }

          failedCount += 1;
          const msg = err instanceof Error ? err.message : String(err);
          errors.push(`${entry.id}: ${msg}`);
          items[i] = {
            id: entry.id,
            title: entry.title,
            version: entry.version,
            state: 'failed',
            detail: msg,
            bytesReceived: items[i]?.bytesReceived ?? 0,
            totalBytes: entry.sizeBytes,
          };

          publish({
            phase: 'installing',
            isBlocking: true,
            currentGameId: entry.id,
            currentGameTitle: entry.title,
            currentGameIndex: i + 1,
            totalGames: total,
            bytesReceived: 0,
            totalBytes: entry.sizeBytes,
            overallProgress01: (i + 1) / total,
            currentGameProgress01: 1,
            statusMessage: `Failed to install ${entry.title}: ${msg}`,
            errorMessage: msg,
            installedCount,
            upToDateCount,
            failedCount,
            items: items.map((x) => ({ ...x })),
          });
        }
      }

      state.lastRefreshUtc = new Date().toISOString();
      saveStateAtomic(dataDir, state);
      clearRefreshLock(dataDir);

      const succeeded = failedCount === 0;
      const summaryMsg = succeeded
        ? `Refresh complete (${installedCount} installed, ${upToDateCount} up to date).`
        : `Refresh finished with ${failedCount} error(s) (${installedCount} installed, ${upToDateCount} up to date).`;

      const finalSnapshot: RefreshProgressSnapshot = {
        phase: succeeded ? 'completed' : 'failed',
        isBlocking: false,
        currentGameId: '',
        currentGameTitle: '',
        currentGameIndex: total,
        totalGames: total,
        bytesReceived: 0,
        totalBytes: 0,
        overallProgress01: 1,
        currentGameProgress01: 1,
        statusMessage: summaryMsg,
        errorMessage: errors.join(' | '),
        installedCount,
        upToDateCount,
        failedCount,
        items: items.map((x) => ({ ...x })),
      };
      publish(finalSnapshot);

      return {
        succeeded,
        cancelled: false,
        installedCount,
        upToDateCount,
        failedCount,
        errorMessage: finalSnapshot.errorMessage,
        updatedState: state,
        finalSnapshot,
      };
    } catch (err) {
      if (controller.signal.aborted || (err instanceof Error && err.name === 'AbortError')) {
        clearRefreshLock(dataDir);
        const finalSnapshot: RefreshProgressSnapshot = {
          ...createIdleRefreshSnapshot(),
          phase: 'cancelled',
          isBlocking: false,
          totalGames: items.length,
          statusMessage: 'Refresh cancelled.',
          installedCount,
          upToDateCount,
          failedCount,
          items: items.map((x) => ({ ...x })),
        };
        publish(finalSnapshot);
        return {
          succeeded: false,
          cancelled: true,
          installedCount,
          upToDateCount,
          failedCount,
          errorMessage: 'Refresh cancelled.',
          updatedState: state,
          finalSnapshot,
        };
      }

      const msg = err instanceof Error ? err.message : String(err);
      return this.finishFailure(
        dataDir,
        state,
        items,
        installedCount,
        upToDateCount,
        Math.max(1, failedCount),
        msg,
        publish,
      );
    } finally {
      this.activeController = null;
      this.running = false;
    }
  }

  private finishFailure(
    dataDir: string,
    state: HubStateData,
    items: GameRefreshItemStatus[],
    installedCount: number,
    upToDateCount: number,
    failedCount: number,
    errorMessage: string,
    publish: (snapshot: RefreshProgressSnapshot) => void,
  ): RefreshResult {
    clearRefreshLock(dataDir);
    const finalSnapshot: RefreshProgressSnapshot = {
      ...createIdleRefreshSnapshot(),
      phase: 'failed',
      isBlocking: false,
      totalGames: items.length,
      statusMessage: errorMessage,
      errorMessage,
      installedCount,
      upToDateCount,
      failedCount,
      items: items.map((x) => ({ ...x })),
    };
    publish(finalSnapshot);
    return {
      succeeded: false,
      cancelled: false,
      installedCount,
      upToDateCount,
      failedCount,
      errorMessage,
      updatedState: state,
      finalSnapshot,
    };
  }

  private async downloadBytesBounded(
    url: string,
    maxBytes: number,
    signal: AbortSignal,
  ): Promise<Uint8Array> {
    const res = await this.fetchFn(url, { method: 'GET', signal });
    if (!res.ok) {
      throw new Error(`HTTP ${res.status} fetching ${url}`);
    }
    const contentLenHeader = res.headers.get('content-length');
    if (contentLenHeader && /^\d+$/.test(contentLenHeader.trim())) {
      const declared = Number(contentLenHeader.trim());
      if (declared > maxBytes) {
        throw new Error(`Response exceeds maximum size of ${maxBytes} bytes.`);
      }
    }
    if (!res.body) {
      const buf = new Uint8Array(await res.arrayBuffer());
      if (buf.byteLength > maxBytes) {
        throw new Error(`Response exceeds maximum size of ${maxBytes} bytes.`);
      }
      return buf;
    }

    const reader = res.body.getReader();
    const chunks: Uint8Array[] = [];
    let total = 0;
    try {
      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        if (!value || value.byteLength === 0) continue;
        total += value.byteLength;
        if (total > maxBytes) {
          await reader.cancel().catch(() => {});
          throw new Error(`Response exceeds maximum size of ${maxBytes} bytes.`);
        }
        chunks.push(value);
      }
    } finally {
      reader.releaseLock();
    }

    const merged = new Uint8Array(total);
    let offset = 0;
    for (const chunk of chunks) {
      merged.set(chunk, offset);
      offset += chunk.byteLength;
    }
    return merged;
  }

  private async downloadFileWithProgress(
    url: string,
    destPath: string,
    expectedBytes: number,
    onBytes: (received: number, total: number) => void,
    signal: AbortSignal,
  ): Promise<number> {
    const res = await this.fetchFn(url, { method: 'GET', signal });
    if (!res.ok) {
      throw new Error(`HTTP ${res.status} downloading ${url}`);
    }
    const headerLen = res.headers.get('content-length');
    const totalLen =
      headerLen && /^\d+$/.test(headerLen.trim()) ? Number(headerLen.trim()) : expectedBytes;
    if (totalLen > MAX_GAME_ZIP_BYTES) {
      throw new Error(`Package exceeds maximum size limit (${MAX_GAME_ZIP_BYTES} bytes).`);
    }

    const chunks: Uint8Array[] = [];
    let received = 0;
    if (!res.body) {
      const arr = new Uint8Array(await res.arrayBuffer());
      if (arr.byteLength > MAX_GAME_ZIP_BYTES) {
        throw new Error(`Package exceeds maximum size limit (${MAX_GAME_ZIP_BYTES} bytes).`);
      }
      received = arr.byteLength;
      chunks.push(arr);
      onBytes(received, totalLen);
    } else {
      const reader = res.body.getReader();
      try {
        while (true) {
          const { done, value } = await reader.read();
          if (done) break;
          if (!value || value.byteLength === 0) continue;
          received += value.byteLength;
          if (received > MAX_GAME_ZIP_BYTES) {
            await reader.cancel().catch(() => {});
            throw new Error(`Package exceeds maximum size limit (${MAX_GAME_ZIP_BYTES} bytes).`);
          }
          chunks.push(value);
          onBytes(received, totalLen);
        }
      } finally {
        reader.releaseLock();
      }
    }

    mkdirSync(path.dirname(destPath), { recursive: true });
    writeFileSync(destPath, Buffer.concat(chunks));
    return received;
  }

  private async tryDownloadThumbnail(
    thumbUrl: string,
    dataDir: string,
    slug: string,
    copyIntoStagingDir: string | null,
    signal: AbortSignal,
  ): Promise<string> {
    try {
      const bytes = await this.downloadBytesBounded(thumbUrl, MAX_THUMBNAIL_BYTES, signal);
      if (bytes.byteLength === 0) {
        return '';
      }
      const thumbsDir = getThumbnailsDir(dataDir);
      mkdirSync(thumbsDir, { recursive: true });
      const destThumb = path.join(thumbsDir, `${slug}.png`);
      writeFileAtomicSync(destThumb, bytes);
      if (copyIntoStagingDir) {
        copyFileSync(destThumb, path.join(copyIntoStagingDir, 'thumbnail.png'));
      }
      return 'thumbnail.png';
    } catch {
      return '';
    }
  }
}
