import { LitElement, html, nothing } from 'lit';
import { Unauthorized } from './client';
import type { PartItem } from './client';
import type { Display, ReadingSource } from './feed';
import type { CameraAccess } from './component-context';
import { liveFrames, snapshotFrame } from './camera-stream';
import { CameraPlayer, copyPicture, showSnapshot, supportsLive, UnsupportedLive } from './camera-player';
import { alertCode, alertStatus } from './alert-status';

const icons = {
    refresh: 'M20 11a8 8 0 1 0-2 7 M20 4v7h-7',
    play: 'M6 4v16l14-8z',
    camera: 'M9 4H4v5m11-5h5v5M4 15v5h5m6 0h5v-5',
    page: 'M4 4h16v16H4zM4 9h16',
    theater: 'M3 5h18v14H3zM7 9h10v6H7z',
    policy: 'M5 3v7m0 4v7m7-18v2m0 4v12m7-18v11m0 4v3M2 10h6v4H2zM9 5h6v4H9zM16 14h6v4h-6z',
    awake: 'M3 4h18v13H3zM12 17v4m-5 0h10',
};

function icon(key: keyof typeof icons) {
    return html`<svg aria-hidden="true" viewBox="0 0 24 24" width="18" height="18"
        stroke="currentColor" stroke-width="1.8" fill=${key === 'play' ? 'currentColor' : 'none'}
        stroke-linecap="round" stroke-linejoin="round"><path d=${icons[key]}/></svg>`;
}

const policies = {
    snapshot: '进入时获取一帧',
    refresh: '每 15 秒刷新截图',
    live: '进入时播放实况',
    printing: '打印中播放实况',
} as const;
type Policy = keyof typeof policies;
type Mode = 'snapshot' | 'live';
const policyKey = 'faber.cameraPolicy';
const fullscreenTimeout = 4000;
const immersiveCameras = new Set<CameraPanel>();
const clock = new Intl.DateTimeFormat('zh-CN', { hour: '2-digit', minute: '2-digit', second: '2-digit' });

function savedPolicy(): Policy {
    try {
        const value = localStorage.getItem(policyKey);
        if (value && Object.hasOwn(policies, value)) return value as Policy;
    } catch { /* Browser storage can be unavailable. */ }
    return 'snapshot';
}

export function lensPath(item: PartItem, printer: string, mode: Mode) {
    const lens = /^cameras\/([\w.-]{1,128})$/.exec(item.id)?.[1];
    return lens && item.values[mode + 'Url'] === `/api/v1/printers/${printer}/cameras/${lens}/${mode}` ? lens : undefined;
}

export function currentCamera(display?: Display) {
    const cameras = display?.loss ? undefined : display?.sample?.cameras?.items.filter(item => item.type === 'faber.camera');
    const camera = cameras?.find(item => item.values.current === true)
        ?? cameras?.find(item => item.values.current !== false && item.values.available !== false
            && (item.values.snapshotUrl || item.values.liveUrl));
    return camera?.values.available === false ? undefined : camera;
}

export class CameraPanel extends LitElement {
    static properties = { feed: { attribute: false }, client: { attribute: false }, widget: { type: Boolean } };

    declare feed?: ReadingSource;
    declare client?: CameraAccess;
    declare widget?: boolean;
    onUnauthorized?: () => void;
    #display?: Display;
    #watch?: () => void;
    #policy = savedPolicy();
    #override?: Mode;
    #mode?: Mode;
    #lens?: PartItem;
    #identity?: string;
    #run?: AbortController;
    #timer?: number;
    #resumeMedia = false;
    #player?: CameraPlayer;
    #picture?: string;
    #backup?: string;
    #live = false;
    #notice = '';
    #unsupported = false;
    #overlay = true;
    #full?: 'camera' | 'page' | 'theater';
    #nativeTarget?: Element;
    #fullRequest = 0;
    #hidden = false;
    #hideTimer?: number;
    #lifetime?: AbortController;
    #keepAwake = false;
    #wake?: WakeLockSentinel;
    #pendingWake = false;
    #wakeText = '';

    protected override createRenderRoot() { return this; }

