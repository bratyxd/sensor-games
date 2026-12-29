using System;
using System.Globalization;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Platform;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Wall;
using SensorHub.Core;

namespace SensorHub.View;

/// <summary>
/// Permanent higher-<c>DepthOrder</c> orthographic UI &amp; debug overlay rendered over BOTH SensorHub Launcher
/// and every active game plugin (<c>DepthOrder = 110, LayerMask = 1u &lt;&lt; 29, ClearFlags = None</c>).
/// Hosts the subtle corner Menu button, Settings &amp; Quick Menu (cursor visibility, mouse test click,
/// sound/volume, display selector, borderless fullscreen, WallPulse calibration reload, debug overlay,
/// Send Feedback, Return to Hub, Quit), the Feedback modal, and the 3x3 crosshair + live hit ring debug renderer.
/// </summary>
public sealed unsafe class CommonOverlayController
{
    public const uint OverlayLayerMask = RenderConfig.DefaultHubOverlayLayerMask;
    public const int OverlayDepthOrder = RenderConfig.DefaultHubOverlayDepthOrder;
    private const int CrosshairCount = 9;
    private const float CornerMenuBtnWidth = 104f;
    private const float CornerMenuBtnHeight = 36f;
    private static readonly Vec2 s_cornerMenuOffsetLauncher = new(-38f, -43f);
    private static readonly Vec2 s_cornerMenuOffsetInGame = new(-20f, -18f);

    private static readonly float[] s_crosshairCoords = { 0.20f, 0.50f, 0.80f };

    private static readonly ColorF s_scrim = new(0.02f, 0.04f, 0.09f, 0.82f);
    private static readonly ColorF s_panelBg = new(0.08f, 0.12f, 0.21f, 0.99f);
    private static readonly ColorF s_sectionBg = new(0.11f, 0.16f, 0.28f, 0.96f);
    private static readonly ColorF s_rowBg = new(0.13f, 0.18f, 0.30f, 0.96f);
    private static readonly ColorF s_btnPrimary = new(0.12f, 0.56f, 0.84f, 1.0f);
    private static readonly ColorF s_btnPrimaryHover = new(0.18f, 0.68f, 0.96f, 1.0f);
    private static readonly ColorF s_btnSecondary = new(0.18f, 0.24f, 0.37f, 1.0f);
    private static readonly ColorF s_btnSecondaryHover = new(0.26f, 0.34f, 0.50f, 1.0f);
    private static readonly ColorF s_btnDanger = new(0.68f, 0.22f, 0.25f, 1.0f);
    private static readonly ColorF s_btnDangerHover = new(0.82f, 0.28f, 0.31f, 1.0f);
    private static readonly ColorF s_btnSuccess = new(0.11f, 0.62f, 0.42f, 1.0f);
    private static readonly ColorF s_btnSuccessHover = new(0.16f, 0.74f, 0.52f, 1.0f);
    private static readonly ColorF s_textMuted = new(0.74f, 0.82f, 0.94f, 1.0f);
    private static readonly ColorF s_accent = new(0.25f, 0.82f, 1.0f, 1.0f);

    private UiContext _ui;
    private CameraHandle _camera;
    private bool _initialized;
    private bool _hasCornerMenuRect;
    private Vec4 _cornerMenuRectUi;
    private HubScreenMode _cornerMenuRectMode;

    // Pre-allocated debug overlay sprites (drawn on OverlayLayerMask below UI widgets)
    private readonly EntityId[] _crosshairEntities = new EntityId[CrosshairCount];
    private readonly SpriteHandle[] _crosshairSprites = new SpriteHandle[CrosshairCount];
    private readonly EntityId[] _ringEntities = new EntityId[HubRuntimeState.MaxDebugHitRings];
    private readonly SpriteHandle[] _ringSprites = new SpriteHandle[HubRuntimeState.MaxDebugHitRings];
    private readonly EntityId[] _dotEntities = new EntityId[128];
    private readonly SpriteHandle[] _dotSprites = new SpriteHandle[128];

    public void Initialize(ref LinearArena persistentArena, ref EngineWorld world, in HubAssets assets)
    {
        _camera = CameraSystem.CreateOrthographicUI(
            ref world.Cameras,
            1280f,
            720f,
            HubAssets.HubOverlaySceneId,
            depthOrder: OverlayDepthOrder,
            layerMask: OverlayLayerMask);

        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _camera);
        if (cam != null)
        {
            cam->ClearFlags = CameraClearFlags.None;
            cam->Enabled = 1;
        }

        _ui = UiContext.Create(
            ref persistentArena,
            assets.WhiteTexture,
            defaultFont: assets.MainFont,
            maxNodes: 512,
            maxWidgets: 512,
            frameTextBytes: 32768,
            uiLayerMask: OverlayLayerMask,
            baseOverlayOrder: 100);

