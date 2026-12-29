using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using BringEngine.Assets.Bundles;
using BringEngine.Audio;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using BringEngine.Core.Threading;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Simulation.Scenes;
using BringEngine.Simulation.World;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Wall;

namespace SensorHub.Core;

/// <summary>
/// In-process collectible <see cref="AssemblyLoadContext"/> plugin host for <see cref="ISensorGamePlugin"/> games.
/// Follows BringEditor's shadow-copy + shared-host-assembly pattern so game DLLs can be updated on Windows without file locks,
/// isolates per-game <see cref="SceneManager"/> / <see cref="BundleManager"/> / <see cref="GameAllocators"/> inside a dedicated
/// per-game <see cref="LinearArena"/>, and tears down cleanly at the Main-Thread quiescent barrier with zero native memory leaks.
/// </summary>
public sealed unsafe class GamePluginHost : IDisposable
{
    private const nuint GameHostArenaBytes = 1024 * 1024;
    private const nuint GamePersistentBytes = 2 * 1024 * 1024;
    private const nuint GameLevelBytes = 4 * 1024 * 1024;
    private const nuint GameFrameBytes = 1024 * 1024;

    private static readonly HashSet<string> s_sharedHostAssemblies = new(StringComparer.OrdinalIgnoreCase)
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

