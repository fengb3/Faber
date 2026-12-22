// Real native CLI and loopback Moonraker. The camera fixture adds a synthetic keyframe to a real status stream.
import { strict as assert } from 'node:assert';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { chromium } from 'playwright';

const cli = resolve(process.argv[2]);
const home = mkdtempSync(join(tmpdir(), 'faber-integration-'));
const env = { ...process.env, FABER_HOME: home };
delete env.FABER_MOONRAKER_API_KEY;
delete env.FABER_BAMBU_ACCESS_CODE;
delete env.FABER_DASHBOARD_ORIGINS;
const loopback = '127.0.0.1';
const listen = (server, address = loopback) => new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, address, () => resolve(server.address().port));
});
const close = server => new Promise(resolve => server.close(resolve));
const originFor = port => 'http://' + loopback + ':' + port;
const ipv6Origin = port => 'http://[::1]:' + port;
const run = (...args) => JSON.parse(execFileSync(cli, args, { env, timeout: 20000, encoding: 'utf8' }));
const example = new URL('../../../examples/dashboard-integration/', import.meta.url);
const redClip = readFileSync(new URL('./fixtures/red.h264', import.meta.url));
const secondFrame = redClip.indexOf(Buffer.from([0, 0, 0, 1, 9]), 5);
assert.ok(secondFrame > 0);
const red = redClip.subarray(0, secondFrame);
const mime = { '/': 'text/html', '/host.js': 'text/javascript', '/host.css': 'text/css' };
let service;
const hostPage = (request, response) => {
    const path = request.url;
    if (!Object.hasOwn(mime, path)) return response.writeHead(404).end();
    const source = readFileSync(new URL(path === '/' ? 'index.html' : path.slice(1), example), 'utf8');
    response.writeHead(200, { 'Content-Type': mime[path] });
    response.end(path === '/host.js' ? source.replace('http://127.0.0.1:8787', service) : source);
};
const allowedHost = createServer(hostPage);
const deniedHost = createServer(hostPage);
const secondHost = createServer();
const emptyPage = (_, response) => response.writeHead(200, { 'Content-Type': 'text/html' }).end('<!doctype html>');
const allowedIpv6 = createServer(emptyPage);
const deniedIpv6 = createServer(emptyPage);
const printers = [0.42, 0.87].map((initial, index) => {
    const printer = { progress: initial };
    printer.server = createServer((_, response) => response.end(JSON.stringify({ result: { status: {
        print_stats: { state: 'printing', filename: 'Loop-' + index + '.gcode', info: { current_layer: 3, total_layer: 42 } },
        display_status: { progress: printer.progress },
    } } })));
    return printer;
});

function observe(page, allowed) {
    const commands = [];
    const requests = [];
    const errors = [];
    const codes = [];
    const tokens = new Set();
    const sensitive = value => codes.some(code => value.includes(code)) || [...tokens].some(token => value.includes(token));
    let leaked = false;
    const receive = request => {
        const url = new URL(request.url());
        leaked ||= sensitive(url.href);
        if (request.frame() === page.mainFrame()) requests.push(url.pathname);
        if (!allowed.includes(url.origin)) {
            errors.push('request outside loopback fixture');
            return false;
        }
        return true;
    };
    page.on('pageerror', () => errors.push('page error'));
    page.on('console', message => { leaked ||= sensitive(message.text()); });
    page.route('**/*', route => receive(route.request()) ? route.continue() : route.abort());
    page.on('websocket', socket => {
        assert.equal(socket.url(), service.replace('http:', 'ws:') + '/api/v1/events');
        socket.on('framesent', frame => {
            const incoming = JSON.parse(frame.payload);
            commands.push(incoming.op);
            if (incoming.op === 'auth') tokens.add(incoming.accessToken);
        });
    });
    return {
        commands, requests, errors, codes,
        async check() {
            assert.deepEqual(errors, []);
            assert.equal(leaked, false);
            for (const frame of page.frames()) assert.equal(sensitive(await frame.content()), false);
        },
    };
}

