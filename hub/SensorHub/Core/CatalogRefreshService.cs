using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SensorGame.Sdk.Contracts;

namespace SensorHub.Core;

public enum RefreshPhase : byte
{
    Idle = 0,
    FetchingManifest = 1,
    Comparing = 2,
    Downloading = 3,
    Verifying = 4,
    Installing = 5,
    Completed = 6,
    Cancelled = 7,
    Failed = 8,
}

public enum GameRefreshItemState : byte
{
    Pending = 0,
    UpToDate = 1,
    Downloading = 2,
    Verifying = 3,
    Installing = 4,
    Installed = 5,
    Failed = 6,
}

public sealed class GameRefreshItemStatus
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public GameRefreshItemState State { get; init; }

    public string Detail { get; init; } = string.Empty;

    public long BytesReceived { get; init; }

    public long TotalBytes { get; init; }
}

public sealed class RefreshProgressSnapshot
{
    public RefreshPhase Phase { get; init; } = RefreshPhase.Idle;

    public bool IsBlocking =>
        Phase is RefreshPhase.FetchingManifest
            or RefreshPhase.Comparing
            or RefreshPhase.Downloading
            or RefreshPhase.Verifying
            or RefreshPhase.Installing;

    public bool HasModalVisible => Phase != RefreshPhase.Idle;

    public string CurrentGameId { get; init; } = string.Empty;

    public string CurrentGameName { get; init; } = string.Empty;

    public int CurrentGameIndex { get; init; }

    public int TotalGames { get; init; }

    public long BytesReceived { get; init; }

    public long TotalBytes { get; init; }

    public float OverallProgress01 { get; init; }

    public float CurrentGameProgress01 { get; init; }

    public string StatusMessage { get; init; } = string.Empty;

    public string ErrorMessage { get; init; } = string.Empty;

    public int InstalledCount { get; init; }

    public int UpToDateCount { get; init; }

    public int FailedCount { get; init; }

    public GameRefreshItemStatus[] Items { get; init; } = Array.Empty<GameRefreshItemStatus>();

    public static RefreshProgressSnapshot Idle => new RefreshProgressSnapshot();
}

public sealed class RefreshResult
{
    public bool Succeeded { get; init; }

    public bool Cancelled { get; init; }

    public int InstalledCount { get; init; }

    public int UpToDateCount { get; init; }

    public int FailedCount { get; init; }

    public string ErrorMessage { get; init; } = string.Empty;

    public HubStateData UpdatedState { get; init; } = new HubStateData();

    public RefreshProgressSnapshot FinalSnapshot { get; init; } = RefreshProgressSnapshot.Idle;
}

/// <summary>
/// Quarantined Zone 2 async catalog downloader and atomic installer.
/// MUST ONLY be triggered on explicit user "Refresh Games" action (never on startup).
/// Performs SHA-256 verification before extraction, Zip-Slip-safe unpacking, manifest + DLL validation,
/// atomic directory swaps via <c>.old</c>, and atomic <c>hub_state.json</c> updates under <c>refresh.lock</c>.
/// </summary>
public sealed class CatalogRefreshService : IDisposable
{
    private const int DownloadBufferBytes = 64 * 1024;
    private const long MaxManifestBytes = 4 * 1024 * 1024;
    private const long MaxThumbnailBytes = 2 * 1024 * 1024;
    private const long MaxZipEntryUncompressedBytes = 512L * 1024 * 1024;
    private const long MaxZipTotalUncompressedBytes = 1024L * 1024 * 1024;
    private const int MaxZipEntries = 4096;

    private static readonly HashSet<string> s_hostAssemblyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "BringEngine",
        "SensorGame.Sdk",
        "SensorHub",
        "SDL3-CS",
        "StbImageSharp",
        "StbTrueTypeSharp",
        "StbImageWriteSharp",
        "NVorbis",
        "System.IO.Ports",
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly object _sync = new();

    private RefreshProgressSnapshot _snapshot = RefreshProgressSnapshot.Idle;
    private CancellationTokenSource? _activeCts;
    private Task<RefreshResult>? _activeTask;
    private HubStateData? _completedStateToConsume;
    private bool _hasUnconsumedCompletion;
    private bool _refreshInFlight;
    private bool _disposed;
    private bool _httpDisposed;

