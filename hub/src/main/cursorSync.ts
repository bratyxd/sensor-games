export interface CursorSyncControllerDeps {
  readonly computeVisible: () => boolean;
  readonly setDesktopCursorVisible: (visible: boolean) => Promise<void>;
  readonly applySubframesCursorVisible: (visible: boolean) => Promise<void>;
}

export interface CursorSyncController {
  markReady(): void;
  resetDesktopCursorState(visible?: boolean): void;
  sync(): Promise<void>;
}

/**
 * Serializes desktop + subframe cursor visibility updates so concurrent calls from
 * `setActiveMode`, `did-frame-finish-load`, `setOverlayOpen`, `setChildCursorRequest`,
 * and `onReady` can never overlap `win.webContents.insertCSS` / `removeInsertedCSS`
 * inside `brought/electron` and leak an unremovable `cursor: none !important` stylesheet.
 */
export function createCursorSyncController(
  deps: CursorSyncControllerDeps,
  initialDesktopCursorVisible = true,
): CursorSyncController {
  let ready = false;
  let lastDesktopCursorVisible = initialDesktopCursorVisible;
  let queue: Promise<void> = Promise.resolve();

  const runOnce = async (): Promise<void> => {
    if (!ready) {
      return;
    }
    const visible = deps.computeVisible();
    if (visible !== lastDesktopCursorVisible) {
      await deps.setDesktopCursorVisible(visible);
      lastDesktopCursorVisible = visible;
    }
    await deps.applySubframesCursorVisible(visible);
  };

  return {
    markReady(): void {
      ready = true;
    },
    resetDesktopCursorState(visible = true): void {
      lastDesktopCursorVisible = visible;
    },
    sync(): Promise<void> {
      const next = queue.then(runOnce, runOnce);
      queue = next.catch(() => {});
      return next;
    },
  };
}