async function denied(browser, host) {
    const page = await browser.newPage();
    try {
        const rejected = page.waitForEvent('console', {
            predicate: message => /frame-ancestors/.test(message.text()),
        });
        await page.goto(host);
        await rejected;
        await page.getByText('宿主演示.gcode').waitFor();
        assert.equal(await page.frameLocator('#monitor').locator('#code').count(), 0);
        await assertCrossOriginDenied(page);
    } finally {
        await page.close();
    }
}

async function assertCrossOriginDenied(page) {
    assert.equal(await page.evaluate(origin =>
        fetch(origin + '/api/v1/printers').then(() => false, () => true), service), true);
    assert.equal(await page.evaluate(origin => new Promise(resolve => {
        const socket = new WebSocket(origin.replace('http:', 'ws:') + '/api/v1/events');
        socket.onerror = () => resolve(true);
        socket.onopen = () => { socket.close(); resolve(false); };
    }), service), true);
}

async function exerciseSdk(browser, host, width) {
    const page = await browser.newPage({ viewport: { width, height: 812 } });
    const commands = [];
    const sockets = [];
    const { code } = run('serve', 'pair', '--client-name', 'duplicate-watch-' + width);
    try {
        page.on('websocket', socket => {
            sockets.push(socket);
            socket.on('framesent', frame => commands.push(JSON.parse(frame.payload).op));
            socket.on('close', () => commands.push('closed'));
        });
        await page.goto(host);
        await page.evaluate(async ({ origin, code }) => {
            const { DashboardSession } = await import(origin + '/sdk.js');
            const session = await DashboardSession.pair(origin, code, AbortSignal.timeout(5000));
            const printers = await session.printers();
            const printer = printers.find(item => item.name === 'Loop-0');
            const samples = [];
            const callback = display => samples.push(display.sample?.progress?.percent);
            const releases = [session.source(printer.id).watch(callback), session.source(printer.id).watch(callback)];
            window.sdkCheck = { session, samples, releases };
        }, { origin: service, code });
        await page.waitForFunction(() => window.sdkCheck.samples.filter(value => value === 42).length === 2);
        assert.deepEqual(commands, ['auth', 'subscribe']);
        const first = width >= 500 ? 0 : 1;
        await page.evaluate(index => {
            window.sdkCheck.releases[index]();
            window.sdkCheck.releases[index]();
        }, first);
        printers[0].progress = 0.43;
        await page.waitForFunction(() => window.sdkCheck.samples.includes(43));
        assert.equal(await page.evaluate(() => window.sdkCheck.samples.filter(value => value === 43).length), 1);
        assert.deepEqual(commands, ['auth', 'subscribe']);

        assert.equal(sockets.length, 1);
        const closed = sockets[0].waitForEvent('close');
        await page.evaluate(index => {
            window.sdkCheck.releases[index]();
            window.sdkCheck.releases[index]();
        }, 1 - first);
        await closed;
        assert.equal(await page.evaluate(() => window.sdkCheck.session.state), 'idle');
        assert.deepEqual(commands, ['auth', 'subscribe', 'unsubscribe', 'closed']);
        assert.equal(sockets.length, 1);
        const grant = run('serve', 'clients').find(item => item.clientName === 'duplicate-watch-' + width);
        run('serve', 'revoke', '--client-id', grant.clientId);
    } finally {
        await page.close();
        printers[0].progress = 0.42;
    }
}

async function exerciseRoot(browser, origin, name) {
    const page = await browser.newPage();
    try {
        await page.goto(origin);
        const { code } = run('serve', 'pair', '--client-name', name);
        await page.locator('#code').fill(code);
        await page.getByRole('button', { name: /配对并查看/ }).click();
        await page.locator('faber-overview-card').getByText('42%').waitFor();
        const grant = run('serve', 'clients').find(item => item.clientName === name);
        run('serve', 'revoke', '--client-id', grant.clientId);
        await page.getByText('授权已失效', { exact: false }).waitFor();
    } finally {
        await page.close();
    }
}

