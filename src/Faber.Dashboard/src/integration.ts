import { LitElement, css, html, nothing, unsafeCSS } from 'lit';
import { keyed } from 'lit/directives/keyed.js';
import { PrinterContextRequest } from './component-context';
import type { PrinterContext } from './component-context';
import { componentTheme, defineReadingElements, phases, PrinterReadings, ReadingElement, states } from './readings';
import { AlertList } from './alerts';
import { definePartElements } from './parts';
import './camera';
import cameraStyles from './camera.css?inline';
import type { DashboardSession } from './session';

export type { AlertItem, PartGroup, PartItem, PartKind, Printer, Readings } from './client';
export type { CameraAccess, PrinterContext } from './component-context';
export type { Display, DisplayListener, ReadingSource } from './feed';
export type { SessionState } from './session';

type ReceiveSession = (session: DashboardSession | undefined) => void;

class SessionRequest extends Event {
    release?: () => void;

    constructor(readonly receive: ReceiveSession) {
        super('faber-session-context', { bubbles: true, composed: true });
    }
}

class ContextElement extends LitElement {
    static styles = css`:host { display:contents }`;

    protected override render() {
        return html`<slot></slot>`;
    }
}

class Provider extends ContextElement {
    static override properties = { session: { attribute: false } };
    declare session?: DashboardSession;
    #consumers = new Set<ReceiveSession>();

