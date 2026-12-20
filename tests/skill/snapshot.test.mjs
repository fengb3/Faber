import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync,
    readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { delimiter, isAbsolute, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const windows = process.platform === 'win32';
const scripts = fileURLToPath(new URL('../../skills/faber/scripts/', import.meta.url));
const exe = name => windows ? name + '.exe' : name;

// 用 Node 可执行文件扮演 faber，首个参数 printer 正好是模拟程序文件名。
const fakePrinter = `
const fs = require('node:fs');
fs.appendFileSync('calls', JSON.stringify(process.argv.slice(2)) + '\\n');
switch (process.env.MODE) {
    case 'hang': setTimeout(() => {}, 60000); break;
    case 'empty': break;
    case 'broken': process.stdout.write('invalid'); break;
    case 'race': fs.writeFileSync(process.env.OUTPUT, 'other', {flag:'wx'}); // 继续输出有效帧
    default:
        process.stdout.write(fs.readFileSync('frame.h264'));
        if (process.env.MODE === 'error') process.exitCode = 1;
}
`;

function prepare(t) {
    const root = mkdtempSync(join(tmpdir(), 'faber test '));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const bin = join(root, 'mock bin');
    mkdirSync(bin);
    cpSync(scripts, join(root, 'skill scripts'), { recursive: true });
    copyFileSync(process.execPath, join(bin, exe('node')));
    copyFileSync(process.execPath, join(bin, exe('faber')));
    writeFileSync(join(root, 'printer'), fakePrinter);
    const ffmpeg = process.env.TEST_FFMPEG;
    assert.ok(ffmpeg && isAbsolute(ffmpeg), '请设置 TEST_FFMPEG 为可信的 FFmpeg 绝对路径');
    const generated = spawnSync(ffmpeg, ['-v', 'error', '-f', 'lavfi', '-i', 'color=red:size=64x64',
        '-frames:v', '1', '-c:v', 'libx264', '-f', 'h264', 'frame.h264'], { cwd: root });
    assert.equal(generated.status, 0, generated.stderr?.toString());
    copyFileSync(ffmpeg, join(bin, exe('ffmpeg')));
    return { root, bin };
}

for (const shell of ['bash', 'pwsh', ...(windows ? ['powershell'] : [])]) {
    test(shell + ' 单帧截图', async t => {
        const { root, bin } = prepare(t);
        const bash = shell === 'bash';
        const tool = process.env['TEST_' + shell.toUpperCase()] ?? process.env.PATH.split(delimiter)
            .filter(isAbsolute).map(dir => join(dir, exe(shell))).find(file => existsSync(file));
        assert.ok(tool, shell);
        const printer = '机台 A & echo injected > bad %PATH% $(touch bad) "x"';
        const file = '新图 new photo & 1.png';
        const output = join(root, file);
        const log = join(root, 'calls');
        const calls = () => existsSync(log) ? readFileSync(log, 'utf8').trim().split('\n').map(JSON.parse) : [];
        const args = bash ? ['skill scripts/snapshot.sh'] :
            ['-NoProfile', '-NonInteractive', '-File', 'skill scripts/snapshot.ps1'];
        function run(mode, camera = 'cameras/4', path = bin) {
            const env = { ...process.env, FABER_HOME: join(root, 'empty'), MODE: mode,
                OUTPUT: output, FABER_SNAPSHOT_TIMEOUT_MS: mode === 'hang' ? '800' : '6000' };
            for (const key of Object.keys(env)) if (key.toLowerCase() === 'path') delete env[key];
            env.PATH = path;
            const result = spawnSync(tool, [...args, printer, file, ...(camera ? [camera] : [])],
                { env, cwd: root, timeout: 15000, encoding: 'utf8' });
            assert.ifError(result.error);
            assert.equal(existsSync(join(root, 'bad')), false);
            return result;
        }
        await t.test('保留参数边界，输出可解码的单张 PNG', () => {
            const result = run('ok');
            assert.equal(result.status, 0, result.stderr);
            assert.deepEqual(calls(), [['camera', 'snapshot', '--printerName', printer, '--camera', 'cameras/4']]);
            const check = spawnSync(process.env.TEST_FFMPEG, ['-v', 'error', '-i', output,
                '-pix_fmt', 'rgb24', '-f', 'rawvideo', 'pipe:1']);
            assert.equal(check.status, 0);
            assert.equal(check.stdout.length, 64 * 64 * 3);
            assert.ok(check.stdout[0] > 240 && check.stdout[1] < 10);
        });
        await t.test('旧图不覆盖，不再取帧', () => {
            const old = readFileSync(output);
            assert.notEqual(run('ok').status, 0);
            assert.deepEqual(readFileSync(output), old);
            assert.equal(calls().length, 1);
            rmSync(output);
        });
        if (!windows) await t.test('跳过 PATH 前部不可执行的同名文件', () => {
            const shadow = join(root, 'shadow');
            mkdirSync(shadow);
            for (const name of ['faber', 'ffmpeg']) {
                writeFileSync(join(shadow, name), 'not executable', { mode: 0o600 });
            }
            const count = calls().length;
            const result = run('ok', 'cameras/4', shadow + delimiter + bin);
            assert.equal(result.status, 0, result.stderr);
            assert.equal(calls().length, count + 1);
            assert.ok(existsSync(output));
            rmSync(output);
        });
        for (const mode of ['error', 'empty', 'broken', 'hang', 'race']) {
            await t.test(mode, () => {
                const count = calls().length;
                const before = readdirSync(root);
                const result = run(mode, '');
                assert.notEqual(result.status, 0);
                assert.equal(result.stdout, '');
                assert.equal(calls().length, count + 1);
                assert.deepEqual(calls().at(-1), ['camera', 'snapshot', '--printerName', printer]);
                if (mode === 'race') {
                    assert.equal(readFileSync(output, 'utf8'), 'other');
                    rmSync(output);
                }
                assert.deepEqual(readdirSync(root), before);
            });
        }
        if (windows) await t.test('官方 npm 布局，不执行 cmd 或透传 shell 元字符', () => {
            rmSync(join(bin, 'faber.exe'));
            writeFileSync(join(bin, 'faber.cmd'), '@echo unsafe>bad');
            const scope = join(bin, 'node_modules', '@fengb3');
            const name = 'faber-win32-' + process.arch;
            const platform = '@fengb3/' + name;
            mkdirSync(join(scope, 'faber'), { recursive: true });
            mkdirSync(join(scope, name, 'native'), { recursive: true });
            writeFileSync(join(scope, 'faber', 'package.json'), JSON.stringify({
                name: '@fengb3/faber', version: 'test', optionalDependencies: { [platform]: 'test' }
            }));
            const manifest = join(scope, name, 'package.json');
            writeFileSync(manifest, JSON.stringify({ name: platform, version: 'test' }));
            copyFileSync(process.execPath, join(scope, name, 'native', 'faber.exe'));
            const result = run('ok');
            assert.equal(result.status, 0, result.stderr);
            rmSync(output);
            writeFileSync(manifest, JSON.stringify({ name: platform, version: 'other' }));
            assert.notEqual(run('ok').status, 0);
            assert.equal(existsSync(output), false);
            rmSync(join(bin, 'faber.cmd'));
            copyFileSync(process.execPath, join(bin, 'faber.exe'));
        });
        for (const name of ['ffmpeg', 'faber']) await t.test('缺少 ' + name, () => {
            const count = calls().length;
            rmSync(join(bin, exe(name)));
            assert.notEqual(run('ok').status, 0);
            assert.equal(existsSync(output), false);
            assert.equal(calls().length, count);
            copyFileSync(process.env.TEST_FFMPEG, join(bin, exe('ffmpeg')));
        });
    });
}
