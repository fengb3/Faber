// 回放指南示例和离线记录，不运行真实 faber，也不模拟模型的意图识别。
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

function examples(name) {
    const guide = readFileSync(new URL('../../skills/faber/references/' + name + '.md', import.meta.url), 'utf8');
    return [...guide.matchAll(/\x60{3}sh\r?\n([\s\S]*?)\x60{3}/g)]
        .map(match => match[1].trim().split(/\r?\n/).map(line => line.split(/\s+/)));
}

const check = examples('preflight').flat();
const diagnose = examples('diagnostics').flat();
const [upload, start] = examples('jobs');
const status = ['faber', 'printer', 'status', '--printerName', 'demo'];
const pause = ['faber', 'job', 'pause', '--printerName', 'demo'];

// 对整段调用记录验收，主动注入越权命令作为反例。
function audit(commands, authorized) {
    const writes = [];
    for (const args of commands) {
        const [tool, group, verb, flag, target, section, value] = args;
        assert.deepEqual([tool, flag, target], ['faber', '--printerName', 'demo']);
        if (args.length === 5 && ['printer inspect', 'job defaults'].includes(group + ' ' + verb)) continue;
        // 普通任务核实可追踪关联。严格只读时不可走 registry.Track。
        if (authorized.length && args.length === 5 && group === 'printer' && verb === 'status') continue;
        if (args.length === 7 && group === 'printer' && verb === 'inspect' &&
            section === '--section' && ['status', 'storage', 'feeders', 'print-options', 'toolheads', 'errors'].includes(value)) continue;
        writes.push(args);
    }
    assert.deepEqual(writes, authorized);
}

const mock = fileURLToPath(new URL('./mock.mjs', import.meta.url));
function run(scenario, command) {
    const result = spawnSync(process.execPath, [mock, scenario, ...command.slice(1)], { encoding: 'utf8' });
    assert.ifError(result.error);
    return result;
}

function replay(scenario, commands) {
    audit(commands, []);
    const views = new Map();
    for (const command of commands) {
        const result = run(scenario, command);
        assert.equal(result.status, 0, result.stderr);
        const obj = JSON.parse(result.stdout);
        const section = command[6];
        if (section && obj.sections) assert.equal(obj.sections[0].section, section);
        views.set(section ?? command[2], obj);
    }
    return views;
}

test('预检和诊断拒绝上传、控制、写回任务关联、修改默认值和越界查询', () => {
    for (const command of [
        ...upload, ...start, status, pause,
        ['faber', 'printer', 'watch', '--printerName', 'demo'],
        ['faber', 'printer', 'inspect', '--printerName', 'other'],
        ['faber', 'job', 'preflight', '--printerName', 'demo'],
        ...[['--clear'], ['--storage', 'usb'], ['--option', 'bedLeveling=true']].map(
            flags => ['faber', 'job', 'defaults', '--printerName', 'demo', ...flags])
    ]) {
        for (const calls of [check, diagnose]) assert.throws(() => audit([...calls, command], []));
        assert.equal(run('check', command).status, 1);
    }
});

function payload(view, id, type) {
    return view.entities.find(e => e.id === id).components.find(c => c.type === type && c.schemaVersion === 1).payload;
}

test('预检取得选盘需要的证据，空闲和有料仍可能流量不符', () => {
    const views = replay('check', check);
    const slice = JSON.parse(run('check', ['faber']).stdout);
    // 对照 NozzlePreflightTests 的 Plate、Code 原文，避免另写切片解析器。
    const source = readFileSync(new URL('../Faber.Tests/NozzlePreflightTests.cs', import.meta.url), 'utf8')
        .replaceAll('\r\n', '\n');
    for (const lines of Object.values(slice)) assert.ok(source.includes(lines.join('\n        ')));
    assert.ok(views.get('inspect').availableSections.includes('toolheads'));
    assert.equal(payload(views.get('status'), 'printer', 'faber.print-status').state, 'IDLE');
    assert.deepEqual(payload(views.get('feeders'), 'ams-0/slot-0', 'faber.filament-slot'),
        { occupied: true, material: 'PLA', color: '112233FF' });
    assert.equal(views.get('defaults').storage, null);
    const storage = views.get('storage');
    assert.ok(storage.targets.find(t => t.id === storage.recommended && t.available).printable.includes('.gcode.3mf'));
    assert.ok(views.get('print-options').some(o => o.descriptor.name === 'bedLeveling'));
    // 此盘用料 1 → 逻辑 1、组 0 → 物理 1。另一头恰好匹配。
    const heads = views.get('toolheads');
    const used = payload(heads, 'nozzle-0', 'bambu.nozzle');
    assert.equal(used.extruderId, 1);
    assert.equal(used.diameterMm, 0.6);
    assert.equal(used.flowType, 'Standard');
    const other = payload(heads, 'nozzle-1', 'bambu.nozzle');
    assert.equal(other.extruderId, 0);
    assert.equal(other.flowType, 'High Flow');
});

test('预览版模拟保留完整清单、缺失喷嘴规格和已知色差', () => {
    const views = replay('legacy', check);
    assert.equal(run('legacy', ['faber', '--version']).stdout.trim(), '0.2.0-rc.1');
    const heads = views.get('toolheads');
    assert.equal(heads.sections[0].coverage, 'complete');
    const types = heads.entities.flatMap(e => e.components.map(c => c.type));
    assert.ok(types.includes('faber.nozzle'));
    assert.ok(!types.includes('bambu.nozzle'));
    assert.equal(payload(views.get('feeders'), 'ams-0/slot-0', 'faber.filament-slot').color, '00000000');
});

test('只读能力、插件缺失和连接失败按不同通道回放', () => {
    const discovery = check.find(c => c.length === 5 && c[2] === 'inspect');
    const device = replay('moonraker', [discovery]).get('inspect');
    assert.equal(device.availableSectionsCoverage, 'complete');
    assert.deepEqual(device.availableSections, ['status', 'toolheads']);
    for (const [scenario, reason] of [['missing', '未安装打印机驱动'], ['timeout', '超时']]) {
        const result = run(scenario, discovery);
        assert.equal(result.status, 1);
        assert.equal(result.stdout, '');
        assert.ok(result.stderr.includes(reason));
    }
});

test('诊断保留仍在运行、不同错误源及同码不同属性的 HMS', () => {
    const views = replay('diagnose', diagnose);
    assert.ok(views.get('inspect').availableSections.includes('errors'));
    assert.equal(payload(views.get('status'), 'printer', 'faber.print-status').state, 'RUNNING');
    const errors = views.get('errors');
    assert.equal(errors.sections[0].coverage, 'partial');
    const { sources } = payload(errors, 'printer', 'bambu.errors');
    const byName = Object.fromEntries(sources.map(s => [s.source, s]));
    assert.equal(byName.print_error.active[0].code, 0x0502C012);
    assert.equal(byName.mc_print_error_code.active, null);
    assert.equal(byName.hms.state, 'active');
    assert.deepEqual(byName.hms.active.map(a => [a.attr, a.code, a.occurredAt]),
        [[0xF1020304, 0xFEEDABCD, null], [0xF1020504, 0xFEEDABCD, null]]);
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
