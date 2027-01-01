import { createHash } from 'node:crypto';
import {
  createReadStream,
  mkdirSync,
  readFileSync,
  realpathSync,
  writeFileSync,
} from 'node:fs';
import path from 'node:path';
import { deflateRawSync, inflateRawSync } from 'node:zlib';

const EOCD_SIG = 0x06054b50;
const CD_SIG = 0x02014b50;
const LFH_SIG = 0x04034b50;

export const MAX_ZIP_ENTRIES = 4096;
export const MAX_ZIP_ENTRY_BYTES = 512 * 1024 * 1024;
export const MAX_ZIP_TOTAL_BYTES = 1024 * 1024 * 1024;

// Precomputed standard IEEE 802.3 CRC32 lookup table.
const CRC32_TABLE = (() => {
  const table = new Uint32Array(256);
  for (let i = 0; i < 256; i++) {
    let c = i;
    for (let k = 0; k < 8; k++) {
      c = (c & 1) !== 0 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    }
    table[i] = c >>> 0;
  }
  return table;
})();

export function computeCrc32(data: Uint8Array): number {
  let crc = 0xffffffff;
  for (let i = 0; i < data.length; i++) {
    crc = CRC32_TABLE[(crc ^ data[i]!) & 0xff]! ^ (crc >>> 8);
  }
  return (crc ^ 0xffffffff) >>> 0;
}

export function computeBufferSha256Hex(data: Uint8Array): string {
  return createHash('sha256').update(data).digest('hex');
}

export async function computeFileSha256Hex(filePath: string): Promise<string> {
  return new Promise<string>((resolve, reject) => {
    const hash = createHash('sha256');
    const stream = createReadStream(filePath);
    stream.on('data', (chunk) => hash.update(chunk));
    stream.on('error', reject);
    stream.on('end', () => resolve(hash.digest('hex')));
  });
}

/**
 * Validates a ZIP entry path against Zip-Slip traversal, absolute paths,
 * drive prefixes, backslashes, and null bytes.
 */
export function validateZipEntryRelativePath(rawEntryName: string): string {
  if (!rawEntryName || rawEntryName.includes('\0')) {
    throw new Error(`Unsafe ZIP entry name: "${rawEntryName}"`);
  }
  const normalized = rawEntryName.replace(/\\/g, '/');
  if (normalized.startsWith('/') || /^[a-zA-Z]:/.test(normalized)) {
    throw new Error(`Zip-Slip blocked (absolute path): "${rawEntryName}"`);
  }
  const isDir = normalized.endsWith('/');
  const trimmed = isDir ? normalized.slice(0, -1) : normalized;
  const segments = trimmed.split('/').filter((s) => s.length > 0);
  if (segments.length === 0 && !isDir) {
    throw new Error(`Empty ZIP entry path: "${rawEntryName}"`);
  }
  for (const seg of segments) {
    if (seg === '.' || seg === '..' || /^[a-zA-Z]:/.test(seg)) {
      throw new Error(`Zip-Slip blocked (path traversal): "${rawEntryName}"`);
    }
  }
  return segments.join('/');
}

export interface ExtractZipOptions {
  readonly maxEntries?: number;
  readonly maxEntryBytes?: number;
  readonly maxTotalBytes?: number;
}

export interface ExtractZipSummary {
  readonly filesExtracted: number;
  readonly totalBytes: number;
}

function findEocdOffset(buf: Buffer): number {
  const minOffset = Math.max(0, buf.length - 65557);
  for (let offset = buf.length - 22; offset >= minOffset; offset--) {
    if (buf.readUInt32LE(offset) === EOCD_SIG) {
      const commentLen = buf.readUInt16LE(offset + 20);
      if (offset + 22 + commentLen === buf.length) {
        return offset;
      }
    }
  }
  return -1;
}

/**
 * Pure-Node, zero-dependency, Zip-Slip-safe ZIP archive extractor.
 * Supports Store (method 0) and Deflate (method 8), verifies CRC32 and uncompressed bounds,
 * rejects symlinks and directory traversal entries before writing any file.
 */
export function extractZipSafely(
  zipFilePath: string,
  targetDir: string,
  options: ExtractZipOptions = {},
): ExtractZipSummary {
  const buf = readFileSync(zipFilePath);
  return extractZipBufferSafely(buf, targetDir, options);
}

