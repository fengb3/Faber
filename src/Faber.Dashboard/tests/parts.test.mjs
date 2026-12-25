import test from 'node:test';
import assert from 'node:assert/strict';
import { feederGroups, filamentColor, numericReading, partItems } from '../src/parts-model.ts';

test('temperature cards keep exact IDs and prefer the thermal zone on the same entity', () => {
    const basic = { id: 'n1', type: 'faber.temperature', values: { celsius: 1 } };
    const rich = { id: 'n1', type: 'faber.thermal-zone', values: { celsius: 0, targetCelsius: 0 } };
    const other = { id: 'n10', type: 'faber.temperature', values: { celsius: 12 } };
    for (const order of [[basic, rich, other], [rich, basic, other]])
        assert.deepEqual(partItems('temperature', order), [rich, other]);
    assert.equal(numericReading(rich.values.targetCelsius, ' °C', '未提供'), '0 °C');
    assert.equal(numericReading(null, ' °C'), '缺测');
    assert.equal(numericReading(undefined, ' °C', '未提供'), '未提供');
});

test('groups arbitrary IDs by explicit feeder relation and retains unresolved slots', () => {
    const unit = id => ({ id, type: 'faber.filament-feeder', values: {} });
    const slot = (id, parentId, occupied) => ({ id, type: 'faber.filament-slot', parentId, values: { occupied } });
    const one = slot('tray-0', 'single', true);
    const two = slot('bay-2', 'multi', false);
    const three = slot('bay-3', 'multi', null);
    const orphan = slot('multi/tray-4', undefined, null);
    const { groups, unassigned } = feederGroups([one, unit('multi'), two, unit('single'), three, orphan]);
    assert.deepEqual([...groups], [['multi', [two, three]], ['single', [one]]]);
    assert.deepEqual(unassigned, [orphan]);
});

test('swatches preserve RGB and RGBA including black and clear filament', () => {
    for (const [value, expected] of [['000000', '#000000'], ['#Aa33Dd', '#Aa33Dd'], ['12345600', '#12345600']])
        assert.equal(filamentColor(value), expected);
    for (const invalid of [null, '', 'red', '#12', 'url(https://example.test/)', '12345678x'])
        assert.equal(filamentColor(invalid), undefined);
});
