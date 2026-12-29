using System;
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
using GameTemplate.Simulation;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Debug;
using SensorGame.Sdk.Wall;

namespace GameTemplate.View;

/// <summary>
/// Pure Data + Systems presentation layer for <c>sensor-game-template</c>.
/// Renders strictly on the Game 2D camera (<c>DepthOrder 100</c>, <c>LayerMask 1u &lt;&lt; 31</c>)
/// so SensorHub's permanent overlay (<c>DepthOrder 110</c>, <c>LayerMask 1u &lt;&lt; 29</c>)
/// and ProfilerOverlay (<c>DepthOrder 1000</c>, <c>LayerMask 1u &lt;&lt; 30</c>) render cleanly on top.
/// </summary>
public static unsafe class TemplateViewSystems
{
    public const float VirtualHeight = WallCalibration.DefaultVirtualHeight; // 720f
    public const uint GameLayerMask = RenderConfig.DefaultGameHudLayerMask;  // 1u << 31
    public const int GameDepthOrder = RenderConfig.DefaultGameHudDepthOrder; // 100

    public static void LoadAudioClips(ref TemplateViewState v, AudioState* audio)
    {
        if (audio == null)
        {
            return;
        }

        DecodedPcmData hitTone = WavDecoder.GenerateSineWave(frequencyHz: 660f, durationSeconds: 0.10f, sampleRate: 48000, amplitude: 0.35f, channels: 1);
        v.SfxHit = AudioSystem.CreateClipFromDecoded(audio, ref hitTone, StringId.Hash("template_hit"));

        DecodedPcmData missTone = WavDecoder.GenerateSineWave(frequencyHz: 180f, durationSeconds: 0.08f, sampleRate: 48000, amplitude: 0.25f, channels: 1);
        v.SfxMiss = AudioSystem.CreateClipFromDecoded(audio, ref missTone, StringId.Hash("template_miss"));
    }

    public static void UnloadGameAudioAndShaders(ref TemplateViewState v, in SensorGameHostContext host)
    {
        if (host.Audio != null)
        {
            if (v.SfxHit.IsValid)
            {
                AudioSystem.UnloadClip(host.Audio, v.SfxHit);
                v.SfxHit = AudioClipHandle.Invalid;
            }

            if (v.SfxMiss.IsValid)
            {
                AudioSystem.UnloadClip(host.Audio, v.SfxMiss);
                v.SfxMiss = AudioClipHandle.Invalid;
            }
        }

        if (v.CustomShader.IsValid && host.Gpu != null)
        {
            ShaderSystem.ReleaseShader(ref *host.Gpu, v.CustomShader);
            v.CustomShader = ShaderHandle.Invalid;
        }
    }

