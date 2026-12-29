using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Gpu;
using BringEngine.Simulation.Input;
using SensorGame.Sdk.Contracts;
using SensorGame.Sdk.Wall;

namespace SensorGame.Sdk.Debug;

/// <summary>
/// Unified playtest command kinds for deterministic <c>playtest/round.json</c> scripts.
/// Supports sensor-wall <c>wall_hit</c>, <c>wait_ticks</c>, <c>key_press</c>, <c>assert_metric</c>
/// alongside Bring Engine keyboard, mouse, gamepad, and screenshot commands.
/// </summary>
public enum PlaytestCmdKind : byte
{
    None = 0,
    WaitTicks = 1,
    WallHit = 2,
    KeyPress = 3,
    KeyDown = 4,
    KeyUp = 5,
    MouseMove = 6,
    MouseDown = 7,
    MouseUp = 8,
    GamepadDown = 9,
    GamepadUp = 10,
    GamepadAxis = 11,
    Screenshot = 12,
    AssertMetric = 13,
    PrintMetric = 14,
}

public enum PlaytestOp : byte
{
    Eq = 0,
    Ne = 1,
    Gt = 2,
    Ge = 3,
    Lt = 4,
    Le = 5,
}

[StructLayout(LayoutKind.Sequential)]
public struct PlaytestStep
{
    public PlaytestCmdKind Kind;
    public KeyCode Key;
    public GamepadButton PadButton;
    public GamepadAxis PadAxis;
    public PlaytestOp Op;
    public WallHitSource HitSource;
    public int Ticks;
    public int Button;
    public int Slot;
    public float U;
    public float V;
    public float X;
    public float Y;
    public double Value;
    public FixedString64 Field;
    public FixedString256 Path;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct PlaytestScriptData
{
    public ulong Seed;
    public byte HasSeed;
    public FixedString64 GameId;
    public PlaytestStep* Steps;
    public int StepCount;
    public int Capacity;
}

/// <summary>
/// Zero-reflection <see cref="Utf8JsonReader"/> parser and assertion evaluator for <c>playtest/round.json</c>.
/// Enables deterministic headless and windowed bug reproduction of any sensor game without physical LiDAR hardware.
/// </summary>
public static unsafe class PlaytestScriptSystem
{
    public const int MaxSteps = 512;

    public static bool LoadFromFile(
        string path,
        ref LinearArena arena,
        out PlaytestScriptData script,
        out string error,
        int maxSteps = MaxSteps)
    {
        script = default;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"Playtest script not found: {path}";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return Parse(bytes, ref arena, out script, out error, maxSteps);
        }
        catch (Exception ex)
        {
            error = $"Failed to read playtest script '{path}': {ex.Message}";
            return false;
        }
    }

    public static bool Parse(
        ReadOnlySpan<byte> utf8Json,
        ref LinearArena arena,
        out PlaytestScriptData script,
        out string error,
        int maxSteps = MaxSteps)
    {
        int cap = maxSteps > 0 ? maxSteps : MaxSteps;
        PlaytestStep* steps = arena.Alloc<PlaytestStep>(cap, 64);
        script = new PlaytestScriptData
        {
            Steps = steps,
            StepCount = 0,
            Capacity = cap,
        };

        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json.Slice(3);
        }

        if (utf8Json.IsEmpty)
        {
            error = "Playtest script JSON is empty.";
            return false;
        }

