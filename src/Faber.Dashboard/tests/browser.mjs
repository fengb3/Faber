// Exercise the real CLI, HTTP routes, WebSocket and Moonraker plugin in an isolated home.
import { strict as assert } from 'node:assert';
import { execFileSync } from 'node:child_process';
import { EventEmitter, once } from 'node:events';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { chromium } from 'playwright';

const cli = resolve(process.argv[2]);
const home = mkdtempSync(join(tmpdir(), 'faber-dashboard-'));
const env = { ...process.env, FABER_HOME: home };
const baseTopics = ['printer.connection', 'printer.job', 'printer.progress'];
const dashboardTopics = [...baseTopics, 'printer.alert', 'printer.cameras', 'printer.fans', 'printer.feeders',
    'printer.lights', 'printer.temperature'].sort();
delete env.FABER_MOONRAKER_API_KEY;
delete env.FABER_BAMBU_ACCESS_CODE;
function run(...args) {
    return JSON.parse(execFileSync(cli, args, { env, timeout: 20000, encoding: 'utf8' }));
}

let progress = 0;
let available = true;
const printer = createServer((_, res) => {
    if (!available) return res.destroy();
    res.end(JSON.stringify({ result: { status: {
        print_stats: { state: 'printing', filename: 'Demo.gcode', info: { current_layer: 0, total_layer: 180 } },
        display_status: { progress },
    } } }));
});

async function listen(server) {
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    return server.address().port;
}