export function extractZipBufferSafely(
  buf: Buffer,
  targetDir: string,
  options: ExtractZipOptions = {},
): ExtractZipSummary {
  const maxEntries = options.maxEntries ?? MAX_ZIP_ENTRIES;
  const maxEntryBytes = options.maxEntryBytes ?? MAX_ZIP_ENTRY_BYTES;
  const maxTotalBytes = options.maxTotalBytes ?? MAX_ZIP_TOTAL_BYTES;

  if (buf.length < 22) {
    throw new Error('Invalid ZIP archive: file too small.');
  }

  const eocdOffset = findEocdOffset(buf);
  if (eocdOffset === -1) {
    throw new Error('Invalid ZIP archive: End of Central Directory not found.');
  }

  const entryCount = buf.readUInt16LE(eocdOffset + 10);
  const cdSize = buf.readUInt32LE(eocdOffset + 12);
  const cdOffset = buf.readUInt32LE(eocdOffset + 16);

  if (entryCount > maxEntries) {
    throw new Error(`ZIP archive exceeds maximum entry count (${entryCount} > ${maxEntries}).`);
  }
  if (cdOffset + cdSize > buf.length) {
    throw new Error('Invalid ZIP archive: Central Directory out of bounds.');
  }

  mkdirSync(targetDir, { recursive: true });
  const resolvedRoot = realpathSync(path.resolve(targetDir));

  let cursor = cdOffset;
  let filesExtracted = 0;
  let totalBytes = 0;

  for (let i = 0; i < entryCount; i++) {
    if (cursor + 46 > buf.length || buf.readUInt32LE(cursor) !== CD_SIG) {
      throw new Error(`Invalid ZIP Central Directory header at entry ${i}.`);
    }

    const flags = buf.readUInt16LE(cursor + 8);
    const method = buf.readUInt16LE(cursor + 10);
    const expectedCrc = buf.readUInt32LE(cursor + 16);
    const compressedSize = buf.readUInt32LE(cursor + 20);
    const uncompressedSize = buf.readUInt32LE(cursor + 24);
    const nameLen = buf.readUInt16LE(cursor + 28);
    const extraLen = buf.readUInt16LE(cursor + 30);
    const commentLen = buf.readUInt16LE(cursor + 32);
    const externalAttr = buf.readUInt32LE(cursor + 38);
    const lfhOffset = buf.readUInt32LE(cursor + 42);

    if (cursor + 46 + nameLen + extraLen + commentLen > buf.length) {
      throw new Error(`Truncated ZIP Central Directory entry ${i}.`);
    }

    // Reject encrypted entries.
    if ((flags & 0x01) !== 0) {
      throw new Error('Encrypted ZIP entries are not supported.');
    }

    // Reject Unix symlinks (S_IFLNK = 0o120000).
    const unixMode = (externalAttr >>> 16) & 0o170000;
    if (unixMode === 0o120000) {
      throw new Error('ZIP symlink entries are forbidden.');
    }

    const rawName = buf.toString('utf8', cursor + 46, cursor + 46 + nameLen);
    cursor += 46 + nameLen + extraLen + commentLen;

    const isDirEntry = rawName.endsWith('/') || rawName.endsWith('\\');
    const safeRel = validateZipEntryRelativePath(rawName);
    if (!safeRel) {
      continue;
    }

    const destPath = path.resolve(resolvedRoot, ...safeRel.split('/'));
    const relCheck = path.relative(resolvedRoot, destPath);
    if (
      !relCheck ||
      relCheck === '..' ||
      relCheck.startsWith(`..${path.sep}`) ||
      path.isAbsolute(relCheck)
    ) {
      throw new Error(`Zip-Slip blocked (resolved escape): "${rawName}"`);
    }

    if (isDirEntry) {
      mkdirSync(destPath, { recursive: true });
      continue;
    }

    if (uncompressedSize > maxEntryBytes) {
      throw new Error(`ZIP entry "${safeRel}" exceeds single-file size limit.`);
    }
    totalBytes += uncompressedSize;
    if (totalBytes > maxTotalBytes) {
      throw new Error('ZIP archive exceeds total uncompressed size limit.');
    }

    if (lfhOffset + 30 > buf.length || buf.readUInt32LE(lfhOffset) !== LFH_SIG) {
      throw new Error(`Invalid ZIP Local File Header for "${safeRel}".`);
    }
    const lfhNameLen = buf.readUInt16LE(lfhOffset + 26);
    const lfhExtraLen = buf.readUInt16LE(lfhOffset + 28);
    const dataStart = lfhOffset + 30 + lfhNameLen + lfhExtraLen;
    const dataEnd = dataStart + compressedSize;
    if (dataEnd > buf.length) {
      throw new Error(`Truncated ZIP payload for "${safeRel}".`);
    }

    const compressedSlice = buf.subarray(dataStart, dataEnd);
    let content: Buffer;
    if (method === 0) {
      content = Buffer.from(compressedSlice);
    } else if (method === 8) {
      content = inflateRawSync(compressedSlice, { maxOutputLength: maxEntryBytes });
    } else {
      throw new Error(`Unsupported ZIP compression method ${method} for "${safeRel}".`);
    }

    if (content.length !== uncompressedSize) {
      throw new Error(`ZIP uncompressed size mismatch for "${safeRel}".`);
    }
    const actualCrc = computeCrc32(content);
    if (actualCrc !== expectedCrc) {
      throw new Error(`ZIP CRC32 mismatch for "${safeRel}".`);
    }

    mkdirSync(path.dirname(destPath), { recursive: true });
    const realParent = realpathSync(path.dirname(destPath));
    const parentRel = path.relative(resolvedRoot, realParent);
    if (
      parentRel === '..' ||
      parentRel.startsWith(`..${path.sep}`) ||
      path.isAbsolute(parentRel)
    ) {
      throw new Error(`Zip-Slip blocked (parent escape): "${rawName}"`);
    }

    writeFileSync(destPath, content);
    filesExtracted += 1;
  }

  return { filesExtracted, totalBytes };
}

