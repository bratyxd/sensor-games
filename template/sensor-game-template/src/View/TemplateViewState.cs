using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Rendering;
using GameTemplate.Simulation;

namespace GameTemplate.View;

[StructLayout(LayoutKind.Sequential)]
public struct TemplateRippleVisual
{
    public EntityId Entity;
    public SpriteHandle Sprite;
    public float U;
    public float V;
    public float AgeSec;
    public float LifetimeSec;
    public byte IsHit;
    public byte Active;
}

/// <summary>
/// Unmanaged presentation-only view state allocated in the game's <c>Persistent</c> arena.
/// Tracks every game-owned render handle, audio clip, and custom shader so <c>Shutdown</c> leaks 0 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct TemplateViewState
{
    public const int MaxRipples = 16;

    [InlineArray(MaxRipples)]
    public struct RippleArray
    {
        private TemplateRippleVisual _element0;
    }

    public TemplateSimState* Sim;
    public ColorF ClearColor;
    public SceneLighting Lighting;
    public PostFxSettings PostFx;

    public float ViewportWidth;
    public float ViewportHeight;
    public float PulseClock;

    public CameraHandle GameCamera;
    public FontHandle MainFont;

    public EntityId BackdropEntity;
    public SpriteHandle BackdropSprite;
    public EntityId FrameEntity;
    public SpriteHandle FrameSprite;

    public EntityId TargetEntity;
    public SpriteHandle TargetSprite;

    public EntityId HudPanelEntity;
    public SpriteHandle HudPanelSprite;
    public EntityId ScoreTextEntity;
    public TextHandle ScoreText;
    public EntityId TimerTextEntity;
    public TextHandle TimerText;

    public EntityId ReplayPanelEntity;
    public SpriteHandle ReplayPanelSprite;
    public EntityId ReplayTitleEntity;
    public TextHandle ReplayTitleText;
    public EntityId ReplayBtnEntity;
    public SpriteHandle ReplayBtnSprite;
    public EntityId ReplayBtnLabelEntity;
    public TextHandle ReplayBtnLabelText;

    public RippleArray Ripples;
    public int NextRippleCursor;

    // Game-owned audio clips (MUST be explicitly unloaded in Shutdown!)
    public AudioClipHandle SfxHit;
    public AudioClipHandle SfxMiss;

    // Optional game-owned custom shader slot (demonstrates clean Shutdown pattern)
    public ShaderHandle CustomShader;

    public ulong LastConsumedEventSeq;
    public long LastDisplayedScore;
    public int LastDisplayedSeconds;
}
