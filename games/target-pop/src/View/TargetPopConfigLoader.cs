using System;
using System.IO;
using System.Text.Json;
using BringEngine.Core.Math;
using TargetPop.Simulation;

namespace TargetPop.View;

/// <summary>
/// Zero-reflection <see cref="Utf8JsonReader"/> loader for <c>assets/tuning.json</c>.
/// </summary>
public static class TargetPopConfigLoader
{
    public static TargetPopTuning LoadOrDefault(string gameRootDir)
    {
        if (string.IsNullOrWhiteSpace(gameRootDir))
        {
            return TargetPopTuning.Default();
        }

        string path = Path.Combine(gameRootDir, "assets", "tuning.json");
        if (!File.Exists(path))
        {
            return TargetPopTuning.Default();
        }

        try
        {
            ReadOnlySpan<byte> bytes = File.ReadAllBytes(path);
            return ParseOrDefault(bytes);
        }
        catch
        {
            return TargetPopTuning.Default();
        }
    }

    public static TargetPopTuning ParseOrDefault(ReadOnlySpan<byte> bytes)
    {
        TargetPopTuning t = TargetPopTuning.Default();
        if (bytes.IsEmpty)
        {
            return t;
        }

        try
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                bytes = bytes.Slice(3);
            }

            var r = new Utf8JsonReader(bytes, isFinalBlock: true, state: default);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject)
            {
                return t;
            }

            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (r.ValueTextEquals("round_duration_sec"u8)) { ReadFix(ref r, ref t.RoundDurationSec, 5f, 600f); }
                else if (r.ValueTextEquals("max_active_targets"u8)) { ReadInt(ref r, ref t.MaxActiveTargets, 1, TargetPopState.MaxTargetSlots); }
                else if (r.ValueTextEquals("initial_target_count"u8)) { ReadInt(ref r, ref t.InitialTargetCount, 1, TargetPopState.MaxTargetSlots); }
                else if (r.ValueTextEquals("spawn_interval_sec"u8)) { ReadFix(ref r, ref t.SpawnIntervalSec, 0.15f, 10f); }
                else if (r.ValueTextEquals("coral_radius_u"u8)) { ReadFix(ref r, ref t.CoralRadiusU, 0.02f, 0.15f); }
                else if (r.ValueTextEquals("cyan_radius_u"u8)) { ReadFix(ref r, ref t.CyanRadiusU, 0.02f, 0.15f); }
                else if (r.ValueTextEquals("gold_radius_u"u8)) { ReadFix(ref r, ref t.GoldRadiusU, 0.02f, 0.15f); }
                else if (r.ValueTextEquals("kindergarten_radius_scale"u8)) { ReadFix(ref r, ref t.KindergartenRadiusScale, 1.0f, 2.0f); }
                else if (r.ValueTextEquals("kindergarten_lifetime_scale"u8)) { ReadFix(ref r, ref t.KindergartenLifetimeScale, 1.0f, 2.5f); }
                else if (r.ValueTextEquals("coral_lifetime_sec"u8)) { ReadFix(ref r, ref t.CoralLifetimeSec, 1.5f, 30f); }
                else if (r.ValueTextEquals("cyan_lifetime_sec"u8)) { ReadFix(ref r, ref t.CyanLifetimeSec, 1.5f, 30f); }
                else if (r.ValueTextEquals("gold_lifetime_sec"u8)) { ReadFix(ref r, ref t.GoldLifetimeSec, 1.5f, 30f); }
                else if (r.ValueTextEquals("cyan_drift_speed_u"u8)) { ReadFix(ref r, ref t.CyanDriftSpeedU, 0.0f, 0.4f); }
                else if (r.ValueTextEquals("coral_points"u8)) { ReadInt(ref r, ref t.CoralPoints, 10, 10000); }
                else if (r.ValueTextEquals("cyan_points"u8)) { ReadInt(ref r, ref t.CyanPoints, 10, 10000); }
                else if (r.ValueTextEquals("gold_points"u8)) { ReadInt(ref r, ref t.GoldPoints, 10, 10000); }
                else if (r.ValueTextEquals("combo_timeout_sec"u8)) { ReadFix(ref r, ref t.ComboTimeoutSec, 0.5f, 20f); }
                else if (r.ValueTextEquals("gold_spawn_chance_pct"u8)) { ReadInt(ref r, ref t.GoldSpawnChancePct, 0, 80); }
                else if (r.ValueTextEquals("cyan_spawn_chance_pct"u8)) { ReadInt(ref r, ref t.CyanSpawnChancePct, 0, 80); }
                else if (r.ValueTextEquals("spawn_min_u"u8)) { ReadFix(ref r, ref t.SpawnMinU, 0.05f, 0.45f); }
                else if (r.ValueTextEquals("spawn_max_u"u8)) { ReadFix(ref r, ref t.SpawnMaxU, 0.55f, 0.95f); }
                else if (r.ValueTextEquals("spawn_min_v"u8)) { ReadFix(ref r, ref t.SpawnMinV, 0.12f, 0.50f); }
                else if (r.ValueTextEquals("spawn_max_v"u8)) { ReadFix(ref r, ref t.SpawnMaxV, 0.55f, 0.94f); }
                else if (r.ValueTextEquals("kindergarten_min_v"u8)) { ReadFix(ref r, ref t.KindergartenMinV, 0.25f, 0.65f); }
                else if (r.ValueTextEquals("kindergarten_max_v"u8)) { ReadFix(ref r, ref t.KindergartenMaxV, 0.70f, 0.95f); }
                else if (r.ValueTextEquals("min_target_spacing_u"u8)) { ReadFix(ref r, ref t.MinTargetSpacingU, 0.05f, 0.35f); }
                else
                {
                    if (r.Read())
                    {
                        r.Skip();
                    }
                }
            }
        }
        catch
        {
            return TargetPopTuning.Default();
        }

        return t;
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
