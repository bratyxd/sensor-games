using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using SensorGame.Sdk.Contracts;
using SensorHub.Core;
using Xunit;

namespace SensorHub.Tests;

public sealed class FastStartupCheckTests : IDisposable
{
    private readonly string _tempRoot;

    public FastStartupCheckTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SensorHubTests_Startup_" + Guid.NewGuid().ToString("N"));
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
    public void HealthyStartup_CompletesUnder10Ms_WithoutNetworkOrSha256Hashing()
    {
        // Warmup JIT once on an empty folder so timing measures steady-state startup check (not first-time JIT)
        string warmupDir = Path.Combine(_tempRoot, "warmup");
        Directory.CreateDirectory(warmupDir);
        _ = HubStateStorage.RunFastStartupCheck(warmupDir, out _);

        string dataDir = Path.Combine(_tempRoot, "healthy");
        var state = new HubStateData
        {
            LastRefreshUtc = DateTime.UtcNow.ToString("O"),
            // Unreachable non-routable URL proves RunFastStartupCheck makes ZERO network calls!
            CatalogUrl = "http://192.0.2.1:1/manifest.json",
        };

        // Install 3 healthy games, including an 8 MB .bpack file — if startup hashed .bpack it would take >>10ms!
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "alpha-wall", bpackBytes: 8 * 1024 * 1024));
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "beta-wall", bpackBytes: 2 * 1024 * 1024));
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "gamma-wall", bpackBytes: 1 * 1024 * 1024));
        Assert.True(HubStateStorage.SaveAtomic(dataDir, state));

        StartupCheckReport report = HubStateStorage.RunFastStartupCheck(dataDir, out HubStateData loaded);

        Assert.False(report.RecoveredFromCrash);
        Assert.False(report.RestoredFromBackupState);
        Assert.Equal(3, report.TotalGames);
        Assert.Equal(3, report.HealthyGames);
        Assert.Empty(report.GamesNeedingRefresh);
        Assert.False(report.HasBanner);
        Assert.All(loaded.Games, g => Assert.Equal(InstalledGameStatus.Healthy, g.Status));
        Assert.True(
            report.ElapsedMs < 10.0,
            $"Fast startup check took {report.ElapsedMs:F3} ms (expected < 10 ms).");
    }

    [Fact]
    public void InterruptedRefresh_RestoresOldBackup_CleansArtifacts_MarksOnlyAffectedGame()
    {
        string dataDir = Path.Combine(_tempRoot, "crash_recovery");
        var state = new HubStateData();
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "untouched-game", bpackBytes: 4096));
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "interrupted-game", bpackBytes: 4096));
        Assert.True(HubStateStorage.SaveAtomic(dataDir, state));

        // Simulate crash mid-swap: refresh.lock present, target moved to .old, partial _staging and _tmp left behind
        HubStateStorage.WriteRefreshLock(dataDir);
        string interruptedDir = HubStateStorage.GetGameDir(dataDir, "interrupted-game");
        string oldDir = interruptedDir + HubStateStorage.OldSuffix;
        Directory.Move(interruptedDir, oldDir);

        string stagingDir = Path.Combine(HubStateStorage.GetStagingDir(dataDir), "interrupted-game");
        Directory.CreateDirectory(stagingDir);
        File.WriteAllText(Path.Combine(stagingDir, "partial.bin"), "corrupt-half-extract");

        string tmpDir = HubStateStorage.GetTmpDir(dataDir);
        Directory.CreateDirectory(tmpDir);
        File.WriteAllText(Path.Combine(tmpDir, "interrupted-game.zip.tmp"), "partial-zip");

        StartupCheckReport report = HubStateStorage.RunFastStartupCheck(dataDir, out HubStateData recovered);

        Assert.True(report.RecoveredFromCrash);
        Assert.False(File.Exists(HubStateStorage.GetRefreshLockPath(dataDir)));
        Assert.False(Directory.Exists(oldDir));
        Assert.True(Directory.Exists(interruptedDir));
        Assert.True(File.Exists(Path.Combine(interruptedDir, "game.json")));
        Assert.Empty(Directory.GetFileSystemEntries(HubStateStorage.GetStagingDir(dataDir)));
        Assert.Empty(Directory.GetFileSystemEntries(tmpDir));

        Assert.Contains("interrupted-game", report.RestoredBackupGames);
        Assert.Contains("interrupted-game", report.GamesNeedingRefresh);
        Assert.DoesNotContain("untouched-game", report.GamesNeedingRefresh);
        Assert.Equal(1, report.HealthyGames);
        Assert.True(report.HasBanner);
        Assert.Contains("interrupted-game", report.SummaryBanner, StringComparison.OrdinalIgnoreCase);

        InstalledGameRecord? untouched = recovered.FindGame("untouched-game");
        InstalledGameRecord? interrupted = recovered.FindGame("interrupted-game");
        Assert.NotNull(untouched);
        Assert.NotNull(interrupted);
        Assert.Equal(InstalledGameStatus.Healthy, untouched!.Status);
        Assert.Equal(InstalledGameStatus.NeedsRefresh, interrupted!.Status);
    }

    [Fact]
    public void MissingOrTruncatedDllAndBpack_DetectedWithoutHashingHealthyGames()
    {
        string dataDir = Path.Combine(_tempRoot, "truncated_files");
        var state = new HubStateData();
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "good-game", bpackBytes: 2 * 1024 * 1024));
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "bad-dll-game", bpackBytes: 4096));
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "bad-bpack-game", bpackBytes: 4096));
        Assert.True(HubStateStorage.SaveAtomic(dataDir, state));

        // Truncate entry DLL in bad-dll-game
        string badDllPath = Path.Combine(HubStateStorage.GetGameDir(dataDir, "bad-dll-game"), "bad-dll-game.dll");
        File.WriteAllBytes(badDllPath, new byte[] { 1, 2, 3 });

        // Delete .bpack in bad-bpack-game
        string badBpackPath = Path.Combine(HubStateStorage.GetGameDir(dataDir, "bad-bpack-game"), "bundles", "common.bpack");
        File.Delete(badBpackPath);

        StartupCheckReport report = HubStateStorage.RunFastStartupCheck(dataDir, out HubStateData checkedState);

        Assert.False(report.RecoveredFromCrash);
        Assert.Equal(1, report.HealthyGames);
        Assert.Contains("bad-dll-game", report.GamesNeedingRefresh);
        Assert.Contains("bad-bpack-game", report.GamesNeedingRefresh);
        Assert.DoesNotContain("good-game", report.GamesNeedingRefresh);
        Assert.Equal(InstalledGameStatus.Healthy, checkedState.FindGame("good-game")!.Status);
        Assert.Equal(InstalledGameStatus.NeedsRefresh, checkedState.FindGame("bad-dll-game")!.Status);
        Assert.Equal(InstalledGameStatus.NeedsRefresh, checkedState.FindGame("bad-bpack-game")!.Status);
    }

    [Fact]
    public void CorruptStateJson_FallsBackToBackupFile()
    {
        string dataDir = Path.Combine(_tempRoot, "bak_fallback");
        var state = new HubStateData();
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "bak-game", bpackBytes: 1024));

        // Save twice so File.Replace populates hub_state.json.bak
        Assert.True(HubStateStorage.SaveAtomic(dataDir, state));
        state.LastRefreshUtc = "2026-12-29T00:00:00Z";
        Assert.True(HubStateStorage.SaveAtomic(dataDir, state));

        // Corrupt primary state file
        File.WriteAllText(HubStateStorage.GetStatePath(dataDir), "{ not valid json !!!");

        StartupCheckReport report = HubStateStorage.RunFastStartupCheck(dataDir, out HubStateData recovered);

        Assert.True(report.RestoredFromBackupState);
        Assert.Single(recovered.Games);
        Assert.Equal("bak-game", recovered.Games[0].Id);
        Assert.Equal(InstalledGameStatus.Healthy, recovered.Games[0].Status);
    }

    [Fact]
    public void HubSettings_PersistsAtomically_AndResolvesOverrides()
    {
        string dataDir = Path.Combine(_tempRoot, "settings");
        var settings = new HubSettings
        {
            MouseCursorVisible = true,
            MouseTestClickEnabled = false,
            SoundEnabled = false,
            MasterVolume = 0.42f,
            DisplayIndex = 1,
            BorderlessFullscreen = false,
            DebugOverlayEnabled = true,
            ShowCrosshairs = true,
            CatalogUrl = "https://example.invalid/manifest.json",
            FeedbackEndpointUrl = "https://feedback.example.invalid",
        };

        Assert.True(HubSettingsStorage.SaveAtomic(dataDir, settings));
        Assert.True(HubSettingsStorage.SaveAtomic(dataDir, settings)); // creates .bak

        HubSettings loaded = HubSettingsStorage.LoadOrDefault(dataDir);
        Assert.True(loaded.MouseCursorVisible);
        Assert.False(loaded.MouseTestClickEnabled);
        Assert.False(loaded.SoundEnabled);
        Assert.Equal(0.42f, loaded.MasterVolume, precision: 3);
        Assert.Equal(1, loaded.DisplayIndex);
        Assert.False(loaded.BorderlessFullscreen);
        Assert.True(loaded.DebugOverlayEnabled);
        Assert.True(loaded.ShowCrosshairs);
        Assert.Equal("https://example.invalid/manifest.json", loaded.CatalogUrl);
        Assert.Equal("https://feedback.example.invalid", loaded.ResolveFeedbackEndpointUrl());
        Assert.Equal("https://cli-override.example.invalid", loaded.ResolveFeedbackEndpointUrl("https://cli-override.example.invalid"));

        // Corrupt primary settings -> verify .bak recovery
        File.WriteAllText(HubSettingsStorage.GetSettingsPath(dataDir), "corrupted!");
        HubSettings fromBak = HubSettingsStorage.LoadOrDefault(dataDir);
        Assert.Equal(1, fromBak.DisplayIndex);
        Assert.Equal(0.42f, fromBak.MasterVolume, precision: 3);
    }

    [Fact]
    public void PruneOldLogFiles_DeletesExpiredRotatedLogs_KeepsRecentAndActiveEngineLog_AndRunsUnder10Ms()
    {
        // Warmup JIT once so timing measures steady-state pruning speed
        string warmupLogs = Path.Combine(_tempRoot, "warmup_logs");
        Directory.CreateDirectory(warmupLogs);
        _ = HubStateStorage.PruneOldLogFiles(warmupLogs);

        string dataDir = Path.Combine(_tempRoot, "log_retention");
        string logsDir = HubStateStorage.GetLogsDir(dataDir);
        string nestedDir = Path.Combine(logsDir, "archive");
        Directory.CreateDirectory(nestedDir);

        DateTime fixedNowUtc = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

        string expiredDatedLog = Path.Combine(logsDir, "engine.2026-10-01.log");
        string expiredRotatedLog = Path.Combine(logsDir, "engine.log.2026-09-15");
        string expiredTxtLog = Path.Combine(logsDir, "crash-dump.txt");
        string recentLog = Path.Combine(logsDir, "engine.2026-10-17.log");
        string activeEngineLog = Path.Combine(logsDir, "engine.log");
        string nonLogFile = Path.Combine(logsDir, "keep-me.json");
        string nestedExpiredLog = Path.Combine(nestedDir, "engine.2026-09-01.log");

        File.WriteAllText(expiredDatedLog, "old dated log");
        File.WriteAllText(expiredRotatedLog, "old rotated log");
        File.WriteAllText(expiredTxtLog, "old txt log");
        File.WriteAllText(recentLog, "recent log");
        File.WriteAllText(activeEngineLog, "active engine log");
        File.WriteAllText(nonLogFile, "{}");
        File.WriteAllText(nestedExpiredLog, "nested log must not be touched");

        File.SetLastWriteTimeUtc(expiredDatedLog, fixedNowUtc.AddDays(-31));
        File.SetLastWriteTimeUtc(expiredRotatedLog, fixedNowUtc.AddDays(-45));
        File.SetLastWriteTimeUtc(expiredTxtLog, fixedNowUtc.AddDays(-35));
        File.SetLastWriteTimeUtc(recentLog, fixedNowUtc.AddDays(-15));
        File.SetLastWriteTimeUtc(activeEngineLog, fixedNowUtc.AddDays(-90));
        File.SetLastWriteTimeUtc(nonLogFile, fixedNowUtc.AddDays(-90));
        File.SetLastWriteTimeUtc(nestedExpiredLog, fixedNowUtc.AddDays(-90));

        var sw = Stopwatch.StartNew();
        int pruned = HubStateStorage.PruneOldLogFiles(logsDir, maxAgeDays: 30, utcNow: fixedNowUtc);
        sw.Stop();

        Assert.Equal(3, pruned);
        Assert.True(sw.Elapsed.TotalMilliseconds < 10.0,
            $"PruneOldLogFiles took {sw.Elapsed.TotalMilliseconds:F3} ms (expected < 10 ms).");

        Assert.False(File.Exists(expiredDatedLog));
        Assert.False(File.Exists(expiredRotatedLog));
        Assert.False(File.Exists(expiredTxtLog));

        Assert.True(File.Exists(recentLog));
        Assert.True(File.Exists(activeEngineLog));
        Assert.True(File.Exists(nonLogFile));
        Assert.True(File.Exists(nestedExpiredLog));

        // Verify locked expired log file does not throw
        string lockedOldLog = Path.Combine(logsDir, "locked.2026-09-01.log");
        File.WriteAllText(lockedOldLog, "locked");
        File.SetLastWriteTimeUtc(lockedOldLog, fixedNowUtc.AddDays(-40));
        using (var exclusiveLock = new FileStream(lockedOldLog, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            int lockedPruned = HubStateStorage.PruneOldLogFiles(logsDir, maxAgeDays: 30, utcNow: fixedNowUtc);
            Assert.Equal(0, lockedPruned);
        }

        Assert.True(File.Exists(lockedOldLog));
        File.Delete(lockedOldLog);

        // Verify RunFastStartupCheck automatically runs 30-day log pruning and reports count in StartupCheckReport
        File.SetLastWriteTimeUtc(recentLog, DateTime.UtcNow.AddDays(-15));
        string startupExpiredLog = Path.Combine(logsDir, "engine.2026-10-01.log");
        File.WriteAllText(startupExpiredLog, "expired for startup check");
        File.SetLastWriteTimeUtc(startupExpiredLog, DateTime.UtcNow.AddDays(-31));

        StartupCheckReport report = HubStateStorage.RunFastStartupCheck(dataDir, out _);

        Assert.Equal(1, report.PrunedLogFiles);
        Assert.False(File.Exists(startupExpiredLog));
        Assert.True(File.Exists(recentLog));
        Assert.True(File.Exists(activeEngineLog));
        Assert.False(report.RecoveredFromCrash);
        Assert.False(report.HasBanner);
        Assert.Contains("\"prunedLogFiles\": 1", report.ToJson(), StringComparison.Ordinal);
        Assert.True(report.ElapsedMs < 10.0,
            $"RunFastStartupCheck with log pruning took {report.ElapsedMs:F3} ms (expected < 10 ms).");
    }

    [Fact]
    public void Core5_StaleOldGuidBackupWithNoRefreshLock_CleanedSilentlyWithoutDemotingHealthyGame()
    {
        string dataDir = Path.Combine(_tempRoot, "core5_stale_old");
        var state = new HubStateData();
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "healthy-game", bpackBytes: 4096));
        Assert.True(HubStateStorage.SaveAtomic(dataDir, state));

        // Simulate leftover <slug>.old.<guid8> and legacy <slug>.old left behind by transient AV lock AFTER clean refresh (NO refresh.lock)
        string gameDir = HubStateStorage.GetGameDir(dataDir, "healthy-game");
        string staleUniqueOld = gameDir + HubStateStorage.OldSuffix + ".a1b2c3d4";
        string staleLegacyOld = gameDir + HubStateStorage.OldSuffix;
        Directory.CreateDirectory(staleUniqueOld);
        File.WriteAllText(Path.Combine(staleUniqueOld, "old.bin"), "stale1");
        Directory.CreateDirectory(staleLegacyOld);
        File.WriteAllText(Path.Combine(staleLegacyOld, "old.bin"), "stale2");

        Assert.False(File.Exists(HubStateStorage.GetRefreshLockPath(dataDir)));

        StartupCheckReport report = HubStateStorage.RunFastStartupCheck(dataDir, out HubStateData loaded);

        Assert.False(report.RecoveredFromCrash);
        Assert.False(report.HasBanner);
        Assert.Equal(1, report.HealthyGames);
        Assert.Empty(report.GamesNeedingRefresh);
        Assert.Equal(InstalledGameStatus.Healthy, loaded.FindGame("healthy-game")!.Status);
        Assert.False(Directory.Exists(staleUniqueOld));
        Assert.False(Directory.Exists(staleLegacyOld));
        Assert.Contains("healthy-game.old.a1b2c3d4", report.CleanedTempArtifacts);

        // Conversely, if primary game dir is MISSING and <slug>.old.<guid8> exists, crash recovery MUST restore it!
        string missingDir = Path.Combine(_tempRoot, "core5_restore_guid");
        var state2 = new HubStateData();
        state2.Games.Add(CreateHealthyInstalledGame(missingDir, "crashed-game", bpackBytes: 2048));
        Assert.True(HubStateStorage.SaveAtomic(missingDir, state2));

        string crashedGameDir = HubStateStorage.GetGameDir(missingDir, "crashed-game");
        string uniqueBackupDir = crashedGameDir + HubStateStorage.OldSuffix + ".deadbeef";
        Directory.Move(crashedGameDir, uniqueBackupDir);

        StartupCheckReport r2 = HubStateStorage.RunFastStartupCheck(missingDir, out HubStateData recovered2);
        Assert.True(r2.RecoveredFromCrash);
        Assert.True(Directory.Exists(crashedGameDir));
        Assert.False(Directory.Exists(uniqueBackupDir));
        Assert.Contains("crashed-game", r2.RestoredBackupGames);
        Assert.Equal(InstalledGameStatus.NeedsRefresh, recovered2.FindGame("crashed-game")!.Status);
    }

    [Fact]
    public void Core6_BackupPreservedOnCorruptPrimary_EmptyEntryDllRejected_NonStringJsonFieldsSkipped()
    {
        // 1. Good .bak must NOT be overwritten with corrupt primary hub_state.json during backup recovery!
        string dataDir = Path.Combine(_tempRoot, "core6_bak_preserve");
        var state = new HubStateData();
        state.Games.Add(CreateHealthyInstalledGame(dataDir, "preserved-game", bpackBytes: 1024));
        Assert.True(HubStateStorage.SaveAtomic(dataDir, state));
        state.LastRefreshUtc = "2026-12-29T01:00:00Z";
        Assert.True(HubStateStorage.SaveAtomic(dataDir, state)); // populates hub_state.json.bak

        string primaryPath = HubStateStorage.GetStatePath(dataDir);
        string bakPath = primaryPath + ".bak";
        Assert.True(File.Exists(bakPath));

        File.WriteAllText(primaryPath, "{ CORRUPT PRIMARY !!!");

        StartupCheckReport report = HubStateStorage.RunFastStartupCheck(dataDir, out HubStateData recovered);
        Assert.True(report.RestoredFromBackupState);
        Assert.Single(recovered.Games);

        // Both primary AND .bak MUST now parse cleanly as valid state (never corrupt bytes in .bak!)
        Assert.True(HubStateStorage.TryLoadFile(primaryPath, out HubStateData primaryAfter));
        Assert.Single(primaryAfter.Games);
        Assert.True(HubStateStorage.TryLoadFile(bakPath, out HubStateData bakAfter));
        Assert.Single(bakAfter.Games);
        Assert.Equal("preserved-game", bakAfter.Games[0].Id);

        // 2. Empty/whitespace EntryDll MUST fail lightweight check -> NeedsRefresh
        string emptyDllDir = Path.Combine(_tempRoot, "core6_empty_entrydll");
        InstalledGameRecord recWithEmptyDll = CreateHealthyInstalledGame(emptyDllDir, "nodll-game", bpackBytes: 512);
        recWithEmptyDll.EntryDll = "   ";
        Assert.False(HubStateStorage.CheckGameFilesLightweight(HubStateStorage.GetGamesRootDir(emptyDllDir), recWithEmptyDll));

        var emptyDllState = new HubStateData();
        emptyDllState.Games.Add(recWithEmptyDll);
        Assert.True(HubStateStorage.SaveAtomic(emptyDllDir, emptyDllState));
        StartupCheckReport emptyDllReport = HubStateStorage.RunFastStartupCheck(emptyDllDir, out HubStateData checkedEmpty);
        Assert.Contains("nodll-game", emptyDllReport.GamesNeedingRefresh);
        Assert.Equal(InstalledGameStatus.NeedsRefresh, checkedEmpty.FindGame("nodll-game")!.Status);

        // 3. Non-string values on string properties MUST be skipped cleanly without truncating subsequent fields!
        byte[] stateJson = Encoding.UTF8.GetBytes(
            """{"schemaVersion":1,"lastRefreshUtc":{"nested":"obj"},"catalogUrl":["arr"],"games":[{"id":"alpha","name":"Alpha","version":{"bad":1},"entryDll":"alpha.dll","status":123}]}""");
        Assert.True(HubStateStorage.TryParse(stateJson, out HubStateData parsedState));
        Assert.Single(parsedState.Games);
        Assert.Equal("alpha", parsedState.Games[0].Id);
        Assert.Equal("alpha.dll", parsedState.Games[0].EntryDll);

        string validSha = new string('a', 64);
        byte[] catalogJson = Encoding.UTF8.GetBytes(
            $$"""{"schemaVersion":1,"generatedAt":{"bad":true},"hub":{"latestVersion":{"nested":1},"downloadUrl":"https://example.invalid/hub"},"games":[{"id":"alpha","name":"Alpha","version":"1.0.0","description":{"bad":2},"sha256":"{{validSha}}","downloadUrl":"/zips/alpha.zip"}]}""");
        Assert.True(CatalogManifest.TryParse(catalogJson, out CatalogManifest parsedManifest, out string catErr), catErr);
        Assert.NotNull(parsedManifest.Hub);
        Assert.Equal("https://example.invalid/hub", parsedManifest.Hub!.DownloadUrl);
        Assert.Single(parsedManifest.Games);
        Assert.Equal("alpha", parsedManifest.Games[0].Id);

        byte[] settingsJson = Encoding.UTF8.GetBytes(
            """{"schemaVersion":1,"catalogUrl":{"nested":"bad","masterVolume":0.1},"masterVolume":0.75,"displayIndex":2,"feedbackAppId":[1,2,3]}""");
        Assert.True(HubSettingsStorage.TryParse(settingsJson, out HubSettings parsedSettings));
        Assert.Equal(0.75f, parsedSettings.MasterVolume, precision: 3);
        Assert.Equal(2, parsedSettings.DisplayIndex);
        Assert.Equal(HubVersion.DefaultCatalogUrl, parsedSettings.CatalogUrl);
        Assert.Equal(string.Empty, parsedSettings.FeedbackAppId);
    }

    private static InstalledGameRecord CreateHealthyInstalledGame(string dataDir, string gameId, int bpackBytes)
    {
        string gameDir = HubStateStorage.GetGameDir(dataDir, gameId);
        string bundlesDir = Path.Combine(gameDir, "bundles");
        Directory.CreateDirectory(bundlesDir);

        var manifest = new SensorGameManifest
        {
            Id = gameId,
            Name = $"Game {gameId}",
            Version = "1.0.0",
            Description = "Synthetic test sensor game.",
            EntryType = $"TestGame.Plugin, {gameId}",
            MinHubVersion = "0.1.0",
        };
        string manifestPath = Path.Combine(gameDir, "game.json");
        SensorGameManifest.SaveToFile(manifestPath, manifest);

        string dllPath = Path.Combine(gameDir, $"{gameId}.dll");
        byte[] dllPayload = Encoding.UTF8.GetBytes($"DUMMY_DLL_CONTENT_FOR_{gameId}_V1");
        File.WriteAllBytes(dllPath, dllPayload);

        string bpackPath = Path.Combine(bundlesDir, "common.bpack");
        using (var fs = new FileStream(bpackPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(bpackBytes);
        }

        return new InstalledGameRecord
        {
            Id = gameId,
            Name = manifest.Name,
            Version = manifest.Version,
            Description = manifest.Description,
            EntryType = manifest.EntryType,
            EntryDll = $"{gameId}.dll",
            EntryDllSizeBytes = dllPayload.Length,
            GameJsonSizeBytes = new FileInfo(manifestPath).Length,
            InstalledSha256 = new string('a', 64),
            MinHubVersion = "0.1.0",
            Status = InstalledGameStatus.Healthy,
            ExpectedBpacks = new List<ExpectedFileRecord>
            {
                new ExpectedFileRecord { RelativePath = "bundles/common.bpack", SizeBytes = bpackBytes },
            },
        };
    }
}
