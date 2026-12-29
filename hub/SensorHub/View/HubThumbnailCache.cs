using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using BringEngine.Assets;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using BringEngine.Core.Threading;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Simulation.World;
using SensorHub.Core;
using StbImageSharp;

namespace SensorHub.View;

/// <summary>
/// Read-only snapshot of a cached game card thumbnail texture for UI rendering.
/// </summary>
public readonly struct HubThumbnailInfo
{
    public readonly TextureHandle Texture;
    public readonly int Width;
    public readonly int Height;

    public HubThumbnailInfo(TextureHandle texture, int width, int height)
    {
        Texture = texture;
        Width = width;
        Height = height;
    }

    public bool IsValid => Texture.IsValid && Width > 0 && Height > 0;

    public static HubThumbnailInfo Invalid => new(TextureHandle.Invalid, 0, 0);
}

/// <summary>
/// Main-Thread GPU-safe thumbnail cache backed by a reserved <see cref="BundleId"/> (<c>0xFFFE</c>)
/// and a dedicated native <see cref="LinearArena"/> so thumbnail loads/reloads never collide with
/// <see cref="HubAssets.HubPermanentBundleId"/> (<c>0xFFFF</c>) or active game plugin bundles.
/// </summary>
public sealed unsafe class HubThumbnailCache
{
    public static readonly BundleId HubThumbnailBundleId = BundleId.Create(0xFFFEu, 4000u);
    public const nuint DefaultArenaBytes = 32 * 1024 * 1024;
    private const long MaxThumbnailFileBytes = 16 * 1024 * 1024;
    public const int MaxCachedWidth = 640;
    public const int MaxCachedHeight = 360;

    private static readonly float[] s_srgbToLinear = BuildSrgbToLinearTable();

    private readonly struct CachedThumbnailEntry
    {
        public readonly string SourcePath;
        public readonly string? InstallDirOverride;
        public readonly long FileLength;
        public readonly long LastWriteUtcTicks;
        public readonly TextureHandle Texture;
        public readonly int Width;
        public readonly int Height;

        public CachedThumbnailEntry(
            string sourcePath,
            string? installDirOverride,
            long fileLength,
            long lastWriteUtcTicks,
            TextureHandle texture,
            int width,
            int height)
        {
            SourcePath = sourcePath;
            InstallDirOverride = installDirOverride;
            FileLength = fileLength;
            LastWriteUtcTicks = lastWriteUtcTicks;
            Texture = texture;
            Width = width;
            Height = height;
        }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, CachedThumbnailEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private LinearArena _arena;
    private int _invalidatedFlag;
    private bool _disposed;

    public HubThumbnailCache(nuint arenaBytes = DefaultArenaBytes)
    {
        nuint safeBytes = arenaBytes < 64 * 1024 ? 64 * 1024 : arenaBytes;
        _arena = LinearArena.Create(safeBytes, StringId.Hash("HubThumbnails").Value);
    }

    public bool IsInvalidated => Volatile.Read(ref _invalidatedFlag) != 0;

    public nuint ArenaUsedBytes => _arena.Offset;

    public nuint ArenaCapacityBytes => _arena.Capacity;

    public int CachedEntryCount
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Marks the thumbnail cache dirty so the next Main-Thread synchronization cleanly unloads
    /// <see cref="HubThumbnailBundleId"/>, flushes deferred GPU releases, resets the thumbnail arena,
    /// and reloads fresh PNGs from disk.
    /// </summary>
    public void Invalidate()
    {
        Volatile.Write(ref _invalidatedFlag, 1);
    }

    /// <summary>
    /// Thread-safe read-only lookup for Logic-Thread UI rendering (zero disk I/O, zero GPU/AssetRegistry mutation).
    /// </summary>
    public bool TryGetCached(string gameId, out HubThumbnailInfo info)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            info = HubThumbnailInfo.Invalid;
            return false;
        }

