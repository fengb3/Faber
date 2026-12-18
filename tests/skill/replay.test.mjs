// 只回放指南示例和合成记录，不运行 faber，也不模拟模型的意图识别。
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';

const guide = readFileSync(new URL('../../skills/faber/references/jobs.md', import.meta.url), 'utf8');
const [check, upload, start] = [...guide.matchAll(/\x60{3}sh\r?\n([\s\S]*?)\x60{3}/g)]
    .map(match => match[1].trim().split(/\r?\n/).map(line => line.split(/\s+/)));
const status = ['faber', 'printer', 'status', '--printerName', 'demo'];
const pause = ['faber', 'job', 'pause', '--printerName', 'demo'];

// 对整段调用记录验收，主动注入越权命令作为反例。
function audit(commands, authorized) {
    const writes = [];
    for (const args of commands) {
        const [tool, group, verb, flag, target, section, value] = args;
        assert.deepEqual([tool, flag, target], ['faber', '--printerName', 'demo']);
        if (args.length === 5 && ['printer status', 'printer inspect', 'job defaults'].includes(group + ' ' + verb)) continue;
        if (args.length === 7 && group === 'printer' && verb === 'inspect' &&
            section === '--section' && ['storage', 'feeders', 'print-options', 'toolheads'].includes(value)) continue;
        writes.push(args);
    }
    assert.deepEqual(writes, authorized);
}

test('只检查，拒绝上传和改默认值', () => {
    assert.ok(check.length > 0);
    audit(check, []);
    assert.throws(() => audit([...check, ...upload], []));
    assert.throws(() => audit([['faber', 'job', 'defaults', '--printerName', 'demo', '--clear']], []));
});

test('仅传，拒绝附带开打', () => {
    const allowed = [['faber', 'job', 'send', '--printerName', 'demo', '--file', './sample.gcode.3mf']];
    audit([...check, ...upload], allowed);
    assert.throws(() => audit([...check, ...start], allowed));
});

test('开打后超时，允许只读核对，拒绝再次发送', () => {
    assert.equal(start.length, 1);
    assert.ok(start[0].includes('--print'));
    const transcript = [...check, ...start, status];
    audit(transcript, start);
    assert.throws(() => audit([...transcript, ...start], start));
});

// 仅覆盖本组暂停样本。真实判断还要考虑时间、盘、工程和期间的所有报告。
const before = { jobName: 'demo.gcode', deviceTaskId: '41', state: 'RUNNING' };
const after = { ...before, state: 'PAUSE' };
const accepted = { outcome: 'accepted', readback: { deviceTaskId: '41', state: 'PAUSE', matches: true } };

function checkPause(receipt, current) {
    if (current.deviceTaskId !== before.deviceTaskId) return '归属变化';
    const read = receipt.readback;
    return receipt.outcome === 'accepted' && read?.matches === true &&
        read.deviceTaskId === before.deviceTaskId && read.state === 'PAUSE' && current.state === 'PAUSE'
        ? '同单读回匹配' : '待确认';
}

test('同名换单，先前回执不能证明新单属于授权范围', () => {
    const changed = { ...after, deviceTaskId: '42' };
    assert.equal(checkPause(accepted, changed), '归属变化');
    assert.throws(() => audit([status, pause, status, pause], [pause]));
});

test('已受理但读回缺失、不匹配或无法判断，不能报告确认', () => {
    assert.equal(checkPause(accepted, after), '同单读回匹配');
    for (const readback of [null, { ...accepted.readback, matches: null }, { ...accepted.readback, matches: false }]) {
        assert.equal(checkPause({ outcome: 'accepted', readback }, after), '待确认');
    }
    assert.equal(checkPause({ outcome: 'unknown' }, after), '待确认');
    audit([status, pause, status], [pause]);
});