async function exercise(browser, origin) {
    const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
    page.setDefaultTimeout(12000);
    const failures = [], commands = [], frames = [];
    page.on('pageerror', () => failures.push('page error'));
    page.on('console', message => {
        if (/Content Security Policy/i.test(message.text())) failures.push('CSP');
    });
    const localOnly = route => {
        if (new URL(route.request().url()).origin === origin) return route.continue();
        failures.push('external request');
        return route.abort();
    };
    await page.route('**/*', localOnly);
    page.on('websocket', socket => {
        assert.equal(socket.url(), origin.replace('http:', 'ws:') + '/api/v1/events');
        socket.on('framesent', frame => {
            const { op, topics } = JSON.parse(frame.payload);
            if (op === 'subscribe') assert.deepEqual(topics, dashboardTopics);
            commands.push(op);
        });
        socket.on('framereceived', frame => {
            const { type, data } = JSON.parse(frame.payload);
            frames.push({ type, state: data?.connection?.state, percent: data?.progress?.percent });
        });
    });
    const capture = async name => {
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
        if (process.env.FABER_SCREENSHOTS)
            await page.screenshot({ path: join(process.env.FABER_SCREENSHOTS, name + '.png'), fullPage: true });
    };
    const pair = async () => {
        const { code } = run('serve', 'pair', '--client-name', 'browser-test');
        await page.locator('#code').fill(code);
        await page.locator('form button').click();
    };
    const revoke = async (offline = false) => {
        const [{ clientId }] = run('serve', 'clients');
        run('serve', 'revoke', '--client-id', clientId);
        if (offline) await page.context().setOffline(false);
        await page.getByText('授权已失效', { exact: false }).waitFor();
        assert.equal(await page.locator('faber-readings, faber-progress, faber-parts, faber-camera, faber-alerts').count(), 0);
        assert.equal(await page.evaluate(() => localStorage.getItem('faber.accessToken')), null);
        assert.ok(!(await page.content()).includes('Demo'));
    };

    await page.goto(origin);
    await page.locator('#code').waitFor();
    await capture('desktop-pair');
    await page.setViewportSize({ width: 375, height: 812 });
    await capture('mobile-pair');
    await page.locator('#code').fill('0000000000000000');
    await page.locator('form button').click();
    await page.getByText('配对码无效', { exact: false }).waitFor();
    await pair();
    await page.getByText('尚未登记打印机').waitFor();
    await capture('mobile-empty');
    await revoke();
    await pair();
    await page.getByText('尚未登记打印机').waitFor();
    run('printer', 'register', 'moonraker', '--printerName', 'Demo', '--host', '127.0.0.1:' + printer.address().port);
    await page.reload();
    const dial = page.locator('faber-progress');
    const list = page.locator('faber-readings');
    await dial.getByText('0%', { exact: true }).waitFor();
    await list.getByText('0%', { exact: true }).waitFor();
    await list.getByText('Demo.gcode').waitFor();
    await list.getByText('0 / 180').waitFor();
    await page.locator('faber-parts').getByText('暂无读数', { exact: true }).first().waitFor();
    assert.ok(frames.some(frame => frame.type === 'snapshot'));
    progress = 0.68;
    await dial.getByText('68%').waitFor();
    await list.getByText('68%').waitFor();
    await capture('mobile-detail');
    await page.setViewportSize({ width: 1280, height: 800 });
    await capture('desktop-detail');
    const removed = await dial.elementHandle();
    await removed.evaluate(element => element.remove());
    progress = 0.79;
    await list.getByText('79%').waitFor();
    await removed.evaluate(element => document.querySelector('.canvas').append(element));
    await dial.getByText('79%').waitFor();
    await dial.evaluate(element => element.remove());
    assert.equal(commands.filter(op => op === 'subscribe').length, 1);
    assert.ok(!commands.includes('unsubscribe'));
    await list.evaluate(element => element.remove());
    await page.locator('faber-parts').evaluate(element => element.remove());
    await page.locator('faber-camera').evaluate(element => element.remove());
    // The browser tab title continues to use the same subscription.
    assert.equal(commands.filter(op => op === 'subscribe').length, 1);
    assert.ok(!commands.includes('unsubscribe'));
    await page.reload();
    await list.getByText('79%').waitFor();
    await page.setViewportSize({ width: 375, height: 812 });
    progress = 0.30;
    await dial.getByText('30%').waitFor();
    // A second browser stays online so we know the service has sampled 65% before reconnect.
    const witness = await browser.newPage({ storageState: await page.context().storageState() });
    await witness.route('**/*', localOnly);
    await witness.goto(origin);
    await witness.locator('faber-progress').getByText('30%').waitFor();
    await page.context().setOffline(true);
    await list.getByText(/服务连接中断.*已失效/).waitFor();
    await dial.getByText('读数已失效').waitFor();
    await capture('mobile-stale');
    progress = 0.65;
    await witness.locator('faber-progress').getByText('65%').waitFor();
    await list.getByText('30%').waitFor();
    assert.deepEqual(await page.evaluate(() => Object.keys(localStorage).sort()), ['faber.accessToken', 'faber.lastPage']);
    frames.length = 0;
    await page.context().setOffline(false);
    await dial.getByText('65%').waitFor();
    await list.getByText('65%').waitFor();
    assert.equal(frames.find(frame => frame.type === 'snapshot')?.percent, 65);
    assert.equal(await list.getByRole('status').count(), 0);
    available = false;
    await list.getByText(/打印机连接中断.*已失效/).waitFor();
    await dial.getByText('65%').waitFor();
    progress = 0.88;
    available = true;
    await list.getByText('88%').waitFor();
    assert.ok(frames.some(frame => frame.type === 'snapshot' && frame.percent === 88));
    assert.equal(await list.getByRole('status').count(), 0);
    // The disconnected browser misses the invalidation when a registration changes target.
    const replacement = createServer((_, response) => response.destroy());
    try {
        const port = await listen(replacement);
        await witness.locator('faber-progress').getByText('88%').waitFor();
        await page.context().setOffline(true);
        await list.getByText(/服务连接中断.*已失效/).waitFor();
        run('printer', 'connection', 'set', '--printerName', 'Demo', '--via', 'lan', '--host', '127.0.0.1:' + port);
        await witness.locator('faber-readings').getByText('重新连接中').waitFor();
        frames.length = 0;
        await page.context().setOffline(false);
        await list.getByText('重新连接中').waitFor();
        assert.equal(frames.find(frame => frame.type === 'snapshot')?.state, 'reconnecting');
        assert.equal(await list.getByText('Demo.gcode').count(), 0);
        assert.equal(await dial.getByText('88%').count(), 0);
    } finally {
        replacement.close();
        await witness.close();
    }
    await revoke();
    // No device ID or credential. The service can report this before any LAN I/O.
    run('printer', 'remove', '--printerName', 'Demo');
    run('printer', 'register', 'bambu', '--printerName', 'Incomplete', '--host', '127.0.0.1');
    await pair();
    await list.getByText('未配置', { exact: true }).waitFor();
    assert.ok(frames.some(frame => frame.type === 'snapshot' && frame.state === 'unconfigured'));
    await revoke();
    run('printer', 'remove', '--printerName', 'Incomplete');
    run('printer', 'register', 'moonraker', '--printerName', 'Demo', '--host', '127.0.0.1:' + printer.address().port);
    await pair();
    await list.getByText('88%').waitFor();
    await replayParts(browser, page, origin, localOnly);
    await replayJobs(page, capture);
    await page.context().setOffline(true);
    await list.getByText(/服务连接中断.*已失效/).waitFor();
    await revoke(true);
    assert.deepEqual(failures, []);
    console.log(browser.version(), 'desktop and mobile viewport checks passed');
}

