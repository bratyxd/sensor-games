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
        TemplateTuning tuning = TemplateTuning.Default();
        if (string.IsNullOrWhiteSpace(gameRootDir))
        {
            return tuning;
        }

        string path = Path.Combine(gameRootDir, "assets", "tuning.json");
        if (!File.Exists(path))
        {
            return tuning;
        }

        try
        {
            ReadOnlySpan<byte> bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                bytes = bytes.Slice(3);
            }

            var reader = new Utf8JsonReader(bytes, isFinalBlock: true, state: default);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("round_duration_sec"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float v) && v > 5f)
                    {
                        tuning.RoundDurationSec = Fix32.FromFloat(v);
                    }
                }
                else if (reader.ValueTextEquals("target_radius_u"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float v) && v > 0.01f && v < 0.30f)
                    {
                        tuning.TargetRadiusU = Fix32.FromFloat(v);
                    }
                }
                else if (reader.ValueTextEquals("kindergarten_radius_scale"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float v) && v >= 1.0f && v <= 2.0f)
                    {
                        tuning.KindergartenRadiusScale = Fix32.FromFloat(v);
                    }
                }
                else if (reader.ValueTextEquals("spawn_min_u"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float v))
                    {
                        tuning.SpawnMinU = Fix32.FromFloat(DetMath.Clamp(v, 0.05f, 0.45f));
                    }
                }
                else if (reader.ValueTextEquals("spawn_max_u"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float v))
                    {
                        tuning.SpawnMaxU = Fix32.FromFloat(DetMath.Clamp(v, 0.55f, 0.95f));
                    }
                }
                else if (reader.ValueTextEquals("spawn_min_v"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float v))
                    {
                        tuning.SpawnMinV = Fix32.FromFloat(DetMath.Clamp(v, 0.10f, 0.50f));
                    }
                }
                else if (reader.ValueTextEquals("spawn_max_v"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float v))
                    {
                        tuning.SpawnMaxV = Fix32.FromFloat(DetMath.Clamp(v, 0.55f, 0.94f));
                    }
                }
                else if (reader.ValueTextEquals("kindergarten_min_v"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float v))
                    {
                        tuning.KindergartenMinV = Fix32.FromFloat(DetMath.Clamp(v, 0.25f, 0.65f));
                    }
                }
                else if (reader.ValueTextEquals("kindergarten_max_v"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float v))
                    {
                        tuning.KindergartenMaxV = Fix32.FromFloat(DetMath.Clamp(v, 0.70f, 0.95f));
                    }
                }
                else if (reader.ValueTextEquals("hit_points"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int v) && v > 0)
                    {
                        tuning.HitPoints = v;
                    }
                }
                else if (reader.ValueTextEquals("ripple_lifetime_sec"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float v) && v > 0.05f)
                    {
                        tuning.RippleLifetimeSec = v;
                    }
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }
        }
        catch
        {
            return TemplateTuning.Default();
        }

        return tuning;
    }
}
