import {
  createBroughtAudioService,
  type BroughtAudioService,
} from 'brought/audio';
import { clampNumber, type TargetPopSimEventPayload } from '../sim/index.ts';

export interface TargetPopAudioHandle {
  readonly service: BroughtAudioService;
  preload(): Promise<void>;
  setSoundEnabled(enabled: boolean): void;
  setMasterVolume(volume: number): void;
  playEvent(event: TargetPopSimEventPayload): void;
  dispose(): void;
}

const AUDIO_CLIPS = [
  { alias: 'hit_pop', url: './assets/audio/hit_pop.wav', channel: 'sfx' },
  { alias: 'combo_chime', url: './assets/audio/combo_chime.wav', channel: 'sfx' },
  { alias: 'gold_burst', url: './assets/audio/gold_burst.wav', channel: 'sfx' },
  { alias: 'miss_thud', url: './assets/audio/miss_thud.wav', channel: 'sfx' },
  { alias: 'round_start', url: './assets/audio/round_start.wav', channel: 'ui' },
  { alias: 'countdown_tick', url: './assets/audio/countdown_tick.wav', channel: 'ui' },
  { alias: 'round_end', url: './assets/audio/round_end.wav', channel: 'ui' },
] as const;

export function createTargetPopAudio(): TargetPopAudioHandle {
  const service = createBroughtAudioService({
    disableAutoPause: true,
    volumes: { master: 1.0, sfx: 1.0, ui: 1.0 },
    muted: { master: false },
  });

  let soundEnabled = true;
  let disposed = false;
  let missPitchFlip = 0;

  const preload = async (): Promise<void> => {
    await Promise.allSettled(
      AUDIO_CLIPS.map((clip) =>
        service.load(clip.alias, clip.url, { channel: clip.channel }),
      ),
    );
  };

  const setSoundEnabled = (enabled: boolean): void => {
    soundEnabled = Boolean(enabled);
    if (!disposed) {
      service.setMuted('master', !soundEnabled);
    }
  };

  const setMasterVolume = (volume: number): void => {
    if (!disposed) {
      service.setVolume('master', clampNumber(volume, 0, 1));
    }
  };

  const playEvent = (event: TargetPopSimEventPayload): void => {
    if (disposed || !soundEnabled) {
      return;
    }

    switch (event.kind) {
      case 'targetHit': {
        const pan = clampNumber(event.u * 2 - 1, -0.7, 0.7);
        const isGold = event.targetKind === 'gold';
        const comboPitch = clampNumber(0.96 + event.combo * 0.035, 0.96, 1.55);
        service.play(isGold ? 'gold_burst' : 'hit_pop', {
          channel: 'sfx',
          volume: 0.9,
          speed: isGold ? 1.0 : comboPitch,
          pan,
        });
        break;
      }
      case 'comboMilestone': {
        service.play('combo_chime', {
          channel: 'sfx',
          volume: 0.8,
          speed: clampNumber(1.0 + (event.multiplier - 2) * 0.08, 0.9, 1.5),
          pan: 0,
        });
        break;
      }
      case 'wallMiss': {
        const pan = clampNumber(event.u * 2 - 1, -0.7, 0.7);
        missPitchFlip = (missPitchFlip + 1) % 5;
        const speed = 0.95 + missPitchFlip * 0.025;
        service.play('miss_thud', {
          channel: 'sfx',
          volume: 0.55,
          speed,
          pan,
        });
        break;
      }
      case 'roundStarted': {
        service.play('round_start', {
          channel: 'ui',
          volume: 0.85,
        });
        break;
      }
      case 'countdownTick': {
        service.play('countdown_tick', {
          channel: 'ui',
          volume: 0.72,
          speed: event.countdownSec <= 2 ? 1.18 : 1.0,
        });
        break;
      }
      case 'roundEnded': {
        service.play('round_end', {
          channel: 'ui',
          volume: 0.9,
        });
        break;
      }
      case 'kidsModeToggled': {
        service.play('combo_chime', {
          channel: 'ui',
          volume: 0.65,
          speed: event.enabled ? 1.15 : 0.9,
        });
        break;
      }
      case 'targetSpawned':
      case 'targetExpired':
        break;
    }
  };

  const dispose = (): void => {
    if (disposed) {
      return;
    }
    disposed = true;
    service.dispose();
  };

  return {
    service,
    preload,
    setSoundEnabled,
    setMasterVolume,
    playEvent,
    dispose,
  };
}
