import {
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  utimesSync,
  writeFileSync,
} from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { ACTIVE_LOG_FILENAME, pruneOldLogFiles } from '../src/main/logger.js';
import { createHubProtocolResolver } from '../src/main/protocol.js';
import {
  createDefaultSettings,
  getGameDir,
  getLogsDir,
  getRefreshLockPath,
  getSettingsPath,
  getStagingDir,
  getStatePath,
  getTmpDir,
  loadSettingsOrDefault,
  loadStateOrEmpty,
  runOfflineStartupCheck,
  saveSettingsAtomic,
  saveStateAtomic,
  writeRefreshLock,
} from '../src/main/storage.js';

const tempDirs: string[] = [];

function makeTempDir(prefix: string): string {
  const dir = mkdtempSync(path.join(os.tmpdir(), prefix));
  tempDirs.push(dir);
  return dir;
}

afterEach(() => {
  while (tempDirs.length > 0) {
    const dir = tempDirs.pop()!;
    rmSync(dir, { recursive: true, force: true });
  }
});

describe('Hub settings & state atomic persistence + offline startup recovery', () => {
  it('persists hub_settings.json atomically and falls back to .bak if primary is corrupted', () => {
    const dataDir = makeTempDir('sensorhub-settings-');

    const first = createDefaultSettings();
    first.tuioPort = 4321;
    first.kidsMode = true;
    first.masterVolume = 0.65;
    expect(saveSettingsAtomic(dataDir, first)).toBe(true);

    const second = { ...first, tuioPort: 5555 };
    expect(saveSettingsAtomic(dataDir, second)).toBe(true);

    // Corrupt primary file -> should recover from .bak (port 4321)
    writeFileSync(getSettingsPath(dataDir), '{ broken json !!!', 'utf8');
    const recovered = loadSettingsOrDefault(dataDir);
    expect(recovered.tuioPort).toBe(4321);
    expect(recovered.kidsMode).toBe(true);
    expect(recovered.masterVolume).toBeCloseTo(0.65, 5);
  });

  it('auto-seeds bundled games offline on first run and completes fast', () => {
    const dataDir = makeTempDir('sensorhub-seed-data-');
    const bundledRoot = makeTempDir('sensorhub-bundled-');
    const bundledGameDir = path.join(bundledRoot, 'target-pop');
    mkdirSync(path.join(bundledGameDir, 'dist-web'), { recursive: true });
    writeFileSync(
      path.join(bundledGameDir, 'game.json'),
      JSON.stringify({
        id: 'target-pop',
        title: 'Target Pop',
        version: '0.2.0',
        engine: 'brought',
        entry: 'dist-web/index.html',
        minHubVersion: '0.3.0',
        thumbnail: 'thumbnail.png',
      }),
    );
    writeFileSync(path.join(bundledGameDir, 'dist-web', 'index.html'), '<!doctype html><html></html>');
    writeFileSync(path.join(bundledGameDir, 'thumbnail.png'), Buffer.from([137, 80, 78, 71]));

    const { report, state } = runOfflineStartupCheck(dataDir, {
      bundledGamesDirs: [bundledRoot],
    });

    expect(report.seededBundledGames).toEqual(['target-pop']);
    expect(report.totalGames).toBe(1);
    expect(report.healthyGames).toBe(1);
    expect(report.recoveredFromCrash).toBe(false);
    expect(state.games[0]?.status).toBe('healthy');
    expect(existsSync(path.join(getGameDir(dataDir, 'target-pop'), 'dist-web', 'index.html'))).toBe(
      true,
    );
  });

  it('recovers from crash: restores .old backup, clears refresh.lock, _staging, and _tmp', () => {
    const dataDir = makeTempDir('sensorhub-crash-');
    const oldBackupDir = `${getGameDir(dataDir, 'target-pop')}.old.1234abcd`;
    mkdirSync(path.join(oldBackupDir, 'dist-web'), { recursive: true });
    const manifestJson = JSON.stringify({
      id: 'target-pop',
      title: 'Target Pop',
      version: '0.2.0',
      entry: 'dist-web/index.html',
    });
    const html = '<!doctype html><html><body>OK</body></html>';
    writeFileSync(path.join(oldBackupDir, 'game.json'), manifestJson);
    writeFileSync(path.join(oldBackupDir, 'dist-web', 'index.html'), html);

    // Simulate interrupted refresh state + leftover staging/tmp + refresh.lock
    saveStateAtomic(dataDir, {
      schemaVersion: 2,
      lastRefreshUtc: '',
      catalogUrl: 'https://example.com/manifest-brought.json',
      games: [
        {
          id: 'target-pop',
          title: 'Target Pop',
          version: '0.2.0',
          engine: 'brought',
          entry: 'dist-web/index.html',
          description: '',
          minHubVersion: '0.3.0',
          author: '',
          tags: [],
          installedSha256: 'a'.repeat(64),
          gameJsonSizeBytes: Buffer.byteLength(manifestJson),
          entryFileSizeBytes: Buffer.byteLength(html),
          thumbnailPath: '',
          status: 'healthy',
          bundled: false,
          installedAtUtc: '',
          lastCheckedUtc: '',
        },
      ],
    });
    writeRefreshLock(dataDir);
    mkdirSync(path.join(getStagingDir(dataDir), 'target-pop'), { recursive: true });
    mkdirSync(getTmpDir(dataDir), { recursive: true });
    writeFileSync(path.join(getTmpDir(dataDir), 'target-pop.zip.tmp'), 'partial');

    const { report, state } = runOfflineStartupCheck(dataDir);

    expect(report.recoveredFromCrash).toBe(true);
    expect(report.restoredBackupGames).toEqual(['target-pop']);
    expect(existsSync(getRefreshLockPath(dataDir))).toBe(false);
    expect(existsSync(oldBackupDir)).toBe(false);
    expect(existsSync(path.join(getGameDir(dataDir, 'target-pop'), 'game.json'))).toBe(true);
    expect(state.games[0]?.status).toBe('needs_refresh');
    expect(report.gamesNeedingRefresh).toContain('target-pop');
  });

  it('restores hub_state.json from .bak when primary state file is corrupt', () => {
    const dataDir = makeTempDir('sensorhub-state-bak-');
    saveStateAtomic(dataDir, {
      schemaVersion: 2,
      lastRefreshUtc: '2027-01-01T00:00:00Z',
      catalogUrl: 'https://example.com/m.json',
      games: [],
    });
    saveStateAtomic(dataDir, {
      schemaVersion: 2,
      lastRefreshUtc: '2027-01-02T00:00:00Z',
      catalogUrl: 'https://example.com/m.json',
      games: [],
    });

    writeFileSync(getStatePath(dataDir), 'NOT_JSON', 'utf8');
    const loaded = loadStateOrEmpty(dataDir);
    expect(loaded.restoredFromBackup).toBe(true);
    expect(loaded.state.lastRefreshUtc).toBe('2027-01-01T00:00:00Z');
  });

  it('prunes archived logs older than 30 days while preserving active hub.log and fresh logs', () => {
    const dataDir = makeTempDir('sensorhub-logs-');
    const logsDir = getLogsDir(dataDir);
    mkdirSync(logsDir, { recursive: true });

    const nowMs = Date.UTC(2027, 1, 1);
    const oldTime = new Date(nowMs - 35 * 24 * 60 * 60 * 1000);
    const recentTime = new Date(nowMs - 5 * 24 * 60 * 60 * 1000);

    const activeLog = path.join(logsDir, ACTIVE_LOG_FILENAME);
    const oldRotated = path.join(logsDir, 'hub-2026-12-01.log');
    const recentRotated = path.join(logsDir, 'hub-2027-01-28.log');

    writeFileSync(activeLog, 'active');
    writeFileSync(oldRotated, 'old');
    writeFileSync(recentRotated, 'recent');
    utimesSync(activeLog, oldTime, oldTime); // Active hub.log must NEVER be deleted even if old
    utimesSync(oldRotated, oldTime, oldTime);
    utimesSync(recentRotated, recentTime, recentTime);

    const pruned = pruneOldLogFiles(logsDir, 30, nowMs);
    expect(pruned).toBe(1);
    expect(existsSync(activeLog)).toBe(true);
    expect(existsSync(recentRotated)).toBe(true);
    expect(existsSync(oldRotated)).toBe(false);
  });

  it('routes multi-host brought:// protocol with fallback to bundled games and rejects bad slugs', () => {
    const root = makeTempDir('sensorhub-proto-');
    const hubDist = path.join(root, 'hub-dist');
    const wpDist = path.join(root, 'wp-dist');
    const dataDir = path.join(root, 'data');
    const bundled = path.join(root, 'bundled');

    mkdirSync(hubDist, { recursive: true });
    mkdirSync(wpDist, { recursive: true });
    mkdirSync(path.join(bundled, 'target-pop', 'dist-web'), { recursive: true });
    mkdirSync(path.join(dataDir, 'games', 'installed-game', 'dist-web'), { recursive: true });

    const resolver = createHubProtocolResolver({
      hubDistWebDir: hubDist,
      wallPulseDistWebDirs: [wpDist],
      dataDir,
      bundledGamesDirs: [bundled],
    });

    expect(resolver('hub')).toBe(path.resolve(hubDist));
    expect(resolver('wallpulse')).toBe(path.resolve(wpDist));
    expect(resolver('game-installed-game')).toBe(
      path.resolve(dataDir, 'games', 'installed-game', 'dist-web'),
    );
    expect(resolver('game-target-pop')).toBe(
      path.resolve(bundled, 'target-pop', 'dist-web'),
    );
    expect(resolver('game-../escape')).toBeNull();
    expect(resolver('unknown-host')).toBeNull();
  });
});
