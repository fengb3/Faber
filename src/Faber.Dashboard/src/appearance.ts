export {};

type Mode = 'system' | 'light' | 'dark';
type Preferences = { mode: Mode; theme: string; custom: boolean };
type Theme = { id: string; name: string; version: string | null; assets: string[] };
type Catalog = {
    themes: Theme[];
    unavailable: string[];
    custom: 'available' | 'unavailable' | 'absent';
};

const defaults: Preferences = { mode: 'system', theme: 'default', custom: true };
const recovery: Preferences = { ...defaults, custom: false };
const storageKey = 'faber.appearance';
const route = '/dashboard-themes';
const mode = document.querySelector<HTMLSelectElement>('#appearance-mode')!;
const theme = document.querySelector<HTMLSelectElement>('#appearance-theme')!;
const custom = document.querySelector<HTMLInputElement>('#appearance-custom')!;
const save = document.querySelector<HTMLButtonElement>('#appearance-save')!;
const cancel = document.querySelector<HTMLButtonElement>('#appearance-cancel')!;
const refresh = document.querySelector<HTMLButtonElement>('#appearance-refresh')!;
const reset = document.querySelector<HTMLButtonElement>('#appearance-reset')!;
const status = document.querySelector<HTMLElement>('#appearance-status')!;
const details = document.querySelector<HTMLDetailsElement>('#appearance')!;

function readPreferences(): Preferences {
    try {
        const value = JSON.parse(localStorage.getItem(storageKey) ?? 'null') as Partial<Preferences> | null;
        return {
            mode: value?.mode === 'light' || value?.mode === 'dark' ? value.mode : defaults.mode,
            theme: typeof value?.theme === 'string' && /^[a-z0-9][a-z0-9_-]{0,47}$/.test(value.theme)
                ? value.theme : defaults.theme,
            custom: typeof value?.custom === 'boolean' ? value.custom : defaults.custom,
        };
    } catch {
        return { ...defaults };
    }
}

let saved = readPreferences();
let selected = saved;
let active: HTMLLinkElement[] = [];
let pending = new AbortController();
let catalog: Catalog = { themes: [], unavailable: [], custom: 'absent' };
let catalogError = false;
let catalogReady = false;
const pageRevision = Array.from(crypto.getRandomValues(new Uint32Array(2)), value => value.toString(36)).join('-');
let refreshRevision = 0;
let listRequest: AbortController | undefined;

function persist(value: Preferences) {
    saved = { ...value };
    try {
        localStorage.setItem(storageKey, JSON.stringify(saved));
        return true;
    } catch {
        return false;
    }
}

function syncControls(preview: boolean) {
    mode.value = selected.mode;
    theme.value = catalog.themes.some(item => item.id === selected.theme) ? selected.theme : 'default';
    custom.checked = selected.custom && catalog.custom === 'available';
    custom.disabled = catalog.custom !== 'available';
    cancel.disabled = !preview;
}

function hasDeclarations(rules: CSSRuleList): boolean {
    return Array.from(rules).some(rule => ('style' in rule && (rule.style as CSSStyleDeclaration).length > 0)
        || ('cssRules' in rule && hasDeclarations(rule.cssRules as CSSRuleList)));
}

function stageStyle(path: string, signal: AbortSignal): Promise<HTMLLinkElement | null> {
    if (signal.aborted) return Promise.resolve(null);
    return new Promise(resolve => {
        const link = document.createElement('link');
        link.rel = 'stylesheet';
        link.href = path;
        // Load and inspect the sheet before enabling it on the live document.
        link.media = 'not all';
        const timer = window.setTimeout(() => finish(false), 4000);
        const abort = () => finish(false);
        function finish(ok: boolean) {
            window.clearTimeout(timer);
            signal.removeEventListener('abort', abort);
            link.onload = link.onerror = null;
            if (!ok) link.remove();
            resolve(ok ? link : null);
        }
        signal.addEventListener('abort', abort, { once: true });
        link.onload = () => {
            try {
                finish(!!link.sheet && hasDeclarations(link.sheet.cssRules));
            } catch {
                finish(false);
            }
        };
        link.onerror = () => finish(false);
        document.head.append(link);
    });
}

async function decodeAsset(url: string) {
    if (url.endsWith('.woff') || url.endsWith('.woff2')) {
        await new FontFace('FaberThemeProbe', `url(${JSON.stringify(url)})`).load();
        return;
    }
    const image = new Image();
    image.src = url;
    await image.decode();
}

