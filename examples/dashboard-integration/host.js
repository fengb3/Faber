// Configure a trusted service origin here before opening the page.
const origin = 'http://127.0.0.1:8787';
const status = document.querySelector('#status');
const form = document.querySelector('#pair');
const devices = document.querySelector('#devices');
const useService = document.querySelector('#service');
const provider = document.querySelector('faber-provider');
const printer = document.querySelector('faber-printer');
const media = document.querySelector('faber-media');
const components = [...printer.querySelectorAll('faber-progress, faber-meter, faber-state, faber-job, faber-parts, faber-alert-panel')];
const observedAt = '2026-12-01T10:00:00Z';
const sample = {
    connection: { state: 'online' },
    job: { observedAt, phase: 'running', jobName: '宿主演示.gcode' },
    progress: { observedAt, percent: 68, layer: 52, totalLayers: 80, remainingMinutes: 16 },
    temperature: { observedAt, coverage: 'complete', items: [
        { id: 'bed', type: 'faber.thermal-zone', values: { celsius: 54, targetCelsius: 55 } },
    ] },
    alert: { sources: [{ source: 'demo', coverage: 'complete', active: [] }] },
};

let session;
let pending;
let external = true;

function setExternal(value) {
    external = value;
    provider.session = value ? undefined : session;
    for (const component of components) component.sample = value ? sample : undefined;
    media.frame = value ? null : undefined;
    if (value) status.textContent = '显示宿主直接提供的读数。';
    else updateStatus();
}

function updateStatus() {
    if (external || !session) return;
    status.textContent = ({
        idle: '未选择打印机。',
        connecting: '正在连接 Faber…',
        ready: '正在监看 Faber。',
        disconnected: '服务连接中断，正在重连。',
        unauthorized: '授权已失效，请重新配对。',
        closed: '监看已关闭。',
    })[session.state];
    if (session.state === 'unauthorized') {
        useService.disabled = true;
        devices.disabled = true;
        devices.replaceChildren();
        printer.printerId = undefined;
    }
}

try {
    const [{ DashboardSession }] = await Promise.all([import(origin + '/sdk.js'), import(origin + '/integration.js')]);
    document.querySelector('#monitor').src = origin + '/embed';
    setExternal(true);
    form.addEventListener('submit', async event => {
        event.preventDefault();
        if (pending) return;
        const input = document.querySelector('#code');
        const request = pending = new AbortController();
        const code = input.value;
        input.value = '';
        const button = form.querySelector('button');
        button.disabled = true;
        try {
            const next = await DashboardSession.pair(origin, code, request.signal);
            if (request.signal.aborted) { next.close(); return; }
            session?.close();
            session = next;
            const printers = await next.printers();
            if (request.signal.aborted) return;
            devices.replaceChildren(...printers.map(item => new Option(item.name, item.id)));
            devices.disabled = !printers.length;
            printer.printerId = devices.value || undefined;
            useService.disabled = !printers.length;
            next.addEventListener('statechange', updateStatus);
            setExternal(false);
        } catch {
            if (!request.signal.aborted) status.textContent = '配对或读取设备失败，请核对配对码、服务来源和授权。';
        } finally {
            button.disabled = false;
            pending = undefined;
        }
    });
    devices.addEventListener('change', () => printer.printerId = devices.value || undefined);
    document.querySelector('#external').addEventListener('click', () => setExternal(true));
    useService.addEventListener('click', () => setExternal(false));
    document.querySelector('#theme').addEventListener('click', event => {
        const active = document.documentElement.toggleAttribute('data-dark');
        event.currentTarget.setAttribute('aria-pressed', String(active));
    });
    window.addEventListener('pagehide', () => {
        pending?.abort();
        session?.close();
        session = undefined;
        provider.session = undefined;
        devices.disabled = true;
        devices.replaceChildren();
        useService.disabled = true;
        printer.printerId = undefined;
    });
} catch {
    status.textContent = '组件加载失败，请检查 Faber 服务地址。';
}
