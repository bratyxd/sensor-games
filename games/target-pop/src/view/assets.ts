import { Assets, type Texture } from 'brought/render';
import { DEFAULT_TUNING, parseTargetPopTuning, type TargetPopTuning } from '../sim/index.ts';

export interface TargetPopTextures {
  readonly bgGrid: Texture;
  readonly targetCoral: Texture;
  readonly targetCyan: Texture;
  readonly targetGold: Texture;
  readonly splashRing: Texture;
  readonly missRipple: Texture;
  readonly impactFlash: Texture;
  readonly sparkDot: Texture;
  readonly panelHud: Texture;
  readonly buttonPlay: Texture;
  readonly wallFrame: Texture;
  readonly iconStar: Texture;
}

const IMAGE_URLS = {
  bgGrid: './assets/images/bg_grid.png',
  targetCoral: './assets/images/target_coral.png',
  targetCyan: './assets/images/target_cyan.png',
  targetGold: './assets/images/target_gold.png',
  splashRing: './assets/images/splash_ring.png',
  missRipple: './assets/images/miss_ripple.png',
  impactFlash: './assets/images/impact_flash.png',
  sparkDot: './assets/images/spark_dot.png',
  panelHud: './assets/images/panel_hud.png',
  buttonPlay: './assets/images/button_play.png',
  wallFrame: './assets/images/wall_frame.png',
  iconStar: './assets/images/icon_star.png',
} as const;

export async function loadTargetPopTextures(): Promise<TargetPopTextures> {
  const entries = Object.entries(IMAGE_URLS) as Array<[keyof TargetPopTextures, string]>;
  const loaded = await Promise.all(
    entries.map(async ([key, url]) => {
      const texture = await Assets.load<Texture>(url);
      return [key, texture] as const;
    }),
  );

  const map = Object.fromEntries(loaded) as Record<keyof TargetPopTextures, Texture>;
  // Ensure the grid backdrop tiles seamlessly across all display aspect ratios.
  map.bgGrid.source.addressMode = 'repeat';
  return map as TargetPopTextures;
}

export async function loadTargetPopTuning(): Promise<TargetPopTuning> {
  try {
    const response = await fetch('./assets/tuning.json');
    if (!response.ok) {
      return DEFAULT_TUNING;
    }
    const parsed: unknown = await response.json();
    return parseTargetPopTuning(parsed);
  } catch {
    return DEFAULT_TUNING;
  }
}