        // Pre-allocate debug overlay sprites on HubDebugSceneId (same OverlayLayerMask, low OverlayOrder = 5..12)
        for (int i = 0; i < CrosshairCount; i++)
        {
            EntityId e = EntitySystem.Spawn(ref world.Entities, HubAssets.HubDebugSceneId);
            TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
            var sp = new SpriteData
            {
                Entity = e,
                OwnerScene = HubAssets.HubDebugSceneId,
                Texture = assets.CrosshairTexture,
                Size = new Vec2(46f, 46f),
                Pivot = new Vec2(0.5f, 0.5f),
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = new ColorF(0.25f, 0.92f, 1.0f, 0.78f),
                LayerMask = OverlayLayerMask,
                OverlayOrder = 6,
                DepthTest = 0,
                BlendMode = SpriteBlendMode.Additive,
                Visible = 0,
            };
            _crosshairEntities[i] = e;
            _crosshairSprites[i] = RenderComponentSystem.AddSprite(ref world.RenderComponents, in sp);
        }

        for (int i = 0; i < HubRuntimeState.MaxDebugHitRings; i++)
        {
            EntityId e = EntitySystem.Spawn(ref world.Entities, HubAssets.HubDebugSceneId);
            TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
            var sp = new SpriteData
            {
                Entity = e,
                OwnerScene = HubAssets.HubDebugSceneId,
                Texture = assets.RingTexture,
                Size = new Vec2(64f, 64f),
                Pivot = new Vec2(0.5f, 0.5f),
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = new ColorF(0.25f, 0.92f, 1.0f, 0.90f),
                LayerMask = OverlayLayerMask,
                OverlayOrder = 8,
                DepthTest = 0,
                BlendMode = SpriteBlendMode.Additive,
                Visible = 0,
            };
            _ringEntities[i] = e;
            _ringSprites[i] = RenderComponentSystem.AddSprite(ref world.RenderComponents, in sp);
        }

        for (int i = 0; i < _dotEntities.Length; i++)
        {
            EntityId e = EntitySystem.Spawn(ref world.Entities, HubAssets.HubDebugSceneId);
            TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
            var sp = new SpriteData
            {
                Entity = e,
                OwnerScene = HubAssets.HubDebugSceneId,
                Texture = assets.DotTexture,
                Size = new Vec2(8f, 8f),
                Pivot = new Vec2(0.5f, 0.5f),
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = new ColorF(0.32f, 1.0f, 0.68f, 0.85f),
                LayerMask = OverlayLayerMask,
                OverlayOrder = 7,
                DepthTest = 0,
                BlendMode = SpriteBlendMode.AlphaBlend,
                Visible = 0,
            };
            _dotEntities[i] = e;
            _dotSprites[i] = RenderComponentSystem.AddSprite(ref world.RenderComponents, in sp);
        }

