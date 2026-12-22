import { html } from 'lit';
import type { TemplateResult } from 'lit';

// Each collection owns its viewport. Measure both sides so changing a font, the
// item count or the available space updates the affordance without a window resize.
export class PartStrip extends HTMLElement {
    #observer = new ResizeObserver(() => {
        const view = this.querySelector<HTMLElement>('.viewport')!;
        const overflow = view.scrollWidth > view.clientWidth;
        this.toggleAttribute('overflow', overflow);
        view.tabIndex = overflow ? 0 : -1;
    });

    connectedCallback() {
        for (const node of this.querySelectorAll('.viewport, .track')) this.#observer.observe(node);
    }

    disconnectedCallback() {
        this.#observer.disconnect();
    }
}

export function strip(label: string, count: number, content: TemplateResult) {
    function move(event: Event, direction: number) {
        const view = (event.currentTarget as HTMLElement).closest('faber-strip')!.querySelector('.viewport')!;
        view.scrollBy({ left: direction * view.clientWidth });
    }
    function navigate(event: KeyboardEvent) {
        const view = event.currentTarget as HTMLElement;
        if (event.key === 'Home') view.scrollLeft = 0;
        else if (event.key === 'End') view.scrollLeft = view.scrollWidth;
        else if (event.key === 'ArrowRight' || event.key === 'ArrowLeft')
            view.scrollLeft += (event.key === 'ArrowRight' ? 1 : -1) * view.querySelector('dl')!.offsetWidth;
        else return;
        event.preventDefault();
    }
    return html`<faber-strip>
        <div class="viewport" role="group" aria-label=${label} @keydown=${navigate}>
            <div class="track">${content}</div>
        </div>
        <div class="paging">
            <button type="button" aria-label=${label + '上一页'} @click=${(event: Event) => move(event, -1)}>‹</button>
            <span>${count} 项 · 横滑</span>
            <button type="button" aria-label=${label + '下一页'} @click=${(event: Event) => move(event, 1)}>›</button>
        </div>
    </faber-strip>`;
}