async function exerciseThemes(browser, origin, width) {
    const single = join(home, 'themes', 'mist.css');
    const pack = join(home, 'themes', 'studio');
    mkdirSync(join(pack, 'assets'), { recursive: true });
    writeFileSync(single, ':root { --faber-radius: 15px }');
    writeFileSync(join(pack, 'theme.json'), JSON.stringify({
        id: 'studio', name: '回放主题包', version: '1.0', interfaceVersion: 1, assets: ['assets/paper.png', 'assets/probe.woff'],
    }));
    const png = join(pack, 'assets', 'paper.png');
    const imageBytes = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/lJ0AAAAASUVORK5CYII=', 'base64');
    const woff = join(pack, 'assets', 'probe.woff');
    const fontBytes = readFileSync(new URL('./fixtures/probe.woff', import.meta.url));
    writeFileSync(png, imageBytes);
    writeFileSync(woff, fontBytes);
    const packageCss = radius => `
        @font-face { font-family: "Probe"; src: url(assets/probe.woff) format("woff") }
        :root { --faber-radius: ${radius}px }
        header { background-image: url(assets/paper.png); font-family: "Probe", sans-serif }
    `;
    writeFileSync(join(pack, 'theme.css'), packageCss(30));
    writeFileSync(join(home, 'custom.css'), ':root { --faber-font: monospace }');
    const page = await browser.newPage({
        viewport: { width, height: width === 375 ? 812 : 800 }, colorScheme: 'light',
        hasTouch: width === 375, isMobile: width === 375,
    });
    const failures = [];
    await page.route('**/*', route => {
        if (new URL(route.request().url()).origin === origin) return route.continue();
        failures.push('external request');
        return route.abort();
    });
    page.on('pageerror', error => failures.push(error.message));
    page.on('console', message => {
        if (/Content Security Policy/i.test(message.text())) failures.push('CSP');
    });
    const selectMode = value => page.locator('#appearance-mode').selectOption(value);
    const selectTheme = value => page.locator('#appearance-theme').selectOption(value);
    const button = label => page.getByRole('button', { name: label, exact: true });
    const style = (property, expected) => page.waitForFunction(
        ([property, expected]) => getComputedStyle(document.documentElement).getPropertyValue(property).trim() === expected,
        [property, expected]);
    try {
        await page.goto(origin);
        await style('--faber-font', 'monospace');
        await style('background-color', 'rgb(244, 247, 247)');
        await page.emulateMedia({ colorScheme: 'dark' });
        await style('background-color', 'rgb(16, 24, 25)');
        const summary = page.locator('#appearance summary');
        await summary.focus();
        await summary.press('Enter');
        await selectMode('light');
        await style('background-color', 'rgb(244, 247, 247)');
        await selectTheme('mist');
        await style('--faber-radius', '15px');
        await button('取消预览').click();
        await style('background-color', 'rgb(16, 24, 25)');
        await style('--faber-radius', '22px');
        await selectTheme('mist');
        await button('保留外观').click();
        const releaseCatalog = Promise.withResolvers();
        await page.route('**/dashboard-themes/catalog', async route => {
            await releaseCatalog.promise;
            await route.continue();
        }, { times: 1 });
        await page.reload();
        await summary.click();
        assert.equal(await page.locator('#appearance-theme').isDisabled(), true);
        await selectMode('dark');
        if (width === 1280) await button('保留外观').click();
        releaseCatalog.resolve();
        await style('--faber-radius', '15px');
        if (width === 375) await button('保留外观').click();
        await page.reload();
        await style('--faber-radius', '15px');
        await page.emulateMedia({ colorScheme: 'light' });
        await style('background-color', 'rgb(16, 24, 25)');
        await summary.click();

        const assetUrl = (response, path) => response.url().includes('/studio/rev-') && response.url().endsWith('/assets/' + path);
        const resource = page.waitForResponse(response => assetUrl(response, 'paper.png'));
        const font = page.waitForResponse(response => assetUrl(response, 'probe.woff'));
        await selectTheme('studio');
        assert.equal((await resource).status(), 200);
        assert.equal((await font).status(), 200);
        await style('--faber-radius', '30px');
        assert.equal(await page.locator('header').evaluate(async element => {
            const image = new Image();
            image.src = getComputedStyle(element).backgroundImage.slice(5, -2);
            await image.decode();
            return image.naturalWidth;
        }), 1);
        await button('保留外观').click();
        await page.reload();
        await style('--faber-radius', '30px');
        await page.emulateMedia({ colorScheme: 'light' });
        await style('background-color', 'rgb(16, 24, 25)');

        await summary.click();
        assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
        writeFileSync(join(pack, 'theme.css'), packageCss(31));
        const goodPath = page.waitForResponse(response => assetUrl(response, 'paper.png'));
        await button('刷新主题列表').click();
        await style('--faber-radius', '31px');

        const previousImage = (await goodPath).url();
        const broken = page.waitForResponse(response => assetUrl(response, 'paper.png') && response.url() !== previousImage);
        writeFileSync(png, imageBytes.subarray(0, 8));
        await button('刷新主题列表').click();
        assert.equal((await broken).status(), 200);
        await page.getByText(/内置主题.*图片和字体/).waitFor();
        await style('--faber-radius', '22px');
        writeFileSync(png, imageBytes);
        await button('刷新主题列表').click();
        await style('--faber-radius', '31px');

        writeFileSync(woff, fontBytes.subarray(0, 4));
        await button('刷新主题列表').click();
        await page.getByText(/内置主题.*图片和字体/).waitFor();
        await style('--faber-radius', '22px');
        writeFileSync(woff, fontBytes);
        await button('刷新主题列表').click();
        await style('--faber-radius', '31px');

        const olderPng = Promise.withResolvers();
        const releasePng = Promise.withResolvers();
        await page.route('**/studio/rev-*/assets/paper.png', async route => {
            olderPng.resolve(route.request().url());
            await releasePng.promise;
            await route.continue();
        }, { times: 1 });
        await button('刷新主题列表').click();
        const previousRequest = await olderPng.promise;
        await selectTheme('mist');
        await style('--faber-radius', '15px');
        const lateImage = page.waitForResponse(response => response.url() === previousRequest);
        releasePng.resolve();
        assert.equal(await (await lateImage).finished(), null);
        await style('--faber-radius', '15px');
        assert.equal(await page.locator('#appearance-theme').inputValue(), 'mist');
        await button('取消预览').click();
        await style('--faber-radius', '31px');

        rmSync(png);
        await button('刷新主题列表').click();
        await page.getByText(/所选主题不可用/).waitFor();
        await style('--faber-radius', '22px');
        await selectTheme('mist');
        await style('--faber-radius', '15px');
        mkdirSync(join(home, 'themes', 'mist'));
        writeFileSync(join(home, 'themes', 'mist', 'theme.css'), ':root { --faber-radius: 12px }');
        await button('刷新主题列表').click();
        await page.waitForFunction(() => !Array.from(document.querySelectorAll('#appearance-theme option')).some(option => option.value === 'mist'));
        await style('--faber-radius', '22px');
        await button('恢复默认').click();
        await style('background-color', 'rgb(244, 247, 247)');
        await page.reload();
        await page.waitForFunction(() => !document.querySelector('#appearance-theme').disabled);
        assert.notEqual(await page.locator('html').evaluate(element => getComputedStyle(element).fontFamily), 'monospace');

        // Direct recovery remains available even if a saved stylesheet hides its own controls.
        writeFileSync(join(home, 'themes', 'hidden.css'), '.appearance { display:none }');
        await page.evaluate(() => localStorage.setItem('faber.appearance', JSON.stringify({
            theme: 'hidden', mode: 'dark', custom: true,
        })));
        await page.reload();
        await page.locator('link[href*="/hidden/rev-"][media=all]').waitFor({ state: 'attached' });
        await page.goto(origin + '/?theme=default');
        await summary.waitFor();
        await style('background-color', 'rgb(244, 247, 247)');
        assert.equal(await page.locator('link[href*="/hidden/rev-"]').count(), 0);
        assert.deepEqual(failures, []);
    } finally {
        await page.close();
        rmSync(join(home, 'themes'), { recursive: true, force: true });
        rmSync(join(home, 'custom.css'), { force: true });
    }
    console.log(`Offline themes passed at ${width}px with delayed discovery, damaged PNG and WOFF recovery, and a late old resource.`);
}

