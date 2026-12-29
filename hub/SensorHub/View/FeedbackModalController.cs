using System;
using System.Threading;
using System.Threading.Tasks;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using SensorHub.Core;

namespace SensorHub.View;

/// <summary>
/// Help &amp; Feedback modal rendered on SensorHub's permanent <c>DepthOrder = 110</c> overlay camera.
/// Uses Bring Engine UTF-8 <see cref="UiSystem.TextInput"/> boxes wired to <c>PlatformSystem.StartTextInput</c>/<c>StopTextInput</c>,
/// optional non-PII diagnostics toggle, async submission via <see cref="FeedbackClientService"/>,
/// and clear <c>Feedback #N sent!</c> confirmation or retryable error display.
/// </summary>
public sealed class FeedbackModalController
{
    private static readonly ColorF s_scrim = new(0.02f, 0.04f, 0.09f, 0.82f);
    private static readonly ColorF s_modalBg = new(0.08f, 0.12f, 0.22f, 0.99f);
    private static readonly ColorF s_inputBg = new(0.04f, 0.07f, 0.14f, 1.0f);
    private static readonly ColorF s_inputHover = new(0.07f, 0.11f, 0.21f, 1.0f);
    private static readonly ColorF s_btnSubmit = new(0.11f, 0.64f, 0.44f, 1.0f);
    private static readonly ColorF s_btnSubmitHover = new(0.16f, 0.76f, 0.54f, 1.0f);
    private static readonly ColorF s_btnSecondary = new(0.18f, 0.24f, 0.37f, 1.0f);
    private static readonly ColorF s_btnSecondaryHover = new(0.26f, 0.34f, 0.50f, 1.0f);
    private static readonly ColorF s_textMuted = new(0.74f, 0.82f, 0.94f, 1.0f);
    private static readonly ColorF s_accent = new(0.25f, 0.82f, 1.0f, 1.0f);

    private readonly object _sync = new();

    private FixedString256 _titleInput;
    private FixedString256 _descriptionInput;
    private bool _includeDiagnostics = true;

    private bool _isSubmitting;
    private bool _clearInputsOnLogicThread;
    private FeedbackSubmitResult? _lastResult;
    private string _clientValidationError = string.Empty;
    private nint _logPtr;

    public unsafe void BindLogger(LogState* log) => _logPtr = (nint)log;

    public bool IsSubmitting
    {
        get
        {
            lock (_sync)
            {
                return _isSubmitting;
            }
        }
    }

    public FeedbackSubmitResult? LastResult
    {
        get
        {
            lock (_sync)
            {
                return _lastResult;
            }
        }
    }

    public string ClientValidationError
    {
        get
        {
            lock (_sync)
            {
                return _clientValidationError;
            }
        }
    }

    /// <summary>
    /// Clears transient validation errors and prior submission confirmation/error banners
    /// (skipped safely while a submission is currently in flight).
    /// </summary>
    public void ResetTransientStatus()
    {
        lock (_sync)
        {
            if (_isSubmitting)
            {
                return;
            }

            _clientValidationError = string.Empty;
            _lastResult = null;
        }
    }

    internal void SetTransientStatusForTest(string validationError, FeedbackSubmitResult? lastResult, bool isSubmitting = false)
    {
        lock (_sync)
        {
            _clientValidationError = validationError ?? string.Empty;
            _lastResult = lastResult;
            _isSubmitting = isSubmitting;
        }
    }