    private static readonly HashSet<string> s_shadowSkipExactStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "BringEngine",
        "SensorGame.Sdk",
        "SensorHub",
        "SDL3-CS",
        "SDL3",
        "libSDL3",
        "SDL3_shadercross",
        "libSDL3_shadercross",
        "dxcompiler",
        "dxil",
        "spirv-cross-c-shared",
        "StbImageSharp",
        "StbTrueTypeSharp",
        "StbImageWriteSharp",
        "NVorbis",
        "System.IO.Ports",
    };

    private sealed class GameAssemblyLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver? _resolver;
        private readonly string _shadowDir;

        public GameAssemblyLoadContext(string name, string shadowDllPath, string shadowDir)
            : base(name, isCollectible: true)
        {
            _shadowDir = shadowDir;
            try
            {
                _resolver = new AssemblyDependencyResolver(shadowDllPath);
            }
            catch
            {
                _resolver = null;
            }
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? simpleName = assemblyName.Name;
            if (string.IsNullOrEmpty(simpleName))
            {
                return null;
            }

            if (s_sharedHostAssemblies.Contains(simpleName))
            {
                return null;
            }

            if (simpleName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                simpleName.Equals("System", StringComparison.OrdinalIgnoreCase) ||
                simpleName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                simpleName.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
                simpleName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string shadowCandidate = Path.Combine(_shadowDir, simpleName + ".dll");
            if (File.Exists(shadowCandidate))
            {
                return LoadFromAssemblyPath(shadowCandidate);
            }

            string? resolvedPath = _resolver?.ResolveAssemblyToPath(assemblyName);
            if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
            {
                return LoadFromAssemblyPath(resolvedPath);
            }

            return null;
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            string? resolvedPath = _resolver?.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
            {
                return LoadUnmanagedDllFromPath(resolvedPath);
            }

            return nint.Zero;
        }
    }

    private readonly string _shadowRootDir;
    private readonly List<WeakReference> _unloadingContexts = new();
    private readonly List<string> _shadowDirsPendingCleanup = new();

    private GameAssemblyLoadContext? _activeAlc;
    private ISensorGamePlugin? _activePlugin;
    private SensorGameManifest? _activeManifest;
    private string _activeGameRootDir = string.Empty;
    private string _activeShadowDir = string.Empty;

    // Dedicated per-game native containers allocated on Load and freed on Unload
    private LinearArena _gameHostArena;
    private byte _hasGameHostArena;
    private SceneManager* _gameScenes;
    private BundleManager* _gameBundles;
    private GameAllocators* _gameAllocators;
    private byte* _returnToHubFlag;

    private bool _isFaulted;
    private string _lastError = string.Empty;
    private bool _prunedStaleShadows;
    private bool _disposed;

    public GamePluginHost(string dataDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        _shadowRootDir = Path.Combine(dataDir, "shadow");
    }

    public bool HasActiveGame => _activePlugin != null;

    public bool IsFaulted => _isFaulted;

    public string LastError => _lastError;

    public SensorGameManifest? ActiveManifest => _activeManifest;

    public string ActiveGameRootDir => _activeGameRootDir;

    public SceneManager* ActiveScenes => _gameScenes;

    public BundleManager* ActiveBundles => _gameBundles;

    public GameAllocators* ActiveAllocators => _gameAllocators;

    public byte* ReturnToHubFlag => _returnToHubFlag;

    public bool IsReturnToHubRequested => _returnToHubFlag != null && *_returnToHubFlag != 0;

    public int LiveUnloadingContextCount
    {
        get
        {
            PruneDeadUnloadingReferences();
            return _unloadingContexts.Count;
        }
    }

    /// <summary>
    /// Loads a game plugin from <paramref name="gameRootDir"/> at the Main-Thread quiescent barrier,
    /// shadow-copying its DLLs into <c>&lt;dataDir&gt;\shadow\&lt;slug&gt;\&lt;guid&gt;\</c> and initializing
    /// its isolated <see cref="SceneManager"/>, <see cref="BundleManager"/>, and <see cref="GameAllocators"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool LoadGame(
        string gameRootDir,
        in SensorGameHostContext hostTemplate,
        EnginePipelineState* pipeline,
        out string error)
    {
        error = string.Empty;
        _isFaulted = false;
        _lastError = string.Empty;

        if (HasActiveGame)
        {
            UnloadActiveGame(in hostTemplate, pipeline);
        }

        if (string.IsNullOrWhiteSpace(gameRootDir) || !Directory.Exists(gameRootDir))
        {
            error = $"Game directory not found: '{gameRootDir}'.";
            _lastError = error;
            return false;
        }

        string fullGameDir = Path.GetFullPath(gameRootDir);
        string manifestPath = Path.Combine(fullGameDir, "game.json");
        if (!SensorGameManifest.TryLoadFromFile(manifestPath, out SensorGameManifest manifest, out string manifestErr))
        {
            error = $"Failed to load game manifest: {manifestErr}";
            _lastError = error;
            return false;
        }

        if (!HubVersion.IsVersionAtLeast(HubVersion.Current, manifest.MinHubVersion))
        {
            error = $"Game '{manifest.Name}' requires SensorHub v{manifest.MinHubVersion} or newer (current: v{HubVersion.Current}).";
            _lastError = error;
            return false;
        }

        if (!CatalogRefreshService.TryResolveEntryDllRelativePath(
                fullGameDir,
                manifest,
                out string entryDllRel,
                out _,
                allowBuildOutputFallback: true))
        {
            error = $"Could not locate entry DLL for '{manifest.Id}' (entryType='{manifest.EntryType}').";
            _lastError = error;
            return false;
        }

        string sourceDllPath = Path.Combine(fullGameDir, entryDllRel.Replace('/', Path.DirectorySeparatorChar));

        if (pipeline != null && hostTemplate.Gpu != null)
        {
            EnginePipelineSystem.FlushBeforeSceneTransition(pipeline, ref *hostTemplate.Gpu);
        }

        string shadowDir;
        string shadowDllPath;
        try
        {
            shadowDir = CreateShadowCopyDirectory(manifest.Id, sourceDllPath, out shadowDllPath);
        }
        catch (Exception ex)
        {
            error = $"Failed to shadow-copy plugin '{manifest.Id}': {ex.Message}";
            _lastError = error;
            return false;
        }

        GameAssemblyLoadContext? alc = null;
        bool initialized = false;

        try
        {
            string alcName = $"SensorGame_{manifest.Id}_{Guid.NewGuid():N}";
            alc = new GameAssemblyLoadContext(alcName, shadowDllPath, shadowDir);
            Assembly pluginAsm = alc.LoadFromAssemblyPath(shadowDllPath);

            ISensorGamePlugin? plugin = CreatePluginInstance(pluginAsm, manifest.EntryType, out string createErr);
            if (plugin == null)
            {
                error = createErr;
                _lastError = error;
                return false;
            }

            // Allocate dedicated per-game isolated native arenas & managers
            _gameHostArena = LinearArena.Create(GameHostArenaBytes, StringId.Hash($"GameHost_{manifest.Id}").Value);
            _hasGameHostArena = 1;

            _gameBundles = _gameHostArena.Alloc<BundleManager>(1, 64);
            *_gameBundles = BundleManager.Create(ref _gameHostArena, maxBundles: 32, log: hostTemplate.Log);

            _gameScenes = _gameHostArena.Alloc<SceneManager>(1, 64);
            *_gameScenes = SceneManager.Create(ref _gameHostArena, maxDefinitions: 32, maxActiveScenes: 16, log: hostTemplate.Log);

            _gameAllocators = _gameHostArena.Alloc<GameAllocators>(1, 64);
            *_gameAllocators = GameAllocators.Create(GamePersistentBytes, GameLevelBytes, GameFrameBytes);

            _returnToHubFlag = _gameHostArena.Alloc<byte>(1, 16);
            *_returnToHubFlag = 0;

            SensorGameHostContext initHost = BuildHostContext(in hostTemplate, fullGameDir);

            bool ok;
            try
            {
                ok = plugin.Initialize(in initHost, fullGameDir);
            }
            catch (Exception ex)
            {
                LogErrorSafe(hostTemplate.Log, $"Game '{manifest.Id}' threw during Initialize: {ex}");
                error = $"Game '{manifest.Name}' failed to initialize: {ex.Message}";
                _lastError = error;
                ok = false;
            }

            if (!ok)
            {
                if (string.IsNullOrEmpty(error))
                {
                    error = $"Game '{manifest.Name}' returned false from Initialize().";
                    _lastError = error;
                }

                // Cleanly roll back any partial scenes/bundles/allocations created during failed Initialize
                try
                {
                    plugin.Shutdown(in initHost);
                }
                catch
                {
                }

                TeardownPerGameNativeResources(in hostTemplate, pipeline);
                return false;
            }

            if (!initHost.IsHeadless && initHost.Gpu != null && initHost.World != null)
            {
                BatchRenderer.UploadPendingAssets(ref *initHost.Gpu, ref *initHost.World);
            }

            _activeAlc = alc;
            _activePlugin = plugin;
            _activeManifest = manifest;
            _activeGameRootDir = fullGameDir;
            _activeShadowDir = shadowDir;
            initialized = true;

            LogInfoSafe(hostTemplate.Log, $"Loaded game plugin '{manifest.Id}' v{manifest.Version} from '{fullGameDir}'.");
            return true;
        }
        catch (Exception ex)
        {
            LogErrorSafe(hostTemplate.Log, $"Failed loading game '{manifest.Id}': {ex}");
            error = $"Failed loading game '{manifest.Name}': {ex.Message}";
            _lastError = error;
            TeardownPerGameNativeResources(in hostTemplate, pipeline);
            return false;
        }
        finally
        {
            if (!initialized)
            {
                if (alc != null)
                {
                    _unloadingContexts.Add(new WeakReference(alc));
                    try
                    {
                        alc.Unload();
                    }
                    catch
                    {
                    }
                }

                _shadowDirsPendingCleanup.Add(shadowDir);
                TryCleanupPendingShadowDirs();
            }
        }
    }

    public SensorGameHostContext BuildHostContext(
        in SensorGameHostContext template,
        string? gameRootOverride = null)
    {
        SensorGameHostContext ctx = template;
        ctx.Scenes = _gameScenes;
        ctx.Bundles = _gameBundles;
        ctx.Allocators = _gameAllocators;
        ctx.ReturnToHubRequested = _returnToHubFlag;
        string root = gameRootOverride ?? _activeGameRootDir;
        ctx.GameRootDir = string.IsNullOrEmpty(root) ? default : FixedString256.From(root);
        return ctx;
    }

    public void StepFixed(in SensorGameFrameInput input, float dt, LogState* log = null)
    {
        ISensorGamePlugin? plugin = _activePlugin;
        if (plugin == null || _isFaulted)
        {
            return;
        }

        try
        {
            if (_gameAllocators != null)
            {
                _gameAllocators->BeginFrame();
            }

            plugin.StepFixed(in input, dt);
        }
        catch (Exception ex)
        {
            FaultActivePlugin("StepFixed", ex, log);
        }
    }

    public void ViewSync(in SensorGameHostContext host, float alpha)
    {
        ISensorGamePlugin? plugin = _activePlugin;
        if (plugin == null || _isFaulted)
        {
            return;
        }

        try
        {
            SensorGameHostContext fullHost = BuildHostContext(in host);
            plugin.ViewSync(in fullHost, alpha);
        }
        catch (Exception ex)
        {
            FaultActivePlugin("ViewSync", ex, host.Log);
        }
    }

    public void ExtractRender(in SensorGameHostContext host, float alpha)
    {
        ISensorGamePlugin? plugin = _activePlugin;
        if (plugin == null || _isFaulted)
        {
            return;
        }

        try
        {
            SensorGameHostContext fullHost = BuildHostContext(in host);
            plugin.ExtractRender(in fullHost, alpha);
        }
        catch (Exception ex)
        {
            FaultActivePlugin("ExtractRender", ex, host.Log);
        }
    }

    public void OnMainThreadSync(in SensorGameHostContext host)
    {
        ISensorGamePlugin? plugin = _activePlugin;
        if (plugin == null || _isFaulted)
        {
            return;
        }

        try
        {
            SensorGameHostContext fullHost = BuildHostContext(in host);
            plugin.OnMainThreadSync(in fullHost);
        }
        catch (Exception ex)
        {
            FaultActivePlugin("OnMainThreadSync", ex, host.Log);
        }
    }

    public bool TryGetMetric(ReadOnlySpan<char> field, out double value)
    {
        ISensorGamePlugin? plugin = _activePlugin;
        if (plugin == null || _isFaulted)
        {
            value = 0.0;
            return false;
        }

        try
        {
            return plugin.TryGetMetric(field, out value);
        }
        catch
        {
            value = 0.0;
            return false;
        }
    }

    public int WriteDiagnostics(Span<char> destination)
    {
        ISensorGamePlugin? plugin = _activePlugin;
        if (plugin == null)
        {
            return 0;
        }

        try
        {
            return plugin.WriteDiagnostics(destination);
        }
        catch
        {
            return 0;
        }
    }

    public ISensorGamePlugin? UnsafeGetPluginForPlaytest() => _activePlugin;

    /// <summary>
    /// Unloads the active game plugin strictly at the Main-Thread quiescent barrier:
    /// <c>FlushBeforeSceneTransition</c> -&gt; <c>plugin.Shutdown</c> -&gt; <c>SceneSystem.UnloadAllScenes</c> -&gt;
    /// <c>BundleSystem.UnloadAll</c> -&gt; <c>GpuSystem.FlushDeferredReleases</c> -&gt;
    /// dispose <see cref="GameAllocators"/> &amp; per-game arena -&gt; <c>alc.Unload()</c> -&gt; shadow cleanup.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool UnloadActiveGame(
        in SensorGameHostContext hostTemplate,
        EnginePipelineState* pipeline,
        bool waitForGcCollect = false,
        int maxGcIterations = 10)
    {
        UnloadActiveGameCore(in hostTemplate, pipeline);

        if (waitForGcCollect)
        {
            int iters = Math.Max(1, maxGcIterations);
            for (int i = 0; i < iters; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                PruneDeadUnloadingReferences();
                if (_unloadingContexts.Count == 0)
                {
                    break;
                }
            }
        }

        TryCleanupPendingShadowDirs();
        return LiveUnloadingContextCount == 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void UnloadActiveGameCore(in SensorGameHostContext hostTemplate, EnginePipelineState* pipeline)
    {
        ISensorGamePlugin? plugin = _activePlugin;
        GameAssemblyLoadContext? alc = _activeAlc;
        string gameId = _activeManifest?.Id ?? string.Empty;
        string shadowDir = _activeShadowDir;

        SensorGameHostContext shutdownHost = BuildHostContext(in hostTemplate);

        if (pipeline != null && hostTemplate.Gpu != null)
        {
            EnginePipelineSystem.FlushBeforeSceneTransition(pipeline, ref *hostTemplate.Gpu);
        }

        if (plugin != null)
        {
            try
            {
                plugin.Shutdown(in shutdownHost);
            }
            catch (Exception ex)
            {
                LogErrorSafe(hostTemplate.Log, $"Game '{gameId}' threw during Shutdown: {ex}");
            }
        }

        TeardownPerGameNativeResources(in hostTemplate, pipeline);

        _activePlugin = null;
        _activeAlc = null;
        _activeManifest = null;
        _activeGameRootDir = string.Empty;
        _activeShadowDir = string.Empty;
        _isFaulted = false;

        if (alc != null)
        {
            _unloadingContexts.Add(new WeakReference(alc));
            try
            {
                alc.Unload();
            }
            catch
            {
            }
        }

        if (!string.IsNullOrEmpty(shadowDir))
        {
            _shadowDirsPendingCleanup.Add(shadowDir);
        }

        if (!string.IsNullOrEmpty(gameId))
        {
            LogInfoSafe(hostTemplate.Log, $"Unloaded game plugin '{gameId}'.");
        }
    }

    private void TeardownPerGameNativeResources(in SensorGameHostContext hostTemplate, EnginePipelineState* pipeline)
    {
        if (pipeline != null && hostTemplate.Gpu != null)
        {
            EnginePipelineSystem.FlushBeforeSceneTransition(pipeline, ref *hostTemplate.Gpu);
        }

        if (_gameScenes != null && _gameBundles != null && hostTemplate.World != null && hostTemplate.EngineAllocators != null)
        {
            try
            {
                SceneSystem.UnloadAllScenes(
                    ref *_gameScenes,
                    ref *hostTemplate.World,
                    ref *hostTemplate.EngineAllocators,
                    ref *_gameBundles);
            }
            catch (Exception ex)
            {
                LogErrorSafe(hostTemplate.Log, $"SceneSystem.UnloadAllScenes failed during game teardown: {ex.Message}");
            }
        }

        if (_gameBundles != null && hostTemplate.World != null)
        {
            try
            {
                BundleSystem.UnloadAll(ref *_gameBundles, ref *hostTemplate.World);
            }
            catch (Exception ex)
            {
                LogErrorSafe(hostTemplate.Log, $"BundleSystem.UnloadAll failed during game teardown: {ex.Message}");
            }
        }

        if (hostTemplate.Audio != null)
        {
            try
            {
                AudioSystem.StopAll(hostTemplate.Audio);
            }
            catch
            {
            }
        }

        if (hostTemplate.Gpu != null && hostTemplate.Gpu->Initialized != 0)
        {
            try
            {
                GpuSystem.FlushDeferredReleases(ref *hostTemplate.Gpu);
            }
            catch (Exception ex)
            {
                LogErrorSafe(hostTemplate.Log, $"GpuSystem.FlushDeferredReleases failed during game teardown: {ex.Message}");
            }
        }

        if (_gameAllocators != null)
        {
            _gameAllocators->Dispose();
            _gameAllocators = null;
        }

        _gameScenes = null;
        _gameBundles = null;
        _returnToHubFlag = null;

        if (_hasGameHostArena != 0)
        {
            _gameHostArena.Dispose();
            _hasGameHostArena = 0;
        }
    }

    private void FaultActivePlugin(string stage, Exception ex, LogState* log)
    {
        string name = _activeManifest?.Name ?? _activeManifest?.Id ?? "Game";
        _isFaulted = true;
        _lastError = $"{name} encountered an error in {stage}: {ex.Message}";
        LogErrorSafe(log, $"Plugin fault in {stage} ({name}): {ex}");
        if (_returnToHubFlag != null)
        {
            *_returnToHubFlag = 1;
        }
    }

    private static ISensorGamePlugin? CreatePluginInstance(Assembly assembly, string entryTypeSpec, out string error)
    {
        string typeName = entryTypeSpec.Trim();
        int commaIdx = typeName.IndexOf(',');
        if (commaIdx > 0)
        {
            typeName = typeName.Substring(0, commaIdx).Trim();
        }

        Type? resolved = assembly.GetType(typeName, throwOnError: false, ignoreCase: false);
        if (resolved == null)
        {
            // Fallback: scan exported types implementing ISensorGamePlugin
            Type[] exported;
            try
            {
                exported = assembly.GetExportedTypes();
            }
            catch (ReflectionTypeLoadException rtle)
            {
                var found = new List<Type>();
                for (int i = 0; i < rtle.Types.Length; i++)
                {
                    if (rtle.Types[i] != null)
                    {
                        found.Add(rtle.Types[i]!);
                    }
                }

                exported = found.ToArray();
            }

            for (int i = 0; i < exported.Length; i++)
            {
                Type t = exported[i];
                if (!t.IsAbstract && !t.IsInterface && typeof(ISensorGamePlugin).IsAssignableFrom(t))
                {
                    if (string.Equals(t.FullName, typeName, StringComparison.Ordinal) ||
                        string.Equals(t.Name, typeName, StringComparison.Ordinal))
                    {
                        resolved = t;
                        break;
                    }

                    resolved ??= t;
                }
            }
        }

        if (resolved == null)
        {
            error = $"Plugin entry type '{entryTypeSpec}' was not found in assembly '{assembly.GetName().Name}'.";
            return null;
        }

        if (!typeof(ISensorGamePlugin).IsAssignableFrom(resolved))
        {
            error = $"Plugin entry type '{resolved.FullName}' does not implement ISensorGamePlugin.";
            return null;
        }

        if (Activator.CreateInstance(resolved) is not ISensorGamePlugin instance)
        {
            error = $"Failed to construct plugin type '{resolved.FullName}'.";
            return null;
        }

        error = string.Empty;
        return instance;
    }

    private string CreateShadowCopyDirectory(string slug, string sourceDllPath, out string shadowDllPath)
    {
        PruneStaleShadowDirectoriesOnce();

        string safeSlug = SanitizeFolderSegment(slug);
        string slugRoot = Path.Combine(_shadowRootDir, safeSlug);
        string shadowDir = Path.Combine(slugRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(shadowDir);

        string sourceDir = Path.GetDirectoryName(sourceDllPath) ?? string.Empty;
        string entryFileName = Path.GetFileName(sourceDllPath);
        shadowDllPath = Path.Combine(shadowDir, entryFileName);
        File.Copy(sourceDllPath, shadowDllPath, overwrite: true);

        if (!string.IsNullOrEmpty(sourceDir) && Directory.Exists(sourceDir))
        {
            foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
            {
                string ext = Path.GetExtension(file);
                if (!ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fileName = Path.GetFileName(file);
                if (fileName.Equals(entryFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                    !fileName.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string stem = Path.GetFileNameWithoutExtension(file);
                if (s_shadowSkipExactStems.Contains(stem) ||
                    stem.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    File.Copy(file, Path.Combine(shadowDir, fileName), overwrite: true);
                }
                catch
                {
                }
            }
        }

        return shadowDir;
    }

    private void PruneStaleShadowDirectoriesOnce()
    {
        if (_prunedStaleShadows)
        {
            return;
        }

        _prunedStaleShadows = true;
        try
        {
            if (!Directory.Exists(_shadowRootDir))
            {
                return;
            }

            foreach (string slugDir in Directory.EnumerateDirectories(_shadowRootDir))
            {
                foreach (string runDir in Directory.EnumerateDirectories(slugDir))
                {
                    try
                    {
                        Directory.Delete(runDir, recursive: true);
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch
        {
        }
    }

    private void PruneDeadUnloadingReferences()
    {
        for (int i = _unloadingContexts.Count - 1; i >= 0; i--)
        {
            if (!_unloadingContexts[i].IsAlive)
            {
                _unloadingContexts.RemoveAt(i);
            }
        }
    }

    private void TryCleanupPendingShadowDirs()
    {
        for (int i = _shadowDirsPendingCleanup.Count - 1; i >= 0; i--)
        {
            string dir = _shadowDirsPendingCleanup[i];
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }

                _shadowDirsPendingCleanup.RemoveAt(i);
            }
            catch
            {
            }
        }
    }

    private static string SanitizeFolderSegment(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "game";
        }

        Span<char> buf = stackalloc char[Math.Min(raw.Length, 48)];
        int len = 0;
        for (int i = 0; i < raw.Length && len < buf.Length; i++)
        {
            char c = raw[i];
            buf[len++] = char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_';
        }

        return new string(buf.Slice(0, len));
    }

    private static void LogInfoSafe(LogState* log, string msg)
    {
        if (log != null)
        {
            LogSystem.Info(log, msg);
        }
    }

    private static void LogErrorSafe(LogState* log, string msg)
    {
        if (log != null)
        {
            LogSystem.Error(log, msg);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hasGameHostArena != 0)
        {
            if (_gameAllocators != null)
            {
                _gameAllocators->Dispose();
                _gameAllocators = null;
            }

            _gameHostArena.Dispose();
            _hasGameHostArena = 0;
        }

        _activePlugin = null;
        if (_activeAlc != null)
        {
            try
            {
                _activeAlc.Unload();
            }
            catch
            {
            }

            _activeAlc = null;
        }

        TryCleanupPendingShadowDirs();
    }
}
