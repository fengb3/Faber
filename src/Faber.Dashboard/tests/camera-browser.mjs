// Built dashboard and browser codecs, synthetic media and replayed service updates on loopback.
import { strict as assert } from 'node:assert';
import { once } from 'node:events';
import { readFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { chromium } from 'playwright';

const ids = ['10000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000002'];
const token = 'local-camera-check';
const names = ['回放甲', '回放乙'];
let registry = ids.map((id, index) => ({ id, name: names[index], driver: 'bambu', via: 'lan' }));
const topics = ['printer.alert', 'printer.cameras', 'printer.connection', 'printer.feeders', 'printer.job', 'printer.progress'];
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
const heldSnapshots = new Map();
const errors = [];
let statusSocket;
let statusSub;
let progress;
let phase;
let color;
let deniedAccess;
let cameraDenied;
let snapshotFails;
let snapshotDelay;
let refusedLive;
let invalidUrl;
let deviceDenied;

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
    if (url.hostname !== 'faber.test') return response.writeHead(404).end();
    const asset = assets[url.pathname];
    if (asset) {
        assert.ok(!request.headers.authorization);
        response.setHeader('Content-Type', asset.type);
        const themeSource = 'http://faber.test:' + server.address().port + '/dashboard-themes/';
        response.setHeader('Content-Security-Policy', "default-src 'none'; script-src 'self'; style-src 'self'; "
            + `connect-src 'self'; img-src data: ${themeSource}; font-src ${themeSource}; `
            + "media-src blob:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'");
        return response.end(asset.data);
    }
    if (url.pathname === '/dashboard-themes/catalog') {
        assert.ok(!request.headers.authorization);
        return json(response, { themes: [
            { id: 'replay', name: '回放主题', version: null, assets: [] },
            { id: 'damaged', name: '损坏主题', version: null, assets: ['assets/paper.png'] },
        ], unavailable: [], custom: 'absent' });
    }
    if (/^\/dashboard-themes\/replay\/rev-[a-z0-9-]+\/theme\.css$/.test(url.pathname)) {
        assert.ok(!request.headers.authorization);
        return response.writeHead(200, { 'Content-Type': 'text/css' }).end(':root { --faber-radius: 14px }');
    }
    if (/^\/dashboard-themes\/damaged\/rev-[a-z0-9-]+\/assets\/paper\.png$/.test(url.pathname)) {
        assert.ok(!request.headers.authorization);
        return response.writeHead(200, { 'Content-Type': 'image/png' }).end(Buffer.from('89504e470d0a1a0a', 'hex'));
    }
    assert.ok(!request.headers.authorization);
    response.setHeader('Cache-Control', 'no-store');
    if (deniedAccess) return response.writeHead(401).end();
    if (url.pathname === '/api/v1/printers') return json(response, { items: registry });
    if (url.pathname === '/api/v1/topics') return json(response, { items: topics.map(topic => ({ topic })) });
    const [, , , , printer, , lens, operation] = url.pathname.split('/');
    const device = registry.findIndex(item => item.id === printer);
    assert.ok(device >= 0);
    assert.equal(lens, 'default');
    assert.equal(url.search, '');
    calls.push({ printer, operation });
    if (cameraDenied) return response.writeHead(401).end();
    if (printer === deviceDenied) return response.writeHead(403).end();
    if (operation === 'snapshot') {
        if (snapshotFails) return response.writeHead(503).end();
        const frame = frames[device ? 1 : color][0];
        const send = () => response.writeHead(200, { 'Content-Type': 'video/h264', 'Content-Length': frame.length,
            'X-Observed-At': new Date().toISOString() }).end(frame);
        const held = heldSnapshots.get(printer);
        if (held) {
            held.add(send);
            response.on('close', () => held.delete(send));
            return;
        }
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
    let cycle = frames[device ? 1 : color], sequence = 0, suspended = false;
    const timer = setInterval(() => {
        if (suspended) return;
        if (sequence === 0) cycle = frames[device ? 1 : color];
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

function statusData(printer, code = 123) {
    const base = '/api/v1/printers/' + printer + '/cameras/default/';
    const observedAt = new Date().toISOString();
    return {
        connection: { state: 'online' }, job: { observedAt, phase },
        progress: { observedAt, percent: progress, remainingMinutes: 12 },
        feeders: { observedAt, coverage: 'complete', items: [
            { id: 'feeder', type: 'faber.filament-feeder', values: {} },
            { id: 'slot', type: 'faber.filament-slot', parentId: 'feeder', values: { occupied: true, color: '33AA4488' } },
        ] },
        alert: { sources: [{ source: 'hms', coverage: 'complete',
            active: code == null ? [] : [{ alertId: String(code), code, confirmed: true, observedAt }] }] },
        cameras: { observedAt, coverage: 'complete', items: [{ id: 'cameras/default', type: 'faber.camera',
            values: { current: true, available: true, snapshotUrl: base + 'snapshot',
                liveUrl: invalidUrl ? 'https://invalid.example/replay?' + token : base + 'live' } }] },
    };
}

function sample(printer, type = 'update', data = statusData(printer)) {
    statusSocket.send(JSON.stringify({ type, subId: statusSub, printerId: printer, data }));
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

async function exerciseUnsupportedStill(browser, origin) {
    const page = await browser.newPage({ viewport: { width: 375, height: 812 }, isMobile: true, hasTouch: true });
    page.setDefaultTimeout(10000);
    await page.addInitScript(id => {
        localStorage.setItem('faber.lastPage', id);
        localStorage.setItem('faber.cameraPolicy', 'refresh');
        const create = URL.createObjectURL.bind(URL);
        const supports = MediaSource.isTypeSupported.bind(MediaSource);
        window.rejectBlob = window.rejectCodec = true;
        URL.createObjectURL = file => create(window.rejectBlob && file instanceof Blob && file.type === 'video/mp4'
            ? new Blob(['bad']) : file);
        MediaSource.isTypeSupported = type => !window.rejectCodec && supports(type);
    }, ids[0]);
    await page.routeWebSocket('**/api/v1/events', socket => {
        socket.send(JSON.stringify({ type: 'ready' }));
        socket.onMessage(message => {
            const { op, subId } = JSON.parse(message);
            if (op === 'subscribe') socket.send(JSON.stringify({
                type: 'snapshot', subId, printerId: ids[0], data: statusData(ids[0]),
            }));
        });
    });
    calls.length = 0;
    color = 0;
    const failure = page.getByText('截图解码失败，请重试', { exact: true });
    const play = page.getByRole('button', { name: '播放实况' });
    await page.goto(origin);
    await failure.waitFor();
    assert.equal(await picture(page), 'empty');
    assert.equal(await play.isVisible(), true);

    // A manual retry can now use MediaSource even though the Blob still fails.
    await page.evaluate(() => { window.rejectCodec = false; });
    await page.getByRole('button', { name: '刷新截图' }).click();
    await eventually(() => picture(page), 'red');
    assert.equal(await failure.count(), 0);
    await play.click();
    await page.getByText('实况', { exact: true }).waitFor();

    await page.evaluate(() => { window.rejectCodec = true; });
    await page.getByRole('button', { name: '返回截图' }).click();
    await failure.waitFor();
    assert.equal(await picture(page), 'empty');
    await eventually(() => active.size, 0);
    color = 1;
    await page.evaluate(() => { window.rejectBlob = false; });
    await eventually(() => picture(page), 'blue', 18000);
    assert.equal(await failure.count(), 0);
    assert.deepEqual(calls.map(call => call.operation), ['snapshot', 'snapshot', 'live', 'snapshot', 'snapshot']);

    // Unsupported live playback must still fall back to an independently decodable still.
    await play.click();
    await page.getByText('此浏览器无法播放该实况，可查看可用截图').waitFor();
    await page.getByText('截图', { exact: true }).waitFor();
    await eventually(() => picture(page), 'blue');
    await page.close();
    await eventually(() => active.size, 0);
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
        localStorage.setItem('faber.lastPage', '10000000-0000-0000-0000-000000000001');
        let visibility = document.visibilityState;
        Object.defineProperty(document, 'visibilityState', { get: () => visibility });
        window.setReplayVisibility = value => {
            visibility = value;
            document.dispatchEvent(new Event('visibilitychange'));
        };
        if (mobile) {
            // Simulate a mobile demuxer rejecting the first still on a fresh page.
            const original = URL.createObjectURL.bind(URL);
            URL.createObjectURL = object => {
                if (!(object instanceof Blob) || object.type !== 'video/mp4') return original(object);
                URL.createObjectURL = original;
                window.firstStillRejected = true;
                return original(new Blob(['bad']));
            };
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
        socket.send(JSON.stringify({ type: 'ready' }));
        socket.onMessage(message => {
            const command = JSON.parse(message);
            if (command.op === 'subscribe') {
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
    snapshotFails = cameraDenied = refusedLive = invalidUrl = deniedAccess = false;
    snapshotDelay = 0;
    await page.goto(origin);
    assert.equal(await page.evaluate(() => isSecureContext), false);
    await page.getByText('截图', { exact: true }).waitFor().catch(async error => {
        throw new Error(JSON.stringify({ text: await page.locator('body').innerText(), calls, subscriptions, errors }), { cause: error });
    });
    await eventually(() => picture(page), 'red');
    assert.deepEqual(calls.map(call => call.operation), ['snapshot']);
    if (mobile) assert.equal(await page.evaluate(() => window.firstStillRejected), true);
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
    // The live decoder works on some phones where a video Blob is rejected.
    await page.evaluate(() => {
        const original = URL.createObjectURL.bind(URL);
        window.restoreBlob = () => { URL.createObjectURL = original; };
        URL.createObjectURL = object => original(object instanceof Blob ? new Blob(['bad']) : object);
    });
    for (const next of [1, 0]) {
        const count = calls.length;
        color = next;
        snapshotDelay = 300;
        await page.getByRole('button', { name: '返回截图' }).click();
        await page.getByText('正在获取截图…').waitFor();
        assert.equal(await picture(page), 'empty');
        await eventually(() => active.size, 0);
        await page.getByText('截图', { exact: true }).waitFor();
        await eventually(() => picture(page), next ? 'blue' : 'red');
        assert.deepEqual(calls.slice(count).map(call => call.operation), ['snapshot']);
        await page.getByRole('button', { name: '播放实况' }).click();
        await page.getByText('实况', { exact: true }).waitFor();
    }
    await page.evaluate(() => window.restoreBlob());
    snapshotFails = true;
    await page.getByRole('button', { name: '返回截图' }).click();
    await page.getByText('截图获取失败').waitFor();
    assert.equal(await picture(page), 'empty');
    snapshotFails = false;
    await page.getByRole('button', { name: '刷新截图' }).click();
    await page.getByText('截图', { exact: true }).waitFor();
    await eventually(() => picture(page), 'red');
    assert.equal(await page.getByText('截图获取失败').count(), 0);
    await page.getByRole('button', { name: '刷新截图' }).click();
    await eventually(() => pendingSnapshots.size, 1);
    await page.getByRole('button', { name: '播放实况' }).click();
    await page.getByText('实况', { exact: true }).waitFor();
    await eventually(() => pendingSnapshots.size, 0);
    snapshotDelay = 0;
    const player = await page.locator('video').elementHandle();
    const beforeThemes = calls.length;
    const timeBeforeThemes = await player.evaluate(video => video.currentTime);
    const originalStream = [...active][0];
    const swatch = page.locator('faber-parts [data-part-id=slot] rect');
    await swatch.waitFor();
    const originalColor = await swatch.evaluate(rect => getComputedStyle(rect).fill);
    assert.equal(originalColor, 'rgba(51, 170, 68, 0.533)');
    await page.locator('#appearance summary').click();
    await page.locator('#appearance-mode').selectOption('dark');
    await page.locator('#appearance-theme').selectOption('replay');
    await page.waitForFunction(() => getComputedStyle(document.documentElement).getPropertyValue('--faber-radius').trim() === '14px');
    await page.waitForFunction(({ video, position }) => video.isConnected && video.currentTime > position,
        { video: player, position: timeBeforeThemes });
    assert.equal(await swatch.evaluate(rect => getComputedStyle(rect).fill), originalColor);
    const warning = page.locator('.alert-panel[data-warning]');
    await warning.getByText('hms · 123').waitFor();
    assert.equal(await warning.evaluate(element => getComputedStyle(element).color), 'rgb(255, 212, 150)');
    assert.equal(await warning.evaluate(element => getComputedStyle(element).backgroundColor), 'rgb(66, 42, 24)');
    const timeBeforeFallback = await player.evaluate(video => video.currentTime);
    await page.locator('#appearance-theme').selectOption('damaged');
    await page.getByText(/所选主题不可用/).waitFor();
    await page.waitForFunction(() => getComputedStyle(document.documentElement).getPropertyValue('--faber-radius').trim() === '22px');
    await page.waitForFunction(({ video, position }) => video.isConnected && video.currentTime > position,
        { video: player, position: timeBeforeFallback });
    await page.getByRole('button', { name: '恢复默认' }).click();
    await page.locator('#appearance summary').click();
    assert.equal(await swatch.evaluate(rect => getComputedStyle(rect).fill), originalColor);
    assert.deepEqual([...active], [originalStream]);
    assert.equal(calls.length, beforeThemes);
    assert.equal(subscriptions, 1);
    assert.equal(unsubscriptions, 0);
    assert.equal(closed, false);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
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
    await page.getByText('告警 hms · 123', { exact: true }).waitFor();
    const beforeAlertChanges = calls.length;
    const list = page.locator('faber-alerts');
    sample(ids[0], 'update', { alert: statusData(ids[0], 321).alert });
    await page.getByText('告警 hms · 321', { exact: true }).waitFor();
    await eventually(() => page.title(), '⚠ 1 条告警 · 回放甲 · Faber');
    const warningIcon = await page.locator('link[rel=icon]').getAttribute('href');
    sample(ids[0], 'update', { alert: statusData(ids[0], 321).alert });
    await eventually(() => list.locator('li').count(), 1);
    sample(ids[0], 'update', { alert: statusData(ids[0], null).alert });
    await list.locator('.alert-panel').waitFor({ state: 'detached' });
    const missing = { source: 'mc_print_error_code', coverage: 'partial', active: [] };
    const held = statusData(ids[0], 321).alert.sources[0];
    held.active[0].confirmed = false;
    sample(ids[0], 'update', { alert: { sources: [missing, held] } });
    await page.locator('faber-readings').getByText('告警状态待核实').waitFor({ state: 'attached' });
    assert.equal(await list.isVisible(), false);
    assert.equal(await page.locator('.camera-overlay').getByText(/告警/).count(), 0);
    const real = statusData(ids[0], 987654).alert.sources[0];
    real.active[0].attr = 0;
    sample(ids[0], 'update', { alert: { sources: [missing, held, real] } });
    await page.getByText('告警 hms · 987654 · attr 0', { exact: true }).waitFor();
    assert.equal(await list.locator('li').count(), 1);
    await list.getByText('hms · 987654 · attr 0').waitFor({ state: 'attached' });
    sample(ids[0], 'update', { alert: statusData(ids[0], null).alert });
    await list.locator('.alert-panel').waitFor({ state: 'detached' });
    await eventually(() => page.title(), '回放甲 · Faber');
    assert.notEqual(await page.locator('link[rel=icon]').getAttribute('href'), warningIcon);
    assert.equal(await page.getByText('告警 hms · 321', { exact: true }).count(), 0);
    assert.equal(calls.length, beforeAlertChanges);
    assert.equal(active.size, 1);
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
        for (const [button, mode] of [['页面全屏', 'page'], ['沉浸模式', 'theater']]) {
            await page.getByRole('button', { name: button }).click();
            await page.locator('.camera-panel[data-view=' + mode + ']').waitFor();
            await page.locator('body > header').waitFor({ state: 'hidden' });
            await page.getByRole('button', { name: '退出全屏' }).click();
            await page.locator('body > header').waitFor();
        }
        const mount = async id => {
            await page.locator('faber-camera').first().evaluate((source, id) => {
                const camera = document.createElement('faber-camera');
                camera.id = id;
                camera.client = source.client;
                camera.feed = source.feed;
                source.after(camera);
            }, id);
            return page.locator('#' + id);
        };
        const first = await mount('replay-camera-a');
        await first.getByRole('button', { name: '沉浸模式' }).click();
        await page.locator('body > header').waitFor({ state: 'hidden' });
        await first.evaluate(node => node.remove());
        await page.locator('body > header').waitFor();

        const earlier = await mount('replay-camera-b');
        const later = await mount('replay-camera-c');
        await earlier.getByRole('button', { name: '沉浸模式' }).click();
        await later.getByRole('button', { name: '沉浸模式' }).dispatchEvent('click');
        await earlier.evaluate(node => node.remove());
        await later.locator('.camera-panel[data-view=theater]').waitFor();
        assert.equal(await page.locator('body > header').isVisible(), false);
        await later.getByRole('button', { name: '退出全屏' }).click();
        await page.locator('body > header').waitFor();
        await later.evaluate(node => node.remove());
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
    assert.equal(await picture(page), 'empty');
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
        // Deny the next HTTP request when the socket reconnects.
        await visibility('hidden');
        await eventually(() => active.size, 0);
        deniedAccess = true;
        statusSocket.close();
    } else {
        cameraDenied = true;
        [...active][0].drop();
    }
    await page.getByText('无法访问服务', { exact: false }).waitFor();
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

async function exerciseOverview(browser, origin) {
    calls.length = 0;
    deniedAccess = cameraDenied = snapshotFails = invalidUrl = false;
    snapshotDelay = 0;
    phase = 'running';
    progress = 32;
    deviceDenied = ids[0];
    const newId = '10000000-0000-0000-0000-000000000003';
    const thirdId = '10000000-0000-0000-0000-000000000004';
    registry.push({ ...registry[1], id: thirdId, name: '回放丙' });
    const byId = new Map([...ids, thirdId].map((id, index) => [id, statusData(id, 400 + index)]));
    const sessions = [];

    for (const [width, height] of [[1280, 800], [375, 812]]) {
        const context = await browser.newContext({
            viewport: { width, height }, hasTouch: width < 400, isMobile: width < 400,
            storageState: { cookies: [], origins: [{ origin, localStorage: [
                { name: 'faber.cameraPolicy', value: 'live' },
            ] }] },
        });
        const page = await context.newPage();
        page.on('pageerror', error => errors.push(error.message));
        page.on('console', message => {
            if (/Content Security Policy/i.test(message.text())) errors.push(message.text());
        });
        const session = { context, page, filters: [], denied: false };
        sessions.push(session);
        await page.route('**/*', route => {
            const url = new URL(route.request().url());
            assert.equal(url.origin, origin);
            if (session.denied && url.pathname.startsWith('/api/')) return route.fulfill({ status: 401 });
            return route.continue();
        });
        await page.routeWebSocket('**/api/v1/events', socket => {
            socket.send(JSON.stringify({ type: 'ready' }));
            socket.onMessage(message => {
                const { op, subId, printerIds, requestId } = JSON.parse(message);
                if (op !== 'subscribe') return;
                const send = (printerId, data, type = 'update') =>
                    socket.send(JSON.stringify({ type, printerId, subId, data }));
                session.filters.push({ printerIds, send, socket });
                for (const id of printerIds ?? registry.map(item => item.id)) send(id, byId.get(id), 'snapshot');
            });
        });
        await page.goto(origin);
        await page.getByRole('heading', { name: '多机概览' }).waitFor();
        await page.getByText('截图暂不可用').waitFor();
        await eventually(() => page.locator('faber-overview-card canvas:visible').count(), 2);
        await eventually(() => page.title(), '⚠ 3 条告警 · 多机概览 · Faber');
        assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
        assert.equal(session.filters.at(-1).printerIds, undefined);
        assert.ok(!(await page.content()).includes(token));
        if (process.env.FABER_SCREENSHOTS) await page.screenshot({
            path: process.env.FABER_SCREENSHOTS + '/overview-' + width + '.png', fullPage: true,
        });
    }
    assert.ok(calls.length >= 4 && calls.every(call => call.operation === 'snapshot'));
    const [desktop, phone] = sessions;
    const offline = { connection: { state: 'offline' }, alert: null, cameras: null, progress: null };
    byId.set(ids[0], offline);
    for (const session of sessions) {
        const { send } = session.filters.at(-1);
        send(ids[0], offline);
        send(ids[1], { progress: { percent: 67, remainingMinutes: 5 } });
        await session.page.getByText('离线', { exact: true }).waitFor();
        await session.page.getByText(/67%/).waitFor();
        await eventually(() => session.page.title(), '⚠ 2 条告警 · 多机概览 · Faber');
    }
    const restored = statusData(ids[0], 710);
    byId.set(ids[0], restored);
    desktop.filters.at(-1).send(ids[0], restored, 'snapshot');
    await eventually(() => desktop.page.title(), '⚠ 3 条告警 · 多机概览 · Faber');
    await desktop.page.getByRole('button', { name: '查看 ' + names[0] }).click();
    await desktop.page.getByRole('heading', { name: names[0] }).waitFor();
    const disconnected = desktop.filters.at(-1);
    byId.set(ids[0], statusData(ids[0], 711));
    await disconnected.socket.close();
    await desktop.page.locator('faber-alerts').getByText('hms · 711').waitFor();
    assert.equal(await desktop.page.locator('faber-alerts').getByText('hms · 710').count(), 0);

    await desktop.page.reload();
    await desktop.page.getByRole('heading', { name: names[0] }).waitFor();
    await phone.page.reload();
    await phone.page.getByRole('heading', { name: '多机概览' }).waitFor();
    registry[0].name = '回放甲改名';
    await desktop.page.getByRole('heading', { name: '回放甲改名' }).waitFor({ timeout: 14000 });
    assert.equal(await desktop.page.evaluate(() => localStorage.getItem('faber.lastPage')), ids[0]);
    const overview = phone.filters.at(-1);
    const phoneCard = name => phone.page.locator('faber-overview-card').filter({ has: phone.page.getByRole('heading', { name }) });
    const healthy = [phoneCard(names[1]), phoneCard('回放丙')];
    for (const card of healthy) await card.evaluate(node => node.dataset.retained = 'true');
    deviceDenied = undefined;
    for (const id of [...ids, thirdId]) {
        heldSnapshots.set(id, new Set());
        const data = statusData(id, 413);
        data.cameras.items[0].values.resolution = 'changed';
        overview.send(id, data);
        if (id === ids[0]) overview.send(id, data, 'snapshot');
    }
    for (const pending of heldSnapshots.values()) await eventually(() => pending.size, 1);
    const originalRequests = new Map([...heldSnapshots].map(([id, pending]) => [id, [...pending][0]]));
    const oldName = registry.shift().name;
    const old = desktop.filters.at(-1);
    old.send(ids[0], {}, 'snapshot');
    overview.send(ids[0], {}, 'snapshot');
    overview.send(ids[0], statusData(ids[0], 999));
    overview.send(ids[0], statusData(ids[0], 999), 'snapshot');
    await eventually(() => phone.page.locator('faber-overview-card').count(), 2);
    await eventually(() => heldSnapshots.get(ids[0]).size, 0);
    await eventually(() => phone.page.title(), '⚠ 2 条告警 · 多机概览 · Faber');
    overview.send(ids[1], { progress: { percent: 69 } });
    overview.send(thirdId, { progress: { percent: 71 } });
    await healthy[0].getByText(/69%/).waitFor();
    await healthy[1].getByText(/71%/).waitFor();
    await desktop.page.getByRole('heading', { name: '多机概览' }).waitFor();

    registry.unshift({ ...registry[0], name: oldName, id: newId });
    byId.set(newId, statusData(newId, null));
    const replacement = phoneCard(oldName);
    await replacement.waitFor({ timeout: 15000 });
    overview.send(newId, statusData(newId, 999));
    await replacement.getByText('告警状态未知').waitFor();
    overview.send(ids[1], { progress: { percent: 74, remainingMinutes: 6 } });
    overview.send(thirdId, { progress: { percent: 86, remainingMinutes: 3 } });
    await healthy[0].getByText(/74%/).waitFor();
    await healthy[1].getByText(/86%/).waitFor();
    assert.equal(phone.filters.at(-1), overview);
    for (const [index, id] of [ids[1], thirdId].entries()) {
        assert.equal(await healthy[index].getAttribute('data-retained'), 'true');
        const pending = heldSnapshots.get(id);
        assert.ok(pending.has(originalRequests.get(id)));
        heldSnapshots.delete(id);
        for (const send of pending) send();
        await healthy[index].locator('canvas:visible').waitFor();
    }
    heldSnapshots.delete(ids[0]);
    assert.equal(await replacement.locator('canvas:visible').count(), 0);
    overview.send(newId, byId.get(newId), 'snapshot');
    await replacement.getByText('无当前告警').waitFor();
    await replacement.locator('canvas:visible').waitFor();
    assert.equal(await phone.page.title(), '⚠ 2 条告警 · 多机概览 · Faber');

    await desktop.page.getByRole('button', { name: '查看 回放甲改名' }).click();
    await desktop.page.locator('faber-readings').getByText('无当前告警').waitFor({ state: 'attached' });
    assert.equal(await desktop.page.evaluate(() => localStorage.getItem('faber.lastPage')), newId);
    assert.equal(await desktop.page.locator('faber-alerts li').count(), 0);
    await desktop.page.getByLabel('打印机').selectOption(ids[1]);
    await desktop.page.locator('faber-alerts').getByText('hms · 401').waitFor();

    phone.denied = true;
    await phone.filters.at(-1).socket.close();
    await phone.page.getByText('无法访问服务', { exact: false }).waitFor();
    assert.equal(await phone.page.locator('faber-overview-card').count(), 0);
    assert.equal(await phone.page.evaluate(() => localStorage.getItem('faber.accessToken')), null);
    desktop.filters.at(-1).send(ids[1], { alert: statusData(ids[1], 812).alert });
    await desktop.page.locator('faber-alerts').getByText('hms · 812').waitFor();
    for (const session of sessions) await session.context.close();
    assert.deepEqual(errors, []);
}

server.listen(0, '127.0.0.1');
await once(server, 'listening');
const origin = 'http://faber.test:' + server.address().port;
const browser = await chromium.launch({
    channel: process.env.FABER_BROWSER_CHANNEL,
    // Keep the insecure test origin while routing every request directly to the loopback fixture.
    proxy: { server: 'http://127.0.0.1:' + server.address().port },
});
try {
    await exerciseUnsupportedStill(browser, origin);
    await exercise(browser, origin, false);
    await exercise(browser, origin, true);
    await exerciseOverview(browser, origin);
    console.log(`Chrome ${browser.version()} camera, alerts and overview replay passed at 1280×800 and 375×812.`);
} finally {
    await browser.close();
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
}
