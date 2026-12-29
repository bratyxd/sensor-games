using System;

namespace SensorHub.Core;

public static class HubVersion
{
    public const string Current = "0.1.0";
    public const string AppName = "SensorHub";
    public const string DefaultCatalogUrl = "https://bratyxd.github.io/sensor-games/manifest.json";
    public const string FeedbackEndpointEnvVar = "SENSOR_HUB_FEEDBACK_URL";
    public const string FeedbackAppIdEnvVar = "SENSOR_HUB_FEEDBACK_APP_ID";
    public const string DefaultFeedbackEndpointUrl = "https://sensor-games-feedback.bratyxd.workers.dev/v1/feedback";

    public static bool IsVersionAtLeast(string actualVersion, string minimumVersion)
    {
        if (string.IsNullOrWhiteSpace(minimumVersion))
        {
            return true;
        }

        if (!TryParseSemVer(actualVersion, out int aMaj, out int aMin, out int aPat) ||
            !TryParseSemVer(minimumVersion, out int mMaj, out int mMin, out int mPat))
        {
            return true;
        }

        if (aMaj != mMaj)
        {
            return aMaj > mMaj;
        }

        if (aMin != mMin)
        {
            return aMin > mMin;
        }

        return aPat >= mPat;
    }

    public static bool TryParseSemVer(string? text, out int major, out int minor, out int patch)
    {
        major = 0;
        minor = 0;
        patch = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V'))
        {
            span = span.Slice(1);
        }

        int dash = span.IndexOf('-');
        if (dash >= 0)
        {
            span = span.Slice(0, dash);
        }

        int plus = span.IndexOf('+');
        if (plus >= 0)
        {
            span = span.Slice(0, plus);
        }

        int d1 = span.IndexOf('.');
        if (d1 <= 0)
        {
            return int.TryParse(span, out major);
        }

        if (!int.TryParse(span.Slice(0, d1), out major))
        {
            return false;
        }

        ReadOnlySpan<char> rest = span.Slice(d1 + 1);
        int d2 = rest.IndexOf('.');
        if (d2 < 0)
        {
            return int.TryParse(rest, out minor);
        }

        return int.TryParse(rest.Slice(0, d2), out minor) &&
               int.TryParse(rest.Slice(d2 + 1), out patch);
    }
}
