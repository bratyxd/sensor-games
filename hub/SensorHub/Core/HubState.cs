using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace SensorHub.Core;

public enum InstalledGameStatus : byte
{
    Healthy = 0,
    NeedsRefresh = 1,
    Missing = 2,
}

public sealed class ExpectedFileRecord
{
    public string RelativePath { get; set; } = string.Empty;

    public long SizeBytes { get; set; }
}

public sealed class InstalledGameRecord
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string EntryType { get; set; } = string.Empty;

    public string EntryDll { get; set; } = string.Empty;

    public long EntryDllSizeBytes { get; set; }

    public long GameJsonSizeBytes { get; set; }

    public string InstalledSha256 { get; set; } = string.Empty;

    public string MinHubVersion { get; set; } = "0.1.0";

    public string Author { get; set; } = string.Empty;

    public string[] Tags { get; set; } = Array.Empty<string>();

    public string ThumbnailPath { get; set; } = string.Empty;

    public InstalledGameStatus Status { get; set; } = InstalledGameStatus.Healthy;

    public List<ExpectedFileRecord> ExpectedBpacks { get; set; } = new();

    public string InstalledAtUtc { get; set; } = string.Empty;

    public string LastCheckedUtc { get; set; } = string.Empty;

    public InstalledGameRecord Clone()
    {
        var copy = new InstalledGameRecord
        {
            Id = Id,
            Name = Name,
            Version = Version,
            Description = Description,
            EntryType = EntryType,
            EntryDll = EntryDll,
            EntryDllSizeBytes = EntryDllSizeBytes,
            GameJsonSizeBytes = GameJsonSizeBytes,
            InstalledSha256 = InstalledSha256,
            MinHubVersion = MinHubVersion,
            Author = Author,
            Tags = Tags.Length > 0 ? (string[])Tags.Clone() : Array.Empty<string>(),
            ThumbnailPath = ThumbnailPath,
            Status = Status,
            InstalledAtUtc = InstalledAtUtc,
            LastCheckedUtc = LastCheckedUtc,
            ExpectedBpacks = new List<ExpectedFileRecord>(ExpectedBpacks.Count),
        };

        for (int i = 0; i < ExpectedBpacks.Count; i++)
        {
            copy.ExpectedBpacks.Add(new ExpectedFileRecord
            {
                RelativePath = ExpectedBpacks[i].RelativePath,
                SizeBytes = ExpectedBpacks[i].SizeBytes,
            });
        }

        return copy;
    }
}

public sealed class HubStateData
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string LastRefreshUtc { get; set; } = string.Empty;

    public string CatalogUrl { get; set; } = HubVersion.DefaultCatalogUrl;

    public List<InstalledGameRecord> Games { get; set; } = new();

    public InstalledGameRecord? FindGame(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        for (int i = 0; i < Games.Count; i++)
        {
            if (string.Equals(Games[i].Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return Games[i];
            }
        }

        return null;
    }

    public void UpsertGame(InstalledGameRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        for (int i = 0; i < Games.Count; i++)
        {
            if (string.Equals(Games[i].Id, record.Id, StringComparison.OrdinalIgnoreCase))
            {
                Games[i] = record;
                return;
            }
        }

        Games.Add(record);
    }

    public HubStateData Clone()
    {
        var copy = new HubStateData
        {
            SchemaVersion = SchemaVersion,
            LastRefreshUtc = LastRefreshUtc,
            CatalogUrl = CatalogUrl,
            Games = new List<InstalledGameRecord>(Games.Count),
        };

        for (int i = 0; i < Games.Count; i++)
        {
            copy.Games.Add(Games[i].Clone());
        }

        return copy;
    }
}

public sealed class StartupCheckReport
{
    public double ElapsedMs { get; init; }

    public bool RecoveredFromCrash { get; init; }

    public bool RestoredFromBackupState { get; init; }

    public int TotalGames { get; init; }

    public int HealthyGames { get; init; }

    public int PrunedLogFiles { get; init; }

    public string[] GamesNeedingRefresh { get; init; } = Array.Empty<string>();

    public string[] RestoredBackupGames { get; init; } = Array.Empty<string>();