    public void DrawModal(
        ref UiContext ui,
        ref EngineWorld world,
        HubRuntimeState hub,
        in HubAssets assets,
        in InputState input,
        float uiW,
        float uiH)
    {
        bool submitting;
        FeedbackSubmitResult? result;
        string clientValidationError;
        bool shouldClearInputs;
        lock (_sync)
        {
            submitting = _isSubmitting;
            result = _lastResult;
            clientValidationError = _clientValidationError;
            shouldClearInputs = _clearInputsOnLogicThread;
            _clearInputsOnLogicThread = false;
        }

        if (shouldClearInputs)
        {
            _titleInput = default;
            _descriptionInput = default;
        }

        UiStyle scrim = UiStyle.DefaultPanel(s_scrim);
        scrim.Direction = UiLayoutDirection.Overlay;
        scrim.Anchor = UiAnchor.Center;
        scrim.Width = UiSize.Fixed(uiW);
        scrim.Height = UiSize.Fixed(uiH);
        scrim.Padding = UiEdges.All(24f);
        scrim.BlockPointer = 1;
        UiSystem.BeginContainer(ref ui, StringId.Hash("fb_scrim"), in scrim);

        UiStyle modal = UiStyle.DefaultPanel(s_modalBg);
        modal.Direction = UiLayoutDirection.Column;
        modal.Anchor = UiAnchor.Center;
        modal.Width = UiSize.Fixed(MathF.Min(700f, uiW - 64f));
        modal.Height = UiSize.Fit(500f);
        modal.Padding = UiEdges.All(24f);
        modal.Gap = 12f;
        modal.AlignItems = UiAlign.Stretch;
        ApplyRoundedShader(ref modal, in assets, 14f);
        UiSystem.BeginContainer(ref ui, StringId.Hash("fb_modal"), in modal);

        // Header
        UiStyle hdr = UiStyle.DefaultContainer();
        hdr.Direction = UiLayoutDirection.Row;
        hdr.Width = UiSize.Percent(1f);
        hdr.Padding = default;
        hdr.AlignItems = UiAlign.Center;
        hdr.JustifyContent = UiJustify.SpaceBetween;
        UiSystem.BeginContainer(ref ui, StringId.Hash("fb_hdr"), in hdr);

        UiStyle titleStyle = UiStyle.DefaultLabel(assets.MainFont, 0.56f, ColorF.White);
        UiSystem.Label(ref ui, StringId.Hash("fb_heading"), "Help & Send Feedback", in titleStyle, in world.Assets);

        string contextText = hub.ScreenMode == HubScreenMode.InGame && hub.PluginHost.ActiveManifest != null
            ? $"Game: {hub.PluginHost.ActiveManifest.Name} v{hub.PluginHost.ActiveManifest.Version} | Hub v{HubVersion.Current}"
            : $"SensorHub Launcher | Hub v{HubVersion.Current}";
        UiStyle ctxLbl = UiStyle.DefaultLabel(assets.MainFont, 0.34f, s_accent);
        UiSystem.Label(ref ui, StringId.Hash("fb_ctx"), contextText, in ctxLbl, in world.Assets);
        UiSystem.EndContainer(ref ui);

        UiStyle hintLbl = UiStyle.DefaultLabel(assets.MainFont, 0.34f, s_textMuted);
        hintLbl.WrapText = 1;
        UiSystem.Label(
            ref ui,
            StringId.Hash("fb_hint"),
            "Report a bug, calibration issue, or game suggestion. Click a field below to type.",
            in hintLbl,
            in world.Assets);

        // Problem Title field
        UiStyle fieldLbl = UiStyle.DefaultLabel(assets.MainFont, 0.36f, ColorF.White);
        UiSystem.Label(ref ui, StringId.Hash("fb_lbl_title"), "Problem Title (3 - 120 chars):", in fieldLbl, in world.Assets);

        UiStyle titleBox = MakeInputStyle(assets, 46f, submitting);
        if (UiSystem.TextInput(ref ui, StringId.Hash("fb_input_title"), ref _titleInput, in titleBox, in input, in world.Assets))
        {
            ResetTransientStatus();
            clientValidationError = string.Empty;
            result = null;
        }

        // Problem Description field
        UiStyle descFieldLbl = UiStyle.DefaultLabel(assets.MainFont, 0.36f, ColorF.White);
        UiSystem.Label(ref ui, StringId.Hash("fb_lbl_desc"), "Problem Description (10+ chars):", in descFieldLbl, in world.Assets);

        UiStyle descBox = MakeInputStyle(assets, 92f, submitting);
        descBox.WrapText = 1;
        descBox.TextAlignV = TextAlignmentV.Top;
        if (UiSystem.TextInput(ref ui, StringId.Hash("fb_input_desc"), ref _descriptionInput, in descBox, in input, in world.Assets))
        {
            ResetTransientStatus();
            clientValidationError = string.Empty;
            result = null;
        }

        // Include technical diagnostics & full session log toggle
        UiStyle togStyle = UiStyle.DefaultContainer();
        togStyle.Width = UiSize.Percent(1f);
        togStyle.Height = UiSize.Fixed(34f);
        togStyle.Font = assets.MainFont;
        togStyle.FontScale = 0.36f;
        togStyle.TextColor = ColorF.White;
        togStyle.AccentColor = s_accent;
        togStyle.Disabled = (byte)(submitting ? 1 : 0);
        UiSystem.Toggle(
            ref ui,
            StringId.Hash("fb_tog_diag"),
            "Include game diagnostics & full log (non-PII Hub/game state & engine.log)",
            ref _includeDiagnostics,
            in togStyle,
            in world.Assets);

        if (string.IsNullOrWhiteSpace(hub.EffectiveFeedbackUrl))
        {
            UiStyle noUrlLbl = UiStyle.DefaultLabel(assets.MainFont, 0.34f, new ColorF(1.0f, 0.78f, 0.32f, 1.0f));
            noUrlLbl.WrapText = 1;
            UiSystem.Label(
                ref ui,
                StringId.Hash("fb_no_url"),
                "Feedback endpoint not configured yet. Set SENSOR_HUB_FEEDBACK_URL or pass --feedback-url <url>.",
                in noUrlLbl,
                in world.Assets);
        }

        // Status / confirmation / error banner
        if (submitting)
        {
            UiStyle loadBanner = UiStyle.DefaultPanel(new ColorF(0.10f, 0.24f, 0.42f, 0.96f));
            loadBanner.Width = UiSize.Percent(1f);
            loadBanner.Padding = UiEdges.Symmetric(14f, 10f);
            ApplyRoundedShader(ref loadBanner, in assets, 8f);
            UiSystem.BeginContainer(ref ui, StringId.Hash("fb_loading_banner"), in loadBanner);
            UiStyle lTxt = UiStyle.DefaultLabel(assets.MainFont, 0.38f, s_accent);
            UiSystem.Label(ref ui, StringId.Hash("fb_loading_txt"), "Sending feedback...", in lTxt, in world.Assets);
            UiSystem.EndContainer(ref ui);
        }
        else if (!string.IsNullOrEmpty(clientValidationError))
        {
            DrawStatusBanner(ref ui, in world, in assets, isSuccess: false, clientValidationError);
        }
        else if (result != null)
        {
            DrawStatusBanner(ref ui, in world, in assets, isSuccess: result.Ok, result.UserMessage);
        }

        // Footer buttons
        UiStyle footer = UiStyle.DefaultContainer();
        footer.Direction = UiLayoutDirection.Row;
        footer.Width = UiSize.Percent(1f);
        footer.Height = UiSize.Fixed(48f);
        footer.Padding = default;
        footer.Gap = 12f;
        footer.AlignItems = UiAlign.Center;
        footer.JustifyContent = UiJustify.End;
        UiSystem.BeginContainer(ref ui, StringId.Hash("fb_footer"), in footer);

        UiStyle closeBtn = MakeButton(assets, s_btnSecondary, s_btnSecondaryHover, 140f, 44f, disabled: false);
        if (UiSystem.Button(ref ui, StringId.Hash("fb_btn_close"), "Close", in closeBtn, in world.Assets))
        {
            hub.FeedbackModalOpen = false;
            ResetTransientStatus();
        }

        bool canRetry = result != null && !result.Ok;
        string submitLabel = submitting ? "Sending..." : (canRetry ? "Retry Submit" : "Submit Feedback");
        UiStyle submitBtn = MakeButton(assets, s_btnSubmit, s_btnSubmitHover, 190f, 44f, disabled: submitting);
        if (UiSystem.Button(ref ui, StringId.Hash("fb_btn_submit"), submitLabel, in submitBtn, in world.Assets))
        {
            TryStartSubmit(hub);
        }

        UiSystem.EndContainer(ref ui);
        UiSystem.EndContainer(ref ui);
        UiSystem.EndContainer(ref ui);
    }

