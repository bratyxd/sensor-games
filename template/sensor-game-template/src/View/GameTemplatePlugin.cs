using System;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Simulation.Scenes;
using GameTemplate.Simulation;
using SensorGame.Sdk.Contracts;

namespace GameTemplate.View;

/// <summary>
/// Canonical <see cref="ISensorGamePlugin"/> entry point loaded by SensorHub via collectible ALC.
/// </summary>
public sealed unsafe class GameTemplatePlugin : ISensorGamePlugin
{
    private TemplateSimState* _sim;
    private TemplateViewState* _view;
    private bool _initialized;

    public SensorGameManifest GetMetadata() => new SensorGameManifest
    {
        SchemaVersion = SensorGameManifest.CurrentSchemaVersion,
        Id = TemplateSimSystems.GameId,
        Name = "Sensor Game Template",
        Version = TemplateSimSystems.GameVersion,
        Description = "Canonical reusable interactive-wall sensor game template built on Bring Engine v0.26.0 and SensorGame.Sdk.",
        EntryType = "GameTemplate.View.GameTemplatePlugin",
        MinHubVersion = "0.1.0",
        Author = "Sensor Games Studio",
        Tags = new[] { "template", "starter", "interactive-wall" },
        Thumbnail = "thumbnail.png",
    };

    public bool Initialize(in SensorGameHostContext host, string gameRootDir)
    {
        if (host.World == null || host.Allocators == null || host.Bundles == null ||
            host.Scenes == null || host.EngineAllocators == null)
        {
            host.LogError("GameTemplatePlugin.Initialize failed: missing required host pointers.");
            return false;
        }

        TemplateTuning tuning = TemplateConfigLoader.LoadOrDefault(gameRootDir);

        _sim = host.Allocators->Persistent.Alloc<TemplateSimState>(1, 64);
        *_sim = TemplateSimState.Create(in tuning, TemplateSimState.DefaultSeed);

        _view = host.Allocators->Persistent.Alloc<TemplateViewState>(1, 64);
        *_view = new TemplateViewState
        {
            Sim = _sim,
            ClearColor = new ColorF(0.05f, 0.08f, 0.17f, 1.0f),
            Lighting = SceneLighting.Default,
            PostFx = PostFxSettings.Disabled,
            ViewportWidth = host.RenderConfig.ViewportWidth > 1f ? host.RenderConfig.ViewportWidth : 1280f,
            ViewportHeight = host.RenderConfig.ViewportHeight > 1f ? host.RenderConfig.ViewportHeight : 720f,
            LastDisplayedScore = -1,
            LastDisplayedSeconds = -1,
        };

        BundleId mainBundle = TemplateAssets.RegisterMainBundle(ref *host.Bundles, gameRootDir);
        TemplateViewSystems.LoadAudioClips(ref *_view, host.Audio);

        Span<BundleId> requiredBundles = stackalloc BundleId[1];
        requiredBundles[0] = mainBundle;

        SceneSystem.RegisterScene(
            ref *host.Scenes,
            ref host.Allocators->Persistent,
            "Main",
            requiredBundles,
            sceneArenaBytes: 2 * 1024 * 1024,
            onLoad: &TemplateViewSystems.OnMainLoad,
            userData: _view);

        SceneSystem.LoadScene(
            ref *host.Scenes,
            ref *host.World,
            ref *host.EngineAllocators,
            ref *host.Bundles,
            StringId.Hash("Main"),
            SceneLoadMode.Single,
            host.Log);

        _initialized = true;
        host.LogInfo($"GameTemplate initialized (version={TemplateSimSystems.GameVersion}, seed=0x{_sim->Seed:X16}).");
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

        TemplateSimSystems.StepFixed(ref *_sim, in input, fixedDt);
    }

    public void ViewSync(in SensorGameHostContext host, float alpha)
    {
        if (!_initialized || _view == null || host.World == null)
        {
            return;
        }

        TemplateViewSystems.SyncView(ref *_view, ref *host.World, in host, alpha);
    }

    public void ExtractRender(in SensorGameHostContext host, float alpha)
    {
        _ = alpha;
        if (!_initialized || _view == null)
        {
            return;
        }

        TemplateViewSystems.ExtractRender(ref *_view, in host);
    }

    public bool TryGetMetric(ReadOnlySpan<char> field, out double value)
    {
        if (!_initialized || _sim == null)
        {
            value = 0.0;
            return false;
        }

        return TemplateSimSystems.TryGetMetric(in *_sim, field, out value);
    }

    public int WriteDiagnostics(Span<char> destination)
    {
        if (!_initialized || _sim == null)
        {
            return 0;
        }

        return TemplateSimSystems.WriteDiagnostics(in *_sim, destination);
    }

    public void Shutdown(in SensorGameHostContext host)
    {
        if (_view != null)
        {
            TemplateViewSystems.UnloadGameAudioAndShaders(ref *_view, in host);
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
            BringEngine.Assets.Bundles.BundleSystem.UnloadAll(ref *host.Bundles, ref *host.World, host.Log);
        }

        _view = null;
        _sim = null;
        _initialized = false;
        host.LogInfo("GameTemplate shutdown complete.");
    }
}
