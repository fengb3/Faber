import test from 'node:test';
import assert from 'node:assert/strict';
import { FaberClient } from '../src/client.ts';
import { Feed } from '../src/feed.ts';

function connect(t) {
    const sent = [];
    const sockets = [];
    class Socket {
        constructor(url) {
            assert.equal(url.href, 'ws://example.test/api/v1/events');
            sockets.push(this);
        }
        send(text) { sent.push(JSON.parse(text)); }
        receive(frame) { this.onmessage({ data: JSON.stringify(frame) }); }
        close() { this.closed = true; }
    }
    globalThis.WebSocket = Socket;
    globalThis.location = { href: 'http://example.test/' };
    t.after(() => {
        delete globalThis.location;
        delete globalThis.WebSocket;
    });
    const client = new FaberClient('fake');
    const events = [];
    client.connect(() => events.push('ready'), () => events.push('disconnected'));
    const [socket] = sockets;
    socket.onopen();
    assert.deepEqual(sent.shift(), { op: 'auth', requestId: 'auth', accessToken: 'fake' });
    assert.throws(() => client.subscribe('desk', ['printer.progress'], () => {}));
    socket.receive({ type: 'ready', requestId: 'auth' });
    assert.deepEqual(events, ['ready']);
    return { client, socket, events, sent };
}

const topics = ['printer.progress', 'printer.connection', 'printer.job'];

const online = { state: 'online' };
const previous = {
    connection: online, progress: { percent: 100 },
    job: { jobId: 'a', jobName: 'repeat', phase: 'ended', result: 'completed', skippedObjectIds: [4] },
};

test('each registration of the same display listener owns its release', t => {
    const { client, socket, sent } = connect(t);
    const feed = new Feed(client, 'desk', topics);
    const values = [];
    const callback = display => values.push(display.sample?.progress?.percent);
    const first = feed.watch(callback);
    const second = feed.watch(callback);
    assert.equal(sent.length, 1);
    const target = { subId: sent[0].subId, printerId: 'desk' };
    socket.receive({ ...target, type: 'snapshot', data: previous });
    assert.deepEqual(values, [undefined, undefined, 100, 100]);
    second();
    second();
    assert.equal(sent.length, 1);
    socket.receive({ ...target, type: 'update', data: { progress: { percent: 42 } } });
    assert.deepEqual(values.slice(4), [42]);
    first();
    first();
    assert.deepEqual(sent.map(frame => frame.op), ['subscribe', 'unsubscribe']);
    socket.receive({ ...target, type: 'update', data: { progress: { percent: 43 } } });
    assert.deepEqual(values.slice(4), [42]);
});

test('retiring a feed clears a standalone component and rejects late device data', t => {
    const { client, socket, sent } = connect(t);
    const feed = new Feed(client, 'desk', ['printer.temperature']);
    const values = [];
    const release = feed.watch(display => values.push(display));
    const data = { temperature: { items: [{ id: 'nozzle-0' }] } };
    const frame = { type: 'snapshot', subId: sent[0].subId, printerId: 'desk', data };
    socket.receive(frame);
    assert.equal(values.at(-1).sample.temperature.items[0].id, 'nozzle-0');
    feed.retire();
    assert.deepEqual(values.at(-1), {});
    assert.equal(sent.at(-1).op, 'unsubscribe');
    socket.receive(frame);
    release();
    feed.watch(display => assert.deepEqual(display, {}));
    assert.equal(sent.length, 2);
});

test('service loss preserves only the display, including on remount, until the new snapshot', t => {
    const first = connect(t);
    const feed = new Feed(first.client, 'desk', topics);
    const values = [];
    const release = feed.watch(display => values.push(display));
    const frame = { type: 'snapshot', subId: first.sent[0].subId, printerId: 'desk' };
    first.socket.receive({ ...frame, data: previous });
    first.socket.onclose();
    const second = connect(t);
    feed.reconnect(second.client);
    second.socket.receive({ ...frame, type: 'update', data: { progress: { percent: 42 } } });
    assert.deepEqual(values.at(-1), { loss: 'service', sample: previous });
    const replay = [];
    const releaseOther = feed.watch(display => replay.push(display));
    assert.equal(replay[0], values.at(-1));
    assert.equal(second.sent.length, 1);
    const next = { connection: online, job: { jobId: 'b', jobName: 'repeat', phase: 'running' } };
    second.socket.receive({ ...frame, data: next });
    assert.deepEqual(values.at(-1), { connection: 'online', sample: next });
    assert.equal(replay.at(-1), values.at(-1));
    release();
    releaseOther();
    assert.equal(second.sent[1].op, 'unsubscribe');
    feed.watch(display => assert.deepEqual(display, {}));
});

test('a fresh disconnected snapshot cannot confirm the target, even with the same registration ID', t => {
    const { client, socket, sent } = connect(t);
    const feed = new Feed(client, 'desk', topics);
    let display;
    feed.watch(value => display = value);
    const snapshot = data => socket.receive({ type: 'snapshot', subId: sent[0].subId, printerId: 'desk', data });
    for (const state of ['reconnecting', 'offline', 'error']) {
        snapshot(previous);
        snapshot({ connection: { state }, job: null, progress: null });
        assert.equal(display.loss, 'printer');
        assert.equal(display.sample, undefined);
    }
});

