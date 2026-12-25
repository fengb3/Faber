// After npm run build, run node tests/layout-browser.mjs with Chrome installed.
// Set FABER_SCREENSHOTS to an existing directory to keep the viewport captures.
// All HTTP and WebSocket calls are fulfilled locally.
import { strict as assert } from 'node:assert';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { chromium } from 'playwright';

const origin = 'http://127.0.0.1:17496';
const printers = ['Studio', 'Studio B'].map((name, i) => ({
    name, id: '10000000-0000-0000-0000-00000000000' + i, driver: 'replay', via: 'lan',
}));
const topics = ['connection', 'job', 'progress', 'alert', 'temperature', 'fans', 'lights', 'feeders', 'cameras'];
const observedAt = '2026-12-22T11:32:00Z';
const film = readFileSync(new URL('./fixtures/blue.h264', import.meta.url));
const frame = film.subarray(0, film.indexOf(Buffer.from([0, 0, 0, 1, 9]), 5));
const group = items => ({ observedAt, coverage: 'complete', items });
const part = (id, type, values, parentId) => ({ id, type: 'faber.' + type, values, parentId });
const many = (n, make) => Array.from({ length: n }, (_, i) => make(i));

function parts(nozzles, fans, slots = 4, lights = 1) {
    return {
        temperature: group([
            ...many(nozzles, i => part('nozzle-' + i, 'thermal-zone', { celsius: i ? 36 : 219, targetCelsius: i ? 0 : 220 })),
            part('bed', 'thermal-zone', { celsius: 55, targetCelsius: 55 }),
            part('chamber', 'temperature', { celsius: 32 }),
        ]),
        fans: group(many(fans, i => part('fans/' + (['part', 'side'][i] ?? i), 'fan', { speedPercent: i ? 0 : 70 }))),
        lights: group(many(lights, i => part(i ? 'lights/' + i : 'lights/chamber', 'light', { mode: 'on' }))),
        feeders: group([part('ams-0', 'filament-feeder', {}),
            ...many(slots, i => part('ams-0/slot-' + i, 'filament-slot', {
                occupied: i !== 3, material: i === 2 ? 'PETG' : 'PLA', color: ['60E0C0', 'F3EEE2', '48515A'][i % 3],
            }, 'ams-0'))]),
    };
}

function sample(id) {
    const lens = '/api/v1/printers/' + id + '/cameras/default/';
    return {
        connection: { state: 'online' },
        job: { observedAt, jobName: 'Cable guide.gcode', phase: 'running', state: 'RUNNING' },
        progress: { observedAt, percent: 63, layer: 107, totalLayers: 170, remainingMinutes: 18 },
        alert: { sources: [{ source: 'hms', coverage: 'partial', active: [] }] },
        cameras: group([part('cameras/default', 'camera', {
            current: true, available: true, snapshotUrl: lens + 'snapshot', liveUrl: lens + 'live',
        })]),
        ...parts(2, 2),
    };
}