    private void TryStartSubmit(HubRuntimeState hub)
    {
        lock (_sync)
        {
            if (_isSubmitting)
            {
                return;
            }
        }

        string title = _titleInput.ToString();
        string description = _descriptionInput.ToString();

        var validationProbe = new FeedbackSubmissionRequest
        {
            Title = title,
            Description = description,
        };
        if (!FeedbackClientService.ValidateClientInput(validationProbe, out string valErr))
        {
            lock (_sync)
            {
                _clientValidationError = valErr;
            }

            return;
        }

        string? gameId = hub.ScreenMode == HubScreenMode.InGame ? hub.PluginHost.ActiveManifest?.Id : null;
        string? gameVersion = hub.ScreenMode == HubScreenMode.InGame ? hub.PluginHost.ActiveManifest?.Version : null;

        string? diagnostics = null;
        string? logFilePath = null;
        if (_includeDiagnostics)
        {
            string? gameDiagText = null;
            if (hub.ScreenMode == HubScreenMode.InGame && hub.PluginHost.HasActiveGame)
            {
                Span<char> diagBuf = stackalloc char[2048];
                int written = hub.PluginHost.WriteDiagnostics(diagBuf);
                if (written > 0)
                {
                    gameDiagText = new string(diagBuf.Slice(0, written));
                }
            }

            diagnostics = BuildDiagnosticsSafe(hub, gameId, gameVersion, gameDiagText);

            // Flush active native logger synchronously on LogicThread (NEVER pass raw LogState* to ThreadPool!)
            FlushLoggerOnLogicThread();
            logFilePath = hub.LogFilePath;
        }

        string endpoint = hub.EffectiveFeedbackUrl;
        string appId = hub.EffectiveFeedbackAppId;
        FeedbackClientService feedbackService = hub.FeedbackService;

        lock (_sync)
        {
            if (_isSubmitting)
            {
                return;
            }

            _isSubmitting = true;
            _lastResult = null;
            _clientValidationError = string.Empty;
        }

        // Offload log file I/O and HTTP POST onto ThreadPool with managed strings only (zero LogicThread stall, zero UAF)
        _ = Task.Run(() => SubmitFeedbackTaskAsync(
            feedbackService,
            endpoint,
            appId,
            title,
            description,
            gameId,
            gameVersion,
            diagnostics,
            logFilePath));
    }

