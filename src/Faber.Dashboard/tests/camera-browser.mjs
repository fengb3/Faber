// Built dashboard and browser codecs, synthetic media and replayed service updates on loopback.
import { strict as assert } from 'node:assert';
import { once } from 'node:events';
import { readFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { chromium } from 'playwright';

const ids = ['10000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000002'];
const token = 'local-camera-check';
const names = ['回放甲', '回放乙'];
const topics = ['printer.alert', 'printer.cameras', 'printer.connection', 'printer.job', 'printer.progress'];
const toFrames = name => {
    const data = readFileSync(new URL(`./fixtures/${name}.h264`, import.meta.url));
    const offsets = [...data.toString('latin1').matchAll(/\0\0\0\x01\x09/g)].map(match => match.index);
    assert.equal(offsets.length, 4);
    return offsets.map((offset, i) => data.subarray(offset, offsets[i + 1]));
};
const frames = [toFrames('red'), toFrames('blue')];
const assets = Object.fromEntries([['/', 'index.html', 'text/html'], ['/dashboard.js', 'dashboard.js', 'text/javascript'],
    ['/dashboard.css', 'dashboard.css', 'text/css']].map(([url, name, type]) =>
    [url, { type, data: readFileSync(new URL('../dist/' + name, import.meta.url)) }]));
const calls = [];
const active = new Set();
const pendingSnapshots = new Set();
const errors = [];
let statusSocket;
let statusSub;
let progress;
let phase;
let color;
let revoked;
let cameraDenied;
let snapshotFails;
let snapshotDelay;
let refusedLive;
let invalidUrl;

function json(response, body) {
    response.setHeader('Content-Type', 'application/json');
    response.end(JSON.stringify(body));
}

function part(response, frame, kind, cut = false) {
    const headers = '--replay\r\nContent-Type: ' + (kind === 'reconnecting' ? 'application/json'
        : 'video/h264\r\nX-Frame-Type: ' + kind + '\r\nX-Observed-At: ' + new Date().toISOString())
        + '\r\nContent-Length: ' + frame.length + '\r\n\r\n';
    if (cut) {
        response.write(headers.slice(0, 13));
        response.write(headers.slice(13));
    } else response.write(headers);
    response.write(frame);
    response.write('\r\n');
}

const server = createServer((request, response) => {
    const url = new URL(request.url, 'http://127.0.0.1');
    const asset = assets[url.pathname];
    if (asset) {
        assert.ok(!request.headers.authorization);
        response.setHeader('Content-Type', asset.type);
        response.setHeader('Content-Security-Policy', "default-src 'none'; script-src 'self'; style-src 'self'; "
            + "connect-src 'self'; img-src data:; media-src blob:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'");
        return response.end(asset.data);
    }
    assert.equal(request.headers.authorization, 'Bearer ' + token);
    response.setHeader('Cache-Control', 'no-store');
    if (revoked) return response.writeHead(401).end();
    if (url.pathname === '/api/v1/printers') return json(response, { items: ids.map((id, index) =>
        ({ id, name: names[index], driver: 'bambu', via: 'lan' })) });
    if (url.pathname === '/api/v1/topics') return json(response, { items: topics.map(topic => ({ topic })) });
    const [, , , , printer, , lens, operation] = url.pathname.split('/');
    const device = ids.indexOf(printer);
    assert.ok(device >= 0);
    assert.equal(lens, 'default');
    assert.equal(url.search, '');
    calls.push({ printer, operation });
    if (cameraDenied) return response.writeHead(401).end();
    if (operation === 'snapshot') {
        if (snapshotFails) return response.writeHead(503).end();
        const frame = frames[device || color][0];
        const send = () => response.writeHead(200, { 'Content-Type': 'video/h264', 'Content-Length': frame.length,
            'X-Observed-At': new Date().toISOString() }).end(frame);
        const timer = setTimeout(send, snapshotDelay);
        pendingSnapshots.add(timer);
        response.on('close', () => {
            clearTimeout(timer);
            pendingSnapshots.delete(timer);
        });
        return;
    }
    assert.equal(operation, 'live');
    if (refusedLive) return response.writeHead(503).end();
    response.setHeader('Content-Type', 'multipart/mixed; boundary=replay');
    let cycle = frames[device || color], sequence = 0, suspended = false;
    const timer = setInterval(() => {
        if (suspended) return;
        if (sequence === 0) cycle = frames[device || color];
        part(response, cycle[sequence], sequence ? 'delta' : 'key', !sequence);
        sequence = (sequence + 1) % cycle.length;
    }, 100);
    const stream = {
        interrupt() { suspended = true; part(response, Buffer.from('{"state":"reconnecting"}'), 'reconnecting'); },
        recover() { sequence = 0; suspended = false; },
        drop() { response.destroy(); },
    };
    active.add(stream);
    response.on('close', () => {
        clearInterval(timer);
        active.delete(stream);
    });
});

function sample(printer, type = 'update') {
    const base = '/api/v1/printers/' + printer + '/cameras/default/';
    const observedAt = new Date().toISOString();
    statusSocket.send(JSON.stringify({ type, subId: statusSub, printerId: printer, data: {
        connection: { state: 'online' }, job: { observedAt, phase },
        progress: { observedAt, percent: progress, remainingMinutes: 12 },
        alert: { sources: [{ source: 'hms', coverage: 'complete',
            active: [{ alertId: 'test', code: 123, confirmed: true }] }] },
        cameras: { observedAt, coverage: 'complete', items: [{ id: 'cameras/default', type: 'faber.camera',
            values: { current: true, available: true, snapshotUrl: base + 'snapshot',
                liveUrl: invalidUrl ? 'https://invalid.example/replay?' + token : base + 'live' } }] },
    } }));
}

async function eventually(read, expected, timeout = 10000) {
    for (let i = 0; i < timeout / 50; i++) {
        if (await read() === expected) return;
        await new Promise(resolve => setTimeout(resolve, 50));
    }
    assert.equal(await read(), expected);
}

async function picture(page) {
    return page.locator('.camera-stage').evaluate(stage => {
        const video = stage.querySelector('video[data-playing]');
        const still = stage.querySelector('canvas:not([hidden])');
        if (!video && !still) return 'empty';
        const target = document.createElement('canvas');
        target.width = 1;
        target.height = 1;
        const context = target.getContext('2d');
        context.drawImage(video ?? still, 0, 0, 1, 1);
        const [red, , blue] = context.getImageData(0, 0, 1, 1).data;
        return red > 150 ? 'red' : blue > 150 ? 'blue' : 'empty';
    });
}

async function exercise(browser, origin, mobile) {
    const page = await browser.newPage({
        viewport: mobile ? { width: 375, height: 812 } : { width: 1280, height: 800 },
        hasTouch: mobile, isMobile: mobile,
    });
    page.setDefaultTimeout(10000);
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => {
        if (/Content Security Policy/i.test(message.text())) errors.push(message.text());
    });
    await page.route('**/*', route => {
        if (new URL(route.request().url()).origin === origin) return route.continue();
        errors.push('unexpected external request');
        return route.abort();
    });
    await page.addInitScript(({ token, mobile }) => {
        localStorage.setItem('faber.accessToken', token);
        let visibility = document.visibilityState;
        Object.defineProperty(document, 'visibilityState', { get: () => visibility });
        window.setReplayVisibility = value => {
            visibility = value;
            document.dispatchEvent(new Event('visibilitychange'));
        };
        if (mobile) {
            Object.defineProperty(navigator, 'wakeLock', { value: undefined });
            Object.defineProperty(Element.prototype, 'requestFullscreen', { value: undefined });
        } else {
            window.wakeReleases = 0;
            Object.defineProperty(navigator, 'wakeLock', { value: { async request() {
                const lock = new EventTarget();
                lock.released = false;
                lock.release = async () => {
                    if (!lock.released) window.wakeReleases++;
                    lock.released = true;
                    lock.dispatchEvent(new Event('release'));
                };
                return lock;
            } } });
        }
    }, { token, mobile });
    let subscriptions = 0;
    let unsubscriptions = 0;
    let closed = false;
    await page.routeWebSocket('**/api/v1/events', socket => {
        statusSocket = socket;
        closed = false;
        socket.onClose(() => { closed = true; });
        socket.onMessage(message => {
            const command = JSON.parse(message);
            if (command.op === 'auth') {
                assert.equal(command.accessToken, token);
                socket.send(JSON.stringify({ type: 'ready', requestId: 'auth' }));
            } else if (command.op === 'subscribe') {
                assert.deepEqual(command.topics, topics);
                statusSub = command.subId;
                subscriptions++;
                sample(command.printerIds[0], 'snapshot');
            } else if (command.op === 'unsubscribe') {
                unsubscriptions++;
            }
        });
    });
    calls.length = 0;
    progress = 32;
    phase = 'running';
    color = 0;
    snapshotFails = cameraDenied = refusedLive = invalidUrl = revoked = false;
    snapshotDelay = 0;
    await page.goto(origin);
    assert.equal(await page.evaluate(() => isSecureContext), false);
    await page.getByText('截图', { exact: true }).waitFor().catch(async error => {
        throw new Error(JSON.stringify({ text: await page.locator('body').innerText(), calls, subscriptions, errors }), { cause: error });
    });
    await eventually(() => picture(page), 'red');
    assert.deepEqual(calls.map(call => call.operation), ['snapshot']);
    assert.equal(subscriptions, 1);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    assert.ok(!(await page.content()).includes(token));
    const visibility = value => page.evaluate(state => window.setReplayVisibility(state), value);
    await visibility('hidden');
    await visibility('visible');
    assert.equal(calls.length, 1);
    if (!mobile) {
        snapshotDelay = 2000;
        await page.getByRole('button', { name: '刷新截图' }).click();
        await eventually(() => pendingSnapshots.size, 1);
        await visibility('hidden');
        await eventually(() => pendingSnapshots.size, 0);
        assert.equal(calls.length, 2);
        snapshotDelay = 0;
        await visibility('visible');
        await page.getByText('截图', { exact: true }).waitFor();
        assert.equal(calls.length, 3);
    }
    await page.getByRole('button', { name: '播放实况' }).click();
    await page.getByText('实况', { exact: true }).waitFor();
    await eventually(() => picture(page), 'red');
    if (!mobile) {
        const seconds = Number(process.env.FABER_CAMERA_SOAK_SECONDS ?? 0);
        for (let elapsed = 0; elapsed < seconds; elapsed += 5) {
            const before = await page.locator('video').evaluate(video => video.currentTime);
            await new Promise(resolve => setTimeout(resolve, 5000));
            const { now, span } = await page.locator('video').evaluate(video => ({
                now: video.currentTime, span: video.buffered.end(video.buffered.length - 1) - video.buffered.start(0),
            }));
            assert.ok(now > before && span < 15, 'The video should advance and discard old buffered data');
            assert.equal(active.size, 1);
        }
    }

    const liveBeforeHidden = calls.length;
    await visibility('hidden');
    await eventually(() => active.size, 0);
    assert.equal(await page.locator('video[src]').count(), 0);
    progress = 40;
    sample(ids[0]);
    await page.locator('faber-progress').getByText('40%').waitFor();
    assert.equal(calls.length, liveBeforeHidden);
    progress = 32;
    sample(ids[0]);
    await visibility('visible');
    await page.getByText('实况', { exact: true }).waitFor();
    assert.equal(calls.length, liveBeforeHidden + 1);
    assert.equal(active.size, 1);

    await page.getByRole('button', { name: '相机全屏' }).click();
    await page.locator('.camera-overlay').getByText('进度 32% · 剩余 12 分钟').waitFor();
    await page.getByText('告警 hms · 123').waitFor();
    await page.getByRole('button', { name: '屏幕常亮' }).click();
    await page.getByText(mobile ? '浏览器或当前地址不支持常亮' : '屏幕常亮已启用', { exact: !mobile }).waitFor();
    await page.locator('.camera-stage').click({ position: { x: 20, y: 150 } });
    await page.getByRole('button', { name: '显示控件' }).waitFor();
    await page.getByRole('button', { name: '显示控件' }).click();
    await page.getByRole('button', { name: '退出全屏' }).click();
    const stream = [...active][0];
    stream.interrupt();
    await page.getByText('历史画面', { exact: false }).waitFor();
    await eventually(() => picture(page), 'red');
    progress = 53;
    sample(ids[0]);
    await page.locator('faber-progress').getByText('53%').waitFor();
    assert.equal(subscriptions, 1);
    color = 1;
    stream.recover();
    await eventually(() => picture(page), 'blue');
    refusedLive = true;
    stream.drop();
    await page.getByText('实况中断，正在重试…').waitFor();
    await eventually(() => active.size, 0);
    await visibility('hidden');
    const requestsWhileHidden = calls.length;
    await new Promise(resolve => setTimeout(resolve, 1100));
    assert.equal(calls.length, requestsWhileHidden);
    refusedLive = false;
    await visibility('visible');
    await page.getByText('实况', { exact: true }).waitFor();
    await eventually(() => picture(page), 'blue');

    if (!mobile) {
        await page.getByRole('button', { name: '页面全屏' }).click();
        await page.locator('.camera-panel[data-view=page]').waitFor();
        await page.getByRole('button', { name: '退出全屏' }).click();
    }
    snapshotDelay = 300;
    const releasesBeforeSwitch = mobile ? 0 : await page.evaluate(() => window.wakeReleases);
    if (mobile) {
        await visibility('hidden');
        await eventually(() => active.size, 0);
    }
    const beforeSwitch = calls.length;
    await page.getByLabel('打印机').selectOption(ids[1]);
    await page.getByRole('heading', { name: names[1] }).waitFor();
    assert.equal(await picture(page), 'empty');
    await eventually(() => active.size, 0);
    if (mobile) {
        await page.getByLabel('加载策略').selectOption('live');
        await page.getByLabel('加载策略').selectOption('snapshot');
        assert.equal(calls.length, beforeSwitch);
        await visibility('visible');
    }
    await page.getByText('截图', { exact: true }).waitFor();
    await eventually(() => picture(page), 'blue');
    assert.deepEqual(calls.slice(beforeSwitch), [{ printer: ids[1], operation: 'snapshot' }]);
    if (!mobile) await eventually(() => page.evaluate(() => window.wakeReleases), releasesBeforeSwitch + 1);
    assert.equal(subscriptions, 2);
    assert.equal(unsubscriptions, 1);
    invalidUrl = true;
    sample(ids[1]);
    await eventually(() => page.getByRole('button', { name: '播放实况' }).count(), 0);
    invalidUrl = false;
    phase = 'idle';
    sample(ids[1]);
    await page.getByLabel('加载策略').selectOption('printing');
    assert.equal(active.size, 0);
    phase = 'running';
    sample(ids[1]);
    await page.getByText('实况', { exact: true }).waitFor();
    phase = 'idle';
    sample(ids[1]);
    await page.getByText('截图', { exact: true }).waitFor();
    await eventually(() => active.size, 0);
    snapshotFails = true;
    await page.getByRole('button', { name: '刷新截图' }).click();
    await page.getByText('截图获取失败').waitFor();
    await page.getByText('历史画面', { exact: false }).waitFor();
    snapshotFails = false;
    await page.getByLabel('加载策略').selectOption('refresh');
    await page.getByText('截图', { exact: true }).waitFor();
    const beforeRefresh = calls.length;
    await page.getByRole('button', { name: '刷新截图' }).click();
    await eventually(() => calls.length, beforeRefresh + 1);
    await page.getByText('截图', { exact: true }).waitFor();
    await eventually(() => calls.length, beforeRefresh + 2, 18000);
    if (!mobile) {
        snapshotFails = true;
        await page.getByRole('button', { name: '刷新截图' }).click();
        await page.getByText('截图获取失败').waitFor();
        assert.equal(calls.length, beforeRefresh + 3);
        snapshotFails = false;
        await eventually(() => calls.length, beforeRefresh + 4, 18000);
        await page.getByText('截图', { exact: true }).waitFor();
    }
    await page.getByLabel('加载策略').selectOption('live');
    await page.getByText('实况', { exact: true }).waitFor();
    if (mobile) {
        // A revoked grant also closes the real server's authenticated socket.
        await visibility('hidden');
        await eventually(() => active.size, 0);
        revoked = true;
        statusSocket.close();
    } else {
        cameraDenied = true;
        [...active][0].drop();
    }
    await page.getByText('授权已失效', { exact: false }).waitFor();
    const beforeVisible = calls.length;
    if (mobile) await visibility('visible');
    await eventually(() => active.size, 0);
    await eventually(() => closed, true);
    assert.equal(calls.length, beforeVisible);
    assert.equal(await page.locator('faber-camera, faber-readings, video, canvas').count(), 0);
    assert.equal(await page.evaluate(() => localStorage.getItem('faber.accessToken')), null);
    assert.equal(await page.evaluate(() => localStorage.getItem('faber.cameraPolicy')), 'live');
    await page.close();
    assert.deepEqual(errors, []);
}

server.listen(0, '127.0.0.1');
await once(server, 'listening');
const origin = 'http://faber.test:' + server.address().port;
const browser = await chromium.launch({
    channel: process.env.FABER_BROWSER_CHANNEL,
    args: ['--host-resolver-rules=MAP faber.test 127.0.0.1', '--no-proxy-server'],
});
try {
    await exercise(browser, origin, false);
    await exercise(browser, origin, true);
    console.log(`Chrome ${browser.version()} camera replay passed at 1280×800 and 375×812.`);
} finally {
    await browser.close();
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
}
