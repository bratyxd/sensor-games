using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SensorGame.Sdk.Contracts;
using SensorHub.Core;
using Xunit;

namespace SensorHub.Tests;

public sealed class CatalogRefreshServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public CatalogRefreshServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SensorHubTests_Catalog_" + Guid.NewGuid().ToString("N"));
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
    public async Task RefreshLifecycle_InitialDownloadsAll_SecondSkipsAll_ThirdUpdatesOnlyHashMismatchedGame()
    {
        string dataDir = Path.Combine(_tempRoot, "lifecycle");
        byte[] alphaZipV1 = CreateGameZip("alpha", "Alpha Wall", "1.0.0", dllPayload: "ALPHA_DLL_V1", bpackPayload: "ALPHA_BPACK_V1");
        byte[] betaZipV1 = CreateGameZip("beta", "Beta Wall", "1.0.0", dllPayload: "BETA_DLL_V1", bpackPayload: "BETA_BPACK_V1");
        byte[] betaZipV2 = CreateGameZip("beta", "Beta Wall", "1.1.0", dllPayload: "BETA_DLL_V2_UPDATED_LONGER", bpackPayload: "BETA_BPACK_V2_UPDATED");
        byte[] thumbPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00 };

        using var server = new LocalMockHttpServer();
        server.SetRoute("/zips/alpha-1.0.0.zip", alphaZipV1);
        server.SetRoute("/zips/beta-1.0.0.zip", betaZipV1);
        server.SetRoute("/zips/beta-1.1.0.zip", betaZipV2);
        server.SetRoute("/thumbs/alpha.png", thumbPng);
        server.SetRoute("/thumbs/beta.png", thumbPng);

        string alphaHashV1 = ComputeSha256Hex(alphaZipV1);
        string betaHashV1 = ComputeSha256Hex(betaZipV1);
        string betaHashV2 = ComputeSha256Hex(betaZipV2);

        server.SetRoute("/manifest.json", BuildManifestJson(new[]
        {
            MakeEntry("alpha", "Alpha Wall", "1.0.0", alphaHashV1, alphaZipV1.Length, "/zips/alpha-1.0.0.zip", "/thumbs/alpha.png"),
            MakeEntry("beta", "Beta Wall", "1.0.0", betaHashV1, betaZipV1.Length, "/zips/beta-1.0.0.zip", "/thumbs/beta.png"),
        }));

        using var svc = new CatalogRefreshService();
        var observedSnapshots = new List<RefreshProgressSnapshot>();
        var initialState = new HubStateData();

        // 1. Initial refresh: downloads and installs both alpha & beta
        RefreshResult r1 = await svc.RefreshAsync(
            dataDir,
            server.BaseUrl + "/manifest.json",
            initialState,
            snap => observedSnapshots.Add(snap));

        Assert.True(r1.Succeeded, r1.ErrorMessage);
        Assert.Equal(2, r1.InstalledCount);
        Assert.Equal(0, r1.UpToDateCount);
        Assert.Equal(0, r1.FailedCount);
        Assert.False(File.Exists(HubStateStorage.GetRefreshLockPath(dataDir)));
        Assert.Contains(observedSnapshots, s => s.IsBlocking && s.Phase == RefreshPhase.Downloading);
        Assert.Contains(observedSnapshots, s => s.IsBlocking && s.Phase == RefreshPhase.Verifying);
        Assert.Contains(observedSnapshots, s => s.IsBlocking && s.Phase == RefreshPhase.Installing);
        Assert.False(r1.FinalSnapshot.IsBlocking);
        Assert.Equal(RefreshPhase.Completed, r1.FinalSnapshot.Phase);

        Assert.True(File.Exists(Path.Combine(HubStateStorage.GetGameDir(dataDir, "alpha"), "alpha.dll")));
        Assert.True(File.Exists(Path.Combine(HubStateStorage.GetGameDir(dataDir, "alpha"), "thumbnail.png")));
        Assert.True(File.Exists(Path.Combine(HubStateStorage.GetGameDir(dataDir, "beta"), "bundles", "common.bpack")));

        // 2. Second refresh with identical SHA-256: skips ALL games (ZERO zip downloads!)
        server.ClearRequestLog();
        RefreshResult r2 = await svc.RefreshAsync(dataDir, server.BaseUrl + "/manifest.json", r1.UpdatedState);

        Assert.True(r2.Succeeded, r2.ErrorMessage);
        Assert.Equal(0, r2.InstalledCount);
        Assert.Equal(2, r2.UpToDateCount);
        Assert.All(r2.FinalSnapshot.Items, i => Assert.Equal(GameRefreshItemState.UpToDate, i.State));
        Assert.DoesNotContain(server.RequestedPaths, p => p.StartsWith("/zips/", StringComparison.OrdinalIgnoreCase));

        // 3. Third refresh with ONLY beta updated: skips alpha, downloads & swaps ONLY beta!
        server.SetRoute("/manifest.json", BuildManifestJson(new[]
        {
            MakeEntry("alpha", "Alpha Wall", "1.0.0", alphaHashV1, alphaZipV1.Length, "/zips/alpha-1.0.0.zip", "/thumbs/alpha.png"),
            MakeEntry("beta", "Beta Wall", "1.1.0", betaHashV2, betaZipV2.Length, "/zips/beta-1.1.0.zip", "/thumbs/beta.png"),
        }));
        server.ClearRequestLog();

        RefreshResult r3 = await svc.RefreshAsync(dataDir, server.BaseUrl + "/manifest.json", r2.UpdatedState);

        Assert.True(r3.Succeeded, r3.ErrorMessage);
        Assert.Equal(1, r3.InstalledCount);
        Assert.Equal(1, r3.UpToDateCount);
        Assert.DoesNotContain("/zips/alpha-1.0.0.zip", server.RequestedPaths);
        Assert.Contains("/zips/beta-1.1.0.zip", server.RequestedPaths);

        InstalledGameRecord? updatedBeta = r3.UpdatedState.FindGame("beta");
        Assert.NotNull(updatedBeta);
        Assert.Equal("1.1.0", updatedBeta!.Version);
        Assert.Equal(betaHashV2, updatedBeta.InstalledSha256);
        string betaDllContents = File.ReadAllText(Path.Combine(HubStateStorage.GetGameDir(dataDir, "beta"), "beta.dll"));
        Assert.Equal("BETA_DLL_V2_UPDATED_LONGER", betaDllContents);

        // Verify fast startup check agrees everything is healthy after refresh
        StartupCheckReport postCheck = HubStateStorage.RunFastStartupCheck(dataDir, out _);
        Assert.False(postCheck.RecoveredFromCrash);
        Assert.Equal(2, postCheck.HealthyGames);
        Assert.Empty(postCheck.GamesNeedingRefresh);
    }

    [Fact]
    public async Task CorruptedZipSha256Mismatch_RejectedBeforeExtraction_PreservesExistingInstall()
    {
        string dataDir = Path.Combine(_tempRoot, "corrupt_sha");
        byte[] goodZip = CreateGameZip("alpha", "Alpha Wall", "1.0.0", "GOOD_DLL_V1", "GOOD_BPACK");
        string goodHash = ComputeSha256Hex(goodZip);

        using var server = new LocalMockHttpServer();
        server.SetRoute("/zips/alpha-v1.zip", goodZip);
        server.SetRoute("/manifest.json", BuildManifestJson(new[]
        {
            MakeEntry("alpha", "Alpha Wall", "1.0.0", goodHash, goodZip.Length, "/zips/alpha-v1.zip", ""),
        }));

        using var svc = new CatalogRefreshService();
        RefreshResult r1 = await svc.RefreshAsync(dataDir, server.BaseUrl + "/manifest.json", new HubStateData());
        Assert.True(r1.Succeeded);

        // Now serve tampered bytes whose SHA-256 does NOT match the manifest's declared hash
        byte[] tamperedZip = CreateGameZip("alpha", "Alpha Wall", "2.0.0", "EVIL_TAMPERED_DLL", "EVIL_BPACK");
        string wrongExpectedHash = new string('f', 64);
        server.SetRoute("/zips/alpha-v2.zip", tamperedZip);
        server.SetRoute("/manifest.json", BuildManifestJson(new[]
        {
            MakeEntry("alpha", "Alpha Wall", "2.0.0", wrongExpectedHash, tamperedZip.Length, "/zips/alpha-v2.zip", ""),
        }));

        RefreshResult r2 = await svc.RefreshAsync(dataDir, server.BaseUrl + "/manifest.json", r1.UpdatedState);

        Assert.False(r2.Succeeded);
        Assert.Equal(1, r2.FailedCount);
        Assert.Contains("SHA-256 mismatch", r2.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(HubStateStorage.GetRefreshLockPath(dataDir)));

        // Existing v1.0.0 installation must remain completely intact!
        string dllText = File.ReadAllText(Path.Combine(HubStateStorage.GetGameDir(dataDir, "alpha"), "alpha.dll"));
        Assert.Equal("GOOD_DLL_V1", dllText);
        Assert.Equal("1.0.0", r2.UpdatedState.FindGame("alpha")!.Version);
    }

    [Fact]
    public async Task ZipSlipArchiveEntry_RejectedStrictly_NoFileEscapesDestination()
    {
        string dataDir = Path.Combine(_tempRoot, "zip_slip");
        byte[] evilZip = CreateZipSlipArchive("../evil.txt", "pwned");
        string evilHash = ComputeSha256Hex(evilZip);

        using var server = new LocalMockHttpServer();
        server.SetRoute("/zips/evil.zip", evilZip);
        server.SetRoute("/manifest.json", BuildManifestJson(new[]
        {
            MakeEntry("evilgame", "Evil Game", "1.0.0", evilHash, evilZip.Length, "/zips/evil.zip", ""),
        }));

        using var svc = new CatalogRefreshService();
        RefreshResult res = await svc.RefreshAsync(dataDir, server.BaseUrl + "/manifest.json", new HubStateData());

        Assert.False(res.Succeeded);
        Assert.Equal(1, res.FailedCount);
        Assert.Contains("Zip-Slip", res.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(HubStateStorage.GetStagingDir(dataDir), "evil.txt")));
        Assert.False(File.Exists(Path.Combine(HubStateStorage.GetGamesRootDir(dataDir), "evil.txt")));
        Assert.False(Directory.Exists(HubStateStorage.GetGameDir(dataDir, "evilgame")));

        // Also directly test absolute-path zip entry rejection
        string absZipPath = Path.Combine(_tempRoot, "abs_entry.zip");
        File.WriteAllBytes(absZipPath, CreateZipSlipArchive("/etc/evil.txt", "bad"));
        Assert.Throws<InvalidDataException>(() =>
            CatalogRefreshService.ExtractZipSafely(absZipPath, Path.Combine(_tempRoot, "extract_out")));
    }

    [Fact]
    public async Task CancelRefresh_CleansRefreshLockAndTempArtifacts()
    {
        string dataDir = Path.Combine(_tempRoot, "cancel_refresh");
        byte[] alphaZip = CreateGameZip("alpha", "Alpha Wall", "1.0.0", "DLL_CONTENT", "BPACK_CONTENT");
        string alphaHash = ComputeSha256Hex(alphaZip);

        using var server = new LocalMockHttpServer();
        server.SetRoute("/zips/alpha.zip", alphaZip);
        server.SetRoute("/manifest.json", BuildManifestJson(new[]
        {
            MakeEntry("alpha", "Alpha Wall", "1.0.0", alphaHash, alphaZip.Length, "/zips/alpha.zip", ""),
        }));

        using var svc = new CatalogRefreshService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        RefreshResult res = await svc.RefreshAsync(
            dataDir,
            server.BaseUrl + "/manifest.json",
            new HubStateData(),
            cancellationToken: cts.Token);

        Assert.False(res.Succeeded);
        Assert.True(res.Cancelled);
        Assert.Equal(RefreshPhase.Cancelled, res.FinalSnapshot.Phase);
        Assert.False(res.FinalSnapshot.IsBlocking);
        Assert.False(File.Exists(HubStateStorage.GetRefreshLockPath(dataDir)));
    }

    [Fact]
    public async Task Refresh_AlwaysUpdatesCatalogThumbnail_EvenWhenGameZipSha256IsUnchanged()
    {
        string dataDir = Path.Combine(_tempRoot, "thumb_refresh_unchanged_sha");
        byte[] alphaZip = CreateGameZip("alpha", "Alpha Wall", "1.0.0", dllPayload: "ALPHA_DLL_V1", bpackPayload: "ALPHA_BPACK_V1");
        string alphaHash = ComputeSha256Hex(alphaZip);

        byte[] thumbV1 = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x11, 0x22, 0x33 };
        byte[] thumbV2 = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE };

        using var server = new LocalMockHttpServer();
        server.SetRoute("/zips/alpha-1.0.0.zip", alphaZip);
        server.SetRoute("/thumbs/alpha.png", thumbV1);
        server.SetRoute("/manifest.json", BuildManifestJson(new[]
        {
            MakeEntry("alpha", "Alpha Wall", "1.0.0", alphaHash, alphaZip.Length, "/zips/alpha-1.0.0.zip", "/thumbs/alpha.png"),
        }));

        using var svc = new CatalogRefreshService();

        // 1. Initial refresh downloads game zip + thumbnail into <dataDir>\thumbnails\alpha.png
        RefreshResult r1 = await svc.RefreshAsync(dataDir, server.BaseUrl + "/manifest.json", new HubStateData());
        Assert.True(r1.Succeeded, r1.ErrorMessage);
        Assert.Equal(1, r1.InstalledCount);

        string catalogThumbPath = HubStateStorage.GetThumbnailPath(dataDir, "alpha");
        Assert.True(File.Exists(catalogThumbPath));
        Assert.Equal(thumbV1, File.ReadAllBytes(catalogThumbPath));

        // 2. Replace thumbnail on server WITHOUT changing the game's zip SHA-256
        server.SetRoute("/thumbs/alpha.png", thumbV2);
        server.ClearRequestLog();

        RefreshResult r2 = await svc.RefreshAsync(dataDir, server.BaseUrl + "/manifest.json", r1.UpdatedState);
        Assert.True(r2.Succeeded, r2.ErrorMessage);
        Assert.Equal(0, r2.InstalledCount);
        Assert.Equal(1, r2.UpToDateCount);

        // Zip was NOT re-downloaded, but thumbnail WAS refreshed atomically!
        Assert.DoesNotContain(server.RequestedPaths, p => p.StartsWith("/zips/", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("/thumbs/alpha.png", server.RequestedPaths);
        Assert.Equal(thumbV2, File.ReadAllBytes(catalogThumbPath));
        Assert.False(File.Exists(catalogThumbPath + ".tmp"));
    }

    private static CatalogGameEntry MakeEntry(
        string id,
        string name,
        string version,
        string sha256,
        long sizeBytes,
        string downloadUrl,
        string thumbnailUrl) => new CatalogGameEntry
        {
            Id = id,
            Name = name,
            Version = version,
            Description = $"Test description for {name}",
            Sha256 = sha256,
            SizeBytes = sizeBytes,
            DownloadUrl = downloadUrl,
            ThumbnailUrl = thumbnailUrl,
            MinHubVersion = "0.1.0",
            Tags = new[] { "wall", "test" },
            PublishedAt = "2026-12-29T00:00:00Z",
        };

    private static byte[] BuildManifestJson(CatalogGameEntry[] games)
    {
        var manifest = new CatalogManifest
        {
            SchemaVersion = 1,
            GeneratedAt = "2026-12-29T00:00:00Z",
            Hub = new CatalogHubInfo { LatestVersion = HubVersion.Current },
            Games = games,
        };

        var buf = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buf))
        {
            CatalogManifest.WriteTo(w, manifest);
        }

        return buf.WrittenSpan.ToArray();
    }

    private static byte[] CreateGameZip(string id, string name, string version, string dllPayload, string bpackPayload)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var m = new SensorGameManifest
            {
                Id = id,
                Name = name,
                Version = version,
                Description = $"Description for {name}",
                EntryType = $"MockNs.MockPlugin, {id}",
                MinHubVersion = "0.1.0",
            };

            var mbuf = new ArrayBufferWriter<byte>(512);
            using (var w = new Utf8JsonWriter(mbuf))
            {
                SensorGameManifest.WriteTo(w, m);
            }

            WriteZipEntry(zip, "game.json", mbuf.WrittenSpan.ToArray());
            WriteZipEntry(zip, $"{id}.dll", Encoding.UTF8.GetBytes(dllPayload));
            WriteZipEntry(zip, "bundles/common.bpack", Encoding.UTF8.GetBytes(bpackPayload));
        }

        return ms.ToArray();
    }

    private static byte[] CreateZipSlipArchive(string maliciousPath, string content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(zip, maliciousPath, Encoding.UTF8.GetBytes(content));
        }

        return ms.ToArray();
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, byte[] data)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
        using Stream s = entry.Open();
        s.Write(data, 0, data.Length);
    }

    private static string ComputeSha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

internal sealed class LocalMockHttpServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;
    private readonly ConcurrentDictionary<string, byte[]> _routes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _requestedPaths = new();

    public string BaseUrl { get; }

    public IEnumerable<string> RequestedPaths => _requestedPaths.ToArray();

    public LocalMockHttpServer()
    {
        int port = GetFreeTcpPort();
        BaseUrl = $"http://127.0.0.1:{port}";
        _listener = new HttpListener();
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loopTask = Task.Run(() => ServeLoopAsync(_cts.Token));
    }

    public void SetRoute(string path, byte[] payload) => _routes[path] = payload;

    public void ClearRequestLog()
    {
        while (_requestedPaths.TryDequeue(out _))
        {
        }
    }

    private async Task ServeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            _requestedPaths.Enqueue(path);

            if (_routes.TryGetValue(path, out byte[]? data))
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = data.Length;
                ctx.Response.ContentType = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? "application/json"
                    : "application/octet-stream";
                await ctx.Response.OutputStream.WriteAsync(data, ct).ConfigureAwait(false);
            }
            else
            {
                ctx.Response.StatusCode = 404;
            }

            ctx.Response.Close();
        }
    }

    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch
        {
        }

        try
        {
            _loopTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        _cts.Dispose();
    }
}
