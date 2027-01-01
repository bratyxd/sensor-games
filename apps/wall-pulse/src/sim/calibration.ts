/**
 * Pure rigid orthonormal 4-mount wall-plane calibration math in raw sensor Cartesian space (mm).
 * 100% parity with `services/lidar-bridge/WallCalibration.cs` and `%LOCALAPPDATA%\InteractiveWall\lidar_calibration.json`.
 * Zero DOM/Pixi/Node imports.
 */

export const MOUNT_TOP = 0 as const;
export const MOUNT_BOTTOM = 1 as const;
export const MOUNT_LEFT = 2 as const;
export const MOUNT_RIGHT = 3 as const;

export type MountSide =
  | typeof MOUNT_TOP
  | typeof MOUNT_BOTTOM
  | typeof MOUNT_LEFT
  | typeof MOUNT_RIGHT;

export const MIN_TWO_POINT_SPAN_MM = 250;
export const ALIGN_TARGET_INSET = 0.2;
export const ALIGN_TARGET_CENTER = 0.5;
const DEG_TO_RAD = Math.PI / 180;

export interface WallCalibration {
  readonly schemaVersion: 1;
  readonly mountSide: MountSide;
  readonly centerXMm: number;
  readonly centerYMm: number;
  readonly rightX: number;
  readonly rightY: number;
  readonly downX: number;
  readonly downY: number;
  readonly wallWidthMm: number;
  readonly wallHeightMm: number;
  readonly comPort: string;
  readonly bgCaptured: boolean;
}

export interface NormalizedTarget {
  readonly u: number;
  readonly v: number;
}

function clamp(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) {
    return min;
  }
  if (value < min) {
    return min;
  }
  if (value > max) {
    return max;
  }
  return value;
}

export function clamp01(value: number): number {
  return clamp(value, 0, 1);
}

export function sanitizeMountSide(mountSide: number): MountSide {
  if (mountSide === MOUNT_BOTTOM) return MOUNT_BOTTOM;
  if (mountSide === MOUNT_LEFT) return MOUNT_LEFT;
  if (mountSide === MOUNT_RIGHT) return MOUNT_RIGHT;
  return MOUNT_TOP;
}

export function isSideMount(mountSide: MountSide): boolean {
  return mountSide === MOUNT_LEFT || mountSide === MOUNT_RIGHT;
}

export function mountSideLabel(mountSide: MountSide): string {
  switch (mountSide) {
    case MOUNT_BOTTOM:
      return 'Bottom';
    case MOUNT_LEFT:
      return 'Left';
    case MOUNT_RIGHT:
      return 'Right';
    default:
      return 'Top';
  }
}

export function mountSideUpper(mountSide: MountSide): string {
  switch (mountSide) {
    case MOUNT_BOTTOM:
      return 'BOTTOM';
    case MOUNT_LEFT:
      return 'LEFT';
    case MOUNT_RIGHT:
      return 'RIGHT';
    default:
      return 'TOP';
  }
}

/**
 * Target 1 normalized wall coordinates:
 * - Top / Bottom mount: Left target `(0.20, 0.50)`
 * - Left / Right mount: Top target `(0.50, 0.20)`
 */
export function getAlignTarget1(mountSide: MountSide): NormalizedTarget {
  if (isSideMount(mountSide)) {
    return { u: ALIGN_TARGET_CENTER, v: ALIGN_TARGET_INSET };
  }
  return { u: ALIGN_TARGET_INSET, v: ALIGN_TARGET_CENTER };
}

/**
 * Target 2 normalized wall coordinates:
 * - Top / Bottom mount: Right target `(0.80, 0.50)`
 * - Left / Right mount: Bottom target `(0.50, 0.80)`
 */
export function getAlignTarget2(mountSide: MountSide): NormalizedTarget {
  if (isSideMount(mountSide)) {
    return { u: ALIGN_TARGET_CENTER, v: 1 - ALIGN_TARGET_INSET };
  }
  return { u: 1 - ALIGN_TARGET_INSET, v: ALIGN_TARGET_CENTER };
}

export function defaultCalibration(comPort = 'AUTO'): WallCalibration {
  return {
    schemaVersion: 1,
    mountSide: MOUNT_TOP,
    wallWidthMm: 3000,
    wallHeightMm: 2000,
    centerXMm: 0,
    centerYMm: -1050,
    rightX: -1,
    rightY: 0,
    downX: 0,
    downY: -1,
    comPort,
    bgCaptured: false,
  };
}

