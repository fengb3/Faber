// Use the built CLI. Pass a local RFC 1918 address to also test a host-only /32 share.
// No interface discovery, permission changes or printer connections.
import { strict as assert } from 'node:assert';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { chromium } from 'playwright';

const cli = resolve(process.argv[2]);
const address = process.argv[3];
const home = mkdtempSync(join(tmpdir(), 'faber-scope-'));
const env = { ...process.env, FABER_HOME: home };
delete env.FABER_DASHBOARD_TRUSTED_ORIGINS;
function run(...args) {
    return JSON.parse(execFileSync(cli, ['serve', ...args], { env, timeout: 20000, stdio: 'pipe' }));
}

const reservation = createServer();
await new Promise(resolve => reservation.listen(0, '127.0.0.1', resolve));
const port = String(reservation.address().port);
await new Promise(resolve => reservation.close(resolve));
const local = 'http://127.0.0.1:' + port;
let browser;

async function direct(origin) {
    const page = await browser.newPage({ isMobile: origin !== local });
    const sent = [];
    page.on('request', request => {
        assert.equal(new URL(request.url()).origin, origin);
        assert.equal(request.headers().authorization, undefined);
        assert.equal(request.method(), 'GET');
    });
    page.on('websocket', socket => socket.on('framesent', frame => sent.push(JSON.parse(frame.payload).op)));
    await page.goto(origin);
    await page.getByText('尚未登记打印机').waitFor({ timeout: 8000 });
    await page.reload();
    await page.getByText('尚未登记打印机').waitFor({ timeout: 8000 });
    assert.equal(await page.locator('#code').count(), 0);
    assert.equal(await page.evaluate(() => localStorage.getItem('faber.accessToken')), null);
    assert.deepEqual(sent, []);
    await page.close();
}

try {
    browser = await chromium.launch({ args: ['--no-proxy-server'] });
    for (const host of ['0.0.0.0', '::', '203.0.113.1', address].filter(Boolean))
        assert.throws(() => run('--port', port, '--host', host));
    assert.equal(run('--port', port).host, '127.0.0.1');
    await direct(local);
    assert.equal((await fetch(local + '/api/v1/pair', { method: 'POST' })).status, 404);
    assert.equal((await fetch(local + '/api/v1/printers', { headers: { Origin: 'https://other.example' } })).status, 403);
    for (const old of ['pair', 'clients', 'revoke']) assert.throws(() => run(old));
    if (address) {
        const lan = 'http://' + address + ':' + port;
        run('stop');
        const cidr = address + '/32';
        assert.equal(run('--port', port, '--host', address, '--share-lan', cidr).shareLan, cidr);
        await direct(lan);
        await direct(local);
        assert.equal(run('restart').shareLan, cidr);
        await direct(lan);
        run('stop');
        run('--port', port);
        await assert.rejects(fetch(lan, { signal: AbortSignal.timeout(2500) }));
        await direct(local);
    }
    console.log('Direct read scope passed', address ? 'including local interface /32' : 'loopback only');
} finally {
    await browser?.close();
    run('stop');
    rmSync(home, { recursive: true, force: true, maxRetries: 5 });
}