    public string[] CleanedTempArtifacts { get; init; } = Array.Empty<string>();

    public string SummaryBanner { get; init; } = string.Empty;

    public bool HasBanner => !string.IsNullOrWhiteSpace(SummaryBanner);

    public string ToJson()
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("elapsedMs"u8, Math.Round(ElapsedMs, 3));
            w.WriteBoolean("recoveredFromCrash"u8, RecoveredFromCrash);
            w.WriteBoolean("restoredFromBackupState"u8, RestoredFromBackupState);
            w.WriteNumber("totalGames"u8, TotalGames);
            w.WriteNumber("healthyGames"u8, HealthyGames);
            w.WriteNumber("prunedLogFiles"u8, PrunedLogFiles);

            w.WriteStartArray("gamesNeedingRefresh"u8);
            for (int i = 0; i < GamesNeedingRefresh.Length; i++)
            {
                w.WriteStringValue(GamesNeedingRefresh[i]);
            }

            w.WriteEndArray();

            w.WriteStartArray("restoredBackupGames"u8);
            for (int i = 0; i < RestoredBackupGames.Length; i++)
            {
                w.WriteStringValue(RestoredBackupGames[i]);
            }

            w.WriteEndArray();

            w.WriteStartArray("cleanedTempArtifacts"u8);
            for (int i = 0; i < CleanedTempArtifacts.Length; i++)
            {
                w.WriteStringValue(CleanedTempArtifacts[i]);
            }

            w.WriteEndArray();

            w.WriteString("summaryBanner"u8, SummaryBanner);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

/// <summary>
/// Atomic persistence for <c>&lt;dataDir&gt;\hub_state.json</c>, dirty lock <c>&lt;dataDir&gt;\refresh.lock</c>,
/// and sub-10ms offline startup consistency checking.
/// </summary>
public static class HubStateStorage
{
    public const string StateFileName = "hub_state.json";
    public const string RefreshLockFileName = "refresh.lock";
    public const string GamesFolderName = "games";
    public const string ThumbnailsFolderName = "thumbnails";
    public const string TmpFolderName = "_tmp";
    public const string StagingFolderName = "_staging";
    public const string OldSuffix = ".old";
    public const string LogsFolderName = "Logs";
    public const string ActiveLogFileName = "engine.log";
    public const int DefaultLogRetentionDays = 30;

    public static string GetStatePath(string dataDir) => Path.Combine(dataDir, StateFileName);

    public static string GetRefreshLockPath(string dataDir) => Path.Combine(dataDir, RefreshLockFileName);

    public static string GetLogsDir(string dataDir) => Path.Combine(dataDir, LogsFolderName);

    public static string GetGamesRootDir(string dataDir) => Path.Combine(dataDir, GamesFolderName);

    public static string GetThumbnailsDir(string dataDir) => Path.Combine(dataDir, ThumbnailsFolderName);

    public static string GetThumbnailPath(string dataDir, string gameId) => Path.Combine(GetThumbnailsDir(dataDir), gameId + ".png");

    public static string GetGameDir(string dataDir, string gameId) => Path.Combine(GetGamesRootDir(dataDir), gameId);

    public static string GetTmpDir(string dataDir) => Path.Combine(GetGamesRootDir(dataDir), TmpFolderName);

    public static string GetStagingDir(string dataDir) => Path.Combine(GetGamesRootDir(dataDir), StagingFolderName);

    public static void WriteRefreshLock(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        string lockPath = GetRefreshLockPath(dataDir);
        string payload = $"{{\"startedAt\":\"{DateTime.UtcNow:O}\",\"pid\":{Environment.ProcessId}}}";
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        using var fs = new FileStream(
            lockPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            256,
            FileOptions.WriteThrough);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }

    public static void ClearRefreshLock(string dataDir)
    {
        string lockPath = GetRefreshLockPath(dataDir);
        try
        {
            if (File.Exists(lockPath))
            {
                File.Delete(lockPath);
            }
        }
        catch
        {
        }
    }

