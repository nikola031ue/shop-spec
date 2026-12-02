import { TestBed } from '@angular/core/testing';
import { Address, shortAddress } from './address';

const ADDRESS = '0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed';

describe('Address', () => {
  async function render(full = false) {
    TestBed.configureTestingModule({ imports: [Address] });
    const fixture = TestBed.createComponent(Address);
    fixture.componentRef.setInput('value', ADDRESS);
    fixture.componentRef.setInput('full', full);
    await fixture.whenStable();
    return { fixture, el: fixture.nativeElement as HTMLElement };
  }

  it('shortens a 0x address and leaves anything else alone', () => {
    expect(shortAddress(ADDRESS)).toBe('0x5aAe…eAed');
    expect(shortAddress('not an address')).toBe('not an address');
  });

  it('shows the short form, with the full address as tooltip and for screen readers', async () => {
    const { el } = await render();
    expect(el.querySelector('[aria-hidden=true]')!.textContent).toBe('0x5aAe…eAed');
    expect(el.querySelector('.visually-hidden')!.textContent).toBe(ADDRESS);
    expect(el.querySelector('.address')!.getAttribute('title')).toBe(ADDRESS);
    expect(el.querySelector('button')!.getAttribute('aria-label')).toBe(`Copy address ${ADDRESS}`);
  });

  it('shows the whole address when asked', async () => {
    const { el } = await render(true);
    expect(el.querySelector('.address-full')!.textContent).toBe(ADDRESS);
  });

  it('copies the full address', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    const { fixture, el } = await render();
    el.querySelector('button')!.click();
    await fixture.whenStable();
    expect(writeText).toHaveBeenCalledWith(ADDRESS);
    expect(el.querySelector('button')!.textContent!.trim()).toBe('Copied');
  });
});