    public static void OnMainLoad(ref SceneContext ctx)
    {
        ref TemplateViewState v = ref ctx.GetUserData<TemplateViewState>();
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

        // Tiled arena backdrop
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

        // Wall perimeter glow frame
        v.FrameEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.FrameEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.5f, 0f));
        if (AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("wall_frame"), out SpriteRegionData frameReg))
        {
            SpriteData fSp = RenderComponentSystem.SpriteFromRegion(
                v.FrameEntity, in frameReg, new Vec2(virtualW - 18f, VirtualHeight - 18f), sc, GameLayerMask, overlayOrder: 2, depthTest: 0);
            fSp.DrawMode = SpriteDrawMode.SlicedNoCenter;
            fSp.Color = new ColorF(0.35f, 0.85f, 1.0f, 0.65f);
            v.FrameSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in fSp);
        }

        // Active target disc
        v.TargetEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.TargetEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.5f, 0f));
        if (AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("target_disc"), out SpriteRegionData targetReg))
        {
            SpriteData tSp = RenderComponentSystem.SpriteFromRegion(
                v.TargetEntity, in targetReg, new Vec2(128f, 128f), sc, GameLayerMask, overlayOrder: 10, depthTest: 0);
            v.TargetSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in tSp);
        }
        else
        {
            v.TargetSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, new SpriteData
            {
                Entity = v.TargetEntity,
                OwnerScene = sc,
                Texture = whiteTex,
                Size = new Vec2(120f, 120f),
                Pivot = new Vec2(0.5f, 0.5f),
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = new ColorF(0.18f, 0.88f, 1.0f, 1.0f),
                LayerMask = GameLayerMask,
                OverlayOrder = 10,
                DepthTest = 0,
                Visible = 1,
            });
        }

        // Pooled impact confirmation ripples
        bool hasRippleReg = AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("ripple_ring"), out SpriteRegionData rippleReg);
        for (int i = 0; i < TemplateViewState.MaxRipples; i++)
        {
            EntityId rEnt = EntitySystem.Spawn(ref w.Entities, sc);
            TransformSystem.Add(ref w.Transforms, rEnt, Vec3.Zero);
            SpriteData rSp = hasRippleReg
                ? RenderComponentSystem.SpriteFromRegion(rEnt, in rippleReg, new Vec2(48f, 48f), sc, GameLayerMask, overlayOrder: 20, depthTest: 0)
                : new SpriteData
                {
                    Entity = rEnt,
                    OwnerScene = sc,
                    Texture = whiteTex,
                    Size = new Vec2(48f, 48f),
                    Pivot = new Vec2(0.5f, 0.5f),
                    UvRect = new Vec4(0f, 0f, 1f, 1f),
                    LayerMask = GameLayerMask,
                    OverlayOrder = 20,
                    DepthTest = 0,
                };
            rSp.BlendMode = SpriteBlendMode.Additive;
            rSp.Visible = 0;
            v.Ripples[i] = new TemplateRippleVisual
            {
                Entity = rEnt,
                Sprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in rSp),
                Active = 0,
            };
        }

        // Top-center HUD panel (keeps TopLeft & TopRight clear for Hub overlay & ProfilerOverlay)
        bool hasPanelReg = AssetSystem.TryFindSpriteRegion(in w.Assets, StringId.Hash("panel_frame"), out SpriteRegionData panelReg);
        v.HudPanelEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.HudPanelEntity, new Vec3(virtualW * 0.5f, VirtualHeight - 44f, 0f));
        SpriteData hudSp = hasPanelReg
            ? RenderComponentSystem.SpriteFromRegion(v.HudPanelEntity, in panelReg, new Vec2(420f, 62f), sc, GameLayerMask, overlayOrder: 30, depthTest: 0)
            : new SpriteData
            {
                Entity = v.HudPanelEntity,
                OwnerScene = sc,
                Texture = whiteTex,
                Size = new Vec2(420f, 62f),
                Pivot = new Vec2(0.5f, 0.5f),
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = new ColorF(0.06f, 0.10f, 0.22f, 0.88f),
                LayerMask = GameLayerMask,
                OverlayOrder = 30,
                DepthTest = 0,
                Visible = 1,
            };
        v.HudPanelSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in hudSp);

        v.ScoreTextEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.ScoreTextEntity, new Vec3(virtualW * 0.5f - 175f, VirtualHeight - 44f, 0f));
        TextData scoreTd = MakeHudText(v.ScoreTextEntity, v.MainFont, "SCORE 0", sc, 0.55f, TextAlignmentH.Left, overlayOrder: 32);
        v.ScoreText = RenderComponentSystem.AddText(ref w.RenderComponents, in scoreTd);

        v.TimerTextEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.TimerTextEntity, new Vec3(virtualW * 0.5f + 175f, VirtualHeight - 44f, 0f));
        TextData timerTd = MakeHudText(v.TimerTextEntity, v.MainFont, "60s", sc, 0.55f, TextAlignmentH.Right, overlayOrder: 32);
        v.TimerText = RenderComponentSystem.AddText(ref w.RenderComponents, in timerTd);

        // RoundOver panel + wall-hittable PLAY AGAIN button (hidden during play)
        v.ReplayPanelEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.ReplayPanelEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.5f, 0f));
        SpriteData rpSp = hasPanelReg
            ? RenderComponentSystem.SpriteFromRegion(v.ReplayPanelEntity, in panelReg, new Vec2(540f, 340f), sc, GameLayerMask, overlayOrder: 40, depthTest: 0)
            : hudSp;
        rpSp.Entity = v.ReplayPanelEntity;
        rpSp.Size = new Vec2(540f, 340f);
        rpSp.OverlayOrder = 40;
        rpSp.Visible = 0;
        v.ReplayPanelSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in rpSp);

        v.ReplayTitleEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.ReplayTitleEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.62f, 0f));
        TextData rTitle = MakeHudText(v.ReplayTitleEntity, v.MainFont, "ROUND COMPLETE", sc, 0.78f, TextAlignmentH.Center, overlayOrder: 42);
        rTitle.Visible = 0;
        v.ReplayTitleText = RenderComponentSystem.AddText(ref w.RenderComponents, in rTitle);

        WallCalibration.WallToCanvas(
            TemplateSimSystems.ReplayBtnCenterU.ToFloat(),
            TemplateSimSystems.ReplayBtnCenterV.ToFloat(),
            aspect,
            out float btnX,
            out float btnY);

        Vec2 replayBtnSize = ComputeWallButtonSize(TemplateSimSystems.ReplayBtnHalfW, TemplateSimSystems.ReplayBtnHalfH, virtualW, maxW: 380f, maxH: 120f);
        v.ReplayBtnEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.ReplayBtnEntity, new Vec3(btnX, btnY, 0f));
        SpriteData rbSp = hasPanelReg
            ? RenderComponentSystem.SpriteFromRegion(v.ReplayBtnEntity, in panelReg, replayBtnSize, sc, GameLayerMask, overlayOrder: 41, depthTest: 0)
            : hudSp;
        rbSp.Entity = v.ReplayBtnEntity;
        rbSp.Size = replayBtnSize;
        rbSp.Color = new ColorF(0.16f, 0.84f, 0.66f, 0.96f);
        rbSp.OverlayOrder = 41;
        rbSp.Visible = 0;
        v.ReplayBtnSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, in rbSp);

        v.ReplayBtnLabelEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.ReplayBtnLabelEntity, new Vec3(btnX, btnY, 0f));
        TextData rBtnLabel = MakeHudText(v.ReplayBtnLabelEntity, v.MainFont, "PLAY AGAIN", sc, 0.68f, TextAlignmentH.Center, overlayOrder: 43);
        rBtnLabel.Visible = 0;
        v.ReplayBtnLabelText = RenderComponentSystem.AddText(ref w.RenderComponents, in rBtnLabel);

        v.LastDisplayedScore = -1;
        v.LastDisplayedSeconds = -1;
        v.LastConsumedEventSeq = v.Sim != null ? v.Sim->EventWriteSeq : 0;
    }

    public static void SyncView(ref TemplateViewState v, ref EngineWorld w, in SensorGameHostContext host, float alpha)
    {
        _ = alpha;
        if (v.Sim == null)
        {
            return;
        }

        ref readonly TemplateSimState sim = ref *v.Sim;
        float dt = host.DeltaTime > 0f && host.DeltaTime < 0.25f ? host.DeltaTime : (1f / 60f);
        v.PulseClock += dt;

        float vpW = host.Window != null && host.Window->PixelWidth > 0 ? host.Window->PixelWidth : host.RenderConfig.ViewportWidth;
        float vpH = host.Window != null && host.Window->PixelHeight > 0 ? host.Window->PixelHeight : host.RenderConfig.ViewportHeight;
        v.ViewportWidth = vpW > 1f ? vpW : 1280f;
        v.ViewportHeight = vpH > 1f ? vpH : 720f;

        float aspect = ComputeAspect(v.ViewportWidth, v.ViewportHeight);
        float virtualW = VirtualHeight * aspect;
        CameraSystem.SyncOrthographicUI(ref w.Cameras, v.GameCamera, virtualW, VirtualHeight);

        if (v.BackdropEntity.IsValid && v.BackdropSprite.IsValid)
        {
            TransformSystem.SetLocalPosition(ref w.Transforms, v.BackdropEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.5f, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, v.BackdropSprite, new Vec2(virtualW, VirtualHeight));
            RenderComponentSystem.SetSpriteUvRect(ref w.RenderComponents, v.BackdropSprite, new Vec4(0f, 0f, virtualW / 128f, VirtualHeight / 128f));
        }

        if (v.FrameEntity.IsValid && v.FrameSprite.IsValid)
        {
            TransformSystem.SetLocalPosition(ref w.Transforms, v.FrameEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.5f, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, v.FrameSprite, new Vec2(DetMath.Max(64f, virtualW - 18f), VirtualHeight - 18f));
        }

        // Drain simulation events into ripples + sound effects
        DrainEvents(ref v, in sim, in host);

        // Sync active target
        bool showTarget = sim.Mode == TemplateMode.Playing && sim.TargetActive != 0;
        if (v.TargetEntity.IsValid && v.TargetSprite.IsValid)
        {
            RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, v.TargetSprite, showTarget);
            if (showTarget)
            {
                WallCalibration.WallToCanvas(sim.TargetU.ToFloat(), sim.TargetV.ToFloat(), aspect, out float tx, out float ty);
                float pulse = 1.0f + 0.04f * DetMath.Sin(v.PulseClock * 4.5f);
                // Scale circular target diameter from Min(virtualW, VirtualHeight * 1.5f) so visual rims stay strictly
                // inside the 3:2 physical circular hitbox on 16:9, 3:2, and 4:3 displays alike.
                float targetScaleW = MathF.Min(virtualW, VirtualHeight * 1.5f);
                float diam = sim.TargetRadiusU.ToFloat() * 2f * targetScaleW * 0.92f * pulse;
                TransformSystem.SetLocalPosition(ref w.Transforms, v.TargetEntity, new Vec3(tx, ty, 0f));
                RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, v.TargetSprite, new Vec2(diam, diam));
            }
        }

        // Step & sync expanding confirmation ripples
        for (int i = 0; i < TemplateViewState.MaxRipples; i++)
        {
            ref TemplateRippleVisual rp = ref v.Ripples[i];
            if (rp.Active == 0)
            {
                continue;
            }

            rp.AgeSec += dt;
            if (rp.AgeSec >= rp.LifetimeSec)
            {
                rp.Active = 0;
                RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, rp.Sprite, false);
                continue;
            }

            float t = DetMath.Clamp01(rp.AgeSec / rp.LifetimeSec);
            float inv = 1f - t;
            float ease = 1f - inv * inv * inv; // OutCubic
            float diam = DetMath.Lerp(32f, rp.IsHit != 0 ? 190f : 110f, ease);
            ColorF col = rp.IsHit != 0
                ? new ColorF(0.28f, 0.96f, 1.0f, 0.95f * inv)
                : new ColorF(0.55f, 0.72f, 0.95f, 0.50f * inv);

            WallCalibration.WallToCanvas(rp.U, rp.V, aspect, out float rx, out float ry);
            TransformSystem.SetLocalPosition(ref w.Transforms, rp.Entity, new Vec3(rx, ry, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, rp.Sprite, new Vec2(diam, diam));
            RenderComponentSystem.SetSpriteColor(ref w.RenderComponents, rp.Sprite, col);
            RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, rp.Sprite, true);
        }

        // Sync HUD text (0 GC formatting via DiagnosticsWriter)
        TransformSystem.SetLocalPosition(ref w.Transforms, v.HudPanelEntity, new Vec3(virtualW * 0.5f, VirtualHeight - 44f, 0f));
        TransformSystem.SetLocalPosition(ref w.Transforms, v.ScoreTextEntity, new Vec3(virtualW * 0.5f - 175f, VirtualHeight - 44f, 0f));
        TransformSystem.SetLocalPosition(ref w.Transforms, v.TimerTextEntity, new Vec3(virtualW * 0.5f + 175f, VirtualHeight - 44f, 0f));

        if (sim.Score != v.LastDisplayedScore)
        {
            Span<char> buf = stackalloc char[32];
            var dw = new DiagnosticsWriter(buf);
            dw.Append("SCORE ");
            dw.AppendInt(sim.Score);
            RenderComponentSystem.SetText(ref w.RenderComponents, v.ScoreText, dw.WrittenSpan);
            v.LastDisplayedScore = sim.Score;
        }

        int secs = (int)MathF.Ceiling(sim.TimeRemainingSec.ToFloat());
        if (secs < 0)
        {
            secs = 0;
        }

        if (secs != v.LastDisplayedSeconds)
        {
            Span<char> buf = stackalloc char[16];
            var dw = new DiagnosticsWriter(buf);
            dw.AppendInt(secs);
            dw.AppendChar('s');
            RenderComponentSystem.SetText(ref w.RenderComponents, v.TimerText, dw.WrittenSpan);
            v.LastDisplayedSeconds = secs;
        }

        // Sync RoundOver overlay + replay button
        bool roundOver = sim.Mode == TemplateMode.RoundOver;
        RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, v.ReplayPanelSprite, roundOver);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.ReplayTitleText, roundOver);
        RenderComponentSystem.SetSpriteVisible(ref w.RenderComponents, v.ReplayBtnSprite, roundOver);
        RenderComponentSystem.SetTextVisible(ref w.RenderComponents, v.ReplayBtnLabelText, roundOver);
        if (roundOver)
        {
            WallCalibration.WallToCanvas(
                TemplateSimSystems.ReplayBtnCenterU.ToFloat(),
                TemplateSimSystems.ReplayBtnCenterV.ToFloat(),
                aspect,
                out float btnX,
                out float btnY);
            Vec2 replayBtnSize = ComputeWallButtonSize(TemplateSimSystems.ReplayBtnHalfW, TemplateSimSystems.ReplayBtnHalfH, virtualW, maxW: 380f, maxH: 120f);
            TransformSystem.SetLocalPosition(ref w.Transforms, v.ReplayPanelEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.5f, 0f));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.ReplayTitleEntity, new Vec3(virtualW * 0.5f, VirtualHeight * 0.62f, 0f));
            TransformSystem.SetLocalPosition(ref w.Transforms, v.ReplayBtnEntity, new Vec3(btnX, btnY, 0f));
            RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, v.ReplayBtnSprite, replayBtnSize);
            TransformSystem.SetLocalPosition(ref w.Transforms, v.ReplayBtnLabelEntity, new Vec3(btnX, btnY, 0f));
        }
    }

    public static void ExtractRender(ref TemplateViewState v, in SensorGameHostContext host)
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

    private static void DrainEvents(ref TemplateViewState v, in TemplateSimState sim, in SensorGameHostContext host)
    {
        ulong writeSeq = sim.EventWriteSeq;
        if (v.LastConsumedEventSeq > writeSeq)
        {
            v.LastConsumedEventSeq = writeSeq;
        }

        if (writeSeq - v.LastConsumedEventSeq > TemplateSimState.EventRingCapacity)
        {
            v.LastConsumedEventSeq = writeSeq - TemplateSimState.EventRingCapacity;
        }

        // SensorHub already applies AudioSystem.SetMasterVolume / SetMasterMuted on the shared master bus;
        // pass clean base SFX gain (never multiply by MasterVolume again) and use IsSoundEnabled as a fast skip.
        bool soundOn = host.RuntimeFlags.IsSoundEnabled && host.Audio != null;

        while (v.LastConsumedEventSeq < writeSeq)
        {
            int idx = (int)(v.LastConsumedEventSeq % TemplateSimState.EventRingCapacity);
            v.LastConsumedEventSeq++;
            TemplateSimEvent ev = sim.Events[idx];

            if (ev.Kind == TemplateSimEventKind.TargetHit)
            {
                SpawnRipple(ref v, ev.U, ev.V, isHit: true, sim.Tuning.RippleLifetimeSec);
                if (soundOn && v.SfxHit.IsValid)
                {
                    float pan = DetMath.Clamp(ev.U * 2f - 1f, -0.7f, 0.7f);
                    AudioSystem.PlayOneShot(host.Audio, v.SfxHit, volume: 0.85f, pitch: 1.0f, pan: pan, bus: AudioBus.Sfx);
                }
            }
            else if (ev.Kind == TemplateSimEventKind.WallMiss)
            {
                SpawnRipple(ref v, ev.U, ev.V, isHit: false, sim.Tuning.RippleLifetimeSec * 0.75f);
                if (soundOn && v.SfxMiss.IsValid)
                {
                    float pan = DetMath.Clamp(ev.U * 2f - 1f, -0.7f, 0.7f);
                    AudioSystem.PlayOneShot(host.Audio, v.SfxMiss, volume: 0.50f, pitch: 1.0f, pan: pan, bus: AudioBus.Sfx);
                }
            }
        }
    }

    private static void SpawnRipple(ref TemplateViewState v, float u, float vCoord, bool isHit, float lifetime)
    {
        int slot = v.NextRippleCursor % TemplateViewState.MaxRipples;
        v.NextRippleCursor++;
        ref TemplateRippleVisual rp = ref v.Ripples[slot];
        rp.U = u;
        rp.V = vCoord;
        rp.AgeSec = 0f;
        rp.LifetimeSec = lifetime > 0.05f ? lifetime : 0.4f;
        rp.IsHit = (byte)(isHit ? 1 : 0);
        rp.Active = 1;
    }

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
        td.OutlineColor = new ColorF(0.03f, 0.05f, 0.12f, 1.0f);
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
