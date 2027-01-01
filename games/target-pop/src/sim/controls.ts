import type { InputCapture } from 'brought';
import { Keyboard } from '@typeonce/ritmo-browser';
import {
  WallInput,
  type ScriptedWallInput,
  type WallPoint,
  type WallPointSource,
  type WallSnapshot,
  type WallTimeline,
} from 'brought/wall';

export {
  WallInput,
  type ScriptedWallInput,
  type WallPoint,
  type WallPointSource,
  type WallSnapshot,
  type WallTimeline,
};

export const targetPopKeyBindings = {
  start: [' ', 'Enter'],
} as const;

export type TargetPopKeyBindings = typeof targetPopKeyBindings;
export type TargetPopKeyboardDevice = Keyboard.Actions<TargetPopKeyBindings>;
export type TargetPopKeyboardTimeline = Parameters<
  typeof Keyboard.scripted<TargetPopKeyBindings>
>[1];

export function createIdleKeyboardSnapshot() {
  return Keyboard.idle(targetPopKeyBindings);
}

export function createScriptedKeyboard(
  timeline: TargetPopKeyboardTimeline = [],
): TargetPopKeyboardDevice {
  return Keyboard.scripted(targetPopKeyBindings, timeline);
}

export interface HostFlagsSnapshot {
  readonly overlayOpen: boolean;
  readonly kidsMode: boolean;
}

export interface HostFlagsTimelineEntry {
  readonly frame: number;
  readonly overlayOpen?: boolean;
  readonly kidsMode?: boolean;
}

export type HostFlagsTimeline = readonly HostFlagsTimelineEntry[];

export function createIdleHostFlagsSnapshot(): HostFlagsSnapshot {
  return {
    overlayOpen: false,
    kidsMode: false,
  };
}

export function createScriptedHostFlags(
  timeline: HostFlagsTimeline = [],
  initial: HostFlagsSnapshot = createIdleHostFlagsSnapshot(),
): InputCapture.Source<HostFlagsSnapshot> {
  let frame = 0;
  let current: HostFlagsSnapshot = {
    overlayOpen: initial.overlayOpen,
    kidsMode: initial.kidsMode,
  };

  return {
    snapshot(): HostFlagsSnapshot {
      for (let i = 0; i < timeline.length; i++) {
        const entry = timeline[i]!;
        if (entry.frame === frame) {
          current = {
            overlayOpen: entry.overlayOpen ?? current.overlayOpen,
            kidsMode: entry.kidsMode ?? current.kidsMode,
          };
        }
      }
      frame += 1;
      return current;
    },
  };
}

export interface MutableHostFlagsHandle extends InputCapture.Source<HostFlagsSnapshot> {
  setOverlayOpen(open: boolean): void;
  setKidsMode(enabled: boolean): void;
  get(): HostFlagsSnapshot;
}

export function createMutableHostFlags(
  initial: HostFlagsSnapshot = createIdleHostFlagsSnapshot(),
): MutableHostFlagsHandle {
  let current: HostFlagsSnapshot = {
    overlayOpen: initial.overlayOpen,
    kidsMode: initial.kidsMode,
  };

  return {
    snapshot(): HostFlagsSnapshot {
      return current;
    },
    setOverlayOpen(open: boolean): void {
      current = {
        overlayOpen: Boolean(open),
        kidsMode: current.kidsMode,
      };
    },
    setKidsMode(enabled: boolean): void {
      current = {
        overlayOpen: current.overlayOpen,
        kidsMode: Boolean(enabled),
      };
    },
    get(): HostFlagsSnapshot {
      return current;
    },
  };
}
