using System;
using System.IO;
using System.Text.Json;
using BringEngine.Core.Math;
using GameTemplate.Simulation;

namespace GameTemplate.View;

/// <summary>
/// Zero-reflection <see cref="Utf8JsonReader"/> loader for <c>assets/tuning.json</c>.
/// </summary>
public static class TemplateConfigLoader
{
    public static TemplateTuning LoadOrDefault(string gameRootDir)
    {
        if (string.IsNullOrWhiteSpace(gameRootDir))
        {
            return TemplateTuning.Default();
        }

        string path = Path.Combine(gameRootDir, "assets", "tuning.json");
        if (!File.Exists(path))
        {
            return TemplateTuning.Default();
        }

        try
        {
            ReadOnlySpan<byte> bytes = File.ReadAllBytes(path);
            return ParseOrDefault(bytes);
        }
        catch
        {
            return TemplateTuning.Default();
        }
    }

    public static TemplateTuning ParseOrDefault(ReadOnlySpan<byte> bytes)
    {
        TemplateTuning tuning = TemplateTuning.Default();
        if (bytes.IsEmpty)
        {
            return tuning;
        }

        try
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                bytes = bytes.Slice(3);
            }

            var reader = new Utf8JsonReader(bytes, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return tuning;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("round_duration_sec"u8)) { ReadFix(ref reader, ref tuning.RoundDurationSec, 5f, 600f); }
                else if (reader.ValueTextEquals("target_radius_u"u8)) { ReadFix(ref reader, ref tuning.TargetRadiusU, 0.01f, 0.30f); }
                else if (reader.ValueTextEquals("kindergarten_radius_scale"u8)) { ReadFix(ref reader, ref tuning.KindergartenRadiusScale, 1.0f, 2.0f); }
                else if (reader.ValueTextEquals("spawn_min_u"u8)) { ReadFix(ref reader, ref tuning.SpawnMinU, 0.05f, 0.45f); }
                else if (reader.ValueTextEquals("spawn_max_u"u8)) { ReadFix(ref reader, ref tuning.SpawnMaxU, 0.55f, 0.95f); }
                else if (reader.ValueTextEquals("spawn_min_v"u8)) { ReadFix(ref reader, ref tuning.SpawnMinV, 0.10f, 0.50f); }
                else if (reader.ValueTextEquals("spawn_max_v"u8)) { ReadFix(ref reader, ref tuning.SpawnMaxV, 0.55f, 0.94f); }
                else if (reader.ValueTextEquals("kindergarten_min_v"u8)) { ReadFix(ref reader, ref tuning.KindergartenMinV, 0.25f, 0.65f); }
                else if (reader.ValueTextEquals("kindergarten_max_v"u8)) { ReadFix(ref reader, ref tuning.KindergartenMaxV, 0.70f, 0.95f); }
                else if (reader.ValueTextEquals("hit_points"u8)) { ReadInt(ref reader, ref tuning.HitPoints, 1, 10000); }
                else if (reader.ValueTextEquals("ripple_lifetime_sec"u8)) { ReadFloat(ref reader, ref tuning.RippleLifetimeSec, 0.05f, 5.0f); }
                else
                {
                    if (reader.Read())
                    {
                        reader.Skip();
                    }
                }
            }
        }
        catch
        {
            return TemplateTuning.Default();
        }

        return tuning;
    }

    private static void ReadFix(ref Utf8JsonReader r, ref Fix32 dst, float min, float max)
    {
        if (!r.Read())
        {
            return;
        }

        if (r.TokenType == JsonTokenType.Number && r.TryGetDouble(out double v) && double.IsFinite(v))
        {
            dst = Fix32.FromFloat((float)Math.Clamp(v, min, max));
        }
        else
        {
            r.Skip();
        }
    }

    private static void ReadFloat(ref Utf8JsonReader r, ref float dst, float min, float max)
    {
        if (!r.Read())
        {
            return;
        }

        if (r.TokenType == JsonTokenType.Number && r.TryGetDouble(out double v) && double.IsFinite(v))
        {
            dst = (float)Math.Clamp(v, min, max);
        }
        else
        {
            r.Skip();
        }
    }

    private static void ReadInt(ref Utf8JsonReader r, ref int dst, int min, int max)
    {
        if (!r.Read())
        {
            return;
        }

        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int v))
        {
            dst = Math.Clamp(v, min, max);
        }
        else
        {
            r.Skip();
        }
    }
}
