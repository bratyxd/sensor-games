import type { RefreshProgressSnapshot } from '../../shared/types.js';

export interface RefreshModalCallbacks {
  onCancel(): void;
  onRetry(): void;
  onClose(): void;
}

function escapeHtml(value: string): string {
  return value
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

export class RefreshModal {
  public readonly element: HTMLElement;
  private readonly callbacks: RefreshModalCallbacks;
  private visible = false;
  private blocking = false;

  private readonly statusEl: HTMLElement;
  private readonly overallFill: HTMLElement;
  private readonly overallPct: HTMLElement;
  private readonly itemFill: HTMLElement;
  private readonly itemLabel: HTMLElement;
  private readonly listEl: HTMLElement;
  private readonly errorEl: HTMLElement;
  private readonly cancelBtn: HTMLButtonElement;
  private readonly retryBtn: HTMLButtonElement;
  private readonly doneBtn: HTMLButtonElement;

  constructor(callbacks: RefreshModalCallbacks) {
    this.callbacks = callbacks;
    this.element = document.createElement('div');
    this.element.className = 'modal-scrim hidden';
    this.element.innerHTML = `
      <div class="modal-box" role="dialog" aria-label="Refresh Games">
        <div class="modal-header">
          <h2>Refresh Games</h2>
        </div>
        <div class="modal-body">
          <div data-role="status">Checking remote catalog...</div>

          <div class="field-group">
            <div class="field-label">
              <span>Overall Progress</span>
              <span data-role="overall-pct">0%</span>
            </div>
            <div class="progress-track">
              <div class="progress-fill" data-role="overall-fill"></div>
            </div>
          </div>

          <div class="field-group">
            <div class="field-label">
              <span data-role="item-label">Current Game</span>
            </div>
            <div class="progress-track">
              <div class="progress-fill" data-role="item-fill"></div>
            </div>
          </div>

          <div class="feedback-status err hidden" data-role="error"></div>
          <div class="refresh-list" data-role="list"></div>
        </div>
        <div class="modal-footer">
          <button type="button" class="btn btn-danger" data-action="cancel">Cancel</button>
          <button type="button" class="btn hidden" data-action="retry">Retry</button>
          <button type="button" class="btn btn-primary hidden" data-action="done">Done</button>
        </div>
      </div>
    `;

    this.statusEl = this.element.querySelector('[data-role="status"]')!;
    this.overallFill = this.element.querySelector('[data-role="overall-fill"]')!;
    this.overallPct = this.element.querySelector('[data-role="overall-pct"]')!;
    this.itemFill = this.element.querySelector('[data-role="item-fill"]')!;
    this.itemLabel = this.element.querySelector('[data-role="item-label"]')!;
    this.listEl = this.element.querySelector('[data-role="list"]')!;
    this.errorEl = this.element.querySelector('[data-role="error"]')!;
    this.cancelBtn = this.element.querySelector('[data-action="cancel"]')!;
    this.retryBtn = this.element.querySelector('[data-action="retry"]')!;
    this.doneBtn = this.element.querySelector('[data-action="done"]')!;

    this.cancelBtn.addEventListener('click', () => this.callbacks.onCancel());
    this.retryBtn.addEventListener('click', () => this.callbacks.onRetry());
    this.doneBtn.addEventListener('click', () => this.callbacks.onClose());
  }

  public isOpen(): boolean {
    return this.visible;
  }

  public isBlocking(): boolean {
    return this.visible && this.blocking;
  }

  public open(): void {
    this.visible = true;
    this.element.classList.remove('hidden');
  }

  public close(): void {
    if (this.blocking) {
      return;
    }
    this.visible = false;
    this.element.classList.add('hidden');
  }

  public render(snap: RefreshProgressSnapshot): void {
    this.blocking = snap.isBlocking;
    this.statusEl.textContent = snap.statusMessage || 'Ready';

    const overall = Math.round(Math.max(0, Math.min(1, snap.overallProgress01)) * 100);
    const current = Math.round(Math.max(0, Math.min(1, snap.currentGameProgress01)) * 100);
    this.overallFill.style.width = `${overall}%`;
    this.overallPct.textContent = `${overall}%`;
    this.itemFill.style.width = `${current}%`;
    this.itemLabel.textContent = snap.currentGameTitle
      ? `${snap.currentGameTitle} (${snap.currentGameIndex}/${snap.totalGames})`
      : 'Current Game';

    if (snap.errorMessage && !snap.isBlocking) {
      this.errorEl.textContent = snap.errorMessage;
      this.errorEl.classList.remove('hidden');
    } else {
      this.errorEl.classList.add('hidden');
    }

    this.listEl.innerHTML = snap.items
      .map(
        (item) => `
        <div class="refresh-item">
          <div>
            <strong>${escapeHtml(item.title)}</strong>
            <span class="setting-sub"> v${escapeHtml(item.version)} · ${escapeHtml(item.detail)}</span>
          </div>
          <span class="refresh-item-state ${escapeHtml(item.state)}">${escapeHtml(item.state.replace('_', ' '))}</span>
        </div>
      `,
      )
      .join('');

    this.cancelBtn.classList.toggle('hidden', !snap.isBlocking);
    this.retryBtn.classList.toggle(
      'hidden',
      snap.isBlocking || (snap.phase !== 'failed' && snap.phase !== 'cancelled'),
    );
    this.doneBtn.classList.toggle('hidden', snap.isBlocking);
  }
}
