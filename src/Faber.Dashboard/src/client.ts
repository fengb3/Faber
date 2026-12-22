export interface Printer {
    id: string;
    name: string;
    driver: string;
    via: string;
}

export type PartKind = 'temperature' | 'fans' | 'lights' | 'feeders';

export interface PartItem {
    id: string;
    type: string;
    parentId?: string;
    values: Record<string, string | number | boolean | null>;
}

export interface PartGroup {
    observedAt: string;
    coverage: 'complete' | 'partial' | 'unsupported';
    items: PartItem[];
}

export interface AlertItem {
    alertId: string;
    code: number;
    confirmed: boolean;
    observedAt?: string;
}

export interface Readings extends Partial<Record<PartKind, PartGroup | null>> {
    cameras?: PartGroup | null;
    alert?: { sources: { source: string; coverage: string; observedAt?: string;
        active: AlertItem[] }[] } | null;
    progress?: {
        observedAt: string;
        percent?: number | null;
        layer?: number | null;
        totalLayers?: number | null;
        remainingMinutes?: number | null;
    } | null;
    job?: {
        observedAt: string;
        jobId?: string | null;
        deviceTaskId?: string | null;
        jobName?: string | null;
        plate?: number | null;
        skippedObjectIds?: number[] | null;
        state?: string | null;
        phase: string;
        result?: string | null;
        errorCode?: number | null;
        endedAt?: string | null;
    } | null;
    connection?: { state: string } | null;
}

type Listener = (data: Readings | undefined, snapshot: boolean) => void;
type Subscription = {
    printerId?: string;
    topics: string[];
    listeners: Map<string, Set<Listener>>;
    readings: Map<string, Readings>;
    removed: Set<string>;
};

interface Frame {
    type: string;
    requestId?: string;
    subId?: string;
    printerId?: string;
    data?: Readings;
}

export class Unauthorized extends Error {}

export function serviceOrigin(value: string): string {
    const url = new URL(value);
    if (!['http:', 'https:'].includes(url.protocol) || value !== url.origin)
        throw new TypeError('需要完整的 HTTP(S) 服务来源');
    return url.origin;
}

export async function pair(code: string, signal: AbortSignal, origin = location.origin): Promise<string> {
    const response = await fetch(serviceOrigin(origin) + '/api/v1/pair', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ code }), signal, redirect: 'error', credentials: 'omit',
    });
    if (response.status === 401) throw new Unauthorized();
    if (response.status === 429) throw new RangeError();
    if (!response.ok) throw new Error();
    return (await response.json()).accessToken;
}

// A client owns a single authenticated socket, even for an empty registry:
// the server aborts it when this browser's grant is revoked.
export class FaberClient {
    #token: string;
    #socket?: WebSocket;
    #abort = new AbortController();
    #subscriptions = new Map<string, Subscription>();
    #sequence = 0;
    #ready = false;
    #origin: string;

    constructor(accessToken: string, origin?: string) {
        this.#token = accessToken;
        // The default can be resolved lazily by non-browser callers.
        this.#origin = origin === undefined ? '' : serviceOrigin(origin);
    }

    get ready() {
        return this.#ready;
    }

