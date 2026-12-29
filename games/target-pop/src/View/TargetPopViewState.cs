using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Rendering;
using TargetPop.Simulation;

namespace TargetPop.View;

[StructLayout(LayoutKind.Sequential)]
public struct TargetVisualSlot
{
    public EntityId Entity;
    public SpriteHandle Sprite;
    public byte LastKind;
}

[StructLayout(LayoutKind.Sequential)]
public struct SplashRingVisual
{
    public EntityId Entity;
    public SpriteHandle Sprite;
    public float U;
    public float V;
    public float AgeSec;
    public float LifetimeSec;
    public float MaxDiamPx;
    public ColorF BaseColor;
    public byte IsHit;
    public byte Active;
}

[StructLayout(LayoutKind.Sequential)]
public struct FlashVisual
{
    public EntityId Entity;
    public SpriteHandle Sprite;
    public float U;
    public float V;
    public float AgeSec;
    public float LifetimeSec;
    public float MaxDiamPx;
    public ColorF BaseColor;
    public byte Active;
}

[StructLayout(LayoutKind.Sequential)]
public struct SparkVisual
{
    public EntityId Entity;
    public SpriteHandle Sprite;
    public float X;
    public float Y;
    public float Vx;
    public float Vy;
    public float SizePx;
    public float AgeSec;
    public float LifetimeSec;
    public ColorF BaseColor;
    public byte Active;
}

[StructLayout(LayoutKind.Sequential)]
public struct ScorePopupVisual
{
    public EntityId Entity;
    public TextHandle Text;
    public float StartX;
    public float StartY;
    public float AgeSec;
    public float LifetimeSec;
    public ColorF BaseColor;
    public byte Active;
}

/// <summary>
/// Unmanaged presentation-only view state for Target Pop!
/// Tracks every game-owned render handle, audio clip, and custom shader for zero-leak <c>Shutdown</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct TargetPopViewState
{
    public const int MaxRings = 24;
    public const int MaxFlashes = 16;
    public const int MaxSparks = 64;
    public const int MaxPopups = 12;

    [InlineArray(TargetPopState.MaxTargetSlots)]
    public struct TargetVisualArray
    {
        private TargetVisualSlot _element0;
    }

    [InlineArray(MaxRings)]
    public struct RingArray
    {
        private SplashRingVisual _element0;
    }

    [InlineArray(MaxFlashes)]
    public struct FlashArray
    {
        private FlashVisual _element0;
    }

    [InlineArray(MaxSparks)]
    public struct SparkArray
    {
        private SparkVisual _element0;
    }

    [InlineArray(MaxPopups)]
    public struct PopupArray
    {
        private ScorePopupVisual _element0;
    }

    public TargetPopState* Sim;
    public ColorF ClearColor;
    public SceneLighting Lighting;
    public PostFxSettings PostFx;

    public float ViewportWidth;
    public float ViewportHeight;
    public float VisualClock;
    public float BorderFlashTimer;
    public DetRng VisualRng;

    public CameraHandle GameCamera;
    public FontHandle MainFont;

    // Cached packed sprite regions from main.bpack (resolved once in OnMainLoad)
    public SpriteRegionData RegCoral;
    public SpriteRegionData RegCyan;
    public SpriteRegionData RegGold;
    public SpriteRegionData RegSplash;
    public SpriteRegionData RegMissRipple;
    public byte HasCoralReg;
    public byte HasCyanReg;
    public byte HasGoldReg;
    public byte HasSplashReg;
    public byte HasMissReg;

    // Arena backdrop & perimeter frame
    public EntityId BackdropEntity;
    public SpriteHandle BackdropSprite;
    public EntityId FrameEntity;
    public SpriteHandle FrameSprite;

    // Pooled targets, rings, flashes, sparks, and floating score popups
    public TargetVisualArray TargetVisuals;
    public RingArray Rings;
    public FlashArray Flashes;
    public SparkArray Sparks;
    public PopupArray Popups;
    public int RingCursor;
    public int FlashCursor;
    public int SparkCursor;
    public int PopupCursor;

    // Live Playing HUD (top-center pill, keeping Hub overlay & ProfilerOverlay corners clear)
    public EntityId HudBarEntity;
    public SpriteHandle HudBarSprite;
    public EntityId HudStarEntity;
    public SpriteHandle HudStarSprite;
    public EntityId ScoreTextEntity;
    public TextHandle ScoreText;
    public EntityId TimerTextEntity;
    public TextHandle TimerText;
    public EntityId ComboTextEntity;
    public TextHandle ComboText;

    // Title screen UI (wall-hittable PLAY & KIDS MODE buttons)
    public EntityId TitleCardEntity;
    public SpriteHandle TitleCardSprite;
    public EntityId TitleHeaderEntity;
    public TextHandle TitleHeaderText;
    public EntityId TitleSubEntity;
    public TextHandle TitleSubText;
    public EntityId PlayBtnEntity;
    public SpriteHandle PlayBtnSprite;
    public EntityId PlayBtnLabelEntity;
    public TextHandle PlayBtnLabelText;
    public EntityId KidsBtnEntity;
    public SpriteHandle KidsBtnSprite;
    public EntityId KidsBtnLabelEntity;
    public TextHandle KidsBtnLabelText;

    // RoundOver summary & wall-hittable PLAY AGAIN button
    public EntityId OverCardEntity;
    public SpriteHandle OverCardSprite;
    public EntityId OverTitleEntity;
    public TextHandle OverTitleText;
    public EntityId OverStatsEntity;
    public TextHandle OverStatsText;
    public EntityId ReplayBtnEntity;
    public SpriteHandle ReplayBtnSprite;
    public EntityId ReplayBtnLabelEntity;
    public TextHandle ReplayBtnLabelText;

    // Game-owned WAV AudioClipHandles (MUST all be explicitly unloaded in Shutdown!)
    public AudioClipHandle SfxHitPop;
    public AudioClipHandle SfxComboChime;
    public AudioClipHandle SfxGoldBurst;
    public AudioClipHandle SfxMissThud;
    public AudioClipHandle SfxRoundStart;
    public AudioClipHandle SfxCountdownTick;
    public AudioClipHandle SfxRoundEnd;

    // Optional game-owned custom shader slot (released in Shutdown if valid)
    public ShaderHandle CustomShader;

    // Cached HUD values so we only rewrite SDF text when numbers actually change (0 GC!)
    public ulong LastConsumedEventSeq;
    public long LastScoreShown;
    public int LastSecondsShown;
    public int LastComboShown;
    public int LastMultShown;
    public byte LastKidsShown;
    public byte LastModeShown;
}