async function stageTheme(option: Theme, signal: AbortSignal) {
    const base = `${route}/${option.id}/rev-${pageRevision}-${refreshRevision}/`;
    // Explicit package dependencies must decode before the sheet can affect the live page.
    const deadline = AbortSignal.any([signal, AbortSignal.timeout(4000)]);
    let abort: () => void = () => {};
    try {
        const expires = new Promise<false>(resolve => {
            abort = () => resolve(false);
            deadline.addEventListener('abort', abort, { once: true });
        });
        const decoded = Promise.all(option.assets.map(asset => decodeAsset(base + asset))).then(() => true, () => false);
        if (!await Promise.race([expires, decoded]) || deadline.aborted) return null;
        return await stageStyle(base + 'theme.css', deadline);
    } finally {
        deadline.removeEventListener('abort', abort);
    }
}

async function apply(value: Preferences, preview = false, note = '') {
    pending.abort();
    pending = new AbortController();
    const { signal } = pending;
    selected = value;
    syncControls(preview);
    save.disabled = true;
    document.documentElement.dataset.colorMode = value.mode;
    if (!catalogReady) {
        // The only editable preference before discovery is the mode. Keep the saved theme ID.
        save.disabled = !preview;
        status.textContent = note || (preview ? '正在预览。' : '');
        return;
    }

    const option = catalog.themes.find(item => item.id === value.theme);
    const [sheet, personal] = await Promise.all([
        option ? stageTheme(option, signal) : null,
        value.custom && catalog.custom === 'available'
            ? stageStyle(route + '/custom.css?refresh=' + pageRevision + '-' + refreshRevision, signal) : null,
    ]);
    if (signal.aborted) {
        sheet?.remove();
        personal?.remove();
        return;
    }

    const failed = value.theme !== 'default' && !sheet;
    const customFailed = value.custom && (catalog.custom === 'unavailable' || (catalog.custom === 'available' && !personal));
    active.forEach(link => link.remove());
    // A failed selected theme falls back to the built-in sheet without any override.
    if (failed) personal?.remove();
    active = [sheet, failed ? null : personal].filter(link => link !== null);
    active.forEach(link => link.media = 'all');
    if (failed) theme.value = 'default';
    if (customFailed || failed) custom.checked = false;
    const notices = [
        failed ? '所选主题不可用，已临时恢复内置主题。请检查主题样式及清单声明的图片和字体。' : '',
        customFailed ? '个人样式不可用，已跳过。' : '',
        catalogError ? '无法读取主题列表。' : '',
        catalog.unavailable.length ? '不可用主题：' + catalog.unavailable.join('、') + '。' : '',
        note,
    ].filter(Boolean);
    status.textContent = notices.join(' ') || (preview ? '正在预览。' : '');
    save.disabled = !preview || failed || customFailed;
    if (failed || customFailed || catalogError) details.open = true;
}

async function reloadCatalog() {
    listRequest?.abort();
    const request = listRequest = new AbortController();
    refresh.disabled = true;
    const timeout = window.setTimeout(() => request.abort(), 4000);
    try {
        const response = await fetch(route + '/catalog', { cache: 'no-store', signal: request.signal, redirect: 'error' });
        if (!response.ok) throw new Error('catalog');
        const latest = await response.json() as Catalog;
        if (listRequest !== request) return;
        catalog = latest;
        catalogError = false;
    } catch {
        if (listRequest !== request) return;
        catalog = { themes: [], unavailable: [], custom: 'absent' };
        catalogError = true;
    } finally {
        window.clearTimeout(timeout);
    }
    theme.replaceChildren(new Option('内置主题', 'default'), ...catalog.themes.map(item =>
        new Option(item.name + (item.version ? ' · ' + item.version : ''), item.id)));
    theme.disabled = false;
    refresh.disabled = false;
    catalogReady = true;
    refreshRevision++;
    await apply(selected, !cancel.disabled);
}

mode.addEventListener('change', () => void apply({ ...selected, mode: mode.value as Mode }, true));
theme.addEventListener('change', () => void apply({ ...selected, theme: theme.value }, true));
custom.addEventListener('change', () => void apply({ ...selected, custom: custom.checked }, true));
save.addEventListener('click', () => {
    const stored = persist(selected);
    syncControls(false);
    save.disabled = true;
    status.textContent = stored ? '已保留外观。' : '已应用外观，本浏览器无法保存偏好。';
});
cancel.addEventListener('click', () => void apply(saved));
refresh.addEventListener('click', () => void reloadCatalog());
function restore() {
    const stored = persist(recovery);
    void apply(recovery, false, stored ? '已恢复内置主题和系统明暗。' : '已恢复内置主题，本浏览器无法保存偏好。');
}
reset.addEventListener('click', restore);

if (new URLSearchParams(location.search).get('theme') === 'default') {
    restore();
    const url = new URL(location.href);
    url.searchParams.delete('theme');
    history.replaceState(history.state, '', url);
} else {
    document.documentElement.dataset.colorMode = saved.mode;
}
syncControls(false);
theme.disabled = true;
void reloadCatalog();
