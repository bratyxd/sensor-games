using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BringEngine.Core.Logging;
using SensorGame.Sdk.Wall;

namespace SensorHub.Core;

public sealed class FeedbackSubmissionRequest
{
    public string Title { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string? GameId { get; init; }

    public string? GameVersion { get; init; }

    public string HubVersion { get; init; } = Core.HubVersion.Current;

    public string? Diagnostics { get; init; }
}

public sealed class FeedbackSubmitResult
{
    public bool Ok { get; init; }

    public long FeedbackId { get; init; }

    public int HttpStatusCode { get; init; }

    public int RetryAfterSeconds { get; init; }

    public string UserMessage { get; init; } = string.Empty;

    public string[] ValidationDetails { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Async HTTP client for the SensorHub Feedback Worker (<c>POST &lt;endpoint&gt;/v1/feedback</c>).
/// Uses zero-reflection JSON serialization/parsing and never stores or transmits any personal recipient address.
/// </summary>
public sealed class FeedbackClientService : IDisposable
{
    public const int TitleMinLength = 3;
    public const int TitleMaxLength = 120;
    public const int DescriptionMinLength = 10;
    public const int DescriptionMaxLength = 4000;
    public const int MetaFieldMaxLength = 64;
    public const int DiagnosticsMaxLength = 16000;
    public const int MaxPayloadUtf8Bytes = 32 * 1024;
    public const int DefaultLogTailLines = 40;

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    public FeedbackClientService(HttpClient? httpClient = null)
    {
        if (httpClient != null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _http = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(15),
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"SensorHub/{HubVersion.Current}");
            _ownsHttpClient = true;
        }
    }

    public static string BuildFeedbackPostUrl(string endpointBaseUrl)
    {
        string trimmed = endpointBaseUrl.Trim().TrimEnd('/');
        while (trimmed.EndsWith("/v1/feedback/v1/feedback", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(0, trimmed.Length - "/v1/feedback".Length);
        }

        if (trimmed.EndsWith("/v1/feedback", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return trimmed + "/v1/feedback";
    }

    public static bool ValidateClientInput(FeedbackSubmissionRequest request, out string error)
    {
        if (request == null)
        {
            error = "Feedback request is empty.";
            return false;
        }

        string title = SanitizeSingleLine(request.Title);
        if (title.Length < TitleMinLength || title.Length > TitleMaxLength)
        {
            error = $"Problem title must be between {TitleMinLength} and {TitleMaxLength} characters.";
            return false;
        }

        string desc = SanitizeMultiLine(request.Description);
        if (desc.Length < DescriptionMinLength || desc.Length > DescriptionMaxLength)
        {
            error = $"Problem description must be between {DescriptionMinLength} and {DescriptionMaxLength} characters.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Builds a strictly non-PII diagnostic snapshot combining Hub version, active game <c>WriteDiagnostics</c>,
    /// LiDAR &amp; calibration summary, and the last ~40 lines of <c>engine.log</c>.
    /// </summary>
    public static unsafe string BuildDiagnosticsBundle(
        string? activeGameId,
        string? activeGameVersion,
        string? gameDiagnostics,
        LidarConnStatus lidarStatus,
        string? lidarPort,
        in WallCalibration calibration,
        bool bgCaptured,
        string? logFilePath,
        LogState* activeLog = null,
        int maxLogLines = DefaultLogTailLines)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine($"hub_version={HubVersion.Current}");
        sb.AppendLine($"os={RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine($"utc={DateTime.UtcNow:O}");
        sb.AppendLine($"lidar_status={lidarStatus}");
        sb.AppendLine($"lidar_port={(string.IsNullOrWhiteSpace(lidarPort) ? "NONE" : lidarPort.Trim())}");
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"wall_calibration={(int)calibration.WallWidthMm}x{(int)calibration.WallHeightMm}mm mount={(calibration.MountSide == 0 ? "Top" : "Bottom")} bg={(bgCaptured ? "READY" : "DEFAULT")}"));

        if (!string.IsNullOrWhiteSpace(activeGameId))
        {
            sb.AppendLine($"active_game={activeGameId} v{activeGameVersion ?? "?"}");
        }
        else
        {
            sb.AppendLine("active_game=hub_launcher");
        }

        if (!string.IsNullOrWhiteSpace(gameDiagnostics))
        {
            sb.AppendLine("--- game_diagnostics ---");
            sb.AppendLine(gameDiagnostics.Trim());
        }

        if (activeLog != null)
        {
            try
            {
                LogSystem.Flush(activeLog);
            }
            catch
            {
            }
        }

        string logTail = ReadLogTailSafe(logFilePath, maxLogLines);
        if (!string.IsNullOrEmpty(logTail))
        {
            sb.AppendLine("--- engine_log_tail ---");
            sb.AppendLine(logTail);
        }

        string result = RedactUserHomePaths(sb.ToString());
        if (result.Length > DiagnosticsMaxLength)
        {
            result = result.Substring(0, DiagnosticsMaxLength);
        }

        return result;
    }

    public static string ReadLogTailSafe(string? logFilePath, int maxLines = DefaultLogTailLines)
    {
        if (string.IsNullOrWhiteSpace(logFilePath) || !File.Exists(logFilePath) || maxLines <= 0)
        {
            return string.Empty;
        }

        try
        {
            using var fs = new FileStream(
                logFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            // Read at most the last 32 KB so huge logs never stall the UI
            const long MaxTailBytes = 32 * 1024;
            if (fs.Length > MaxTailBytes)
            {
                fs.Seek(-MaxTailBytes, SeekOrigin.End);
            }

            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var ring = new Queue<string>(maxLines + 1);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (ring.Count >= maxLines)
                {
                    ring.Dequeue();
                }

                ring.Enqueue(line);
            }

            return string.Join('\n', ring);
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task<FeedbackSubmitResult> SubmitAsync(
        string endpointBaseUrl,
        FeedbackSubmissionRequest request,
        string? appId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(endpointBaseUrl))
        {
            return new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = 0,
                UserMessage = "Feedback endpoint URL is not configured. Set --feedback-url or SENSOR_HUB_FEEDBACK_URL.",
            };
        }

        if (!ValidateClientInput(request, out string clientErr))
        {
            return new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = 400,
                UserMessage = clientErr,
                ValidationDetails = new[] { clientErr },
            };
        }

        string postUrl = BuildFeedbackPostUrl(endpointBaseUrl);
        if (!Uri.TryCreate(postUrl, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = 0,
                UserMessage = "Feedback endpoint URL must be a valid http:// or https:// address.",
            };
        }

        byte[] payloadUtf8 = SerializePayloadBounded(request);

        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, uri);
            httpReq.Content = new ByteArrayContent(payloadUtf8);
            httpReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
            {
                CharSet = "utf-8",
            };

            if (!string.IsNullOrWhiteSpace(appId))
            {
                httpReq.Headers.TryAddWithoutValidation("X-App-Id", appId.Trim());
            }

            using HttpResponseMessage response = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
            int statusCode = (int)response.StatusCode;
            byte[] respBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

            ParseResponseBody(respBytes, out bool okFlag, out long feedbackId, out string serverErr, out string[] details);

            if ((statusCode == (int)HttpStatusCode.Created || response.IsSuccessStatusCode) && okFlag && feedbackId > 0)
            {
                return new FeedbackSubmitResult
                {
                    Ok = true,
                    FeedbackId = feedbackId,
                    HttpStatusCode = statusCode,
                    UserMessage = $"Feedback #{feedbackId} sent!",
                };
            }

            if (statusCode == (int)HttpStatusCode.TooManyRequests)
            {
                int retryAfter = ParseRetryAfterSeconds(response);
                string waitText = retryAfter > 0
                    ? $"Too many feedback submissions. Please wait {retryAfter}s and try again."
                    : "Too many feedback submissions. Please wait a few minutes and try again.";
                return new FeedbackSubmitResult
                {
                    Ok = false,
                    HttpStatusCode = statusCode,
                    RetryAfterSeconds = retryAfter,
                    UserMessage = waitText,
                };
            }

            if (statusCode == (int)HttpStatusCode.BadRequest)
            {
                string detailMsg = details.Length > 0
                    ? string.Join(" ", details)
                    : (!string.IsNullOrWhiteSpace(serverErr) ? serverErr : "Please check the title and description and try again.");
                return new FeedbackSubmitResult
                {
                    Ok = false,
                    HttpStatusCode = statusCode,
                    UserMessage = detailMsg,
                    ValidationDetails = details,
                };
            }

            if (statusCode == (int)HttpStatusCode.Forbidden)
            {
                return new FeedbackSubmitResult
                {
                    Ok = false,
                    HttpStatusCode = statusCode,
                    UserMessage = "Feedback service rejected the app identifier (403). Please check configuration.",
                };
            }

            if (statusCode == (int)HttpStatusCode.BadGateway || statusCode == (int)HttpStatusCode.ServiceUnavailable)
            {
                return new FeedbackSubmitResult
                {
                    Ok = false,
                    HttpStatusCode = statusCode,
                    UserMessage = "Feedback delivery service is temporarily unavailable. Please retry in a moment.",
                };
            }

            return new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = statusCode,
                UserMessage = !string.IsNullOrWhiteSpace(serverErr)
                    ? $"Unable to send feedback (HTTP {statusCode}): {serverErr}"
                    : $"Unable to send feedback (HTTP {statusCode}). Please try again later.",
                ValidationDetails = details,
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = 0,
                UserMessage = "Request timed out while contacting the feedback service. Please retry.",
            };
        }
        catch (OperationCanceledException)
        {
            return new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = 0,
                UserMessage = "Feedback submission cancelled.",
            };
        }
        catch (HttpRequestException ex)
        {
            return new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = 0,
                UserMessage = $"Network error contacting feedback service: {ex.Message}",
            };
        }
    }

    public static byte[] SerializePayloadBounded(FeedbackSubmissionRequest request)
    {
        string title = Truncate(SanitizeSingleLine(request.Title), TitleMaxLength);
        string description = Truncate(SanitizeMultiLine(request.Description), DescriptionMaxLength);
        string? gameId = TrimOptional(request.GameId, MetaFieldMaxLength);
        string? gameVersion = TrimOptional(request.GameVersion, MetaFieldMaxLength);
        string? hubVersion = TrimOptional(request.HubVersion, MetaFieldMaxLength) ?? HubVersion.Current;
        string? diagnostics = request.Diagnostics != null
            ? Truncate(SanitizeMultiLine(request.Diagnostics), DiagnosticsMaxLength)
            : null;

        byte[] encoded = WritePayloadJson(title, description, gameId, gameVersion, hubVersion, diagnostics);
        if (encoded.Length <= MaxPayloadUtf8Bytes)
        {
            return encoded;
        }

        // Trim diagnostics proportionally so total body strictly obeys the 32 KB streaming cap
        if (!string.IsNullOrEmpty(diagnostics))
        {
            int excess = encoded.Length - MaxPayloadUtf8Bytes + 256;
            int keepLen = Math.Max(0, diagnostics.Length - excess);
            diagnostics = keepLen > 0 ? diagnostics.Substring(0, keepLen) : null;
            encoded = WritePayloadJson(title, description, gameId, gameVersion, hubVersion, diagnostics);
        }

        while (encoded.Length > MaxPayloadUtf8Bytes && !string.IsNullOrEmpty(diagnostics))
        {
            diagnostics = diagnostics.Length > 512 ? diagnostics.Substring(0, diagnostics.Length / 2) : null;
            encoded = WritePayloadJson(title, description, gameId, gameVersion, hubVersion, diagnostics);
        }

        return encoded;
    }

    private static byte[] WritePayloadJson(
        string title,
        string description,
        string? gameId,
        string? gameVersion,
        string? hubVersion,
        string? diagnostics)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("title"u8, title);
            w.WriteString("description"u8, description);
            if (!string.IsNullOrEmpty(gameId))
            {
                w.WriteString("gameId"u8, gameId);
            }

            if (!string.IsNullOrEmpty(gameVersion))
            {
                w.WriteString("gameVersion"u8, gameVersion);
            }

            if (!string.IsNullOrEmpty(hubVersion))
            {
                w.WriteString("hubVersion"u8, hubVersion);
            }

            if (!string.IsNullOrEmpty(diagnostics))
            {
                w.WriteString("diagnostics"u8, diagnostics);
            }

            w.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void ParseResponseBody(
        ReadOnlySpan<byte> utf8,
        out bool ok,
        out long feedbackId,
        out string error,
        out string[] details)
    {
        ok = false;
        feedbackId = 0;
        error = string.Empty;
        details = Array.Empty<string>();

        if (utf8.IsEmpty)
        {
            return;
        }

        try
        {
            List<string>? detailList = null;
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("ok"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                    {
                        ok = reader.GetBoolean();
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("feedbackId"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long id))
                    {
                        feedbackId = id;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("error"u8))
                {
                    reader.Read();
                    error = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
                }
                else if (reader.ValueTextEquals("details"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        detailList ??= new List<string>(4);
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType == JsonTokenType.String)
                            {
                                string? d = reader.GetString();
                                if (!string.IsNullOrWhiteSpace(d))
                                {
                                    detailList.Add(d.Trim());
                                }
                            }
                            else
                            {
                                reader.Skip();
                            }
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            if (detailList != null)
            {
                details = detailList.ToArray();
            }
        }
        catch
        {
        }
    }

    private static int ParseRetryAfterSeconds(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta)
        {
            return Math.Max(1, (int)Math.Ceiling(delta.TotalSeconds));
        }

        if (response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values))
        {
            foreach (string raw in values)
            {
                if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int secs) && secs > 0)
                {
                    return secs;
                }
            }
        }

        return 0;
    }

    private static string RedactUserHomePaths(string text)
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            text = text.Replace(userProfile, "<USER_HOME>", StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    private static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        bool prevSpace = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\r' || c == '\n' || c == '\t')
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }

                continue;
            }

            if (c < 0x20 || c == 0x7F)
            {
                continue;
            }

            if (c == ' ')
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }

                continue;
            }

            sb.Append(c);
            prevSpace = false;
        }

        return sb.ToString().Trim();
    }

    private static string SanitizeMultiLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\r')
            {
                if (i + 1 < value.Length && value[i + 1] == '\n')
                {
                    i++;
                }

                sb.Append('\n');
                continue;
            }

            if (c == '\n' || c == '\t' || (c >= 0x20 && c != 0x7F))
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Trim();
    }

    private static string? TrimOptional(string? value, int maxLen)
    {
        string sanitized = SanitizeSingleLine(value);
        if (sanitized.Length == 0)
        {
            return null;
        }

        return Truncate(sanitized, maxLen);
    }

    private static string Truncate(string s, int maxLen)
        => s.Length <= maxLen ? s : s.Substring(0, maxLen);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}
