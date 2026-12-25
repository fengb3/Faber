import { html, nothing } from 'lit';
import { alertLabel, alertStatus } from './alert-status';
import { currentCamera, lensPath } from './camera';
import { showSnapshot } from './camera-player';
import { snapshotFrame } from './camera-stream';
import { Unauthorized } from './client';
import type { FaberClient } from './client';
import { phases, ReadingElement, states, time } from './readings';

class OverviewCard extends ReadingElement {
    static properties = { ...ReadingElement.properties, client: { attribute: false },
        printerName: {}, picture: { state: true }, snapshotStatus: { state: true } };
    declare client: FaberClient;
    declare printerName: string;
    declare private picture?: string;
    declare private snapshotStatus?: string;
    onUnauthorized?: () => void;
    onOpen?: () => void;
    #identity?: string;
    #run?: AbortController;

    protected override createRenderRoot() { return this; }

    override disconnectedCallback() {
        super.disconnectedCallback();
        this.#run?.abort();
        this.#identity = undefined;
        this.picture = undefined;
        this.snapshotStatus = undefined;
    }

    protected override updated() {
        if (!this.isConnected) return;
        const id = this.feed?.printerId;
        const camera = currentCamera(this.display);
        const lens = id && camera && lensPath(camera, id, 'snapshot');
        const identity = this.client.ready && lens ? JSON.stringify([id, lens, camera?.values.resolution]) : undefined;
        if (identity === this.#identity) return;
        this.#identity = identity;
        this.#run?.abort();
        this.picture = undefined;
        const canvas = this.querySelector('canvas')!;
        canvas.width = 1;
        this.snapshotStatus = lens ? '正在获取截图…' : undefined;
        if (id && lens && identity) void this.#snapshot(id, lens, canvas);
    }

    async #snapshot(id: string, lens: string, canvas: HTMLCanvasElement) {
        const run = this.#run = new AbortController();
        const signal = AbortSignal.any([run.signal, AbortSignal.timeout(35000)]);
        try {
            const response = await this.client.camera(id, lens, 'snapshot', signal);
            const frame = await snapshotFrame(response);
            await showSnapshot(frame, canvas, signal);
            if (run.signal.aborted) return;
            this.picture = frame.observedAt;
            this.snapshotStatus = undefined;
        } catch (error) {
            if (run.signal.aborted) return;
            if (error instanceof Unauthorized) this.onUnauthorized?.();
            else this.snapshotStatus = '截图暂不可用';
        }
    }

    protected override render() {
        const { connection, loss, sample, removed } = this.display ?? {};
        const job = loss ? undefined : sample?.job;
        const progress = loss || job?.phase === 'idle' ? undefined : sample?.progress;
        const status = alertStatus(this.display);
        return html`<article class="overview-card">
            <h2>${this.printerName}</h2>
            <div>${removed ? '已移除' : loss === 'service' ? '服务连接中断' : states[connection ?? 'unknown'] ?? '待确认'}</div>
            <div>${phases[job?.phase ?? ''] ?? '任务状态未知'}${progress?.percent == null ? '' : ' · ' + progress.percent + '%'}</div>
            ${progress?.remainingMinutes == null ? nothing : html`<div>剩余 ${progress.remainingMinutes} 分钟</div>`}
            <div class="overview-alert" ?data-warning=${status.active.length}>${alertLabel(status)}</div>
            <canvas width="1" height="1" ?hidden=${!this.picture || !!loss || !!removed} aria-label="相机截图"></canvas>
            ${this.picture && !loss && !removed ? html`<time datetime=${this.picture}>截图 ${time(this.picture)}</time>`
                : this.snapshotStatus && !loss && !removed ? html`<small>${this.snapshotStatus}</small>` : nothing}
            <button ?disabled=${removed} @click=${() => this.onOpen?.()} aria-label=${'查看 ' + this.printerName}>查看详情</button>
        </article>`;
    }
}

customElements.define('faber-overview-card', OverviewCard);
