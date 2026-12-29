using System;
using System.Buffers;
using System.IO;
using System.Text.Json;

namespace SensorHub.Core;

/// <summary>
/// Persistent SensorHub settings stored at <c>&lt;dataDir&gt;\hub_settings.json</c>
/// (default <c>%LOCALAPPDATA%\SensorHub</c>) with zero-reflection JSON parsing and atomic replacement.
/// </summary>
public sealed class HubSettings
{
    public const int CurrentSchemaVersion = 1;
    public const string SettingsFileName = "hub_settings.json";

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>OS mouse cursor visibility during gameplay (default false; auto-shown while menus/modals are open).</summary>
    public bool MouseCursorVisible { get; set; }

    /// <summary>Allows left-clicking the screen to fire Mouse WallHitInput events (default true when LiDAR is disconnected).</summary>
    public bool MouseTestClickEnabled { get; set; } = true;

    /// <summary>Master audio mute/unmute toggle.</summary>
    public bool SoundEnabled { get; set; } = true;

    /// <summary>Master audio volume in [0.0, 1.0].</summary>
    public float MasterVolume { get; set; } = 1.0f;

    /// <summary>Target display/projector 0-based index (-1 = OS primary display).</summary>
    public int DisplayIndex { get; set; } = -1;

    /// <summary>Borderless fullscreen desktop window mode (toggled by F11 or Settings).</summary>
    public bool BorderlessFullscreen { get; set; } = true;

    /// <summary>Enables live debug hit rings + LiDAR scan overlay.</summary>
    public bool DebugOverlayEnabled { get; set; }

    /// <summary>Enables 3x3 calibration verification crosshairs overlay.</summary>
    public bool ShowCrosshairs { get; set; }

    /// <summary>Remote catalog manifest JSON URL used ONLY when the user explicitly clicks Refresh Games.</summary>
    public string CatalogUrl { get; set; } = HubVersion.DefaultCatalogUrl;

    /// <summary>Base URL for the Feedback Worker API (overridable via SENSOR_HUB_FEEDBACK_URL or --feedback-url).</summary>
    public string FeedbackEndpointUrl { get; set; } = HubVersion.DefaultFeedbackEndpointUrl;

    /// <summary>Optional X-App-Id header value for the Feedback Worker (overridable via SENSOR_HUB_FEEDBACK_APP_ID).</summary>
    public string FeedbackAppId { get; set; } = string.Empty;

    public static HubSettings CreateDefault() => new HubSettings();

    public HubSettings Clone() => new HubSettings
    {
        SchemaVersion = SchemaVersion,
        MouseCursorVisible = MouseCursorVisible,
        MouseTestClickEnabled = MouseTestClickEnabled,
        SoundEnabled = SoundEnabled,
        MasterVolume = MasterVolume,
        DisplayIndex = DisplayIndex,
        BorderlessFullscreen = BorderlessFullscreen,
        DebugOverlayEnabled = DebugOverlayEnabled,
        ShowCrosshairs = ShowCrosshairs,
        CatalogUrl = CatalogUrl,
        FeedbackEndpointUrl = FeedbackEndpointUrl,
        FeedbackAppId = FeedbackAppId,
    };

    public void Normalize()
    {
        if (SchemaVersion < 1)
        {
            SchemaVersion = CurrentSchemaVersion;
        }

        if (!float.IsFinite(MasterVolume))
        {
            MasterVolume = 1.0f;
        }
        else
        {
            MasterVolume = Math.Clamp(MasterVolume, 0.0f, 1.0f);
        }

        if (DisplayIndex < -1)
        {
            DisplayIndex = -1;
        }

        CatalogUrl = string.IsNullOrWhiteSpace(CatalogUrl)
            ? HubVersion.DefaultCatalogUrl
            : CatalogUrl.Trim();
        FeedbackEndpointUrl = string.IsNullOrWhiteSpace(FeedbackEndpointUrl)
            ? HubVersion.DefaultFeedbackEndpointUrl
            : FeedbackEndpointUrl.Trim();
        FeedbackAppId = string.IsNullOrWhiteSpace(FeedbackAppId)
            ? string.Empty
            : FeedbackAppId.Trim();
    }

    /// <summary>
    /// Resolves the effective Feedback Worker base URL with precedence:
    /// CLI override &gt; <c>SENSOR_HUB_FEEDBACK_URL</c> environment variable &gt; persisted setting.
    /// </summary>
    public string ResolveFeedbackEndpointUrl(string? cliOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(cliOverride))
        {
            return cliOverride.Trim();
        }

        string? envUrl = Environment.GetEnvironmentVariable(HubVersion.FeedbackEndpointEnvVar);
        if (!string.IsNullOrWhiteSpace(envUrl))
        {
            return envUrl.Trim();
        }

        return string.IsNullOrWhiteSpace(FeedbackEndpointUrl)
            ? HubVersion.DefaultFeedbackEndpointUrl
            : FeedbackEndpointUrl.Trim();
    }

    /// <summary>
    /// Resolves the optional <c>X-App-Id</c> header value with precedence:
    /// CLI override &gt; <c>SENSOR_HUB_FEEDBACK_APP_ID</c> environment variable &gt; persisted setting.
    /// </summary>
    public string ResolveFeedbackAppId(string? cliOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(cliOverride))
        {
            return cliOverride.Trim();
        }

        string? envId = Environment.GetEnvironmentVariable(HubVersion.FeedbackAppIdEnvVar);
        if (!string.IsNullOrWhiteSpace(envId))
        {
            return envId.Trim();
        }

        return string.IsNullOrWhiteSpace(FeedbackAppId) ? string.Empty : FeedbackAppId.Trim();
    }

    /// <summary>
    /// Resolves the effective catalog manifest URL with precedence: CLI override &gt; persisted setting &gt; default.
    /// </summary>
    public string ResolveCatalogUrl(string? cliOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(cliOverride))
        {
            return cliOverride.Trim();
        }

        return string.IsNullOrWhiteSpace(CatalogUrl) ? HubVersion.DefaultCatalogUrl : CatalogUrl.Trim();
    }
}

