import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { CatalogRefreshService, parseCatalogManifest } from '../src/main/catalog.js';
import { createEmptyState, getGameDir } from '../src/main/storage.js';
import {
  computeBufferSha256Hex,
  createZipBuffer,
  extractZipBufferSafely,
  validateZipEntryRelativePath,
} from '../src/main/zip.js';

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

describe('ZIP safety & CatalogRefreshService', () => {
  it('blocks Zip-Slip traversal, absolute paths, and drive letters', () => {
    expect(() => validateZipEntryRelativePath('../evil.txt')).toThrow(/Zip-Slip/);
    expect(() => validateZipEntryRelativePath('a/../../escape.txt')).toThrow(/Zip-Slip/);
    expect(() => validateZipEntryRelativePath('/etc/passwd')).toThrow(/Zip-Slip/);
    expect(() => validateZipEntryRelativePath('C:\\Windows\\evil.dll')).toThrow(/Zip-Slip/);
    expect(() => validateZipEntryRelativePath('ok\0bad.txt')).toThrow(/Unsafe/);
    expect(validateZipEntryRelativePath('dist-web/assets/hero.png')).toBe(
      'dist-web/assets/hero.png',
    );
  });

  it('rejects malicious ZIP archive containing Zip-Slip entry before writing outside targetDir', () => {
    const outDir = makeTempDir('sensorhub-zipslip-');
    const maliciousZip = createZipBuffer([
      { name: 'game.json', data: '{"id":"evil"}' },
      { name: '../escaped.txt', data: 'pwned' },
    ]);

    expect(() => extractZipBufferSafely(maliciousZip, outDir)).toThrow(/Zip-Slip/);
    expect(existsSync(path.resolve(outDir, '..', 'escaped.txt'))).toBe(false);
  });

  it('verifies SHA-256 BEFORE extracting and installs valid game atomically, then skips unchanged on 2nd refresh', async () => {
    const dataDir = makeTempDir('sensorhub-catalog-');

    const goodZip = createZipBuffer([
      {
        name: 'game.json',
        data: JSON.stringify({
          id: 'target-pop',
          title: 'Target Pop',
          version: '0.2.0',
          engine: 'brought',
          entry: 'dist-web/index.html',
          minHubVersion: '0.3.0',
        }),
      },
      {
        name: 'dist-web/index.html',
        data: '<!doctype html><html><body>Target Pop v0.2.0</body></html>',
      },
    ]);
    const goodSha = computeBufferSha256Hex(goodZip);

    const manifestJson = JSON.stringify({
      schemaVersion: 2,
      engine: 'brought',
      generatedAt: '2027-01-01T00:00:00Z',
      games: [
        {
          id: 'target-pop',
          title: 'Target Pop',
          version: '0.2.0',
          engine: 'brought',
          entry: 'dist-web/index.html',
          description: 'Pop targets!',
          sha256: goodSha,
          sizeBytes: goodZip.length,
          downloadUrl: 'https://cdn.example/target-pop.zip',
          minHubVersion: '0.3.0',
        },
      ],
    });

    let zipDownloads = 0;
    const mockFetch = async (url: string): Promise<Response> => {
      if (url.endsWith('manifest-brought.json')) {
        return new Response(manifestJson, { status: 200 });
      }
      if (url.endsWith('target-pop.zip')) {
        zipDownloads += 1;
        return new Response(new Uint8Array(goodZip), {
          status: 200,
          headers: { 'Content-Length': String(goodZip.length) },
        });
      }
      return new Response('Not Found', { status: 404 });
    };

    const service = new CatalogRefreshService(mockFetch);

    // 1st refresh: downloads, verifies SHA-256, extracts, swaps atomically
    const res1 = await service.refresh(
      dataDir,
      'https://cdn.example/manifest-brought.json',
      createEmptyState(),
    );
    expect(res1.succeeded).toBe(true);
    expect(res1.installedCount).toBe(1);
    expect(res1.upToDateCount).toBe(0);
    expect(zipDownloads).toBe(1);
    expect(
      readFileSync(path.join(getGameDir(dataDir, 'target-pop'), 'dist-web', 'index.html'), 'utf8'),
    ).toContain('Target Pop v0.2.0');

    // 2nd refresh with same SHA-256: skips download completely
    const res2 = await service.refresh(
      dataDir,
      'https://cdn.example/manifest-brought.json',
      res1.updatedState,
    );
    expect(res2.succeeded).toBe(true);
    expect(res2.installedCount).toBe(0);
    expect(res2.upToDateCount).toBe(1);
    expect(zipDownloads).toBe(1);
  });

  it('rejects tampered ZIP with SHA-256 mismatch before extraction', async () => {
    const dataDir = makeTempDir('sensorhub-sha-fail-');
    const tamperedZip = createZipBuffer([
      { name: '../would-have-slipped.txt', data: 'bad' },
    ]);

    const manifestJson = JSON.stringify({
      schemaVersion: 2,
      games: [
        {
          id: 'target-pop',
          title: 'Target Pop',
          version: '0.2.0',
          sha256: 'f'.repeat(64),
          sizeBytes: tamperedZip.length,
          downloadUrl: 'https://cdn.example/tampered.zip',
        },
      ],
    });

    const mockFetch = async (url: string): Promise<Response> => {
      if (url.endsWith('manifest.json')) {
        return new Response(manifestJson, { status: 200 });
      }
      return new Response(new Uint8Array(tamperedZip), { status: 200 });
    };

    const service = new CatalogRefreshService(mockFetch);
    const res = await service.refresh(
      dataDir,
      'https://cdn.example/manifest.json',
      createEmptyState(),
    );

    expect(res.succeeded).toBe(false);
    expect(res.failedCount).toBe(1);
    expect(res.errorMessage).toContain('SHA-256 mismatch');
    expect(existsSync(getGameDir(dataDir, 'target-pop'))).toBe(false);
  });

  it('rejects malformed catalog manifests cleanly', () => {
    const bad = parseCatalogManifest('{"schemaVersion":2,"games":[{"id":"BAD ID!"}]}');
    expect(bad.ok).toBe(false);
  });
});