    public static HubStateData LoadOrEmpty(string dataDir, out bool restoredFromBackup)
    {
        restoredFromBackup = false;
        string path = GetStatePath(dataDir);
        if (TryLoadFile(path, out HubStateData state))
        {
            return state;
        }

        string bakPath = path + ".bak";
        if (TryLoadFile(bakPath, out HubStateData bakState))
        {
            restoredFromBackup = true;
            return bakState;
        }

        return new HubStateData();
    }

    public static bool TryLoadFile(string path, out HubStateData state)
    {
        state = new HubStateData();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryParse(bytes, out state);
        }
        catch
        {
            return false;
        }
    }

    public static bool SaveAtomic(string dataDir, HubStateData state, bool preserveExistingBackup = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        ArgumentNullException.ThrowIfNull(state);

        string path = GetStatePath(dataDir);
        string tmpPath = path + ".tmp";
        string bakPath = path + ".bak";

        try
        {
            Directory.CreateDirectory(dataDir);

            var buffer = new ArrayBufferWriter<byte>(2048);
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                WriteTo(writer, state);
            }

            using (var fs = new FileStream(
                tmpPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.WriteThrough))
            {
                fs.Write(buffer.WrittenSpan);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(path) && !preserveExistingBackup)
            {
                File.Replace(tmpPath, path, bakPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmpPath, path, overwrite: true);
            }

            return true;
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
            }

