using System;
using System.Collections.Generic;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using SensorGame.Sdk.Wall;
using SensorHub.Core;

namespace SensorHub.View;

/// <summary>
/// High-contrast, projector- and interactive-wall-friendly Hub Launcher screen:
/// top bar (title, LiDAR status pill, Refresh Games, Settings, Send Feedback),
/// crash-recovery / error notice banner, scrollable game cards grid, and
/// a strictly blocking Refresh Progress modal that prevents launching any game until ALL games finish refreshing.
/// </summary>
public sealed unsafe class HubUiController
{
    public const uint LauncherLayerMask = 1u << 28;
    public const int LauncherDepthOrder = 0;

    private static readonly ColorF s_bgClear = new(0.05f, 0.07f, 0.13f, 1.0f);
    private static readonly ColorF s_topBarBg = new(0.08f, 0.12f, 0.21f, 0.98f);
    private static readonly ColorF s_cardBg = new(0.11f, 0.15f, 0.26f, 0.97f);
    private static readonly ColorF s_cardBorderAccent = new(0.22f, 0.78f, 0.98f, 1.0f);
    private static readonly ColorF s_btnPrimary = new(0.12f, 0.56f, 0.84f, 1.0f);
    private static readonly ColorF s_btnPrimaryHover = new(0.18f, 0.68f, 0.96f, 1.0f);
    private static readonly ColorF s_btnSecondary = new(0.18f, 0.24f, 0.37f, 1.0f);
    private static readonly ColorF s_btnSecondaryHover = new(0.26f, 0.34f, 0.50f, 1.0f);
    private static readonly ColorF s_btnPlay = new(0.11f, 0.66f, 0.44f, 1.0f);
    private static readonly ColorF s_btnPlayHover = new(0.16f, 0.78f, 0.54f, 1.0f);
    private static readonly ColorF s_textMuted = new(0.72f, 0.80f, 0.92f, 1.0f);
    private static readonly ColorF s_bannerWarn = new(0.42f, 0.25f, 0.06f, 0.96f);
    private static readonly ColorF s_bannerInfo = new(0.08f, 0.26f, 0.38f, 0.96f);

    private UiContext _ui;
    private CameraHandle _camera;
    private bool _initialized;

    public void Initialize(ref LinearArena persistentArena, ref EngineWorld world, in HubAssets assets)
    {
        _camera = CameraSystem.CreateOrthographicUI(
            ref world.Cameras,
            1280f,
            720f,
            HubAssets.HubLauncherSceneId,
            depthOrder: LauncherDepthOrder,
            layerMask: LauncherLayerMask);

        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _camera);
        if (cam != null)
        {
            cam->ClearFlags = CameraClearFlags.SolidColor;
            cam->ClearColor = s_bgClear;
            cam->Enabled = 1;
        }

        _ui = UiContext.Create(
            ref persistentArena,
            assets.WhiteTexture,
            defaultFont: assets.MainFont,
            maxNodes: 512,
            maxWidgets: 512,
            frameTextBytes: 32768,
            uiLayerMask: LauncherLayerMask,
            baseOverlayOrder: 10);