        _initialized = true;
    }

    public void UpdateAndSync(
        ref EngineWorld world,
        HubRuntimeState hub,
        FeedbackModalController feedbackModal,
        in HubAssets assets,
        in InputState uiInput,
        float deltaTime,
        float windowWidth,
        float windowHeight,
        bool hideHubChrome = false)
    {
        if (!_initialized)
        {
            return;
        }

        bool suppressChrome = hideHubChrome || hub.HideHubChrome;

        UiSystem.ComputeScaledViewport(
            1280f, 720f, windowWidth, windowHeight, UiScaleMode.Expand, 0.5f,
            out float uiW, out float uiH);
        CameraSystem.SyncOrthographicUI(ref world.Cameras, _camera, uiW, uiH);

        // 1. Update Debug Overlay (3x3 crosshairs + live hit rings + LiDAR scan dots)
        SyncDebugSprites(ref world, hub, uiW, uiH, suppressChrome);

        // 2. Render permanent Overlay UI on higher-DepthOrder camera (110) so zero background SDF text bleeds through!
        if (suppressChrome)
        {
            hub.WantsOsTextInput = false;
            _hasCornerMenuRect = false;
            UiSystem.ClearWorldPool(ref _ui, ref world);
            return;
        }

        UiSystem.BeginFrame(ref _ui, in uiInput, uiW, uiH, deltaTime, windowWidth, windowHeight);

        RefreshProgressSnapshot refreshSnap = hub.RefreshService.GetSnapshot();
        bool drewCornerMenu = false;
        if (refreshSnap.HasModalVisible)
        {
            DrawRefreshModal(ref world, hub, in assets, refreshSnap, uiW, uiH);
        }
        else if (hub.FeedbackModalOpen)
        {
            feedbackModal.DrawModal(ref _ui, ref world, hub, in assets, in uiInput, uiW, uiH);
        }
        else if (hub.OverlayOpen)
        {
            DrawSettingsOverlay(ref world, hub, in assets, in uiInput, uiW, uiH);
        }
        else
        {
            DrawCornerMenuButton(ref world, hub, in assets);
            drewCornerMenu = true;
        }

        UiSystem.EndFrameAndLayout(ref _ui, in uiInput);
        if (drewCornerMenu && UiSystem.TryGetNodeRect(in _ui, StringId.Hash("btn_corner_menu"), out Vec4 cornerRect))
        {
            _cornerMenuRectUi = cornerRect;
            _cornerMenuRectMode = hub.ScreenMode;
            _hasCornerMenuRect = true;
        }
        else if (!drewCornerMenu)
        {
            _hasCornerMenuRect = false;
        }

        hub.WantsOsTextInput = _ui.WantsOsTextInput != 0;
        UiSystem.SyncToWorld(ref _ui, ref world, HubAssets.HubOverlaySceneId);
    }

    /// <summary>
    /// Pre-hit-tests whether a backing-pixel pointer position (<paramref name="px"/>, <paramref name="py"/>)
    /// lies inside the corner <c>Menu (ESC)</c> button so gameplay mouse-test clicks on the button never
    /// bleed into the active game plugin as a wall miss.
    /// </summary>
    public bool IsPointInCornerMenuButton(
        float px,
        float py,
        float viewportW,
        float viewportH,
        HubScreenMode screenMode = HubScreenMode.InGame)
    {
        if (!float.IsFinite(px) || !float.IsFinite(py))
        {
            return false;
        }

        UiSystem.ComputeScaledViewport(
            1280f, 720f, viewportW, viewportH, UiScaleMode.Expand, 0.5f,
            out float uiW, out float uiH);

        float safeWinW = float.IsFinite(viewportW) && viewportW > 1f ? viewportW : uiW;
        float safeWinH = float.IsFinite(viewportH) && viewportH > 1f ? viewportH : uiH;
        float visibleW = uiH * (safeWinW / safeWinH);
        float xOrigin = (uiW - visibleW) * 0.5f;
        float uiX = xOrigin + (px / safeWinW) * visibleW;
        float uiY = uiH - (py / safeWinH) * uiH;

        Vec4 rect;
        if (_hasCornerMenuRect && _cornerMenuRectMode == screenMode)
        {
            rect = _cornerMenuRectUi;
        }
        else
        {
            Vec2 offset = screenMode == HubScreenMode.Launcher ? s_cornerMenuOffsetLauncher : s_cornerMenuOffsetInGame;
            rect = new Vec4(
                uiW - CornerMenuBtnWidth + offset.X,
                uiH - CornerMenuBtnHeight + offset.Y,
                CornerMenuBtnWidth,
                CornerMenuBtnHeight);
        }

        return uiX >= rect.X && uiX <= rect.X + rect.Z &&
               uiY >= rect.Y && uiY <= rect.Y + rect.W;
    }

    private void DrawRefreshModal(
        ref EngineWorld world,
        HubRuntimeState hub,
        in HubAssets assets,
        RefreshProgressSnapshot snap,
        float uiW,
        float uiH)
    {
        // Fullscreen pointer-blocking scrim on DepthOrder = 110 so user CANNOT launch any game until ALL games finish refreshing
        UiStyle scrim = UiStyle.DefaultPanel(s_scrim);
        scrim.Direction = UiLayoutDirection.Overlay;
        scrim.Anchor = UiAnchor.Center;
        scrim.Width = UiSize.Fixed(uiW);
        scrim.Height = UiSize.Fixed(uiH);
        scrim.Padding = UiEdges.All(24f);
        scrim.BlockPointer = 1;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("refresh_modal_scrim"), in scrim);

        UiStyle modal = UiStyle.DefaultPanel(s_panelBg);
        modal.Direction = UiLayoutDirection.Column;
        modal.Anchor = UiAnchor.Center;
        modal.Width = UiSize.Fixed(MathF.Min(760f, uiW - 80f));
        modal.Height = UiSize.Fixed(MathF.Min(540f, uiH - 80f));
        modal.Padding = UiEdges.All(24f);
        modal.Gap = 14f;
        modal.AlignItems = UiAlign.Stretch;
        ApplyRoundedShader(ref modal, in assets, 14f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash("refresh_modal_card"), in modal);

        string title = snap.Phase switch
        {
            RefreshPhase.Completed => "Games Refresh Complete",
            RefreshPhase.Failed => "Games Refresh Finished with Errors",
            RefreshPhase.Cancelled => "Games Refresh Cancelled",
            _ => "Refreshing Games Catalog...",
        };
        UiStyle titleStyle = UiStyle.DefaultLabel(assets.MainFont, 0.58f, ColorF.White);
        UiSystem.Label(ref _ui, StringId.Hash("refresh_title"), title, in titleStyle, in world.Assets);

        int overallPct = (int)Math.Clamp(MathF.Round(snap.OverallProgress01 * 100f), 0f, 100f);
        string overallText = snap.TotalGames > 0
            ? $"Overall Progress: Game {snap.CurrentGameIndex} / {snap.TotalGames}  ({overallPct}%)"
            : $"Overall Progress: {overallPct}%";
        UiStyle subLbl = UiStyle.DefaultLabel(assets.MainFont, 0.36f, s_textMuted);
        UiSystem.Label(ref _ui, StringId.Hash("refresh_overall_lbl"), overallText, in subLbl, in world.Assets);

        UiStyle overallBar = UiStyle.DefaultProgressBar(680f, 20f);
        overallBar.Width = UiSize.Percent(1f);
        overallBar.AccentColor = snap.Phase == RefreshPhase.Failed ? s_btnDanger : s_accent;
        UiSystem.ProgressBar(ref _ui, StringId.Hash("refresh_overall_bar"), snap.OverallProgress01, in overallBar);

        string curText = string.IsNullOrWhiteSpace(snap.StatusMessage)
            ? "Preparing refresh..."
            : snap.StatusMessage;
        UiStyle stepLbl = UiStyle.DefaultLabel(assets.MainFont, 0.35f, ColorF.White);
        stepLbl.WrapText = 1;
        UiSystem.Label(ref _ui, StringId.Hash("refresh_step_lbl"), curText, in stepLbl, in world.Assets);

        if (snap.IsBlocking)
        {
            UiStyle curBar = UiStyle.DefaultProgressBar(680f, 14f);
            curBar.Width = UiSize.Percent(1f);
            curBar.AccentColor = s_btnSuccess;
            UiSystem.ProgressBar(ref _ui, StringId.Hash("refresh_cur_bar"), snap.CurrentGameProgress01, in curBar);
        }

        if (!string.IsNullOrWhiteSpace(snap.ErrorMessage))
        {
            UiStyle errLbl = UiStyle.DefaultLabel(assets.MainFont, 0.34f, new ColorF(1.0f, 0.52f, 0.48f, 1.0f));
            errLbl.WrapText = 1;
            UiSystem.Label(ref _ui, StringId.Hash("refresh_err_lbl"), snap.ErrorMessage, in errLbl, in world.Assets);
        }

        UiStyle listScroll = UiStyle.DefaultContainer();
        listScroll.Direction = UiLayoutDirection.Column;
        listScroll.Width = UiSize.Percent(1f);
        listScroll.Height = UiSize.Grow(1f);
        listScroll.Padding = UiEdges.All(6f);
        listScroll.Gap = 8f;
        listScroll.BackgroundColor = new ColorF(0.05f, 0.08f, 0.15f, 0.92f);
        listScroll.AlignItems = UiAlign.Stretch;
        UiSystem.BeginScrollArea(ref _ui, StringId.Hash("refresh_items_scroll"), in listScroll);

        for (int i = 0; i < snap.Items.Length; i++)
        {
            GameRefreshItemStatus item = snap.Items[i];
            UiStyle row = UiStyle.DefaultPanel(s_rowBg);
            row.Direction = UiLayoutDirection.Row;
            row.Width = UiSize.Percent(1f);
            row.Height = UiSize.Fixed(40f);
            row.Padding = UiEdges.Symmetric(12f, 6f);
            row.Gap = 10f;
            row.AlignItems = UiAlign.Center;
            row.JustifyContent = UiJustify.SpaceBetween;
            row.BlockPointer = 0;
            UiSystem.BeginContainer(ref _ui, StringId.Hash($"refresh_row_{i}_{item.Id}"), in row);

            UiStyle itemName = UiStyle.DefaultLabel(assets.MainFont, 0.35f, ColorF.White);
            UiSystem.Label(ref _ui, StringId.Hash($"refresh_row_name_{i}"), $"{item.Name} v{item.Version}", in itemName, in world.Assets);

            ColorF stateCol = item.State switch
            {
                GameRefreshItemState.Installed or GameRefreshItemState.UpToDate => new ColorF(0.32f, 0.96f, 0.64f, 1.0f),
                GameRefreshItemState.Failed => new ColorF(1.0f, 0.44f, 0.42f, 1.0f),
                GameRefreshItemState.Downloading or GameRefreshItemState.Verifying or GameRefreshItemState.Installing => new ColorF(0.36f, 0.86f, 1.0f, 1.0f),
                _ => s_textMuted,
            };

            string stateStr = string.Create(
                CultureInfo.InvariantCulture,
                $"{item.State}{(string.IsNullOrWhiteSpace(item.Detail) ? string.Empty : " - " + item.Detail)}");
            if (stateStr.Length > 52)
            {
                stateStr = stateStr.Substring(0, 49) + "...";
            }

            UiStyle stLbl = UiStyle.DefaultLabel(assets.MainFont, 0.33f, stateCol);
            stLbl.TextAlignH = TextAlignmentH.Right;
            UiSystem.Label(ref _ui, StringId.Hash($"refresh_row_st_{i}"), stateStr, in stLbl, in world.Assets);

            UiSystem.EndContainer(ref _ui);
        }

        UiSystem.EndScrollArea(ref _ui);

        UiStyle footer = UiStyle.DefaultContainer();
        footer.Direction = UiLayoutDirection.Row;
        footer.Width = UiSize.Percent(1f);
        footer.Height = UiSize.Fixed(46f);
        footer.Padding = default;
        footer.Gap = 12f;
        footer.AlignItems = UiAlign.Center;
        footer.JustifyContent = UiJustify.End;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("refresh_footer"), in footer);

        if (snap.IsBlocking)
        {
            UiStyle cancelBtn = MakeButton(assets, s_btnDanger, s_btnDangerHover, 160f, 42f);
            if (UiSystem.Button(ref _ui, StringId.Hash("btn_cancel_refresh"), "Cancel Refresh", in cancelBtn, in world.Assets))
            {
                hub.RequestCancelRefresh();
            }
        }
        else
        {
            if (snap.Phase is RefreshPhase.Failed or RefreshPhase.Cancelled)
            {
                UiStyle retryBtn = MakeButton(assets, s_btnPrimary, s_btnPrimaryHover, 140f, 42f);
                if (UiSystem.Button(ref _ui, StringId.Hash("btn_retry_refresh"), "Retry", in retryBtn, in world.Assets))
                {
                    hub.RequestStartRefresh();
                }
            }

            UiStyle closeBtn = MakeButton(assets, s_btnSuccess, s_btnSuccessHover, 140f, 42f);
            if (UiSystem.Button(ref _ui, StringId.Hash("btn_close_refresh"), "Done", in closeBtn, in world.Assets))
            {
                hub.RequestDismissRefreshModal();
            }
        }

        UiSystem.EndContainer(ref _ui);
        UiSystem.EndContainer(ref _ui);
        UiSystem.EndContainer(ref _ui);
    }

    private void DrawCornerMenuButton(ref EngineWorld world, HubRuntimeState hub, in HubAssets assets)
    {
        // Hide subtle corner menu button while blocking refresh modal is covering the screen
        if (hub.RefreshService.GetSnapshot().HasModalVisible)
        {
            return;
        }

        UiStyle corner = UiStyle.DefaultButton(assets.MainFont);
        corner.Anchor = UiAnchor.TopRight;
        corner.AnchorOffset = hub.ScreenMode == HubScreenMode.Launcher
            ? s_cornerMenuOffsetLauncher
            : s_cornerMenuOffsetInGame;
        corner.Width = UiSize.Fixed(CornerMenuBtnWidth);
        corner.Height = UiSize.Fixed(CornerMenuBtnHeight);
        corner.FontScale = 0.34f;
        corner.BackgroundColor = new ColorF(0.14f, 0.20f, 0.34f, 0.90f);
        corner.HoverColor = new ColorF(0.20f, 0.30f, 0.50f, 0.96f);
        corner.PressedColor = new ColorF(0.10f, 0.16f, 0.28f, 0.98f);
        ApplyRoundedShader(ref corner, in assets, 8f);

        if (UiSystem.Button(ref _ui, StringId.Hash("btn_corner_menu"), "Menu (ESC)", in corner, in world.Assets))
        {
            hub.OverlayOpen = true;
            hub.ClearPendingGameplayHits();
        }
    }

    private void DrawSettingsOverlay(
        ref EngineWorld world,
        HubRuntimeState hub,
        in HubAssets assets,
        in InputState input,
        float uiW,
        float uiH)
    {
        UiStyle scrim = UiStyle.DefaultPanel(s_scrim);
        scrim.Direction = UiLayoutDirection.Overlay;
        scrim.Anchor = UiAnchor.Center;
        scrim.Width = UiSize.Fixed(uiW);
        scrim.Height = UiSize.Fixed(uiH);
        scrim.Padding = UiEdges.All(24f);
        scrim.BlockPointer = 1;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("ov_scrim"), in scrim);

        UiStyle panel = UiStyle.DefaultPanel(s_panelBg);
        panel.Direction = UiLayoutDirection.Column;
        panel.Anchor = UiAnchor.Center;
        panel.Width = UiSize.Fixed(MathF.Min(680f, uiW - 60f));
        panel.Height = UiSize.Fit(520f);
        panel.Padding = UiEdges.All(22f);
        panel.Gap = 12f;
        panel.AlignItems = UiAlign.Stretch;
        ApplyRoundedShader(ref panel, in assets, 14f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash("ov_panel"), in panel);

        // Header row
        UiStyle hdr = UiStyle.DefaultContainer();
        hdr.Direction = UiLayoutDirection.Row;
        hdr.Width = UiSize.Percent(1f);
        hdr.Padding = default;
        hdr.AlignItems = UiAlign.Center;
        hdr.JustifyContent = UiJustify.SpaceBetween;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("ov_hdr"), in hdr);

        string title = hub.ScreenMode == HubScreenMode.InGame && hub.PluginHost.ActiveManifest != null
            ? $"Pause & Settings  -  {hub.PluginHost.ActiveManifest.Name}"
            : "SensorHub Settings & Quick Menu";
        UiStyle titleStyle = UiStyle.DefaultLabel(assets.MainFont, 0.52f, ColorF.White);
        UiSystem.Label(ref _ui, StringId.Hash("ov_title"), title, in titleStyle, in world.Assets);

        UiStyle resumeTop = MakeButton(assets, s_btnPrimary, s_btnPrimaryHover, 112f, 36f);
        if (UiSystem.Button(ref _ui, StringId.Hash("ov_btn_resume_top"), "Resume", in resumeTop, in world.Assets))
        {
            hub.OverlayOpen = false;
        }

        UiSystem.EndContainer(ref _ui);

        // Input & Audio toggles section
        UiStyle sec = UiStyle.DefaultPanel(s_sectionBg);
        sec.Direction = UiLayoutDirection.Column;
        sec.Width = UiSize.Percent(1f);
        sec.Padding = UiEdges.All(14f);
        sec.Gap = 10f;
        sec.AlignItems = UiAlign.Stretch;
        ApplyRoundedShader(ref sec, in assets, 10f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash("ov_sec_controls"), in sec);

        UiStyle toggleStyle = UiStyle.DefaultContainer();
        toggleStyle.Height = UiSize.Fixed(34f);
        toggleStyle.Width = UiSize.Percent(1f);
        toggleStyle.Font = assets.MainFont;
        toggleStyle.FontScale = 0.38f;
        toggleStyle.TextColor = ColorF.White;
        toggleStyle.AccentColor = s_accent;
        toggleStyle.Padding = UiEdges.Symmetric(6f, 4f);

        bool cursorVis = hub.Settings.MouseCursorVisible;
        if (UiSystem.Toggle(ref _ui, StringId.Hash("ov_tog_cursor"), "Show Mouse Cursor in Play", ref cursorVis, in toggleStyle, in world.Assets))
        {
            hub.Settings.MouseCursorVisible = cursorVis;
            hub.MarkSettingsDirty();
        }

        bool mouseTest = hub.Settings.MouseTestClickEnabled;
        if (UiSystem.Toggle(ref _ui, StringId.Hash("ov_tog_mousetest"), "Mouse Test Click (Simulate Wall Hits)", ref mouseTest, in toggleStyle, in world.Assets))
        {
            hub.Settings.MouseTestClickEnabled = mouseTest;
            hub.MarkSettingsDirty();
        }

        bool soundOn = hub.Settings.SoundEnabled;
        if (UiSystem.Toggle(ref _ui, StringId.Hash("ov_tog_sound"), "Sound Enabled", ref soundOn, in toggleStyle, in world.Assets))
        {
            hub.Settings.SoundEnabled = soundOn;
            hub.MarkSettingsDirty();
        }

        // Volume row
        UiStyle volRow = UiStyle.DefaultContainer();
        volRow.Direction = UiLayoutDirection.Row;
        volRow.Width = UiSize.Percent(1f);
        volRow.Padding = UiEdges.Symmetric(6f, 2f);
        volRow.Gap = 14f;
        volRow.AlignItems = UiAlign.Center;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("ov_vol_row"), in volRow);

        int volPct = (int)Math.Clamp(MathF.Round(hub.Settings.MasterVolume * 100f), 0f, 100f);
        UiStyle volLbl = UiStyle.DefaultLabel(assets.MainFont, 0.36f, s_textMuted);
        volLbl.Width = UiSize.Fixed(170f);
        UiSystem.Label(ref _ui, StringId.Hash("ov_vol_lbl"), $"Master Volume: {volPct}%", in volLbl, in world.Assets);

        UiStyle sliderStyle = UiStyle.DefaultProgressBar(320f, 22f);
        sliderStyle.Width = UiSize.Grow(1f);
        sliderStyle.AccentColor = s_accent;
        float vol = hub.Settings.MasterVolume;
        if (UiSystem.Slider(ref _ui, StringId.Hash("ov_vol_slider"), ref vol, 0f, 1f, in sliderStyle, in input, keyboardStep: 0.05f))
        {
            hub.Settings.MasterVolume = vol;
            hub.MarkSettingsDirty();
        }

        UiSystem.EndContainer(ref _ui);

        bool dbgOn = hub.Settings.DebugOverlayEnabled || hub.Settings.ShowCrosshairs;
        if (UiSystem.Toggle(ref _ui, StringId.Hash("ov_tog_debug"), "Debug Overlay (3x3 Crosshairs & Live Hit Rings)", ref dbgOn, in toggleStyle, in world.Assets))
        {
            hub.Settings.DebugOverlayEnabled = dbgOn;
            hub.Settings.ShowCrosshairs = dbgOn;
            hub.MarkSettingsDirty();
        }

        UiSystem.EndContainer(ref _ui);

        // Display & WallPulse Calibration section
        UiStyle secDisp = UiStyle.DefaultPanel(s_sectionBg);
        secDisp.Direction = UiLayoutDirection.Column;
        secDisp.Width = UiSize.Percent(1f);
        secDisp.Padding = UiEdges.All(14f);
        secDisp.Gap = 10f;
        secDisp.AlignItems = UiAlign.Stretch;
        ApplyRoundedShader(ref secDisp, in assets, 10f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash("ov_sec_disp"), in secDisp);

        // Projector Display selector + Borderless Fullscreen row
        UiStyle dispRow = UiStyle.DefaultContainer();
        dispRow.Direction = UiLayoutDirection.Row;
        dispRow.Width = UiSize.Percent(1f);
        dispRow.Padding = default;
        dispRow.Gap = 10f;
        dispRow.AlignItems = UiAlign.Center;
        dispRow.JustifyContent = UiJustify.SpaceBetween;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("ov_disp_row"), in dispRow);

        string displayLabel = FormatDisplayLabel(hub);
        UiStyle dispBtn = MakeButton(assets, s_btnSecondary, s_btnSecondaryHover, 340f, 38f);
        dispBtn.Width = UiSize.Grow(1f);
        if (UiSystem.Button(ref _ui, StringId.Hash("ov_btn_cycle_display"), displayLabel, in dispBtn, in world.Assets))
        {
            int count = Math.Max(1, hub.DisplayCount);
            int next = (Math.Max(0, hub.CurrentDisplayIndex) + 1) % count;
            hub.RequestMoveDisplay(next);
        }

        string fsText = hub.Settings.BorderlessFullscreen ? "Fullscreen: ON (F11)" : "Fullscreen: OFF (F11)";
        UiStyle fsBtn = MakeButton(assets, s_btnSecondary, s_btnSecondaryHover, 210f, 38f);
        if (UiSystem.Button(ref _ui, StringId.Hash("ov_btn_fullscreen"), fsText, in fsBtn, in world.Assets))
        {
            hub.RequestToggleFullscreen();
        }

        UiSystem.EndContainer(ref _ui);

        // WallPulse Calibration readout + Reload button
        UiStyle calRow = UiStyle.DefaultContainer();
        calRow.Direction = UiLayoutDirection.Row;
        calRow.Width = UiSize.Percent(1f);
        calRow.Padding = default;
        calRow.Gap = 10f;
        calRow.AlignItems = UiAlign.Center;
        calRow.JustifyContent = UiJustify.SpaceBetween;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("ov_cal_row"), in calRow);

        string mount = hub.Calibration.MountSide == WallCalibration.MountTop ? "Top" : "Bottom";
        string bgStr = hub.LidarDetector.BgCaptured != 0 ? "BG READY" : "BG DEFAULT";
        string calReadout = string.Create(
            CultureInfo.InvariantCulture,
            $"WallPulse: {(int)hub.Calibration.WallWidthMm}x{(int)hub.Calibration.WallHeightMm}mm | {mount} | {hub.PreferredComPort} | {bgStr}");
        UiStyle calLbl = UiStyle.DefaultLabel(assets.MainFont, 0.34f, s_textMuted);
        calLbl.Width = UiSize.Grow(1f);
        UiSystem.Label(ref _ui, StringId.Hash("ov_cal_lbl"), calReadout, in calLbl, in world.Assets);

        UiStyle reloadBtn = MakeButton(assets, s_btnSecondary, s_btnSecondaryHover, 216f, 38f);
        if (UiSystem.Button(ref _ui, StringId.Hash("ov_btn_reload_wp"), "Reload WallPulse Settings", in reloadBtn, in world.Assets))
        {
            hub.RequestReloadWallPulse();
        }

        UiSystem.EndContainer(ref _ui);
        UiSystem.EndContainer(ref _ui);

        // Navigation & Feedback action buttons
        UiStyle actions = UiStyle.DefaultContainer();
        actions.Direction = UiLayoutDirection.Row;
        actions.Width = UiSize.Percent(1f);
        actions.Padding = UiEdges.Create(0f, 0f, 0f, 6f);
        actions.Gap = 12f;
        actions.AlignItems = UiAlign.Center;
        actions.JustifyContent = UiJustify.SpaceBetween;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("ov_actions"), in actions);

        UiStyle fbBtn = MakeButton(assets, s_btnSuccess, s_btnSuccessHover, 176f, 44f);
        if (UiSystem.Button(ref _ui, StringId.Hash("ov_btn_feedback"), "Send Feedback", in fbBtn, in world.Assets))
        {
            hub.OverlayOpen = false;
            hub.FeedbackModalOpen = true;
        }

        if (hub.ScreenMode == HubScreenMode.InGame)
        {
            UiStyle retBtn = MakeButton(assets, s_btnPrimary, s_btnPrimaryHover, 186f, 44f);
            if (UiSystem.Button(ref _ui, StringId.Hash("ov_btn_return_hub"), "Return to Hub", in retBtn, in world.Assets))
            {
                hub.OverlayOpen = false;
                hub.RequestReturnToHub();
            }
        }

        UiStyle quitBtn = MakeButton(assets, s_btnDanger, s_btnDangerHover, 146f, 44f);
        if (UiSystem.Button(ref _ui, StringId.Hash("ov_btn_quit"), "Quit", in quitBtn, in world.Assets))
        {
            hub.RequestQuit();
        }

        UiSystem.EndContainer(ref _ui);
        UiSystem.EndContainer(ref _ui);
        UiSystem.EndContainer(ref _ui);
    }

    private void SyncDebugSprites(ref EngineWorld world, HubRuntimeState hub, float uiW, float uiH, bool suppressChrome)
    {
        bool showCrosshairs = !suppressChrome && (hub.Settings.ShowCrosshairs || hub.Settings.DebugOverlayEnabled);
        bool showRingsAndDots = !suppressChrome && hub.Settings.DebugOverlayEnabled;

        // 3x3 Crosshair grid
        int cIdx = 0;
        for (int iy = 0; iy < 3; iy++)
        {
            for (int ix = 0; ix < 3; ix++)
            {
                SpriteHandle sh = _crosshairSprites[cIdx];
                if (!showCrosshairs)
                {
                    RenderComponentSystem.SetSpriteVisible(ref world.RenderComponents, sh, false);
                }
                else
                {
                    float u = s_crosshairCoords[ix];
                    float v = s_crosshairCoords[iy];
                    float px = u * uiW;
                    float py = (1f - v) * uiH;
                    TransformSystem.SetLocalPosition(ref world.Transforms, _crosshairEntities[cIdx], new Vec3(px, py, 0f));
                    RenderComponentSystem.SetSpriteVisible(ref world.RenderComponents, sh, true);
                }

                cIdx++;
            }
        }

        // Fading live hit rings
        for (int i = 0; i < HubRuntimeState.MaxDebugHitRings; i++)
        {
            ref readonly DebugHitRing r = ref hub.DebugRings[i];
            if (!showRingsAndDots || r.Active == 0)
            {
                RenderComponentSystem.SetSpriteVisible(ref world.RenderComponents, _ringSprites[i], false);
                continue;
            }

            float t = DetMath.Clamp01(r.AgeSec / DetMath.Max(0.05f, r.LifetimeSec));
            float inv = 1f - t;
            float diam = DetMath.Lerp(32f, 160f, 1f - inv * inv);
            ColorF col = r.Source switch
            {
                WallHitSource.Lidar => new ColorF(0.20f, 0.96f, 1.0f, inv),
                WallHitSource.Mouse => new ColorF(1.0f, 0.84f, 0.25f, inv),
                _ => new ColorF(0.25f, 1.0f, 0.62f, inv),
            };

            float px = r.U * uiW;
            float py = (1f - r.V) * uiH;
            TransformSystem.SetLocalPosition(ref world.Transforms, _ringEntities[i], new Vec3(px, py, 0f));
            RenderComponentSystem.SetSpriteSize(ref world.RenderComponents, _ringSprites[i], new Vec2(diam, diam));
            RenderComponentSystem.SetSpriteColor(ref world.RenderComponents, _ringSprites[i], col);
            RenderComponentSystem.SetSpriteVisible(ref world.RenderComponents, _ringSprites[i], true);
        }

        // Projected LiDAR debug points
        int debugPts = showRingsAndDots && hub.LidarDetector.DebugPoints != null
            ? hub.LidarDetector.DebugPointCount
            : 0;
        for (int i = 0; i < _dotSprites.Length; i++)
        {
            if (debugPts <= 0 || i >= debugPts)
            {
                RenderComponentSystem.SetSpriteVisible(ref world.RenderComponents, _dotSprites[i], false);
                continue;
            }

            int srcIdx = debugPts <= _dotSprites.Length ? i : (i * debugPts) / _dotSprites.Length;
            ref readonly ProjectedScanPoint pt = ref hub.LidarDetector.DebugPoints[srcIdx];
            if (pt.U < -0.02f || pt.U > 1.02f || pt.V < -0.02f || pt.V > 1.02f)
            {
                RenderComponentSystem.SetSpriteVisible(ref world.RenderComponents, _dotSprites[i], false);
                continue;
            }

            float px = pt.U * uiW;
            float py = (1f - pt.V) * uiH;
            bool fg = pt.InRoi != 0 && pt.IsForeground != 0;
            TransformSystem.SetLocalPosition(ref world.Transforms, _dotEntities[i], new Vec3(px, py, 0f));
            RenderComponentSystem.SetSpriteSize(ref world.RenderComponents, _dotSprites[i], new Vec2(fg ? 10f : 6f, fg ? 10f : 6f));
            RenderComponentSystem.SetSpriteColor(
                ref world.RenderComponents,
                _dotSprites[i],
                fg ? new ColorF(0.25f, 1.0f, 0.65f, 0.95f) : new ColorF(0.45f, 0.60f, 0.78f, 0.45f));
            RenderComponentSystem.SetSpriteVisible(ref world.RenderComponents, _dotSprites[i], true);
        }
    }

    private static string FormatDisplayLabel(HubRuntimeState hub)
    {
        if (hub.DisplayCount <= 0)
        {
            return "Projector Display: Primary (0)";
        }

        int idx = Math.Clamp(hub.CurrentDisplayIndex, 0, hub.DisplayCount - 1);
        DisplayInfo d = hub.Displays[idx];
        string name = d.Name.Length > 0 ? d.Name.ToString() : $"Display {idx + 1}";
        if (name.Length > 18)
        {
            name = name.Substring(0, 15) + "...";
        }

        return $"Display {idx + 1}/{hub.DisplayCount}: {name} ({d.BoundsWidth}x{d.BoundsHeight})";
    }

    private static UiStyle MakeButton(in HubAssets assets, ColorF bg, ColorF hover, float w, float h)
    {
        UiStyle s = UiStyle.DefaultButton(assets.MainFont);
        s.Width = UiSize.Fixed(w);
        s.Height = UiSize.Fixed(h);
        s.BackgroundColor = bg;
        s.HoverColor = hover;
        s.PressedColor = new ColorF(bg.R * 0.72f, bg.G * 0.72f, bg.B * 0.72f, 1.0f);
        s.FontScale = 0.37f;
        ApplyRoundedShader(ref s, in assets, 8f);
        return s;
    }

    private static void ApplyRoundedShader(ref UiStyle style, in HubAssets assets, float radiusPx)
    {
        if (assets.RoundedPanelShader.IsValid)
        {
            style.CustomShader = assets.RoundedPanelShader;
            style.ShaderParams = new Vec4(radiusPx, 0f, 0f, 0f);
        }
    }
}