    private unsafe string BuildDiagnosticsSafe(
        HubRuntimeState hub,
        string? gameId,
        string? gameVersion,
        string? gameDiagText)
    {
        return FeedbackClientService.BuildDiagnosticsBundle(
            activeGameId: gameId,
            activeGameVersion: gameVersion,
            gameDiagnostics: gameDiagText,
            lidarStatus: hub.LidarStatus,
            lidarPort: hub.LidarActivePort.Length > 0 ? hub.LidarActivePort.ToString() : hub.PreferredComPort.ToString(),
            calibration: in hub.Calibration,
            bgCaptured: hub.LidarDetector.BgCaptured != 0);
    }

    private unsafe void FlushLoggerOnLogicThread()
    {
        LogState* log = (LogState*)_logPtr;
        if (log == null)
        {
            return;
        }

        try
        {
            LogSystem.Flush(log);
        }
        catch
        {
        }
    }

    private static unsafe string ReadSessionLogOffThread(string logFilePath)
    {
        return FeedbackClientService.ReadSessionLogSafe(
            logFilePath: logFilePath,
            activeLog: null,
            maxChars: FeedbackClientService.MaxLogTextLength);
    }

    private async Task SubmitFeedbackTaskAsync(
        FeedbackClientService feedbackService,
        string endpoint,
        string appId,
        string title,
        string description,
        string? gameId,
        string? gameVersion,
        string? diagnostics,
        string? logFilePath)
    {
        FeedbackSubmitResult? res = null;
        try
        {
            string? logText = null;
            if (!string.IsNullOrEmpty(logFilePath))
            {
                string sessionLog = ReadSessionLogOffThread(logFilePath);
                if (!string.IsNullOrEmpty(sessionLog))
                {
                    logText = sessionLog;
                }
            }

            var req = new FeedbackSubmissionRequest
            {
                Title = title,
                Description = description,
                GameId = gameId,
                GameVersion = gameVersion,
                HubVersion = HubVersion.Current,
                Diagnostics = diagnostics,
                LogText = logText,
            };

            res = await feedbackService
                .SubmitAsync(endpoint, req, appId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            res = new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = 0,
                UserMessage = $"Unexpected error sending feedback: {ex.Message}",
            };
        }
        finally
        {
            lock (_sync)
            {
                _isSubmitting = false;
                if (res != null)
                {
                    _lastResult = res;
                    if (res.Ok)
                    {
                        _clearInputsOnLogicThread = true;
                    }
                }
            }
        }
    }