    async #items<T>(path: string): Promise<T[]> {
        const response = await fetch(this.#origin + '/api/v1/' + path, {
            headers: { Authorization: 'Bearer ' + this.#token },
            signal: this.#abort.signal, redirect: 'error', credentials: 'omit',
        });
        if (response.status === 401) throw new Unauthorized();
        if (!response.ok) throw new Error();
        return (await response.json()).items;
    }

    printers() {
        return this.#items<Printer>('printers');
    }

    async topics(printerId?: string) {
        const items = await this.#items<{ topic: string }>(printerId ? 'topics?printerId=' + encodeURIComponent(printerId) : 'topics');
        return items.map(item => item.topic);
    }

    async camera(printerId: string, lens: string, operation: 'snapshot' | 'live', signal: AbortSignal) {
        if (!/^[\da-f-]{36}$/i.test(printerId) || !/^[\w.-]{1,128}$/.test(lens) || lens === '.' || lens === '..')
            throw new Error();
        const response = await fetch(this.#origin + `/api/v1/printers/${printerId}/cameras/${lens}/${operation}`, {
            headers: { Authorization: 'Bearer ' + this.#token },
            signal: AbortSignal.any([signal, this.#abort.signal]), redirect: 'error', cache: 'no-store', credentials: 'omit',
        });
        if (response.status === 401) throw new Unauthorized();
        if (!response.ok) throw new Error();
        return response;
    }

    connect(onReady: () => void, onDisconnect: () => void) {
        if (this.#socket || this.#abort.signal.aborted) throw new Error();
        const url = new URL('/api/v1/events', this.#origin || location.href);
        url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:';
        const socket = this.#socket = new WebSocket(url);
        const disconnected = () => {
            if (socket !== this.#socket) return;
            this.close();
            onDisconnect();
        };
        socket.onclose = disconnected;
        socket.onopen = () => {
            if (socket === this.#socket)
                socket.send(JSON.stringify({ op: 'auth', requestId: 'auth', accessToken: this.#token }));
        };
        socket.onmessage = event => {
            if (socket !== this.#socket) return;
            let frame: Frame;
            try {
                frame = JSON.parse(event.data);
            } catch {
                disconnected();
                return;
            }
            if (!frame || frame.type === 'error') return disconnected();
            if (!this.#ready) {
                if (frame.type !== 'ready' || frame.requestId !== 'auth') return disconnected();
                this.#ready = true;
                onReady();
                return;
            }
            this.#receive(frame);
        };
    }

    subscribe(printerId: string, topics: string[], listener: Listener, allPrinters = false): () => void {
        if (!this.#ready || !topics.length) throw new Error();
        const sorted = [...new Set(topics)].sort();
        const target = allPrinters ? undefined : printerId;
        let existing = [...this.#subscriptions].find(([, sub]) =>
            sub.printerId === target && sub.topics.length === sorted.length &&
            sorted.every((t, index) => sub.topics[index] === t));
        if (!existing) {
            const subId = String(++this.#sequence);
            const sub: Subscription = { printerId: target, topics: sorted, listeners: new Map(),
                readings: new Map(), removed: new Set() };
            this.#socket!.send(JSON.stringify({
                op: 'subscribe', requestId: subId, subId, topics: sorted, printerIds: target ? [target] : undefined,
            }));
            this.#subscriptions.set(subId, sub);
            existing = [subId, sub];
        }
        const [id, sub] = existing;
        const listeners = sub.listeners.get(printerId) ?? new Set<Listener>();
        const notify: Listener = (data, snapshot) => listener(data, snapshot);
        listeners.add(notify);
        sub.listeners.set(printerId, listeners);
        const cached = sub.readings.get(printerId);
        if (cached) notify(cached, true);
        else if (sub.removed.has(printerId)) notify({}, true);
        return () => {
            if (!listeners.delete(notify) || listeners.size) return;
            sub.listeners.delete(printerId);
            if (sub.listeners.size) return;
            this.#subscriptions.delete(id);
            sub.readings.clear();
            sub.removed.clear();
            this.#socket?.send(JSON.stringify({
                op: 'unsubscribe', requestId: String(++this.#sequence), subId: id,
            }));
        };
    }

    #receive(frame: Frame) {
        const sub = frame.subId && this.#subscriptions.get(frame.subId);
        const printerId = frame.printerId;
        if (!sub || !printerId || (sub.printerId && sub.printerId !== printerId) ||
            sub.removed.has(printerId) || !frame.data) return;
        const previous = sub.readings.get(printerId);
        let data: Readings;
        if (frame.type === 'snapshot') data = frame.data;
        else if (frame.type === 'update' && previous) data = { ...previous, ...frame.data };
        else return;
        // An empty snapshot retires this registration for the life of the subscription.
        if (Object.keys(data).length) sub.readings.set(printerId, data);
        else {
            sub.readings.delete(printerId);
            sub.removed.add(printerId);
        }
        for (const notify of sub.listeners.get(printerId) ?? []) notify(data, frame.type === 'snapshot');
    }

    close() {
        const socket = this.#socket;
        this.#socket = undefined;
        this.#ready = false;
        this.#abort.abort();
        this.#token = '';
        socket?.close();
        for (const sub of this.#subscriptions.values()) {
            sub.readings.clear();
            sub.removed.clear();
            for (const listeners of sub.listeners.values()) {
                for (const notify of listeners) notify(undefined, false);
                listeners.clear();
            }
            sub.listeners.clear();
        }
        this.#subscriptions.clear();
    }
}