    public CatalogRefreshService(HttpClient? httpClient = null)
    {
        if (httpClient != null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Brotli,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromMinutes(5),
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"SensorHub/{HubVersion.Current}");
            _ownsHttpClient = true;
        }
    }

    public RefreshProgressSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return _snapshot;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _refreshInFlight || (_activeTask != null && !_activeTask.IsCompleted);
            }
        }
    }

    public void DismissModalIfIdle()
    {
        lock (_sync)
        {
            if (!_snapshot.IsBlocking)
            {
                _snapshot = RefreshProgressSnapshot.Idle;
            }
        }
    }

    public bool TryConsumeUpdatedState(out HubStateData? updatedState)
    {
        lock (_sync)
        {
            if (_hasUnconsumedCompletion)
            {
                updatedState = _completedStateToConsume;
                _completedStateToConsume = null;
                _hasUnconsumedCompletion = false;
                return true;
            }
        }

        updatedState = null;
        return false;
    }

    public bool StartRefreshInBackground(string dataDir, string catalogUrl, HubStateData currentState)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogUrl);
        ArgumentNullException.ThrowIfNull(currentState);

        CancellationTokenSource runCts;
        HubStateData stateCopy;

        lock (_sync)
        {
            if (_disposed || _refreshInFlight)
            {
                return false;
            }

            _refreshInFlight = true;
            runCts = new CancellationTokenSource();
            _activeCts = runCts;
            stateCopy = currentState.Clone();

            _snapshot = new RefreshProgressSnapshot
            {
                Phase = RefreshPhase.FetchingManifest,
                StatusMessage = "Fetching remote game catalog...",
                OverallProgress01 = 0f,
            };
        }

        Task<RefreshResult> task = Task.Run(
            () => RunRefreshWithLifecycleAsync(dataDir, catalogUrl, stateCopy, onProgress: null, initialSnapshot: null, runCts),
            CancellationToken.None);

        lock (_sync)
        {
            if (ReferenceEquals(_activeCts, runCts))
            {
                _activeTask = task;
            }
        }

        return true;
    }

    public void CancelActiveRefresh()
    {
        CancellationTokenSource? ctsToCancel;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            ctsToCancel = _activeCts;
        }

        if (ctsToCancel != null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>
    /// Runs a full catalog refresh asynchronously, reporting live snapshots via both <see cref="GetSnapshot"/>
    /// and optional <paramref name="onProgress"/> callback.
    /// </summary>
    public Task<RefreshResult> RefreshAsync(
        string dataDir,
        string catalogUrl,
        HubStateData currentState,
        Action<RefreshProgressSnapshot>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogUrl);
        ArgumentNullException.ThrowIfNull(currentState);

        CancellationTokenSource runCts;
        HubStateData stateCopy;
        RefreshProgressSnapshot initialSnapshot;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_refreshInFlight)
            {
                throw new InvalidOperationException("A catalog refresh is already in progress.");
            }

            _refreshInFlight = true;
            runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeCts = runCts;
            stateCopy = currentState.Clone();

            initialSnapshot = new RefreshProgressSnapshot
            {
                Phase = RefreshPhase.FetchingManifest,
                StatusMessage = "Fetching remote game catalog...",
                OverallProgress01 = 0f,
            };
            _snapshot = initialSnapshot;
        }

        Task<RefreshResult> task = RunRefreshWithLifecycleAsync(dataDir, catalogUrl, stateCopy, onProgress, initialSnapshot, runCts);

        lock (_sync)
        {
            if (ReferenceEquals(_activeCts, runCts))
            {
                _activeTask = task;
            }
        }

        return task;
    }

    private async Task<RefreshResult> RunRefreshWithLifecycleAsync(
        string dataDir,
        string catalogUrl,
        HubStateData state,
        Action<RefreshProgressSnapshot>? onProgress,
        RefreshProgressSnapshot? initialSnapshot,
        CancellationTokenSource runCts)
    {
        bool disposeHttpNow = false;
        try
        {
            if (initialSnapshot != null)
            {
                onProgress?.Invoke(initialSnapshot);
            }

            return await RefreshAsyncCore(dataDir, catalogUrl, state, onProgress, runCts.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeCts, runCts))
                {
                    _activeCts = null;
                }

                _activeTask = null;
                _refreshInFlight = false;

                if (_disposed && _ownsHttpClient && !_httpDisposed)
                {
                    _httpDisposed = true;
                    disposeHttpNow = true;
                }
            }

            try
            {
                runCts.Dispose();
            }
            catch
            {
            }

            if (disposeHttpNow)
            {
                try
                {
                    _http.Dispose();
                }
                catch
                {
                }
            }
        }
    }

    private async Task<RefreshResult> RefreshAsyncCore(
        string dataDir,
        string catalogUrl,
        HubStateData state,
        Action<RefreshProgressSnapshot>? onProgress,
        CancellationToken ct)
    {
        string gamesDir = HubStateStorage.GetGamesRootDir(dataDir);
        string tmpDir = HubStateStorage.GetTmpDir(dataDir);
        string stagingDir = HubStateStorage.GetStagingDir(dataDir);

        var items = Array.Empty<GameRefreshItemStatus>();
        int installedCount = 0;
        int upToDateCount = 0;
        int failedCount = 0;
        var errors = new List<string>(4);

        try
        {
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(gamesDir);
            Directory.CreateDirectory(tmpDir);
            Directory.CreateDirectory(stagingDir);

            HubStateStorage.WriteRefreshLock(dataDir);

            PublishSnapshot(new RefreshProgressSnapshot
            {
                Phase = RefreshPhase.FetchingManifest,
                StatusMessage = $"Fetching catalog manifest from {catalogUrl}...",
                OverallProgress01 = 0.02f,
            }, onProgress);

            byte[] manifestBytes = await DownloadBytesBoundedAsync(catalogUrl, MaxManifestBytes, ct).ConfigureAwait(false);
            if (!CatalogManifest.TryParse(manifestBytes, out CatalogManifest manifest, out string parseError))
            {
                return FinishFailure(
                    dataDir,
                    tmpDir,
                    stagingDir,
                    state,
                    items,
                    installedCount,
                    upToDateCount,
                    failedCount: 1,
                    $"Invalid catalog manifest: {parseError}",
                    onProgress);
            }

            state.CatalogUrl = catalogUrl;

            int total = manifest.Games.Length;
            items = new GameRefreshItemStatus[total];
            for (int i = 0; i < total; i++)
            {
                CatalogGameEntry g = manifest.Games[i];
                items[i] = new GameRefreshItemStatus
                {
                    Id = g.Id,
                    Name = g.Name,
                    Version = g.Version,
                    State = GameRefreshItemState.Pending,
                    Detail = "Waiting...",
                    TotalBytes = g.SizeBytes,
                };
            }

            PublishSnapshot(new RefreshProgressSnapshot
            {
                Phase = RefreshPhase.Comparing,
                TotalGames = total,
                StatusMessage = total == 0 ? "Catalog is empty." : $"Checking {total} game(s) against local installation...",
                OverallProgress01 = total == 0 ? 1f : 0.05f,
                Items = CloneItems(items),
            }, onProgress);

            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();

                CatalogGameEntry entry = manifest.Games[i];
                InstalledGameRecord? existing = state.FindGame(entry.Id);
                bool alreadyUpToDate =
                    existing != null &&
                    existing.Status == InstalledGameStatus.Healthy &&
                    string.Equals(existing.InstalledSha256, entry.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    HubStateStorage.CheckGameFilesLightweight(gamesDir, existing);

                if (alreadyUpToDate && existing != null)
                {
                    // Always refresh <dataDir>\thumbnails\<slug>.png on explicit Refresh even when zip SHA-256 is unchanged
                    if (!string.IsNullOrWhiteSpace(entry.ThumbnailUrl))
                    {
                        string resolvedThumbUrl = ResolveRelativeUrl(catalogUrl, entry.ThumbnailUrl);
                        await TryRefreshCatalogThumbnailAsync(resolvedThumbUrl, dataDir, entry.Id, copyIntoGameDir: null, ct).ConfigureAwait(false);
                    }

                    existing.Name = entry.Name;
                    existing.Description = entry.Description;
                    existing.MinHubVersion = entry.MinHubVersion;
                    existing.Tags = entry.Tags;
                    existing.LastCheckedUtc = DateTime.UtcNow.ToString("O");
                    upToDateCount++;

                    items[i] = new GameRefreshItemStatus
                    {
                        Id = entry.Id,
                        Name = entry.Name,
                        Version = entry.Version,
                        State = GameRefreshItemState.UpToDate,
                        Detail = "Up to date (SHA-256 matches)",
                        BytesReceived = entry.SizeBytes,
                        TotalBytes = entry.SizeBytes,
                    };

                    PublishSnapshot(new RefreshProgressSnapshot
                    {
                        Phase = RefreshPhase.Comparing,
                        CurrentGameId = entry.Id,
                        CurrentGameName = entry.Name,
                        CurrentGameIndex = i + 1,
                        TotalGames = total,
                        OverallProgress01 = (float)(i + 1) / total,
                        CurrentGameProgress01 = 1f,
                        StatusMessage = $"{entry.Name} is already up to date.",
                        InstalledCount = installedCount,
                        UpToDateCount = upToDateCount,
                        FailedCount = failedCount,
                        Items = CloneItems(items),
                    }, onProgress);

                    continue;
                }

                // Download, verify SHA-256, extract safely, validate, and atomically swap
                string zipTmpPath = Path.Combine(tmpDir, entry.Id + ".zip.tmp");
                string gameStagingDir = Path.Combine(stagingDir, entry.Id);
                string finalGameDir = Path.Combine(gamesDir, entry.Id);
                string oldGameDir = finalGameDir + HubStateStorage.OldSuffix + "." + Guid.NewGuid().ToString("N").Substring(0, 8);

                try
                {
                    TryDeleteFile(zipTmpPath);
                    TryDeleteDirectory(gameStagingDir);

                    string resolvedDownloadUrl = ResolveRelativeUrl(catalogUrl, entry.DownloadUrl);
                    long expectedTotalBytes = entry.SizeBytes;

                    items[i] = new GameRefreshItemStatus
                    {
                        Id = entry.Id,
                        Name = entry.Name,
                        Version = entry.Version,
                        State = GameRefreshItemState.Downloading,
                        Detail = "Downloading...",
                        BytesReceived = 0,
                        TotalBytes = expectedTotalBytes,
                    };

                    PublishSnapshot(new RefreshProgressSnapshot
                    {
                        Phase = RefreshPhase.Downloading,
                        CurrentGameId = entry.Id,
                        CurrentGameName = entry.Name,
                        CurrentGameIndex = i + 1,
                        TotalGames = total,
                        BytesReceived = 0,
                        TotalBytes = expectedTotalBytes,
                        OverallProgress01 = (float)i / total,
                        CurrentGameProgress01 = 0f,
                        StatusMessage = $"Downloading {entry.Name} v{entry.Version}...",
                        InstalledCount = installedCount,
                        UpToDateCount = upToDateCount,
                        FailedCount = failedCount,
                        Items = CloneItems(items),
                    }, onProgress);

                    long downloadedBytes = await DownloadFileWithProgressAsync(
                        resolvedDownloadUrl,
                        zipTmpPath,
                        expectedTotalBytes,
                        (received, totalLen) =>
                        {
                            long denom = totalLen > 0 ? totalLen : expectedTotalBytes;
                            float curFrac = denom > 0 ? Math.Clamp((float)received / denom, 0f, 1f) : 0f;
                            float overallFrac = Math.Clamp((i + curFrac * 0.75f) / total, 0f, 1f);
                            string detail = FormatByteProgress(received, denom);

                            items[i] = new GameRefreshItemStatus
                            {
                                Id = entry.Id,
                                Name = entry.Name,
                                Version = entry.Version,
                                State = GameRefreshItemState.Downloading,
                                Detail = detail,
                                BytesReceived = received,
                                TotalBytes = denom,
                            };

                            PublishSnapshot(new RefreshProgressSnapshot
                            {
                                Phase = RefreshPhase.Downloading,
                                CurrentGameId = entry.Id,
                                CurrentGameName = entry.Name,
                                CurrentGameIndex = i + 1,
                                TotalGames = total,
                                BytesReceived = received,
                                TotalBytes = denom,
                                OverallProgress01 = overallFrac,
                                CurrentGameProgress01 = curFrac,
                                StatusMessage = $"Downloading {entry.Name}: {detail}",
                                InstalledCount = installedCount,
                                UpToDateCount = upToDateCount,
                                FailedCount = failedCount,
                                Items = CloneItems(items),
                            }, onProgress);
                        },
                        ct).ConfigureAwait(false);

                    // Strictly verify SHA-256 BEFORE extraction!
                    items[i] = new GameRefreshItemStatus
                    {
                        Id = entry.Id,
                        Name = entry.Name,
                        Version = entry.Version,
                        State = GameRefreshItemState.Verifying,
                        Detail = "Verifying SHA-256...",
                        BytesReceived = downloadedBytes,
                        TotalBytes = downloadedBytes,
                    };

                    PublishSnapshot(new RefreshProgressSnapshot
                    {
                        Phase = RefreshPhase.Verifying,
                        CurrentGameId = entry.Id,
                        CurrentGameName = entry.Name,
                        CurrentGameIndex = i + 1,
                        TotalGames = total,
                        BytesReceived = downloadedBytes,
                        TotalBytes = downloadedBytes,
                        OverallProgress01 = Math.Clamp((i + 0.80f) / total, 0f, 1f),
                        CurrentGameProgress01 = 0.85f,
                        StatusMessage = $"Verifying SHA-256 for {entry.Name}...",
                        InstalledCount = installedCount,
                        UpToDateCount = upToDateCount,
                        FailedCount = failedCount,
                        Items = CloneItems(items),
                    }, onProgress);

                    string actualSha256 = await ComputeFileSha256HexAsync(zipTmpPath, ct).ConfigureAwait(false);
                    if (!string.Equals(actualSha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"SHA-256 mismatch for '{entry.Id}' (expected {entry.Sha256[..12]}..., got {actualSha256[..12]}...).");
                    }

                    // Zip-Slip-safe extraction into _staging/<id>
                    items[i] = new GameRefreshItemStatus
                    {
                        Id = entry.Id,
                        Name = entry.Name,
                        Version = entry.Version,
                        State = GameRefreshItemState.Installing,
                        Detail = "Extracting & validating...",
                        BytesReceived = downloadedBytes,
                        TotalBytes = downloadedBytes,
                    };

                    PublishSnapshot(new RefreshProgressSnapshot
                    {
                        Phase = RefreshPhase.Installing,
                        CurrentGameId = entry.Id,
                        CurrentGameName = entry.Name,
                        CurrentGameIndex = i + 1,
                        TotalGames = total,
                        BytesReceived = downloadedBytes,
                        TotalBytes = downloadedBytes,
                        OverallProgress01 = Math.Clamp((i + 0.90f) / total, 0f, 1f),
                        CurrentGameProgress01 = 0.95f,
                        StatusMessage = $"Installing {entry.Name}...",
                        InstalledCount = installedCount,
                        UpToDateCount = upToDateCount,
                        FailedCount = failedCount,
                        Items = CloneItems(items),
                    }, onProgress);

                    ExtractZipSafely(zipTmpPath, gameStagingDir);

                    // Validate game.json + entry DLL + collect .bpack sizes
                    string stagedManifestPath = Path.Combine(gameStagingDir, "game.json");
                    if (!SensorGameManifest.TryLoadFromFile(stagedManifestPath, out SensorGameManifest gameManifest, out string mErr))
                    {
                        throw new InvalidDataException($"Extracted game.json is invalid: {mErr}");
                    }

                    if (!string.Equals(gameManifest.Id, entry.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"Extracted game.json id '{gameManifest.Id}' does not match catalog id '{entry.Id}'.");
                    }

                    if (!IsValidEntryType(gameManifest.EntryType, out string entryTypeErr))
                    {
                        throw new InvalidDataException(
                            $"Extracted game.json has invalid entryType for '{entry.Id}': {entryTypeErr}");
                    }

                    if (!string.IsNullOrWhiteSpace(gameManifest.Thumbnail) &&
                        !TryResolveSafeRelativePath(gameStagingDir, gameManifest.Thumbnail, out _, out _))
                    {
                        throw new InvalidDataException(
                            $"Extracted game.json has unsafe thumbnail path '{gameManifest.Thumbnail}'.");
                    }

                    if (!TryResolveEntryDllRelativePath(gameStagingDir, gameManifest, out string entryDllRel, out long entryDllSize))
                    {
                        throw new InvalidDataException(
                            $"Entry plugin DLL not found for '{entry.Id}' (entryType='{gameManifest.EntryType}').");
                    }

                    long gameJsonSize = new FileInfo(stagedManifestPath).Length;
                    List<ExpectedFileRecord> expectedBpacks = CollectBpackRecords(gameStagingDir);

                    // Download optional thumbnail atomically into <dataDir>\thumbnails\<slug>.png (and copy into staging dir)
                    string thumbnailRelPath = string.Empty;
                    if (!string.IsNullOrWhiteSpace(entry.ThumbnailUrl))
                    {
                        string resolvedThumbUrl = ResolveRelativeUrl(catalogUrl, entry.ThumbnailUrl);
                        thumbnailRelPath = await TryRefreshCatalogThumbnailAsync(resolvedThumbUrl, dataDir, entry.Id, gameStagingDir, ct).ConfigureAwait(false);
                    }
                    else if (!string.IsNullOrWhiteSpace(gameManifest.Thumbnail) &&
                             TryResolveSafeRelativePath(gameStagingDir, gameManifest.Thumbnail, out string candidate, out string normThumbRel) &&
                             File.Exists(candidate))
                    {
                        thumbnailRelPath = normThumbRel;
                    }

                    // Atomic swap: final -> .old, staging -> final, delete .old
                    SwapStagingIntoFinalDirectory(gameStagingDir, finalGameDir, oldGameDir);
                    TryDeleteFile(zipTmpPath);

                    string nowIso = DateTime.UtcNow.ToString("O");
                    var record = new InstalledGameRecord
                    {
                        Id = entry.Id,
                        Name = !string.IsNullOrWhiteSpace(gameManifest.Name) ? gameManifest.Name : entry.Name,
                        Version = !string.IsNullOrWhiteSpace(gameManifest.Version) ? gameManifest.Version : entry.Version,
                        Description = !string.IsNullOrWhiteSpace(gameManifest.Description) ? gameManifest.Description : entry.Description,
                        EntryType = gameManifest.EntryType,
                        EntryDll = entryDllRel,
                        EntryDllSizeBytes = entryDllSize,
                        GameJsonSizeBytes = gameJsonSize,
                        InstalledSha256 = entry.Sha256.ToLowerInvariant(),
                        MinHubVersion = !string.IsNullOrWhiteSpace(gameManifest.MinHubVersion) ? gameManifest.MinHubVersion : entry.MinHubVersion,
                        Author = gameManifest.Author,
                        Tags = entry.Tags.Length > 0 ? entry.Tags : gameManifest.Tags,
                        ThumbnailPath = thumbnailRelPath,
                        Status = InstalledGameStatus.Healthy,
                        ExpectedBpacks = expectedBpacks,
                        InstalledAtUtc = nowIso,
                        LastCheckedUtc = nowIso,
                    };

                    state.UpsertGame(record);
                    HubStateStorage.SaveAtomic(dataDir, state);
                    installedCount++;

                    items[i] = new GameRefreshItemStatus
                    {
                        Id = entry.Id,
                        Name = record.Name,
                        Version = record.Version,
                        State = GameRefreshItemState.Installed,
                        Detail = $"Installed v{record.Version}",
                        BytesReceived = downloadedBytes,
                        TotalBytes = downloadedBytes,
                    };

                    PublishSnapshot(new RefreshProgressSnapshot
                    {
                        Phase = RefreshPhase.Installing,
                        CurrentGameId = entry.Id,
                        CurrentGameName = record.Name,
                        CurrentGameIndex = i + 1,
                        TotalGames = total,
                        BytesReceived = downloadedBytes,
                        TotalBytes = downloadedBytes,
                        OverallProgress01 = (float)(i + 1) / total,
                        CurrentGameProgress01 = 1f,
                        StatusMessage = $"Installed {record.Name} v{record.Version}.",
                        InstalledCount = installedCount,
                        UpToDateCount = upToDateCount,
                        FailedCount = failedCount,
                        Items = CloneItems(items),
                    }, onProgress);
                }
                catch (OperationCanceledException)
                {
                    TryDeleteFile(zipTmpPath);
                    TryDeleteDirectory(gameStagingDir);
                    throw;
                }
                catch (Exception ex)
                {
                    TryDeleteFile(zipTmpPath);
                    TryDeleteDirectory(gameStagingDir);
                    failedCount++;
                    string msg = ex.Message;
                    errors.Add($"{entry.Id}: {msg}");

                    items[i] = new GameRefreshItemStatus
                    {
                        Id = entry.Id,
                        Name = entry.Name,
                        Version = entry.Version,
                        State = GameRefreshItemState.Failed,
                        Detail = msg,
                    };

                    PublishSnapshot(new RefreshProgressSnapshot
                    {
                        Phase = RefreshPhase.Installing,
                        CurrentGameId = entry.Id,
                        CurrentGameName = entry.Name,
                        CurrentGameIndex = i + 1,
                        TotalGames = total,
                        OverallProgress01 = (float)(i + 1) / total,
                        CurrentGameProgress01 = 0f,
                        StatusMessage = $"Failed updating {entry.Name}: {msg}",
                        ErrorMessage = msg,
                        InstalledCount = installedCount,
                        UpToDateCount = upToDateCount,
                        FailedCount = failedCount,
                        Items = CloneItems(items),
                    }, onProgress);
                }
            }

            state.LastRefreshUtc = DateTime.UtcNow.ToString("O");
            HubStateStorage.SaveAtomic(dataDir, state);
            CleanupWorkingDirs(tmpDir, stagingDir);
            HubStateStorage.ClearRefreshLock(dataDir);

            bool allOk = failedCount == 0;
            string combinedErr = errors.Count > 0 ? string.Join(" | ", errors) : string.Empty;
            string finalMsg = allOk
                ? $"Catalog up to date ({installedCount} updated, {upToDateCount} unchanged)."
                : $"Refresh finished with {failedCount} error(s) ({installedCount} updated, {upToDateCount} unchanged).";

            var finalSnap = new RefreshProgressSnapshot
            {
                Phase = allOk ? RefreshPhase.Completed : RefreshPhase.Failed,
                CurrentGameIndex = total,
                TotalGames = total,
                OverallProgress01 = 1f,
                CurrentGameProgress01 = allOk ? 1f : 0f,
                StatusMessage = finalMsg,
                ErrorMessage = combinedErr,
                InstalledCount = installedCount,
                UpToDateCount = upToDateCount,
                FailedCount = failedCount,
                Items = CloneItems(items),
            };

            PublishCompleted(finalSnap, state, onProgress);
            return new RefreshResult
            {
                Succeeded = allOk,
                Cancelled = false,
                InstalledCount = installedCount,
                UpToDateCount = upToDateCount,
                FailedCount = failedCount,
                ErrorMessage = combinedErr,
                UpdatedState = state,
                FinalSnapshot = finalSnap,
            };
        }
        catch (OperationCanceledException)
        {
            CleanupWorkingDirs(tmpDir, stagingDir);
            HubStateStorage.SaveAtomic(dataDir, state);
            HubStateStorage.ClearRefreshLock(dataDir);

            var cancelSnap = new RefreshProgressSnapshot
            {
                Phase = RefreshPhase.Cancelled,
                TotalGames = items.Length,
                StatusMessage = "Refresh cancelled.",
                ErrorMessage = "Refresh was cancelled before completion.",
                InstalledCount = installedCount,
                UpToDateCount = upToDateCount,
                FailedCount = failedCount,
                Items = CloneItems(items),
            };

            PublishCompleted(cancelSnap, state, onProgress);
            return new RefreshResult
            {
                Succeeded = false,
                Cancelled = true,
                InstalledCount = installedCount,
                UpToDateCount = upToDateCount,
                FailedCount = failedCount,
                ErrorMessage = "Refresh cancelled.",
                UpdatedState = state,
                FinalSnapshot = cancelSnap,
            };
        }
        catch (Exception ex)
        {
            return FinishFailure(
                dataDir,
                tmpDir,
                stagingDir,
                state,
                items,
                installedCount,
                upToDateCount,
                failedCount + 1,
                $"Catalog refresh failed: {ex.Message}",
                onProgress);
        }
    }

    private RefreshResult FinishFailure(
        string dataDir,
        string tmpDir,
        string stagingDir,
        HubStateData state,
        GameRefreshItemStatus[] items,
        int installedCount,
        int upToDateCount,
        int failedCount,
        string errorMessage,
        Action<RefreshProgressSnapshot>? onProgress)
    {
        CleanupWorkingDirs(tmpDir, stagingDir);
        HubStateStorage.SaveAtomic(dataDir, state);
        HubStateStorage.ClearRefreshLock(dataDir);

        var failSnap = new RefreshProgressSnapshot
        {
            Phase = RefreshPhase.Failed,
            TotalGames = items.Length,
            StatusMessage = "Catalog refresh failed.",
            ErrorMessage = errorMessage,
            InstalledCount = installedCount,
            UpToDateCount = upToDateCount,
            FailedCount = failedCount,
            Items = CloneItems(items),
        };

        PublishCompleted(failSnap, state, onProgress);
        return new RefreshResult
        {
            Succeeded = false,
            Cancelled = false,
            InstalledCount = installedCount,
            UpToDateCount = upToDateCount,
            FailedCount = failedCount,
            ErrorMessage = errorMessage,
            UpdatedState = state,
            FinalSnapshot = failSnap,
        };
    }

    /// <summary>
    /// Strictly validates and extracts a ZIP archive into <paramref name="destinationDirectory"/>.
    /// Rejects Zip-Slip traversal (<c>..</c>), absolute paths, drive-qualified paths, symlinks, and oversized payloads.
    /// </summary>
    public static void ExtractZipSafely(string zipFilePath, string destinationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        Directory.CreateDirectory(destinationDirectory);
        string canonicalRoot = Path.GetFullPath(destinationDirectory);
        if (!canonicalRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            canonicalRoot += Path.DirectorySeparatorChar;
        }

        StringComparison pathComp = OperatingSystem.IsLinux()
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        using var archive = ZipFile.OpenRead(zipFilePath);
        if (archive.Entries.Count > MaxZipEntries)
        {
            throw new InvalidDataException($"Archive contains too many entries ({archive.Entries.Count} > {MaxZipEntries}).");
        }

        long totalUncompressed = 0;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string rawName = entry.FullName;
            if (string.IsNullOrEmpty(rawName))
            {
                continue;
            }

            if (rawName.IndexOf('\0') >= 0)
            {
                throw new InvalidDataException("Zip entry contains NUL character.");
            }

            // Reject absolute paths, drive letters, UNC paths, and raw traversal segments
            if (rawName.StartsWith('/') || rawName.StartsWith('\\') || rawName.Contains(':'))
            {
                throw new InvalidDataException($"Rejected unsafe zip entry path '{rawName}' (rooted/drive path).");
            }

            string normalized = rawName.Replace('\\', '/');
            string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int s = 0; s < segments.Length; s++)
            {
                if (segments[s] == ".." || segments[s] == ".")
                {
                    throw new InvalidDataException($"Rejected Zip-Slip entry path '{rawName}'.");
                }
            }

            // Reject Unix symlink external attributes (0120000 in upper 16 bits)
            uint unixMode = ((uint)entry.ExternalAttributes >> 16) & 0xF000u;
            if (unixMode == 0xA000u)
            {
                throw new InvalidDataException($"Rejected symlink zip entry '{rawName}'.");
            }

            if (entry.Length > MaxZipEntryUncompressedBytes)
            {
                throw new InvalidDataException($"Zip entry '{rawName}' exceeds maximum allowed uncompressed size.");
            }

            string combined = Path.Combine(destinationDirectory, normalized.Replace('/', Path.DirectorySeparatorChar));
            string fullDest = Path.GetFullPath(combined);

            bool isDirEntry = normalized.EndsWith('/');
            if (isDirEntry)
            {
                string dirWithSep = fullDest.EndsWith(Path.DirectorySeparatorChar)
                    ? fullDest
                    : fullDest + Path.DirectorySeparatorChar;
                if (!dirWithSep.StartsWith(canonicalRoot, pathComp))
                {
                    throw new InvalidDataException($"Rejected Zip-Slip directory entry '{rawName}'.");
                }

                Directory.CreateDirectory(fullDest);
                continue;
            }

            if (!fullDest.StartsWith(canonicalRoot, pathComp))
            {
                throw new InvalidDataException($"Rejected Zip-Slip file entry '{rawName}'.");
            }

            string? parentDir = Path.GetDirectoryName(fullDest);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            using Stream src = entry.Open();
            using var dst = new FileStream(fullDest, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            byte[] buf = new byte[65536];
            long entryBytes = 0;
            int read;
            while ((read = src.Read(buf, 0, buf.Length)) > 0)
            {
                entryBytes += read;
                totalUncompressed += read;
                if (entryBytes > MaxZipEntryUncompressedBytes || totalUncompressed > MaxZipTotalUncompressedBytes)
                {
                    throw new InvalidDataException($"Archive uncompressed payload exceeded safety limit while extracting '{rawName}'.");
                }

                dst.Write(buf, 0, read);
            }
        }
    }

    /// <summary>
    /// Strictly validates a CLR type / assembly-qualified <c>entryType</c> specification.
    /// Rejects path separators (<c>/</c>, <c>\</c>), drive/colon syntax (<c>:</c>), traversal (<c>..</c>),
    /// UNC prefixes, NUL bytes, and any characters outside valid CLR identifier / assembly name syntax.
    /// </summary>
    public static bool IsValidEntryType(string? entryType, out string error)
    {
        if (string.IsNullOrWhiteSpace(entryType))
        {
            error = "entryType is required.";
            return false;
        }

        string trimmed = entryType.Trim();
        if (trimmed.Length > 512)
        {
            error = "entryType exceeds maximum allowed length.";
            return false;
        }

        if (trimmed.IndexOf('\0') >= 0 ||
            trimmed.IndexOf('/') >= 0 ||
            trimmed.IndexOf('\\') >= 0 ||
            trimmed.IndexOf(':') >= 0 ||
            trimmed.Contains("..", StringComparison.Ordinal))
        {
            error = "entryType contains forbidden path or control characters.";
            return false;
        }

        int firstComma = trimmed.IndexOf(',');
        string typePart = firstComma >= 0 ? trimmed.Substring(0, firstComma).Trim() : trimmed;
        if (!IsValidClrTypeName(typePart))
        {
            error = $"entryType '{typePart}' is not a valid CLR type identifier.";
            return false;
        }

        if (firstComma >= 0)
        {
            string rest = trimmed.Substring(firstComma + 1).Trim();
            int secondComma = rest.IndexOf(',');
            string asmName = secondComma >= 0 ? rest.Substring(0, secondComma).Trim() : rest;
            if (!IsSafeAssemblyFileStem(asmName))
            {
                error = $"entryType assembly name '{asmName}' is not a valid assembly identifier.";
                return false;
            }

            if (secondComma >= 0)
            {
                string attrs = rest.Substring(secondComma + 1);
                for (int i = 0; i < attrs.Length; i++)
                {
                    char c = attrs[i];
                    bool ok = char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-' || c == '=' || c == ',' || c == ' ';
                    if (!ok)
                    {
                        error = "entryType assembly metadata contains invalid characters.";
                        return false;
                    }
                }
            }
        }

        error = string.Empty;
        return true;
    }

    private static bool IsValidClrTypeName(string typeName)
    {
        if (string.IsNullOrEmpty(typeName) || typeName[0] == '.' || typeName[^1] == '.' || typeName[0] == '+' || typeName[^1] == '+')
        {
            return false;
        }

        bool expectSegmentStart = true;
        for (int i = 0; i < typeName.Length; i++)
        {
            char c = typeName[i];
            if (c == '.' || c == '+')
            {
                if (expectSegmentStart)
                {
                    return false;
                }

                expectSegmentStart = true;
                continue;
            }

            if (expectSegmentStart)
            {
                if (!char.IsLetter(c) && c != '_')
                {
                    return false;
                }

                expectSegmentStart = false;
            }
            else
            {
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '`')
                {
                    return false;
                }
            }
        }

        return !expectSegmentStart;
    }

    private static bool IsSafeAssemblyFileStem(string? stem)
    {
        if (string.IsNullOrWhiteSpace(stem) || stem.Length > 128)
        {
            return false;
        }

        if (stem == "." || stem == ".." || stem.StartsWith('.') || stem.EndsWith('.') || stem.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = 0; i < stem.Length; i++)
        {
            char c = stem[i];
            bool ok = char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Verifies that <paramref name="candidatePath"/> resolves strictly inside <paramref name="rootDir"/>
    /// (canonicalized via <see cref="Path.GetFullPath(string)"/> with trailing separator check).
    /// </summary>
    public static bool IsPathStrictlyInsideDirectory(string rootDir, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        if (candidatePath.IndexOf('\0') >= 0)
        {
            return false;
        }

        try
        {
            string canonicalRoot = Path.GetFullPath(rootDir);
            if (!canonicalRoot.EndsWith(Path.DirectorySeparatorChar))
            {
                canonicalRoot += Path.DirectorySeparatorChar;
            }

            string canonicalCandidate = Path.GetFullPath(candidatePath);
            StringComparison pathComp = OperatingSystem.IsLinux()
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;

            return canonicalCandidate.Length > canonicalRoot.Length &&
                   canonicalCandidate.StartsWith(canonicalRoot, pathComp);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Validates and resolves a relative subpath strictly inside <paramref name="rootDir"/>, rejecting
    /// NUL bytes, rooted/drive/UNC paths, <c>.</c>/<c>..</c> segments, and canonicalized escapes.
    /// </summary>
    public static bool TryResolveSafeRelativePath(
        string rootDir,
        string? relativePath,
        out string fullPath,
        out string normalizedRelative)
    {
        fullPath = string.Empty;
        normalizedRelative = string.Empty;

        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        string trimmed = relativePath.Trim();
        if (trimmed.IndexOf('\0') >= 0 ||
            trimmed.StartsWith('/') ||
            trimmed.StartsWith('\\') ||
            trimmed.Contains(':') ||
            Path.IsPathRooted(trimmed))
        {
            return false;
        }

        string normalized = trimmed.Replace('\\', '/');
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i] == "." || segments[i] == "..")
            {
                return false;
            }
        }

        string rebuilt = string.Join('/', segments);
        try
        {
            string combined = Path.Combine(Path.GetFullPath(rootDir), rebuilt.Replace('/', Path.DirectorySeparatorChar));
            string canonicalCandidate = Path.GetFullPath(combined);
            if (!IsPathStrictlyInsideDirectory(rootDir, canonicalCandidate))
            {
                return false;
            }

            fullPath = canonicalCandidate;
            normalizedRelative = rebuilt;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryResolveEntryDllRelativePath(
        string gameRootDir,
        SensorGameManifest manifest,
        out string relativePath,
        out long sizeBytes,
        bool allowBuildOutputFallback = false)
    {
        relativePath = string.Empty;
        sizeBytes = 0;

        if (manifest == null || !IsValidEntryType(manifest.EntryType, out _))
        {
            return false;
        }

        if (!Directory.Exists(gameRootDir))
        {
            return false;
        }

        if (TryResolveEntryDllInDirectory(gameRootDir, gameRootDir, manifest, out relativePath, out sizeBytes))
        {
            return true;
        }

        if (!allowBuildOutputFallback)
        {
            return false;
        }

        string[] fallbackDirs =
        {
            Path.Combine(gameRootDir, "bin", "Release", "net10.0"),
            Path.Combine(gameRootDir, "bin", "Debug", "net10.0"),
        };

        for (int i = 0; i < fallbackDirs.Length; i++)
        {
            if (Directory.Exists(fallbackDirs[i]) &&
                TryResolveEntryDllInDirectory(gameRootDir, fallbackDirs[i], manifest, out relativePath, out sizeBytes))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveEntryDllInDirectory(
        string gameRootDir,
        string searchDir,
        SensorGameManifest manifest,
        out string relativePath,
        out long sizeBytes)
    {
        relativePath = string.Empty;
        sizeBytes = 0;

        if (!IsValidEntryType(manifest.EntryType, out _))
        {
            return false;
        }

        // 1. Assembly-qualified entryType: "Namespace.Class, MyGameAssembly"
        int commaIdx = manifest.EntryType.IndexOf(',');
        if (commaIdx > 0 && commaIdx + 1 < manifest.EntryType.Length)
        {
            string asmName = manifest.EntryType.Substring(commaIdx + 1).Trim();
            int secondComma = asmName.IndexOf(',');
            if (secondComma >= 0)
            {
                asmName = asmName.Substring(0, secondComma).Trim();
            }

            if (IsSafeAssemblyFileStem(asmName))
            {
                string candidate = Path.Combine(searchDir, asmName + ".dll");
                if (IsPathStrictlyInsideDirectory(searchDir, candidate) &&
                    IsPathStrictlyInsideDirectory(gameRootDir, candidate) &&
                    File.Exists(candidate))
                {
                    long len = new FileInfo(candidate).Length;
                    if (len > 0)
                    {
                        relativePath = Path.GetRelativePath(gameRootDir, candidate).Replace('\\', '/');
                        sizeBytes = len;
                        return true;
                    }
                }
            }
        }

        // 2. Match <id>.dll or PascalCase namespace stem
        if (IsSafeAssemblyFileStem(manifest.Id))
        {
            string byId = Path.Combine(searchDir, manifest.Id + ".dll");
            if (IsPathStrictlyInsideDirectory(searchDir, byId) &&
                IsPathStrictlyInsideDirectory(gameRootDir, byId) &&
                File.Exists(byId))
            {
                long len = new FileInfo(byId).Length;
                if (len > 0)
                {
                    relativePath = Path.GetRelativePath(gameRootDir, byId).Replace('\\', '/');
                    sizeBytes = len;
                    return true;
                }
            }
        }

        int dotIdx = manifest.EntryType.IndexOf('.');
        if (dotIdx > 0)
        {
            string nsStem = manifest.EntryType.Substring(0, dotIdx).Trim();
            if (IsSafeAssemblyFileStem(nsStem))
            {
                string byNs = Path.Combine(searchDir, nsStem + ".dll");
                if (IsPathStrictlyInsideDirectory(searchDir, byNs) &&
                    IsPathStrictlyInsideDirectory(gameRootDir, byNs) &&
                    File.Exists(byNs))
                {
                    long len = new FileInfo(byNs).Length;
                    if (len > 0)
                    {
                        relativePath = Path.GetRelativePath(gameRootDir, byNs).Replace('\\', '/');
                        sizeBytes = len;
                        return true;
                    }
                }
            }
        }

        // 3. Fallback: first non-host .dll in searchDir
        string[] dlls = Directory.GetFiles(searchDir, "*.dll", SearchOption.TopDirectoryOnly);
        Array.Sort(dlls, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < dlls.Length; i++)
        {
            if (!IsPathStrictlyInsideDirectory(gameRootDir, dlls[i]))
            {
                continue;
            }

            string stem = Path.GetFileNameWithoutExtension(dlls[i]);
            if (s_hostAssemblyNames.Contains(stem) ||
                stem.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                stem.StartsWith("SDL3", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fi = new FileInfo(dlls[i]);
            if (fi.Exists && fi.Length > 0)
            {
                relativePath = Path.GetRelativePath(gameRootDir, dlls[i]).Replace('\\', '/');
                sizeBytes = fi.Length;
                return true;
            }
        }

        return false;
    }

    private static List<ExpectedFileRecord> CollectBpackRecords(string gameDir)
    {
        var list = new List<ExpectedFileRecord>(4);
        if (!Directory.Exists(gameDir))
        {
            return list;
        }

        foreach (string bpack in Directory.EnumerateFiles(gameDir, "*.bpack", SearchOption.AllDirectories))
        {
            var fi = new FileInfo(bpack);
            if (!fi.Exists)
            {
                continue;
            }

            string rel = Path.GetRelativePath(gameDir, bpack).Replace('\\', '/');
            list.Add(new ExpectedFileRecord
            {
                RelativePath = rel,
                SizeBytes = fi.Length,
            });
        }

        list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
        return list;
    }

    private static void SwapStagingIntoFinalDirectory(string stagingDir, string finalDir, string oldDir)
    {
        TryDeleteDirectory(oldDir);

        bool movedOld = false;
        if (Directory.Exists(finalDir))
        {
            Directory.Move(finalDir, oldDir);
            movedOld = true;
        }

        try
        {
            Directory.Move(stagingDir, finalDir);
        }
        catch
        {
            if (movedOld && Directory.Exists(oldDir) && !Directory.Exists(finalDir))
            {
                try
                {
                    Directory.Move(oldDir, finalDir);
                }
                catch
                {
                }
            }

            throw;
        }

        TryDeleteDirectory(oldDir);
    }

    private async Task<byte[]> DownloadBytesBoundedAsync(string url, long maxBytes, CancellationToken ct)
    {
        using HttpResponseMessage response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is long contentLen && contentLen > maxBytes)
        {
            throw new InvalidDataException($"Response from '{url}' exceeds maximum size ({contentLen} > {maxBytes} bytes).");
        }

        using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buf = new byte[16384];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Response from '{url}' exceeded maximum size ({maxBytes} bytes).");
            }

            ms.Write(buf, 0, read);
        }

        return ms.ToArray();
    }

    private async Task<long> DownloadFileWithProgressAsync(
        string url,
        string destinationPath,
        long fallbackTotalBytes,
        Action<long, long> onChunk,
        CancellationToken ct)
    {
        using HttpResponseMessage response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long totalBytes = response.Content.Headers.ContentLength ?? fallbackTotalBytes;
        using Stream netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var fileStream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            DownloadBufferBytes,
            FileOptions.Asynchronous);

        byte[] buffer = new byte[DownloadBufferBytes];
        long received = 0;
        int read;
        while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;
            onChunk(received, totalBytes);
        }

        await fileStream.FlushAsync(ct).ConfigureAwait(false);
        return received;
    }

    private async Task<string> TryRefreshCatalogThumbnailAsync(
        string url,
        string dataDir,
        string gameId,
        string? copyIntoGameDir,
        CancellationToken ct)
    {
        string tmpPath = string.Empty;
        try
        {
            byte[] bytes = await DownloadBytesBoundedAsync(url, MaxThumbnailBytes, ct).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return string.Empty;
            }

            // Atomically write <dataDir>\thumbnails\<slug>.png via .tmp swap so updated screenshots always propagate cleanly
            string thumbsDir = HubStateStorage.GetThumbnailsDir(dataDir);
            Directory.CreateDirectory(thumbsDir);
            string finalThumbPath = HubStateStorage.GetThumbnailPath(dataDir, gameId);
            tmpPath = finalThumbPath + ".tmp";

            using (var fs = new FileStream(
                tmpPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                16384,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tmpPath, finalThumbPath, overwrite: true);
            tmpPath = string.Empty;

            if (!string.IsNullOrWhiteSpace(copyIntoGameDir))
            {
                string ext = ".png";
                if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
                {
                    string pathExt = Path.GetExtension(uri.AbsolutePath);
                    if (pathExt.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                        pathExt.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                        pathExt.Equals(".png", StringComparison.OrdinalIgnoreCase))
                    {
                        ext = pathExt.ToLowerInvariant();
                    }
                }

                string fileName = "thumbnail" + ext;
                string fullPath = Path.Combine(copyIntoGameDir, fileName);
                await File.WriteAllBytesAsync(fullPath, bytes, ct).ConfigureAwait(false);
                return fileName;
            }

            return Path.Combine(HubStateStorage.ThumbnailsFolderName, gameId + ".png").Replace('\\', '/');
        }
        catch (OperationCanceledException)
        {
            if (!string.IsNullOrEmpty(tmpPath))
            {
                TryDeleteFile(tmpPath);
            }

            throw;
        }
        catch
        {
            if (!string.IsNullOrEmpty(tmpPath))
            {
                TryDeleteFile(tmpPath);
            }

            return string.Empty;
        }
    }

    public static async Task<string> ComputeFileSha256HexAsync(string path, CancellationToken ct = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string ResolveRelativeUrl(string manifestUrl, string targetUrl)
    {
        if (Uri.TryCreate(targetUrl, UriKind.Absolute, out _))
        {
            return targetUrl;
        }

        if (Uri.TryCreate(manifestUrl, UriKind.Absolute, out Uri? baseUri) &&
            Uri.TryCreate(baseUri, targetUrl, out Uri? resolved))
        {
            return resolved.AbsoluteUri;
        }

        return targetUrl;
    }

    private static string FormatByteProgress(long received, long total)
    {
        double rxMb = received / (1024.0 * 1024.0);
        if (total > 0)
        {
            double totMb = total / (1024.0 * 1024.0);
            int pct = (int)Math.Clamp(Math.Round((double)received * 100.0 / total), 0, 100);
            return string.Create(CultureInfo.InvariantCulture, $"{rxMb:F2} / {totMb:F2} MB ({pct}%)");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{rxMb:F2} MB");
    }

    private void PublishSnapshot(RefreshProgressSnapshot snapshot, Action<RefreshProgressSnapshot>? callback)
    {
        lock (_sync)
        {
            _snapshot = snapshot;
        }

        callback?.Invoke(snapshot);
    }

    private void PublishCompleted(
        RefreshProgressSnapshot finalSnapshot,
        HubStateData state,
        Action<RefreshProgressSnapshot>? callback)
    {
        lock (_sync)
        {
            _snapshot = finalSnapshot;
            _completedStateToConsume = state.Clone();
            _hasUnconsumedCompletion = true;
        }

        callback?.Invoke(finalSnapshot);
    }

    private static GameRefreshItemStatus[] CloneItems(GameRefreshItemStatus[] items)
    {
        if (items.Length == 0)
        {
            return Array.Empty<GameRefreshItemStatus>();
        }

        var copy = new GameRefreshItemStatus[items.Length];
        Array.Copy(items, copy, items.Length);
        return copy;
    }

    private static void CleanupWorkingDirs(string tmpDir, string stagingDir)
    {
        try
        {
            if (Directory.Exists(tmpDir))
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(tmpDir))
                {
                    if (Directory.Exists(entry))
                    {
                        TryDeleteDirectory(entry);
                    }
                    else
                    {
                        TryDeleteFile(entry);
                    }
                }
            }

            if (Directory.Exists(stagingDir))
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(stagingDir))
                {
                    if (Directory.Exists(entry))
                    {
                        TryDeleteDirectory(entry);
                    }
                    else
                    {
                        TryDeleteFile(entry);
                    }
                }
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? ctsToCancel = null;
        bool disposeHttpNow = false;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ctsToCancel = _activeCts;
            if (!_refreshInFlight && _ownsHttpClient && !_httpDisposed)
            {
                _httpDisposed = true;
                disposeHttpNow = true;
            }
        }

        if (ctsToCancel != null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (disposeHttpNow)
        {
            try
            {
                _http.Dispose();
            }
            catch
            {
            }
        }
    }
}