/**
 * Minimal pure-Node ZIP builder (Deflate/Store) useful for packaging and deterministic unit tests.
 */
export function createZipBuffer(
  entries: readonly { readonly name: string; readonly data: Uint8Array | string; readonly compress?: boolean }[],
): Buffer {
  const localParts: Buffer[] = [];
  const cdParts: Buffer[] = [];
  let offset = 0;

  for (const entry of entries) {
    const nameBuf = Buffer.from(entry.name, 'utf8');
    const rawData =
      typeof entry.data === 'string' ? Buffer.from(entry.data, 'utf8') : Buffer.from(entry.data);
    const crc = computeCrc32(rawData);
    const useDeflate = entry.compress !== false && rawData.length > 0;
    const payload = useDeflate ? deflateRawSync(rawData) : rawData;
    const method = useDeflate ? 8 : 0;

    const lfh = Buffer.alloc(30);
    lfh.writeUInt32LE(LFH_SIG, 0);
    lfh.writeUInt16LE(20, 4); // version needed
    lfh.writeUInt16LE(0x0800, 6); // UTF-8 flag
    lfh.writeUInt16LE(method, 8);
    lfh.writeUInt16LE(0, 10);
    lfh.writeUInt16LE(0, 12);
    lfh.writeUInt32LE(crc, 14);
    lfh.writeUInt32LE(payload.length, 18);
    lfh.writeUInt32LE(rawData.length, 22);
    lfh.writeUInt16LE(nameBuf.length, 26);
    lfh.writeUInt16LE(0, 28);

    localParts.push(lfh, nameBuf, payload);

    const cdh = Buffer.alloc(46);
    cdh.writeUInt32LE(CD_SIG, 0);
    cdh.writeUInt16LE(20, 4);
    cdh.writeUInt16LE(20, 6);
    cdh.writeUInt16LE(0x0800, 8);
    cdh.writeUInt16LE(method, 10);
    cdh.writeUInt16LE(0, 12);
    cdh.writeUInt16LE(0, 14);
    cdh.writeUInt32LE(crc, 16);
    cdh.writeUInt32LE(payload.length, 20);
    cdh.writeUInt32LE(rawData.length, 24);
    cdh.writeUInt16LE(nameBuf.length, 28);
    cdh.writeUInt16LE(0, 30);
    cdh.writeUInt16LE(0, 32);
    cdh.writeUInt16LE(0, 34);
    cdh.writeUInt16LE(0, 36);
    cdh.writeUInt32LE(0, 38);
    cdh.writeUInt32LE(offset, 42);

    cdParts.push(cdh, nameBuf);
    offset += lfh.length + nameBuf.length + payload.length;
  }

  const cdBuf = Buffer.concat(cdParts);
  const eocd = Buffer.alloc(22);
  eocd.writeUInt32LE(EOCD_SIG, 0);
  eocd.writeUInt16LE(0, 4);
  eocd.writeUInt16LE(0, 6);
  eocd.writeUInt16LE(entries.length, 8);
  eocd.writeUInt16LE(entries.length, 10);
  eocd.writeUInt32LE(cdBuf.length, 12);
  eocd.writeUInt32LE(offset, 16);
  eocd.writeUInt16LE(0, 20);

  return Buffer.concat([...localParts, cdBuf, eocd]);
}
