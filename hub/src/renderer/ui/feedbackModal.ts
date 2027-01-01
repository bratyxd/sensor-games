import type { FeedbackSubmissionRequest, FeedbackSubmitResult } from '../../shared/types.js';

export interface FeedbackModalCallbacks {
  onClose(): void;
  onSubmit(request: FeedbackSubmissionRequest): Promise<FeedbackSubmitResult>;
}

export class FeedbackModal {
  public readonly element: HTMLElement;
  private readonly callbacks: FeedbackModalCallbacks;
  private visible = false;
  private submitting = false;
  private contextLabel = 'SensorHub Launcher';

  private readonly contextEl: HTMLElement;
  private readonly titleInput: HTMLInputElement;
  private readonly titleCountEl: HTMLElement;
  private readonly descInput: HTMLTextAreaElement;
  private readonly descCountEl: HTMLElement;
  private readonly diagCheckbox: HTMLInputElement;
  private readonly statusEl: HTMLElement;
  private readonly submitBtn: HTMLButtonElement;
  private readonly cancelBtn: HTMLButtonElement;

  constructor(callbacks: FeedbackModalCallbacks) {
    this.callbacks = callbacks;
    this.element = document.createElement('div');
    this.element.className = 'modal-scrim hidden';
    this.element.innerHTML = `
      <div class="modal-box" role="dialog" aria-label="Send Feedback">
        <div class="modal-header">
          <h2>Send Feedback</h2>
          <span class="setting-sub" data-role="context">SensorHub Launcher</span>
        </div>
        <div class="modal-body">
          <div class="field-group">
            <label class="field-label" for="fb-title">
              <span>Problem Title (3–120 chars)</span>
              <span data-role="title-count">0 / 120</span>
            </label>
            <input id="fb-title" type="text" maxlength="120" class="input-dark" placeholder="Short summary of the bug or suggestion..." />
          </div>

          <div class="field-group">
            <label class="field-label" for="fb-desc">
              <span>Description (10–4000 chars)</span>
              <span data-role="desc-count">0 / 4000</span>
            </label>
            <textarea id="fb-desc" rows="6" maxlength="4000" class="textarea-dark" placeholder="What happened? Steps to reproduce, sensor setup, or game details..."></textarea>
          </div>

          <label class="setting-row">
            <span>Include non-PII diagnostics &amp; redacted hub.log</span>
            <input type="checkbox" class="toggle-switch" data-field="includeDiagnostics" checked />
          </label>

          <div class="feedback-status hidden" data-role="status"></div>
        </div>
        <div class="modal-footer">
          <button type="button" class="btn" data-action="cancel">Cancel</button>
          <button type="button" class="btn btn-primary" data-action="submit">Send Feedback</button>
        </div>
      </div>
    `;

    this.contextEl = this.element.querySelector('[data-role="context"]')!;
    this.titleInput = this.element.querySelector('#fb-title')!;
    this.titleCountEl = this.element.querySelector('[data-role="title-count"]')!;
    this.descInput = this.element.querySelector('#fb-desc')!;
    this.descCountEl = this.element.querySelector('[data-role="desc-count"]')!;
    this.diagCheckbox = this.element.querySelector('[data-field="includeDiagnostics"]')!;
    this.statusEl = this.element.querySelector('[data-role="status"]')!;
    this.submitBtn = this.element.querySelector('[data-action="submit"]')!;
    this.cancelBtn = this.element.querySelector('[data-action="cancel"]')!;

    this.titleInput.addEventListener('input', () => this.updateCounters());
    this.descInput.addEventListener('input', () => this.updateCounters());
    this.cancelBtn.addEventListener('click', () => {
      if (!this.submitting) {
        this.callbacks.onClose();
      }
    });
    this.submitBtn.addEventListener('click', () => void this.handleSubmit());
  }

  public isOpen(): boolean {
    return this.visible;
  }

  public open(contextLabel: string): void {
    this.contextLabel = contextLabel;
    this.contextEl.textContent = contextLabel;
    this.visible = true;
    this.statusEl.classList.add('hidden');
    this.statusEl.textContent = '';
    this.element.classList.remove('hidden');
    this.updateCounters();
    setTimeout(() => this.titleInput.focus(), 30);
  }

  public close(): void {
    this.visible = false;
    this.element.classList.add('hidden');
  }

  private updateCounters(): void {
    this.titleCountEl.textContent = `${this.titleInput.value.trim().length} / 120`;
    this.descCountEl.textContent = `${this.descInput.value.trim().length} / 4000`;
  }

  private showStatus(ok: boolean, message: string): void {
    this.statusEl.className = `feedback-status ${ok ? 'ok' : 'err'}`;
    this.statusEl.textContent = message;
  }

  private async handleSubmit(): Promise<void> {
    if (this.submitting) return;
    const title = this.titleInput.value.trim();
    const description = this.descInput.value.trim();

    if (title.length < 3 || title.length > 120) {
      this.showStatus(false, 'Title must be between 3 and 120 characters.');
      return;
    }
    if (description.length < 10 || description.length > 4000) {
      this.showStatus(false, 'Description must be between 10 and 4000 characters.');
      return;
    }

    this.submitting = true;
    this.submitBtn.disabled = true;
    this.submitBtn.textContent = 'Sending...';
    this.statusEl.classList.add('hidden');

    try {
      const result = await this.callbacks.onSubmit({
        title,
        description,
        includeDiagnostics: this.diagCheckbox.checked,
      });
      if (result.ok) {
        this.showStatus(true, result.userMessage || `Feedback #${result.feedbackId} sent!`);
        this.titleInput.value = '';
        this.descInput.value = '';
        this.updateCounters();
      } else {
        this.showStatus(false, result.userMessage || 'Unable to send feedback.');
      }
    } catch (err) {
      this.showStatus(
        false,
        err instanceof Error ? err.message : 'Unexpected error submitting feedback.',
      );
    } finally {
      this.submitting = false;
      this.submitBtn.disabled = false;
      this.submitBtn.textContent = 'Send Feedback';
      this.contextEl.textContent = this.contextLabel;
    }
  }
}
