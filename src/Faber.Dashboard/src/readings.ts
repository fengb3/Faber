import { LitElement, css, html, svg } from 'lit';
import type { PropertyDeclarations } from 'lit';
import type { Printer, Readings } from './client';
import { alertLabel, alertStatus } from './alert-status';
import { PrinterContextRequest } from './component-context';
import type { Display, ReadingSource } from './feed';

export const componentTheme = css`
    :host {
        --ink: var(--faber-text, light-dark(#152e30, #e4f1ef));
        --muted: var(--faber-muted, light-dark(#51686b, #adbfbe));
        --accent: var(--faber-accent, light-dark(#007964, #79e1ca));
        --track: var(--faber-track, light-dark(#b3d8d1, #3a6562));
        --line: var(--faber-border, light-dark(#dce7e6, #3c5052));
        --warning-text: light-dark(#783604, #ffd496);
        --warning-surface: light-dark(#fff3df, #422a18);
        color: var(--ink);
        font-family: var(--faber-font, system-ui, sans-serif);
    }
`;

export abstract class ReadingElement extends LitElement {
    static properties: PropertyDeclarations = { feed: { attribute: false }, sample: { attribute: false },
        display: { state: true }, contextualSource: { state: true } };
    declare feed?: ReadingSource;
    declare sample?: Readings | null;
    declare protected contextualSource?: ReadingSource;
    declare protected display?: Display;
    #release?: () => void;
    #releaseContext?: () => void;
    #active?: ReadingSource;

    override connectedCallback() {
        super.connectedCallback();
        const request = new PrinterContextRequest(context => this.contextualSource = context?.source);
        this.dispatchEvent(request);
        this.#releaseContext = request.release;
        if (this.hasUpdated) this.#attach();
    }

    override disconnectedCallback() {
        super.disconnectedCallback();
        this.#release?.();
        this.#release = undefined;
        this.#active = undefined;
        this.#releaseContext?.();
        this.#releaseContext = undefined;
        this.contextualSource = undefined;
        this.display = undefined;
    }

    protected override willUpdate(changes: Map<PropertyKey, unknown>) {
        if (changes.has('sample') && this.sample === undefined && !this.#active) this.display = undefined;
        this.#attach();
    }

    protected get source() {
        return this.feed ?? this.contextualSource;
    }

    protected shows(topic: keyof Readings) {
        return this.sample !== undefined ? !!this.sample && Object.hasOwn(this.sample, topic)
            : this.source?.topics.includes('printer.' + topic);
    }

    #attach() {
        if (!this.isConnected) return;
        const source = this.sample === undefined ? this.source : undefined;
        if (source !== this.#active) {
            this.#release?.();
            this.display = undefined;
            this.#active = source;
            this.#release = source?.watch(value => this.display = value);
        }
        if (this.sample !== undefined && (this.display?.sample !== this.sample || this.display?.loss))
            this.display = this.sample ? { sample: this.sample, connection: this.sample.connection?.state } : undefined;
    }
}

abstract class TaskReading extends ReadingElement {
    protected get progress() {
        const sample = this.display?.sample;
        return sample?.job?.phase === 'idle' ? null : sample?.progress;
    }

    protected get percent() {
        return this.progress?.percent;
    }

    protected get label() {
        if (this.display?.loss) return this.stale ? '读数已失效' : '暂无读数';
        if (this.display?.sample?.job?.phase === 'idle') return '空闲';
        if (!this.shows('progress')) return '不支持进度';
        if (!this.display?.sample || this.display.connection === 'unknown') return '等待读数';
        return this.percent == null ? '暂无读数' : '打印进度';
    }

    protected get stale() {
        const sample = this.display?.sample;
        return !!(this.display?.loss && (sample?.progress || sample?.job));
    }
}

class ProgressDial extends TaskReading {
    static override properties = { value: { type: Number } };
    declare value?: number | null;

    protected override get percent() {
        if (this.value === undefined) return super.percent;
        return this.value != null && Number.isFinite(this.value) ? Math.min(100, Math.max(0, this.value)) : null;
    }

    protected override get label() {
        return this.value === undefined ? super.label : this.percent == null ? '暂无读数' : '打印进度';
    }

    protected override get stale() {
        return this.value === undefined && super.stale;
    }

