import type { HubCliOptions } from '../shared/types.js';

function parsePositiveInt(raw: string | undefined): number | null {
  if (!raw) {
    return null;
  }
  const trimmed = raw.trim();
  if (!/^\d+$/.test(trimmed)) {
    return null;
  }
  const n = Number(trimmed);
  return Number.isSafeInteger(n) && n > 0 ? n : null;
}

function parseNonNegativeInt(raw: string | undefined): number | null {
  if (!raw) {
    return null;
  }
  const trimmed = raw.trim();
  if (!/^\d+$/.test(trimmed)) {
    return null;
  }
  const n = Number(trimmed);
  return Number.isSafeInteger(n) && n >= 0 ? n : null;
}

function parsePort(raw: string | undefined): number | null {
  const n = parsePositiveInt(raw);
  if (n === null || n > 65535) {
    return null;
  }
  return n;
}

/**
 * Pure CLI argument parser for Electron SensorHub.
 * Supports both `--flag value` and `--flag=value` syntax.
 */
export function parseHubCliArgs(argv: readonly string[]): HubCliOptions {
  let mode: 'hub' | 'wallpulse' = 'hub';
  let launchGame: string | null = null;
  let windowed = false;
  let dataDir: string | null = null;
  let catalogUrl: string | null = null;
  let feedbackUrl: string | null = null;
  let tuioPort: number | null = null;
  let noTuio = false;
  let noLidar = false;
  let verifyStartup = false;
  let smokeFrames: number | null = null;
  let smokeMs: number | null = null;
  let screenshotPath: string | null = null;

  for (let i = 0; i < argv.length; i++) {
    const raw = argv[i];
    if (!raw || !raw.startsWith('--')) {
      continue;
    }

    let flag = raw;
    let inlineValue: string | undefined;
    const eqIndex = raw.indexOf('=');
    if (eqIndex !== -1) {
      flag = raw.slice(0, eqIndex);
      inlineValue = raw.slice(eqIndex + 1);
    }

    const consumeValue = (): string | undefined => {
      if (inlineValue !== undefined) {
        return inlineValue;
      }
      const next = argv[i + 1];
      if (next !== undefined && !next.startsWith('--')) {
        i += 1;
        return next;
      }
      return undefined;
    };

    switch (flag) {
      case '--mode': {
        const val = consumeValue()?.trim().toLowerCase();
        if (val === 'wallpulse' || val === 'wall-pulse') {
          mode = 'wallpulse';
        } else if (val === 'hub') {
          mode = 'hub';
        }
        break;
      }
      case '--launch-game': {
        const val = consumeValue()?.trim();
        if (val) {
          launchGame = val;
        }
        break;
      }
      case '--windowed': {
        windowed = true;
        break;
      }
      case '--data-dir': {
        const val = consumeValue()?.trim();
        if (val) {
          dataDir = val;
        }
        break;
      }
      case '--catalog-url': {
        const val = consumeValue()?.trim();
        if (val) {
          catalogUrl = val;
        }
        break;
      }
      case '--feedback-url': {
        const val = consumeValue()?.trim();
        if (val) {
          feedbackUrl = val;
        }
        break;
      }
      case '--tuio-port': {
        const parsed = parsePort(consumeValue());
        if (parsed !== null) {
          tuioPort = parsed;
        }
        break;
      }
      case '--no-tuio': {
        noTuio = true;
        break;
      }
      case '--no-lidar': {
        noLidar = true;
        break;
      }
      case '--verify-startup': {
        verifyStartup = true;
        break;
      }
      case '--smoke-frames': {
        const parsed = parsePositiveInt(consumeValue());
        if (parsed !== null) {
          smokeFrames = parsed;
        }
        break;
      }
      case '--smoke-ms': {
        const parsed = parseNonNegativeInt(consumeValue());
        if (parsed !== null) {
          smokeMs = parsed;
        }
        break;
      }
      case '--screenshot': {
        const val = consumeValue()?.trim();
        if (val) {
          screenshotPath = val;
        }
        break;
      }
      default:
        break;
    }
  }

  return {
    mode,
    launchGame,
    windowed,
    dataDir,
    catalogUrl,
    feedbackUrl,
    tuioPort,
    noTuio,
    noLidar,
    verifyStartup,
    smokeFrames,
    smokeMs,
    screenshotPath,
  };
}