async function exercise(browser, host, width, replayCamera) {
    const page = await browser.newPage({ viewport: { width, height: 812 }, hasTouch: width < 500 });
    page.setDefaultTimeout(15000);
    const trace = observe(page, [service, host]);
    const iframe = page.frameLocator('#monitor');
    const meter = page.locator('faber-meter');
    const status = page.locator('#status');
    const camera = page.locator('faber-media');
    const device = page.locator('#devices');
    let replayedFrames = 0;
    if (replayCamera) {
        await page.routeWebSocket('**/api/v1/events', route => {
            const upstream = route.connectToServer();
            const widgetSubs = new Set();
            route.onMessage(message => {
                const frame = JSON.parse(message);
                if (frame.op === 'subscribe' && frame.topics.includes('printer.temperature'))
                    widgetSubs.add(frame.subId);
                if (frame.op === 'unsubscribe') widgetSubs.delete(frame.subId);
                upstream.send(message);
            });
            upstream.onMessage(message => {
                const frame = JSON.parse(message);
                if (widgetSubs.has(frame.subId) && frame.type === 'snapshot' && frame.data?.connection?.state === 'online') {
                    const observedAt = new Date().toISOString();
                    frame.data.cameras = { observedAt, coverage: 'complete', items: [{
                        id: 'cameras/replay', type: 'faber.camera', values: { current: true, available: true,
                            snapshotUrl: '/api/v1/printers/' + frame.printerId + '/cameras/replay/snapshot' },
                    }] };
                }
                if (widgetSubs.has(frame.subId) && frame.type === 'update' && frame.data) delete frame.data.cameras;
                route.send(JSON.stringify(frame));
            });
        });
        await page.route('**/cameras/replay/snapshot', async route => {
            if (route.request().frame() !== page.mainFrame()) return route.continue();
            if (route.request().method() === 'OPTIONS') return route.continue();
            assert.ok((await route.request().headerValue('authorization'))?.startsWith('Bearer '));
            replayedFrames++;
            return route.fulfill({ status: 200, body: red, headers: {
                'Content-Type': 'video/h264', 'X-Observed-At': new Date().toISOString(),
                'Content-Length': String(red.length),
                'Access-Control-Allow-Origin': host, 'Access-Control-Expose-Headers': 'X-Observed-At',
            } });
        });
    }
    const pair = async (scope, client, name) => {
        const { code } = run('serve', 'pair', '--client-name', client);
        trace.codes.push(code);
        await scope.locator('#code').fill(code);
        await scope.getByRole('button', { name }).click();
    };
    const picture = async () => {
        await camera.locator('canvas:not([hidden])').waitFor();
        const color = await camera.locator('canvas:not([hidden])').evaluate(canvas => {
            const [red, , blue] = canvas.getContext('2d').getImageData(0, 0, 1, 1).data;
            return red > 150 && blue < 100;
        });
        assert.equal(color, true);
    };
    try {
        await page.goto(host);
        await iframe.locator('#code').waitFor();
        assert.equal(await iframe.locator('body > header').isVisible(), false);
        assert.equal(await page.locator('#monitor').evaluate(frame => frame.contentDocument === null), true);
        await page.evaluate(() => document.querySelector('iframe').contentWindow.postMessage({
            type: 'pair', code: '0000000000000000', accessToken: 'untrusted',
        }, '*'));
        await iframe.locator('#code').waitFor();
        await meter.getByText('68%').waitFor();
        await page.locator('faber-job').getByText('宿主演示.gcode').waitFor();
        await page.locator('faber-parts').getByText('54 °C', { exact: true }).waitFor();
        await camera.evaluate(async node => {
            const bitmap = await createImageBitmap(new ImageData(Uint8ClampedArray.of(255, 0, 0, 255), 1, 1));
            node.frame = bitmap;
            await node.updateComplete;
            bitmap.close();
        });
        await picture();
        await camera.evaluate(node => node.frame = null);
        await camera.getByText('宿主未提供画面。').waitFor();
        assert.equal(await camera.locator('canvas').count(), 0);
        assert.ok(!trace.requests.some(path => path.startsWith('/api/')));
        assert.deepEqual(trace.commands, []);
        const accent = await page.locator('faber-progress strong').evaluate(node => getComputedStyle(node).color);
        await page.locator('#theme').click();
        assert.notEqual(await page.locator('faber-progress strong').evaluate(node => getComputedStyle(node).color), accent);
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));

        await pair(iframe, 'iframe-' + width, /配对并查看/);
        await iframe.getByText('多机概览', { exact: true }).waitFor();
        await iframe.locator('faber-overview-card').getByText('Loop-0', { exact: true }).waitFor();
        const before = trace.commands.filter(op => op === 'subscribe').length;
        await iframe.getByText('外观', { exact: true }).click();
        await iframe.locator('#appearance-mode').selectOption('dark');
        assert.equal(await iframe.locator('html').getAttribute('data-color-mode'), 'dark');
        assert.equal(trace.commands.filter(op => op === 'subscribe').length, before);
        await pair(page, 'widgets-' + width, '配对组件');
        await meter.getByText('42%').waitFor();
        await page.locator('faber-job').getByText('Loop-0.gcode').waitFor();
        await page.locator('faber-progress').evaluate(node => node.value = 0);
        await page.locator('faber-progress').getByText('0%', { exact: true }).waitFor();
        const restoredProgress = await page.locator('faber-progress').evaluate(async node => {
            node.value = undefined;
            await node.updateComplete;
            return node.shadowRoot.querySelector('strong').textContent;
        });
        assert.equal(restoredProgress, '42%');
        await status.getByText('正在监看 Faber。').waitFor();
        assert.equal(trace.commands.filter(op => op === 'subscribe').length, before + 1);
        const widget = await meter.elementHandle();
        await widget.evaluate(node => node.remove());
        await widget.evaluate(node => document.querySelector('.card').append(node));
        await meter.getByText('42%').waitFor();
        assert.equal(trace.commands.filter(op => op === 'subscribe').length, before + 1);
        if (replayCamera) {
            await picture();
            await camera.evaluate(node => {
                const other = document.createElement('faber-media');
                other.id = 'other-media';
                node.after(other);
            });
            const secondCamera = page.locator('#other-media');
            await secondCamera.locator('canvas:not([hidden])').waitFor();
            await secondCamera.getByRole('button', { name: '相机全屏' }).click();
            await secondCamera.getByRole('button', { name: '退出全屏' }).waitFor();
            await secondCamera.evaluate(node => node.remove());
            assert.equal(await page.locator('body.camera-immersive').count(), 0);
            await picture();
        }

        await device.selectOption({ label: 'Loop-1' });
        await meter.getByText('87%').waitFor();
        assert.equal(await page.locator('faber-job').getByText('Loop-0.gcode').count(), 0);
        if (replayCamera) await picture();
        const beforeExternal = trace.requests.filter(path => path.includes('/cameras/')).length;
        await page.locator('#external').click();
        await meter.getByText('68%').waitFor();
        await camera.getByText('宿主未提供画面。').waitFor();
        assert.equal(await camera.locator('canvas, video').count(), 0);
        assert.equal(trace.requests.filter(path => path.includes('/cameras/')).length, beforeExternal);
        await page.locator('#service').click();
        await meter.getByText('87%').waitFor();
        if (replayCamera) await picture();
        await page.evaluate(() => window.dispatchEvent(new Event('offline')));
        await status.getByText('服务连接中断，正在重连。').waitFor();
        assert.equal(await meter.getByText('87%').count(), 0);
        if (replayCamera) assert.equal(await camera.locator('canvas:not([hidden]), video[data-playing]').count(), 0);
        await page.evaluate(() => window.dispatchEvent(new Event('online')));
        await meter.getByText('87%').waitFor();
        if (replayCamera) await picture();

        const grants = run('serve', 'clients');
        const grant = grants.find(item => item.clientName === 'widgets-' + width);
        const iframeGrant = grants.find(item => item.clientName === 'iframe-' + width);
        assert.ok(grant && iframeGrant);
        run('serve', 'revoke', '--client-id', grant.clientId);
        await status.getByText('授权已失效，请重新配对。').waitFor();
        assert.equal(await meter.getByText('87%').count(), 0);
        assert.equal(await camera.locator('canvas:not([hidden]), video[data-playing]').count(), 0);
        if (replayCamera) assert.ok(replayedFrames > 1);
        printers[0].progress = 0.57;
        await iframe.locator('faber-overview-card').getByText('57%').waitFor();
        run('serve', 'revoke', '--client-id', iframeGrant.clientId);
        await iframe.getByText('授权已失效', { exact: false }).waitFor();
        assert.equal(await iframe.locator('faber-overview-card').count(), 0);
        assert.equal(await iframe.locator('body').evaluate(() => localStorage.getItem('faber.accessToken')), null);
        await trace.check();
    } finally {
        await page.close();
        printers[0].progress = 0.42;
    }
}

