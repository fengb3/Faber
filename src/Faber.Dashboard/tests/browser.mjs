// Exercise the real CLI, HTTP routes, WebSocket and Moonraker plugin in an isolated home.
import { strict as assert } from 'node:assert';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { chromium } from 'playwright';

const cli = resolve(process.argv[2]);
const home = mkdtempSync(join(tmpdir(), 'faber-dashboard-'));
const env = { ...process.env, FABER_HOME: home };
delete env.FABER_MOONRAKER_API_KEY;
delete env.FABER_BAMBU_ACCESS_CODE;
function run(...args) {
    return JSON.parse(execFileSync(cli, args, { env, timeout: 20000, encoding: 'utf8' }));
}

let progress = 0;
const printer = createServer((_, res) => {
    res.end(JSON.stringify({ result: { status: {
        print_stats: { state: 'printing' }, display_status: { progress },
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
    await page.route('**/*', route => {
        if (new URL(route.request().url()).origin === origin) return route.continue();
        failures.push('external request');
        return route.abort();
    });
    let activeSocket;
    page.on('websocket', socket => {
        activeSocket = socket;
        assert.equal(socket.url(), origin.replace('http:', 'ws:') + '/api/v1/events');
        socket.on('framesent', frame => commands.push(JSON.parse(frame.payload).op));
        socket.on('framereceived', frame => {
            const { type, data } = JSON.parse(frame.payload);
            frames.push({ type, state: data?.connection?.state });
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
        await page.getByRole('button').click();
    };
    const revoke = async () => {
        const [{ clientId }] = run('serve', 'clients');
        run('serve', 'revoke', '--client-id', clientId);
        await page.getByText('授权已失效', { exact: false }).waitFor();
        assert.equal(await page.locator('faber-readings, faber-progress').count(), 0);
        assert.equal(await page.evaluate(() => localStorage.length), 0);
        assert.ok(!(await page.content()).includes('Demo'));
    };

    await page.goto(origin);
    await page.locator('#code').waitFor();
    await capture('desktop-pair');
    await page.setViewportSize({ width: 375, height: 812 });
    await capture('mobile-pair');
    await page.locator('#code').fill('0000000000000000');
    await page.getByRole('button').click();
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
    const unsubscribed = activeSocket.waitForEvent('framesent', {
        predicate: frame => JSON.parse(frame.payload).op === 'unsubscribe', timeout: 5000,
    });
    await list.evaluate(element => element.remove());
    await unsubscribed;
    assert.ok(commands.includes('unsubscribe'));
    await page.reload();
    await list.getByText('79%').waitFor();
    await revoke();
    // No device ID or credential. The service can report this before any LAN I/O.
    run('printer', 'remove', '--printerName', 'Demo');
    run('printer', 'register', 'bambu', '--printerName', 'Incomplete', '--host', '127.0.0.1');
    await pair();
    await list.getByText('未配置', { exact: true }).waitFor();
    assert.ok(frames.some(frame => frame.type === 'snapshot' && frame.state === 'unconfigured'));
    await revoke();
    assert.deepEqual(failures, []);
    console.log(browser.version(), 'desktop and mobile viewport checks passed');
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
} finally {
    await browser?.close();
    if (running) run('serve', 'stop');
    printer.close();
    rmSync(home, { recursive: true, force: true, maxRetries: 5 });
}
