import { html, render } from 'lit';
import { FaberClient, pair, Unauthorized } from './client';
import { Feed } from './feed';
import './readings';
import './parts';
import './camera';
import { partKinds } from './parts-model';
import { printer } from './printer';

const storageKey = 'faber.accessToken';
const root = document.querySelector<HTMLElement>('faber-dashboard')!;
let token = savedToken();
let client: FaberClient | undefined;
let feed: Feed | undefined;
let request: AbortController | undefined;
let retry: number | undefined;
let selectedId: string | undefined;

function savedToken() {
    try {
        return localStorage.getItem(storageKey);
    } catch {
        return null;
    }
}

function remember(value: string | null) {
    try {
        if (value) localStorage.setItem(storageKey, value);
        else if (savedToken() === token) localStorage.removeItem(storageKey);
    } catch {
        // With browser storage disabled the grant is limited to this tab's lifetime.
    }
    token = value;
}

function stop(preserve = false) {
    window.clearTimeout(retry);
    retry = undefined;
    request?.abort();
    request = undefined;
    if (!preserve) {
        feed?.retire();
        feed = undefined;
        render(null, root);
    }
    client?.close();
    client = undefined;
}

function pairing(message = '') {
    render(html`
        <section class="panel">
            <div class="canvas">${printer}</div>
            <form @submit=${submit} autocomplete="off">
                <h1>配对浏览器</h1>
                <p>在运行 Faber 的电脑上执行以下命令，获取五分钟内有效的一次性配对码。</p>
                <code>faber serve pair --client-name web</code>
                <label for="code">配对码</label>
                <input id="code" type="password" autocomplete="off" placeholder="输入 16 位配对码"
                    required pattern="[0-9a-fA-F]{16}" maxlength="16" autocapitalize="off" spellcheck="false">
                ${message ? html`<p role="alert">${message}</p>` : null}
                <button>配对并查看 <span aria-hidden="true">→</span></button>
                <small>此浏览器将保存授权。仅在可信设备和网络上配对。</small>
            </form>
        </section>`, root);
}

async function submit(event: SubmitEvent) {
    event.preventDefault();
    if (request) return;
    const form = event.currentTarget as HTMLFormElement;
    const input = form.querySelector('input')!;
    const button = form.querySelector('button')!;
    button.disabled = true;
    const pending = request = new AbortController();
    const code = input.value.toUpperCase();
    input.value = '';
    try {
        const grant = await pair(code, pending.signal);
        if (pending.signal.aborted) return;
        remember(grant);
        start();
    } catch (error) {
        if (pending.signal.aborted) return;
        button.disabled = false;
        request = undefined;
        pairing(error instanceof Unauthorized ? '配对码无效或已过期，请重新获取。'
            : error instanceof RangeError ? '尝试次数过多，请稍后再试。' : '无法连接服务，请检查网络后重试。');
        input.focus();
    }
}

function notice(title: string, content: unknown) {
    render(html`<section class="panel">
        <div class="canvas">${printer}</div>
        <article><h1>${title}</h1>${content}<button @click=${() => start()}>重新加载</button></article>
    </section>`, root);
}

function disconnected(current: FaberClient, delay: number) {
    if (current !== client) return;
    stop(!!feed?.topics.length);
    if (!feed) notice('服务连接中断', html`<p>正在尝试重新连接，请检查网络和 Faber 服务。</p>`);
    retry = window.setTimeout(() => start(Math.min(delay * 2, 15000)), delay);
}

function revoked(current: FaberClient) {
    if (current !== client) return;
    stop();
    selectedId = undefined;
    remember(null);
    pairing('授权已失效，请重新配对。');
}

async function start(retryDelay?: number) {
    stop(retryDelay !== undefined);
    const delay = retryDelay ?? 500;
    if (!token) return pairing();
    const current = client = new FaberClient(token);
    if (!feed) render(html`<p role="status">正在连接 Faber…</p>`, root);
    try {
        const printers = await current.printers();
        const device = printers.find(item => item.id === selectedId) ?? printers[0];
        const supported = device ? await current.topics(device.id) : [];
        const topics = ['printer.progress', 'printer.connection', 'printer.job',
            ...partKinds.map(kind => 'printer.' + kind)].filter(t => supported.includes(t));
        if (supported.includes('printer.cameras')) {
            topics.push('printer.cameras');
            if (supported.includes('printer.alert')) topics.push('printer.alert');
        }
        if (current !== client) return;
        current.connect(() => {
            if (!device) {
                feed?.retire();
                feed = undefined;
                selectedId = undefined;
                notice('尚未登记打印机', html`<p>在运行服务的电脑上查看登记命令，完成登记后重新加载。</p>
                    <code>faber printer register --help</code>`);
                return;
            }
            selectedId = device.id;
            if (feed?.printerId === device.id && feed.topics.join() === topics.join()) {
                feed.reconnect(current);
            } else {
                feed?.retire();
                feed = new Feed(current, device.id, topics);
            }
            render(html`${printers.length > 1 ? html`<label class="printer-select">打印机
                <select @change=${(event: Event) => {
                    selectedId = (event.currentTarget as HTMLSelectElement).value;
                    start();
                }}>
                    ${printers.map(item => html`<option value=${item.id} .selected=${item.id === device.id}>${item.name}</option>`)}
                </select>
            </label>` : null}
            <section class="panel detail">
                <div class="canvas"><faber-progress .feed=${feed}></faber-progress></div>
                <article>
                    <div class="badge">${device.driver} · ${device.via}</div>
                    <h1>${device.name}</h1>
                    <faber-readings .feed=${feed}></faber-readings>
                </article>
            </section>
            <faber-parts class="parts-panel" .feed=${feed}></faber-parts>
            ${topics.includes('printer.cameras') ? html`<faber-camera .feed=${feed} .client=${current}
                .onUnauthorized=${() => revoked(current)}></faber-camera>` : null}`, root);
        }, () => disconnected(current, delay));
    } catch (error) {
        if (current !== client) return;
        if (error instanceof Unauthorized) {
            revoked(current);
        } else {
            disconnected(current, delay);
        }
    }
}

window.addEventListener('offline', () => {
    if (client) disconnected(client, 500);
});
window.addEventListener('online', () => {
    if (retry !== undefined) start(500);
});
window.addEventListener('pagehide', () => stop());
window.addEventListener('pageshow', event => {
    if (event.persisted) {
        token = savedToken();
        start();
    }
});
window.addEventListener('storage', event => {
    if (event.key === storageKey || event.key === null) {
        token = savedToken();
        start();
    }
});
start();
