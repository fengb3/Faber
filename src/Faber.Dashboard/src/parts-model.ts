import type { PartItem, PartKind } from './client';

export const partKinds = ['temperature', 'fans', 'lights', 'feeders'] as const;

export function partItems(kind: PartKind, items: PartItem[]) {
    if (kind !== 'temperature') {
        const type = { fans: 'faber.fan', lights: 'faber.light', feeders: 'faber.filament-slot' }[kind];
        return items.filter(item => item.type === type);
    }

    // A driver may publish both the basic thermometer and the richer thermal zone on one entity.
    const byId = new Map<string, PartItem>();
    for (const item of items) {
        if (item.type === 'faber.thermal-zone' || (item.type === 'faber.temperature' && !byId.has(item.id)))
            byId.set(item.id, item);
    }
    return [...byId.values()];
}

export function feederGroups(items: PartItem[]) {
    const groups = new Map(items.filter(item => item.type === 'faber.filament-feeder')
        .map(item => [item.id, [] as PartItem[]]));
    const unassigned: PartItem[] = [];
    for (const slot of partItems('feeders', items)) {
        (groups.get(slot.parentId ?? '') ?? unassigned).push(slot);
    }
    return { groups, unassigned };
}

export function filamentColor(value: unknown) {
    if (typeof value !== 'string' || !/^#?(?:[0-9a-f]{6}|[0-9a-f]{8})$/i.test(value)) return undefined;
    return value.startsWith('#') ? value : '#' + value;
}

export function numericReading(value: unknown, unit: string, missing = '缺测') {
    return typeof value === 'number' && Number.isFinite(value) ? value + unit : missing;
}
