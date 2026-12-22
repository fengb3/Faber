import { html, nothing } from 'lit';
import { repeat } from 'lit/directives/repeat.js';
import type { Display } from './feed';
import { ReadingElement, time } from './readings';

export function alertStatus(display?: Display) {
    const sources = display?.loss ? undefined : display?.sample?.alert?.sources;
    const active = [...new Map((sources ?? []).flatMap(source => source.active.map(item => [
        item.alertId, { ...item, source: source.source, observedAt: item.observedAt ?? source.observedAt },
    ] as const))).values()];
    const partial = !!sources?.some(source => source.coverage !== 'complete') || active.some(item => !item.confirmed);
    return { active, partial, known: !!sources?.length };
}

export function alertLabel({ active, partial, known }: ReturnType<typeof alertStatus>) {
    if (active.length) return active.length + ' 条当前告警' + (partial ? ' · 待核实' : '');
    return partial ? '告警待核实' : known ? '无当前告警' : '告警状态未知';
}

export class AlertList extends ReadingElement {
    protected override render() {
        if (!this.shows('alert')) return nothing;
        const status = alertStatus(this.display);
        return html`<section class="alert-panel" aria-label="当前告警" ?data-warning=${status.active.length || status.partial}>
            <h2>当前告警</h2>
            <div aria-live="polite">${alertLabel(status)}</div>
            ${status.active.length ? html`<ul>${repeat(status.active, item => item.alertId, item => html`
                <li><strong>${item.source} · ${item.code}</strong>
                    ${item.confirmed ? nothing : ' · 待核实'}
                    <span>观测时间 ${time(item.observedAt)}</span></li>`)}</ul>` : nothing}
        </section>`;
    }
}

customElements.define('faber-alerts', class extends AlertList {
    protected override createRenderRoot() { return this; }
});
