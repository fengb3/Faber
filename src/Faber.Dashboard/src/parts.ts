import { css, html } from 'lit';
import { repeat } from 'lit/directives/repeat.js';
import type { PartGroup, PartItem, PartKind } from './client';
import { feederGroups, filamentColor, numericReading, partItems, partKinds } from './parts-model';
import { PartStrip, strip } from './part-strip';
import { compactStyles } from './parts-style';
import { componentTheme, ReadingElement, time } from './readings';

const titles = { temperature: '温度', fans: '风扇', lights: '灯光', feeders: '供料器与料槽' };
const states = new Map([['on', '已开启'], ['off', '已关闭'], ['flashing', '闪烁']]);
const missing = '缺测';

const styles = css`
    :host { display:block; min-width:0; overflow-wrap:anywhere }
    h2 { font-size:1.15rem; margin:0 0 .65rem }
    h3 { font-size:1rem; margin:.75rem 0 .4rem }
    p, small { color:var(--muted) }
    p { margin:.35em 0 }
    small { display:block; margin-top:.5em; font-size:.8rem }
    .section + .section { border-top:1px solid var(--line); margin-top:1.2rem; padding-top:1.2rem }
    .cards { display:grid; grid-template-columns:repeat(auto-fit, minmax(min(100%, 174px), 1fr)); gap:.6rem }
    dl { margin:0; min-width:0; border:1px solid var(--line); border-radius:10px; padding:.6em .75em }
    dt { font-weight:600 }
    dd { margin:0; color:var(--muted); font-size:.9rem; font-variant-numeric:tabular-nums }
    dd.primary { color:var(--ink); font-weight:600; margin-top:.2em }
    svg { display:inline-block; width:1em; height:1em; vertical-align:-.13em; margin-right:.3em;
        border:1px solid var(--muted); border-radius:3px;
        background:repeating-conic-gradient(#dedede 0% 25%, white 0% 50%) 0 0 / 8px 8px }
    .stale :is(dt, dd) { color:var(--muted) }
    .warning { color:var(--warning-text) }
`;

const names = new Map([
    ['bed', '热床'], ['chamber', '腔体'], ['fans/part', '部件风扇'], ['fans/side', '辅助风扇'],
    ['fans/left', '左风扇'], ['fans/right', '右风扇'], ['fans/exhaust', '排气风扇'],
    ['lights/chamber', '舱灯'], ['lights/chamber_light', '舱灯'], ['lights/chamber_light2', '舱灯 2'],
]);

function partName(id: string) {
    const nozzle = /^nozzle-(\d+)$/.exec(id);
    if (nozzle) return '喷嘴 ' + (Number(nozzle[1]) + 1);
    const slot = /\/slot-(\d+)$/.exec(id);
    return slot ? String(Number(slot[1]) + 1) : names.get(id) ?? id;
}

function symbol(kind: PartKind, id: string) {
    const path = kind === 'fans' ? 'M12 12C2 12 4 2 9 3c3 0 4 4 3 9C12 2 22 4 21 9c0 3-4 4-9 3 10 0 8 10 3 9-3 0-4-4-3-9 0 10-10 8-9 3 0-3 4-4 9-3Z'
        : kind === 'lights' ? 'M9 18c0-5-4-4-4-9a7 7 0 0 1 14 0c0 5-4 4-4 9H9Zm1 3h4'
        : id === 'bed' ? 'M2 16h20M4 20h16M6 12c-4-4 3-5 0-9m6 9c-4-4 3-5 0-9m6 9c-4-4 3-5 0-9'
        : id === 'chamber' ? 'M12 2 2 7v10l10 5 10-5V7zM2 7l10 5 10-5M12 12v10'
        : /^nozzle-/.test(id) ? 'M6 3h12v6h3v5h-4l-4 6h-2l-4-6H3V9h3ZM6 9h12M7 14h10'
        : 'M10 14V5a2 2 0 0 1 4 0v9a4 4 0 1 1-4 0Z';
    return html`<svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor"
        stroke-width="1.7" stroke-linejoin="round" stroke-linecap="round"><path d=${path}/></svg>`;
}

