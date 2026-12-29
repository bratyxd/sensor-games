using System;
using BringEngine.Assets;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Shaders;

namespace SensorHub.View;

/// <summary>
/// Manages SensorHub's permanent UI and debug assets under a reserved high <see cref="BundleId"/>
/// so game plugin <c>BundleSystem.UnloadAll</c> calls can never collide with or evict Hub assets.
/// </summary>
public unsafe struct HubAssets
{
    public static readonly BundleId HubPermanentBundleId = BundleId.Create(0xFFFFu, 4000u);
    public static readonly SceneId HubLauncherSceneId = SceneId.Create(0xFFF0u, 4000u);
    public static readonly SceneId HubOverlaySceneId = SceneId.Create(0xFFF1u, 4000u);
    public static readonly SceneId HubDebugSceneId = SceneId.Create(0xFFF2u, 4000u);

    public LinearArena AssetArena;
    public TextureHandle WhiteTexture;
    public FontHandle MainFont;
    public TextureHandle CrosshairTexture;
    public TextureHandle RingTexture;
    public TextureHandle DotTexture;
    public ShaderHandle RoundedPanelShader;
    public byte Initialized;

    public static HubAssets CreateAndLoad(ref AssetRegistry assets, LogState* log)
    {
        var ha = new HubAssets
        {
            AssetArena = LinearArena.Create(12 * 1024 * 1024, StringId.Hash("HubAssets").Value),
            Initialized = 1,
        };

        BundleId bundle = HubPermanentBundleId;

        ha.WhiteTexture = TextureLoader.CreateSolidColor(
            Color32.White,
            ref ha.AssetArena,
            ref assets,
            bundle,
            StringId.Hash("hub/white"));

        ha.MainFont = SdfFontLoader.BakeSdfFromSystemOrFile(
            preferredTtfPath: null,
            ref ha.AssetArena,
            ref assets,
            bundle,
            StringId.Hash("hub/font"),
            pixelSize: 48f,
            atlasSize: 1024,
            sdfPadding: 8,
            log: log);

        ha.CrosshairTexture = CreateCrosshairTexture(ref ha.AssetArena, ref assets, bundle);
        ha.RingTexture = CreateRingTexture(ref ha.AssetArena, ref assets, bundle);
        ha.DotTexture = CreateDotTexture(ref ha.AssetArena, ref assets, bundle);

        AssetSystem.TryFindShader(in assets, BuiltInUiShaders.RoundedPanelId, out ha.RoundedPanelShader);

        return ha;
    }

    public void Dispose(ref AssetRegistry assets)
    {
        if (Initialized == 0)
        {
            return;
        }

        AssetSystem.UnloadByBundle(ref assets, HubPermanentBundleId);
        AssetArena.Dispose();
        Initialized = 0;
        WhiteTexture = TextureHandle.Invalid;
        MainFont = FontHandle.Invalid;
        CrosshairTexture = TextureHandle.Invalid;
        RingTexture = TextureHandle.Invalid;
        DotTexture = TextureHandle.Invalid;
        RoundedPanelShader = ShaderHandle.Invalid;
    }

    private static TextureHandle CreateCrosshairTexture(ref LinearArena arena, ref AssetRegistry assets, BundleId bundle)
    {
        const int Size = 64;
        byte[] rgba = new byte[Size * Size * 4];
        float half = (Size - 1) * 0.5f;

        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                float dx = x - half;
                float dy = y - half;
                float dist = MathF.Sqrt(dx * dx + dy * dy);

                float alpha = 0f;
                // Crisp outer reticle ring
                float ringDist = MathF.Abs(dist - 22f);
                if (ringDist < 2.2f)
                {
                    alpha = MathF.Max(alpha, 1f - ringDist / 2.2f);
                }

                // Crosshair arms with center gap
                if (dist >= 6f && dist <= 29f)
                {
                    float ax = MathF.Abs(dx);
                    float ay = MathF.Abs(dy);
                    if (ax < 2.0f)
                    {
                        alpha = MathF.Max(alpha, 1f - ax / 2.0f);
                    }

                    if (ay < 2.0f)
                    {
                        alpha = MathF.Max(alpha, 1f - ay / 2.0f);
                    }
                }

                // Center dot
                if (dist < 3.0f)
                {
                    alpha = MathF.Max(alpha, 1f - dist / 3.0f);
                }

                int idx = (y * Size + x) * 4;
                rgba[idx + 0] = 255;
                rgba[idx + 1] = 255;
                rgba[idx + 2] = 255;
                rgba[idx + 3] = (byte)Math.Clamp((int)(alpha * 255f), 0, 255);
            }
        }

        return TextureLoader.CreateFromRgba(
            rgba, Size, Size, ref arena, ref assets, bundle,
            StringId.Hash("hub/crosshair"), srgb: true, clampEdge: true);
    }

    private static TextureHandle CreateRingTexture(ref LinearArena arena, ref AssetRegistry assets, BundleId bundle)
    {
        const int Size = 128;
        byte[] rgba = new byte[Size * Size * 4];
        float half = (Size - 1) * 0.5f;

        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                float dx = x - half;
                float dy = y - half;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                float ringDist = MathF.Abs(dist - 50f);
                float alpha = ringDist < 5.5f ? MathF.Pow(1f - ringDist / 5.5f, 1.3f) : 0f;

                int idx = (y * Size + x) * 4;
                rgba[idx + 0] = 255;
                rgba[idx + 1] = 255;
                rgba[idx + 2] = 255;
                rgba[idx + 3] = (byte)Math.Clamp((int)(alpha * 255f), 0, 255);
            }
        }

        return TextureLoader.CreateFromRgba(
            rgba, Size, Size, ref arena, ref assets, bundle,
            StringId.Hash("hub/ring"), srgb: true, clampEdge: true);
    }

    private static TextureHandle CreateDotTexture(ref LinearArena arena, ref AssetRegistry assets, BundleId bundle)
    {
        const int Size = 16;
        byte[] rgba = new byte[Size * Size * 4];
        float half = (Size - 1) * 0.5f;

        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                float dx = x - half;
                float dy = y - half;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                float alpha = dist < 6.5f ? Math.Clamp((6.5f - dist) / 2.5f, 0f, 1f) : 0f;

                int idx = (y * Size + x) * 4;
                rgba[idx + 0] = 255;
                rgba[idx + 1] = 255;
                rgba[idx + 2] = 255;
                rgba[idx + 3] = (byte)Math.Clamp((int)(alpha * 255f), 0, 255);
            }
        }

        return TextureLoader.CreateFromRgba(
            rgba, Size, Size, ref arena, ref assets, bundle,
            StringId.Hash("hub/dot"), srgb: true, clampEdge: true);
    }
}