public static class HubSettingsStorage
{
    public static string GetDefaultDataDir()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = !string.IsNullOrWhiteSpace(localAppData) ? localAppData : AppContext.BaseDirectory;
        return Path.Combine(root, HubVersion.AppName);
    }

    public static string GetSettingsPath(string dataDir)
        => Path.Combine(dataDir, HubSettings.SettingsFileName);

    public static HubSettings LoadOrDefault(string dataDir)
    {
        string path = GetSettingsPath(dataDir);
        if (TryLoadFile(path, out HubSettings loaded))
        {
            return loaded;
        }

        string bakPath = path + ".bak";
        if (TryLoadFile(bakPath, out HubSettings fromBak))
        {
            return fromBak;
        }

        return HubSettings.CreateDefault();
    }

    public static bool TryLoadFile(string path, out HubSettings settings)
    {
        settings = HubSettings.CreateDefault();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryParse(bytes, out settings);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryParse(ReadOnlySpan<byte> utf8Json, out HubSettings settings)
    {
        settings = HubSettings.CreateDefault();
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json.Slice(3);
        }

        if (utf8Json.IsEmpty)
        {
            return false;
        }

        try
        {
            var result = HubSettings.CreateDefault();
            bool sawObject = false;
            var reader = new Utf8JsonReader(utf8Json, isFinalBlock: true, state: default);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    sawObject = true;
                    continue;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("schemaVersion"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int sv))
                    {
                        result.SchemaVersion = sv;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("mouseCursorVisible"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                    {
                        result.MouseCursorVisible = reader.GetBoolean();
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("mouseTestClickEnabled"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                    {
                        result.MouseTestClickEnabled = reader.GetBoolean();
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("soundEnabled"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                    {
                        result.SoundEnabled = reader.GetBoolean();
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("masterVolume"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float vol))
                    {
                        result.MasterVolume = vol;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("displayIndex"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int idx))
                    {
                        result.DisplayIndex = idx;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("borderlessFullscreen"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                    {
                        result.BorderlessFullscreen = reader.GetBoolean();
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("debugOverlayEnabled"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                    {
                        result.DebugOverlayEnabled = reader.GetBoolean();
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("showCrosshairs"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                    {
                        result.ShowCrosshairs = reader.GetBoolean();
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("catalogUrl"u8))
                {
                    reader.Read();
                    result.CatalogUrl = reader.TokenType == JsonTokenType.String
                        ? (reader.GetString() ?? HubVersion.DefaultCatalogUrl)
                        : HubVersion.DefaultCatalogUrl;
                }
                else if (reader.ValueTextEquals("feedbackEndpointUrl"u8))
                {
                    reader.Read();
                    result.FeedbackEndpointUrl = reader.TokenType == JsonTokenType.String
                        ? (reader.GetString() ?? string.Empty)
                        : string.Empty;
                }
                else if (reader.ValueTextEquals("feedbackAppId"u8))
                {
                    reader.Read();
                    result.FeedbackAppId = reader.TokenType == JsonTokenType.String
                        ? (reader.GetString() ?? string.Empty)
                        : string.Empty;
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            if (!sawObject)
            {
                return false;
            }

            result.Normalize();
            settings = result;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool SaveAtomic(string dataDir, HubSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        ArgumentNullException.ThrowIfNull(settings);

        settings.Normalize();
        string path = GetSettingsPath(dataDir);
        string tmpPath = path + ".tmp";
        string bakPath = path + ".bak";

        try
        {
            Directory.CreateDirectory(dataDir);

            var buffer = new ArrayBufferWriter<byte>(1024);
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                WriteTo(writer, settings);
            }

            using (var fs = new FileStream(
                tmpPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.WriteThrough))
            {
                fs.Write(buffer.WrittenSpan);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                File.Replace(tmpPath, path, bakPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmpPath, path, overwrite: true);
            }

            return true;
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
            }

            return false;
        }
    }

    public static void WriteTo(Utf8JsonWriter writer, HubSettings settings)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(settings);

        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion"u8, settings.SchemaVersion > 0 ? settings.SchemaVersion : HubSettings.CurrentSchemaVersion);
        writer.WriteBoolean("mouseCursorVisible"u8, settings.MouseCursorVisible);
        writer.WriteBoolean("mouseTestClickEnabled"u8, settings.MouseTestClickEnabled);
        writer.WriteBoolean("soundEnabled"u8, settings.SoundEnabled);
        writer.WriteNumber("masterVolume"u8, Math.Clamp(settings.MasterVolume, 0f, 1f));
        writer.WriteNumber("displayIndex"u8, settings.DisplayIndex);
        writer.WriteBoolean("borderlessFullscreen"u8, settings.BorderlessFullscreen);
        writer.WriteBoolean("debugOverlayEnabled"u8, settings.DebugOverlayEnabled);
        writer.WriteBoolean("showCrosshairs"u8, settings.ShowCrosshairs);
        writer.WriteString("catalogUrl"u8, settings.CatalogUrl ?? HubVersion.DefaultCatalogUrl);
        writer.WriteString("feedbackEndpointUrl"u8, string.IsNullOrWhiteSpace(settings.FeedbackEndpointUrl) ? HubVersion.DefaultFeedbackEndpointUrl : settings.FeedbackEndpointUrl);
        writer.WriteString("feedbackAppId"u8, settings.FeedbackAppId ?? string.Empty);
        writer.WriteEndObject();
    }
}
