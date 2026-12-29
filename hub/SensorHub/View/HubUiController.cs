using System;
using System.Collections.Generic;
using BringEngine.Assets;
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
    private static readonly ColorF s_thumbFrameBg = new(0.05f, 0.08f, 0.15f, 1.0f);
    private static readonly ColorF s_thumbPlaceholderText = new(0.54f, 0.64f, 0.78f, 0.92f);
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
    private int _currentPage;

    public int CurrentPage => _currentPage;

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
            maxNodes: 1024,
            maxWidgets: 1024,
            frameTextBytes: 49152,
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
        DrawGamesGrid(ref world, hub, in assets, uiW, uiH, refreshBlocking || refreshModalVisible);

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

    /// <summary>
    /// Computes responsive grid geometry and wall-friendly pagination so every card's PLAY button
    /// stays fully visible without requiring a mouse scroll wheel.
    /// </summary>
    public static void ComputeGridPagination(
        float uiW,
        float uiH,
        bool hasNoticeBanner,
        int totalGames,
        int requestedPage,
        out int columns,
        out float cardW,
        out float cardH,
        out int rowsPerPage,
        out int pageSize,
        out int pageCount,
        out int clampedPage,
        out int startIndex,
        out int endIndex)
    {
        const float gap = 16f;
        const float paginationBarH = 52f;
        const float paginationGap = 12f;

        float contentWidth = MathF.Max(600f, uiW - 58f);
        columns = Math.Clamp((int)MathF.Floor((contentWidth + gap) / 380f), 2, 4);
        cardW = MathF.Floor((contentWidth - gap * columns) / columns);

        float frameW = MathF.Max(160f, cardW - 24f);
        float imgW = MathF.Max(156f, frameW - 4f);
        float imgH = MathF.Round(imgW * 9f / 16f);
        cardH = imgH + 4f + 168f;

        // Top bar (74) + root vertical padding (48) + gap (16) [+ optional notice banner (48 + 16)]
        float topUsed = 48f + 74f + 16f + (hasNoticeBanner ? 64f : 0f);
        float availH = MathF.Max(cardH + 8f, uiH - topUsed);
        float innerHNoBar = MathF.Max(cardH, availH - 8f);
        int rowsNoBar = Math.Max(1, (int)MathF.Floor((innerHNoBar + gap) / (cardH + gap)));

        if (totalGames <= columns * rowsNoBar)
        {
            rowsPerPage = rowsNoBar;
            pageSize = Math.Max(1, columns * rowsPerPage);
            pageCount = 1;
            clampedPage = 0;
            startIndex = 0;
            endIndex = Math.Max(0, totalGames);
            return;
        }

        float innerHWithBar = MathF.Max(cardH, availH - paginationBarH - paginationGap - 8f);
        rowsPerPage = Math.Max(1, (int)MathF.Floor((innerHWithBar + gap) / (cardH + gap)));
        pageSize = Math.Max(1, columns * rowsPerPage);
        pageCount = Math.Max(1, (totalGames + pageSize - 1) / pageSize);
        clampedPage = Math.Clamp(requestedPage, 0, pageCount - 1);
        startIndex = clampedPage * pageSize;
        endIndex = Math.Min(totalGames, startIndex + pageSize);
    }

    private void DrawGamesGrid(
        ref EngineWorld world,
        HubRuntimeState hub,
        in HubAssets assets,
        float uiW,
        float uiH,
        bool blockLaunching)
    {
        List<InstalledGameRecord> games = hub.GetGamesSnapshot();
        bool hasBanner = !string.IsNullOrWhiteSpace(hub.NoticeBannerText);

        ComputeGridPagination(
            uiW,
            uiH,
            hasBanner,
            games.Count,
            _currentPage,
            out _,
            out float cardW,
            out _,
            out _,
            out _,
            out int pageCount,
            out int clampedPage,
            out int startIdx,
            out int endIdx);
        _currentPage = clampedPage;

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
            const float gap = 16f;

            UiStyle grid = UiStyle.DefaultContainer();
            grid.Direction = UiLayoutDirection.Grid;
            grid.Width = UiSize.Percent(1f);
            grid.Height = UiSize.Fit();
            grid.Padding = default;
            grid.Gap = gap;
            grid.CrossGap = gap;
            UiSystem.BeginContainer(ref _ui, StringId.Hash("hub_cards_grid"), in grid);

            for (int i = startIdx; i < endIdx; i++)
            {
                InstalledGameRecord g = games[i];
                DrawGameCard(ref world, hub, in assets, g, cardW, blockLaunching);
            }

            UiSystem.EndContainer(ref _ui);
        }

        UiSystem.EndScrollArea(ref _ui);

        // Wall-hittable pagination bar whenever total games exceed a single fully-visible page
        if (pageCount > 1)
        {
            UiStyle pager = UiStyle.DefaultPanel(s_topBarBg);
            pager.Direction = UiLayoutDirection.Row;
            pager.Width = UiSize.Percent(1f);
            pager.Height = UiSize.Fixed(52f);
            pager.Padding = UiEdges.Symmetric(18f, 4f);
            pager.Gap = 20f;
            pager.AlignItems = UiAlign.Center;
            pager.JustifyContent = UiJustify.Center;
            ApplyRoundedShader(ref pager, in assets, 10f);
            UiSystem.BeginContainer(ref _ui, StringId.Hash("hub_pagination_bar"), in pager);

            UiStyle prevBtn = MakeButtonStyle(assets, s_btnSecondary, s_btnSecondaryHover, 156f, 42f, disabled: _currentPage <= 0);
            if (UiSystem.Button(ref _ui, StringId.Hash("btn_page_prev"), "< Prev", in prevBtn, in world.Assets))
            {
                _currentPage = Math.Max(0, _currentPage - 1);
            }

            UiStyle pageLbl = UiStyle.DefaultLabel(assets.MainFont, 0.40f, ColorF.White);
            pageLbl.TextAlignH = TextAlignmentH.Center;
            pageLbl.Width = UiSize.Fixed(260f);
            UiSystem.Label(
                ref _ui,
                StringId.Hash("hub_page_label"),
                $"Page {_currentPage + 1} / {pageCount}  ({startIdx + 1}-{endIdx} of {games.Count})",
                in pageLbl,
                in world.Assets);

            UiStyle nextBtn = MakeButtonStyle(assets, s_btnSecondary, s_btnSecondaryHover, 156f, 42f, disabled: _currentPage >= pageCount - 1);
            if (UiSystem.Button(ref _ui, StringId.Hash("btn_page_next"), "Next >", in nextBtn, in world.Assets))
            {
                _currentPage = Math.Min(pageCount - 1, _currentPage + 1);
            }

            UiSystem.EndContainer(ref _ui);
        }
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

        // 16:9 representative screenshot area inside a crisp rounded dark-slate frame (zero aspect distortion)
        const float cardPad = 12f;
        const float framePad = 2f;
        float frameW = MathF.Max(160f, cardWidth - cardPad * 2f);
        float imgW = MathF.Max(156f, frameW - framePad * 2f);
        float imgH = MathF.Round(imgW * 9f / 16f);
        float frameH = imgH + framePad * 2f;
        float cardHeight = frameH + 168f; // ~377px at 1280x720 (3 columns), comfortably inside ScrollArea

        UiStyle card = UiStyle.DefaultPanel(s_cardBg);
        card.Direction = UiLayoutDirection.Column;
        card.Width = UiSize.Fixed(cardWidth);
        card.Height = UiSize.Fixed(cardHeight);
        card.Padding = UiEdges.All(cardPad);
        card.Gap = 8f;
        card.AlignItems = UiAlign.Stretch;
        card.JustifyContent = UiJustify.SpaceBetween;
        ApplyRoundedShader(ref card, in assets, 12f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash($"card_{g.Id}"), in card);

        // 1. Representative 16:9 In-Game Screenshot Preview (or styled dark-slate placeholder)
        UiStyle thumbFrame = UiStyle.DefaultPanel(s_thumbFrameBg);
        thumbFrame.Direction = UiLayoutDirection.Column;
        thumbFrame.Width = UiSize.Fixed(frameW);
        thumbFrame.Height = UiSize.Fixed(frameH);
        thumbFrame.Padding = UiEdges.All(framePad);
        thumbFrame.Gap = 0f;
        thumbFrame.AlignItems = UiAlign.Center;
        thumbFrame.JustifyContent = UiJustify.Center;
        thumbFrame.BlockPointer = 0;
        if (assets.RoundedPanelShader.IsValid)
        {
            thumbFrame.CustomShader = assets.RoundedPanelShader;
            thumbFrame.ShaderParams = new Vec4(8f, 1.5f, 0.16f, 0f);
        }

        UiSystem.BeginContainer(ref _ui, StringId.Hash($"card_thumb_frame_{g.Id}"), in thumbFrame);

        HubThumbnailInfo thumb = HubThumbnailInfo.Invalid;
        bool hasThumb = hub.ThumbnailCache != null && hub.ThumbnailCache.TryGetCached(g.Id, out thumb) && thumb.IsValid;
        if (hasThumb)
        {
            float srcAspect = (float)thumb.Width / thumb.Height;
            float boxAspect = imgW / imgH;
            float drawW = imgW;
            float drawH = imgH;
            if (MathF.Abs(srcAspect - boxAspect) > 0.02f)
            {
                if (srcAspect > boxAspect)
                {
                    drawH = MathF.Max(1f, MathF.Round(imgW / srcAspect));
                }
                else
                {
                    drawW = MathF.Max(1f, MathF.Round(imgH * srcAspect));
                }
            }

            var region = new SpriteRegionData
            {
                Name = StringId.Hash($"hub/thumb/{g.Id}"),
                OwnerBundle = HubThumbnailCache.HubThumbnailBundleId,
                AtlasTexture = thumb.Texture,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(thumb.Width, thumb.Height),
                SliceBorders = Vec4.Zero,
                Pivot = new Vec2(0.5f, 0.5f),
                Valid = 1,
            };

            UiStyle imgStyle = UiStyle.DefaultContainer();
            imgStyle.Padding = default;
            imgStyle.Width = UiSize.Fixed(drawW);
            imgStyle.Height = UiSize.Fixed(drawH);
            imgStyle.BlockPointer = 0;
            ApplyRoundedShader(ref imgStyle, in assets, 6f);
            UiSystem.Image(ref _ui, StringId.Hash($"card_thumb_img_{g.Id}"), in region, in imgStyle, ColorF.White);
        }
        else
        {
            UiStyle phLbl = UiStyle.DefaultLabel(assets.MainFont, 0.34f, s_thumbPlaceholderText);
            phLbl.TextAlignH = TextAlignmentH.Center;
            phLbl.TextAlignV = TextAlignmentV.Middle;
            UiSystem.Label(ref _ui, StringId.Hash($"card_thumb_ph_{g.Id}"), "NO PREVIEW YET", in phLbl, in world.Assets);
        }

        UiSystem.EndContainer(ref _ui);

        // 2. Compact metadata section (Header + Version + 2-line Description)
        UiStyle infoCol = UiStyle.DefaultContainer();
        infoCol.Direction = UiLayoutDirection.Column;
        infoCol.Width = UiSize.Percent(1f);
        infoCol.Height = UiSize.Grow(1f);
        infoCol.Padding = UiEdges.Symmetric(2f, 0f);
        infoCol.Gap = 4f;
        infoCol.AlignItems = UiAlign.Stretch;
        UiSystem.BeginContainer(ref _ui, StringId.Hash($"card_info_{g.Id}"), in infoCol);

        // Header row: Name + status badge
        UiStyle hdr = UiStyle.DefaultContainer();
        hdr.Direction = UiLayoutDirection.Row;
        hdr.Width = UiSize.Percent(1f);
        hdr.Height = UiSize.Fixed(28f);
        hdr.Padding = default;
        hdr.Gap = 8f;
        hdr.AlignItems = UiAlign.Center;
        hdr.JustifyContent = UiJustify.SpaceBetween;
        UiSystem.BeginContainer(ref _ui, StringId.Hash($"card_hdr_{g.Id}"), in hdr);

        string displayName = string.IsNullOrWhiteSpace(g.Name) ? g.Id : g.Name;
        if (displayName.Length > 22)
        {
            displayName = displayName.Substring(0, 19).TrimEnd() + "...";
        }

        UiStyle nameStyle = UiStyle.DefaultLabel(assets.MainFont, 0.48f, ColorF.White);
        nameStyle.Width = UiSize.Grow(1f);
        nameStyle.TextAlignV = TextAlignmentV.Middle;
        UiSystem.Label(ref _ui, StringId.Hash($"card_name_{g.Id}"), displayName, in nameStyle, in world.Assets);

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
        badge.Padding = UiEdges.Symmetric(9f, 3f);
        badge.BlockPointer = 0;
        ApplyRoundedShader(ref badge, in assets, 6f);
        UiSystem.BeginContainer(ref _ui, StringId.Hash($"card_badge_{g.Id}"), in badge);
        UiStyle bLbl = UiStyle.DefaultLabel(assets.MainFont, 0.27f, ColorF.White);
        UiSystem.Label(ref _ui, StringId.Hash($"card_badge_lbl_{g.Id}"), badgeText, in bLbl, in world.Assets);
        UiSystem.EndContainer(ref _ui);

        UiSystem.EndContainer(ref _ui);

        // Version line
        UiStyle verLbl = UiStyle.DefaultLabel(assets.MainFont, 0.30f, s_cardBorderAccent);
        UiSystem.Label(ref _ui, StringId.Hash($"card_ver_{g.Id}"), $"v{g.Version}  |  {g.Id}", in verLbl, in world.Assets);

        // Concise 2-line description (strictly word-clamped so text never overlaps PLAY button)
        string desc = TruncateDescription(g.Description, maxChars: 86);
        UiStyle descLbl = UiStyle.DefaultLabel(assets.MainFont, 0.31f, s_textMuted);
        descLbl.Width = UiSize.Percent(1f);
        descLbl.Height = UiSize.Grow(1f);
        descLbl.LineSpacing = 1.12f;
        descLbl.WrapText = 1;
        UiSystem.Label(ref _ui, StringId.Hash($"card_desc_{g.Id}"), desc, in descLbl, in world.Assets);

        UiSystem.EndContainer(ref _ui);

        // 3. Full-width PLAY button (or crisp non-interactive status bar when disabled)
        string btnText = blockLaunching
            ? "REFRESHING..."
            : (!healthy ? "REFRESH REQUIRED" : (!compatible ? "UPDATE HUB" : "PLAY"));
        if (canPlay)
        {
            UiStyle playBtn = MakeButtonStyle(assets, s_btnPlay, s_btnPlayHover, frameW, 42f, disabled: false);
            playBtn.Width = UiSize.Percent(1f);
            if (UiSystem.Button(ref _ui, StringId.Hash($"btn_play_{g.Id}"), btnText, in playBtn, in world.Assets))
            {
                hub.RequestLaunchGameById(g.Id);
            }
        }
        else
        {
            UiStyle disabledBtn = UiStyle.DefaultPanel(new ColorF(0.18f, 0.23f, 0.34f, 0.94f));
            disabledBtn.Direction = UiLayoutDirection.Row;
            disabledBtn.Width = UiSize.Percent(1f);
            disabledBtn.Height = UiSize.Fixed(42f);
            disabledBtn.Padding = UiEdges.Symmetric(14f, 8f);
            disabledBtn.AlignItems = UiAlign.Center;
            disabledBtn.JustifyContent = UiJustify.Center;
            disabledBtn.BlockPointer = 1;
            ApplyRoundedShader(ref disabledBtn, in assets, 8f);
            UiSystem.BeginContainer(ref _ui, StringId.Hash($"btn_play_disabled_{g.Id}"), in disabledBtn);
            UiStyle disLbl = UiStyle.DefaultLabel(assets.MainFont, 0.38f, new ColorF(0.74f, 0.81f, 0.92f, 0.92f));
            disLbl.TextAlignH = TextAlignmentH.Center;
            disLbl.TextAlignV = TextAlignmentV.Middle;
            UiSystem.Label(ref _ui, StringId.Hash($"btn_play_disabled_lbl_{g.Id}"), btnText, in disLbl, in world.Assets);
            UiSystem.EndContainer(ref _ui);
        }

        UiSystem.EndContainer(ref _ui);
    }

    private static string TruncateDescription(string? description, int maxChars)
    {
        string text = string.IsNullOrWhiteSpace(description)
            ? "Interactive-wall sensor game."
            : description.Trim().Replace('\r', ' ').Replace('\n', ' ');

        if (text.Length <= maxChars)
        {
            return text;
        }

        int cut = maxChars - 3;
        int lastSpace = text.LastIndexOf(' ', cut);
        if (lastSpace > cut / 2)
        {
            cut = lastSpace;
        }

        return text.Substring(0, cut).TrimEnd('.', ',', ';', ':', ' ') + "...";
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
