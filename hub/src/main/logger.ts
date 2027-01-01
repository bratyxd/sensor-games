import {
  appendFileSync,
  existsSync,
  mkdirSync,
  readdirSync,
  renameSync,
  statSync,
  unlinkSync,
} from 'node:fs';
import path from 'node:path';

export const ACTIVE_LOG_FILENAME = 'hub.log';
export const DEFAULT_LOG_RETENTION_DAYS = 30;
const MAX_ROTATE_BYTES = 5 * 1024 * 1024; // 5 MB rotation threshold

export type LogLevel = 'INFO' | 'WARN' | 'ERROR' | 'DEBUG';

export interface HubLogger {
  readonly logFilePath: string;
  readonly logsDir: string;
  info(scope: string, message: string): void;
  warn(scope: string, message: string): void;
  error(scope: string, message: string): void;
  debug(scope: string, message: string): void;
}

function isArchivableLogName(fileName: string): boolean {
  const lower = fileName.toLowerCase();
  if (lower.endsWith('.log') || lower.endsWith('.txt')) {
    return true;
  }
  const idx = lower.indexOf('.log.');
  return idx > 0 && idx + 5 < lower.length;
}

/**
 * Best-effort, non-recursive local log retention cleanup for `<dataDir>/Logs/`.
 * Removes rotated/archived logs older than `maxAgeDays` while never touching active `hub.log` or `engine.log`.
 */
export function pruneOldLogFiles(
  logsDir: string,
  maxAgeDays: number = DEFAULT_LOG_RETENTION_DAYS,
  nowMs: number = Date.now(),
): number {
  if (!logsDir || maxAgeDays <= 0 || !existsSync(logsDir)) {
    return 0;
  }

  const cutoffMs = nowMs - maxAgeDays * 24 * 60 * 60 * 1000;
  let pruned = 0;

  try {
    const entries = readdirSync(logsDir, { withFileTypes: true });
    for (const entry of entries) {
      if (!entry.isFile()) {
        continue;
      }
      const lower = entry.name.toLowerCase();
      if (lower === ACTIVE_LOG_FILENAME || lower === 'engine.log') {
        continue;
      }
      if (!isArchivableLogName(entry.name)) {
        continue;
      }
      const fullPath = path.join(logsDir, entry.name);
      try {
        const st = statSync(fullPath);
        if (st.mtimeMs < cutoffMs) {
          unlinkSync(fullPath);
          pruned += 1;
        }
      } catch {
        // Ignore locked or already deleted log files.
      }
    }
  } catch {
    // Non-fatal: never block startup on log enumeration errors.
  }

  return pruned;
}

export function createHubLogger(dataDir: string, mirrorConsole: boolean = false): HubLogger {
  const logsDir = path.join(dataDir, 'Logs');
  const logFilePath = path.join(logsDir, ACTIVE_LOG_FILENAME);

  try {
    mkdirSync(logsDir, { recursive: true });
    if (existsSync(logFilePath)) {
      const st = statSync(logFilePath);
      if (st.size >= MAX_ROTATE_BYTES) {
        const stamp = new Date().toISOString().replace(/[:.]/g, '-');
        const rotatedPath = path.join(logsDir, `hub-${stamp}.log`);
        try {
          renameSync(logFilePath, rotatedPath);
        } catch {
          // Ignore rotation failure on busy handle.
        }
      }
    }
  } catch {
    // Ignore early mkdir errors; write() retries defensively.
  }

  const write = (level: LogLevel, scope: string, message: string): void => {
    const clean = message.replace(/\r?\n/g, ' | ');
    const line = `${new Date().toISOString()} [${level}] [${scope}] ${clean}\n`;
    try {
      mkdirSync(logsDir, { recursive: true });
      appendFileSync(logFilePath, line, 'utf8');
    } catch {
      // Never crash the app on log I/O failure.
    }

    if (mirrorConsole) {
      if (level === 'ERROR') {
        console.error(line.trimEnd());
      } else if (level === 'WARN') {
        console.warn(line.trimEnd());
      } else {
        console.log(line.trimEnd());
      }
    }
  };

  return {
    logFilePath,
    logsDir,
    info: (scope, message) => write('INFO', scope, message),
    warn: (scope, message) => write('WARN', scope, message),
    error: (scope, message) => write('ERROR', scope, message),
    debug: (scope, message) => write('DEBUG', scope, message),
  };
}