    constructor() {
        super();
        this.addEventListener('faber-session-context', event => {
            if (!(event instanceof SessionRequest)) return;
            event.stopPropagation();
            this.#consumers.add(event.receive);
            event.release = () => { this.#consumers.delete(event.receive); };
            event.receive(this.session);
        });
    }

    protected override updated() {
        for (const receive of this.#consumers) receive(this.session);
    }
}

class PrinterScope extends ContextElement {
    static override properties = {
        printerId: { attribute: 'printer-id' }, session: { attribute: false }, provider: { state: true },
    };
    declare printerId?: string;
    declare session?: DashboardSession;
    declare private provider?: DashboardSession;
    #release?: () => void;
    #context?: PrinterContext;
    #consumers = new Set<PrinterContextRequest['receive']>();

    constructor() {
        super();
        this.addEventListener('faber-printer-context', event => {
            if (!(event instanceof PrinterContextRequest)) return;
            event.stopPropagation();
            this.#consumers.add(event.receive);
            event.release = () => { this.#consumers.delete(event.receive); };
            event.receive(this.#context);
        });
    }

    override connectedCallback() {
        super.connectedCallback();
        const request = new SessionRequest(session => this.provider = session);
        this.dispatchEvent(request);
        this.#release = request.release;
        this.requestUpdate();
    }

    override disconnectedCallback() {
        super.disconnectedCallback();
        this.#release?.();
        this.#release = undefined;
        this.provider = undefined;
        this.#context = undefined;
    }

    protected override updated() {
        const session = this.session ?? this.provider;
        if (this.#context && this.#context.camera === session && this.#context.source.printerId === this.printerId)
            return;
        this.#context = this.printerId && session ? { source: session.source(this.printerId), camera: session } : undefined;
        for (const receive of this.#consumers) receive(this.#context);
    }
}

class ValueReading extends LitElement {
    static properties = { value: {}, unit: {}, label: {} };
    declare value?: string | number | null;
    declare unit?: string;
    declare label?: string;
    static styles = [componentTheme, css`
        :host { display:inline-grid; gap:.2em }
        [part=label] { color:var(--muted) }
        [part=value] { font-variant-numeric:tabular-nums }
    `];

    protected override render() {
        return html`<span part="label"><slot name="label">${this.label}</slot></span>
            <strong part="value">${this.value ?? '—'}${this.value == null ? nothing : this.unit}</strong>`;
    }
}

class Meter extends ReadingElement {
    static override properties = { value: { type: Number }, label: {} };
    declare value?: number | null;
    declare label?: string;
    static styles = [componentTheme, css`
        :host { display:block }
        progress { width:100%; accent-color:var(--accent) }
    `];

    protected override get source() { return this.value === undefined ? super.source : undefined; }

    protected override render() {
        const reading = this.display?.sample;
        const percent = this.value === undefined
            ? (reading?.job?.phase === 'idle' ? null : reading?.progress?.percent) : this.value;
        const value = percent != null && Number.isFinite(percent) ? Math.min(100, Math.max(0, percent)) : null;
        const label = this.label || '打印进度';
        return html`<span part="value">${value == null ? '—' : value + '%'}${this.display?.loss ? ' · 已失效' : ''}</span>
            <progress part="bar" max="100" value=${value ?? 0} aria-label=${label}
                aria-valuetext=${value == null ? '暂无读数' : value + '%'}></progress>`;
    }
}

class StateReading extends ReadingElement {
    static override properties = { value: {}, kind: {} };
    declare value?: string | null;
    declare kind?: 'connection' | 'job';
    static styles = [componentTheme, css`:host { display:inline-block } [part=status] { font-weight:600 }`];

    protected override get source() { return this.value === undefined ? super.source : undefined; }

    protected override render() {
        const job = this.kind === 'job';
        const observed = job ? this.display?.sample?.job?.phase : this.display?.connection;
        const state = this.value === undefined ? observed : this.value;
        return html`<span part="status">${this.display?.loss ? '连接中断'
            : (job ? phases : states)[state ?? ''] ?? '未知'}</span>`;
    }
}

class AlertPanel extends AlertList {
    static styles = [componentTheme, css`
        :host { display:block }
        section { border:1px solid var(--line); padding:var(--faber-space, 1rem); border-radius:var(--faber-radius, 12px) }
        section[data-warning] { background:var(--warning-surface); color:var(--warning-text) }
        h2 { font-size:1.1rem; margin:0 }
        ul { padding-inline-start:1.25em }
        li span { display:block }
    `];

}

class Media extends LitElement {
    static properties = { frame: { attribute: false }, context: { attribute: false }, inherited: { state: true } };
    declare frame?: ImageBitmap | null;
    declare context?: PrinterContext;
    declare private inherited?: PrinterContext;
    #release?: () => void;
    static styles = [componentTheme, unsafeCSS(cameraStyles), css`
        :host { display:block; min-width:0 }
        .camera-panel { background:var(--faber-surface, light-dark(white, #1a2628)) }
        .camera-controls button { border:1px solid var(--line); color:var(--ink);
            background:var(--faber-surface, light-dark(white, #1a2628)); cursor:pointer }
        canvas[part=picture] { display:block; width:100%; height:auto }
    `];

    override connectedCallback() {
        super.connectedCallback();
        const request = new PrinterContextRequest(context => this.inherited = context);
        this.dispatchEvent(request);
        this.#release = request.release;
    }

    override disconnectedCallback() {
        super.disconnectedCallback();
        this.#release?.();
        this.#release = undefined;
        this.inherited = undefined;
        this.#clear();
        if (this.frame !== undefined) this.frame = null;
    }

    #clear() {
        const canvas = this.renderRoot?.querySelector<HTMLCanvasElement>('canvas[part=picture]');
        if (canvas) canvas.width = 1;
        return canvas;
    }

    protected override updated() {
        const canvas = this.#clear();
        if (!canvas || !this.frame?.width || !this.frame.height) return;
        canvas.width = this.frame.width;
        canvas.height = this.frame.height;
        canvas.getContext('2d')?.drawImage(this.frame, 0, 0);
    }

    protected override render() {
        const context = this.context ?? this.inherited;
        if (this.frame === undefined && context)
            return keyed(context, html`<faber-camera widget .client=${context.camera} .feed=${context.source}></faber-camera>`);
        return this.frame?.width ? html`<canvas part="picture" aria-label="宿主画面"></canvas>`
            : html`<slot name="empty"><span role="status">暂无画面</span></slot>`;
    }
}

customElements.define('faber-provider', Provider);
customElements.define('faber-printer', PrinterScope);
defineReadingElements();
definePartElements();
customElements.define('faber-value', ValueReading);
customElements.define('faber-meter', Meter);
customElements.define('faber-state', StateReading);
customElements.define('faber-job', class extends PrinterReadings {});
customElements.define('faber-alert-panel', AlertPanel);
customElements.define('faber-media', Media);