let browser, running;
try {
    const [allowPort, denyPort] = await Promise.all([listen(allowedHost), listen(deniedHost)]);
    const ports = await Promise.all(printers.map(printer => listen(printer.server)));
    for (const [index, port] of ports.entries()) {
        run('printer', 'register', 'moonraker', '--printerName', 'Loop-' + index, '--host', loopback + ':' + port);
    }
    const port = await listen(secondHost);
    await close(secondHost);
    service = originFor(port);
    const start = () => run('serve', '--host', loopback, '--port', String(port));
    start();
    running = true;
    const defaultFrame = await fetch(service + '/embed', { method: 'HEAD' });
    assert.match(defaultFrame.headers.get('content-security-policy'), /frame-ancestors 'none'$/);
    run('serve', 'stop');
    running = false;
    env.FABER_DASHBOARD_ORIGINS = originFor(allowPort);
    start();
    running = true;
    const main = await fetch(service, { method: 'HEAD' });
    assert.match(main.headers.get('content-security-policy'), /frame-ancestors 'none'$/);
    browser = await chromium.launch({ headless: !!process.env.CI });
    await denied(browser, originFor(denyPort));
    await exercise(browser, originFor(allowPort), 1280, false);
    await exercise(browser, originFor(allowPort), 375, true);
    await exerciseSdk(browser, originFor(allowPort), 1280);
    run('serve', 'stop');
    running = false;

    const [allowedPort, deniedPort, servicePort] = await Promise.all([
        listen(allowedIpv6, '::1'), listen(deniedIpv6, '::1'), listen(secondHost, '::1'),
    ]);
    await close(secondHost);
    service = ipv6Origin(servicePort);
    env.FABER_DASHBOARD_ORIGINS = ipv6Origin(allowedPort);
    run('serve', '--host', '::1', '--port', String(servicePort));
    running = true;
    await exerciseRoot(browser, service, 'same-origin-ipv6');
    await exerciseRoot(browser, 'http://localhost:' + servicePort, 'same-origin-hostname');
    await exerciseSdk(browser, ipv6Origin(allowedPort), 375);
    const refused = await browser.newPage();
    try {
        await refused.goto(ipv6Origin(deniedPort));
        await assertCrossOriginDenied(refused);
    } finally {
        await refused.close();
    }
    console.log('Integration browser passed (' + browser.version() + ', desktop and mobile viewports, IPv4, IPv6 and localhost)');
} finally {
    await browser?.close();
    if (running) run('serve', 'stop');
    await Promise.all([allowedHost, deniedHost, allowedIpv6, deniedIpv6, ...printers.map(printer => printer.server)].map(close));
    rmSync(home, { recursive: true, force: true, maxRetries: 5 });
}
