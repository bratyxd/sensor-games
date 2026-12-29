using System.IO;
using System.Text;
using BringEngine.Assets;
using BringEngine.Assets.Bundles;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;

namespace GameTemplate.View;

/// <summary>
/// Registers the compressed <c>bundles/main.bpack</c> bundle with SensorHub's per-game <see cref="BundleManager"/>.
/// </summary>
public static unsafe class TemplateAssets
{
    public const string MainBundleName = "main";

    public static BundleId RegisterMainBundle(ref BundleManager bundles, string gameRootDir)
    {
        string packPath = Path.Combine(gameRootDir, "bundles", "main.bpack");
        if (File.Exists(packPath) && Encoding.UTF8.GetByteCount(packPath) <= FixedString256.MaxBytes)
        {
            return BundleSystem.RegisterPack(
                ref bundles,
                MainBundleName,
                arenaCapacityBytes: 12 * 1024 * 1024,
                bpackPath: packPath,
                postLoadHook: &OnMainPostLoad);
        }

        return BundleSystem.Register(
            ref bundles,
            MainBundleName,
            arenaCapacityBytes: 8 * 1024 * 1024,
            loaderFunc: &OnMainPostLoad);
    }

    public static void OnMainPostLoad(ref BundleLoadContext ctx)
    {
        ref LinearArena arena = ref *ctx.BundleArena;
        ref AssetRegistry assets = ref ctx.World->Assets;

        if (!AssetSystem.FindTexture(in assets, StringId.Hash("white")).IsValid)
        {
            TextureLoader.CreateSolidColor(Color32.White, ref arena, ref assets, ctx.Bundle, StringId.Hash("white"));
        }

        if (!AssetSystem.FindFont(in assets, StringId.Hash("main_font")).IsValid)
        {
            SdfFontLoader.BakeSdfFromSystemOrFile(
                null,
                ref arena,
                ref assets,
                ctx.Bundle,
                StringId.Hash("main_font"),
                pixelSize: 56f,
                atlasSize: 1024,
                sdfPadding: 8);
        }
    }
}
