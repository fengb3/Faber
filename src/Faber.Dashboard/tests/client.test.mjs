import test from 'node:test';
import assert from 'node:assert/strict';
import { FaberClient } from '../src/client.ts';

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

const topics = ['printer.progress', 'printer.connection'];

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