    override connectedCallback() {
        super.connectedCallback();
        const lifetime = this.#lifetime = new AbortController();
        document.addEventListener('visibilitychange', () => this.#visibilityChanged(), { signal: lifetime.signal });
        document.addEventListener('fullscreenchange', () => {
            if (this.#nativeTarget && this.#fullscreenElement() !== this.#nativeTarget) this.#leaveFullscreen();
        }, { signal: lifetime.signal });
        document.addEventListener('keydown', event => {
            if (event.key === 'Escape' && this.#full && !this.#fullscreenElement()) this.#leaveFullscreen();
            else this.#reveal();
        }, { signal: lifetime.signal });
        this.requestUpdate();
    }

    override disconnectedCallback() {
        super.disconnectedCallback();
        this.#lifetime?.abort();
        this.#watch?.();
        this.#watch = undefined;
        this.#display = undefined;
        this.#lens = undefined;
        this.#identity = undefined;
        this.#override = undefined;
        this.#unsupported = false;
        this.#mode = undefined;
        this.#stopMedia(true);
        this.#leaveFullscreen();
        this.#keepAwake = false;
        this.#syncWake();
    }

    protected override updated(changes: Map<PropertyKey, unknown>) {
        if (!this.isConnected) return;
        if (changes.has('feed') || changes.has('client') || !this.#watch) {
            this.#watch?.();
            this.#stopMedia(true);
            this.#identity = undefined;
            this.#mode = undefined;
            this.#display = undefined;
            this.#watch = this.feed?.watch(display => {
                this.#display = display;
                this.#reconcile();
            });
            if (!this.#watch) this.#reconcile();
        }
    }

    #reconcile() {
        const group = this.#display?.sample?.cameras;
        this.#lens = this.client?.ready ? currentCamera(this.#display) : undefined;
        const printer = this.feed?.printerId ?? '';
        const snapshot = this.#lens && lensPath(this.#lens, printer, 'snapshot');
        const live = this.#lens && lensPath(this.#lens, printer, 'live');
        const identity = this.#lens && JSON.stringify([printer, this.#lens.id, snapshot, live, this.#lens.values.resolution]);
        const changed = identity !== this.#identity;
        if (changed) {
            this.#identity = identity;
            this.#override = undefined;
            this.#unsupported = false;
            this.#stopMedia(true);
        }
        if (!identity || (!snapshot && !live)) {
            this.#mode = undefined;
            this.#notice = this.#display?.loss ? '连接中断，画面已清除'
                : group?.coverage === 'unsupported' ? '此设备不支持相机'
                : group ? '当前镜头不可用' : this.#display?.sample ? '此设备暂无可用镜头' : '等待镜头状态';
            this.#keepAwake = false;
            this.#syncWake();
            this.requestUpdate();
            return;
        }
        const phase = this.#display?.sample?.job?.phase;
        const autoLive = this.#policy === 'live' || (this.#policy === 'printing' && phase === 'running');
        const wantsLive = this.#override ? this.#override === 'live' : autoLive;
        const play = live && supportsLive && !this.#unsupported && wantsLive;
        const mode = play ? 'live' : 'snapshot';
        if (changed || mode !== this.#mode) {
            this.#mode = mode;
            this.#start(printer, mode, mode === 'live' ? live : snapshot);
        }
        this.requestUpdate();
    }

    #stopMedia(clear: boolean) {
        window.clearTimeout(this.#timer);
        this.#timer = undefined;
        const video = this.querySelector('video');
        const canvas = this.querySelector('canvas');
        if (!clear && this.#live && video && canvas) this.#savePicture(video, canvas);
        this.#player?.close();
        this.#player = undefined;
        this.#run?.abort();
        this.#run = undefined;
        this.#live = false;
        if (clear) {
            this.#resumeMedia = false;
            this.#picture = undefined;
            this.#backup = undefined;
            if (canvas) canvas.width = 1;
        }
    }

    #savePicture(video: HTMLVideoElement, canvas: HTMLCanvasElement) {
        if (copyPicture(video, canvas)) this.#backup = this.#picture;
        else this.#picture = this.#backup;
    }

    #start(printer: string, mode: Mode, lens?: string, delay = 1000) {
        // A still must not inherit the last live frame or a failed refresh's canvas.
        this.#stopMedia(mode === 'snapshot');
        this.#resumeMedia = false;
        if (!lens || !this.client) {
            this.#notice = mode === 'snapshot' ? '当前镜头未提供截图' : '当前镜头未提供实况';
            this.requestUpdate();
            return;
        }
        if (document.visibilityState !== 'visible') {
            this.#pauseForVisibility();
            return;
        }
        const canvas = this.querySelector('canvas')!;
        const video = this.querySelector('video')!;
        const run = this.#run = new AbortController();
        const failure = new AbortController();
        const signal = AbortSignal.any([run.signal, failure.signal]);
        let deadline: number | undefined;
        let decoding = false;
        let presentedAt = 0;
        let backedUpAt = 0;
        const armDeadline = (ms: number) => {
            window.clearTimeout(deadline);
            deadline = window.setTimeout(() => failure.abort(), ms);
        };
        run.signal.addEventListener('abort', () => window.clearTimeout(deadline), { once: true });
        this.#notice = mode === 'live' ? (delay > 1000 ? '正在恢复实况…' : '正在连接实况…') : '正在获取截图…';
        this.requestUpdate();
        void (async () => {
            try {
                armDeadline(mode === 'live' ? 32000 : 28000);
                const response = await this.client!.camera(printer, lens, mode, signal);
                if (mode === 'snapshot') {
                    const frame = await snapshotFrame(response);
                    decoding = true;
                    armDeadline(10000);
                    await showSnapshot(frame, canvas, signal);
                    if (run !== this.#run) return;
                    this.#picture = frame.observedAt;
                    this.#backup = frame.observedAt;
                    this.#notice = '截图';
                    if (this.#policy === 'refresh')
                        this.#timer = window.setTimeout(() => this.#start(printer, mode, lens), 15000);
                } else {
                    for await (const frame of liveFrames(response)) {
                        signal.throwIfAborted();
                        if (!frame) {
                            if (this.#live) this.#savePicture(video, canvas);
                            this.#live = false;
                            this.#player?.close();
                            this.#player = undefined;
                            this.#notice = '实况中断，等待新画面…';
                            armDeadline(32000);
                            this.requestUpdate();
                            continue;
                        }
                        if (!this.#player && !frame.key) continue;
                        if (!this.#player) {
                            presentedAt = performance.now();
                            this.#player = new CameraPlayer(video, frame, signal, observedAt => {
                                if (signal.aborted) return;
                                presentedAt = performance.now();
                                const update = !this.#live || observedAt.slice(0, 19) !== this.#picture?.slice(0, 19);
                                this.#picture = observedAt;
                                this.#live = true;
                                if (!backedUpAt || presentedAt - backedUpAt >= 1000) {
                                    if (copyPicture(video, canvas)) this.#backup = observedAt;
                                    backedUpAt = presentedAt;
                                }
                                this.#notice = '实况';
                                delay = 1000;
                                if (update) this.requestUpdate();
                            }, () => failure.abort());
                        }
                        if (document.visibilityState === 'visible' && performance.now() - presentedAt > 12000) throw new Error();
                        armDeadline(12000);
                        await this.#player.append(frame);
                    }
                }
            } catch (error) {
                if (run !== this.#run) return;
                if (error instanceof Unauthorized) {
                    this.#stopMedia(true);
                    this.onUnauthorized?.();
                    return;
                }
                this.#stopMedia(false);
                if (error instanceof UnsupportedLive) {
                    this.#unsupported = true;
                    this.#reconcile();
                } else if (mode === 'live') {
                    this.#notice = '实况中断，正在重试…';
                    this.#timer = window.setTimeout(() => this.#start(printer, mode, lens, Math.min(delay * 2, 15000)), delay);
                } else {
                    this.#notice = decoding ? '截图解码失败，请重试' : '截图获取失败';
                    if (this.#policy === 'refresh')
                        this.#timer = window.setTimeout(() => this.#start(printer, mode, lens), 15000);
                }
            } finally {
                window.clearTimeout(deadline);
                if (this.#run === run && mode === 'snapshot') this.#run = undefined;
                this.requestUpdate();
            }
        })();
    }

    #selectMode(mode: Mode) {
        if (mode !== this.#mode) this.#override = mode;
        const printer = this.feed?.printerId ?? '';
        this.#mode = mode;
        this.#start(printer, mode, this.#lens && lensPath(this.#lens, printer, mode));
    }

    #pauseForVisibility() {
        this.#stopMedia(false);
        this.#resumeMedia = true;
        this.#notice = '页面在后台，已暂停取帧';
        this.requestUpdate();
    }

    #visibilityChanged() {
        this.#syncWake();
        if (document.visibilityState !== 'visible') {
            if (this.#run || this.#timer !== undefined) this.#pauseForVisibility();
            return;
        }
        if (this.#resumeMedia && this.#mode && this.#lens && this.feed) {
            const printer = this.feed.printerId;
            this.#start(printer, this.#mode, lensPath(this.#lens, printer, this.#mode));
        }
    }

    #selectPolicy(event: Event) {
        this.#policy = (event.currentTarget as HTMLSelectElement).value as Policy;
        this.#override = undefined;
        this.#mode = undefined;
        try { localStorage.setItem(policyKey, this.#policy); } catch { /* Use the in-memory preference. */ }
        this.#reconcile();
    }

    async #fullscreen(mode: 'camera' | 'page' | 'theater') {
        if (this.#full) {
            this.#leaveFullscreen();
            return;
        }
        const request = ++this.#fullRequest;
        const target = mode === 'page' ? document.body : this;
        this.#full = mode;
        if (mode !== 'theater' && target.requestFullscreen) {
            try {
                await target.requestFullscreen();
                if (!this.isConnected || request !== this.#fullRequest) {
                    if (this.#fullscreenElement() === target) await document.exitFullscreen();
                    return;
                }
                this.#nativeTarget = target;
            } catch { /* Use the viewport when the browser declines fullscreen. */ }
        }
        if (request !== this.#fullRequest) return;
        if (!this.widget && mode !== 'camera') {
            immersiveCameras.add(this);
            document.body.classList.add('camera-immersive');
        }
        this.#reveal();
        await this.updateComplete;
        if (request === this.#fullRequest && mode === 'page') {
            this.querySelector('.camera-exit')?.scrollIntoView({ block: 'nearest' });
        }
    }

    #leaveFullscreen() {
        this.#fullRequest++;
        const target = this.#nativeTarget;
        this.#nativeTarget = undefined;
        if (target && this.#fullscreenElement() === target) void document.exitFullscreen().catch(() => {});
        if (immersiveCameras.delete(this) && !immersiveCameras.size)
            document.body.classList.remove('camera-immersive');
        this.#full = undefined;
        this.#hidden = false;
        window.clearTimeout(this.#hideTimer);
        this.requestUpdate();
    }

    #fullscreenElement() {
        const root = this.getRootNode();
        return root instanceof ShadowRoot ? root.fullscreenElement : document.fullscreenElement;
    }

    #reveal = (event?: Event) => {
        if (!this.#full) return;
        if (event?.target instanceof Element && event.target.closest('.camera-reveal')) return;
        window.clearTimeout(this.#hideTimer);
        this.#hidden = false;
        this.requestUpdate();
        this.#hideTimer = window.setTimeout(() => {
            if (!this.#full || this.querySelector('.camera-controls :focus-visible')) return;
            this.#hidden = true;
            this.requestUpdate();
        }, fullscreenTimeout);
    };

    #toggleWake() {
        this.#keepAwake = !this.#keepAwake;
        this.#syncWake();
    }

    #syncWake() {
        const wanted = this.#keepAwake && this.isConnected && document.visibilityState === 'visible';
        if (!wanted) {
            const lock = this.#wake;
            this.#wake = undefined;
            void lock?.release().catch(() => {});
            this.#wakeText = this.#keepAwake ? '返回页面后尝试恢复常亮' : '';
        } else if (!navigator.wakeLock) {
            this.#wakeText = '浏览器或当前地址不支持常亮，可使用系统的屏幕超时设置';
        } else if (!this.#wake && !this.#pendingWake) {
            this.#pendingWake = true;
            this.#wakeText = '正在申请屏幕常亮…';
            void navigator.wakeLock.request('screen').then(lock => {
                if (!this.#keepAwake || !this.isConnected || document.visibilityState !== 'visible' || lock.released) {
                    void lock.release().catch(() => {});
                    return;
                }
                this.#wake = lock;
                this.#wakeText = '屏幕常亮已启用';
                lock.addEventListener('release', () => {
                    if (this.#wake !== lock) return;
                    this.#wake = undefined;
                    this.#wakeText = '屏幕常亮已释放，可重新开启';
                    this.requestUpdate();
                }, { once: true });
            }, () => {
                if (this.#keepAwake && this.isConnected) this.#wakeText = '无法保持常亮，可使用系统的屏幕超时设置';
            }).finally(() => {
                this.#pendingWake = false;
                this.requestUpdate();
            });
        }
        this.requestUpdate();
    }

    protected override render() {
        if (!this.feed?.topics.includes('printer.cameras')) return nothing;
        const sample = this.#display?.loss ? undefined : this.#display?.sample;
        const progress = sample?.job?.phase === 'idle' ? null : sample?.progress;
        const { active: alerts } = alertStatus(this.#display);
        const printer = this.feed.printerId;
        const snapshot = this.#lens && lensPath(this.#lens, printer, 'snapshot');
        const live = this.#lens && lensPath(this.#lens, printer, 'live');
        return html`
            <section class="camera-panel" aria-label="相机" data-view=${this.#full ?? ''}
                ?data-native=${!!this.#nativeTarget}
                ?data-empty=${!snapshot && !live && !this.#full}
                @pointermove=${this.#reveal} @pointerdown=${this.#reveal} @focusin=${this.#reveal}>
                <div class="camera-stage">
                    <canvas width="1" height="1" ?hidden=${!this.#picture || this.#live} aria-label="最近一帧"></canvas>
                    <video playsinline muted disableRemotePlayback ?data-playing=${this.#live} aria-label="相机实况"></video>
                    <div class="camera-info">
                        <span role="status">${this.#notice || '等待镜头状态'}</span>
                        ${this.#picture ? html`<time datetime=${this.#picture}>${this.#live || this.#notice === '截图' ? '' : '历史画面 · '}
                            ${clock.format(new Date(this.#picture))}</time>` : nothing}
                    </div>
                    ${this.#full && this.#overlay ? html`<div class="camera-overlay">
                        ${progress?.percent == null ? '暂无打印进度' : '进度 ' + progress.percent + '%'}
                        ${progress?.remainingMinutes == null ? nothing : ' · 剩余 ' + progress.remainingMinutes + ' 分钟'}
                        ${alerts.slice(0, 3).map(item => html`<div>告警 ${alertCode(item)}</div>`)}
                        ${alerts.length > 3 ? html`<div>另有 ${alerts.length - 3} 条告警</div>` : nothing}
                    </div>` : nothing}
                </div>
                ${this.#full ? html`<button class="camera-reveal" ?hidden=${!this.#hidden}
                    @click=${() => {
                        this.#reveal();
                        void this.updateComplete.then(() => this.querySelector<HTMLButtonElement>('.camera-exit')?.focus());
                    }}>显示控件</button>` : nothing}
                <div class="camera-controls" ?hidden=${this.#hidden}>
                    ${this.#full ? html`<button class="camera-exit" @click=${this.#leaveFullscreen}>退出全屏</button>` : nothing}
                    ${snapshot ? html`<button class="still" @click=${() => this.#selectMode('snapshot')}>${icon('refresh')}${this.#mode === 'live' ? '返回截图' : '刷新截图'}</button>` : nothing}
                    ${live && this.#mode !== 'live' && supportsLive && !this.#unsupported
                        ? html`<button class="play" @click=${() => this.#selectMode('live')}>${icon('play')}播放实况</button>` : nothing}
                    ${!this.#full && (snapshot || live) ? html`
                        <button class="tool" title="相机全屏" aria-label="相机全屏" @click=${() => this.#fullscreen('camera')}>${icon('camera')}</button>
                        ${this.widget ? nothing : html`
                            <button class="tool" title="页面全屏" aria-label="页面全屏" @click=${() => this.#fullscreen('page')}>${icon('page')}</button>
                            <button class="tool" title="沉浸模式" aria-label="沉浸模式" @click=${() => this.#fullscreen('theater')}>${icon('theater')}</button>`}` : nothing}
                    ${snapshot || live ? html`<label class="policy" title="加载策略">${icon('policy')}<span>加载策略</span><select aria-label="加载策略" .value=${this.#policy} @change=${this.#selectPolicy}>
                        ${Object.entries(policies).map(([value, label]) => html`<option value=${value} ?selected=${value === this.#policy}>${label}</option>`)}
                    </select></label>` : nothing}
                    ${this.#full ? html`<label><input type="checkbox" .checked=${this.#overlay}
                        @change=${(event: Event) => { this.#overlay = (event.target as HTMLInputElement).checked; this.requestUpdate(); }}> 信息叠加</label>` : nothing}
                    ${snapshot || live ? html`<button class="tool" title="屏幕常亮" aria-label="屏幕常亮" aria-pressed=${this.#keepAwake} @click=${this.#toggleWake}>${icon('awake')}</button>` : nothing}
                    ${live && (!supportsLive || this.#unsupported) ? html`<span>此浏览器无法播放该实况，可查看可用截图</span>` : nothing}
                    ${this.#wakeText ? html`<span role="status">${this.#wakeText}</span>` : nothing}
                </div>
            </section>`;
    }
}

customElements.define('faber-camera', CameraPanel);
