import { existsSync } from 'node:fs';
import path from 'node:path';
import type { BroughtProtocolRootResolver } from 'brought/electron';
import { getGamesRootDir, getThumbnailsDir, isValidGameId } from './storage.js';

export interface HubProtocolPaths {
  readonly hubDistWebDir: string;
  readonly wallPulseDistWebDirs: readonly string[];
  readonly dataDir: string;
  readonly bundledGamesDirs: readonly string[];
}

function firstExistingDir(candidates: readonly string[]): string | null {
  for (const dir of candidates) {
    if (dir && existsSync(dir)) {
      return path.resolve(dir);
    }
  }
  return null;
}

/**
 * Multi-host `brought://<host>/*` root directory resolver for SensorHub:
 * - `brought://hub/*` -> Hub renderer `dist-web/`
 * - `brought://wallpulse/*` -> bundled/dev WallPulse `dist-web/`
 * - `brought://game-<slug>/*` -> `%LOCALAPPDATA%\SensorHub\games\<slug>\dist-web\`
 *   with fallback to bundled default games (`bundled-games/<slug>/dist-web` or dev `../../games/<slug>/dist-web`)
 * - `brought://game-meta-<slug>/*` -> game root folder (for `thumbnail.png` & `game.json`)
 * - `brought://thumbnails/*` -> `%LOCALAPPDATA%\SensorHub\thumbnails\` (downloaded catalog card thumbnails)
 */
export function createHubProtocolResolver(paths: HubProtocolPaths): BroughtProtocolRootResolver {
  return (hostname: string): string | null => {
    const host = hostname.trim().toLowerCase();

    if (host === 'hub' || host === 'app') {
      return path.resolve(paths.hubDistWebDir);
    }

    if (host === 'wallpulse') {
      return firstExistingDir(paths.wallPulseDistWebDirs);
    }

    if (host === 'thumbnails') {
      const thumbsDir = getThumbnailsDir(paths.dataDir);
      return existsSync(thumbsDir) ? path.resolve(thumbsDir) : null;
    }

    if (host.startsWith('game-meta-')) {
      const slug = host.slice('game-meta-'.length);
      if (!isValidGameId(slug)) {
        return null;
      }
      const candidates = [
        path.join(getGamesRootDir(paths.dataDir), slug),
        ...paths.bundledGamesDirs.map((dir) => path.join(dir, slug)),
      ];
      return firstExistingDir(candidates);
    }

    if (host.startsWith('game-')) {
      const slug = host.slice('game-'.length);
      if (!isValidGameId(slug)) {
        return null;
      }
      const installedGameDir = path.join(getGamesRootDir(paths.dataDir), slug);
      const candidates = [
        path.join(installedGameDir, 'dist-web'),
        ...paths.bundledGamesDirs.map((dir) => path.join(dir, slug, 'dist-web')),
      ];
      return firstExistingDir(candidates);
    }

    return null;
  };
}