export function defaultCalibrationForMount(
  mountSide: MountSide,
  screenAspect = 1.5,
  comPort = 'AUTO',
  bgCaptured = false,
): WallCalibration {
  const side = sanitizeMountSide(mountSide);
  const safeAspect = clamp(Number.isFinite(screenAspect) ? screenAspect : 1.5, 0.5, 3.0);
  const wallWidthMm = 3000;
  const wallHeightMm = clamp(wallWidthMm / safeAspect, 400, 8000);

  switch (side) {
    case MOUNT_BOTTOM:
      return {
        schemaVersion: 1,
        mountSide: MOUNT_BOTTOM,
        wallWidthMm,
        wallHeightMm,
        centerXMm: 0,
        centerYMm: 1050,
        rightX: 1,
        rightY: 0,
        downX: 0,
        downY: -1,
        comPort,
        bgCaptured,
      };
    case MOUNT_LEFT:
      return {
        schemaVersion: 1,
        mountSide: MOUNT_LEFT,
        wallWidthMm,
        wallHeightMm,
        centerXMm: 1550,
        centerYMm: 0,
        rightX: 1,
        rightY: 0,
        downX: 0,
        downY: -1,
        comPort,
        bgCaptured,
      };
    case MOUNT_RIGHT:
      return {
        schemaVersion: 1,
        mountSide: MOUNT_RIGHT,
        wallWidthMm,
        wallHeightMm,
        centerXMm: -1550,
        centerYMm: 0,
        rightX: 1,
        rightY: 0,
        downX: 0,
        downY: -1,
        comPort,
        bgCaptured,
      };
    default:
      return {
        schemaVersion: 1,
        mountSide: MOUNT_TOP,
        wallWidthMm,
        wallHeightMm,
        centerXMm: 0,
        centerYMm: -1050,
        rightX: -1,
        rightY: 0,
        downX: 0,
        downY: -1,
        comPort,
        bgCaptured,
      };
  }
}

export function solveCalibrationFromTwoPoints(
  p1Sx: number,
  p1Sy: number,
  p2Sx: number,
  p2Sy: number,
  mountSide: MountSide,
  screenAspect: number,
  comPort = 'AUTO',
  bgCaptured = false,
  targetInset = ALIGN_TARGET_INSET,
): WallCalibration {
  const side = sanitizeMountSide(mountSide);
  const safeAspect = clamp(Number.isFinite(screenAspect) ? screenAspect : 1.5, 0.5, 3.0);
  const safeInset = clamp(Number.isFinite(targetInset) ? targetInset : ALIGN_TARGET_INSET, 0.05, 0.45);
  const denom = 1 - 2 * safeInset;

  const cx = (p1Sx + p2Sx) * 0.5;
  const cy = (p1Sy + p2Sy) * 0.5;

  const vx = p2Sx - p1Sx;
  const vy = p2Sy - p1Sy;
  const span = Math.sqrt(vx * vx + vy * vy);
  if (!Number.isFinite(cx) || !Number.isFinite(cy) || !Number.isFinite(span) || span < MIN_TWO_POINT_SPAN_MM) {
    return defaultCalibrationForMount(side, safeAspect, comPort, bgCaptured);
  }

  const invSpan = 1 / span;
  const ux = vx * invSpan;
  const uy = vy * invSpan;

  const perp1X = -uy;
  const perp1Y = ux;
  const perp2X = uy;
  const perp2Y = -ux;

  const dot1 = cx * perp1X + cy * perp1Y;
  const dot2 = cx * perp2X + cy * perp2Y;

  let rx: number;
  let ry: number;
  let dx: number;
  let dy: number;
  let wallWidthMm: number;
  let wallHeightMm: number;

  if (!isSideMount(side)) {
    rx = ux;
    ry = uy;
    if (side === MOUNT_TOP) {
      if (dot1 > 0) {
        dx = perp1X;
        dy = perp1Y;
      } else if (dot2 > 0) {
        dx = perp2X;
        dy = perp2Y;
      } else {
        dx = perp2X;
        dy = perp2Y;
      }
    } else {
      if (dot1 < 0) {
        dx = perp1X;
        dy = perp1Y;
      } else if (dot2 < 0) {
        dx = perp2X;
        dy = perp2Y;
      } else {
        dx = perp2X;
        dy = perp2Y;
      }
    }
    wallWidthMm = clamp(span / denom, 500, 10000);
    wallHeightMm = clamp(wallWidthMm / safeAspect, 400, 8000);
  } else {
    dx = ux;
    dy = uy;
    if (side === MOUNT_LEFT) {
      if (dot1 > 0) {
        rx = perp1X;
        ry = perp1Y;
      } else if (dot2 > 0) {
        rx = perp2X;
        ry = perp2Y;
      } else {
        rx = perp1X;
        ry = perp1Y;
      }
    } else {
      if (dot1 < 0) {
        rx = perp1X;
        ry = perp1Y;
      } else if (dot2 < 0) {
        rx = perp2X;
        ry = perp2Y;
      } else {
        rx = perp1X;
        ry = perp1Y;
      }
    }
    wallHeightMm = clamp(span / denom, 400, 8000);
    wallWidthMm = clamp(wallHeightMm * safeAspect, 500, 10000);
  }

  return {
    schemaVersion: 1,
    mountSide: side,
    centerXMm: cx,
    centerYMm: cy,
    rightX: rx,
    rightY: ry,
    downX: dx,
    downY: dy,
    wallWidthMm,
    wallHeightMm,
    comPort,
    bgCaptured,
  };
}