            return false;
        }
    }

    /// <summary>
    /// Fast offline startup consistency check (&lt;10 ms, ZERO network calls, ZERO auto-refresh, ZERO SHA-256 hashing of healthy games).
    /// Checks <c>refresh.lock</c>, cleans leftover <c>_tmp</c>/<c>_staging</c>/<c>*.old</c> artifacts, restores <c>.old</c> backups,
    /// and validates lightweight existence + exact byte size of <c>game.json</c>, entry DLL, and expected <c>.bpack</c> files.
    /// </summary>
    public static StartupCheckReport RunFastStartupCheck(string dataDir, out HubStateData state)
    {
        var sw = Stopwatch.StartNew();

        state = LoadOrEmpty(dataDir, out bool restoredFromBackup);
        bool stateDirty = restoredFromBackup;

        string lockPath = GetRefreshLockPath(dataDir);
        string gamesDir = GetGamesRootDir(dataDir);
        string tmpDir = GetTmpDir(dataDir);
        string stagingDir = GetStagingDir(dataDir);

        bool hadLock = File.Exists(lockPath);
        bool recoveredCrash = hadLock;

        var affectedByRecovery = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restoredBackupGames = new List<string>(4);
        var cleanedArtifacts = new List<string>(8);

        if (Directory.Exists(gamesDir))
        {
            // 1. Scan ONLY for leftover *.old and *.old.<guid8> directories (from atomic swaps)
            var oldBackupsByGame = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string dirPath in Directory.EnumerateDirectories(gamesDir, "*", SearchOption.TopDirectoryOnly))
            {
                string folderName = Path.GetFileName(dirPath);
                if (!TryParseOldBackupFolderName(folderName, out string gameId))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(gameId))
                {
                    if (hadLock)
                    {
                        recoveredCrash = true;
                    }

                    TryDeleteDirectory(dirPath);
                    cleanedArtifacts.Add(folderName);
                    continue;
                }

                if (!oldBackupsByGame.TryGetValue(gameId, out List<string>? list))
                {
                    list = new List<string>(2);
                    oldBackupsByGame[gameId] = list;
                }

                list.Add(dirPath);
            }

            foreach (KeyValuePair<string, List<string>> kv in oldBackupsByGame)
            {
                string gameId = kv.Key;
                List<string> backupDirs = kv.Value;

                // Newest backup first so crash recovery restores the latest valid backup
                if (backupDirs.Count > 1)
                {
                    backupDirs.Sort((a, b) => Directory.GetLastWriteTimeUtc(b).CompareTo(Directory.GetLastWriteTimeUtc(a)));
                }

                string targetDir = Path.Combine(gamesDir, gameId);
                string targetManifest = Path.Combine(targetDir, "game.json");
                bool targetLooksPresent = Directory.Exists(targetDir) && File.Exists(targetManifest);

                if (!targetLooksPresent)
                {
                    // Primary game directory is missing/incomplete: restore from newest valid backup as crash recovery
                    recoveredCrash = true;
                    bool restored = false;

                    for (int i = 0; i < backupDirs.Count; i++)
                    {
                        string oldDirPath = backupDirs[i];
                        string folderName = Path.GetFileName(oldDirPath);

                        if (!restored && File.Exists(Path.Combine(oldDirPath, "game.json")))
                        {
                            try
                            {
                                if (Directory.Exists(targetDir))
                                {
                                    TryDeleteDirectory(targetDir);
                                }

                                Directory.Move(oldDirPath, targetDir);
                                restoredBackupGames.Add(gameId);
                                affectedByRecovery.Add(gameId);
                                restored = true;
                                continue;
                            }
                            catch
                            {
                                affectedByRecovery.Add(gameId);
                            }
                        }

                        TryDeleteDirectory(oldDirPath);
                        cleanedArtifacts.Add(folderName);
                    }

                    if (!restored)
                    {
                        affectedByRecovery.Add(gameId);
                    }
                }
                else if (hadLock)
                {
                    // Interrupted refresh crashed after swapping new files into place: clean backup & flag game for repair
                    recoveredCrash = true;
                    for (int i = 0; i < backupDirs.Count; i++)
                    {
                        string oldDirPath = backupDirs[i];
                        TryDeleteDirectory(oldDirPath);
                        cleanedArtifacts.Add(Path.GetFileName(oldDirPath));
                    }

                    affectedByRecovery.Add(gameId);
                }
                else
                {
                    // No refresh.lock and target is present: leftover backup from a transient AV/Explorer lock after
                    // a completed swap. Silently clean up without falsely demoting a healthy game to NeedsRefresh.
                    for (int i = 0; i < backupDirs.Count; i++)
                    {
                        string oldDirPath = backupDirs[i];
                        TryDeleteDirectory(oldDirPath);
                        cleanedArtifacts.Add(Path.GetFileName(oldDirPath));
                    }
                }
            }

            // 2. Scan and clean leftover _staging/* entries
            if (Directory.Exists(stagingDir))
            {
                foreach (string entryPath in Directory.EnumerateFileSystemEntries(stagingDir))
                {
                    recoveredCrash = true;
                    string name = Path.GetFileName(entryPath);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        affectedByRecovery.Add(name);
                        cleanedArtifacts.Add(StagingFolderName + "/" + name);
                    }

                    TryDeleteFileSystemEntry(entryPath);
                }
            }

            // 3. Scan and clean leftover _tmp/* files
            if (Directory.Exists(tmpDir))
            {
                foreach (string entryPath in Directory.EnumerateFileSystemEntries(tmpDir))
                {
                    recoveredCrash = true;
                    string name = Path.GetFileName(entryPath);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        string inferredId = InferGameIdFromTmpFileName(name);
                        if (!string.IsNullOrEmpty(inferredId))
                        {
                            affectedByRecovery.Add(inferredId);
                        }

                        cleanedArtifacts.Add(TmpFolderName + "/" + name);
                    }

                    TryDeleteFileSystemEntry(entryPath);
                }
            }
        }

        if (hadLock)
        {
            ClearRefreshLock(dataDir);
            cleanedArtifacts.Add(RefreshLockFileName);
        }

        // 4. Lightweight O(N_files) metadata-only check (existence + exact byte size, ZERO SHA-256 hashing!)
        var needsRefresh = new List<string>(4);
        int healthyCount = 0;

        for (int i = 0; i < state.Games.Count; i++)
        {
            InstalledGameRecord g = state.Games[i];
            InstalledGameStatus prevStatus = g.Status;

            bool filesIntact = CheckGameFilesLightweight(gamesDir, g);
            if (!filesIntact)
            {
                g.Status = InstalledGameStatus.NeedsRefresh;
                needsRefresh.Add(g.Id);
            }
            else if (affectedByRecovery.Contains(g.Id))
            {
                // Game was being modified during an interrupted refresh — mark ONLY affected game NeedsRefresh
                g.Status = InstalledGameStatus.NeedsRefresh;
                needsRefresh.Add(g.Id);
            }
            else if (g.Status == InstalledGameStatus.Healthy)
            {
                healthyCount++;
            }
            else
            {
                needsRefresh.Add(g.Id);
            }

            if (g.Status != prevStatus)
            {
                stateDirty = true;
            }
        }

        // Any affected game that wasn't even in hub_state.json yet (interrupted during first-time install)
        foreach (string id in affectedByRecovery)
        {
            if (state.FindGame(id) == null && CatalogManifest.IsValidGameId(id))
            {
                needsRefresh.Add(id);
            }
        }

        if (stateDirty && Directory.Exists(dataDir))
        {
            // Preserve the known-good .bak file when recovering from a corrupted primary hub_state.json
            SaveAtomic(dataDir, state, preserveExistingBackup: restoredFromBackup);
        }

        // 5. Client-side 30-day local log retention cleanup (<1 ms, non-recursive, never touches active engine.log)
        int prunedLogFiles = PruneOldLogFiles(GetLogsDir(dataDir));

        string banner = BuildSummaryBanner(recoveredCrash, restoredFromBackup, needsRefresh, restoredBackupGames);
        sw.Stop();

        return new StartupCheckReport
        {
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            RecoveredFromCrash = recoveredCrash,
            RestoredFromBackupState = restoredFromBackup,
            TotalGames = state.Games.Count,
            HealthyGames = healthyCount,
            PrunedLogFiles = prunedLogFiles,
            GamesNeedingRefresh = needsRefresh.ToArray(),
            RestoredBackupGames = restoredBackupGames.ToArray(),
            CleanedTempArtifacts = cleanedArtifacts.ToArray(),
            SummaryBanner = banner,
        };
    }

    /// <summary>
    /// Best-effort, non-recursive local log retention cleanup for <c>&lt;dataDir&gt;\Logs\</c>.
    /// Deletes archived/rotated log files (<c>*.log</c>, <c>*.log.*</c>, <c>*.txt</c>) whose
    /// <c>LastWriteTimeUtc</c> is older than <paramref name="maxAgeDays"/> while always skipping
    /// the active <c>engine.log</c> and never throwing on locked or inaccessible files.
    /// </summary>
    public static int PruneOldLogFiles(string logsDir, int maxAgeDays = DefaultLogRetentionDays, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(logsDir) || maxAgeDays <= 0 || !Directory.Exists(logsDir))
        {
            return 0;
        }

        DateTime nowUtc = utcNow.HasValue
            ? (utcNow.Value.Kind == DateTimeKind.Local ? utcNow.Value.ToUniversalTime() : utcNow.Value)
            : DateTime.UtcNow;
        DateTime cutoffUtc = nowUtc - TimeSpan.FromDays(maxAgeDays);

        int pruned = 0;
        try
        {
            foreach (string filePath in Directory.EnumerateFiles(logsDir, "*", SearchOption.TopDirectoryOnly))
            {
                string fileName = Path.GetFileName(filePath);
                if (string.IsNullOrWhiteSpace(fileName) ||
                    string.Equals(fileName, ActiveLogFileName, StringComparison.OrdinalIgnoreCase) ||
                    !IsArchivableLogFileName(fileName))
                {
                    continue;
                }

                try
                {
                    DateTime lastWriteUtc = File.GetLastWriteTimeUtc(filePath);
                    if (lastWriteUtc < cutoffUtc)
                    {
                        File.Delete(filePath);
                        pruned++;
                    }
                }
                catch
                {
                    // Locked or concurrently removed log file — skip silently without interrupting startup.
                }
            }
        }
        catch
        {
            // Non-fatal: never interrupt Hub startup on log directory enumeration errors.
        }

        return pruned;
    }

    private static bool IsArchivableLogFileName(string fileName)
    {
        if (fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        int markerIdx = fileName.IndexOf(".log.", StringComparison.OrdinalIgnoreCase);
        return markerIdx > 0 && markerIdx + 5 < fileName.Length;
    }

    public static bool CheckGameFilesLightweight(string gamesRootDir, InstalledGameRecord game)
    {
        if (string.IsNullOrWhiteSpace(game.Id))
        {
            return false;
        }

        string gameDir = Path.Combine(gamesRootDir, game.Id);
        if (!Directory.Exists(gameDir))
        {
            return false;
        }

        // 1. game.json existence + non-empty + exact expected size (when known)
        string manifestPath = Path.Combine(gameDir, "game.json");
        if (!CheckFileSize(manifestPath, game.GameJsonSizeBytes))
        {
            return false;
        }

        // 2. Entry DLL existence + non-empty + exact expected size (when known); empty EntryDll is never healthy
        if (string.IsNullOrWhiteSpace(game.EntryDll))
        {
            return false;
        }

        if (!CatalogRefreshService.TryResolveSafeRelativePath(gameDir, game.EntryDll, out string dllPath, out _) ||
            !CheckFileSize(dllPath, game.EntryDllSizeBytes))
        {
            return false;
        }

        // 3. Expected .bpack files existence + non-empty + exact expected size
        if (game.ExpectedBpacks != null)
        {
            for (int i = 0; i < game.ExpectedBpacks.Count; i++)
            {
                ExpectedFileRecord bpack = game.ExpectedBpacks[i];
                if (string.IsNullOrWhiteSpace(bpack.RelativePath))
                {
                    continue;
                }

                if (!CatalogRefreshService.TryResolveSafeRelativePath(gameDir, bpack.RelativePath, out string bpackPath, out _) ||
                    !CheckFileSize(bpackPath, bpack.SizeBytes))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool CheckFileSize(string fullPath, long expectedSizeBytes)
    {
        var fi = new FileInfo(fullPath);
        if (!fi.Exists)
        {
            return false;
        }

        long len = fi.Length;
        if (len <= 0)
        {
            return false;
        }

        if (expectedSizeBytes > 0 && len != expectedSizeBytes)
        {
            return false;
        }

        return true;
    }

    internal static bool TryParseOldBackupFolderName(string folderName, out string gameId)
    {
        gameId = string.Empty;
        if (string.IsNullOrWhiteSpace(folderName))
        {
            return false;
        }

        if (folderName.EndsWith(OldSuffix, StringComparison.OrdinalIgnoreCase))
        {
            gameId = folderName.Substring(0, folderName.Length - OldSuffix.Length);
            return true;
        }

        string uniqueMarker = OldSuffix + ".";
        int markerIdx = folderName.IndexOf(uniqueMarker, StringComparison.OrdinalIgnoreCase);
        if (markerIdx >= 0 && markerIdx + uniqueMarker.Length < folderName.Length)
        {
            gameId = folderName.Substring(0, markerIdx);
            return true;
        }

        return false;
    }

    private static string InferGameIdFromTmpFileName(string fileName)
    {
        string stem = fileName;
        if (stem.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem.Substring(0, stem.Length - 4);
        }

        if (stem.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem.Substring(0, stem.Length - 4);
        }

        return CatalogManifest.IsValidGameId(stem) ? stem : string.Empty;
    }

    private static string BuildSummaryBanner(
        bool recoveredCrash,
        bool restoredFromBackup,
        List<string> needsRefresh,
        List<string> restoredBackupGames)
    {
        if (!recoveredCrash && !restoredFromBackup && needsRefresh.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(160);
        if (recoveredCrash)
        {
            sb.Append("Recovered from an interrupted game refresh.");
            if (restoredBackupGames.Count > 0)
            {
                sb.Append(" Restored backup for: ");
                sb.Append(string.Join(", ", restoredBackupGames));
                sb.Append('.');
            }
        }
        else if (restoredFromBackup)
        {
            sb.Append("Restored Hub state from backup.");
        }

        if (needsRefresh.Count > 0)
        {
            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(needsRefresh.Count == 1
                ? $"1 game needs refresh ({needsRefresh[0]}). Click Refresh Games to repair."
                : $"{needsRefresh.Count} games need refresh ({string.Join(", ", needsRefresh)}). Click Refresh Games to repair.");
        }

        return sb.ToString();
    }

    private static void TryDeleteFileSystemEntry(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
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

    public static bool TryParse(ReadOnlySpan<byte> utf8Json, out HubStateData state)
    {
        state = new HubStateData();
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json.Slice(3);
        }

        if (utf8Json.IsEmpty)
        {
            return false;
        }

        try
        {
            var result = new HubStateData();
            var reader = new Utf8JsonReader(utf8Json, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("schemaVersion"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int sv))
                    {
                        result.SchemaVersion = sv;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("lastRefreshUtc"u8))
                {
                    reader.Read();
                    result.LastRefreshUtc = ReadStringOrSkip(ref reader, string.Empty, trim: false);
                }
                else if (reader.ValueTextEquals("catalogUrl"u8))
                {
                    reader.Read();
                    result.CatalogUrl = ReadStringOrSkip(ref reader, HubVersion.DefaultCatalogUrl, trim: false);
                }
                else if (reader.ValueTextEquals("games"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType == JsonTokenType.StartObject)
                            {
                                InstalledGameRecord rec = ParseGameRecord(ref reader);
                                if (!string.IsNullOrWhiteSpace(rec.Id))
                                {
                                    result.Games.Add(rec);
                                }
                            }
                            else
                            {
                                reader.Skip();
                            }
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            state = result;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static InstalledGameRecord ParseGameRecord(ref Utf8JsonReader reader)
    {
        var rec = new InstalledGameRecord();
        List<string>? tags = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("id"u8))
            {
                reader.Read();
                rec.Id = ReadStringOrSkip(ref reader, string.Empty, trim: true);
            }
            else if (reader.ValueTextEquals("name"u8))
            {
                reader.Read();
                rec.Name = ReadStringOrSkip(ref reader, string.Empty, trim: true);
            }
            else if (reader.ValueTextEquals("version"u8))
            {
                reader.Read();
                rec.Version = ReadStringOrSkip(ref reader, string.Empty, trim: true);
            }
            else if (reader.ValueTextEquals("description"u8))
            {
                reader.Read();
                rec.Description = ReadStringOrSkip(ref reader, string.Empty, trim: true);
            }
            else if (reader.ValueTextEquals("entryType"u8))
            {
                reader.Read();
                rec.EntryType = ReadStringOrSkip(ref reader, string.Empty, trim: true);
            }
            else if (reader.ValueTextEquals("entryDll"u8))
            {
                reader.Read();
                rec.EntryDll = ReadStringOrSkip(ref reader, string.Empty, trim: true);
            }
            else if (reader.ValueTextEquals("entryDllSizeBytes"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long v))
                {
                    rec.EntryDllSizeBytes = v;
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("gameJsonSizeBytes"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long v))
                {
                    rec.GameJsonSizeBytes = v;
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("installedSha256"u8))
            {
                reader.Read();
                rec.InstalledSha256 = ReadStringOrSkip(ref reader, string.Empty, trim: true).ToLowerInvariant();
            }
            else if (reader.ValueTextEquals("minHubVersion"u8))
            {
                reader.Read();
                rec.MinHubVersion = ReadStringOrSkip(ref reader, "0.1.0", trim: true);
            }
            else if (reader.ValueTextEquals("author"u8))
            {
                reader.Read();
                rec.Author = ReadStringOrSkip(ref reader, string.Empty, trim: true);
            }
            else if (reader.ValueTextEquals("thumbnailPath"u8))
            {
                reader.Read();
                rec.ThumbnailPath = ReadStringOrSkip(ref reader, string.Empty, trim: true);
            }
            else if (reader.ValueTextEquals("status"u8))
            {
                reader.Read();
                string s = ReadStringOrSkip(ref reader, string.Empty, trim: false);
                rec.Status = s switch
                {
                    "NeedsRefresh" => InstalledGameStatus.NeedsRefresh,
                    "Missing" => InstalledGameStatus.Missing,
                    _ => InstalledGameStatus.Healthy,
                };
            }
            else if (reader.ValueTextEquals("installedAtUtc"u8))
            {
                reader.Read();
                rec.InstalledAtUtc = ReadStringOrSkip(ref reader, string.Empty, trim: false);
            }
            else if (reader.ValueTextEquals("lastCheckedUtc"u8))
            {
                reader.Read();
                rec.LastCheckedUtc = ReadStringOrSkip(ref reader, string.Empty, trim: false);
            }
            else if (reader.ValueTextEquals("tags"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    tags ??= new List<string>(4);
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            string? t = reader.GetString();
                            if (!string.IsNullOrWhiteSpace(t))
                            {
                                tags.Add(t.Trim());
                            }
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("expectedBpacks"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType == JsonTokenType.StartObject)
                        {
                            rec.ExpectedBpacks.Add(ParseExpectedFile(ref reader));
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        if (tags != null)
        {
            rec.Tags = tags.ToArray();
        }

        return rec;
    }

    private static ExpectedFileRecord ParseExpectedFile(ref Utf8JsonReader reader)
    {
        var file = new ExpectedFileRecord();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("relativePath"u8))
            {
                reader.Read();
                file.RelativePath = ReadStringOrSkip(ref reader, string.Empty, trim: true);
            }
            else if (reader.ValueTextEquals("sizeBytes"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long sz))
                {
                    file.SizeBytes = sz;
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return file;
    }

    private static string ReadStringOrSkip(ref Utf8JsonReader reader, string fallback, bool trim)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string value = reader.GetString() ?? fallback;
            return trim ? value.Trim() : value;
        }

        reader.Skip();
        return fallback;
    }

    public static void WriteTo(Utf8JsonWriter writer, HubStateData state)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(state);

        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion"u8, state.SchemaVersion > 0 ? state.SchemaVersion : HubStateData.CurrentSchemaVersion);
        writer.WriteString("lastRefreshUtc"u8, state.LastRefreshUtc ?? string.Empty);
        writer.WriteString("catalogUrl"u8, state.CatalogUrl ?? HubVersion.DefaultCatalogUrl);

        writer.WriteStartArray("games"u8);
        for (int i = 0; i < state.Games.Count; i++)
        {
            InstalledGameRecord g = state.Games[i];
            writer.WriteStartObject();
            writer.WriteString("id"u8, g.Id);
            writer.WriteString("name"u8, g.Name);
            writer.WriteString("version"u8, g.Version);
            writer.WriteString("description"u8, g.Description ?? string.Empty);
            writer.WriteString("entryType"u8, g.EntryType ?? string.Empty);
            writer.WriteString("entryDll"u8, g.EntryDll ?? string.Empty);
            writer.WriteNumber("entryDllSizeBytes"u8, g.EntryDllSizeBytes);
            writer.WriteNumber("gameJsonSizeBytes"u8, g.GameJsonSizeBytes);
            writer.WriteString("installedSha256"u8, g.InstalledSha256 ?? string.Empty);
            writer.WriteString("minHubVersion"u8, g.MinHubVersion ?? "0.1.0");
            writer.WriteString("author"u8, g.Author ?? string.Empty);
            writer.WriteString("thumbnailPath"u8, g.ThumbnailPath ?? string.Empty);
            writer.WriteString("status"u8, g.Status switch
            {
                InstalledGameStatus.NeedsRefresh => "NeedsRefresh",
                InstalledGameStatus.Missing => "Missing",
                _ => "Healthy",
            });
            writer.WriteString("installedAtUtc"u8, g.InstalledAtUtc ?? string.Empty);
            writer.WriteString("lastCheckedUtc"u8, g.LastCheckedUtc ?? string.Empty);

            writer.WriteStartArray("tags"u8);
            if (g.Tags != null)
            {
                for (int t = 0; t < g.Tags.Length; t++)
                {
                    writer.WriteStringValue(g.Tags[t]);
                }
            }

            writer.WriteEndArray();

            writer.WriteStartArray("expectedBpacks"u8);
            if (g.ExpectedBpacks != null)
            {
                for (int b = 0; b < g.ExpectedBpacks.Count; b++)
                {
                    writer.WriteStartObject();
                    writer.WriteString("relativePath"u8, g.ExpectedBpacks[b].RelativePath);
                    writer.WriteNumber("sizeBytes"u8, g.ExpectedBpacks[b].SizeBytes);
                    writer.WriteEndObject();
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
