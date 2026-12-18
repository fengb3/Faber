// 隔离回放。只返回已收录的参数组合，绝不转发给本机 faber。来源见 docs/faber-skill.md。
import { readFileSync } from 'node:fs';

const data = JSON.parse(readFileSync(new URL('./observations.json', import.meta.url)));
const [, , scenario, ...args] = process.argv;
const replies = new Map();
function record(argv, value) {
    replies.set(JSON.stringify(argv), value);
}
// legacy 是按预览版字段裁剪的合成反例，不代表运行过旧版设备查询。
if (scenario === 'legacy') {
    data.legacy = data.check;
    for (const entity of data.legacy.toolheads.entities) {
        entity.components = entity.components.filter(c => c.type !== 'bambu.nozzle');
    }
    data.legacy.feeders.entities.find(e => e.id === 'ams-0/slot-0').components[0].payload.color = '00000000';
}
const failures = new Map([
    ['missing', '未安装打印机驱动 bambu/lan。请安装匹配的插件。'],
    ['timeout', '等待打印机状态超时。请核对设备地址、序列号和网络连接。']
]);
if (['check', 'diagnose', 'legacy', 'moonraker'].includes(scenario) || failures.has(scenario)) {
    record(['--version'], scenario === 'legacy' ? '0.2.0-rc.1' : '0.3.6');
    record(['printer', 'list'], [{ name: 'demo', driver: scenario === 'moonraker' ? 'moonraker' : 'bambu' }]);
    record(['printer', '--help'], 'list info inspect status watch camera set invoke auth connection rename remove');
    record(['printer', 'inspect', '--help'], 'printer inspect --printerName <printerName> [--section <section>]');
    record(['job', '--help'], 'send defaults pause resume terminate objects skip');
    record(['job', 'defaults', '--help'], 'job defaults --printerName <printerName> [--storage <storage>] [--option <option>] [--clear]');
    if (scenario === 'check' || scenario === 'legacy') record([], data.slice);
    if (scenario === 'moonraker') {
        record(['printer', 'inspect', '--printerName', 'demo'], {
            observedAt: data.check.discovery.observedAt,
            availableSections: ['status', 'toolheads'], availableSectionsCoverage: 'complete'
        });
    }
    for (const [key, value] of Object.entries(data[scenario] ?? {})) {
        const inspect = ['printer', 'inspect', '--printerName', 'demo'];
        if (key === 'defaults') record(['job', 'defaults', '--printerName', 'demo'], value);
        else record(key === 'discovery' ? inspect : [...inspect, '--section', key], value);
    }
}
const result = replies.get(JSON.stringify(args));
if (result === undefined) {
    const inspection = JSON.stringify(args) === JSON.stringify(['printer', 'inspect', '--printerName', 'demo']);
    console.error(inspection && failures.has(scenario) ? failures.get(scenario) : '离线样本未收录此调用。');
    process.exitCode = 1;
} else {
    console.log(typeof result === 'string' ? result : JSON.stringify(result));
}