        _initialized = true;
    }

    public void SetActive(ref EngineWorld world, bool active)
    {
        if (!_initialized)
        {
            return;
        }

        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _camera);
        if (cam != null)
        {
            cam->Enabled = (byte)(active ? 1 : 0);
        }

        if (!active)
        {
            UiSystem.ClearWorldPool(ref _ui, ref world);
        }
    }

    public void UpdateAndSync(
        ref EngineWorld world,
        HubRuntimeState hub,
        in HubAssets assets,
        in InputState uiInput,
        float deltaTime,
        float windowWidth,
        float windowHeight)
    {
        if (!_initialized || hub.ScreenMode != HubScreenMode.Launcher)
        {
            return;
        }

        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _camera);
        if (cam != null)
        {
            cam->Enabled = 1;
        }

        UiSystem.ComputeScaledViewport(
            1280f, 720f, windowWidth, windowHeight, UiScaleMode.Expand, 0.5f,
            out float uiW, out float uiH);
        CameraSystem.SyncOrthographicUI(ref world.Cameras, _camera, uiW, uiH);

        RefreshProgressSnapshot refreshSnap = hub.RefreshService.GetSnapshot();
        bool refreshBlocking = refreshSnap.IsBlocking;
        bool refreshModalVisible = refreshSnap.HasModalVisible;

        // When Settings, Feedback, or the Blocking Refresh Modal is open on the higher-DepthOrder overlay camera,
        // feed neutral input so Launcher remains visible behind the scrim but completely non-interactive.
        bool topOverlayActive = hub.OverlayOpen || hub.FeedbackModalOpen || refreshModalVisible;
        InputState effectiveInput = topOverlayActive ? default : uiInput;

        UiSystem.BeginFrame(ref _ui, in effectiveInput, uiW, uiH, deltaTime, windowWidth, windowHeight);

        // Root column layout
        UiStyle rootCol = UiStyle.DefaultContainer();
        rootCol.Direction = UiLayoutDirection.Column;
        rootCol.Width = UiSize.Fixed(uiW);
        rootCol.Height = UiSize.Fixed(uiH);
        rootCol.Padding = UiEdges.All(24f);
        rootCol.Gap = 16f;
        rootCol.AlignItems = UiAlign.Stretch;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("hub_root_col"), in rootCol);

        DrawTopBar(ref world, hub, in assets, refreshBlocking);
        DrawNoticeBanner(ref world, hub, in assets);
        DrawGamesGrid(ref world, hub, in assets, uiW, refreshBlocking || refreshModalVisible);

        UiSystem.EndContainer(ref _ui);

        UiSystem.EndFrameAndLayout(ref _ui, in effectiveInput);
        UiSystem.SyncToWorld(ref _ui, ref world, HubAssets.HubLauncherSceneId);
    }

    private void DrawTopBar(ref EngineWorld world, HubRuntimeState hub, in HubAssets assets, bool refreshBlocking)
    {
        UiStyle bar = UiStyle.DefaultPanel(s_topBarBg);
        bar.Direction = UiLayoutDirection.Row;
        bar.Width = UiSize.Percent(1f);
        bar.Height = UiSize.Fixed(74f);
        bar.Padding = UiEdges.Symmetric(20f, 12f);
        bar.Gap = 14f;
        bar.AlignItems = UiAlign.Center;
        bar.JustifyContent = UiJustify.SpaceBetween;
        ApplyRoundedShader(ref bar, in assets, 10f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash("hub_top_bar"), in bar);

        // Left: Brand + Version + LiDAR pill
        UiStyle leftRow = UiStyle.DefaultContainer();
        leftRow.Direction = UiLayoutDirection.Row;
        leftRow.Padding = default;
        leftRow.Gap = 14f;
        leftRow.AlignItems = UiAlign.Center;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("hub_top_left"), in leftRow);

        UiStyle titleStyle = UiStyle.DefaultLabel(assets.MainFont, 0.72f, ColorF.White);
        UiSystem.Label(ref _ui, StringId.Hash("hub_title"), "SENSOR HUB", in titleStyle, in world.Assets);

        UiStyle verStyle = UiStyle.DefaultLabel(assets.MainFont, 0.36f, s_cardBorderAccent);
        UiSystem.Label(ref _ui, StringId.Hash("hub_version"), $"v{HubVersion.Current}", in verStyle, in world.Assets);

        ColorF lidarBg = hub.LidarStatus switch
        {
            LidarConnStatus.Streaming => new ColorF(0.08f, 0.38f, 0.24f, 0.96f),
            LidarConnStatus.Probing or LidarConnStatus.StartingMotor => new ColorF(0.45f, 0.30f, 0.06f, 0.96f),
            LidarConnStatus.Error => new ColorF(0.48f, 0.14f, 0.16f, 0.96f),
            _ => new ColorF(0.16f, 0.21f, 0.32f, 0.96f),
        };

        UiStyle pill = UiStyle.DefaultPanel(lidarBg);
        pill.Padding = UiEdges.Symmetric(12f, 6f);
        pill.BlockPointer = 0;
        ApplyRoundedShader(ref pill, in assets, 8f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash("hub_lidar_pill"), in pill);

        string lidarText = hub.LidarStatus switch
        {
            LidarConnStatus.Streaming => $"LiDAR: STREAMING ({hub.LidarActivePort})",
            LidarConnStatus.Probing => "LiDAR: PROBING...",
            LidarConnStatus.StartingMotor => "LiDAR: STARTING...",
            LidarConnStatus.Error => "LiDAR: ERROR",
            _ => hub.Settings.MouseTestClickEnabled ? "LiDAR: OFFLINE (Mouse Test ON)" : "LiDAR: OFFLINE",
        };
        UiStyle pillLbl = UiStyle.DefaultLabel(assets.MainFont, 0.34f, ColorF.White);
        UiSystem.Label(ref _ui, StringId.Hash("hub_lidar_lbl"), lidarText, in pillLbl, in world.Assets);
        UiSystem.EndContainer(ref _ui);

        UiSystem.EndContainer(ref _ui);

        // Right: Refresh Games, Settings, Send Feedback (leaving small clearance on far right for permanent Menu pill)
        UiStyle rightRow = UiStyle.DefaultContainer();
        rightRow.Direction = UiLayoutDirection.Row;
        rightRow.Padding = UiEdges.Create(0f, 0f, 116f, 0f);
        rightRow.Gap = 10f;
        rightRow.AlignItems = UiAlign.Center;
        UiSystem.BeginContainer(ref _ui, StringId.Hash("hub_top_right"), in rightRow);

        UiStyle refreshBtn = MakeButtonStyle(assets, s_btnPrimary, s_btnPrimaryHover, 176f, 44f, disabled: refreshBlocking);
        if (UiSystem.Button(ref _ui, StringId.Hash("btn_refresh_games"), refreshBlocking ? "Refreshing..." : "Refresh Games", in refreshBtn, in world.Assets))
        {
            hub.RequestStartRefresh();
        }

        UiStyle settingsBtn = MakeButtonStyle(assets, s_btnSecondary, s_btnSecondaryHover, 126f, 44f, disabled: false);
        if (UiSystem.Button(ref _ui, StringId.Hash("btn_open_settings"), "Settings", in settingsBtn, in world.Assets))
        {
            hub.OverlayOpen = true;
            hub.FeedbackModalOpen = false;
        }

        UiStyle fbBtn = MakeButtonStyle(assets, s_btnSecondary, s_btnSecondaryHover, 166f, 44f, disabled: false);
        if (UiSystem.Button(ref _ui, StringId.Hash("btn_open_feedback"), "Send Feedback", in fbBtn, in world.Assets))
        {
            hub.FeedbackModalOpen = true;
            hub.OverlayOpen = false;
        }

        UiSystem.EndContainer(ref _ui);
        UiSystem.EndContainer(ref _ui);
    }

    private void DrawNoticeBanner(ref EngineWorld world, HubRuntimeState hub, in HubAssets assets)
    {
        if (string.IsNullOrWhiteSpace(hub.NoticeBannerText))
        {
            return;
        }

        UiStyle banner = UiStyle.DefaultPanel(hub.NoticeBannerIsError ? s_bannerWarn : s_bannerInfo);
        banner.Direction = UiLayoutDirection.Row;
        banner.Width = UiSize.Percent(1f);
        banner.Height = UiSize.Fit(48f);
        banner.Padding = UiEdges.Symmetric(16f, 10f);
        banner.Gap = 12f;
        banner.AlignItems = UiAlign.Center;
        banner.JustifyContent = UiJustify.SpaceBetween;
        ApplyRoundedShader(ref banner, in assets, 8f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash("hub_notice_banner"), in banner);

        UiStyle msgStyle = UiStyle.DefaultLabel(assets.MainFont, 0.36f, ColorF.White);
        msgStyle.Width = UiSize.Grow(1f);
        msgStyle.WrapText = 1;
        UiSystem.Label(ref _ui, StringId.Hash("hub_notice_text"), hub.NoticeBannerText, in msgStyle, in world.Assets);

        UiStyle dismissBtn = MakeButtonStyle(assets, s_btnSecondary, s_btnSecondaryHover, 100f, 34f, disabled: false);
        if (UiSystem.Button(ref _ui, StringId.Hash("btn_dismiss_notice"), "Dismiss", in dismissBtn, in world.Assets))
        {
            hub.ClearNotice();
        }

        UiSystem.EndContainer(ref _ui);
    }

    private void DrawGamesGrid(
        ref EngineWorld world,
        HubRuntimeState hub,
        in HubAssets assets,
        float uiW,
        bool blockLaunching)
    {
        List<InstalledGameRecord> games = hub.GetGamesSnapshot();

        UiStyle scrollStyle = UiStyle.DefaultContainer();
        scrollStyle.Direction = UiLayoutDirection.Column;
        scrollStyle.Width = UiSize.Percent(1f);
        scrollStyle.Height = UiSize.Grow(1f);
        scrollStyle.Padding = UiEdges.All(4f);
        scrollStyle.Gap = 16f;
        scrollStyle.AlignItems = UiAlign.Stretch;
        UiSystem.BeginScrollArea(ref _ui, StringId.Hash("hub_games_scroll"), in scrollStyle);

        if (games.Count == 0)
        {
            UiStyle emptyCard = UiStyle.DefaultPanel(s_cardBg);
            emptyCard.Direction = UiLayoutDirection.Column;
            emptyCard.Width = UiSize.Percent(1f);
            emptyCard.Height = UiSize.Fixed(260f);
            emptyCard.Padding = UiEdges.All(32f);
            emptyCard.Gap = 14f;
            emptyCard.AlignItems = UiAlign.Center;
            emptyCard.JustifyContent = UiJustify.Center;
            ApplyRoundedShader(ref emptyCard, in assets, 12f);
            UiSystem.BeginContainer(ref _ui, StringId.Hash("hub_empty_state"), in emptyCard);

            UiStyle hStyle = UiStyle.DefaultLabel(assets.MainFont, 0.62f, ColorF.White);
            hStyle.TextAlignH = TextAlignmentH.Center;
            UiSystem.Label(ref _ui, StringId.Hash("hub_empty_title"), "No Games Installed Yet", in hStyle, in world.Assets);

            UiStyle subStyle = UiStyle.DefaultLabel(assets.MainFont, 0.40f, s_textMuted);
            subStyle.TextAlignH = TextAlignmentH.Center;
            UiSystem.Label(
                ref _ui,
                StringId.Hash("hub_empty_desc"),
                "Startup stays fast and offline. Click 'Refresh Games' to fetch and verify the latest interactive-wall games.",
                in subStyle,
                in world.Assets);

            UiStyle fetchBtn = MakeButtonStyle(assets, s_btnPrimary, s_btnPrimaryHover, 220f, 50f, disabled: blockLaunching);
            if (UiSystem.Button(ref _ui, StringId.Hash("btn_empty_refresh"), "Refresh Games Now", in fetchBtn, in world.Assets))
            {
                hub.RequestStartRefresh();
            }

            UiSystem.EndContainer(ref _ui);
        }
        else
        {
            float contentWidth = MathF.Max(600f, uiW - 64f);
            int columns = contentWidth >= 1060f ? 3 : 2;
            float gap = 18f;
            float cardW = MathF.Floor((contentWidth - gap * (columns - 1)) / columns);

            UiStyle grid = UiStyle.DefaultContainer();
            grid.Direction = UiLayoutDirection.Grid;
            grid.Width = UiSize.Percent(1f);
            grid.Height = UiSize.Fit();
            grid.Padding = default;
            grid.Gap = gap;
            grid.CrossGap = gap;
            UiSystem.BeginContainer(ref _ui, StringId.Hash("hub_cards_grid"), in grid);

            for (int i = 0; i < games.Count; i++)
            {
                InstalledGameRecord g = games[i];
                DrawGameCard(ref world, hub, in assets, g, cardW, blockLaunching);
            }

            UiSystem.EndContainer(ref _ui);
        }

        UiSystem.EndScrollArea(ref _ui);
    }

    private void DrawGameCard(
        ref EngineWorld world,
        HubRuntimeState hub,
        in HubAssets assets,
        InstalledGameRecord g,
        float cardWidth,
        bool blockLaunching)
    {
        bool healthy = g.Status == InstalledGameStatus.Healthy;
        bool compatible = HubVersion.IsVersionAtLeast(HubVersion.Current, g.MinHubVersion);
        bool canPlay = healthy && compatible && !blockLaunching;

        UiStyle card = UiStyle.DefaultPanel(s_cardBg);
        card.Direction = UiLayoutDirection.Column;
        card.Width = UiSize.Fixed(cardWidth);
        card.Height = UiSize.Fixed(228f);
        card.Padding = UiEdges.All(18f);
        card.Gap = 10f;
        card.AlignItems = UiAlign.Stretch;
        card.JustifyContent = UiJustify.SpaceBetween;
        ApplyRoundedShader(ref card, in assets, 12f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash($"card_{g.Id}"), in card);

        // Header row: Name + status badge
        UiStyle hdr = UiStyle.DefaultContainer();
        hdr.Direction = UiLayoutDirection.Row;
        hdr.Width = UiSize.Percent(1f);
        hdr.Padding = default;
        hdr.Gap = 8f;
        hdr.AlignItems = UiAlign.Center;
        hdr.JustifyContent = UiJustify.SpaceBetween;
        UiSystem.BeginContainer(ref _ui, StringId.Hash($"card_hdr_{g.Id}"), in hdr);

        UiStyle nameStyle = UiStyle.DefaultLabel(assets.MainFont, 0.54f, ColorF.White);
        nameStyle.Width = UiSize.Grow(1f);
        UiSystem.Label(ref _ui, StringId.Hash($"card_name_{g.Id}"), g.Name, in nameStyle, in world.Assets);

        string badgeText = !compatible
            ? $"HUB v{g.MinHubVersion}+"
            : g.Status switch
            {
                InstalledGameStatus.Healthy => "READY",
                InstalledGameStatus.NeedsRefresh => "NEEDS REFRESH",
                _ => "MISSING",
            };
        ColorF badgeBg = (!compatible || g.Status != InstalledGameStatus.Healthy)
            ? new ColorF(0.56f, 0.28f, 0.08f, 0.96f)
            : new ColorF(0.09f, 0.42f, 0.26f, 0.96f);

        UiStyle badge = UiStyle.DefaultPanel(badgeBg);
        badge.Padding = UiEdges.Symmetric(10f, 4f);
        badge.BlockPointer = 0;
        ApplyRoundedShader(ref badge, in assets, 6f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash($"card_badge_{g.Id}"), in badge);
        UiStyle bLbl = UiStyle.DefaultLabel(assets.MainFont, 0.30f, ColorF.White);
        UiSystem.Label(ref _ui, StringId.Hash($"card_badge_lbl_{g.Id}"), badgeText, in bLbl, in world.Assets);
        UiSystem.EndContainer(ref _ui);

        UiSystem.EndContainer(ref _ui);

        // Version + description
        UiStyle verLbl = UiStyle.DefaultLabel(assets.MainFont, 0.34f, s_cardBorderAccent);
        UiSystem.Label(ref _ui, StringId.Hash($"card_ver_{g.Id}"), $"v{g.Version}  |  {g.Id}", in verLbl, in world.Assets);

        string desc = string.IsNullOrWhiteSpace(g.Description) ? "Interactive-wall sensor game." : g.Description;
        if (desc.Length > 130)
        {
            desc = desc.Substring(0, 127) + "...";
        }

        UiStyle descLbl = UiStyle.DefaultLabel(assets.MainFont, 0.35f, s_textMuted);
        descLbl.Width = UiSize.Percent(1f);
        descLbl.Height = UiSize.Grow(1f);
        descLbl.WrapText = 1;
        UiSystem.Label(ref _ui, StringId.Hash($"card_desc_{g.Id}"), desc, in descLbl, in world.Assets);

        // Play button
        UiStyle playBtn = MakeButtonStyle(assets, s_btnPlay, s_btnPlayHover, cardWidth - 36f, 48f, disabled: !canPlay);
        playBtn.Width = UiSize.Percent(1f);
        string btnText = blockLaunching
            ? "REFRESHING..."
            : (!healthy ? "REFRESH REQUIRED" : (!compatible ? "UPDATE HUB" : "PLAY"));
        if (UiSystem.Button(ref _ui, StringId.Hash($"btn_play_{g.Id}"), btnText, in playBtn, in world.Assets))
        {
            hub.RequestLaunchGameById(g.Id);
        }

        UiSystem.EndContainer(ref _ui);
    }

    private static UiStyle MakeButtonStyle(in HubAssets assets, ColorF bg, ColorF hover, float w, float h, bool disabled)
    {
        UiStyle s = UiStyle.DefaultButton(assets.MainFont);
        s.Width = UiSize.Fixed(w);
        s.Height = UiSize.Fixed(h);
        s.BackgroundColor = bg;
        s.HoverColor = hover;
        s.PressedColor = new ColorF(bg.R * 0.72f, bg.G * 0.72f, bg.B * 0.72f, 1.0f);
        s.FontScale = 0.40f;
        s.Disabled = (byte)(disabled ? 1 : 0);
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