function card(kind: PartKind, item: PartItem, compact = false) {
    const v = item.values;
    let primary;
    let detail;
    switch (kind) {
        case 'temperature':
            primary = numericReading(v.celsius, ' °C');
            detail = '目标 ' + numericReading(v.targetCelsius, ' °C', '未提供');
            break;
        case 'fans':
            primary = v.forcedOff === true ? '强制停转'
                : v.speedPercent === 0 ? '停止' : typeof v.speedPercent === 'number' ? '有运行档位' : '状态缺测';
            detail = html`<span class="key">档位 </span>${numericReading(v.speedPercent, '%')}`;
            break;
        case 'lights': {
            const mode = typeof v.mode === 'string' && v.mode.trim() ? v.mode : undefined;
            primary = mode ? states.get(mode) ?? mode : '模式缺测';
            break;
        }
        case 'feeders':
            primary = v.occupied === false ? '空槽' : v.occupied === true ? '已占用' : '占用未知';
            if (v.occupied !== false) {
                const color = filamentColor(v.color);
                detail = html`<span class="material"><span class="key">材质 </span>${v.material || missing}</span>${compact ? null : html`<br>`}
                    <span class="key">颜色 </span>${color ? html`<svg class="spool" aria-hidden="true"
                        viewBox="0 0 16 16"><rect width="16" height="16" fill=${color}></rect></svg>
                        <span class="hex">${color}</span>` : html`<span class="missing-color">${compact ? '颜色缺测' : missing}</span>`}`;
            }
            break;
    }
    return html`<dl part="reading" data-part-id=${item.id} data-kind=${kind}
        class=${kind === 'feeders' ? (v.occupied === false ? 'empty' : v.occupied ? 'loaded' : 'unknown') : ''}>
        <dt title=${item.id}>${compact && kind !== 'feeders' ? symbol(kind, item.id) : null}${compact ? partName(item.id) : item.id}</dt>
        <dd class="primary">${primary}</dd>
        ${detail ? html`<dd>${detail}</dd>` : null}
    </dl>`;
}

function cards(kind: PartKind, items: PartItem[], compact: boolean, label: string = titles[kind]) {
    const entries = html`${repeat(items, item => item.id, item => card(kind, item, compact))}`;
    return compact ? strip(label, items.length, entries) : html`<div class="cards">${entries}</div>`;
}

abstract class PartsReading extends ReadingElement {
    static styles = [componentTheme, styles];

    protected group(kind: PartKind) {
        return this.display?.sample?.[kind];
    }

    protected status(kind: PartKind, group?: PartGroup | null) {
        if (group?.coverage === 'unsupported' || (this.sample === undefined && this.source && !this.shows(kind)))
            return '不支持';
        if (!this.display?.sample && !this.display?.loss) return '等待读数';
        return '暂无读数';
    }

    protected timestamp(group: PartGroup) {
        return html`<small>观测于 ${time(group.observedAt)}${group.coverage === 'partial' ? ' · 读数可能不完整' : ''}</small>`;
    }
}

class PrinterPart extends PartsReading {
    static properties = { kind: {}, entityId: { attribute: 'entity-id' } };
    declare kind?: PartKind;
    declare entityId?: string;

    protected override render() {
        const kind = this.kind;
        if (!kind || !partKinds.includes(kind) || !this.entityId) return null;
        const group = this.group(kind);
        const item = group && group.coverage !== 'unsupported'
            ? partItems(kind, group.items).find(part => part.id === this.entityId) : undefined;
        if (!group || !item) return html`<p>${this.entityId} · ${this.status(kind, group)}</p>`;
        return html`${this.display?.loss ? html`<p class="warning" role="status">读数已失效</p>` : null}
            <div class=${this.display?.loss ? 'stale' : ''}>${card(kind, item)}${this.timestamp(group)}</div>`;
    }
}

