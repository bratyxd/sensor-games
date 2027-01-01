import type {
  HubGameViewModel,
  LidarSidecarState,
  TuioBridgeStatus,
} from '../../shared/types.js';

export interface LauncherCallbacks {
  onPlayGame(slug: string): void;
  onLaunchWallPulse(): void;
  onRefreshGames(): void;
  onOpenSettings(): void;
  onOpenFeedback(): void;
  onDismissBanner(): void;
}

export interface LauncherRenderState {
  hubVersion: string;
  games: readonly HubGameViewModel[];
  lidarState: LidarSidecarState;
  tuioStatus: TuioBridgeStatus;
  wallPulseAvailable: boolean;
  bannerText: string;
}

function escapeHtml(value: string): string {
  return value
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

export class LauncherView {
  public readonly element: HTMLElement;
  private readonly callbacks: LauncherCallbacks;
  private readonly lidarPillEl: HTMLElement;
  private readonly tuioPillEl: HTMLElement;
  private readonly wallPulseBtn: HTMLButtonElement;
  private readonly bannerEl: HTMLElement;
  private readonly bannerTextEl: HTMLElement;
  private readonly gridEl: HTMLElement;
  private readonly emptyEl: HTMLElement;

  constructor(hubVersion: string, callbacks: LauncherCallbacks) {
    this.callbacks = callbacks;
    this.element = document.createElement('section');
    this.element.className = 'launcher-view';
    this.element.innerHTML = `
      <header class="top-bar">
        <div class="brand-group">
          <span class="brand-title">SENSOR WALL HUB</span>
          <span class="brand-version">v${escapeHtml(hubVersion)}</span>
        </div>

        <div class="status-pills">
          <div class="status-pill off" data-role="lidar-pill">
            <span class="dot"></span>
            <span data-role="lidar-text">LiDAR: Checking...</span>
          </div>
          <div class="status-pill off" data-role="tuio-pill">
            <span class="dot"></span>
            <span data-role="tuio-text">TUIO: Off</span>
          </div>
        </div>

        <div class="top-actions">
          <button type="button" class="btn btn-wallpulse" data-action="wallpulse" data-wall-hit="wallpulse">
            Calibrate Wall (WallPulse)
          </button>
          <button type="button" class="btn" data-action="refresh" data-wall-hit="refresh">
            Refresh Games
          </button>
          <button type="button" class="btn" data-action="settings" data-wall-hit="settings">
            Settings
          </button>
          <button type="button" class="btn" data-action="feedback" data-wall-hit="feedback">
            Send Feedback
          </button>
        </div>
      </header>

      <div class="notice-banner hidden" data-role="banner">
        <span data-role="banner-text"></span>
        <button type="button" class="btn" data-action="dismiss-banner">Dismiss</button>
      </div>

      <main class="games-stage">
        <div class="games-grid" data-role="games-grid"></div>
        <div class="empty-library hidden" data-role="empty-library">
          <h2>No Games Installed Yet</h2>
          <p>Connect to the internet and click <strong>Refresh Games</strong> to download the latest interactive-wall games, or calibrate your wall with WallPulse.</p>
          <button type="button" class="btn btn-primary" data-action="refresh" data-wall-hit="refresh-empty">
            Refresh Games
          </button>
        </div>
      </main>
    `;

    this.lidarPillEl = this.element.querySelector('[data-role="lidar-pill"]')!;
    this.tuioPillEl = this.element.querySelector('[data-role="tuio-pill"]')!;
    this.wallPulseBtn = this.element.querySelector('[data-action="wallpulse"]')!;
    this.bannerEl = this.element.querySelector('[data-role="banner"]')!;
    this.bannerTextEl = this.element.querySelector('[data-role="banner-text"]')!;
    this.gridEl = this.element.querySelector('[data-role="games-grid"]')!;
    this.emptyEl = this.element.querySelector('[data-role="empty-library"]')!;

    this.element.addEventListener('click', (event) => {
      const target = (event.target as HTMLElement | null)?.closest<HTMLElement>('[data-action]');
      if (!target) return;
      const action = target.dataset.action;
      if (action === 'wallpulse') {
        this.callbacks.onLaunchWallPulse();
      } else if (action === 'refresh') {
        this.callbacks.onRefreshGames();
      } else if (action === 'settings') {
        this.callbacks.onOpenSettings();
      } else if (action === 'feedback') {
        this.callbacks.onOpenFeedback();
      } else if (action === 'dismiss-banner') {
        this.callbacks.onDismissBanner();
      } else if (action === 'play') {
        const slug = target.dataset.slug;
        if (slug) {
          this.callbacks.onPlayGame(slug);
        }
      }
    });
  }

  public setVisible(visible: boolean): void {
    this.element.classList.toggle('hidden', !visible);
  }

  public updateSensors(lidarState: LidarSidecarState, tuioStatus: TuioBridgeStatus): void {
    const lidarText = this.lidarPillEl.querySelector('[data-role="lidar-text"]')!;
    if (lidarState.disabled) {
      this.lidarPillEl.className = 'status-pill off';
      lidarText.textContent = 'LiDAR: Disabled';
    } else if (lidarState.status?.connected) {
      this.lidarPillEl.className = 'status-pill ok';
      const port = lidarState.status.resolvedPort || lidarState.status.port || 'COM';
      const hz = lidarState.status.scanHz.toFixed(1);
      lidarText.textContent = `LiDAR: ${port} · ${hz} Hz`;
    } else if (lidarState.running) {
      this.lidarPillEl.className = 'status-pill warn';
      lidarText.textContent = 'LiDAR: Searching...';
    } else {
      this.lidarPillEl.className = 'status-pill off';
      lidarText.textContent = 'LiDAR: Offline';
    }

    const tuioText = this.tuioPillEl.querySelector('[data-role="tuio-text"]')!;
    if (tuioStatus.enabled && tuioStatus.listening && tuioStatus.udpPort) {
      this.tuioPillEl.className = 'status-pill tuio-ok';
      const pkts = tuioStatus.packetsReceived > 0 ? ` · ${tuioStatus.packetsReceived} pkts` : '';
      tuioText.textContent = `TUIO UDP :${tuioStatus.udpPort}${pkts}`;
    } else if (tuioStatus.enabled) {
      this.tuioPillEl.className = 'status-pill warn';
      tuioText.textContent = 'TUIO: Port Busy';
    } else {
      this.tuioPillEl.className = 'status-pill off';
      tuioText.textContent = 'TUIO: Off';
    }
  }

  public render(state: LauncherRenderState): void {
    this.updateSensors(state.lidarState, state.tuioStatus);
    this.wallPulseBtn.disabled = !state.wallPulseAvailable;
    this.wallPulseBtn.title = state.wallPulseAvailable
      ? 'Launch WallPulse interactive calibration & ripple test (Hotkey: O)'
      : 'WallPulse bundle not found in resources';

    if (state.bannerText.trim()) {
      this.bannerTextEl.textContent = state.bannerText;
      this.bannerEl.classList.remove('hidden');
    } else {
      this.bannerEl.classList.add('hidden');
    }

    if (state.games.length === 0) {
      this.gridEl.innerHTML = '';
      this.emptyEl.classList.remove('hidden');
      return;
    }

    this.emptyEl.classList.add('hidden');
    this.gridEl.innerHTML = state.games
      .map((game) => {
        let badgeClass = 'ready';
        let badgeLabel = 'READY';
        if (!game.compatibleWithHub) {
          badgeClass = 'error';
          badgeLabel = `HUB v${game.minHubVersion}+`;
        } else if (!game.playable) {
          badgeClass = 'warn';
          badgeLabel = game.status === 'missing' ? 'MISSING' : 'NEEDS REFRESH';
        }

        const thumbHtml = game.thumbnailUrl
          ? `<img class="card-thumb" src="${escapeHtml(game.thumbnailUrl)}" alt="${escapeHtml(game.title)}" />`
          : `<div class="card-thumb-fallback">${escapeHtml(game.title.toUpperCase())}</div>`;

        const tagsHtml = game.tags
          .slice(0, 4)
          .map((t) => `<span class="card-tag">${escapeHtml(t)}</span>`)
          .join('');

        return `
          <article class="game-card" data-card-slug="${escapeHtml(game.id)}">
            <div class="card-thumb-wrap" data-action="play" data-slug="${escapeHtml(game.id)}" data-wall-hit="play-card:${escapeHtml(game.id)}">
              ${thumbHtml}
              <span class="card-badge ${badgeClass}">${escapeHtml(badgeLabel)}</span>
            </div>
            <div class="card-body">
              <div class="card-head">
                <h3 class="card-title">${escapeHtml(game.title)}</h3>
                <span class="card-version">v${escapeHtml(game.version)}</span>
              </div>
              <p class="card-desc">${escapeHtml(game.description || 'Interactive wall game powered by Brought Engine.')}</p>
              <div class="card-tags">${tagsHtml}</div>
              <button
                type="button"
                class="btn-play-wall"
                data-action="play"
                data-slug="${escapeHtml(game.id)}"
                data-wall-hit="play:${escapeHtml(game.id)}"
                ${game.playable ? '' : 'disabled'}
              >
                ${game.playable ? 'PLAY' : badgeLabel}
              </button>
            </div>
          </article>
        `;
      })
      .join('');
  }

  public flashHitElement(el: HTMLElement): void {
    const card = el.closest<HTMLElement>('.game-card');
    if (card) {
      card.classList.add('wall-flash');
      setTimeout(() => card.classList.remove('wall-flash'), 260);
    }
  }
}
