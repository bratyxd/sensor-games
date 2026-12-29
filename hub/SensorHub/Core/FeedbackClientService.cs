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

    public string? LogText { get; init; }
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
    public const int MaxLogTextLength = 512 * 1024;
    public const int SessionLogHeadBytes = 32 * 1024;
    public const int SessionLogTailBytes = 460 * 1024;
    public const int MaxPayloadUtf8Bytes = 768 * 1024;
    public const int MaxResponseBodyBytes = 64 * 1024;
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
                Timeout = TimeSpan.FromSeconds(30),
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
    /// Builds a crisp, strictly non-PII diagnostic snapshot combining Hub version, OS, UTC timestamp,
    /// LiDAR &amp; WallPulse calibration summary, and active game <c>WriteDiagnostics</c> (plus an optional
    /// log tail only when <paramref name="maxLogLines"/> &gt; 0). Full session logs should be attached via
    /// <see cref="ReadSessionLogSafe"/> into <see cref="FeedbackSubmissionRequest.LogText"/>.
    /// </summary>
    public static unsafe string BuildDiagnosticsBundle(
        string? activeGameId,
        string? activeGameVersion,
        string? gameDiagnostics,
        LidarConnStatus lidarStatus,
        string? lidarPort,
        in WallCalibration calibration,
        bool bgCaptured,
        string? logFilePath = null,
        LogState* activeLog = null,
        int maxLogLines = 0)
    {
        var sb = new StringBuilder(1024);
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

        if (maxLogLines > 0 && !string.IsNullOrWhiteSpace(logFilePath))
        {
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
        }

        string result = RedactUserHomePaths(sb.ToString());
        if (result.Length > DiagnosticsMaxLength)
        {
            result = result.Substring(0, DiagnosticsMaxLength);
        }

        return result;
    }

    /// <summary>
    /// Reads the current-session <c>engine.log</c> (up to <paramref name="maxChars"/>, default 512 KB)
    /// without ever locking the active logger, flushes <paramref name="activeLog"/> first when provided,
    /// redacts user home directory paths, and when the file exceeds <paramref name="maxChars"/> crops cleanly
    /// using Head (~32 KB startup/GPU/calibration) + truncation marker + Tail (~460 KB newest lines) aligned
    /// to newline and UTF-8 boundaries so large logs never cause submission to fail.
    /// </summary>
    public static unsafe string ReadSessionLogSafe(
        string? logFilePath,
        LogState* activeLog = null,
        int maxChars = MaxLogTextLength)
    {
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

        if (string.IsNullOrWhiteSpace(logFilePath) || maxChars <= 0 || !File.Exists(logFilePath))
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

            long fileLength = fs.Length;
            if (fileLength <= 0)
            {
                return string.Empty;
            }

            if (fileLength <= maxChars)
            {
                byte[] buffer = ReadBytesUpTo(fs, (int)fileLength, out int totalRead);
                if (totalRead <= 0)
                {
                    return string.Empty;
                }

                int startOffset = totalRead >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF ? 3 : 0;
                string decoded = Encoding.UTF8.GetString(buffer, startOffset, totalRead - startOffset);
                string redacted = RedactUserHomePaths(decoded);
                return redacted.Length <= maxChars ? redacted : CropHeadAndTailText(redacted, maxChars);
            }

            // File exceeds maxChars: preserve Head (~32 KB) + truncation marker + Tail (~460 KB),
            // aligned strictly to newline and UTF-8 codepoint boundaries.
            if (maxChars < 512)
            {
                fs.Seek(-maxChars, SeekOrigin.End);
                byte[] smallTailBuf = ReadBytesUpTo(fs, maxChars, out int smallRead);
                if (smallRead <= 0)
                {
                    return string.Empty;
                }

                int smallStart = AlignTailStartByteOffset(smallTailBuf, smallRead);
                string smallDecoded = RedactUserHomePaths(Encoding.UTF8.GetString(smallTailBuf, smallStart, smallRead - smallStart));
                return smallDecoded.Length <= maxChars ? smallDecoded : TrimTailToLineBoundary(smallDecoded, maxChars);
            }

            int headBudget = maxChars >= MaxLogTextLength
                ? SessionLogHeadBytes
                : Math.Max(128, maxChars / 16);
            int tailBudget = maxChars >= MaxLogTextLength
                ? Math.Min(SessionLogTailBytes, maxChars - headBudget - 128)
                : Math.Max(128, maxChars - headBudget - 128);

            // 1. Read head from start of file
            fs.Seek(0, SeekOrigin.Begin);
            byte[] headBuf = ReadBytesUpTo(fs, headBudget, out int headRead);
            int headStart = headRead >= 3 && headBuf[0] == 0xEF && headBuf[1] == 0xBB && headBuf[2] == 0xBF ? 3 : 0;
            int headEnd = AlignHeadEndByteOffset(headBuf, headStart, headRead, out long headConsumedBytes);
            string headText = headEnd > headStart
                ? RedactUserHomePaths(Encoding.UTF8.GetString(headBuf, headStart, headEnd - headStart))
                : string.Empty;

            // 2. Read tail from end of file (guaranteed non-overlapping since fileLength > maxChars > headBudget + tailBudget)
            long tailSeekOffset = Math.Max(headConsumedBytes, fileLength - tailBudget);
            int tailToRead = (int)Math.Min(tailBudget, fileLength - tailSeekOffset);
            fs.Seek(tailSeekOffset, SeekOrigin.Begin);
            byte[] tailBuf = ReadBytesUpTo(fs, tailToRead, out int tailRead);
            int tailStart = AlignTailStartByteOffset(tailBuf, tailRead);
            long tailFirstFileOffset = tailSeekOffset + tailStart;
            string tailText = tailRead > tailStart
                ? RedactUserHomePaths(Encoding.UTF8.GetString(tailBuf, tailStart, tailRead - tailStart))
                : string.Empty;

            long omittedBytes = Math.Max(0L, tailFirstFileOffset - headConsumedBytes);
            long omittedKb = Math.Max(1L, (long)Math.Round(omittedBytes / 1024.0, MidpointRounding.AwayFromZero));
            string marker = $"\n... [truncated ~{omittedKb} KB from middle of engine.log] ...\n";

            return CombineHeadAndTailBounded(headText, marker, tailText, maxChars);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static byte[] ReadBytesUpTo(FileStream fs, int maxBytes, out int totalRead)
    {
        byte[] buffer = new byte[maxBytes];
        totalRead = 0;
        while (totalRead < maxBytes)
        {
            int n = fs.Read(buffer, totalRead, maxBytes - totalRead);
            if (n <= 0)
            {
                break;
            }

            totalRead += n;
        }

        return buffer;
    }

    private static int AlignHeadEndByteOffset(byte[] buffer, int start, int length, out long consumedBytes)
    {
        if (length <= start)
        {
            consumedBytes = start;
            return start;
        }

        // 0x0A ('\n') never appears inside any multi-byte UTF-8 sequence.
        int lastNewline = Array.LastIndexOf(buffer, (byte)'\n', length - 1, length - start);
        if (lastNewline >= start)
        {
            consumedBytes = lastNewline + 1;
            int end = lastNewline;
            if (end > start && buffer[end - 1] == (byte)'\r')
            {
                end--;
            }

            return end;
        }

        int utf8End = TrimTrailingIncompleteUtf8(buffer, start, length);
        consumedBytes = utf8End;
        return utf8End;
    }

    private static int AlignTailStartByteOffset(byte[] buffer, int length)
    {
        if (length <= 0)
        {
            return 0;
        }

        // 0x0A ('\n') never appears inside any multi-byte UTF-8 sequence, so advancing past
        // the first newline guarantees both a clean line boundary and a valid UTF-8 boundary.
        int firstNewline = Array.IndexOf(buffer, (byte)'\n', 0, length);
        if (firstNewline >= 0 && firstNewline + 1 < length)
        {
            return firstNewline + 1;
        }

        int offset = 0;
        while (offset < length && (buffer[offset] & 0xC0) == 0x80)
        {
            offset++;
        }

        return offset;
    }

    private static int TrimTrailingIncompleteUtf8(byte[] buffer, int start, int end)
    {
        if (end <= start)
        {
            return end;
        }

        if ((buffer[end - 1] & 0x80) == 0)
        {
            return end;
        }

        int leadIdx = end - 1;
        int minIdx = Math.Max(start, end - 4);
        while (leadIdx > minIdx && (buffer[leadIdx] & 0xC0) == 0x80)
        {
            leadIdx--;
        }

        byte lead = buffer[leadIdx];
        int expectedLen;
        if ((lead & 0xE0) == 0xC0)
        {
            expectedLen = 2;
        }
        else if ((lead & 0xF0) == 0xE0)
        {
            expectedLen = 3;
        }
        else if ((lead & 0xF8) == 0xF0)
        {
            expectedLen = 4;
        }
        else
        {
            return leadIdx;
        }

        return (end - leadIdx) == expectedLen ? end : leadIdx;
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

            long fileLength = fs.Length;
            if (fileLength <= 0)
            {
                return string.Empty;
            }

            // Read at most the last 32 KB so huge logs never stall the UI
            const int MaxTailBytes = 32 * 1024;
            bool soughtPastStart = fileLength > MaxTailBytes;
            int bytesToRead = soughtPastStart ? MaxTailBytes : (int)fileLength;
            if (soughtPastStart)
            {
                fs.Seek(-MaxTailBytes, SeekOrigin.End);
            }

            byte[] buf = ReadBytesUpTo(fs, bytesToRead, out int totalRead);
            if (totalRead <= 0)
            {
                return string.Empty;
            }

            int startOffset;
            if (soughtPastStart)
            {
                // Discard partial leading line and align strictly to a valid UTF-8 boundary
                startOffset = AlignTailStartByteOffset(buf, totalRead);
            }
            else
            {
                startOffset = totalRead >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF ? 3 : 0;
            }

            if (startOffset >= totalRead)
            {
                return string.Empty;
            }

            string decoded = Encoding.UTF8.GetString(buf, startOffset, totalRead - startOffset);
            using var sr = new StringReader(decoded);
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

            return RedactUserHomePaths(string.Join('\n', ring));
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
        if (_disposed)
        {
            return new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = 0,
                UserMessage = "Feedback client was closed before submission completed. Please retry.",
            };
        }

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

            using HttpResponseMessage response = await _http
                .SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            int statusCode = (int)response.StatusCode;
            byte[] respBytes = await ReadResponseBytesBoundedAsync(response.Content, MaxResponseBodyBytes, ct).ConfigureAwait(false);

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
        catch (IOException ex)
        {
            return new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = 0,
                UserMessage = $"Network I/O error contacting feedback service: {ex.Message}",
            };
        }
        catch (ObjectDisposedException)
        {
            return new FeedbackSubmitResult
            {
                Ok = false,
                HttpStatusCode = 0,
                UserMessage = "Feedback client was closed before submission completed. Please retry.",
            };
        }
    }

    private static async Task<byte[]> ReadResponseBytesBoundedAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(Math.Min(maxBytes, 4096));
        byte[] buf = new byte[4096];
        int remaining = maxBytes;
        while (remaining > 0)
        {
            int toRead = Math.Min(buf.Length, remaining);
            int n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }

            ms.Write(buf, 0, n);
            remaining -= n;
        }

        return ms.ToArray();
    }

    public static byte[] SerializePayloadBounded(FeedbackSubmissionRequest request)
    {
        string title = Truncate(SanitizeSingleLine(request.Title), TitleMaxLength);
        string description = Truncate(SanitizeMultiLine(request.Description), DescriptionMaxLength);
        string? gameId = TrimOptional(request.GameId, MetaFieldMaxLength);
        string? gameVersion = TrimOptional(request.GameVersion, MetaFieldMaxLength);
        string? hubVersion = TrimOptional(request.HubVersion, MetaFieldMaxLength) ?? HubVersion.Current;
        string? diagnostics = !string.IsNullOrEmpty(request.Diagnostics)
            ? Truncate(SanitizeMultiLine(request.Diagnostics), DiagnosticsMaxLength)
            : null;
        if (string.IsNullOrEmpty(diagnostics))
        {
            diagnostics = null;
        }

        string? logText = !string.IsNullOrEmpty(request.LogText)
            ? CropHeadAndTailText(SanitizeMultiLine(request.LogText), MaxLogTextLength)
            : null;
        if (string.IsNullOrEmpty(logText))
        {
            logText = null;
        }

        byte[] encoded = WritePayloadJson(title, description, gameId, gameVersion, hubVersion, diagnostics, logText);
        if (encoded.Length <= MaxPayloadUtf8Bytes)
        {
            return encoded;
        }

        // Automatically shrink logText proportionally (e.g. under heavy JSON escaping) so the serialized
        // UTF-8 JSON body strictly obeys the 768 KB streaming cap and never fails with HTTP 413.
        while (encoded.Length > MaxPayloadUtf8Bytes && !string.IsNullOrEmpty(logText))
        {
            if (logText.Length <= 256)
            {
                logText = null;
            }
            else
            {
                int targetPayloadBytes = Math.Max(4096, MaxPayloadUtf8Bytes - 4096);
                double scale = Math.Clamp((double)targetPayloadBytes / encoded.Length, 0.1, 0.92);
                int nextLen = Math.Min(logText.Length - 256, (int)(logText.Length * scale));
                logText = nextLen >= 256 ? CropHeadAndTailText(logText, nextLen) : null;
                if (string.IsNullOrEmpty(logText))
                {
                    logText = null;
                }
            }

            encoded = WritePayloadJson(title, description, gameId, gameVersion, hubVersion, diagnostics, logText);
        }

        // Trim diagnostics proportionally only if total body still exceeds the 768 KB streaming cap
        if (encoded.Length > MaxPayloadUtf8Bytes && !string.IsNullOrEmpty(diagnostics))
        {
            int excess = encoded.Length - MaxPayloadUtf8Bytes + 256;
            int keepLen = Math.Max(0, diagnostics.Length - excess);
            diagnostics = keepLen > 0 ? diagnostics.Substring(0, keepLen) : null;
            encoded = WritePayloadJson(title, description, gameId, gameVersion, hubVersion, diagnostics, logText);
        }

        while (encoded.Length > MaxPayloadUtf8Bytes && !string.IsNullOrEmpty(diagnostics))
        {
            diagnostics = diagnostics.Length > 512 ? diagnostics.Substring(0, diagnostics.Length / 2) : null;
            encoded = WritePayloadJson(title, description, gameId, gameVersion, hubVersion, diagnostics, logText);
        }

        return encoded;
    }

    private static byte[] WritePayloadJson(
        string title,
        string description,
        string? gameId,
        string? gameVersion,
        string? hubVersion,
        string? diagnostics,
        string? logText)
    {
        int estimatedCapacity = 1024 + (diagnostics?.Length ?? 0) + (logText?.Length ?? 0);
        if (logText != null)
        {
            estimatedCapacity += Math.Min(logText.Length / 8, 64 * 1024);
        }

        var buffer = new ArrayBufferWriter<byte>(Math.Min(estimatedCapacity, MaxPayloadUtf8Bytes + 16384));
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

            if (!string.IsNullOrEmpty(logText))
            {
                w.WriteString("logText"u8, logText);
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
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        error = (reader.GetString() ?? string.Empty).Trim();
                    }
                    else
                    {
                        reader.Skip();
                        error = string.Empty;
                    }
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

    internal static string RedactUserHomePaths(string text)
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string escapedBackslashProfile = userProfile.Replace("\\", "\\\\");
            if (!string.Equals(escapedBackslashProfile, userProfile, StringComparison.Ordinal))
            {
                text = text.Replace(escapedBackslashProfile, "<USER_HOME>", StringComparison.OrdinalIgnoreCase);
            }

            text = text.Replace(userProfile, "<USER_HOME>", StringComparison.OrdinalIgnoreCase);

            string forwardSlashProfile = userProfile.Replace('\\', '/');
            if (!string.Equals(forwardSlashProfile, userProfile, StringComparison.Ordinal))
            {
                text = text.Replace(forwardSlashProfile, "<USER_HOME>", StringComparison.OrdinalIgnoreCase);
            }
        }

        return text;
    }

    private static string CropHeadAndTailText(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxChars)
        {
            return text;
        }

        if (maxChars < 512)
        {
            return TrimTailToLineBoundary(text, maxChars);
        }

        int headBudget = maxChars >= MaxLogTextLength
            ? SessionLogHeadBytes
            : Math.Max(128, maxChars / 16);
        int tailBudget = maxChars >= MaxLogTextLength
            ? Math.Min(SessionLogTailBytes, maxChars - headBudget - 128)
            : Math.Max(128, maxChars - headBudget - 128);

        string head = TrimHeadToLineBoundary(text, headBudget);
        string tail = TrimTailToLineBoundary(text, tailBudget);

        int omittedChars = Math.Max(1, text.Length - head.Length - tail.Length);
        int omittedKb = Math.Max(1, (int)Math.Round(omittedChars / 1024.0, MidpointRounding.AwayFromZero));
        string marker = $"\n... [truncated ~{omittedKb} KB from middle of engine.log] ...\n";

        return CombineHeadAndTailBounded(head, marker, tail, maxChars);
    }

    private static string CombineHeadAndTailBounded(string head, string marker, string tail, int maxChars)
    {
        if (string.IsNullOrEmpty(head))
        {
            return tail.Length <= maxChars ? tail : TrimTailToLineBoundary(tail, maxChars);
        }

        if (string.IsNullOrEmpty(tail))
        {
            return head.Length <= maxChars ? head : TrimHeadToLineBoundary(head, maxChars);
        }

        if (head.Length + marker.Length + tail.Length <= maxChars)
        {
            return string.Concat(head, marker, tail);
        }

        int remainingAfterMarker = maxChars - marker.Length;
        if (remainingAfterMarker <= 0)
        {
            return TrimTailToLineBoundary(tail, maxChars);
        }

        int maxHead = Math.Max(0, Math.Min(head.Length, remainingAfterMarker / 8));
        if (head.Length > maxHead)
        {
            head = TrimHeadToLineBoundary(head, maxHead);
        }

        int maxTail = Math.Max(0, remainingAfterMarker - head.Length);
        if (tail.Length > maxTail)
        {
            tail = TrimTailToLineBoundary(tail, maxTail);
        }

        string combined = string.IsNullOrEmpty(head)
            ? tail
            : (string.IsNullOrEmpty(tail) ? head : string.Concat(head, marker, tail));

        return combined.Length <= maxChars ? combined : combined.Substring(combined.Length - maxChars);
    }

    private static string TrimHeadToLineBoundary(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxChars)
        {
            return text;
        }

        int nl = text.LastIndexOf('\n', maxChars - 1);
        if (nl > 0)
        {
            int end = nl;
            if (end > 0 && text[end - 1] == '\r')
            {
                end--;
            }

            return text.Substring(0, end);
        }

        int cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text.Substring(0, cut);
    }

    private static string TrimTailToLineBoundary(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxChars)
        {
            return text;
        }

        int start = text.Length - maxChars;
        int nl = text.IndexOf('\n', start);
        if (nl >= 0 && nl + 1 < text.Length)
        {
            return text.Substring(nl + 1);
        }

        if (char.IsLowSurrogate(text[start]) && start + 1 < text.Length)
        {
            start++;
        }

        return text.Substring(start);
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