class PrinterParts extends PartsReading {
    static override styles = [componentTheme, styles, compactStyles];

    private get compact() { return this.hasAttribute('compact'); }

    private visible(kind: PartKind) {
        if (!this.compact) return true;
        const group = this.group(kind);
        if (!this.shows(kind) || group?.coverage === 'unsupported') return false;
        if (group?.coverage !== 'complete') return true;
        return partItems(kind, group.items).length > 0
            || (kind === 'feeders' && group.items.some(item => item.type === 'faber.filament-feeder'));
    }

    protected override render() {
        const kinds = partKinds.filter(kind => this.visible(kind));
        if (this.compact) this.toggleAttribute('data-empty', !kinds.length);
        const stale = this.display?.loss && kinds.some(kind => {
            const group = this.group(kind);
            return group && group.coverage !== 'unsupported';
        });
        return html`${stale ? html`<p class="warning" role="status">部件读数已失效</p>` : null}
            <div class=${stale ? 'stale' : ''}>
                <div class="sections">${repeat(kinds, kind => kind, kind => this.section(kind))}</div>
                ${this.compact && kinds.length ? html`<details>
                    <summary>部件详情</summary>
                    ${kinds.map(kind => {
                        const group = this.group(kind);
                        return group ? html`<h3>${titles[kind]}</h3>${this.timestamp(group)}
                            ${partItems(kind, group.items).map(item => html`<p>${partName(item.id)} · ${item.id}
                                ${kind === 'feeders' && item.values.occupied === true ? ' · 已占用' : null}
                                ${kind === 'feeders' && item.values.occupied !== false
                                    ? ' · 颜色 ' + (filamentColor(item.values.color) ?? missing) : null}</p>`)}` : null;
                    })}
                </details>` : null}
            </div>`;
    }

    private section(kind: PartKind) {
        const group = this.group(kind);
        return html`<section part="section" class="section" data-kind=${kind} aria-labelledby=${kind}>
            <h2 id=${kind}>${titles[kind]}${this.compact && group?.coverage === 'partial'
                ? html`<span class="warning"> · 读数可能不完整</span>` : null}</h2>
            ${group && group.coverage !== 'unsupported' ? html`
                ${kind === 'feeders' ? this.feeders(group) : this.parts(kind, group)}${this.compact ? null : this.timestamp(group)}`
                : html`<p>${this.status(kind, group)}</p>`}
        </section>`;
    }

    private parts(kind: PartKind, group: PartGroup) {
        const items = partItems(kind, group.items);
        if (this.compact && kind === 'temperature' && items.length) {
            const fixed = items.filter(item => item.id === 'bed' || item.id === 'chamber');
            const others = items.filter(item => !fixed.includes(item));
            return html`<div class="zones">
                ${others.length ? cards(kind, others, true, '喷嘴与其他温区') : null}
                ${fixed.map(item => card(kind, item, true))}
            </div>`;
        }
        return items.length ? cards(kind, items, this.compact) : html`<p>${group.coverage === 'complete' ? '无部件' : '暂无读数'}</p>`;
    }

    private feeders(group: PartGroup) {
        const { groups, unassigned } = feederGroups(group.items);
        if (!groups.size && !unassigned.length)
            return html`<p>${group.coverage === 'complete' ? '无供料器' : '暂无读数'}</p>`;
        return html`${repeat(groups, ([id]) => id, ([id, slots]) => html`
            <h3>${id}</h3>${slots.length ? cards('feeders', slots, this.compact, id) : html`<p>暂无料槽读数</p>`}
        `)}
        ${unassigned.length ? html`<h3>供料器归属未知</h3>${cards('feeders', unassigned, this.compact, '供料器归属未知')}` : null}`;
    }
}

export function definePartElements() {
    customElements.define('faber-strip', PartStrip);
    customElements.define('faber-part', PrinterPart);
    customElements.define('faber-parts', PrinterParts);
}
