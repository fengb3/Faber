import type { Display } from './feed';

export function alertStatus(display?: Display) {
    const sources = display?.loss || (display?.connection && display.connection !== 'online')
        ? undefined : display?.sample?.alert?.sources;
    const active = [...new Map((sources ?? []).flatMap(source => source.active.filter(item => item.confirmed).map(item => [
        item.alertId, { ...item, source: source.source, observedAt: item.observedAt ?? source.observedAt },
    ] as const))).values()];
    const partial = !!sources?.some(source => source.coverage !== 'complete' || source.active.some(item => !item.confirmed));
    return { active, partial, known: !!sources?.length };
}

export function alertLabel({ active, partial, known }: ReturnType<typeof alertStatus>) {
    if (active.length) return active.length + ' 条当前告警' + (partial ? ' · 其余状态待核实' : '');
    return partial ? '告警状态待核实' : known ? '无当前告警' : '告警状态未知';
}

export function alertCode(item: ReturnType<typeof alertStatus>['active'][number]) {
    return item.source + ' · ' + item.code + (item.attr == null ? '' : ' · attr ' + item.attr);
}
