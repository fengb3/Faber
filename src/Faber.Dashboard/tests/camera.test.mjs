import { strict as assert } from 'node:assert';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { CameraMp4, snapshotMovie } from '../src/camera-mp4.ts';
import { liveFrames, snapshotFrame } from '../src/camera-stream.ts';

const observedAt = '2026-12-22T08:00:00.0000000+08:00';
const bytes = Buffer.from([0, 0, 1, 5, 128]);
const header = (type, extra = '') =>
    Buffer.from(`--test\r\nContent-Type: ${type}\r\n${extra}Content-Length: `);
const part = (type, data, extra) => Buffer.concat([
    header(type, extra), Buffer.from(data.length + '\r\n\r\n'), data, Buffer.from('\r\n'),
]);
const videoHeader = 'X-Frame-Type: key\r\nX-Observed-At: ' + observedAt + '\r\n';

function response(buffer, onCancel = () => {}, headers = { 'Content-Type': 'multipart/mixed; boundary=test' }) {
    let index = 0;
    return new Response(new ReadableStream({
        pull(controller) {
            if (index < buffer.length) controller.enqueue(buffer.subarray(index, ++index));
        },
        cancel: onCancel,
    }), { headers });
}

test('multipart parsing tolerates one byte chunks and releases an abandoned reader', async () => {
    let canceled = false;
    const data = Buffer.concat([part('video/h264', bytes, videoHeader),
        part('application/json', Buffer.from('{"state":"reconnecting"}')),
        part('video/h264', bytes, videoHeader)]);
    const stream = response(data, () => { canceled = true; });
    const result = liveFrames(stream);
    const picture = (await result.next()).value;
    assert.deepEqual(picture.data, new Uint8Array(bytes));
    assert.equal(picture.observedAt, observedAt);
    assert.equal(picture.key, true);
    assert.equal((await result.next()).value, null);
    await result.return();
    assert.equal(canceled, true);
    assert.equal(stream.body.locked, false);
});

test('invalid media URL responses, lengths and timestamps release the reader', async () => {
    const overLimit = Buffer.concat([header('video/h264', videoHeader), Buffer.from('8388609\r\n\r\n')]);
    for (const payload of [overLimit, part('text/html', bytes), part('video/h264', bytes, videoHeader.replace(observedAt, 'bad'))]) {
        const stream = response(payload);
        await assert.rejects(liveFrames(stream).next());
        assert.equal(stream.body.locked, false);
    }
    const oversized = response(bytes, undefined, {
        'Content-Length': '8388609', 'X-Observed-At': observedAt, 'Content-Type': 'video/h264',
    });
    await assert.rejects(snapshotFrame(oversized), /媒体长度无效/);
    assert.equal(oversized.body.locked, false);
});

test('MP4 framing keeps SPS and slice data from nonzero byte offsets', () => {
    const data = readFileSync(new URL('./fixtures/red.h264', import.meta.url));
    const first = data.indexOf(Buffer.from([0, 0, 0, 1, 9]), 4);
    const frame = { data: data.subarray(0, first), key: true, observedAt };
    const file = new CameraMp4(frame);
    assert.match(file.type, /avc3\.64/);
    const init = Buffer.from(file.init);
    const avc = init.indexOf('avcC') + 4;
    const fragment = Buffer.from(file.fragment(frame, 100));
    const payload = fragment.indexOf('mdat') + 4;
    assert.equal(init[avc + 8], 0x67);
    assert.equal(fragment.readUInt32BE(payload), 2);
    assert.deepEqual([...fragment.subarray(payload + 4, payload + 6)], [9, 16]);
    assert.equal(fragment[payload + 10], 0x67);
});

test('single-frame MP4 has a complete seek table and out-of-band parameter sets', () => {
    const data = readFileSync(new URL('./fixtures/red.h264', import.meta.url));
    const frame = { data: data.subarray(0, data.indexOf(Buffer.from([0, 0, 0, 1, 9]), 4)), key: true, observedAt };
    const movie = Buffer.from(snapshotMovie(frame));
    assert.equal(movie.includes('moof'), false);
    assert.equal(movie.includes('mvex'), false);
    assert.equal(movie.includes('avc1'), true);
    const payload = movie.indexOf('mdat') + 4;
    assert.equal(movie.readUInt32BE(movie.indexOf('stco') + 12), payload);
    assert.equal(movie.readUInt32BE(movie.indexOf('stsz') + 8), movie.length - payload);
    assert.equal(movie.readUInt32BE(movie.indexOf('stts') + 12), 1);
    assert.throws(() => snapshotMovie({ ...frame, key: false }));
});