        lock (_sync)
        {
            if (_disposed || !_entries.TryGetValue(gameId, out CachedThumbnailEntry entry) || !entry.Texture.IsValid)
            {
                info = HubThumbnailInfo.Invalid;
                return false;
            }

            info = new HubThumbnailInfo(entry.Texture, entry.Width, entry.Height);
            return true;
        }
    }

    /// <summary>
    /// Resolves a game's thumbnail PNG file path in strict priority order:
    /// 1) <c>&lt;dataDir&gt;\thumbnails\&lt;slug&gt;.png</c> (downloaded from GitHub Pages catalog during Refresh),
    /// 2) <c>&lt;gameInstallDir&gt;\thumbnail.png</c> (dev/local fallback),
    /// 3) <c>&lt;gameInstallDir&gt;\raw_assets\meta\thumbnail.png</c>.
    /// </summary>
    public static string? ResolveThumbnailPath(string dataDir, string gameId, string? gameInstallDir = null)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return null;
        }

        // 1. Downloaded catalog thumbnail under <dataDir>\thumbnails\<slug>.png
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            string catalogThumb = HubStateStorage.GetThumbnailPath(dataDir, gameId);
            if (File.Exists(catalogThumb))
            {
                return catalogThumb;
            }
        }

        string? installDir = !string.IsNullOrWhiteSpace(gameInstallDir)
            ? gameInstallDir
            : (!string.IsNullOrWhiteSpace(dataDir) ? HubStateStorage.GetGameDir(dataDir, gameId) : null);

        if (!string.IsNullOrWhiteSpace(installDir))
        {
            // 2. Installed or repo-local <gameInstallDir>\thumbnail.png
            string directThumb = Path.Combine(installDir, "thumbnail.png");
            if (File.Exists(directThumb))
            {
                return directThumb;
            }

            // 3. Raw asset metadata fallback <gameInstallDir>\raw_assets\meta\thumbnail.png
            string rawMetaThumb = Path.Combine(installDir, "raw_assets", "meta", "thumbnail.png");
            if (File.Exists(rawMetaThumb))
            {
                return rawMetaThumb;
            }
        }

        return null;
    }

    /// <summary>
    /// Main-Thread synchronization for all games in the Hub catalog.
    /// Detects newly added, updated (file length or LastWriteTimeUtc changed), or removed thumbnails and
    /// cleanly unloads <see cref="HubThumbnailBundleId"/>, flushes deferred GPU releases at the Main-Thread
    /// quiescent barrier, resets the arena, and uploads fresh textures to GPU VRAM.
    /// </summary>
    public void SyncOnMainThread(
        string dataDir,
        IReadOnlyList<InstalledGameRecord> games,
        ref AssetRegistry assets,
        GpuContext* gpu = null,
        EnginePipelineState* pipeline = null,
        EngineWorld* world = null,
        LogState* log = null)
    {
        if (_disposed)
        {
            return;
        }

        int count = games?.Count ?? 0;
        bool needsFullRebuild = Volatile.Read(ref _invalidatedFlag) != 0;

        var resolvedPaths = new string?[count];
        var fileLengths = new long[count];
        var fileMtimes = new long[count];
        var gameIdSet = new HashSet<string>(count, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < count; i++)
        {
            string id = games![i].Id;
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            gameIdSet.Add(id);
            string? path = ResolveThumbnailPath(dataDir, id);
            resolvedPaths[i] = path;
            ProbeFileMetadata(path, out fileLengths[i], out fileMtimes[i]);
        }

        List<int>? pendingIndices = null;

        if (!needsFullRebuild)
        {
            lock (_sync)
            {
                foreach (KeyValuePair<string, CachedThumbnailEntry> kv in _entries)
                {
                    if (!gameIdSet.Contains(kv.Key))
                    {
                        if (kv.Value.Texture.IsValid)
                        {
                            needsFullRebuild = true;
                            break;
                        }
                    }
                }

                if (!needsFullRebuild)
                {
                    for (int i = 0; i < count; i++)
                    {
                        string id = games![i].Id;
                        if (string.IsNullOrWhiteSpace(id))
                        {
                            continue;
                        }

                        string targetPath = resolvedPaths[i] ?? string.Empty;
                        if (!_entries.TryGetValue(id, out CachedThumbnailEntry existing))
                        {
                            pendingIndices ??= new List<int>(4);
                            pendingIndices.Add(i);
                            continue;
                        }

                        bool changed =
                            !string.Equals(existing.SourcePath, targetPath, StringComparison.OrdinalIgnoreCase) ||
                            existing.FileLength != fileLengths[i] ||
                            existing.LastWriteUtcTicks != fileMtimes[i];

                        if (changed)
                        {
                            if (existing.Texture.IsValid)
                            {
                                // Existing GPU/arena texture changed or vanished -> clean full bundle unload & arena reset
                                needsFullRebuild = true;
                                break;
                            }

                            pendingIndices ??= new List<int>(4);
                            pendingIndices.Add(i);
                        }
                    }
                }
            }
        }

        if (needsFullRebuild)
        {
            UnloadAndResetBundleOnMainThread(ref assets, gpu, pipeline);
            Volatile.Write(ref _invalidatedFlag, 0);

            bool uploadedAny = false;
            for (int i = 0; i < count; i++)
            {
                string id = games![i].Id;
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                CachedThumbnailEntry loaded = LoadEntryCore(
                    id,
                    resolvedPaths[i],
                    installDirOverride: null,
                    fileLengths[i],
                    fileMtimes[i],
                    ref assets,
                    log);

                lock (_sync)
                {
                    _entries[id] = loaded;
                }

                if (loaded.Texture.IsValid)
                {
                    uploadedAny = true;
                }
            }

            if (uploadedAny && gpu != null && gpu->Initialized != 0 && world != null)
            {
                BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);
            }

            return;
        }

        if (pendingIndices == null || pendingIndices.Count == 0)
        {
            return;
        }

        bool loadedNewTexture = false;
        for (int p = 0; p < pendingIndices.Count; p++)
        {
            int idx = pendingIndices[p];
            string id = games![idx].Id;
            CachedThumbnailEntry loaded = LoadEntryCore(
                id,
                resolvedPaths[idx],
                installDirOverride: null,
                fileLengths[idx],
                fileMtimes[idx],
                ref assets,
                log);

            lock (_sync)
            {
                _entries[id] = loaded;
            }

            if (loaded.Texture.IsValid)
            {
                loadedNewTexture = true;
            }
        }

        if (loadedNewTexture && gpu != null && gpu->Initialized != 0 && world != null)
        {
            BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);
        }
    }

    /// <summary>
    /// Main-Thread single-slug loader (also used directly by unit tests).
    /// Returns <see cref="TextureHandle.Invalid"/> cleanly when the thumbnail is missing or corrupt.
    /// </summary>
    public TextureHandle GetOrLoad(
        string dataDir,
        string gameId,
        ref AssetRegistry assets,
        string? gameInstallDir = null,
        GpuContext* gpu = null,
        EnginePipelineState* pipeline = null,
        EngineWorld* world = null,
        LogState* log = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(gameId))
        {
            return TextureHandle.Invalid;
        }

        string? resolvedPath = ResolveThumbnailPath(dataDir, gameId, gameInstallDir);
        ProbeFileMetadata(resolvedPath, out long fileLen, out long mtimeTicks);
        string normalizedPath = resolvedPath ?? string.Empty;

        bool wasInvalidated = Volatile.Read(ref _invalidatedFlag) != 0;
        if (wasInvalidated)
        {
            UnloadAndResetBundleOnMainThread(ref assets, gpu, pipeline);
            Volatile.Write(ref _invalidatedFlag, 0);
        }
        else
        {
            CachedThumbnailEntry existing;
            bool hasExisting;
            lock (_sync)
            {
                hasExisting = _entries.TryGetValue(gameId, out existing);
            }

            if (hasExisting)
            {
                bool unchanged =
                    string.Equals(existing.SourcePath, normalizedPath, StringComparison.OrdinalIgnoreCase) &&
                    existing.FileLength == fileLen &&
                    existing.LastWriteUtcTicks == mtimeTicks;

                if (unchanged)
                {
                    return existing.Texture;
                }

                if (existing.Texture.IsValid)
                {
                    // File changed or vanished for an already-loaded texture -> unload bundle, reset arena, rebuild other live entries
                    var otherSlugs = new List<(string Id, string? InstallDir)>();
                    lock (_sync)
                    {
                        foreach (KeyValuePair<string, CachedThumbnailEntry> kv in _entries)
                        {
                            if (!string.Equals(kv.Key, gameId, StringComparison.OrdinalIgnoreCase))
                            {
                                otherSlugs.Add((kv.Key, kv.Value.InstallDirOverride));
                            }
                        }
                    }

                    UnloadAndResetBundleOnMainThread(ref assets, gpu, pipeline);

                    for (int i = 0; i < otherSlugs.Count; i++)
                    {
                        string? otherPath = ResolveThumbnailPath(dataDir, otherSlugs[i].Id, otherSlugs[i].InstallDir);
                        ProbeFileMetadata(otherPath, out long oLen, out long oMtime);
                        CachedThumbnailEntry otherLoaded = LoadEntryCore(
                            otherSlugs[i].Id,
                            otherPath,
                            otherSlugs[i].InstallDir,
                            oLen,
                            oMtime,
                            ref assets,
                            log);
                        lock (_sync)
                        {
                            _entries[otherSlugs[i].Id] = otherLoaded;
                        }
                    }
                }
            }
        }

        CachedThumbnailEntry entry = LoadEntryCore(
            gameId,
            resolvedPath,
            gameInstallDir,
            fileLen,
            mtimeTicks,
            ref assets,
            log);

        lock (_sync)
        {
            _entries[gameId] = entry;
        }

        if (entry.Texture.IsValid && gpu != null && gpu->Initialized != 0 && world != null)
        {
            BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);
        }

        return entry.Texture;
    }

    /// <summary>
    /// Unloads <see cref="HubThumbnailBundleId"/> from <paramref name="assets"/> and disposes the dedicated native arena.
    /// </summary>
    public void Dispose(ref AssetRegistry assets)
    {
        Dispose(ref assets, gpu: null, pipeline: null);
    }

    /// <summary>
    /// Unloads <see cref="HubThumbnailBundleId"/>, optionally flushes pipeline/GPU deferred releases, and disposes the native arena.
    /// </summary>
    public void Dispose(ref AssetRegistry assets, GpuContext* gpu, EnginePipelineState* pipeline = null)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnloadAndResetBundleOnMainThread(ref assets, gpu, pipeline);
        _arena.Dispose();
    }

    /// <summary>
    /// High-quality linear-light area-box downsample (and bilinear upscale) of RGBA8 pixel buffers.
    /// Used both for `--capture-thumbnail` (1280x720 -&gt; 640x360) and clamping oversized local thumbnails.
    /// </summary>
    public static byte[] ResampleRgba(ReadOnlySpan<byte> srcRgba, int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW <= 0 || srcH <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(srcW), "Source dimensions must be > 0.");
        }

        if (dstW <= 0 || dstH <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dstW), "Destination dimensions must be > 0.");
        }

        long expectedSrcBytes = (long)srcW * srcH * 4L;
        if (srcRgba.Length < expectedSrcBytes)
        {
            throw new ArgumentException($"Source RGBA span ({srcRgba.Length}B) is smaller than {srcW}x{srcH}x4.", nameof(srcRgba));
        }

        int dstBytes = checked(dstW * dstH * 4);
        byte[] dst = new byte[dstBytes];

        if (srcW == dstW && srcH == dstH)
        {
            srcRgba.Slice(0, dstBytes).CopyTo(dst);
            return dst;
        }

        if (dstW <= srcW && dstH <= srcH)
        {
            // Exact area-box integration in linear light (zero moire, sharp neon glows, exact 2x2 average for 1280x720 -> 640x360)
            double scaleX = (double)srcW / dstW;
            double scaleY = (double)srcH / dstH;

            for (int dy = 0; dy < dstH; dy++)
            {
                double y0 = dy * scaleY;
                double y1 = (dy + 1) * scaleY;
                int syMin = Math.Max(0, (int)Math.Floor(y0));
                int syMax = Math.Min(srcH - 1, (int)Math.Ceiling(y1) - 1);
                if (syMax < syMin)
                {
                    syMax = syMin;
                }

                for (int dx = 0; dx < dstW; dx++)
                {
                    double x0 = dx * scaleX;
                    double x1 = (dx + 1) * scaleX;
                    int sxMin = Math.Max(0, (int)Math.Floor(x0));
                    int sxMax = Math.Min(srcW - 1, (int)Math.Ceiling(x1) - 1);
                    if (sxMax < sxMin)
                    {
                        sxMax = sxMin;
                    }

                    double rSum = 0.0;
                    double gSum = 0.0;
                    double bSum = 0.0;
                    double aSum = 0.0;
                    double wSum = 0.0;

                    for (int sy = syMin; sy <= syMax; sy++)
                    {
                        double wy = Math.Min(y1, sy + 1.0) - Math.Max(y0, sy);
                        if (wy <= 0.0)
                        {
                            continue;
                        }

                        int rowOff = sy * srcW * 4;
                        for (int sx = sxMin; sx <= sxMax; sx++)
                        {
                            double wx = Math.Min(x1, sx + 1.0) - Math.Max(x0, sx);
                            if (wx <= 0.0)
                            {
                                continue;
                            }

                            double w = wx * wy;
                            int idx = rowOff + sx * 4;
                            rSum += s_srgbToLinear[srcRgba[idx + 0]] * w;
                            gSum += s_srgbToLinear[srcRgba[idx + 1]] * w;
                            bSum += s_srgbToLinear[srcRgba[idx + 2]] * w;
                            aSum += srcRgba[idx + 3] * w;
                            wSum += w;
                        }
                    }

                    double invW = wSum > 0.0 ? 1.0 / wSum : 1.0;
                    int outIdx = (dy * dstW + dx) * 4;
                    dst[outIdx + 0] = LinearToSrgbByte((float)(rSum * invW));
                    dst[outIdx + 1] = LinearToSrgbByte((float)(gSum * invW));
                    dst[outIdx + 2] = LinearToSrgbByte((float)(bSum * invW));
                    dst[outIdx + 3] = (byte)Math.Clamp((int)Math.Round(aSum * invW), 0, 255);
                }
            }

            return dst;
        }

        // Bilinear fallback when upscaling either axis
        float stepX = (float)srcW / dstW;
        float stepY = (float)srcH / dstH;

        for (int dy = 0; dy < dstH; dy++)
        {
            float srcYf = (dy + 0.5f) * stepY - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(srcYf), 0, srcH - 1);
            int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            float ty = Math.Clamp(srcYf - y0, 0f, 1f);
            float ity = 1f - ty;

            int row0 = y0 * srcW * 4;
            int row1 = y1 * srcW * 4;

            for (int dx = 0; dx < dstW; dx++)
            {
                float srcXf = (dx + 0.5f) * stepX - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(srcXf), 0, srcW - 1);
                int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                float tx = Math.Clamp(srcXf - x0, 0f, 1f);
                float itx = 1f - tx;

                float w00 = itx * ity;
                float w10 = tx * ity;
                float w01 = itx * ty;
                float w11 = tx * ty;

                int i00 = row0 + x0 * 4;
                int i10 = row0 + x1 * 4;
                int i01 = row1 + x0 * 4;
                int i11 = row1 + x1 * 4;

                float r = s_srgbToLinear[srcRgba[i00 + 0]] * w00 + s_srgbToLinear[srcRgba[i10 + 0]] * w10 +
                          s_srgbToLinear[srcRgba[i01 + 0]] * w01 + s_srgbToLinear[srcRgba[i11 + 0]] * w11;
                float g = s_srgbToLinear[srcRgba[i00 + 1]] * w00 + s_srgbToLinear[srcRgba[i10 + 1]] * w10 +
                          s_srgbToLinear[srcRgba[i01 + 1]] * w01 + s_srgbToLinear[srcRgba[i11 + 1]] * w11;
                float b = s_srgbToLinear[srcRgba[i00 + 2]] * w00 + s_srgbToLinear[srcRgba[i10 + 2]] * w10 +
                          s_srgbToLinear[srcRgba[i01 + 2]] * w01 + s_srgbToLinear[srcRgba[i11 + 2]] * w11;
                float a = srcRgba[i00 + 3] * w00 + srcRgba[i10 + 3] * w10 +
                          srcRgba[i01 + 3] * w01 + srcRgba[i11 + 3] * w11;

                int outIdx = (dy * dstW + dx) * 4;
                dst[outIdx + 0] = LinearToSrgbByte(r);
                dst[outIdx + 1] = LinearToSrgbByte(g);
                dst[outIdx + 2] = LinearToSrgbByte(b);
                dst[outIdx + 3] = (byte)Math.Clamp((int)MathF.Round(a), 0, 255);
            }
        }

        return dst;
    }

    private void UnloadAndResetBundleOnMainThread(
        ref AssetRegistry assets,
        GpuContext* gpu,
        EnginePipelineState* pipeline)
    {
        if (pipeline != null && gpu != null && gpu->Initialized != 0)
        {
            EnginePipelineSystem.FlushBeforeSceneTransition(pipeline, ref *gpu);
        }

        AssetSystem.UnloadByBundle(ref assets, HubThumbnailBundleId);

        if (gpu != null && gpu->Initialized != 0)
        {
            GpuSystem.FlushDeferredReleases(ref *gpu);
        }

        if (_arena.IsValid)
        {
            _arena.Reset();
        }

        lock (_sync)
        {
            _entries.Clear();
        }
    }

    private CachedThumbnailEntry LoadEntryCore(
        string gameId,
        string? filePath,
        string? installDirOverride,
        long fileLen,
        long mtimeTicks,
        ref AssetRegistry assets,
        LogState* log)
    {
        if (string.IsNullOrWhiteSpace(filePath) || fileLen <= 0 || fileLen > MaxThumbnailFileBytes)
        {
            return new CachedThumbnailEntry(filePath ?? string.Empty, installDirOverride, fileLen, mtimeTicks, TextureHandle.Invalid, 0, 0);
        }

        try
        {
            byte[] encodedBytes = File.ReadAllBytes(filePath);
            if (encodedBytes.Length == 0)
            {
                return new CachedThumbnailEntry(filePath, installDirOverride, fileLen, mtimeTicks, TextureHandle.Invalid, 0, 0);
            }

            ImageResult? img = ImageResult.FromMemory(encodedBytes, ColorComponents.RedGreenBlueAlpha);
            if (img == null || img.Width <= 0 || img.Height <= 0 || img.Data == null)
            {
                return new CachedThumbnailEntry(filePath, installDirOverride, fileLen, mtimeTicks, TextureHandle.Invalid, 0, 0);
            }

            long expectedLen = (long)img.Width * img.Height * 4L;
            if (expectedLen <= 0 || expectedLen > int.MaxValue || img.Data.Length < expectedLen)
            {
                return new CachedThumbnailEntry(filePath, installDirOverride, fileLen, mtimeTicks, TextureHandle.Invalid, 0, 0);
            }

            byte[] rgba = img.Data;
            int w = img.Width;
            int h = img.Height;

            // Clamp oversized thumbnails down to card resolution (640x360) preserving exact aspect ratio so 36+ games fit in 32 MiB
            if (w > MaxCachedWidth || h > MaxCachedHeight)
            {
                float scale = MathF.Min((float)MaxCachedWidth / w, (float)MaxCachedHeight / h);
                int clampedW = Math.Max(1, (int)MathF.Round(w * scale));
                int clampedH = Math.Max(1, (int)MathF.Round(h * scale));
                rgba = ResampleRgba(rgba, w, h, clampedW, clampedH);
                w = clampedW;
                h = clampedH;
            }

            ulong neededBytes = (ulong)w * (ulong)h * 4UL + 64UL;
            if (!_arena.IsValid || neededBytes > _arena.Remaining)
            {
                if (log != null)
                {
                    LogSystem.Warn(log, $"HubThumbnailCache arena full ({_arena.Offset}/{_arena.Capacity} B); skipping thumbnail for '{gameId}'.");
                }

                return new CachedThumbnailEntry(filePath, installDirOverride, fileLen, mtimeTicks, TextureHandle.Invalid, 0, 0);
            }

            TextureHandle handle = TextureLoader.CreateFromRgba(
                rgba,
                w,
                h,
                ref _arena,
                ref assets,
                HubThumbnailBundleId,
                StringId.Hash($"hub/thumb/{gameId}"),
                srgb: true,
                clampEdge: true);

            return new CachedThumbnailEntry(filePath, installDirOverride, fileLen, mtimeTicks, handle, w, h);
        }
        catch (Exception ex)
        {
            if (log != null)
            {
                LogSystem.Warn(log, $"HubThumbnailCache failed loading '{filePath}' for '{gameId}': {ex.Message}");
            }

            return new CachedThumbnailEntry(filePath, installDirOverride, fileLen, mtimeTicks, TextureHandle.Invalid, 0, 0);
        }
    }

    private static void ProbeFileMetadata(string? path, out long length, out long lastWriteUtcTicks)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            length = -1;
            lastWriteUtcTicks = 0;
            return;
        }

        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
            {
                length = -1;
                lastWriteUtcTicks = 0;
                return;
            }

            length = fi.Length;
            lastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks;
        }
        catch
        {
            length = -1;
            lastWriteUtcTicks = 0;
        }
    }

    private static float[] BuildSrgbToLinearTable()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float s = i / 255f;
            lut[i] = s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }

        return lut;
    }

    private static byte LinearToSrgbByte(float lin)
    {
        float c = Math.Clamp(lin, 0f, 1f);
        float s = c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
    }
}
