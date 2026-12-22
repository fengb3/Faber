import { css, html } from 'lit';
import { repeat } from 'lit/directives/repeat.js';
import type { PartGroup, PartItem, PartKind } from './client';
import { feederGroups, filamentColor, numericReading, partItems, partKinds } from './parts-model';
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

function card(kind: PartKind, item: PartItem) {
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
            detail = '档位 ' + numericReading(v.speedPercent, '%');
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
                detail = html`材质 ${v.material || missing}<br>颜色 ${color ? html`<svg aria-hidden="true"
                    viewBox="0 0 16 16"><rect width="16" height="16" fill=${color}></rect></svg>${color}` : missing}`;
            }
            break;
    }
    return html`<dl part="reading" data-part-id=${item.id}>
        <dt>${item.id}</dt><dd class="primary">${primary}</dd>${detail ? html`<dd>${detail}</dd>` : null}
    </dl>`;
}

function cards(kind: PartKind, items: PartItem[]) {
    return html`<div class="cards">${repeat(items, item => item.id, item => card(kind, item))}</div>`;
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
    protected override render() {
        const stale = this.display?.loss && partKinds.some(kind => {
            const group = this.group(kind);
            return group && group.coverage !== 'unsupported';
        });
        return html`${stale ? html`<p class="warning" role="status">部件读数已失效</p>` : null}
            <div class=${stale ? 'stale' : ''}>${partKinds.map(kind => this.section(kind))}</div>`;
    }

    private section(kind: PartKind) {
        const group = this.group(kind);
        return html`<section part="section" class="section" aria-labelledby=${kind}>
            <h2 id=${kind}>${titles[kind]}</h2>
            ${group && group.coverage !== 'unsupported' ? html`
                ${kind === 'feeders' ? this.feeders(group) : this.parts(kind, group)}${this.timestamp(group)}`
                : html`<p>${this.status(kind, group)}</p>`}
        </section>`;
    }

    private parts(kind: PartKind, group: PartGroup) {
        const items = partItems(kind, group.items);
        return items.length ? cards(kind, items) : html`<p>${group.coverage === 'complete' ? '无部件' : '暂无读数'}</p>`;
    }

    private feeders(group: PartGroup) {
        const { groups, unassigned } = feederGroups(group.items);
        if (!groups.size && !unassigned.length)
            return html`<p>${group.coverage === 'complete' ? '无供料器' : '暂无读数'}</p>`;
        return html`${repeat(groups, ([id]) => id, ([id, slots]) => html`
            <h3>${id}</h3>${slots.length ? cards('feeders', slots) : html`<p>暂无料槽读数</p>`}
        `)}
        ${unassigned.length ? html`<h3>供料器归属未知</h3>${cards('feeders', unassigned)}` : null}`;
    }
}

export function definePartElements() {
    customElements.define('faber-part', PrinterPart);
    customElements.define('faber-parts', PrinterParts);
}