export function nudgeCalibrationOffset(
  cal: WallCalibration,
  dLocalXMm: number,
  dLocalYMm: number,
): WallCalibration {
  return {
    schemaVersion: 1,
    mountSide: cal.mountSide,
    centerXMm: cal.centerXMm + dLocalXMm * cal.rightX + dLocalYMm * cal.downX,
    centerYMm: cal.centerYMm + dLocalXMm * cal.rightY + dLocalYMm * cal.downY,
    rightX: cal.rightX,
    rightY: cal.rightY,
    downX: cal.downX,
    downY: cal.downY,
    wallWidthMm: cal.wallWidthMm,
    wallHeightMm: cal.wallHeightMm,
    comPort: cal.comPort,
    bgCaptured: cal.bgCaptured,
  };
}

export function nudgeCalibrationScale(
  cal: WallCalibration,
  factor: number,
  screenAspect: number,
): WallCalibration {
  const safeFactor = clamp(factor, 0.5, 2.0);
  const safeAspect = clamp(screenAspect, 0.5, 3.0);
  const wallWidthMm = clamp(cal.wallWidthMm * safeFactor, 500, 10000);
  const wallHeightMm = clamp(wallWidthMm / safeAspect, 400, 8000);
  return {
    schemaVersion: 1,
    mountSide: cal.mountSide,
    centerXMm: cal.centerXMm,
    centerYMm: cal.centerYMm,
    rightX: cal.rightX,
    rightY: cal.rightY,
    downX: cal.downX,
    downY: cal.downY,
    wallWidthMm,
    wallHeightMm,
    comPort: cal.comPort,
    bgCaptured: cal.bgCaptured,
  };
}

export function nudgeCalibrationTilt(
  cal: WallCalibration,
  deltaDeg: number,
): WallCalibration {
  const rad = deltaDeg * DEG_TO_RAD;
  const c = Math.cos(rad);
  const s = Math.sin(rad);

  let rx = cal.rightX * c - cal.rightY * s;
  let ry = cal.rightX * s + cal.rightY * c;
  let dx = cal.downX * c - cal.downY * s;
  let dy = cal.downX * s + cal.downY * c;

  const rLen = Math.sqrt(rx * rx + ry * ry);
  if (rLen > 1e-5) {
    const inv = 1 / rLen;
    rx *= inv;
    ry *= inv;
  } else {
    rx = -1;
    ry = 0;
  }

  const cross = rx * dy - ry * dx;
  if (cross >= 0) {
    dx = -ry;
    dy = rx;
  } else {
    dx = ry;
    dy = -rx;
  }

  return {
    schemaVersion: 1,
    mountSide: cal.mountSide,
    centerXMm: cal.centerXMm,
    centerYMm: cal.centerYMm,
    rightX: rx,
    rightY: ry,
    downX: dx,
    downY: dy,
    wallWidthMm: cal.wallWidthMm,
    wallHeightMm: cal.wallHeightMm,
    comPort: cal.comPort,
    bgCaptured: cal.bgCaptured,
  };
}

export function setCalibrationMountSide(
  cal: WallCalibration,
  mountSide: MountSide,
): WallCalibration {
  const side = sanitizeMountSide(mountSide);
  let rightX = cal.rightX;
  let rightY = cal.rightY;
  let downX = cal.downX;
  let downY = cal.downY;

  if (!isSideMount(side)) {
    const dot = cal.centerXMm * downX + cal.centerYMm * downY;
    if ((side === MOUNT_TOP && dot < 0) || (side === MOUNT_BOTTOM && dot > 0)) {
      downX = -downX;
      downY = -downY;
    }
  } else {
    const dot = cal.centerXMm * rightX + cal.centerYMm * rightY;
    if ((side === MOUNT_LEFT && dot < 0) || (side === MOUNT_RIGHT && dot > 0)) {
      rightX = -rightX;
      rightY = -rightY;
    }
  }

  return {
    schemaVersion: 1,
    mountSide: side,
    centerXMm: cal.centerXMm,
    centerYMm: cal.centerYMm,
    rightX,
    rightY,
    downX,
    downY,
    wallWidthMm: cal.wallWidthMm,
    wallHeightMm: cal.wallHeightMm,
    comPort: cal.comPort,
    bgCaptured: cal.bgCaptured,
  };
}

