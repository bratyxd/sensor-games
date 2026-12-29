using System;
using System.Collections.Generic;
using System.IO;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Memory;
using SensorHub.Core;
using SensorHub.View;
using StbImageWriteSharp;
using Xunit;

namespace SensorHub.Tests;

[Collection("NativeMemory")]
public sealed class HubThumbnailCacheTests : IDisposable
{
    private readonly string _tempRoot;

    public HubThumbnailCacheTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SensorHubTests_ThumbCache_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public unsafe void LoadsRealPng_ReturnsValidTextureHandle_AndDisposesWithZeroNativeLeaks()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "load_valid");
        string thumbPath = HubStateStorage.GetThumbnailPath(dataDir, "target-pop");
        WriteSolidPng(thumbPath, 64, 36, r: 24, g: 180, b: 255, a: 255);

        var testArena = LinearArena.Create(2 * 1024 * 1024, StringId.Hash("ThumbTestAssets").Value);
        AssetRegistry assets = AssetRegistry.Create(ref testArena);
        var cache = new HubThumbnailCache(arenaBytes: 4 * 1024 * 1024);

        try
        {
            TextureHandle handle = cache.GetOrLoad(dataDir, "target-pop", ref assets);
            Assert.True(handle.IsValid);
            Assert.True(cache.TryGetCached("target-pop", out HubThumbnailInfo info));
            Assert.True(info.IsValid);
            Assert.Equal(handle, info.Texture);
            Assert.Equal(64, info.Width);
            Assert.Equal(36, info.Height);

            TextureAssetData* tex = AssetSystem.TryGetTexture(in assets, handle);
            Assert.True(tex != null);
            Assert.Equal(HubThumbnailCache.HubThumbnailBundleId, tex->OwnerBundle);
            Assert.Equal(64, tex->Width);
            Assert.Equal(36, tex->Height);
            Assert.Equal((byte)1, tex->Srgb);
            Assert.Equal((byte)1, tex->ClampEdge);
            Assert.Equal((byte)24, tex->Pixels[0]);
            Assert.Equal((byte)180, tex->Pixels[1]);
            Assert.Equal((byte)255, tex->Pixels[2]);
            Assert.Equal((byte)255, tex->Pixels[3]);
            Assert.Equal(1, assets.LiveTextureCount);
        }
        finally
        {
            cache.Dispose(ref assets);
            testArena.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public void ResolveThumbnailPath_FollowsStrictPriorityOrder()
    {
        string dataDir = Path.Combine(_tempRoot, "priority");
        string gameId = "alpha-wall";
        string gameDir = HubStateStorage.GetGameDir(dataDir, gameId);

        string p3 = Path.Combine(gameDir, "raw_assets", "meta", "thumbnail.png");
        string p2 = Path.Combine(gameDir, "thumbnail.png");
        string p1 = HubStateStorage.GetThumbnailPath(dataDir, gameId);

        Assert.Null(HubThumbnailCache.ResolveThumbnailPath(dataDir, gameId));

        WriteSolidPng(p3, 16, 9, 10, 20, 30, 255);
        Assert.Equal(p3, HubThumbnailCache.ResolveThumbnailPath(dataDir, gameId));

        WriteSolidPng(p2, 16, 9, 40, 50, 60, 255);
        Assert.Equal(p2, HubThumbnailCache.ResolveThumbnailPath(dataDir, gameId));

        WriteSolidPng(p1, 16, 9, 70, 80, 90, 255);
        Assert.Equal(p1, HubThumbnailCache.ResolveThumbnailPath(dataDir, gameId));
    }

    [Fact]
    public unsafe void InvalidateAndReload_ReplacesTextureCleanly_ResetsArena_AndLeaksZeroNativeBytes()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "reload_zero_leaks");
        string thumbPath = HubStateStorage.GetThumbnailPath(dataDir, "target-pop");
        WriteSolidPng(thumbPath, 32, 18, r: 220, g: 40, b: 60, a: 255);

        var games = new List<InstalledGameRecord>
        {
            new InstalledGameRecord { Id = "target-pop", Name = "Target Pop", Version = "0.1.0" },
        };

        var testArena = LinearArena.Create(2 * 1024 * 1024, StringId.Hash("ThumbReloadTest").Value);
        AssetRegistry assets = AssetRegistry.Create(ref testArena);
        var cache = new HubThumbnailCache(arenaBytes: 2 * 1024 * 1024);

        try
        {
            cache.SyncOnMainThread(dataDir, games, ref assets);
            Assert.True(cache.TryGetCached("target-pop", out HubThumbnailInfo v1));
            Assert.Equal(32, v1.Width);
            Assert.Equal(18, v1.Height);
            Assert.Equal(1, assets.LiveTextureCount);

            // Repeated invalidation + reload cycles must reset arena & reuse slots with zero growth or leaks
            for (int cycle = 0; cycle < 5; cycle++)
            {
                byte gCol = (byte)(100 + cycle * 25);
                WriteSolidPng(thumbPath, 64, 36, r: 16, g: gCol, b: 240, a: 255);
                File.SetLastWriteTimeUtc(thumbPath, DateTime.UtcNow.AddSeconds(cycle + 2));

                if (cycle % 2 == 0)
                {
                    cache.Invalidate();
                }

                cache.SyncOnMainThread(dataDir, games, ref assets);

                Assert.True(cache.TryGetCached("target-pop", out HubThumbnailInfo refreshed));
                Assert.Equal(64, refreshed.Width);
                Assert.Equal(36, refreshed.Height);
                Assert.Equal(1, assets.LiveTextureCount);
                Assert.True(cache.ArenaUsedBytes <= 64u * 36u * 4u + 128u);

                TextureAssetData* tex = AssetSystem.TryGetTexture(in assets, refreshed.Texture);
                Assert.True(tex != null);
                Assert.Equal((byte)16, tex->Pixels[0]);
                Assert.Equal(gCol, tex->Pixels[1]);
                Assert.Equal((byte)240, tex->Pixels[2]);
            }
        }
        finally
        {
            cache.Dispose(ref assets);
            testArena.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public unsafe void MissingAndCorruptPng_HandledGracefullyWithoutCrashOrLeak()
    {
        NativeMemoryTracker.ResetStatsForTest();

        string dataDir = Path.Combine(_tempRoot, "corrupt_and_missing");
        string corruptPath = HubStateStorage.GetThumbnailPath(dataDir, "corrupt-game");
        string emptyPath = HubStateStorage.GetThumbnailPath(dataDir, "empty-game");
        string validPath = HubStateStorage.GetThumbnailPath(dataDir, "healthy-game");

        Directory.CreateDirectory(Path.GetDirectoryName(corruptPath)!);
        File.WriteAllBytes(corruptPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x11 });
        File.WriteAllBytes(emptyPath, Array.Empty<byte>());
        WriteSolidPng(validPath, 48, 27, r: 90, g: 220, b: 140, a: 255);

        var games = new List<InstalledGameRecord>
        {
            new InstalledGameRecord { Id = "missing-game", Name = "Missing" },
            new InstalledGameRecord { Id = "corrupt-game", Name = "Corrupt" },
            new InstalledGameRecord { Id = "empty-game", Name = "Empty" },
            new InstalledGameRecord { Id = "healthy-game", Name = "Healthy" },
        };

        var testArena = LinearArena.Create(2 * 1024 * 1024, StringId.Hash("ThumbCorruptTest").Value);
        AssetRegistry assets = AssetRegistry.Create(ref testArena);
        var cache = new HubThumbnailCache(arenaBytes: 2 * 1024 * 1024);

        try
        {
            cache.SyncOnMainThread(dataDir, games, ref assets);

            Assert.False(cache.TryGetCached("missing-game", out _));
            Assert.False(cache.TryGetCached("corrupt-game", out _));
            Assert.False(cache.TryGetCached("empty-game", out _));

            Assert.True(cache.TryGetCached("healthy-game", out HubThumbnailInfo ok));
            Assert.True(ok.IsValid);
            Assert.Equal(48, ok.Width);
            Assert.Equal(27, ok.Height);
            Assert.Equal(1, assets.LiveTextureCount);

            // Direct single-slug GetOrLoad on corrupt/missing also returns TextureHandle.Invalid safely
            Assert.False(cache.GetOrLoad(dataDir, "corrupt-game", ref assets).IsValid);
            Assert.False(cache.GetOrLoad(dataDir, "does-not-exist", ref assets).IsValid);
        }
        finally
        {
            cache.Dispose(ref assets);
            testArena.Dispose();
        }

        Assert.Equal(0UL, (ulong)NativeMemoryTracker.LiveBytes);
        Assert.Equal(0, NativeMemoryTracker.LiveBlocks);
    }

    [Fact]
    public void ResampleRgba_Downsamples1280x720To640x360Cleanly()
    {
        const int srcW = 1280;
        const int srcH = 720;
        const int dstW = 640;
        const int dstH = 360;

        byte[] src = new byte[srcW * srcH * 4];
        for (int y = 0; y < srcH; y++)
        {
            for (int x = 0; x < srcW; x++)
            {
                int idx = (y * srcW + x) * 4;
                bool right = x >= srcW / 2;
                bool bottom = y >= srcH / 2;
                if (!right && !bottom) { src[idx] = 240; src[idx + 1] = 30; src[idx + 2] = 40; }       // Red
                else if (right && !bottom) { src[idx] = 20; src[idx + 1] = 230; src[idx + 2] = 90; }  // Green
                else if (!right && bottom) { src[idx] = 30; src[idx + 1] = 110; src[idx + 2] = 250; } // Blue
                else { src[idx] = 250; src[idx + 1] = 220; src[idx + 2] = 60; }                       // Gold
                src[idx + 3] = 255;
            }
        }

        byte[] dst = HubThumbnailCache.ResampleRgba(src, srcW, srcH, dstW, dstH);
        Assert.Equal(dstW * dstH * 4, dst.Length);

        // Verify exact colors inside each quadrant center
        int tl = (90 * dstW + 160) * 4;
        Assert.InRange(dst[tl + 0], 238, 242);
        Assert.InRange(dst[tl + 1], 28, 32);
        Assert.InRange(dst[tl + 2], 38, 42);
        Assert.Equal(255, dst[tl + 3]);

        int tr = (90 * dstW + 480) * 4;
        Assert.InRange(dst[tr + 0], 18, 22);
        Assert.InRange(dst[tr + 1], 228, 232);
        Assert.InRange(dst[tr + 2], 88, 92);

        int bl = (270 * dstW + 160) * 4;
        Assert.InRange(dst[bl + 0], 28, 32);
        Assert.InRange(dst[bl + 1], 108, 112);
        Assert.InRange(dst[bl + 2], 248, 252);

        int br = (270 * dstW + 480) * 4;
        Assert.InRange(dst[br + 0], 248, 252);
        Assert.InRange(dst[br + 1], 218, 222);
        Assert.InRange(dst[br + 2], 58, 62);
    }

    private static void WriteSolidPng(string path, int width, int height, byte r, byte g, byte b, byte a)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            rgba[i * 4 + 0] = r;
            rgba[i * 4 + 1] = g;
            rgba[i * 4 + 2] = b;
            rgba[i * 4 + 3] = a;
        }

        using var fs = File.Create(path);
        var writer = new ImageWriter();
        writer.WritePng(rgba, width, height, ColorComponents.RedGreenBlueAlpha, fs);
    }
}