        try
        {
            var r = new Utf8JsonReader(utf8Json, isFinalBlock: true, state: default);
            int count = 0;

            while (r.Read())
            {
                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (r.ValueTextEquals("seed"u8))
                {
                    r.Read();
                    if (r.TokenType == JsonTokenType.Number && r.TryGetUInt64(out ulong s))
                    {
                        script.Seed = s;
                        script.HasSeed = 1;
                    }
                    else
                    {
                        r.Skip();
                    }
                }
                else if (r.ValueTextEquals("gameId"u8) || r.ValueTextEquals("game_id"u8))
                {
                    r.Read();
                    string? gid = r.GetString();
                    if (!string.IsNullOrWhiteSpace(gid))
                    {
                        script.GameId = FixedString64.From(gid.Trim());
                    }
                }
                else if (r.ValueTextEquals("steps"u8) || r.ValueTextEquals("commands"u8))
                {
                    r.Read();
                    if (r.TokenType != JsonTokenType.StartArray)
                    {
                        r.Skip();
                        continue;
                    }

                    while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                    {
                        if (r.TokenType != JsonTokenType.StartObject)
                        {
                            r.Skip();
                            continue;
                        }

                        if (count >= cap)
                        {
                            error = $"Playtest script exceeds maximum step count ({cap}).";
                            return false;
                        }

                        PlaytestStep step = default;
                        step.Ticks = 1;
                        step.HitSource = WallHitSource.Synthetic;
                        bool ticksSpecified = false;

                        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                        {
                            if (r.TokenType != JsonTokenType.PropertyName)
                            {
                                continue;
                            }

                            if (r.ValueTextEquals("cmd"u8) || r.ValueTextEquals("type"u8))
                            {
                                r.Read();
                                step.Kind = ParseCmd(r.GetString());
                            }
                            else if (r.ValueTextEquals("ticks"u8) || r.ValueTextEquals("frames"u8))
                            {
                                r.Read();
                                step.Ticks = r.GetInt32();
                                ticksSpecified = true;
                            }
                            else if (r.ValueTextEquals("u"u8))
                            {
                                r.Read();
                                step.U = DetMath.Clamp01(r.GetSingle());
                            }
                            else if (r.ValueTextEquals("v"u8))
                            {
                                r.Read();
                                step.V = DetMath.Clamp01(r.GetSingle());
                            }
                            else if (r.ValueTextEquals("source"u8))
                            {
                                r.Read();
                                step.HitSource = ParseHitSource(r.GetString());
                            }
                            else if (r.ValueTextEquals("key"u8))
                            {
                                r.Read();
                                step.Key = ParseKey(r.GetString());
                            }
                            else if (r.ValueTextEquals("pad_button"u8) || r.ValueTextEquals("padButton"u8))
                            {
                                r.Read();
                                step.PadButton = ParsePadButton(r.GetString());
                            }
                            else if (r.ValueTextEquals("axis"u8))
                            {
                                r.Read();
                                step.PadAxis = ParsePadAxis(r.GetString());
                            }
                            else if (r.ValueTextEquals("slot"u8))
                            {
                                r.Read();
                                step.Slot = r.GetInt32();
                            }
                            else if (r.ValueTextEquals("button"u8))
                            {
                                r.Read();
                                step.Button = r.GetInt32();
                            }
                            else if (r.ValueTextEquals("x"u8))
                            {
                                r.Read();
                                step.X = r.GetSingle();
                            }
                            else if (r.ValueTextEquals("y"u8))
                            {
                                r.Read();
                                step.Y = r.GetSingle();
                            }
                            else if (r.ValueTextEquals("path"u8))
                            {
                                r.Read();
                                step.Path = FixedString256.From(r.GetString() ?? string.Empty);
                            }
                            else if (r.ValueTextEquals("field"u8) || r.ValueTextEquals("metric"u8))
                            {
                                r.Read();
                                step.Field = FixedString64.From(r.GetString() ?? string.Empty);
                            }
                            else if (r.ValueTextEquals("op"u8))
                            {
                                r.Read();
                                step.Op = ParseOp(r.GetString());
                            }
                            else if (r.ValueTextEquals("value"u8))
                            {
                                r.Read();
                                step.Value = r.GetDouble();
                            }
                            else
                            {
                                r.Read();
                                r.Skip();
                            }
                        }

                        if (step.Kind == PlaytestCmdKind.KeyPress && (!ticksSpecified || step.Ticks < 1))
                        {
                            step.Ticks = 2;
                        }
                        else if (step.Kind == PlaytestCmdKind.WaitTicks && step.Ticks < 1)
                        {
                            step.Ticks = 1;
                        }

                        steps[count++] = step;
                    }
                }
                else
                {
                    r.Read();
                    r.Skip();
                }
            }

            script.StepCount = count;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Malformed playtest script JSON: {ex.Message}";
            return false;
        }
    }

    public static void ApplyHeldToFrameInput(ref InputState frameInput, in InputState held)
    {
        frameInput.BeginFrame();
        for (int w = 0; w < 8; w++)
        {
            frameInput.KeysDown[w] = held.KeysDown[w];
        }

        frameInput.MouseButtonsDown = held.MouseButtonsDown;
        frameInput.MouseX = held.MouseX;
        frameInput.MouseY = held.MouseY;
        frameInput.CopyGamepadsFrom(in held);
    }

    /// <summary>
    /// Creates a <see cref="WallHitInput"/> from a <see cref="PlaytestCmdKind.WallHit"/> step.
    /// </summary>
    public static WallHitInput ToWallHit(in PlaytestStep step, ulong tickOrTimestamp) => new WallHitInput
    {
        U = DetMath.Clamp01(step.U),
        V = DetMath.Clamp01(step.V),
        Source = step.HitSource,
        TickOrTimestamp = tickOrTimestamp,
    };

    public static bool EvaluateAssertion(
        in PlaytestStep step,
        ISensorGamePlugin plugin,
        in RenderStats stats,
        bool headless,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(plugin);

        string fieldStr = step.Field.ToString();
        if (fieldStr.StartsWith("engine:", StringComparison.Ordinal))
        {
            if (headless)
            {
                message = $"[skip headless] assert {fieldStr}";
                return true;
            }

            if (!TryGetEngineMetric(in stats, fieldStr.AsSpan(7), out double actual))
            {
                message = $"[FAIL] unknown engine metric '{fieldStr}'";
                return false;
            }

            bool ok = Compare(actual, step.Op, step.Value);
            message = FormatAssertionResult(ok, fieldStr, actual, step.Op, step.Value);
            return ok;
        }

        ReadOnlySpan<char> simField = fieldStr.StartsWith("sim:", StringComparison.Ordinal)
            ? fieldStr.AsSpan(4)
            : fieldStr.AsSpan();

        if (!plugin.TryGetMetric(simField, out double simVal))
        {
            message = $"[FAIL] unknown sim metric '{fieldStr}'";
            return false;
        }

        bool simOk = Compare(simVal, step.Op, step.Value);
        message = FormatAssertionResult(simOk, fieldStr, simVal, step.Op, step.Value);
        return simOk;
    }

    public static string FormatMetric(
        in FixedString64 field,
        ISensorGamePlugin plugin,
        in RenderStats stats,
        bool headless)
    {
        ArgumentNullException.ThrowIfNull(plugin);

        string fieldStr = field.ToString();
        if (fieldStr.StartsWith("engine:", StringComparison.Ordinal))
        {
            if (headless)
            {
                return $"[print] {fieldStr} = <headless>";
            }

            return TryGetEngineMetric(in stats, fieldStr.AsSpan(7), out double v)
                ? string.Create(CultureInfo.InvariantCulture, $"[print] {fieldStr} = {v:G6}")
                : $"[print] {fieldStr} = <unknown>";
        }

        ReadOnlySpan<char> simField = fieldStr.StartsWith("sim:", StringComparison.Ordinal)
            ? fieldStr.AsSpan(4)
            : fieldStr.AsSpan();

        return plugin.TryGetMetric(simField, out double sv)
            ? string.Create(CultureInfo.InvariantCulture, $"[print] {fieldStr} = {sv:G6}")
            : $"[print] {fieldStr} = <unknown>";
    }

    public static bool TryGetEngineMetric(in RenderStats stats, ReadOnlySpan<char> name, out double value)
    {
        if (name.SequenceEqual("draw_calls")) { value = stats.DrawCalls; return true; }
        if (name.SequenceEqual("set_passes")) { value = stats.SetPassCalls; return true; }
        if (name.SequenceEqual("render_passes")) { value = stats.RenderPasses; return true; }
        if (name.SequenceEqual("copy_passes")) { value = stats.CopyPasses; return true; }
        if (name.SequenceEqual("triangles")) { value = stats.Triangles; return true; }
        if (name.SequenceEqual("live_bytes")) { value = NativeMemoryTracker.LiveBytes; return true; }
        value = 0.0;
        return false;
    }

    public static bool Compare(double a, PlaytestOp op, double b) => op switch
    {
        PlaytestOp.Eq => Math.Abs(a - b) <= 1e-4,
        PlaytestOp.Ne => Math.Abs(a - b) > 1e-4,
        PlaytestOp.Gt => a > b,
        PlaytestOp.Ge => a >= b - 1e-4,
        PlaytestOp.Lt => a < b,
        PlaytestOp.Le => a <= b + 1e-4,
        _ => false,
    };

    public static string OpText(PlaytestOp op) => op switch
    {
        PlaytestOp.Eq => "==",
        PlaytestOp.Ne => "!=",
        PlaytestOp.Gt => ">",
        PlaytestOp.Ge => ">=",
        PlaytestOp.Lt => "<",
        PlaytestOp.Le => "<=",
        _ => "?",
    };

    private static string FormatAssertionResult(bool ok, string field, double actual, PlaytestOp op, double expected)
    {
        string opStr = OpText(op);
        return ok
            ? string.Create(CultureInfo.InvariantCulture, $"[PASS] {field} = {actual:G6} ({opStr} {expected:G6})")
            : string.Create(CultureInfo.InvariantCulture, $"[FAIL] {field}: actual {actual:G6}, expected {opStr} {expected:G6}");
    }

    private static PlaytestCmdKind ParseCmd(string? s) => s switch
    {
        "wait_ticks" or "step" => PlaytestCmdKind.WaitTicks,
        "wall_hit" => PlaytestCmdKind.WallHit,
        "key_press" or "key_tap" => PlaytestCmdKind.KeyPress,
        "key_down" => PlaytestCmdKind.KeyDown,
        "key_up" => PlaytestCmdKind.KeyUp,
        "mouse_move" => PlaytestCmdKind.MouseMove,
        "mouse_down" => PlaytestCmdKind.MouseDown,
        "mouse_up" => PlaytestCmdKind.MouseUp,
        "gamepad_down" => PlaytestCmdKind.GamepadDown,
        "gamepad_up" => PlaytestCmdKind.GamepadUp,
        "gamepad_axis" => PlaytestCmdKind.GamepadAxis,
        "screenshot" => PlaytestCmdKind.Screenshot,
        "assert_metric" or "expect" => PlaytestCmdKind.AssertMetric,
        "print" or "print_metric" => PlaytestCmdKind.PrintMetric,
        _ => PlaytestCmdKind.None,
    };

    private static WallHitSource ParseHitSource(string? s) => s switch
    {
        "mouse" or "Mouse" => WallHitSource.Mouse,
        "lidar" or "Lidar" => WallHitSource.Lidar,
        _ => WallHitSource.Synthetic,
    };

    private static PlaytestOp ParseOp(string? s) => s switch
    {
        "==" or "eq" => PlaytestOp.Eq,
        "!=" or "ne" => PlaytestOp.Ne,
        ">" or "gt" => PlaytestOp.Gt,
        ">=" or "ge" => PlaytestOp.Ge,
        "<" or "lt" => PlaytestOp.Lt,
        "<=" or "le" => PlaytestOp.Le,
        _ => PlaytestOp.Eq,
    };

    private static GamepadButton ParsePadButton(string? s) => s switch
    {
        "South" or "A" or "Cross" => GamepadButton.South,
        "East" or "B" or "Circle" => GamepadButton.East,
        "West" or "X" or "Square" => GamepadButton.West,
        "North" or "Y" or "Triangle" => GamepadButton.North,
        "Back" or "Select" => GamepadButton.Back,
        "Guide" => GamepadButton.Guide,
        "Start" or "Menu" => GamepadButton.Start,
        "LeftStick" or "L3" => GamepadButton.LeftStick,
        "RightStick" or "R3" => GamepadButton.RightStick,
        "LeftShoulder" or "LB" or "L1" => GamepadButton.LeftShoulder,
        "RightShoulder" or "RB" or "R1" => GamepadButton.RightShoulder,
        "DPadUp" => GamepadButton.DPadUp,
        "DPadDown" => GamepadButton.DPadDown,
        "DPadLeft" => GamepadButton.DPadLeft,
        "DPadRight" => GamepadButton.DPadRight,
        "RightPaddle1" or "R4" => GamepadButton.RightPaddle1,
        "LeftPaddle1" or "L4" => GamepadButton.LeftPaddle1,
        "RightPaddle2" or "R5" => GamepadButton.RightPaddle2,
        "LeftPaddle2" or "L5" => GamepadButton.LeftPaddle2,
        "Touchpad" => GamepadButton.Touchpad,
        _ => GamepadButton.South,
    };

    private static GamepadAxis ParsePadAxis(string? s) => s switch
    {
        "LeftX" => GamepadAxis.LeftX,
        "LeftY" => GamepadAxis.LeftY,
        "RightX" => GamepadAxis.RightX,
        "RightY" => GamepadAxis.RightY,
        "LeftTrigger" or "LT" => GamepadAxis.LeftTrigger,
        "RightTrigger" or "RT" => GamepadAxis.RightTrigger,
        _ => GamepadAxis.LeftX,
    };

    private static KeyCode ParseKey(string? s) => s switch
    {
        "A" => KeyCode.A, "B" => KeyCode.B, "C" => KeyCode.C, "D" => KeyCode.D,
        "E" => KeyCode.E, "F" => KeyCode.F, "G" => KeyCode.G, "H" => KeyCode.H,
        "I" => KeyCode.I, "J" => KeyCode.J, "K" => KeyCode.K, "L" => KeyCode.L,
        "M" => KeyCode.M, "N" => KeyCode.N, "O" => KeyCode.O, "P" => KeyCode.P,
        "Q" => KeyCode.Q, "R" => KeyCode.R, "S" => KeyCode.S, "T" => KeyCode.T,
        "U" => KeyCode.U, "V" => KeyCode.V, "W" => KeyCode.W, "X" => KeyCode.X,
        "Y" => KeyCode.Y, "Z" => KeyCode.Z,
        "Num0" or "0" => KeyCode.Num0,
        "Num1" or "1" => KeyCode.Num1, "Num2" or "2" => KeyCode.Num2,
        "Num3" or "3" => KeyCode.Num3, "Num4" or "4" => KeyCode.Num4,
        "Num5" or "5" => KeyCode.Num5, "Num6" or "6" => KeyCode.Num6,
        "Num7" or "7" => KeyCode.Num7, "Num8" or "8" => KeyCode.Num8,
        "Num9" or "9" => KeyCode.Num9,
        "Return" or "Enter" => KeyCode.Return,
        "Escape" or "Esc" => KeyCode.Escape,
        "Backspace" => KeyCode.Backspace,
        "Tab" => KeyCode.Tab,
        "Space" => KeyCode.Space,
        "Up" => KeyCode.Up, "Down" => KeyCode.Down,
        "Left" => KeyCode.Left, "Right" => KeyCode.Right,
        "LeftShift" or "Shift" => KeyCode.LeftShift,
        "LeftCtrl" or "Ctrl" => KeyCode.LeftCtrl,
        "F1" => KeyCode.F1, "F2" => KeyCode.F2, "F3" => KeyCode.F3, "F4" => KeyCode.F4,
        "F5" => KeyCode.F5, "F6" => KeyCode.F6, "F7" => KeyCode.F7, "F8" => KeyCode.F8,
        "F9" => KeyCode.F9, "F10" => KeyCode.F10, "F11" => KeyCode.F11, "F12" => KeyCode.F12,
        _ => KeyCode.Unknown,
    };
}