    private static void DrawStatusBanner(
        ref UiContext ui,
        in EngineWorld world,
        in HubAssets assets,
        bool isSuccess,
        string message)
    {
        ColorF bg = isSuccess
            ? new ColorF(0.08f, 0.36f, 0.22f, 0.98f)
            : new ColorF(0.46f, 0.14f, 0.16f, 0.98f);
        ColorF fg = isSuccess
            ? new ColorF(0.58f, 1.0f, 0.76f, 1.0f)
            : new ColorF(1.0f, 0.72f, 0.68f, 1.0f);

        UiStyle banner = UiStyle.DefaultPanel(bg);
        banner.Width = UiSize.Percent(1f);
        banner.Padding = UiEdges.Symmetric(14f, 10f);
        ApplyRoundedShader(ref banner, in assets, 8f);
        UiSystem.BeginContainer(ref ui, StringId.Hash("fb_status_banner"), in banner);

        UiStyle lbl = UiStyle.DefaultLabel(assets.MainFont, 0.38f, fg);
        lbl.WrapText = 1;
        UiSystem.Label(ref ui, StringId.Hash("fb_status_txt"), message, in lbl, in world.Assets);

        UiSystem.EndContainer(ref ui);
    }

    private static UiStyle MakeInputStyle(in HubAssets assets, float height, bool disabled)
    {
        UiStyle s = UiStyle.DefaultContainer();
        s.Width = UiSize.Percent(1f);
        s.Height = UiSize.Fixed(height);
        s.Padding = UiEdges.Symmetric(12f, 10f);
        s.BackgroundColor = s_inputBg;
        s.HoverColor = s_inputHover;
        s.FocusedBorderColor = s_accent;
        s.TextColor = ColorF.White;
        s.Font = assets.MainFont;
        s.FontScale = 0.38f;
        s.BlockPointer = 1;
        s.Disabled = (byte)(disabled ? 1 : 0);
        ApplyRoundedShader(ref s, in assets, 8f);
        return s;
    }

    private static UiStyle MakeButton(in HubAssets assets, ColorF bg, ColorF hover, float w, float h, bool disabled)
    {
        UiStyle s = UiStyle.DefaultButton(assets.MainFont);
        s.Width = UiSize.Fixed(w);
        s.Height = UiSize.Fixed(h);
        s.BackgroundColor = bg;
        s.HoverColor = hover;
        s.PressedColor = new ColorF(bg.R * 0.72f, bg.G * 0.72f, bg.B * 0.72f, 1.0f);
        s.FontScale = 0.38f;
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
