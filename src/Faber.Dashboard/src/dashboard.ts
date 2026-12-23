import { html, render } from 'lit';
import { repeat } from 'lit/directives/repeat.js';
import { FaberClient, pair, Unauthorized } from './client';
import type { Printer } from './client';
import { alertStatus } from './alerts';
import { Feed } from './feed';
import { defineReadingElements, ReadingElement, states } from './readings';
import { definePartElements } from './parts';
import './camera';
import './overview';
import './appearance';
import { partKinds } from './parts-model';
import { printer } from './printer';

const storageKey = 'faber.accessToken';
customElements.define('faber-connection', class extends ReadingElement {
    protected override createRenderRoot() { return this; }
    protected override render() {
        const state = this.display?.connection ?? 'unknown';
        return html`<span class=${state === 'online' ? 'online' : ''}>${states[state] ?? '待确认'}</span>`;
    }
});
defineReadingElements();
definePartElements();
const pageKey = 'faber.lastPage';
const homeTitle = 'Faber · 打印监看';
const icon = document.querySelector<HTMLLinkElement>('link[rel=icon]')!;
const normalIcon = 'data:image/svg+xml,' + encodeURIComponent(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><rect width="32" height="32" rx="7" fill="#007964"/><path fill="white" d="M8 8h16v4H12v3h8v4h-8v5H8z"/></svg>');
const alertIcon = 'data:image/svg+xml,' + encodeURIComponent(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><path fill="#ac3e0d" d="M16 2 31 29H1z"/><path stroke="white" stroke-width="3" d="M16 11v8m0 3v3"/></svg>');
const overviewTopics = ['printer.connection', 'printer.progress', 'printer.job', 'printer.alert', 'printer.cameras'];
const root = document.querySelector<HTMLElement>('faber-dashboard')!;
const tools = document.querySelector<HTMLElement>('#device-tools')!;
const embedded = location.pathname === '/embed';
if (embedded) document.body.classList.add('dashboard-embed');
let token = savedToken();
let client: FaberClient | undefined;
let feed: Feed | undefined;
let request: AbortController | undefined;
let retry: number | undefined;
let selection = savedPage();
let roster: Printer[] = [];
let registryTimer: number | undefined;
let refreshPending: FaberClient | undefined;
const overview = new Map<string, Feed>();
let cardTopics: string[] | undefined;
const titles = new Map<string, ReturnType<typeof alertStatus>>();

function savedPage() {
    try {
        return localStorage.getItem(pageKey) ?? undefined;
    } catch {
        return undefined;
    }
}

function rememberPage(page: string) {
    selection = page;
    try {
        localStorage.setItem(pageKey, page);
    } catch {
        // Navigation remains available to the current tab.
    }
}

function tab(title = homeTitle, count = 0, partial = false) {
    const text = count ? '⚠ ' + count + ' 条告警 · ' + title : partial ? '⚠ 告警待核实 · ' + title : title;
    if (document.title !== text) document.title = text;
    const favicon = count || partial ? alertIcon : normalIcon;
    if (icon.getAttribute('href') !== favicon) icon.setAttribute('href', favicon);
}

function updateTab() {
    const values = [...titles.values()];
    const count = values.reduce((total, value) => total + value.active.length, 0);
    const device = roster.find(item => item.id === selection);
    const label = device?.name ?? (overview.size ? '多机概览' : '');
    tab(label ? label + ' · Faber' : homeTitle, count, values.some(value => value.partial));
}

function watchTitle(next: Feed) {
    next.watch(display => {
        titles.set(next.printerId, alertStatus(display));
        updateTab();
        if (display.removed && client?.ready) void refreshRegistry(client);
    });
}

function savedToken() {
    if (embedded) return null;
    try {
        return localStorage.getItem(storageKey);
    } catch {
        return null;
    }
}

function remember(value: string | null) {
    if (embedded) {
        token = value;
        return;
    }
    try {
        if (value) localStorage.setItem(storageKey, value);
        else if (savedToken() === token) localStorage.removeItem(storageKey);
    } catch {
        // With browser storage disabled the grant is limited to this tab's lifetime.
    }
    token = value;
}

function stop(preserve = false) {
    window.clearInterval(registryTimer);
    window.clearTimeout(retry);
    retry = undefined;
    request?.abort();
    request = undefined;
    if (!preserve) {
        feed?.retire();
        feed = undefined;
        clearOverview();
        titles.clear();
        roster = [];
        tab();
        render(null, tools);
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
                <small>${embedded ? '授权只保留在当前嵌入页。' : '此浏览器将保存授权。'}仅在可信设备和网络上配对。</small>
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
    stop(!!feed || !!overview.size);
    if (!feed && !overview.size) notice('服务连接中断', html`<p>正在尝试重新连接，请检查网络和 Faber 服务。</p>`);
    retry = window.setTimeout(() => start(Math.min(delay * 2, 15000)), delay);
}

function revoked(current: FaberClient) {
    if (current !== client) return;
    stop();
    remember(null);
    pairing('授权已失效，请重新配对。');
}

function navigate(page: string) {
    rememberPage(page);
    start();
}

function clearOverview() {
    for (const [id, card] of overview) {
        card.retire();
        titles.delete(id);
    }
    overview.clear();
    cardTopics = undefined;
}

function syncOverview(current: FaberClient, topics: string[], reconnect = false) {
    const ids = new Set(roster.map(item => item.id));
    for (const id of ids) {
        const card = overview.get(id);
        if (card) {
            if (reconnect) card.reconnect(current);
        } else {
            const next = new Feed(current, id, topics, true, !embedded);
            overview.set(id, next);
            watchTitle(next);
        }
    }
    for (const [id, card] of overview) {
        if (ids.has(id)) continue;
        card.retire();
        overview.delete(id);
        titles.delete(id);
    }
}

function renderPage(current: FaberClient) {
    const device = roster.find(item => item.id === selection);
    updateTab();
    render(device ? html`
        <nav aria-label="设备导航">
            <h1 title=${device.name}>${device.name}</h1>
            ${roster.length > 1 ? html`
                <select aria-label="打印机" title=${device.name} @change=${(event: Event) => navigate((event.currentTarget as HTMLSelectElement).value)}>
                    ${roster.map(item => html`<option value=${item.id} .selected=${item.id === device.id}>${item.name}</option>`)}
                </select>` : null}
            <faber-connection .feed=${feed}></faber-connection>
            ${roster.length > 1 ? html`
                <button aria-label="多机概览" title="多机概览" @click=${() => navigate('overview')}>
                    <svg width="18" height="18" viewBox="0 0 20 20" fill="none" stroke="currentColor" stroke-width="1.5" aria-hidden="true">
                        <path d="M2 2h6v6H2zM12 2h6v6h-6zM2 12h6v6H2zM12 12h6v6h-6z"/>
                    </svg><span>多机概览</span>
                </button>` : null}
        </nav>` : null, tools);
    if (!roster.length) {
        notice('尚未登记打印机', html`<p>在运行服务的电脑上查看登记命令，完成登记后重新加载。</p>
            <code>faber printer register --help</code>`);
    } else if (!device) {
        // Keep surviving cards in their DOM order when the registry's name order changes.
        const byId = new Map(roster.map(item => [item.id, item]));
        const cards = [...overview.keys()].map(id => byId.get(id)!);
        render(html`<section aria-label="多机概览">
            <h1>多机概览</h1>
            <div class="overview-grid">${repeat(cards, item => item.id, item => html`
                <faber-overview-card .printerName=${item.name} .feed=${overview.get(item.id)} .client=${current}
                    .onOpen=${() => navigate(item.id)} .onUnauthorized=${() => revoked(current)}></faber-overview-card>`)}</div>
        </section>`, root);
    } else {
        render(html`
            <faber-alerts .feed=${feed}></faber-alerts>
            <div class="monitor">
                <section class="task">
                    <div class="canvas"><faber-progress compact .feed=${feed}></faber-progress></div>
                    <faber-readings compact .feed=${feed} .device=${device}></faber-readings>
                </section>
                ${feed?.topics.includes('printer.cameras') ? html`<faber-camera .feed=${feed} .client=${current}
                    .onUnauthorized=${() => revoked(current)}></faber-camera>` : null}
                <faber-parts compact .feed=${feed}></faber-parts>
            </div>`, root);
    }
}

async function refreshRegistry(current: FaberClient) {
    if (current === refreshPending) return;
    refreshPending = current;
    try {
        const printers = await current.printers();
        if (current !== client) return;
        if (feed ? !printers.some(item => item.id === selection) : !cardTopics && printers.length > 0) {
            start();
        } else {
            roster = printers;
            if (cardTopics) syncOverview(current, cardTopics);
            renderPage(current);
        }
    } catch (error) {
        if (error instanceof Unauthorized) revoked(current);
    } finally {
        if (refreshPending === current) refreshPending = undefined;
    }
}

async function start(retryDelay?: number) {
    stop(retryDelay !== undefined);
    const delay = retryDelay ?? 500;
    if (!token) return pairing();
    const current = client = new FaberClient(token);
    if (!feed && !overview.size) render(html`<p role="status">正在连接 Faber…</p>`, root);
    try {
        const printers = await current.printers();
        const device = printers.find(item => item.id === selection) ?? (printers.length === 1 ? printers[0] : undefined);
        const supported = printers.length ? await current.topics(device?.id) : [];
        const topics = (device ? [...overviewTopics, ...partKinds.map(kind => 'printer.' + kind)] : overviewTopics)
            .filter(topic => supported.includes(topic));
        if (current !== client) return;
        current.connect(() => {
            roster = printers;
            if (printers.length) rememberPage(device?.id ?? 'overview');
            if (!device || feed?.printerId !== device.id || feed.topics.join() !== topics.join()) {
                feed?.retire();
                if (feed) titles.delete(feed.printerId);
                feed = undefined;
            }
            if (device || cardTopics?.join() !== topics.join()) clearOverview();
            if (device) {
                if (feed) feed.reconnect(current);
                else {
                    feed = new Feed(current, device.id, topics, false, !embedded);
                    watchTitle(feed);
                }
            } else if (printers.length) {
                cardTopics = topics;
                syncOverview(current, topics, true);
            }
            renderPage(current);
            registryTimer = window.setInterval(() => void refreshRegistry(current), 10000);
        }, () => disconnected(current, delay));
    } catch (error) {
        if (current !== client) return;
        if (error instanceof Unauthorized) revoked(current);
        else disconnected(current, delay);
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
    if (!embedded && (event.key === storageKey || event.key === null)) {
        token = savedToken();
        start();
    }
});
start();
