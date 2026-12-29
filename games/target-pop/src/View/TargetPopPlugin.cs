using System;
using BringEngine.Assets.Bundles;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Simulation.Scenes;
using SensorGame.Sdk.Contracts;
using TargetPop.Simulation;

namespace TargetPop.View;

/// <summary>
/// <see cref="ISensorGamePlugin"/> entry point for Target Pop! loaded in-process by SensorHub.
/// </summary>
public sealed unsafe class TargetPopPlugin : ISensorGamePlugin
{
    private TargetPopState* _sim;
    private TargetPopViewState* _view;
    private bool _initialized;

    public SensorGameManifest GetMetadata() => new SensorGameManifest
    {
        SchemaVersion = SensorGameManifest.CurrentSchemaVersion,
        Id = TargetPopSystems.GameId,
        Name = "Target Pop",
        Version = TargetPopSystems.GameVersion,
        Description = "High-contrast neon bullseye arcade wall game: throw soft sponge balls to pop coral, cyan, and golden bonus targets, build combos, and beat the 60-second clock.",
        EntryType = "TargetPop.View.TargetPopPlugin",
        MinHubVersion = "0.1.0",
        Author = "Sensor Games Studio",
        Tags = new[] { "arcade", "targets", "co-op", "kindergarten-friendly", "60s-round" },
        Thumbnail = "thumbnail.png",
    };

    public bool Initialize(in SensorGameHostContext host, string gameRootDir)
    {
        if (host.World == null || host.Allocators == null || host.Bundles == null ||
            host.Scenes == null || host.EngineAllocators == null)
        {
            host.LogError("TargetPopPlugin.Initialize failed: missing required host pointers.");
            return false;
        }

        TargetPopTuning tuning = TargetPopConfigLoader.LoadOrDefault(gameRootDir);

        _sim = host.Allocators->Persistent.Alloc<TargetPopState>(1, 64);
        *_sim = TargetPopState.Create(in tuning, TargetPopState.DefaultSeed);

        _view = host.Allocators->Persistent.Alloc<TargetPopViewState>(1, 64);
        *_view = new TargetPopViewState
        {
            Sim = _sim,
            ClearColor = new ColorF(0.047f, 0.063f, 0.157f, 1.0f),
            Lighting = SceneLighting.Default,
            PostFx = PostFxSettings.Disabled,
            ViewportWidth = host.RenderConfig.ViewportWidth > 1f ? host.RenderConfig.ViewportWidth : 1280f,
            ViewportHeight = host.RenderConfig.ViewportHeight > 1f ? host.RenderConfig.ViewportHeight : 720f,
            VisualRng = DetRng.Create(0x91E10DA5C79E7B1DUL),
            LastScoreShown = -1,
            LastSecondsShown = -1,
            LastComboShown = -1,
            LastMultShown = -1,
            LastKidsShown = 255,
            LastModeShown = 255,
        };

        BundleId mainBundle = TargetPopAssets.RegisterMainBundle(ref *host.Bundles, gameRootDir);
        TargetPopViewSystems.LoadAudioClips(ref *_view, host.Audio, gameRootDir);

        Span<BundleId> requiredBundles = stackalloc BundleId[1];
        requiredBundles[0] = mainBundle;

        SceneSystem.RegisterScene(
            ref *host.Scenes,
            ref host.Allocators->Persistent,
            "TargetPopMain",
            requiredBundles,
            sceneArenaBytes: 4 * 1024 * 1024,
            onLoad: &TargetPopViewSystems.OnMainLoad,
            userData: _view);

        SceneSystem.LoadScene(
            ref *host.Scenes,
            ref *host.World,
            ref *host.EngineAllocators,
            ref *host.Bundles,
            StringId.Hash("TargetPopMain"),
            SceneLoadMode.Single,
            host.Log);

        _initialized = true;
        host.LogInfo($"TargetPop initialized (version={TargetPopSystems.GameVersion}, seed=0x{_sim->Seed:X16}).");
        return true;
    }

    public void StepFixed(in SensorGameFrameInput input, float dt)
    {
        if (!_initialized || _sim == null)
        {
            return;
        }

        Fix32 fixedDt = MathF.Abs(dt - (1f / 60f)) < 0.0005f
            ? Fix32.FromRatio(1, 60)
            : Fix32.FromFloat(DetMath.Clamp(dt, 1f / 240f, 0.1f));

        TargetPopSystems.StepFixed(ref *_sim, in input, fixedDt);
    }

    public void ViewSync(in SensorGameHostContext host, float alpha)
    {
        if (!_initialized || _view == null || host.World == null)
        {
            return;
        }

        TargetPopViewSystems.SyncView(ref *_view, ref *host.World, in host, alpha);
    }

    public void ExtractRender(in SensorGameHostContext host, float alpha)
    {
        _ = alpha;
        if (!_initialized || _view == null)
        {
            return;
        }

        TargetPopViewSystems.ExtractRender(ref *_view, in host);
    }

    public bool TryGetMetric(ReadOnlySpan<char> field, out double value)
    {
        if (!_initialized || _sim == null)
        {
            value = 0.0;
            return false;
        }

        return TargetPopSystems.TryGetMetric(in *_sim, field, out value);
    }

    public int WriteDiagnostics(Span<char> destination)
    {
        if (!_initialized || _sim == null)
        {
            return 0;
        }

        return TargetPopSystems.WriteDiagnostics(in *_sim, destination);
    }

    public void Shutdown(in SensorGameHostContext host)
    {
        if (_view != null)
        {
            TargetPopViewSystems.UnloadGameAudioAndShaders(ref *_view, in host);
        }

        if (!_initialized)
        {
            _view = null;
            _sim = null;
            return;
        }

        if (host.Scenes != null && host.World != null && host.EngineAllocators != null && host.Bundles != null)
        {
            SceneSystem.UnloadAllScenes(ref *host.Scenes, ref *host.World, ref *host.EngineAllocators, ref *host.Bundles, host.Log);
            BundleSystem.UnloadAll(ref *host.Bundles, ref *host.World, host.Log);
        }

        _view = null;
        _sim = null;
        _initialized = false;
        host.LogInfo("TargetPop shutdown complete.");
    }
}
