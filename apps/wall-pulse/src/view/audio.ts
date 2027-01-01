/**
 * Client/view-only WallPulse audio wrapper powered by Brought's `@pixi/sound` AudioService
 * (`disableAutoPause: true` so iframes & projector walls stay responsive).
 */
import { createBroughtAudioService, type BroughtAudioService } from 'brought/audio';

const PENTATONIC_PITCHES = [
  1.0, // C
  1.122, // D
  1.26, // E
  1.498, // G
  1.682, // A
  2.0, // C+1
] as const;

const HIT_SFX_VOLUME = 0.72;
const UI_SFX_VOLUME = 0.45;

export interface WallPulseAudio {
  preload(): Promise<void>;
  syncSettings(soundEnabled: boolean, masterVolume: number): void;
  playHitPop(u: number): void;
  playUiMove(): void;
  playUiConfirm(): void;
  playCalibrateDone(): void;
  dispose(): void;
}

function clamp(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) return min;
  if (value < min) return min;
  if (value > max) return max;
  return value;
}

export function createWallPulseAudio(): WallPulseAudio {
  const service: BroughtAudioService = createBroughtAudioService({
    disableAutoPause: true,
    unlockOnKeyDown: true,
    volumes: {
      master: 1.0,
      sfx: 1.0,
      ui: 1.0,
    },
  });

  let soundEnabled = true;
  let lastMasterVolume = 1.0;

  const preload = async (): Promise<void> => {
    const loads = [
      service.load('sfx_hit_pop', './assets/audio/sfx_hit_pop.wav', {
        channel: 'sfx',
        volume: HIT_SFX_VOLUME,
      }),
      service.load('sfx_ui_move', './assets/audio/sfx_ui_move.wav', {
        channel: 'ui',
        volume: UI_SFX_VOLUME,
      }),
      service.load('sfx_ui_confirm', './assets/audio/sfx_ui_confirm.wav', {
        channel: 'ui',
        volume: UI_SFX_VOLUME,
      }),
      service.load('sfx_calibrate_done', './assets/audio/sfx_calibrate_done.wav', {
        channel: 'ui',
        volume: UI_SFX_VOLUME,
      }),
    ];

    await Promise.allSettled(loads);
  };

  const syncSettings = (enabled: boolean, masterVolume: number): void => {
    const clampedVol = clamp(masterVolume, 0, 1);
    if (enabled !== soundEnabled) {
      soundEnabled = enabled;
      service.setMuted('master', !enabled);
    }
    if (Math.abs(clampedVol - lastMasterVolume) > 1e-4) {
      lastMasterVolume = clampedVol;
      service.setVolume('master', clampedVol);
    }
  };

  const playHitPop = (u: number): void => {
    if (!soundEnabled) return;
    const nu = clamp(u, 0, 1);
    const noteIdx = Math.min(
      PENTATONIC_PITCHES.length - 1,
      Math.floor(nu * PENTATONIC_PITCHES.length),
    );
    const speed = PENTATONIC_PITCHES[noteIdx];
    const pan = clamp((nu - 0.5) * 1.4, -0.85, 0.85);
    service.play('sfx_hit_pop', {
      channel: 'sfx',
      volume: HIT_SFX_VOLUME,
      speed,
      pan,
    });
  };

  const playUiMove = (): void => {
    if (!soundEnabled) return;
    service.play('sfx_ui_move', {
      channel: 'ui',
      volume: UI_SFX_VOLUME,
    });
  };

  const playUiConfirm = (): void => {
    if (!soundEnabled) return;
    service.play('sfx_ui_confirm', {
      channel: 'ui',
      volume: UI_SFX_VOLUME,
    });
  };

  const playCalibrateDone = (): void => {
    if (!soundEnabled) return;
    service.play('sfx_calibrate_done', {
      channel: 'ui',
      volume: UI_SFX_VOLUME,
    });
  };

  const dispose = (): void => {
    service.dispose();
  };

  return {
    preload,
    syncSettings,
    playHitPop,
    playUiMove,
    playUiConfirm,
    playCalibrateDone,
    dispose,
  };
}
