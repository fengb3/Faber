import { html, nothing } from 'lit';
import { repeat } from 'lit/directives/repeat.js';
import { alertCode, alertLabel, alertStatus } from './alert-status';
import { ReadingElement, time } from './readings';

export class AlertList extends ReadingElement {
    protected override render() {
        if (!this.shows('alert')) return nothing;
        const status = alertStatus(this.display);
        if (!status.active.length) return nothing;
        return html`<section class="alert-panel" aria-label="当前告警" data-warning>
            <h2>当前告警</h2>
            <div aria-live="polite">${alertLabel(status)}</div>
            <ul>${repeat(status.active, item => item.alertId, item => html`
                <li><strong>${alertCode(item)}</strong>
                    <span>观测时间 ${time(item.observedAt)}</span></li>`)}</ul>
        </section>`;
    }
}

customElements.define('faber-alerts', class extends AlertList {
    protected override createRenderRoot() { return this; }
});
