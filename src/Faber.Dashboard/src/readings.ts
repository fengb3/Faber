import { LitElement, css, html, svg } from 'lit';
import type { FaberClient, Readings } from './client';

export interface Feed {
    client: FaberClient;
    printerId: string;
    topics: string[];
}

abstract class ReadingElement extends LitElement {
    static properties = { feed: { attribute: false }, readings: { state: true } };
    declare feed?: Feed;
    declare protected readings?: Readings;
    #release?: () => void;

    override connectedCallback() {
        super.connectedCallback();
        if (this.hasUpdated) this.#attach();
    }

    override disconnectedCallback() {
        super.disconnectedCallback();
        this.#release?.();
        this.#release = undefined;
        this.readings = undefined;
    }

    protected override willUpdate(changes: Map<PropertyKey, unknown>) {
        if (changes.has('feed')) this.#attach();
    }

    #attach() {
        if (!this.isConnected) return;
        this.#release?.();
        this.#release = undefined;
        this.readings = undefined;
        const feed = this.feed;
        if (feed?.topics.length && feed.client.ready) {
            this.#release = feed.client.subscribe(feed.printerId, feed.topics, data => this.readings = data);
        }
    }

    protected get percent() {
        return this.readings?.progress?.percent;
    }

    protected get label() {
        if (!this.feed?.topics.includes('printer.progress')) return '不支持进度';
        if (!this.readings) return '等待读数';
        return this.percent == null ? '暂无读数' : '打印进度';
    }
}

class ProgressDial extends ReadingElement {
    static styles = css`
        :host { display:grid; place-items:center; width:min(72%, 280px); aspect-ratio:1 }
        svg, div { grid-area:1 / 1; width:100%; text-align:center }
        svg { transform:rotate(-90deg); fill:none; stroke:var(--track); stroke-width:8 }
        .arc { stroke:var(--accent); stroke-linecap:round }
        strong { display:block; font:600 clamp(2.8rem, 6vw, 4.3rem) system-ui; letter-spacing:-.06em }
        small { font-size:.48em; margin-left:4px }
        span { font-size:.9rem; color:var(--muted) }
    `;

    protected override render() {
        return html`
            <svg part="dial" viewBox="0 0 216 216" aria-hidden="true">
                <circle cx="108" cy="108" r="104" stroke-width="4" pathLength="300" stroke-dasharray="1 4"/>
                <circle cx="108" cy="108" r="89"/>
                ${this.percent ? svg`<circle class="arc" cx="108" cy="108" r="89" pathLength="100"
                    stroke-dasharray=${this.percent + ' 100'} />` : null}
            </svg>
            <div><strong part="value">${this.percent == null ? '—' : html`${this.percent}<small>%</small>`}</strong>
                <span>${this.label}</span></div>`;
    }
}

const states: Record<string, string> = {
    online: '在线', offline: '离线', unknown: '待确认', unconfigured: '未配置',
    reconnecting: '重新连接中', error: '连接异常',
};

class PrinterReadings extends ReadingElement {
    static styles = css`
        :host { display:block }
        dl { margin:0 }
        div { display:flex; justify-content:space-between; gap:1em; padding:1.2em 0; border-top:1px solid var(--line) }
        dt { color:var(--muted) }
        dd { margin:0; text-align:right; font-variant-numeric:tabular-nums; font-weight:600 }
        .online { color:var(--accent) }
    `;

    protected override render() {
        const state = this.readings?.connection?.state;
        const time = this.readings?.progress?.observedAt;
        return html`<dl part="list">
            ${this.feed?.topics.includes('printer.connection') ? html`
                <div><dt>打印机连接</dt><dd class=${state}> ${states[state ?? ''] ?? '—'}</dd></div>` : null}
            <div><dt>打印进度</dt><dd>${this.percent == null ? this.label : this.percent + '%'}</dd></div>
            <div><dt>进度采样时间</dt><dd>${time ? new Date(time).toLocaleString('zh-CN', { hour12: false }) : '—'}</dd></div>
        </dl>`;
    }
}

customElements.define('faber-progress', ProgressDial);
customElements.define('faber-readings', PrinterReadings);