async function exercise(browser, width, height) {
    const page = await browser.newPage({
        viewport: { width, height }, hasTouch: width < 500, isMobile: width < 500, colorScheme: 'dark',
        storageState: { cookies: [], origins: [{ origin, localStorage: [
            { name: 'faber.lastPage', value: printers[0].id }, { name: 'faber.accessToken', value: 'layout-test' },
        ] }] },
    });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    page.setDefaultTimeout(6000);
    await page.route('**/*', route => {
        const url = new URL(route.request().url());
        assert.equal(url.origin, origin);
        switch (url.pathname) {
            case '/':
            case '/dashboard.css':
            case '/dashboard.js':
                return route.fulfill({ path: join('dist', url.pathname === '/' ? 'index.html' : url.pathname.slice(1)) });
            case '/dashboard-themes/catalog':
                return route.fulfill({ json: { themes: [], unavailable: [], custom: 'absent' } });
            case '/api/v1/printers':
                return route.fulfill({ json: { items: printers } });
            case '/api/v1/topics':
                return route.fulfill({ json: { items: topics.map(name => ({ topic: 'printer.' + name })) } });
            default:
                assert.ok(url.pathname.endsWith('/snapshot'));
                return route.fulfill({ body: frame, headers: { 'Content-Type': 'video/h264',
                    'Content-Length': String(frame.length), 'X-Observed-At': observedAt } });
        }
    });
    let update;
    await page.routeWebSocket('**/api/v1/events', socket => {
        socket.send(JSON.stringify({ type: 'ready' }));
        socket.onMessage(message => {
            const { op, requestId, subId, printerIds } = JSON.parse(message);
            if (op !== 'subscribe') return;
            const printerId = printerIds[0];
            update = (data, type = 'update') => socket.send(JSON.stringify({ type, subId, printerId, data }));
            update(sample(printerId), 'snapshot');
        });
    });
    const capture = async name => {
        await page.evaluate(() => window.scrollTo(0, 0));
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
        if (process.env.FABER_SCREENSHOTS) await page.screenshot({
            path: join(process.env.FABER_SCREENSHOTS, name + '-' + width + '.png'), animations: 'disabled',
        });
    };
    const card = id => page.locator('[data-part-id="' + id + '"]');
    const bottom = async locator => Math.round(await locator.evaluate(node => node.getBoundingClientRect().bottom));
    await page.goto(origin);
    assert.equal(await page.evaluate(() => localStorage.getItem('faber.accessToken')), 'layout-test');
    await page.getByText('截图', { exact: true }).waitFor();
    await page.locator('faber-readings').getByText('告警状态待核实').waitFor({ state: 'attached' });
    assert.equal(await page.locator('faber-alerts').isVisible(), false);
    assert.equal(await page.title(), 'Studio · Faber');
    await capture('no-active-alert');
    await card('ams-0/slot-3').waitFor();
    await capture('dual');
    const camera = await bottom(page.locator('.camera-panel'));
    const slot = await bottom(card('ams-0/slot-3'));
    console.log({ width, height, camera, slot });
    assert.ok(camera <= height && slot <= height);
    assert.equal(await page.locator('faber-strip[overflow]').count(), 0);
    const task = await page.locator('.task').boundingBox();
    const stage = await page.locator('.camera-stage').boundingBox();
    if (width > 500) {
        assert.ok(stage.x < task.x && Math.abs(task.y - stage.y) < 2);
        assert.ok(stage.width / width > .5 && stage.width / width < .57);
    } else assert.ok(task.y < stage.y && stage.y < (await card('bed').boundingBox()).y);
    for (const media of ['canvas', 'video'])
        assert.equal(await page.locator('.camera-stage ' + media).evaluate(node => getComputedStyle(node).objectFit), 'contain');
    await page.emulateMedia({ colorScheme: 'light' });
    update(parts(1, 0));
    await card('nozzle-1').waitFor({ state: 'detached' });
    assert.equal(await page.locator('section[data-kind=fans]').count(), 0);
    await capture('single');
    await page.emulateMedia({ colorScheme: 'dark' });
    update(parts(9, 2));
    const view = page.locator('.zones faber-strip[overflow] .viewport');
    await view.waitFor();
    const bed = await card('bed').boundingBox();
    await view.press('End');
    const atEnd = () => view.evaluate(node => node.scrollLeft + node.clientWidth >= node.scrollWidth - 1);
    assert.ok(await atEnd());
    await capture('nine');
    await view.press('Home');
    assert.equal(await view.evaluate(node => node.scrollLeft), 0);
    if (width === 390) {
        const client = await page.context().newCDPSession(page);
        const box = await view.boundingBox();
        const touch = (type, fraction) => client.send('Input.dispatchTouchEvent', {
            type, touchPoints: fraction ? [{ x: box.x + fraction * box.width, y: box.y + box.height / 2 }] : [],
        });
        await touch('touchStart', .9);
        for (const x of [.7, .5, .3, .1]) await touch('touchMove', x);
        await touch('touchEnd');
        await page.waitForFunction(node => node.scrollLeft > 0, await view.elementHandle());
        await client.detach();
        await view.press('Home');
    }
    const next = page.getByRole('button', { name: '喷嘴与其他温区下一页' });
    for (let i = 0; i < 9 && !(await atEnd()); ++i) await next.click();
    assert.ok(await atEnd());
    assert.equal((await card('bed').boundingBox()).x, bed.x);
    await view.focus();
    const changed = parts(9, 2);
    changed.temperature.items[8].values.celsius = null;
    update(changed);
    await card('nozzle-8').getByText('缺测').waitFor();
    assert.ok(await atEnd());
    assert.ok(await view.evaluate(node => node.matches(':focus')));
    await view.press('Home');
    update(parts(12, 7, 16, 6));
    await page.locator('faber-strip[overflow]').nth(3).waitFor();
    for (const region of await page.locator('faber-strip .viewport').all()) {
        await region.press('End');
        assert.ok(await region.evaluate(node => node.scrollLeft > 0 && node.scrollLeft + node.clientWidth >= node.scrollWidth - 1));
    }
    await capture('many');
    // Keep the mobile layout viewport fixed while capturing the lower part of the page.
    if (process.env.FABER_SCREENSHOTS) {
        await page.locator('faber-parts').evaluate(node => node.scrollIntoView({ block: 'end' }));
        await page.screenshot({ path: join(process.env.FABER_SCREENSHOTS, 'many-parts-' + width + '.png') });
    }
    assert.ok(await atEnd());
    await page.getByRole('button', { name: '喷嘴与其他温区上一页' }).click();
    assert.ok(!(await atEnd()));
    const alert = { sources: [{ source: 'hms', coverage: 'partial', observedAt,
        active: [{ alertId: 'one', code: 517, confirmed: true }] }] };
    update({ alert });
    await page.locator('faber-alerts').getByText('hms · 517').waitFor();
    await capture('confirmed-alert');
    update({ connection: { state: 'offline' } });
    await page.getByText('部件读数已失效').waitFor();
    assert.equal(await page.locator('faber-alerts').isVisible(), false);
    await page.locator('faber-readings').getByText('告警状态未知').waitFor({ state: 'attached' });
    update({ ...sample(printers[0].id), alert }, 'snapshot');
    await page.locator('faber-alerts').getByText('hms · 517').waitFor();
    await page.getByLabel('打印机', { exact: true }).selectOption(printers[1].id);
    await page.getByText('截图', { exact: true }).waitFor();
    assert.equal(await card('nozzle-8').count(), 0);
    assert.equal(await page.locator('faber-alerts').isVisible(), false);
    update({ ...parts(9, 1), cameras: { ...group([]), coverage: 'unsupported' } });
    await page.locator('.camera-panel[data-empty]').waitFor();
    await card('nozzle-8').waitFor();
    assert.equal(await page.locator('.zones .viewport').evaluate(node => node.scrollLeft), 0);
    await capture('no-camera');
    assert.ok((await page.locator('.task').boundingBox()).width > width * .7);
    update({ temperature: group([]), lights: group([]), fans: group([]), feeders: group([]) });
    await page.locator('faber-parts[data-empty]').waitFor({ state: 'attached' });
    assert.equal(await page.locator('faber-parts').isVisible(), false);
    const missing = { ...group([]), coverage: 'partial' };
    update({ fans: missing, lights: group([part('light', 'light', { mode: null })]) });
    await page.getByRole('region', { name: /风扇/ }).getByText('暂无读数').waitFor();
    await card('light').getByText('模式缺测').waitFor();
    const cameraOnly = sample(printers[1].id).cameras;
    delete cameraOnly.items[0].values.snapshotUrl;
    update({ cameras: cameraOnly });
    await page.getByText('当前镜头未提供截图').waitFor();
    assert.equal(await page.locator('.camera-panel[data-empty]').count(), 0);
    await page.getByText('部件详情').click();
    await page.locator('faber-parts').getByText(/观测于/).first().waitFor();
    const longName = 'very-long-'.repeat(32) + '.gcode';
    update({ job: { observedAt, jobName: longName, phase: 'running' } });
    await page.getByText(longName, { exact: true }).waitFor();
    await page.getByText('任务详情').click();
    await page.evaluate(() => document.documentElement.style.fontSize = '24px');
    await page.setViewportSize({ width: 320, height: 600 });
    await capture('zoom');
    assert.ok(await page.getByText(longName, { exact: true }).evaluate(node => node.scrollWidth <= node.clientWidth + 1));
    assert.deepEqual(errors, []);
    await page.close();
}

const browser = await chromium.launch({ channel: process.env.FABER_BROWSER_CHANNEL ?? 'chrome' });
try {
    for (const [width, height] of [[1280, 720], [1440, 900], [390, 844]]) await exercise(browser, width, height);
} finally {
    await browser.close();
}
