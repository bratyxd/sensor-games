using System;
using System.IO;
using BringEngine.Assets;
using BringEngine.Audio;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Scenes;
using BringEngine.Simulation.World;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Debug;
using SensorGame.Sdk.Wall;
using TargetPop.Simulation;

namespace TargetPop.View;

/// <summary>
/// Pure Data + Systems presentation layer for Target Pop!
/// Renders strictly on the Game 2D camera (<c>DepthOrder 100</c>, <c>LayerMask 1u &lt;&lt; 31</c>)
/// so SensorHub's permanent overlay (<c>DepthOrder 110</c>, <c>LayerMask 1u &lt;&lt; 29</c>)
/// and ProfilerOverlay (<c>DepthOrder 1000</c>, <c>LayerMask 1u &lt;&lt; 30</c>) composite cleanly on top.
/// </summary>
public static unsafe class TargetPopViewSystems
{
    public const float VirtualHeight = WallCalibration.DefaultVirtualHeight; // 720f
    public const uint GameLayerMask = RenderConfig.DefaultGameHudLayerMask;  // 1u << 31
    public const int GameDepthOrder = RenderConfig.DefaultGameHudDepthOrder; // 100

    private static readonly ColorF CoralGlow = new ColorF(1.00f, 0.36f, 0.48f, 1.0f);
    private static readonly ColorF CyanGlow = new ColorF(0.18f, 0.94f, 1.00f, 1.0f);
    private static readonly ColorF GoldGlow = new ColorF(1.00f, 0.84f, 0.22f, 1.0f);
    private static readonly ColorF MissBlue = new ColorF(0.54f, 0.76f, 0.98f, 0.65f);

    public static void LoadAudioClips(ref TargetPopViewState v, AudioState* audio, string gameRootDir)
    {
        if (audio == null)
        {
            return;
        }

        string audioDir = Path.Combine(gameRootDir, "assets", "audio");
        v.SfxHitPop = TryLoadWavOrTone(audio, Path.Combine(audioDir, "hit_pop.wav"), "tp_hit_pop", 620f, 0.12f, 0.35f);
        v.SfxComboChime = TryLoadWavOrTone(audio, Path.Combine(audioDir, "combo_chime.wav"), "tp_combo_chime", 880f, 0.18f, 0.35f);
        v.SfxGoldBurst = TryLoadWavOrTone(audio, Path.Combine(audioDir, "gold_burst.wav"), "tp_gold_burst", 1046f, 0.22f, 0.38f);
        v.SfxMissThud = TryLoadWavOrTone(audio, Path.Combine(audioDir, "miss_thud.wav"), "tp_miss_thud", 140f, 0.09f, 0.25f);
        v.SfxRoundStart = TryLoadWavOrTone(audio, Path.Combine(audioDir, "round_start.wav"), "tp_round_start", 523f, 0.20f, 0.35f);
        v.SfxCountdownTick = TryLoadWavOrTone(audio, Path.Combine(audioDir, "countdown_tick.wav"), "tp_countdown_tick", 920f, 0.07f, 0.28f);
        v.SfxRoundEnd = TryLoadWavOrTone(audio, Path.Combine(audioDir, "round_end.wav"), "tp_round_end", 659f, 0.32f, 0.35f);
    }

    private static AudioClipHandle TryLoadWavOrTone(
        AudioState* audio,
        string path,
        string key,
        float fallbackHz,
        float fallbackSec,
        float fallbackAmp)
    {
        if (File.Exists(path))
        {
            AudioClipHandle loaded = AudioSystem.LoadClipFromWavFile(audio, path, StringId.Hash(key));
            if (loaded.IsValid)
            {
                return loaded;
            }
        }

        DecodedPcmData tone = WavDecoder.GenerateSineWave(fallbackHz, fallbackSec, 48000, fallbackAmp, 1);
        return AudioSystem.CreateClipFromDecoded(audio, ref tone, StringId.Hash(key));
    }

    public static void UnloadGameAudioAndShaders(ref TargetPopViewState v, in SensorGameHostContext host)
    {
        if (host.Audio != null)
        {
            UnloadClip(host.Audio, ref v.SfxHitPop);
            UnloadClip(host.Audio, ref v.SfxComboChime);
            UnloadClip(host.Audio, ref v.SfxGoldBurst);
            UnloadClip(host.Audio, ref v.SfxMissThud);
            UnloadClip(host.Audio, ref v.SfxRoundStart);
            UnloadClip(host.Audio, ref v.SfxCountdownTick);
            UnloadClip(host.Audio, ref v.SfxRoundEnd);
        }

        if (v.CustomShader.IsValid && host.Gpu != null)
        {
            ShaderSystem.ReleaseShader(ref *host.Gpu, v.CustomShader);
            v.CustomShader = ShaderHandle.Invalid;
        }
    }

    private static void UnloadClip(AudioState* audio, ref AudioClipHandle clip)
    {
        if (clip.IsValid)
        {
            AudioSystem.UnloadClip(audio, clip);
            clip = AudioClipHandle.Invalid;
        }
    }