export function ensureOrthonormalCalibration(cal: WallCalibration): WallCalibration {
  if (
    !Number.isFinite(cal.centerXMm) ||
    !Number.isFinite(cal.centerYMm) ||
    !Number.isFinite(cal.rightX) ||
    !Number.isFinite(cal.rightY) ||
    !Number.isFinite(cal.downX) ||
    !Number.isFinite(cal.downY) ||
    !Number.isFinite(cal.wallWidthMm) ||
    !Number.isFinite(cal.wallHeightMm)
  ) {
    return defaultCalibration(cal.comPort || 'AUTO');
  }

  const side = sanitizeMountSide(cal.mountSide);
  const wallWidthMm = clamp(cal.wallWidthMm, 500, 10000);
  const wallHeightMm = clamp(cal.wallHeightMm, 400, 8000);

  let rx = cal.rightX;
  let ry = cal.rightY;
  let dx = cal.downX;
  let dy = cal.downY;

  const rLen = Math.sqrt(rx * rx + ry * ry);
  if (rLen < 1e-4) {
    const dLen = Math.sqrt(dx * dx + dy * dy);
    if (dLen >= 1e-4) {
      const invD = 1 / dLen;
      dx *= invD;
      dy *= invD;
      const p1x = -dy;
      const p1y = dx;
      const p2x = dy;
      const p2y = -dx;
      const dot1 = cal.centerXMm * p1x + cal.centerYMm * p1y;
      const useP1 = side === MOUNT_RIGHT ? dot1 < 0 : dot1 > 0;
      rx = useP1 ? p1x : p2x;
      ry = useP1 ? p1y : p2y;
    } else {
      return defaultCalibrationForMount(side, 1.5, cal.comPort || 'AUTO', cal.bgCaptured);
    }
  } else {
    const invR = 1 / rLen;
    rx *= invR;
    ry *= invR;

    const cross = rx * dy - ry * dx;
    if (Math.abs(cross) < 1e-4) {
      const p1x = -ry;
      const p1y = rx;
      const p2x = ry;
      const p2y = -rx;
      const dot1 = cal.centerXMm * p1x + cal.centerYMm * p1y;
      const useP1 = side === MOUNT_BOTTOM ? dot1 < 0 : dot1 > 0;
      dx = useP1 ? p1x : p2x;
      dy = useP1 ? p1y : p2y;
    } else if (cross > 0) {
      dx = -ry;
      dy = rx;
    } else {
      dx = ry;
      dy = -rx;
    }
  }

  return {
    schemaVersion: 1,
    mountSide: side,
    centerXMm: cal.centerXMm,
    centerYMm: cal.centerYMm,
    rightX: rx,
    rightY: ry,
    downX: dx,
    downY: dy,
    wallWidthMm,
    wallHeightMm,
    comPort: cal.comPort || 'AUTO',
    bgCaptured: Boolean(cal.bgCaptured),
  };
}

export function unprojectWallToSensor(
  cal: WallCalibration,
  u: number,
  v: number,
): { readonly sxMm: number; readonly syMm: number } {
  const localX = (u - 0.5) * cal.wallWidthMm;
  const localY = (v - 0.5) * cal.wallHeightMm;
  return {
    sxMm: cal.centerXMm + localX * cal.rightX + localY * cal.downX,
    syMm: cal.centerYMm + localX * cal.rightY + localY * cal.downY,
  };
}

export function projectSensorToWall(
  cal: WallCalibration,
  sxMm: number,
  syMm: number,
): { readonly u: number; readonly v: number } {
  const dx = sxMm - cal.centerXMm;
  const dy = syMm - cal.centerYMm;
  const localX = dx * cal.rightX + dy * cal.rightY;
  const localY = dx * cal.downX + dy * cal.downY;
  const safeW = cal.wallWidthMm > 100 ? cal.wallWidthMm : 100;
  const safeH = cal.wallHeightMm > 100 ? cal.wallHeightMm : 100;
  return {
    u: localX / safeW + 0.5,
    v: localY / safeH + 0.5,
  };
}