test('printer loss retains the last sample across retries, never across removal or configuration changes', t => {
    const { client, socket, sent } = connect(t);
    const feed = new Feed(client, 'desk', topics);
    let current;
    feed.watch(value => current = value);
    const send = (type, data) => socket.receive({ type, data, subId: sent[0].subId, printerId: 'desk' });
    send('snapshot', previous);
    for (const state of ['reconnecting', 'offline', 'error']) {
        send('update', { connection: { state }, job: null, progress: null });
        assert.deepEqual(current, { loss: 'printer', connection: state, sample: previous });
    }
    send('update', { connection: online, progress: { percent: 1 } });
    assert.equal(current.loss, 'printer');
    const idle = { connection: online, job: { phase: 'idle' }, progress: null };
    send('snapshot', idle);
    assert.deepEqual(current, { connection: 'online', sample: idle });
    send('update', { connection: { state: 'unknown' }, job: null });
    assert.equal(current.sample.job, null);
    send('snapshot', previous);
    send('update', { job: null, progress: null });
    assert.deepEqual(current.sample, { connection: online, job: null, progress: null });
    send('snapshot', previous);
    send('snapshot', {});
    assert.deepEqual(current, { removed: true });
});

test('one subscription, late replay, independent release and fresh subId after teardown', t => {
    const { client, socket, sent } = connect(t);
    const a = [], b = [];
    const releaseA = client.subscribe('desk', topics, value => a.push(value));
    const frame = { subId: sent[0].subId, printerId: 'desk', data: { progress: { percent: 0 } } };
    socket.receive({ ...frame, type: 'snapshot' });
    const releaseB = client.subscribe('desk', [...topics].reverse(), value => b.push(value));
    assert.deepEqual(b, [frame.data]);
    releaseA();
    releaseA();
    assert.deepEqual(sent.map(x => x.op), ['subscribe']);
    socket.receive({ ...frame, type: 'update', data: { progress: null } });
    assert.deepEqual(a, [frame.data]);
    assert.deepEqual(b.at(-1), { progress: null });
    releaseB();
    assert.equal(sent[1].op, 'unsubscribe');
    assert.equal(sent[1].subId, frame.subId);
    client.subscribe('desk', topics, value => b.push(value));
    socket.receive({ ...frame, type: 'snapshot' });
    assert.notEqual(sent[2].subId, frame.subId);
    assert.equal(b.length, 2);
});

test('only matching snapshots seed state, updates replace whole topics, empty snapshots reset', t => {
    const { client, socket, sent } = connect(t);
    const values = [];
    client.subscribe('desk', topics, value => values.push(value));
    client.subscribe('bench', topics, () => assert.fail('wrong printer'));
    const frame = { type: 'snapshot', subId: sent[0].subId, printerId: 'desk',
        data: { progress: { percent: 10, layer: 4 }, connection: { state: 'online' } } };
    socket.receive({ ...frame, type: 'update' });
    socket.receive({ ...frame, subId: sent[1].subId });
    socket.receive({ ...frame, printerId: 'bench' });
    assert.deepEqual(values, []);
    socket.receive(frame);
    socket.receive({ ...frame, type: 'update', data: { progress: { percent: 20 } } });
    assert.deepEqual(values[1], { progress: { percent: 20 }, connection: frame.data.connection });
    socket.receive({ ...frame, type: 'update', data: { connection: null } });
    assert.deepEqual(values[2], { progress: { percent: 20 }, connection: null });
    socket.receive({ ...frame, data: {} });
    assert.deepEqual(values[3], {});
});

test('server abort invalidates every consumer and ignores late frames', t => {
    const { client, socket, events, sent } = connect(t);
    const values = [];
    const release = client.subscribe('desk', topics, value => values.push(value));
    const frame = { type: 'snapshot', subId: sent[0].subId, printerId: 'desk', data: { progress: null } };
    socket.receive(frame);
    socket.onclose();
    socket.receive(frame);
    release();
    assert.deepEqual(values, [frame.data, undefined]);
    assert.deepEqual(events, ['ready', 'disconnected']);
    assert.ok(socket.closed);
    assert.equal(sent.length, 1);
});

test('overview keeps one subscription across registration changes and isolates each first snapshot', t => {
    const { client, socket, sent } = connect(t);
    const ids = ['desk', 'bench'];
    const [desk, bench] = ids.map(id => new Feed(client, id, topics, true));
    let a, b;
    desk.watch(value => a = value);
    bench.watch(value => b = value);
    assert.deepEqual(sent.map(command => command.printerIds), [undefined]);
    const send = (printerId, data, type = 'snapshot') =>
        socket.receive({ subId: sent[0].subId, printerId, type, data });
    send('desk', previous);
    send('bench', { connection: online, progress: { percent: 25 } }, 'update');
    assert.deepEqual(b, {});
    send('bench', { connection: online, progress: { percent: 33 } });
    send('desk', { connection: { state: 'offline' }, progress: null }, 'update');
    send('bench', { progress: { percent: 45 } }, 'update');
    assert.equal(a.loss, 'printer');
    assert.equal(b.sample.progress.percent, 45);
    send('desk', {});
    send('desk', previous, 'update');
    send('desk', previous);
    assert.deepEqual(a, { removed: true });
    desk.retire();
    assert.equal(sent.length, 1);
    const replacement = new Feed(client, 'new-desk', topics, true);
    let c;
    replacement.watch(value => c = value);
    send('new-desk', previous, 'update');
    assert.deepEqual(c, {});
    send('bench', { progress: { percent: 63 } }, 'update');
    assert.equal(b.sample.progress.percent, 63);
    send('new-desk', { connection: online });
    assert.deepEqual(c.sample, { connection: online });
    replacement.retire();
    bench.retire();
    assert.equal(sent.at(-1).op, 'unsubscribe');
});
