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

export interface Readings extends Partial<Record<PartKind, PartGroup | null>> {
    cameras?: PartGroup | null;
    alert?: { sources: { source: string; coverage: string;
        active: { alertId: string; code: number; confirmed: boolean }[] }[] } | null;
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
    printerId: string;
    topics: string[];
    listeners: Set<Listener>;
    data?: Readings;
};

interface Frame {
    type: string;
    requestId?: string;
    subId?: string;
    printerId?: string;
    data?: Readings;
}

export class Unauthorized extends Error {}

export async function pair(code: string, signal: AbortSignal): Promise<string> {
    const response = await fetch('/api/v1/pair', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ code }), signal, redirect: 'error',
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

    constructor(accessToken: string) {
        this.#token = accessToken;
    }

    get ready() {
        return this.#ready;
    }

    async #items<T>(path: string): Promise<T[]> {
        const response = await fetch('/api/v1/' + path, {
            headers: { Authorization: 'Bearer ' + this.#token },
            signal: this.#abort.signal, redirect: 'error',
        });
        if (response.status === 401) throw new Unauthorized();
        if (!response.ok) throw new Error();
        return (await response.json()).items;
    }

    printers() {
        return this.#items<Printer>('printers');
    }

    async topics(printerId: string) {
        const items = await this.#items<{ topic: string }>('topics?printerId=' + encodeURIComponent(printerId));
        return items.map(item => item.topic);
    }

    async camera(printerId: string, lens: string, operation: 'snapshot' | 'live', signal: AbortSignal) {
        if (!/^[\da-f-]{36}$/i.test(printerId) || !/^[\w.-]{1,128}$/.test(lens) || lens === '.' || lens === '..')
            throw new Error();
        const response = await fetch(`/api/v1/printers/${printerId}/cameras/${lens}/${operation}`, {
            headers: { Authorization: 'Bearer ' + this.#token },
            signal: AbortSignal.any([signal, this.#abort.signal]), redirect: 'error', cache: 'no-store',
        });
        if (response.status === 401) throw new Unauthorized();
        if (!response.ok) throw new Error();
        return response;
    }

    connect(onReady: () => void, onDisconnect: () => void) {
        if (this.#socket || this.#abort.signal.aborted) throw new Error();
        const url = new URL('/api/v1/events', location.href);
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

    subscribe(printerId: string, topics: string[], listener: Listener): () => void {
        if (!this.#ready || !topics.length) throw new Error();
        const sorted = [...new Set(topics)].sort();
        let existing = [...this.#subscriptions].find(([, sub]) =>
            sub.printerId === printerId && sub.topics.length === sorted.length &&
            sorted.every((t, index) => sub.topics[index] === t));
        if (!existing) {
            const subId = String(++this.#sequence);
            const sub: Subscription = { printerId, topics: sorted, listeners: new Set() };
            this.#socket!.send(JSON.stringify({
                op: 'subscribe', requestId: subId, subId, topics: sorted, printerIds: [printerId],
            }));
            this.#subscriptions.set(subId, sub);
            existing = [subId, sub];
        }
        const [id, sub] = existing;
        const notify: Listener = (data, snapshot) => listener(data, snapshot);
        sub.listeners.add(notify);
        if (sub.data) notify(sub.data, true);
        return () => {
            if (!sub.listeners.delete(notify) || sub.listeners.size) return;
            this.#subscriptions.delete(id);
            sub.data = undefined;
            this.#socket?.send(JSON.stringify({
                op: 'unsubscribe', requestId: String(++this.#sequence), subId: id,
            }));
        };
    }

    #receive(frame: Frame) {
        const sub = frame.subId && this.#subscriptions.get(frame.subId);
        if (!sub || frame.printerId !== sub.printerId || !frame.data) return;
        if (frame.type === 'snapshot') sub.data = frame.data;
        else if (frame.type === 'update' && sub.data) sub.data = { ...sub.data, ...frame.data };
        else return;
        for (const notify of sub.listeners) notify(sub.data, frame.type === 'snapshot');
    }

    close() {
        const socket = this.#socket;
        this.#socket = undefined;
        this.#ready = false;
        this.#abort.abort();
        this.#token = '';
        socket?.close();
        for (const sub of this.#subscriptions.values()) {
            sub.data = undefined;
            for (const notify of sub.listeners) notify(undefined, false);
            sub.listeners.clear();
        }
        this.#subscriptions.clear();
    }
}