// Replay the 0.3.5 service frames while retaining actual static asset hosting and CSP.
async function replayParts(browser, paired, origin, localOnly) {
    const page = await browser.newPage({ storageState: await paired.context().storageState() });
    page.setDefaultTimeout(12000);
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => {
        if (/Content Security Policy/i.test(message.text())) errors.push('CSP');
    });
    await page.route('**/*', localOnly);
    let revoked = false;
    const devices = [{ id: 'first', name: 'Dual nozzle', driver: 'bambu', via: 'lan' },
        { id: 'second', name: 'Single slot', driver: 'demo', via: 'lan' }];
    await page.route('**/api/v1/printers', route => revoked
        ? route.fulfill({ status: 401 }) : route.fulfill({ json: { items: devices } }));
    await page.route('**/api/v1/topics?*', route => {
        const id = new URL(route.request().url()).searchParams.get('printerId');
        const topics = id === 'first' ? dashboardTopics : [...baseTopics, 'printer.feeders', 'printer.lights'].sort();
        return route.fulfill({ json: { items: topics.map(topic => ({ topic })) } });
    });
    const events = new EventEmitter();
    const commands = [];
    await page.routeWebSocket('**/api/v1/events', route => {
        route.onMessage(message => {
            const { op, requestId, subId, printerIds, topics } = JSON.parse(message);
            commands.push(op);
            if (op === 'auth') route.send(JSON.stringify({ type: 'ready', requestId }));
            if (op !== 'subscribe') return;
            const [id] = printerIds;
            assert.deepEqual(topics, id === 'first' ? dashboardTopics
                : [...baseTopics, 'printer.feeders', 'printer.lights'].sort());
            events.emit('subscribe', id, route, (data, type = 'snapshot', printerId = id) =>
                route.send(JSON.stringify({ type, subId, printerId, data })));
        });
    });
    let socket, send;
    async function subscribe(id, action) {
        const next = once(events, 'subscribe', { signal: AbortSignal.timeout(12000) });
        const [[actual, connection, data]] = await Promise.all([next, action()]);
        assert.equal(actual, id);
        socket = connection;
        send = data;
    }

    await page.addInitScript(() => localStorage.setItem('faber.lastPage', 'first'));
    const panel = page.locator('faber-parts');
    const independent = page.locator('faber-part');
    const card = id => panel.locator(`[data-part-id="${id}"]`);
    const see = (locator, text) => locator.getByText(text, { exact: true }).waitFor();
    const connection = { state: 'online' };
    const group = (items, coverage = 'complete') => ({ observedAt: '2026-12-22T01:05:00Z', coverage, items });
    const item = (id, type, values, parentId) => ({ id, type: 'faber.' + type, values, parentId });
    const values = {
        connection,
        job: { phase: 'running', jobName: 'Replay.gcode' },
        progress: { percent: 31 },
        temperature: group([
            item('nozzle-0', 'thermal-zone', { celsius: 39.5, targetCelsius: 0 }),
            item('nozzle-1', 'thermal-zone', { celsius: null, targetCelsius: 220 }),
            item('bed', 'thermal-zone', { celsius: 0 }),
            item('chamber', 'temperature', { celsius: 26 }),
        ], 'partial'),
        fans: group([item('fans/part', 'fan', { speedPercent: 0 }), item('fans/side', 'fan', { speedPercent: null })]),
        lights: group([item('lights/chamber', 'light', { mode: 'flashing' }), item('lights/service', 'light', { mode: null })]),
        feeders: group([
            item('multi', 'filament-feeder', {}), item('external', 'filament-feeder', {}),
            item('black', 'filament-slot', { occupied: true, material: 'PLA', color: '000000FF' }, 'multi'),
            item('empty', 'filament-slot', { occupied: false, material: 'PETG', color: 'FFFFFF' }, 'multi'),
            item('unknown', 'filament-slot', { occupied: null, material: 'PETG', color: 'AA33DD88' }, 'multi'),
            item('single', 'filament-slot', { occupied: true, material: 'ABS', color: '#33AA44' }, 'external'),
        ], 'partial'),
    };

    try {
        for (const width of [1280, 375]) {
            await page.setViewportSize({ width, height: width === 1280 ? 800 : 812 });
            const subscriptions = commands.filter(op => op === 'subscribe').length;
            await subscribe('first', () => page.goto(origin));
            await see(panel.getByRole('region', { name: '温度' }), '等待读数');
            send(values);
            await see(card('nozzle-0'), '目标 0 °C');
            await see(card('nozzle-1'), '缺测');
            await see(card('nozzle-1'), '目标 220 °C');
            await see(card('bed'), '0 °C');
            await see(card('bed'), '目标 未提供');
            await see(card('chamber'), '26 °C');
            await see(card('fans/part'), '档位 0%');
            await see(card('fans/side'), '状态缺测');
            await see(card('lights/chamber'), '闪烁');
            await see(card('lights/service'), '模式缺测');
            await see(card('black'), '已占用');
            await see(card('empty'), '空槽');
            assert.equal(await card('empty').locator('rect').count(), 0);
            await see(card('unknown'), '占用未知');
            assert.equal(await card('unknown').locator('rect').getAttribute('fill'), '#AA33DD88');
            assert.equal(await card('single').locator('rect').getAttribute('fill'), '#33AA44');
            assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
            if (process.env.FABER_SCREENSHOTS)
                await page.screenshot({ path: join(process.env.FABER_SCREENSHOTS, `parts-${width}.png`), fullPage: true });
            assert.equal(await panel.locator('button:not(.paging button), input, select').count(), 0);

            await panel.evaluate(element => {
                for (const [kind, id] of [['temperature', 'nozzle-0'], ['fans', 'fans/part'],
                    ['lights', 'lights/chamber'], ['feeders', 'unknown']]) {
                    const part = document.createElement('faber-part');
                    part.setAttribute('kind', kind);
                    part.setAttribute('entity-id', id);
                    part.feed = element.feed;
                    document.querySelector('main').append(part);
                }
            });
            for (const [index, id] of ['nozzle-0', 'fans/part', 'lights/chamber', 'unknown'].entries()) {
                const single = independent.nth(index).locator('dl');
                await single.waitFor();
                assert.equal(await single.locator('dt').innerText(), id);
                assert.equal(await card(id).locator('dt').getAttribute('title'), id);
                assert.deepEqual(await single.locator('dd').allTextContents(), await card(id).locator('dd').allTextContents());
            }
            assert.equal(commands.filter(op => op === 'subscribe').length, subscriptions + 1);
            send({ temperature: null }, 'update');
            await independent.first().getByText(/暂无读数/).waitFor();
            assert.equal(await card('nozzle-0').count(), 0);
            await see(card('lights/chamber'), '闪烁');

            await subscribe('first', () => socket.close());
            await see(panel, '部件读数已失效');
            await see(card('black'), '已占用');
            await page.locator('#appearance summary').click();
            await page.locator('#appearance-mode').selectOption('dark');
            const stale = panel.getByText('部件读数已失效');
            assert.equal(await stale.evaluate(element => getComputedStyle(element).color), 'rgb(255, 212, 150)');
            assert.equal(await card('black').locator('rect').evaluate(element => getComputedStyle(element).fill), 'rgb(0, 0, 0)');
            await page.getByRole('button', { name: '取消预览' }).click();
            await page.locator('#appearance summary').click();
            send(values, 'update');
            send(values, 'snapshot', 'second');
            send({ connection: { state: 'reconnecting' }, temperature: null, feeders: null });
            await panel.getByText('部件读数已失效').waitFor({ state: 'hidden' });
            assert.equal(await card('black').count(), 0);
            send({ ...values, temperature: group([item('bed', 'thermal-zone', { celsius: 51 })]) });
            await see(card('bed'), '51 °C');
            assert.equal(await card('nozzle-0').count(), 0);
            await see(page.locator('faber-readings'), 'Replay.gcode');

            const unsubscribed = commands.filter(op => op === 'unsubscribe').length;
            await subscribe('second', () => page.getByLabel('打印机').selectOption('second'));
            assert.equal(commands.filter(op => op === 'unsubscribe').length, unsubscribed + 1);
            assert.equal(await independent.locator('dl').count(), 0);
            send({ connection, lights: group([], 'unsupported'), feeders: group([
                item('unit-z', 'filament-feeder', {}),
                item('unique-slot', 'filament-slot', { occupied: true, material: 'PETG' }, 'unit-z'),
            ]) });
            for (const name of ['温度', '灯光', '风扇'])
                assert.equal(await panel.getByRole('region', { name }).count(), 0);
            await see(card('unique-slot'), '已占用');
            assert.equal(await card('black').count(), 0);
            assert.equal(await page.getByText('Replay.gcode').count(), 0);
        }
        revoked = true;
        await socket.close();
        await page.getByText(/授权已失效/).waitFor();
        assert.equal(await panel.count(), 0);
        assert.equal(await independent.locator('dl').count(), 0);
        assert.equal(await page.evaluate(() => localStorage.getItem('faber.accessToken')), null);
        assert.deepEqual(errors, []);
    } finally {
        await page.close();
    }
}

