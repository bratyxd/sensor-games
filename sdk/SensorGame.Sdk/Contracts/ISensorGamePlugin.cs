using System;

namespace SensorGame.Sdk.Contracts;

/// <summary>
/// Plugin contract implemented by every interactive-wall sensor game loaded into SensorHub
/// via collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/>.
///
/// Threading &amp; Memory Rules:
/// - <see cref="GetMetadata"/>: Cold path, safe before initialization.
/// - <see cref="Initialize"/> and <see cref="Shutdown"/>: Main Thread quiescent barrier only;
///   safe for Bundle/Scene registration, GPU asset uploads, and <c>AudioSystem</c> clip load/unload.
/// - <see cref="StepFixed"/>, <see cref="ViewSync"/>, <see cref="ExtractRender"/>: Logic Thread hot path;
///   MUST allocate 0 GC bytes and MUST NOT call SDL3 or GPU APIs.
/// - <see cref="Shutdown"/>: MUST explicitly stop/unload all game-owned <c>AudioSystem</c> clips/voices
///   and any custom <c>ShaderHandle</c>s before Hub tears down the per-game <c>SceneManager</c>,
///   <c>BundleManager</c>, and <c>GameAllocators</c> arena.
/// </summary>
public interface ISensorGamePlugin
{
    /// <summary>
    /// Returns the plugin's static manifest metadata (matching its <c>game.json</c>).
    /// </summary>
    SensorGameManifest GetMetadata();

    /// <summary>
    /// Initializes simulation tables, registers per-game bundles &amp; scenes, loads game audio clips,
    /// and uploads initial assets on the Main Thread. Returns false if initialization failed.
    /// </summary>
    bool Initialize(in SensorGameHostContext host, string gameRootDir);

    /// <summary>
    /// Zero-GC deterministic fixed-timestep simulation update (typically 1/60 s).
    /// Receives unified <see cref="SensorGameFrameInput.Hits"/> (LiDAR / Mouse / Synthetic) and <see cref="SensorGameFrameInput.Input"/>.
    /// Must pause gameplay input processing when <c>input.RuntimeFlags.IsOverlayOpen</c> is true.
    /// </summary>
    void StepFixed(in SensorGameFrameInput input, float dt);

    /// <summary>
    /// Zero-GC Logic-Thread presentation synchronization (drains sim events, updates sprites/particles/tweens/UI in <c>host.World</c>).
    /// </summary>
    void ViewSync(in SensorGameHostContext host, float alpha);

    /// <summary>
    /// Zero-GC Logic-Thread pre-extraction hook executed after <see cref="ViewSync"/> and before Hub extracts the shared <c>RenderPacket</c>
    /// (which combines the game's cameras with Hub's permanent higher-DepthOrder overlay camera and ProfilerOverlay).
    /// Update <c>*host.ActiveLighting</c>, <c>*host.ActivePostFx</c>, <c>*host.ActiveClearColor</c>, or final render transforms here.
    /// </summary>
    void ExtractRender(in SensorGameHostContext host, float alpha);

    /// <summary>
    /// Zero-reflection metric lookup for headless playtests, automated assertions, and debug inspection
    /// (e.g. <c>"tick"</c>, <c>"score"</c>, <c>"mode"</c>, <c>"targets_active"</c>, <c>"hits_total"</c>).
    /// </summary>
    bool TryGetMetric(ReadOnlySpan<char> field, out double value);

    /// <summary>
    /// Zero-GC structured diagnostics snapshot written into <paramref name="destination"/> (returns characters written).
    /// Should include game id/version, RNG seed, tick, mode/phase, score, active entity counts, and recent wall hits
    /// so SensorHub Feedback reports and debug overlays capture reproducible state.
    /// </summary>
    int WriteDiagnostics(Span<char> destination);

    /// <summary>
    /// Main-Thread quiescent-barrier teardown. MUST explicitly stop/unload every game-owned <c>AudioSystem</c> clip/voice
    /// and any custom shaders created by the game before SensorHub unloads scenes, bundles, and disposes the game arena.
    /// </summary>
    void Shutdown(in SensorGameHostContext host);

    /// <summary>
    /// Optional Main-Thread quiescent-barrier sync hook for games that perform multi-scene transitions
    /// or deferred GPU asset uploads between frames.
    /// </summary>
    void OnMainThreadSync(in SensorGameHostContext host)
    {
    }
}
