import { spawnSync } from 'node:child_process';
import { accessSync, closeSync, constants, lstatSync, openSync, readFileSync,
    realpathSync, statSync, unlinkSync, writeFileSync } from 'node:fs';
import { basename, delimiter, dirname, isAbsolute, join, resolve } from 'node:path';

const windows = process.platform === 'win32';
const timeout = Number(process.env.FABER_SNAPSHOT_TIMEOUT_MS ?? 30000);
const executable = name => windows ? name + '.exe' : name;

function fail(message) {
    throw new Error(message);
}

function runnable(file) {
    try {
        if (!statSync(file, { throwIfNoEntry: false })?.isFile()) return false;
        accessSync(file, constants.X_OK);
        return true;
    } catch (error) {
        if (error.code === 'EACCES' || error.code === 'ENOENT') return false;
        throw error;
    }
}

// 官方 npm 包按平台分发。跳过 cmd 和中间进程，超时时直接终止取帧程序。
function npmBinary(packageDir) {
    const read = dir => JSON.parse(readFileSync(join(dir, 'package.json'), 'utf8'));
    const pkg = read(packageDir);
    const name = '@fengb3/faber-' + process.platform + '-' + process.arch;
    if (pkg.name === '@fengb3/faber' && pkg.version && pkg.optionalDependencies?.[name] === pkg.version) {
        for (const modules of [join(packageDir, 'node_modules'), dirname(dirname(packageDir))]) {
            const dir = join(modules, name);
            const file = join(dir, 'native', executable('faber'));
            if (!runnable(file)) continue;
            const platform = read(dir);
            if (platform.name === name && platform.version === pkg.version) return file;
            break;
        }
    }
    fail('请核对 Faber npm 平台包与主包版本。');
}

function find(name) {
    for (const entry of (process.env.PATH ?? '').split(delimiter)) {
        const dir = windows ? entry.replace(/^"(.+)"$/, '$1') : entry;
        if (!isAbsolute(dir)) continue;
        const file = join(dir, executable(name));
        if (runnable(file)) {
            const target = realpathSync(file);
            if (name === 'faber' && basename(target) === 'faber.cjs') return npmBinary(dirname(target));
            return file;
        }
        if (windows && name === 'faber' && statSync(join(dir, 'faber.cmd'), { throwIfNoEntry: false })) {
            const modules = basename(dir) === '.bin' ? dirname(dir) : join(dir, 'node_modules');
            return npmBinary(join(modules, '@fengb3', 'faber'));
        }
    }
    fail('在 PATH 中找不到 ' + name + '。');
}

function run(label, command, args, maxBuffer, input) {
    const result = spawnSync(command, args, {
        input, timeout, killSignal: 'SIGKILL', maxBuffer, windowsHide: true, shell: false,
        stdio: [input ? 'pipe' : 'ignore', 'pipe', 'pipe']
    });
    if (result.error?.code === 'ETIMEDOUT') fail(label + '超时。');
    if (result.error || result.status !== 0) fail(label + '失败，请核对工具、设备权限与帧格式。');
    if (!result.stdout.length || result.stdout.length > maxBuffer) fail(label + '输出为空或超限。');
    return result.stdout;
}

function capture(values) {
    const [printer, path, camera] = values;
    if (values.length < 2 || values.length > 3 ||
        values.some(v => !v.trim() || /[\x00-\x1f]/.test(v)) ||
        printer.startsWith('-') || (camera !== undefined && !/^cameras\/[^/\\\s]+$/.test(camera)) ||
        !/\.png$/i.test(path)) fail('需要打印机别名、新的 .png 路径及可选的完整镜头 ID。');
    if (!Number.isInteger(timeout) || timeout < 1 || timeout > 120000) fail('超时时间无效。');

    const output = resolve(path);
    if (windows && (output.startsWith('\\\\') || output.slice(2).includes(':'))) {
        fail('请选择本地磁盘上的普通文件。');
    }
    if (lstatSync(output, { throwIfNoEntry: false })) fail('目标已存在，请换新路径。');
    accessSync(dirname(output), constants.W_OK);
    const faber = find('faber');
    const ffmpeg = find('ffmpeg');
    const args = ['printer', 'camera', 'snapshot', '--printerName', printer];
    if (camera) args.push('--camera', camera);
    const frame = run('Faber 取帧', faber, args, 8 * 1024 * 1024);
    const png = run('FFmpeg 解码', ffmpeg, [
        '-nostdin', '-hide_banner', '-loglevel', 'error', '-xerror', '-err_detect', 'explode',
        '-protocol_whitelist', 'pipe', '-f', 'h264', '-i', 'pipe:0',
        '-frames:v', '1', '-c:v', 'png', '-f', 'image2pipe', 'pipe:1'
    ], 64 * 1024 * 1024, frame);
    if (png.length < 57 || png.subarray(0, 8).toString('hex') !== '89504e470d0a1a0a' ||
        png.subarray(-12).toString('hex') !== '0000000049454e44ae426082') fail('图片不完整。');

    // 全程在内存中处理，独占创建，防止检查路径后有同名文件出现。
    const fd = openSync(output, 'wx', 0o600);
    try {
        try { writeFileSync(fd, png); } finally { closeSync(fd); }
    } catch (error) {
        unlinkSync(output);
        throw error;
    }
    console.log(output);
}

try {
    const args = process.argv.slice(2);
    if (!['--', '--encoded'].includes(args[0])) fail('请从 Bash 或 PowerShell 入口调用。');
    capture(args[0] === '--encoded' ? JSON.parse(Buffer.from(args[1], 'base64').toString()) : args.slice(1));
} catch (error) {
    console.error(error.code ? '截图失败，请检查工具安装、路径、文件冲突和本地权限。' : error.message);
    process.exitCode = 1;
}
