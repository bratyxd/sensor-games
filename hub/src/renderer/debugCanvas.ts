import type { LidarDebugDot } from '../shared/types.js';
import type { DebugHitSource } from './inputBridge.js';

interface HitRing {
  u: number;
  v: number;
  source: DebugHitSource;
  bornAt: number;
  durationMs: number;
}

const SOURCE_COLORS: Record<DebugHitSource, string> = {
  lidar: '#34D399',   // Mint
  tuio: '#D946EF',    // Purple/Magenta
  pointer: '#38BDF8', // Cyan
};

const CROSSHAIR_STOPS = [0.2, 0.5, 0.8] as const;

/**
 * Transparent full-viewport `<canvas>` (`pointer-events: none`) rendering:
 * - 3x3 calibration verification crosshairs at {20%, 50%, 80%}
 * - Fading source-colored hit rings (LiDAR mint, TUIO purple, Mouse cyan)
 * - Live projected LiDAR dots (foreground green, background slate)
 */
export class DebugOverlayCanvas {
  private readonly canvas: HTMLCanvasElement;
  private readonly ctx: CanvasRenderingContext2D | null;
  private rings: HitRing[] = [];
  private dots: readonly LidarDebugDot[] = [];
  private showCrosshairs = false;
  private showDots = false;
  private rafId: number | null = null;

  constructor(canvas: HTMLCanvasElement) {
    this.canvas = canvas;
    this.ctx = canvas.getContext('2d');
    this.resize();
    window.addEventListener('resize', this.resize);
  }

  private readonly resize = (): void => {
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const w = Math.max(1, window.innerWidth);
    const h = Math.max(1, window.innerHeight);
    if (this.canvas.width !== Math.round(w * dpr) || this.canvas.height !== Math.round(h * dpr)) {
      this.canvas.width = Math.round(w * dpr);
      this.canvas.height = Math.round(h * dpr);
    }
    if (this.ctx) {
      this.ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    }
    this.ensureLoop();
  };

  public setOptions(opts: { showCrosshairs: boolean; showDots: boolean }): void {
    this.showCrosshairs = opts.showCrosshairs;
    this.showDots = opts.showDots;
    if (!this.showDots) {
      this.dots = [];
    }
    this.ensureLoop();
  }

  public setLidarDots(dots: readonly LidarDebugDot[]): void {
    this.dots = dots;
    this.ensureLoop();
  }

  public pushHitRing(u: number, v: number, source: DebugHitSource, forceVisible = false): void {
    if (!forceVisible && !this.showDots && !this.showCrosshairs) {
      return;
    }
    this.rings.push({
      u,
      v,
      source,
      bornAt: performance.now(),
      durationMs: 700,
    });
    if (this.rings.length > 64) {
      this.rings.splice(0, this.rings.length - 64);
    }
    this.ensureLoop();
  }

  private needsRedraw(): boolean {
    return this.showCrosshairs || (this.showDots && this.dots.length > 0) || this.rings.length > 0;
  }

  private ensureLoop(): void {
    if (this.rafId !== null) {
      return;
    }
    this.rafId = requestAnimationFrame(this.draw);
  }

  private readonly draw = (now: number): void => {
    this.rafId = null;
    const ctx = this.ctx;
    if (!ctx) return;

    const w = window.innerWidth;
    const h = window.innerHeight;
    ctx.clearRect(0, 0, w, h);

    // 1. 3x3 calibration crosshairs at {20%, 50%, 80%}
    if (this.showCrosshairs) {
      ctx.save();
      ctx.strokeStyle = 'rgba(56, 189, 248, 0.35)';
      ctx.lineWidth = 1;
      ctx.setLineDash([6, 6]);
      for (const s of CROSSHAIR_STOPS) {
        const x = Math.round(w * s) + 0.5;
        const y = Math.round(h * s) + 0.5;
        ctx.beginPath();
        ctx.moveTo(x, 0);
        ctx.lineTo(x, h);
        ctx.stroke();
        ctx.beginPath();
        ctx.moveTo(0, y);
        ctx.lineTo(w, y);
        ctx.stroke();
      }
      ctx.setLineDash([]);

      ctx.font = '600 11px ui-monospace, SFMono-Regular, Consolas, monospace';
      ctx.textBaseline = 'top';
      for (const u of CROSSHAIR_STOPS) {
        for (const v of CROSSHAIR_STOPS) {
          const cx = w * u;
          const cy = h * v;
          ctx.strokeStyle = '#FACC15';
          ctx.lineWidth = 2;
          ctx.beginPath();
          ctx.arc(cx, cy, 14, 0, Math.PI * 2);
          ctx.stroke();

          ctx.beginPath();
          ctx.moveTo(cx - 22, cy);
          ctx.lineTo(cx + 22, cy);
          ctx.moveTo(cx, cy - 22);
          ctx.lineTo(cx, cy + 22);
          ctx.stroke();

          ctx.fillStyle = 'rgba(15, 23, 42, 0.78)';
          const label = `${Math.round(u * 100)}%,${Math.round(v * 100)}%`;
          ctx.fillRect(cx + 16, cy + 8, 56, 18);
          ctx.fillStyle = '#F8FAFC';
          ctx.fillText(label, cx + 20, cy + 11);
        }
      }
      ctx.restore();
    }

    // 2. Live projected LiDAR dots (foreground green, background slate)
    if (this.showDots && this.dots.length > 0) {
      ctx.save();
      for (const dot of this.dots) {
        const dx = dot.u * w;
        const dy = dot.v * h;
        ctx.beginPath();
        ctx.arc(dx, dy, dot.fg ? 4.5 : 3, 0, Math.PI * 2);
        ctx.fillStyle = dot.fg ? 'rgba(52, 211, 153, 0.92)' : 'rgba(148, 163, 184, 0.48)';
        ctx.fill();
      }
      ctx.restore();
    }

    // 3. Fading source-colored hit rings
    if (this.rings.length > 0) {
      const alive: HitRing[] = [];
      ctx.save();
      for (const ring of this.rings) {
        const t = (now - ring.bornAt) / ring.durationMs;
        if (t >= 1) continue;
        alive.push(ring);

        const ease = 1 - Math.pow(1 - Math.max(0, t), 3);
        const radius = 14 + ease * 72;
        const alpha = Math.max(0, 1 - t);
        const color = SOURCE_COLORS[ring.source];
        const rx = ring.u * w;
        const ry = ring.v * h;

        ctx.strokeStyle = color;
        ctx.globalAlpha = alpha;
        ctx.lineWidth = 3.5 - ease * 2;
        ctx.beginPath();
        ctx.arc(rx, ry, radius, 0, Math.PI * 2);
        ctx.stroke();

        ctx.fillStyle = color;
        ctx.globalAlpha = alpha * 0.7;
        ctx.beginPath();
        ctx.arc(rx, ry, 5, 0, Math.PI * 2);
        ctx.fill();
      }
      ctx.restore();
      this.rings = alive;
    }

    if (this.rings.length > 0 || this.showCrosshairs || (this.showDots && this.dots.length > 0)) {
      // Keep animating smoothly while rings are active; static overlays redraw on next data update.
      if (this.rings.length > 0) {
        this.rafId = requestAnimationFrame(this.draw);
      }
    }
  };

  public dispose(): void {
    window.removeEventListener('resize', this.resize);
    if (this.rafId !== null) {
      cancelAnimationFrame(this.rafId);
      this.rafId = null;
    }
  }
}