    public static void OnMainLoad(ref SceneContext ctx)
    {
        ref TargetPopViewState v = ref ctx.GetUserData<TargetPopViewState>();
        ref EngineWorld w = ref ctx.WorldRef;
        SceneId sc = ctx.Scene;

        float aspect = ComputeAspect(v.ViewportWidth, v.ViewportHeight);
        float virtualW = VirtualHeight * aspect;

        v.MainFont = AssetSystem.FindFont(in w.Assets, StringId.Hash("main_font"));
        TextureHandle whiteTex = AssetSystem.FindTexture(in w.Assets, StringId.Hash("white"));
        TextureHandle bgTex = AssetSystem.FindTexture(in w.Assets, StringId.Hash("bg_grid"));
        if (!bgTex.IsValid)
        {
            bgTex = whiteTex;
        }

        v.HasCoralReg = (byte)(AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("target_coral"), out v.RegCoral) ? 1 : 0);
        v.HasCyanReg = (byte)(AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("target_cyan"), out v.RegCyan) ? 1 : 0);
        v.HasGoldReg = (byte)(AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("target_gold"), out v.RegGold) ? 1 : 0);
        v.HasSplashReg = (byte)(AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("splash_ring"), out v.RegSplash) ? 1 : 0);
        v.HasMissReg = (byte)(AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("miss_ripple"), out v.RegMissRipple) ? 1 : 0);

        bool hasFlash = AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("impact_flash"), out SpriteRegionData regFlash);
        bool hasSpark = AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("spark_dot"), out SpriteRegionData regSpark);
        bool hasHud = AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("panel_hud"), out SpriteRegionData regHud);
        bool hasPlayBtn = AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("button_play"), out SpriteRegionData regPlayBtn);
        bool hasFrame = AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("wall_frame"), out SpriteRegionData regFrame);
        bool hasStar = AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("icon_star"), out SpriteRegionData regStar);

        // Game 2D orthographic camera strictly at DepthOrder 100, LayerMask 1u << 31
        v.GameCamera = CameraSystem.CreateOrthographicUI(
            ref w.Cameras,
            virtualW,
            VirtualHeight,
            ownerScene: sc,
            depthOrder: GameDepthOrder,
            layerMask: GameLayerMask);

        CameraData* cam = CameraSystem.TryGetPtr(in w.Cameras, v.GameCamera);
        if (cam != null)
        {
            cam->ClearFlags = CameraClearFlags.SolidColor;
            cam->ClearColor = v.ClearColor;
        }

        // 1. Arena grid backdrop + neon border frame
        v.BackdropEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.BackdropEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.5f, 0f));
        v.BackdropSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, new SpriteData
        {
            Entity = v.BackdropEntity,
            OwnerScene = sc,
            Texture = bgTex,
            Size = new Vec2(virtualW, VirtualHeight),
            Pivot = new Vec2(0.5f, 0.5f),
            UvRect = new Vec4(0f, 0f, virtualW / 128f, VirtualHeight / 128f),
            Color = ColorF.White,
            LayerMask = GameLayerMask,
            OverlayOrder = 0,
            BlendMode = SpriteBlendMode.AlphaBlend,
            DrawMode = SpriteDrawMode.Simple,
            DepthTest = 0,
            Visible = 1,
        });

        v.FrameEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.FrameEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.5f, 0f));
        if (hasFrame)
        {
            SpriteData fSp = RenderComponentSystem.SpriteFromRegion(
                v.FrameEntity, in regFrame, new Vec2(virtualW - 16f, VirtualHeight - 16f), sc, GameLayerMask, overlayOrder: 2, depthTest: 0);
            fSp.DrawMode = SpriteDrawMode.SlicedNoCenter;
            fSp.Color = new ColorF(0.28f, 0.86f, 1.0f, 0.70f);
            v.FrameSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in fSp);
        }

        // 2. Pre-allocated pool of target sprites (0 churn during play!)
        for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
        {
            EntityId ent = EntitySystem.Spawn(ref w.Entities, sc);
            TransformSystem.Add(ref w.Transforms, ent, Vec3.Zero);
            SpriteData sp = v.HasCoralReg != 0
                ? RenderComponentSystem.SpriteFromRegion(ent, in v.RegCoral, new Vec2(120f, 120f), sc, GameLayerMask, overlayOrder: (short)(10 + i), depthTest: 0)
                : MakeFallbackSprite(ent, whiteTex, new Vec2(120f, 120f), CoralGlow, sc, (short)(10 + i));
            sp.Visible = 0;
            v.TargetVisuals[i] = new TargetVisualSlot
            {
                Entity = ent,
                Sprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in sp),
                LastKind = (byte)TargetKind.Coral,
            };
        }

        // 3. Pooled impact splash & miss ripple rings
        for (int i = 0; i < TargetPopViewState.MaxRings; i++)
        {
            EntityId ent = EntitySystem.Spawn(ref w.Entities, sc);
            TransformSystem.Add(ref w.Transforms, ent, Vec3.Zero);
            SpriteData sp = v.HasSplashReg != 0
                ? RenderComponentSystem.SpriteFromRegion(ent, in v.RegSplash, new Vec2(64f, 64f), sc, GameLayerMask, overlayOrder: 22, depthTest: 0)
                : MakeFallbackSprite(ent, whiteTex, new Vec2(64f, 64f), ColorF.White, sc, 22);
            sp.BlendMode = SpriteBlendMode.Additive;
            sp.Visible = 0;
            v.Rings[i] = new SplashRingVisual
            {
                Entity = ent,
                Sprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in sp),
                Active = 0,
            };
        }

        // 4. Pooled impact core flashes
        for (int i = 0; i < TargetPopViewState.MaxFlashes; i++)
        {
            EntityId ent = EntitySystem.Spawn(ref w.Entities, sc);
            TransformSystem.Add(ref w.Transforms, ent, Vec3.Zero);
            SpriteData sp = hasFlash
                ? RenderComponentSystem.SpriteFromRegion(ent, in regFlash, new Vec2(72f, 72f), sc, GameLayerMask, overlayOrder: 24, depthTest: 0)
                : MakeFallbackSprite(ent, whiteTex, new Vec2(72f, 72f), ColorF.White, sc, 24);
            sp.BlendMode = SpriteBlendMode.Additive;
            sp.Visible = 0;
            v.Flashes[i] = new FlashVisual
            {
                Entity = ent,
                Sprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in sp),
                Active = 0,
            };
        }

        // 5. Pooled radial hit spark burst sprites (shares single main.bpack atlas -> 1 batch!)
        for (int i = 0; i < TargetPopViewState.MaxSparks; i++)
        {
            EntityId ent = EntitySystem.Spawn(ref w.Entities, sc);
            TransformSystem.Add(ref w.Transforms, ent, Vec3.Zero);
            SpriteData sp = hasSpark
                ? RenderComponentSystem.SpriteFromRegion(ent, in regSpark, new Vec2(22f, 22f), sc, GameLayerMask, overlayOrder: 26, depthTest: 0)
                : MakeFallbackSprite(ent, whiteTex, new Vec2(18f, 18f), ColorF.White, sc, 26);
            sp.BlendMode = SpriteBlendMode.Additive;
            sp.Visible = 0;
            v.Sparks[i] = new SparkVisual
            {
                Entity = ent,
                Sprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in sp),
                Active = 0,
            };
        }

        // 6. Pooled floating score popups (static TextAnimFlags.None for crisp readability!)
        for (int i = 0; i < TargetPopViewState.MaxPopups; i++)
        {
            EntityId ent = EntitySystem.Spawn(ref w.Entities, sc);
            TransformSystem.Add(ref w.Transforms, ent, Vec3.Zero);
            TextData td = MakeHudText(ent, v.MainFont, "+100", sc, 0.56f, TextAlignmentH.Center, overlayOrder: 30);
            td.Visible = 0;
            v.Popups[i] = new ScorePopupVisual
            {
                Entity = ent,
                Text = RenderComponentSystem.AddText(ref w.RenderComponents, in td),
                Active = 0,
            };
        }

        // 7. Live top-center HUD pill (Score | Timer | Combo)
        v.HudBarEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.HudBarEntity, new Vec3(virtualW * 0.5f, VirtualHeight - 44f, 0f));
        SpriteData hudSp = hasHud
            ? RenderComponentSystem.SpriteFromRegion(v.HudBarEntity, in regHud, new Vec2(620f, 66f), sc, GameLayerMask, overlayOrder: 35, depthTest: 0)
            : MakeFallbackSprite(v.HudBarEntity, whiteTex, new Vec2(620f, 66f), new ColorF(0.06f, 0.09f, 0.22f, 0.9f), sc, 35);
        v.HudBarSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in hudSp);

        v.HudStarEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.HudStarEntity, new Vec3(virtualW * 0.5f + 138f, VirtualHeight - 44f, 0f));
        SpriteData starSp = hasStar
            ? RenderComponentSystem.SpriteFromRegion(v.HudStarEntity, in regStar, new Vec2(32f, 32f), sc, GameLayerMask, overlayOrder: 36, depthTest: 0)
            : MakeFallbackSprite(v.HudStarEntity, whiteTex, new Vec2(24f, 24f), GoldGlow, sc, 36);
        starSp.Visible = 0;
        v.HudStarSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in starSp);

        v.ScoreTextEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.ScoreTextEntity, new Vec3(virtualW * 0.5f - 280f, VirtualHeight - 44f, 0f));
        TextData scoreTd = MakeHudText(v.ScoreTextEntity, v.MainFont, "SCORE 0", sc, 0.52f, TextAlignmentH.Left, overlayOrder: 37);
        v.ScoreText = RenderComponentSystem.AddText(ref w.RenderComponents, in scoreTd);

        v.TimerTextEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.TimerTextEntity, new Vec3(virtualW * 0.5f, VirtualHeight - 44f, 0f));
        TextData timerTd = MakeHudText(v.TimerTextEntity, v.MainFont, "60s", sc, 0.62f, TextAlignmentH.Center, overlayOrder: 37);
        timerTd.Color = CyanGlow;
        v.TimerText = RenderComponentSystem.AddText(ref w.RenderComponents, in timerTd);

        v.ComboTextEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.ComboTextEntity, new Vec3(virtualW * 0.5f + 280f, VirtualHeight - 44f, 0f));
        TextData comboTd = MakeHudText(v.ComboTextEntity, v.MainFont, "COMBO x1", sc, 0.50f, TextAlignmentH.Right, overlayOrder: 37);
        comboTd.Color = GoldGlow;
        v.ComboText = RenderComponentSystem.AddText(ref w.RenderComponents, in comboTd);

        // 8. Title Screen Card & Wall-Hittable Buttons
        v.TitleCardEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.TitleCardEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.72f, 0f));
        SpriteData tcSp = hasHud
            ? RenderComponentSystem.SpriteFromRegion(v.TitleCardEntity, in regHud, new Vec2(680f, 180f), sc, GameLayerMask, overlayOrder: 40, depthTest: 0)
            : MakeFallbackSprite(v.TitleCardEntity, whiteTex, new Vec2(680f, 180f), new ColorF(0.06f, 0.10f, 0.24f, 0.92f), sc, 40);
        v.TitleCardSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in tcSp);

        v.TitleHeaderEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.TitleHeaderEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.76f, 0f));
        TextData thTd = MakeHudText(v.TitleHeaderEntity, v.MainFont, "TARGET POP!", sc, 1.05f, TextAlignmentH.Center, overlayOrder: 42);
        thTd.Color = GoldGlow;
        v.TitleHeaderText = RenderComponentSystem.AddText(ref w.RenderComponents, in thTd);

        v.TitleSubEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.TitleSubEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.66f, 0f));
        TextData tsTd = MakeHudText(v.TitleSubEntity, v.MainFont, "THROW SOFT BALLS AT GLOWING BULLSEYES - 60s ROUND", sc, 0.42f, TextAlignmentH.Center, overlayOrder: 42);
        tsTd.Color = new ColorF(0.84f, 0.94f, 1.0f, 1.0f);
        v.TitleSubText = RenderComponentSystem.AddText(ref w.RenderComponents, in tsTd);

        WallCalibration.WallToCanvas(TargetPopSystems.PlayBtnU.ToFloat(), TargetPopSystems.PlayBtnV.ToFloat(), aspect, out float playX, out float playY);
        Vec2 playBtnSize = ComputeWallButtonSize(TargetPopSystems.PlayBtnHalfW, TargetPopSystems.PlayBtnHalfH, virtualW, maxW: 440f, maxH: 136f);
        v.PlayBtnEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.PlayBtnEntity, new Vec3(playX, playY, 0f));
        SpriteData pbSp = hasPlayBtn
            ? RenderComponentSystem.SpriteFromRegion(v.PlayBtnEntity, in regPlayBtn, playBtnSize, sc, GameLayerMask, overlayOrder: 41, depthTest: 0)
            : MakeFallbackSprite(v.PlayBtnEntity, whiteTex, playBtnSize, new ColorF(0.08f, 0.72f, 0.56f, 0.96f), sc, 41);
        v.PlayBtnSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in pbSp);

        v.PlayBtnLabelEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.PlayBtnLabelEntity, new Vec3(playX, playY, 0f));
        TextData plTd = MakeHudText(v.PlayBtnLabelEntity, v.MainFont, "THROW TO PLAY", sc, 0.68f, TextAlignmentH.Center, overlayOrder: 43);
        v.PlayBtnLabelText = RenderComponentSystem.AddText(ref w.RenderComponents, in plTd);

        WallCalibration.WallToCanvas(TargetPopSystems.KidsBtnU.ToFloat(), TargetPopSystems.KidsBtnV.ToFloat(), aspect, out float kidsX, out float kidsY);
        Vec2 kidsBtnSize = ComputeWallButtonSize(TargetPopSystems.KidsBtnHalfW, TargetPopSystems.KidsBtnHalfH, virtualW, maxW: 400f, maxH: 92f);
        v.KidsBtnEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.KidsBtnEntity, new Vec3(kidsX, kidsY, 0f));
        SpriteData kbSp = hasHud
            ? RenderComponentSystem.SpriteFromRegion(v.KidsBtnEntity, in regHud, kidsBtnSize, sc, GameLayerMask, overlayOrder: 41, depthTest: 0)
            : MakeFallbackSprite(v.KidsBtnEntity, whiteTex, kidsBtnSize, new ColorF(0.10f, 0.18f, 0.36f, 0.92f), sc, 41);
        v.KidsBtnSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in kbSp);

        v.KidsBtnLabelEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.KidsBtnLabelEntity, new Vec3(kidsX, kidsY, 0f));
        TextData klTd = MakeHudText(v.KidsBtnLabelEntity, v.MainFont, "KIDS MODE: OFF", sc, 0.50f, TextAlignmentH.Center, overlayOrder: 43);
        v.KidsBtnLabelText = RenderComponentSystem.AddText(ref w.RenderComponents, in klTd);

        // 9. RoundOver Card & Wall-Hittable PLAY AGAIN Button
        v.OverCardEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.OverCardEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.58f, 0f));
        SpriteData ocSp = hasHud
            ? RenderComponentSystem.SpriteFromRegion(v.OverCardEntity, in regHud, new Vec2(680f, 310f), sc, GameLayerMask, overlayOrder: 44, depthTest: 0)
            : MakeFallbackSprite(v.OverCardEntity, whiteTex, new Vec2(680f, 310f), new ColorF(0.06f, 0.10f, 0.24f, 0.94f), sc, 44);
        ocSp.Visible = 0;
        v.OverCardSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in ocSp);

        v.OverTitleEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.OverTitleEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.69f, 0f));
        TextData otTd = MakeHudText(v.OverTitleEntity, v.MainFont, "ROUND COMPLETE!", sc, 0.88f, TextAlignmentH.Center, overlayOrder: 46);
        otTd.Color = GoldGlow;
        otTd.Visible = 0;
        v.OverTitleText = RenderComponentSystem.AddText(ref w.RenderComponents, in otTd);

        v.OverStatsEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.OverStatsEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.53f, 0f));
        TextData osTd = MakeHudText(v.OverStatsEntity, v.MainFont, "SCORE 0", sc, 0.50f, TextAlignmentH.Center, overlayOrder: 46);
        osTd.Visible = 0;
        v.OverStatsText = RenderComponentSystem.AddText(ref w.RenderComponents, in osTd);

        WallCalibration.WallToCanvas(TargetPopSystems.ReplayBtnU.ToFloat(), TargetPopSystems.ReplayBtnV.ToFloat(), aspect, out float repX, out float repY);
        Vec2 replayBtnSize = ComputeWallButtonSize(TargetPopSystems.ReplayBtnHalfW, TargetPopSystems.ReplayBtnHalfH, virtualW, maxW: 450f, maxH: 136f);
        v.ReplayBtnEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.ReplayBtnEntity, new Vec3(repX, repY, 0f));
        SpriteData rbSp = hasPlayBtn
            ? RenderComponentSystem.SpriteFromRegion(v.ReplayBtnEntity, in regPlayBtn, replayBtnSize, sc, GameLayerMask, overlayOrder: 45, depthTest: 0)
            : MakeFallbackSprite(v.ReplayBtnEntity, whiteTex, replayBtnSize, new ColorF(0.08f, 0.72f, 0.56f, 0.96f), sc, 45);
        rbSp.Visible = 0;
        v.ReplayBtnSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in rbSp);

        v.ReplayBtnLabelEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.ReplayBtnLabelEntity, new Vec3(repX, repY, 0f));
        TextData rlTd = MakeHudText(v.ReplayBtnLabelEntity, v.MainFont, "PLAY AGAIN", sc, 0.72f, TextAlignmentH.Center, overlayOrder: 47);
        rlTd.Visible = 0;
        v.ReplayBtnLabelText = RenderComponentSystem.AddText(ref w.RenderComponents, in rlTd);

        v.LastScoreShown = -1;
        v.LastSecondsShown = -1;
        v.LastComboShown = -1;
        v.LastMultShown = -1;
        v.LastKidsShown = 255;
        v.LastModeShown = 255;
        v.LastConsumedEventSeq = v.Sim != null ? v.Sim->EventWriteSeq : 0;
    }

    public static void SyncView(ref TargetPopViewState v, ref EngineWorld w, in SensorGameHostContext host, float alpha)
    {
        _ = alpha;
        if (v.Sim == null)
        {
            return;
        }

        ref readonly TargetPopState sim = ref *v.Sim;
        float dt = host.DeltaTime > 0f && host.DeltaTime < 0.25f ? host.DeltaTime : (1f / 60f);
        v.VisualClock += dt;
        if (v.BorderFlashTimer > 0f)
        {
            v.BorderFlashTimer = DetMath.Max(0f, v.BorderFlashTimer - dt);
        }

        float vpW = host.Window != null && host.Window->PixelWidth > 0 ? host.Window->PixelWidth : host.RenderConfig.ViewportWidth;
        float vpH = host.Window != null && host.Window->PixelHeight > 0 ? host.Window->PixelHeight : host.RenderConfig.ViewportHeight;
        v.ViewportWidth = vpW > 1f ? vpW : 1280f;
        v.ViewportHeight = vpH > 1f ? vpH : 720f;

        float aspect = ComputeAspect(v.ViewportWidth, v.ViewportHeight);
        float virtualW = VirtualHeight * aspect;
        CameraSystem.SyncOrthographicUI(ref w.Cameras, v.GameCamera, virtualW, VirtualHeight);

        // 1. Backdrop & reactive perimeter wall frame
        if (v.BackdropEntity.IsValid && v.BackdropSprite.IsValid)
        {
            TransformSystem.SetLocalPosition(ref w.Transforms, v.BackdropEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.5f, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, v.BackdropSprite, new Vec2(virtualW, VirtualHeight));
            RenderComponentSystem.SetSpriteUvRect(ref w.RenderComponents, v.BackdropSprite, new Vec4(0f, 0f, virtualW / 128f, VirtualHeight / 128f));
        }

        if (v.FrameEntity.IsValid && v.FrameSprite.IsValid)
        {
            TransformSystem.SetLocalPosition(ref w.Transforms, v.FrameEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.5f, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, v.FrameSprite, new Vec2(DetMath.Max(64f, virtualW - 16f), VirtualHeight - 16f));

            ColorF baseFrame = sim.Mode == TargetPopMode.Playing && sim.TimeRemainingSec.ToFloat() <= 10f
                ? new ColorF(1.0f, 0.44f, 0.34f, 0.85f)
                : (sim.Multiplier >= 3 ? new ColorF(1.0f, 0.82f, 0.25f, 0.82f) : new ColorF(0.28f, 0.86f, 1.0f, 0.68f));
            if (v.BorderFlashTimer > 0f)
            {
                baseFrame = ColorF.Lerp(baseFrame, ColorF.White, DetMath.Clamp01(v.BorderFlashTimer / 0.22f) * 0.55f);
            }

            RenderComponentSystem.SetSpriteColor(ref w.RenderComponents, v.FrameSprite, baseFrame);
        }

        // 2. Drain deterministic simulation events into splashes, sparks, popups, and SFX
        DrainEvents(ref v, ref w, in sim, in host, aspect);

        // 3. Sync active bullseye targets
        SyncTargets(ref v, ref w, in sim, aspect, virtualW);

        // 4. Step & sync pooled impact rings, flashes, sparks, and floating score popups
        StepImpactVisuals(ref v, ref w, aspect, dt);

        // 5. Sync HUD, Title, and RoundOver screens
        SyncUiScreens(ref v, ref w, in sim, aspect, virtualW);
    }

    public static void ExtractRender(ref TargetPopViewState v, in SensorGameHostContext host)
    {
        if (host.ActiveClearColor != null)
        {
            *host.ActiveClearColor = v.ClearColor;
        }

        if (host.ActiveLighting != null)
        {
            *host.ActiveLighting = v.Lighting;
        }

        if (host.ActivePostFx != null)
        {
            *host.ActivePostFx = v.PostFx;
        }
    }

    private static void SyncTargets(
        ref TargetPopViewState v,
        ref EngineWorld w,
        in TargetPopState sim,
        float aspect,
        float virtualW)
    {
        bool playing = sim.Mode == TargetPopMode.Playing;
        // Scale circular target diameter from Min(virtualW, VirtualHeight * 1.5f) so visual rims stay strictly
        // inside the 3:2 physical circular hitbox on 16:9, 3:2, and 4:3 displays alike.
        float targetScaleW = MathF.Min(virtualW, VirtualHeight * 1.5f);
        for (int i = 0; i < TargetPopState.MaxTargetSlots; i++)
        {
            ref TargetVisualSlot tv = ref v.TargetVisuals[i];
            ref readonly TargetSlot slot = ref sim.Targets[i];

            if (!playing || slot.Active == 0)
            {
                RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, tv.Sprite, false);
                continue;
            }

            // Switch atlas sub-rect when target kind changes in this slot
            if (tv.LastKind != (byte)slot.Kind)
            {
                tv.LastKind = (byte)slot.Kind;
                SpriteData* spPtr = RenderComponentSystem.TryGetSprite(in w.RenderComponents, tv.Sprite);
                if (spPtr != null)
                {
                    if (slot.Kind == TargetKind.Gold && v.HasGoldReg != 0)
                    {
                        spPtr->Texture = v.RegGold.AtlasTexture;
                        spPtr->UvRect = v.RegGold.UvRect;
                    }
                    else if (slot.Kind == TargetKind.Cyan && v.HasCyanReg != 0)
                    {
                        spPtr->Texture = v.RegCyan.AtlasTexture;
                        spPtr->UvRect = v.RegCyan.UvRect;
                    }
                    else if (v.HasCoralReg != 0)
                    {
                        spPtr->Texture = v.RegCoral.AtlasTexture;
                        spPtr->UvRect = v.RegCoral.UvRect;
                    }
                }
            }

            float age = slot.AgeSec.ToFloat();
            float life = DetMath.Max(0.25f, slot.LifetimeSec.ToFloat());
            float rem = DetMath.Max(0f, life - age);

            // Smooth OutCubic pop-in over 0.18s + gentle breathing pulse
            float popT = DetMath.Clamp01(age / 0.18f);
            float invPop = 1f - popT;
            float spawnScale = 0.25f + 0.75f * (1f - invPop * invPop * invPop);
            float pulse = 1.0f + (slot.Kind == TargetKind.Gold ? 0.065f : 0.035f) * DetMath.Sin(v.VisualClock * 5.2f + i * 1.1f);
            float expireFade = rem < 0.85f ? (0.45f + 0.55f * (rem / 0.85f)) : 1.0f;

            // Visual diameter slightly tighter (~92%) than generous physical hitbox so throws feel forgiving
            float diam = slot.RadiusU.ToFloat() * 2f * targetScaleW * 0.92f * spawnScale * pulse;
            WallCalibration.WallToCanvas(slot.U.ToFloat(), slot.V.ToFloat(), aspect, out float tx, out float ty);

            TransformSystem.SetLocalPosition(ref w.Transforms, tv.Entity, new Vec3(tx, ty, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, tv.Sprite, new Vec2(diam, diam));
            RenderComponentSystem.SetSpriteColor(ref w.RenderComponents, tv.Sprite, new ColorF(1f, 1f, 1f, expireFade));
            RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, tv.Sprite, true);
        }
    }

    private static void DrainEvents(
        ref TargetPopViewState v,
        ref EngineWorld w,
        in TargetPopState sim,
        in SensorGameHostContext host,
        float aspect)
    {
        ulong writeSeq = sim.EventWriteSeq;
        if (v.LastConsumedEventSeq > writeSeq)
        {
            v.LastConsumedEventSeq = writeSeq;
        }

        if (writeSeq - v.LastConsumedEventSeq > TargetPopState.EventRingCapacity)
        {
            v.LastConsumedEventSeq = writeSeq - TargetPopState.EventRingCapacity;
        }

        // SensorHub already applies AudioSystem.SetMasterVolume / SetMasterMuted on the shared master bus;
        // pass clean base SFX gain (never multiply by MasterVolume again) and use IsSoundEnabled as a fast skip.
        bool soundOn = host.RuntimeFlags.IsSoundEnabled && host.Audio != null;

        while (v.LastConsumedEventSeq < writeSeq)
        {
            int idx = (int)(v.LastConsumedEventSeq % TargetPopState.EventRingCapacity);
            v.LastConsumedEventSeq++;
            TargetPopEvent ev = sim.Events[idx];
            float pan = DetMath.Clamp(ev.U * 2f - 1f, -0.7f, 0.7f);

            switch (ev.Kind)
            {
                case TargetPopEventKind.TargetHit:
                {
                    ColorF col = ev.TargetKind switch
                    {
                        TargetKind.Gold => GoldGlow,
                        TargetKind.Cyan => CyanGlow,
                        _ => CoralGlow,
                    };
                    bool isGold = ev.TargetKind == TargetKind.Gold;
                    SpawnRing(ref v, ref w, ev.U, ev.V, isHit: true, isGold ? 260f : 210f, isGold ? 0.50f : 0.42f, col);
                    SpawnFlash(ref v, ev.U, ev.V, isGold ? 160f : 120f, 0.18f, col);
                    SpawnSparks(ref v, ev.U, ev.V, aspect, isGold ? 14 : 10, col);
                    SpawnScorePopup(ref v, ref w, ev.U, ev.V, aspect, ev.Points, ev.Multiplier, isGold, col);
                    v.BorderFlashTimer = isGold ? 0.22f : 0.12f;

                    if (soundOn)
                    {
                        float comboPitch = DetMath.Clamp(0.96f + ev.Combo * 0.035f, 0.96f, 1.55f);
                        AudioClipHandle clip = isGold ? v.SfxGoldBurst : v.SfxHitPop;
                        if (clip.IsValid)
                        {
                            AudioSystem.PlayOneShot(host.Audio, clip, volume: 0.90f, pitch: isGold ? 1.0f : comboPitch, pan: pan, bus: AudioBus.Sfx);
                        }
                    }
                    break;
                }
                case TargetPopEventKind.ComboMilestone:
                {
                    if (soundOn && v.SfxComboChime.IsValid)
                    {
                        AudioSystem.PlayOneShot(host.Audio, v.SfxComboChime, volume: 0.80f, pitch: 1.0f + (ev.Multiplier - 2) * 0.08f, pan: 0f, bus: AudioBus.Sfx);
                    }
                    break;
                }
                case TargetPopEventKind.WallMiss:
                {
                    SpawnRing(ref v, ref w, ev.U, ev.V, isHit: false, 118f, 0.34f, MissBlue);
                    if (soundOn && v.SfxMissThud.IsValid)
                    {
                        AudioSystem.PlayOneShot(host.Audio, v.SfxMissThud, volume: 0.55f, pitch: 0.95f + v.VisualRng.NextFloat01() * 0.10f, pan: pan, bus: AudioBus.Sfx);
                    }
                    break;
                }
                case TargetPopEventKind.RoundStarted:
                {
                    v.BorderFlashTimer = 0.22f;
                    if (soundOn && v.SfxRoundStart.IsValid)
                    {
                        AudioSystem.PlayOneShot(host.Audio, v.SfxRoundStart, volume: 0.85f, pitch: 1.0f, pan: 0f, bus: AudioBus.Ui);
                    }
                    break;
                }
                case TargetPopEventKind.CountdownTick:
                {
                    if (soundOn && v.SfxCountdownTick.IsValid)
                    {
                        AudioSystem.PlayOneShot(host.Audio, v.SfxCountdownTick, volume: 0.72f, pitch: ev.CountdownSec <= 2 ? 1.18f : 1.0f, pan: 0f, bus: AudioBus.Ui);
                    }
                    break;
                }
                case TargetPopEventKind.RoundEnded:
                {
                    v.BorderFlashTimer = 0.22f;
                    if (soundOn && v.SfxRoundEnd.IsValid)
                    {
                        AudioSystem.PlayOneShot(host.Audio, v.SfxRoundEnd, volume: 0.90f, pitch: 1.0f, pan: 0f, bus: AudioBus.Ui);
                    }
                    break;
                }
                case TargetPopEventKind.KindergartenToggled:
                {
                    SpawnRing(ref v, ref w, ev.U, ev.V, isHit: true, 150f, 0.34f, CyanGlow);
                    if (soundOn && v.SfxComboChime.IsValid)
                    {
                        AudioSystem.PlayOneShot(host.Audio, v.SfxComboChime, volume: 0.65f, pitch: ev.Points != 0 ? 1.15f : 0.90f, pan: 0f, bus: AudioBus.Ui);
                    }
                    break;
                }
            }
        }
    }

    private static void SpawnRing(
        ref TargetPopViewState v,
        ref EngineWorld w,
        float u,
        float vCoord,
        bool isHit,
        float maxDiam,
        float life,
        ColorF color)
    {
        int slot = v.RingCursor % TargetPopViewState.MaxRings;
        v.RingCursor++;
        ref SplashRingVisual r = ref v.Rings[slot];
        r.U = u;
        r.V = vCoord;
        r.AgeSec = 0f;
        r.LifetimeSec = life;
        r.MaxDiamPx = maxDiam;
        r.BaseColor = color;
        r.IsHit = (byte)(isHit ? 1 : 0);
        r.Active = 1;

        SpriteData* spPtr = RenderComponentSystem.TryGetSprite(in w.RenderComponents, r.Sprite);
        if (spPtr != null)
        {
            if (isHit && v.HasSplashReg != 0)
            {
                spPtr->Texture = v.RegSplash.AtlasTexture;
                spPtr->UvRect = v.RegSplash.UvRect;
            }
            else if (!isHit && v.HasMissReg != 0)
            {
                spPtr->Texture = v.RegMissRipple.AtlasTexture;
                spPtr->UvRect = v.RegMissRipple.UvRect;
            }
        }
    }

    private static void SpawnFlash(ref TargetPopViewState v, float u, float vCoord, float maxDiam, float life, ColorF color)
    {
        int slot = v.FlashCursor % TargetPopViewState.MaxFlashes;
        v.FlashCursor++;
        ref FlashVisual f = ref v.Flashes[slot];
        f.U = u;
        f.V = vCoord;
        f.AgeSec = 0f;
        f.LifetimeSec = life;
        f.MaxDiamPx = maxDiam;
        f.BaseColor = color;
        f.Active = 1;
    }

    private static void SpawnSparks(ref TargetPopViewState v, float u, float vCoord, float aspect, int count, ColorF color)
    {
        WallCalibration.WallToCanvas(u, vCoord, aspect, out float cx, out float cy);
        for (int i = 0; i < count; i++)
        {
            int slot = v.SparkCursor % TargetPopViewState.MaxSparks;
            v.SparkCursor++;
            float ang = (i * (DetMath.TwoPi / count)) + v.VisualRng.NextRange(-0.22f, 0.22f);
            float speed = v.VisualRng.NextRange(170f, 360f);

            ref SparkVisual sp = ref v.Sparks[slot];
            sp.X = cx;
            sp.Y = cy;
            sp.Vx = DetMath.Cos(ang) * speed;
            sp.Vy = DetMath.Sin(ang) * speed;
            sp.SizePx = v.VisualRng.NextRange(16f, 28f);
            sp.AgeSec = 0f;
            sp.LifetimeSec = v.VisualRng.NextRange(0.26f, 0.42f);
            sp.BaseColor = color;
            sp.Active = 1;
        }
    }

    private static void SpawnScorePopup(
        ref TargetPopViewState v,
        ref EngineWorld w,
        float u,
        float vCoord,
        float aspect,
        int points,
        int multiplier,
        bool isGold,
        ColorF color)
    {
        int slot = v.PopupCursor % TargetPopViewState.MaxPopups;
        v.PopupCursor++;
        WallCalibration.WallToCanvas(u, vCoord, aspect, out float px, out float py);

        ref ScorePopupVisual p = ref v.Popups[slot];
        p.StartX = px;
        p.StartY = py + 12f;
        p.AgeSec = 0f;
        p.LifetimeSec = isGold ? 0.85f : 0.65f;
        p.BaseColor = isGold ? GoldGlow : ColorF.Lerp(color, ColorF.White, 0.45f);
        p.Active = 1;

        Span<char> buf = stackalloc char[32];
        var dw = new DiagnosticsWriter(buf);
        if (isGold)
        {
            dw.Append("GOLD +");
        }
        else
        {
            dw.AppendChar('+');
        }

        dw.AppendInt(points);
        if (multiplier > 1)
        {
            dw.Append(" x");
            dw.AppendInt(multiplier);
        }

        RenderComponentSystem.SetText(ref w.RenderComponents, p.Text, dw.WrittenSpan);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, p.Text, true);
    }

    private static void StepImpactVisuals(ref TargetPopViewState v, ref EngineWorld w, float aspect, float dt)
    {
        // Expanding splash & miss rings
        for (int i = 0; i < TargetPopViewState.MaxRings; i++)
        {
            ref SplashRingVisual r = ref v.Rings[i];
            if (r.Active == 0)
            {
                continue;
            }

            r.AgeSec += dt;
            if (r.AgeSec >= r.LifetimeSec)
            {
                r.Active = 0;
                RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, r.Sprite, false);
                continue;
            }

            float t = DetMath.Clamp01(r.AgeSec / r.LifetimeSec);
            float inv = 1f - t;
            float ease = 1f - inv * inv * inv; // OutCubic
            float diam = DetMath.Lerp(32f, r.MaxDiamPx, ease);
            ColorF col = new ColorF(r.BaseColor.R, r.BaseColor.G, r.BaseColor.B, r.BaseColor.A * inv);

            WallCalibration.WallToCanvas(r.U, r.V, aspect, out float rx, out float ry);
            TransformSystem.SetLocalPosition(ref w.Transforms, r.Entity, new Vec3(rx, ry, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, r.Sprite, new Vec2(diam, diam));
            RenderComponentSystem.SetSpriteColor(ref w.RenderComponents, r.Sprite, col);
            RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, r.Sprite, true);
        }

        // Core flashes
        for (int i = 0; i < TargetPopViewState.MaxFlashes; i++)
        {
            ref FlashVisual f = ref v.Flashes[i];
            if (f.Active == 0)
            {
                continue;
            }

            f.AgeSec += dt;
            if (f.AgeSec >= f.LifetimeSec)
            {
                f.Active = 0;
                RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, f.Sprite, false);
                continue;
            }

            float t = DetMath.Clamp01(f.AgeSec / f.LifetimeSec);
            float inv = 1f - t;
            float diam = f.MaxDiamPx * (0.55f + 0.65f * t);
            ColorF col = new ColorF(f.BaseColor.R, f.BaseColor.G, f.BaseColor.B, 0.92f * inv * inv);

            WallCalibration.WallToCanvas(f.U, f.V, aspect, out float fx, out float fy);
            TransformSystem.SetLocalPosition(ref w.Transforms, f.Entity, new Vec3(fx, fy, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, f.Sprite, new Vec2(diam, diam));
            RenderComponentSystem.SetSpriteColor(ref w.RenderComponents, f.Sprite, col);
            RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, f.Sprite, true);
        }

        // Radial sparks
        float drag = DetMath.Clamp01(1f - dt * 4.5f);
        for (int i = 0; i < TargetPopViewState.MaxSparks; i++)
        {
            ref SparkVisual sp = ref v.Sparks[i];
            if (sp.Active == 0)
            {
                continue;
            }

            sp.AgeSec += dt;
            if (sp.AgeSec >= sp.LifetimeSec)
            {
                sp.Active = 0;
                RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, sp.Sprite, false);
                continue;
            }

            sp.X += sp.Vx * dt;
            sp.Y += sp.Vy * dt;
            sp.Vx *= drag;
            sp.Vy = (sp.Vy - 280f * dt) * drag;

            float inv = 1f - DetMath.Clamp01(sp.AgeSec / sp.LifetimeSec);
            float sz = sp.SizePx * (0.35f + 0.65f * inv);
            ColorF col = new ColorF(sp.BaseColor.R, sp.BaseColor.G, sp.BaseColor.B, inv);

            TransformSystem.SetLocalPosition(ref w.Transforms, sp.Entity, new Vec3(sp.X, sp.Y, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, sp.Sprite, new Vec2(sz, sz));
            RenderComponentSystem.SetSpriteColor(ref w.RenderComponents, sp.Sprite, col);
            RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, sp.Sprite, true);
        }

        // Floating static score popups
        for (int i = 0; i < TargetPopViewState.MaxPopups; i++)
        {
            ref ScorePopupVisual p = ref v.Popups[i];
            if (p.Active == 0)
            {
                continue;
            }

            p.AgeSec += dt;
            if (p.AgeSec >= p.LifetimeSec)
            {
                p.Active = 0;
                RenderComponentSystem.SetTextVisible(ref w.RenderComponents, p.Text, false);
                continue;
            }

            float t = DetMath.Clamp01(p.AgeSec / p.LifetimeSec);
            float inv = 1f - t;
            float rise = 62f * (1f - inv * inv * inv);
            TransformSystem.SetLocalPosition(ref w.Transforms, p.Entity, new Vec3(p.StartX, p.StartY + rise, 0f));
            RenderComponentSystem.SetTextColor(
                ref w.RenderComponents,
                p.Text,
                new ColorF(p.BaseColor.R, p.BaseColor.G, p.BaseColor.B, inv));
        }
    }

    private static void SyncUiScreens(
        ref TargetPopViewState v,
        ref EngineWorld w,
        in TargetPopState sim,
        float aspect,
        float virtualW)
    {
        bool isTitle = sim.Mode == TargetPopMode.Title;
        bool isPlaying = sim.Mode == TargetPopMode.Playing;
        bool isOver = sim.Mode == TargetPopMode.RoundOver;

        // Top HUD bar (visible during Playing)
        RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, v.HudBarSprite, isPlaying);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.ScoreText, isPlaying);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.TimerText, isPlaying);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.ComboText, isPlaying);
        RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, v.HudStarSprite, isPlaying && sim.Combo >= 2);

        if (isPlaying)
        {
            float hudY = VirtualHeight - 44f;
            TransformSystem.SetLocalPosition(ref w.Transforms, v.HudBarEntity, new Vec3(virtualW * 0.5f, hudY, 0f));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.ScoreTextEntity, new Vec3(virtualW * 0.5f - 280f, hudY, 0f));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.TimerTextEntity, new Vec3(virtualW * 0.5f, hudY, 0f));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.HudStarEntity, new Vec3(virtualW * 0.5f + 132f, hudY, 0f));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.ComboTextEntity, new Vec3(virtualW * 0.5f + 280f, hudY, 0f));

            if (sim.Score != v.LastScoreShown)
            {
                Span<char> buf = stackalloc char[32];
                var dw = new DiagnosticsWriter(buf);
                dw.Append("SCORE ");
                dw.AppendInt(sim.Score);
                RenderComponentSystem.SetText(ref w.RenderComponents, v.ScoreText, dw.WrittenSpan);
                v.LastScoreShown = sim.Score;
            }

            int secs = (int)MathF.Ceiling(sim.TimeRemainingSec.ToFloat());
            if (secs < 0)
            {
                secs = 0;
            }

            if (secs != v.LastSecondsShown)
            {
                Span<char> buf = stackalloc char[16];
                var dw = new DiagnosticsWriter(buf);
                dw.AppendInt(secs);
                dw.AppendChar('s');
                RenderComponentSystem.SetText(ref w.RenderComponents, v.TimerText, dw.WrittenSpan);
                RenderComponentSystem.SetTextColor(ref w.RenderComponents, v.TimerText, secs <= 10 ? CoralGlow : CyanGlow);
                v.LastSecondsShown = secs;
            }

            if (sim.Combo != v.LastComboShown || sim.Multiplier != v.LastMultShown)
            {
                Span<char> buf = stackalloc char[32];
                var dw = new DiagnosticsWriter(buf);
                dw.Append("x");
                dw.AppendInt(sim.Multiplier);
                if (sim.Combo > 0)
                {
                    dw.Append(" (");
                    dw.AppendInt(sim.Combo);
                    dw.AppendChar(')');
                }

                RenderComponentSystem.SetText(ref w.RenderComponents, v.ComboText, dw.WrittenSpan);
                RenderComponentSystem.SetTextColor(ref w.RenderComponents, v.ComboText, sim.Multiplier >= 3 ? GoldGlow : CyanGlow);
                v.LastComboShown = sim.Combo;
                v.LastMultShown = sim.Multiplier;
            }
        }

        // Title screen
        RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, v.TitleCardSprite, isTitle);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.TitleHeaderText, isTitle);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.TitleSubText, isTitle);
        RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, v.PlayBtnSprite, isTitle);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.PlayBtnLabelText, isTitle);
        RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, v.KidsBtnSprite, isTitle);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.KidsBtnLabelText, isTitle);

        if (isTitle)
        {
            float btnPulse = 1.0f + 0.025f * DetMath.Sin(v.VisualClock * 3.8f);
            TransformSystem.SetLocalPosition(ref w.Transforms, v.TitleCardEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.72f, 0f));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.TitleHeaderEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.76f, 0f));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.TitleSubEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.66f, 0f));

            WallCalibration.WallToCanvas(TargetPopSystems.PlayBtnU.ToFloat(), TargetPopSystems.PlayBtnV.ToFloat(), aspect, out float playX, out float playY);
            Vec2 playBtnSize = ComputeWallButtonSize(TargetPopSystems.PlayBtnHalfW, TargetPopSystems.PlayBtnHalfH, virtualW, maxW: 440f, maxH: 136f);
            TransformSystem.SetLocalPosition(ref w.Transforms, v.PlayBtnEntity, new Vec3(playX, playY, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, v.PlayBtnSprite, new Vec2(playBtnSize.X * btnPulse, playBtnSize.Y * btnPulse));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.PlayBtnLabelEntity, new Vec3(playX, playY, 0f));

            WallCalibration.WallToCanvas(TargetPopSystems.KidsBtnU.ToFloat(), TargetPopSystems.KidsBtnV.ToFloat(), aspect, out float kidsX, out float kidsY);
            Vec2 kidsBtnSize = ComputeWallButtonSize(TargetPopSystems.KidsBtnHalfW, TargetPopSystems.KidsBtnHalfH, virtualW, maxW: 400f, maxH: 92f);
            TransformSystem.SetLocalPosition(ref w.Transforms, v.KidsBtnEntity, new Vec3(kidsX, kidsY, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, v.KidsBtnSprite, kidsBtnSize);
            TransformSystem.SetLocalPosition(ref w.Transforms, v.KidsBtnLabelEntity, new Vec3(kidsX, kidsY, 0f));

            if (sim.EffectiveKindergarten != v.LastKidsShown)
            {
                bool kids = sim.EffectiveKindergarten != 0;
                RenderComponentSystem.SetText(ref w.RenderComponents, v.KidsBtnLabelText, kids ? "KIDS MODE: ON (LOWER 75%)" : "KIDS MODE: OFF");
                RenderComponentSystem.SetTextColor(ref w.RenderComponents, v.KidsBtnLabelText, kids ? GoldGlow : ColorF.White);
                v.LastKidsShown = sim.EffectiveKindergarten;
            }
        }

        // RoundOver summary + wall-hittable PLAY AGAIN button
        RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, v.OverCardSprite, isOver);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.OverTitleText, isOver);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.OverStatsText, isOver);
        RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, v.ReplayBtnSprite, isOver);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.ReplayBtnLabelText, isOver);

        if (isOver)
        {
            TransformSystem.SetLocalPosition(ref w.Transforms, v.OverCardEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.60f, 0f));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.OverTitleEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.72f, 0f));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.OverStatsEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.56f, 0f));

            WallCalibration.WallToCanvas(TargetPopSystems.ReplayBtnU.ToFloat(), TargetPopSystems.ReplayBtnV.ToFloat(), aspect, out float repX, out float repY);
            Vec2 replayBtnSize = ComputeWallButtonSize(TargetPopSystems.ReplayBtnHalfW, TargetPopSystems.ReplayBtnHalfH, virtualW, maxW: 450f, maxH: 136f);
            float repPulse = 1.0f + 0.025f * DetMath.Sin(v.VisualClock * 3.8f);
            TransformSystem.SetLocalPosition(ref w.Transforms, v.ReplayBtnEntity, new Vec3(repX, repY, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, v.ReplayBtnSprite, new Vec2(replayBtnSize.X * repPulse, replayBtnSize.Y * repPulse));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.ReplayBtnLabelEntity, new Vec3(repX, repY, 0f));

            if (v.LastModeShown != (byte)TargetPopMode.RoundOver)
            {
                int totalThrows = sim.Hits + sim.Misses;
                int accPct = totalThrows > 0 ? (sim.Hits * 100) / totalThrows : 0;
                Span<char> buf = stackalloc char[160];
                var dw = new DiagnosticsWriter(buf);
                dw.Append("SCORE ");
                dw.AppendInt(sim.Score);
                dw.Append("   |   BEST ");
                dw.AppendInt(sim.BestScore);
                dw.AppendChar('\n');
                dw.Append("HITS ");
                dw.AppendInt(sim.Hits);
                dw.Append("   |   ACC ");
                dw.AppendInt(accPct);
                dw.Append("%   |   MAX COMBO ");
                dw.AppendInt(sim.BestCombo);
                RenderComponentSystem.SetText(ref w.RenderComponents, v.OverStatsText, dw.WrittenSpan);
            }
        }

        v.LastModeShown = (byte)sim.Mode;
    }

    private static SpriteData MakeFallbackSprite(
        EntityId entity,
        TextureHandle tex,
        Vec2 size,
        ColorF color,
        SceneId scene,
        short overlayOrder) => new SpriteData
        {
            Entity = entity,
            OwnerScene = scene,
            Texture = tex,
            Size = size,
            Pivot = new Vec2(0.5f, 0.5f),
            UvRect = new Vec4(0f, 0f, 1f, 1f),
            Color = color,
            LayerMask = GameLayerMask,
            OverlayOrder = overlayOrder,
            BlendMode = SpriteBlendMode.AlphaBlend,
            DrawMode = SpriteDrawMode.Simple,
            DepthTest = 0,
            Visible = 1,
        };

    private static TextData MakeHudText(
        EntityId entity,
        FontHandle font,
        ReadOnlySpan<char> text,
        SceneId scene,
        float scale,
        TextAlignmentH alignH,
        short overlayOrder)
    {
        TextData td = RenderComponentSystem.DefaultHudText(entity, font, text, scene);
        td.FontScale = scale;
        td.AlignH = alignH;
        td.AlignV = TextAlignmentV.Middle;
        td.LayerMask = GameLayerMask;
        td.OverlayOrder = overlayOrder;
        td.Color = ColorF.White;
        td.OutlineColor = new ColorF(0.03f, 0.05f, 0.14f, 1.0f);
        td.OutlineWidth = 0.12f;
        td.AnimFlags = TextAnimFlags.None; // Static crisp HUD text by default
        return td;
    }

    private static Vec2 ComputeWallButtonSize(Fix32 halfW, Fix32 halfH, float virtualW, float maxW, float maxH)
    {
        float hitW = halfW.ToFloat() * 2f * virtualW;
        float hitH = halfH.ToFloat() * 2f * VirtualHeight;
        float w = DetMath.Clamp(hitW * 0.92f, DetMath.Min(160f, hitW * 0.92f), maxW);
        float h = DetMath.Clamp(hitH * 0.92f, DetMath.Min(64f, hitH * 0.92f), maxH);
        return new Vec2(w, h);
    }

    private static float ComputeAspect(float width, float height) =>
        width > 1f && height > 1f ? width / height : (16f / 9f);
}