// Replay job evidence unavailable from Moonraker. HTTP auth and device discovery remain real.
async function replayJobs(page, capture) {
    const list = page.locator('faber-readings');
    const dial = page.locator('faber-progress');
    const see = text => list.getByText(text, { exact: true }).waitFor();
    const absent = async text => assert.equal(await list.getByText(text, { exact: true }).count(), 0);
    const online = { state: 'online' };
    const observedAt = '2026-12-16T01:05:00Z';
    const job = { observedAt, jobId: 'first', deviceTaskId: '12', jobName: 'Bracket',
        plate: 1, skippedObjectIds: [0, 3], phase: 'running', result: null };
    const progress = { observedAt, percent: 100, remainingMinutes: 0, layer: 52, totalLayers: 52 };
    const events = new EventEmitter();
    let socket, send;
    await page.routeWebSocket('**/api/v1/events', route => {
        route.onMessage(message => {
            const { op, requestId, subId, printerIds, topics } = JSON.parse(message);
            if (op === 'auth') route.send(JSON.stringify({ type: 'ready', requestId }));
            if (op !== 'subscribe') return;
            assert.deepEqual(topics, dashboardTopics);
            events.emit('subscribe', route, (data, type = 'snapshot') =>
                route.send(JSON.stringify({ type, subId, printerId: printerIds[0], data })));
        });
    });
    async function subscribe(action) {
        const next = once(events, 'subscribe', { signal: AbortSignal.timeout(12000) });
        [[socket, send]] = await Promise.all([next, action()]);
    }
    for (const width of [375, 1280]) {
        const size = width === 375 ? 'mobile' : 'desktop';
        await page.setViewportSize({ width, height: width === 375 ? 812 : 800 });
        await subscribe(() => page.reload());
        await dial.getByText('等待读数').waitFor();
        send({ connection: online, job, progress });
        await see('100%');
        await see('0 分钟');
        await see('打印中');
        await absent('已完成');
        await list.getByText('任务详情').click();
        await see('0、3');
        await capture(size + '-job');
        const end = result => send({ job: { ...job, phase: 'ended', result } }, 'update');
        end(null);
        await see('待确认');
        end('endedUnknown');
        await see('结束原因未知');
        end('terminated');
        await see('已终止');
        end('failed');
        await see('打印失败');
        end('completed');
        await see('已完成');
        await subscribe(() => socket.close());
        await list.getByText(/服务连接中断.*已失效/).waitFor();
        await see('已完成');
        send({ connection: online, job: { observedAt, jobId: 'second', jobName: 'Bracket', phase: 'paused' },
            progress: { observedAt, percent: 0, layer: 0 } });
        await see('已暂停');
        await see('0%');
        await see('0 / 未知');
        await absent('已完成');
        await absent('0、3');
        await absent('0 分钟');
        send({ job: { observedAt, jobId: 'second', phase: 'preparing', skippedObjectIds: [], plate: 0 } }, 'update');
        await see('准备中');
        await see('无');
        await see('0');
        await absent('Bracket');
        await subscribe(() => socket.close());
        send({ connection: online, job: { observedAt, phase: 'idle' }, progress: null });
        await see('空闲');
        await absent('Bracket');
        await absent('已暂停');
        await dial.getByText('空闲').waitFor();
        await capture(size + '-idle');
    }
}

let browser, running;
try {
    await listen(printer);
    const reservation = createServer();
    const port = await listen(reservation);
    await new Promise(resolve => reservation.close(resolve));
    run('serve', '--host', '127.0.0.1', '--port', String(port));
    running = true;
    browser = await chromium.launch({ headless: !!process.env.CI });
    await exercise(browser, 'http://127.0.0.1:' + port);
    await exerciseThemes(browser, 'http://127.0.0.1:' + port, 1280);
    await exerciseThemes(browser, 'http://127.0.0.1:' + port, 375);
} finally {
    await browser?.close();
    if (running) run('serve', 'stop');
    printer.close();
    rmSync(home, { recursive: true, force: true, maxRetries: 5 });
}