    protected override get source() {
        return this.value === undefined ? super.source : undefined;
    }

    static styles = [componentTheme, css`
        :host { display:grid; place-items:center; width:min(72%, 280px); aspect-ratio:1 }
        svg, div { grid-area:1 / 1; width:100%; text-align:center }
        svg { transform:rotate(-90deg); fill:none; stroke:var(--track); stroke-width:8 }
        .arc { stroke:var(--accent); stroke-linecap:round }
        strong { display:block; font:600 clamp(2.8rem, 6vw, 4.3rem) var(--faber-font, system-ui, sans-serif); letter-spacing:-.06em }
        small { font-size:.48em; margin-left:4px }
        span { font-size:.9rem; color:var(--muted) }
        :host([compact]) { width:100%; container-type:inline-size }
        :host([compact]) circle:first-child { display:none }
        :host([compact]) svg { stroke-width:16 }
        :host([compact]) strong { font-size:26cqi; font-weight:700 }
        :host([compact]) small { font-size:.75em; margin-left:.04em }
        :host([compact]) span { display:block; font-size:min(.8rem, 13cqi); line-height:1.2; overflow-wrap:anywhere }
        :host([compact]) span.normal { position:absolute; width:1px; height:1px; overflow:hidden; clip-path:inset(50%) }
        .stale { opacity:.55 }
        .stale + div strong { opacity:.65 }
        .stale + div span { color:var(--warning-text); font-weight:600 }
    `];

    protected override render() {
        return html`
            <svg part="dial" class=${this.stale ? 'stale' : ''} viewBox="0 0 216 216" aria-hidden="true">
                <circle cx="108" cy="108" r="104" stroke-width="4" pathLength="300" stroke-dasharray="1 4"/>
                <circle cx="108" cy="108" r="89"/>
                ${this.percent ? svg`<circle class="arc" cx="108" cy="108" r="89" pathLength="100"
                    stroke-dasharray=${this.percent + ' 100'} />` : null}
            </svg>
            <div><strong part="value">${this.percent == null ? '—' : html`${this.percent}<small>%</small>`}</strong>
                <span class=${this.percent != null && !this.stale ? 'normal' : ''}>${this.label}</span></div>`;
    }
}

export const states: Record<string, string> = {
    online: '在线', offline: '离线', unknown: '待确认', unconfigured: '未配置',
    reconnecting: '重新连接中', error: '连接异常',
};

export const phases: Record<string, string> = {
    idle: '空闲', preparing: '准备中', running: '打印中', paused: '已暂停', ended: '已结束',
};

const results: Record<string, string> = {
    completed: '已完成', terminated: '已终止', failed: '打印失败', endedUnknown: '结束原因未知',
};

export function time(value?: string | null) {
    return value ? new Date(value).toLocaleString('zh-CN', { hour12: false }) : '未知';
}

function row(label: string, value: unknown, kind = '') {
    return html`<div class=${kind}><dt>${label}</dt><dd>${value ?? '未知'}</dd></div>`;
}

export class PrinterReadings extends TaskReading {
    static override properties = { device: { attribute: false } };
    declare device?: Printer;

