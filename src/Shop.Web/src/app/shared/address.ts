import { Component, OnDestroy, computed, input, signal } from '@angular/core';

/** `0x1234…abcd` for a 0x address of 40 hex digits; anything else is shown as it is. */
export function shortAddress(address: string): string {
  return /^0x[0-9a-fA-F]{40}$/.test(address) ? `${address.slice(0, 6)}…${address.slice(-4)}` : address;
}

/**
 * A wallet address that never overflows its card: the short form, with the full address as tooltip, for screen readers and
 * behind the copy button. `full` shows the whole address instead, wrapping where it must, for places where it has to be
 * read in full (the order a buyer pays). Shared word for word by the shophub and shop frontends.
 */
@Component({
  selector: 'app-address',
  template: `
    <span class="address" [title]="value()">
      @if (full()) {
        <span class="mono address-full">{{ value() }}</span>
      } @else {
        <span class="mono" aria-hidden="true">{{ short() }}</span><span class="visually-hidden">{{ value() }}</span>
      }
      <button type="button" class="secondary btn-sm copy" (click)="copy()" [attr.aria-label]="'Copy address ' + value()">
        {{ copied() ? 'Copied' : 'Copy' }}
      </button>
    </span>
  `,
})
export class Address implements OnDestroy {
  readonly value = input.required<string>();
  readonly full = input(false);
  protected readonly short = computed(() => shortAddress(this.value()));
  protected readonly copied = signal(false);
  private timer: ReturnType<typeof setTimeout> | undefined;

  ngOnDestroy(): void {
    clearTimeout(this.timer);
  }

  /** Copies the full address; without clipboard access nothing happens and the address stays selectable. */
  protected async copy(): Promise<void> {
    try {
      await navigator.clipboard.writeText(this.value());
    } catch {
      return;
    }
    this.copied.set(true);
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.copied.set(false), 1500);
  }
}
