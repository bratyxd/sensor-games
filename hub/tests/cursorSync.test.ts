import { describe, expect, it } from 'vitest';
import { createCursorSyncController } from '../src/main/cursorSync.js';

describe('createCursorSyncController', () => {
  it('serializes concurrent hide/show calls and prevents duplicate insertCSS leaks on direct startup', async () => {
    let desiredVisible = false;
    let activeSheets = 0;
    let currentKey: number | null = null;
    let nextKey = 1;
    let inFlightDesktopCalls = 0;
    let maxConcurrentDesktopCalls = 0;
    const desktopCalls: boolean[] = [];
    const subframeCalls: boolean[] = [];

    // Mirrors brought/electron's applyCursorVisibility behavior: concurrent insertCSS
    // while cursorCssKey === null would leak an unremovable CSS sheet.
    const setDesktopCursorVisible = async (visible: boolean): Promise<void> => {
      desktopCalls.push(visible);
      inFlightDesktopCalls += 1;
      maxConcurrentDesktopCalls = Math.max(maxConcurrentDesktopCalls, inFlightDesktopCalls);

      if (!visible) {
        if (currentKey === null) {
          await new Promise((resolve) => setTimeout(resolve, 15));
          activeSheets += 1;
          currentKey = nextKey++;
        }
      } else if (currentKey !== null) {
        const keyToRemove = currentKey;
        currentKey = null;
        await new Promise((resolve) => setTimeout(resolve, 10));
        if (keyToRemove > 0) {
          activeSheets -= 1;
        }
      }

      inFlightDesktopCalls -= 1;
    };

    const controller = createCursorSyncController({
      computeVisible: () => desiredVisible,
      setDesktopCursorVisible,
      applySubframesCursorVisible: async (visible) => {
        subframeCalls.push(visible);
      },
    });

    // 1. Pre-ready call (e.g. HUB_IPC.setActiveMode firing during win.loadURL before onReady)
    // must NOT invoke desktop insertCSS before did-finish-load settles.
    await controller.sync();
    expect(desktopCalls).toEqual([]);
    expect(subframeCalls).toEqual([]);
    expect(activeSheets).toBe(0);

    // 2. Main window becomes ready; concurrent syncs from onReady + setActiveMode + did-frame-finish-load
    controller.markReady();
    await Promise.all([controller.sync(), controller.sync(), controller.sync()]);

    expect(maxConcurrentDesktopCalls).toBe(1);
    expect(desktopCalls).toEqual([false]);
    expect(activeSheets).toBe(1);
    expect(subframeCalls).toEqual([false, false, false]);

    // 3. Redundant subframe load sync while visibility unchanged skips desktop setCursorVisible
    await controller.sync();
    expect(desktopCalls).toEqual([false]);
    expect(subframeCalls).toEqual([false, false, false, false]);

    // 4. Opening SettingsDrawer / WallPulse Step 1 / ESC menu removes the single sheet cleanly
    desiredVisible = true;
    await Promise.all([controller.sync(), controller.sync()]);
    expect(maxConcurrentDesktopCalls).toBe(1);
    expect(desktopCalls).toEqual([false, true]);
    expect(activeSheets).toBe(0);
    expect(subframeCalls.at(-1)).toBe(true);

    // 5. Closing overlay hides once, then returning to Hub restores cleanly with 0 leaked sheets
    desiredVisible = false;
    await controller.sync();
    expect(activeSheets).toBe(1);

    desiredVisible = true;
    await controller.sync();
    expect(activeSheets).toBe(0);
    expect(desktopCalls).toEqual([false, true, false, true]);
  });
});