    static styles = [componentTheme, css`
        :host { display:block }
        dl { margin:0 }
        div { display:flex; justify-content:space-between; gap:1em; padding:.58em 0; border-top:1px solid var(--line) }
        dt { color:var(--muted); flex:none }
        dd { margin:0; text-align:right; font-variant-numeric:tabular-nums; font-weight:600; overflow-wrap:anywhere }
        .online { color:var(--accent) }
        p { margin:0 0 12px; padding:10px 14px; border-radius:8px; background:var(--warning-surface); color:var(--warning-text) }
        .stale { opacity:.65 }
        summary { cursor:pointer; color:var(--accent); padding:.6em 0; font-weight:600 }
        summary:focus-visible { outline:3px solid var(--faber-focus); outline-offset:3px }
        details { border-top:1px solid var(--line) }
        footer { font-size:.82rem; color:var(--muted); margin-top:.6em; font-variant-numeric:tabular-nums }
        @media (max-width:760px) { div { padding:.42em 0 } }
        :host([compact]) { min-width:0; line-height:1.4; font-size:.9rem; overflow-wrap:anywhere }
        .metrics { display:flex; flex-wrap:wrap; align-items:center; gap:.25rem .9rem }
        .metrics div { border:0; padding:0; gap:.35em; min-width:0; flex-wrap:wrap }
        .metrics .phase { order:-1; color:var(--accent) }
        .metrics .name { flex-basis:100%; font-size:clamp(1.1rem,1.6vw,1.55rem); line-height:1.25 }
        .metrics .name dd { text-align:start; overflow:hidden; white-space:nowrap; text-overflow:ellipsis }
        section:has(details[open]) .name dd { white-space:normal }
        .metrics .name dt, .metrics .phase dt, .metrics .percent, :host([compact]) > dl {
            position:absolute; width:1px; height:1px; overflow:hidden; clip-path:inset(50%) }
        :host([compact]) details { border:0 }
        :host([compact]) summary { padding:.25rem 0 0; color:var(--muted); font-size:.85rem }
        :host([compact]) details div { padding:.25em 0; flex-wrap:wrap; gap:.35rem }
        :host([compact]) footer { text-align:left }
    `];

    protected override render() {
        const { connection, loss, sample } = this.display ?? {};
        const job = sample?.job;
        const idle = job?.phase === 'idle';
        const progress = this.progress;
        const skips = job?.skippedObjectIds;
        const message = loss === 'service' ? '服务连接中断，正在重连。' : '打印机连接中断。';
        const observed = html`<footer part="observed">
            ${job ? html`任务观测于 ${time(job.observedAt)}<br>` : null}
            ${progress ? html`进度观测于 ${time(progress.observedAt)}` : null}
        </footer>`;
        const compact = this.hasAttribute('compact');
        return html`
            ${loss ? html`<p role="status">${message}${this.stale ? '以下读数已失效。' : ''}</p>` : null}
            <dl part="list">
                ${this.shows('connection') ? html`
                    <div><dt>打印机连接</dt><dd class=${connection ?? ''}>${states[connection ?? ''] ?? '未知'}</dd></div>` : null}
            </dl>
            <section class=${this.stale ? 'stale' : ''}>
                <dl class=${compact ? 'metrics' : ''}>
                    ${!idle && this.shows('job') ? row('任务名称', job?.jobName, 'name') : null}
                    ${this.shows('job') ? row('打印阶段', phases[job?.phase ?? ''] ?? '未知', 'phase') : null}
                    ${job?.phase === 'ended' ? row('结束结果', results[job.result ?? ''] ?? '待确认') : null}
                    ${!idle && this.shows('progress') ? html`
                        ${row('打印进度', this.percent == null ? this.label : this.percent + '%', 'percent')}
                        ${row('层数', (progress?.layer ?? '未知') + ' / ' + (progress?.totalLayers ?? '未知'))}
                        ${row('预计剩余', progress?.remainingMinutes == null ? null : progress.remainingMinutes + ' 分钟')}` : null}
                </dl>
                ${(job && !idle) || this.device ? html`<details>
                    <summary>任务详情</summary>
                    <dl>
                        ${this.device ? html`
                            ${row('打印机', this.device.name)}
                            ${row('连接方式', this.device.driver + ' · ' + this.device.via)}` : null}
                        ${this.device && this.shows('alert') ? html`
                            ${row('告警状态', alertLabel(alertStatus(this.display)))}
                            ${sample?.alert?.sources.map(source => row(source.source,
                                (loss ? '已失效' : source.coverage === 'complete' ? '已上报' : '待核实')
                                + ' · ' + time(source.observedAt)))}
                        ` : null}
                        ${job && !idle ? html`
                            ${row('设备原始状态', job.state)}
                            ${row('盘号', job.plate)}
                            ${row('已跳打印件', skips ? skips.join('、') || '无' : null)}
                            ${row('错误码', job.errorCode)}
                            ${job.phase === 'ended' ? row('结束时间', time(job.endedAt)) : null}
                        ` : null}
                    </dl>
                    ${compact ? observed : null}
                </details>` : null}
            </section>
            ${compact ? null : observed}`;
    }
}

export function defineReadingElements() {
    customElements.define('faber-progress', ProgressDial);
    customElements.define('faber-readings', PrinterReadings);
}
