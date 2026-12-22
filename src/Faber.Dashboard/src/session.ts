import { FaberClient, pair, serviceOrigin, Unauthorized } from './client';
import { Feed } from './feed';
import type { ReadingSource } from './feed';

const topics = Object.freeze(['printer.connection', 'printer.progress', 'printer.job', 'printer.alert',
    'printer.cameras', 'printer.temperature', 'printer.fans', 'printer.lights', 'printer.feeders']);

export type SessionState = 'idle' | 'connecting' | 'ready' | 'disconnected' | 'unauthorized' | 'closed';

export class DashboardSession extends EventTarget {
    #origin: string;
    #token: string;
    #state: SessionState = 'idle';
    #client?: FaberClient;
    #sources = new Map<string, { feed: Feed; leases: number }>();
    #retry?: number;
    #delay = 500;
    #online?: AbortController;
    #lookups = new Set<FaberClient>();

    constructor(origin: string, accessToken: string) {
        super();
        this.#origin = serviceOrigin(origin);
        this.#token = accessToken;
    }

    static async pair(origin: string, code: string, signal: AbortSignal) {
        return new DashboardSession(origin, await pair(code, signal, origin));
    }

    get state() { return this.#state; }
    get ready() { return this.#state === 'ready'; }
    get origin() { return this.#origin; }

    async printers() {
        if (!this.#token) throw new Unauthorized();
        const client = new FaberClient(this.#token, this.origin);
        this.#lookups.add(client);
        try {
            return await client.printers();
        } catch (error) {
            if (error instanceof Unauthorized && this.#token) this.#stop('unauthorized');
            throw error;
        } finally {
            this.#lookups.delete(client);
            client.close();
        }
    }

    source(printerId: string): ReadingSource {
        return {
            printerId, topics,
            watch: listener => {
                if (!this.#token) {
                    listener({});
                    return () => {};
                }
                const first = this.#sources.size === 0;
                let entry = this.#sources.get(printerId);
                if (!entry) {
                    const client = this.#client ??= new FaberClient(this.#token, this.origin);
                    entry = { feed: new Feed(client, printerId, [...topics], false, false), leases: 0 };
                    this.#sources.set(printerId, entry);
                }
                entry.leases++;
                const release = entry.feed.watch(listener);
                if (first && this.#sources.size) this.#activate();
                let released = false;
                return () => {
                    if (released) return;
                    released = true;
                    release();
                    if (--entry.leases || this.#sources.get(printerId) !== entry) return;
                    this.#sources.delete(printerId);
                    if (!this.#sources.size) this.#stop('idle');
                };
            },
        };
    }

    async camera(printerId: string, lens: string, operation: 'snapshot' | 'live', signal: AbortSignal) {
        const client = this.#client;
        if (!client || !this.ready) throw new Error('监看未连接');
        try {
            return await client.camera(printerId, lens, operation, signal);
        } catch (error) {
            if (error instanceof Unauthorized && client === this.#client) this.#stop('unauthorized');
            throw error;
        }
    }

    close() {
        this.#stop('closed');
    }

    #activate() {
        const online = this.#online = new AbortController();
        window.addEventListener('offline', () => {
            if (this.#client) this.#lost(this.#client);
        }, { signal: online.signal });
        window.addEventListener('online', () => {
            if (!this.#client) void this.#start();
        }, { signal: online.signal });
        void this.#start();
    }

    async #start() {
        window.clearTimeout(this.#retry);
        const client = this.#client ??= new FaberClient(this.#token, this.origin);
        this.#setState('connecting');
        try {
            // The server aborts the socket on revoke. Recheck the grant over HTTP before reconnecting.
            await client.printers();
            if (client !== this.#client) return;
            client.connect(() => {
                this.#delay = 500;
                this.#setState('ready');
                for (const entry of this.#sources.values()) entry.feed.reconnect(client);
            }, () => this.#lost(client));
        } catch (error) {
            if (client !== this.#client) return;
            if (error instanceof Unauthorized) this.#stop('unauthorized');
            else this.#lost(client);
        }
    }

    #lost(client: FaberClient) {
        if (client !== this.#client) return;
        this.#client = undefined;
        client.close();
        if (!this.#sources.size || !this.#token) return;
        this.#retry = window.setTimeout(() => void this.#start(), this.#delay);
        this.#delay = Math.min(15000, this.#delay * 2);
        this.#setState('disconnected');
    }

    #stop(state: 'idle' | 'unauthorized' | 'closed') {
        if (state === 'idle' && !this.#token) return;
        window.clearTimeout(this.#retry);
        this.#online?.abort();
        this.#online = undefined;
        const client = this.#client;
        this.#client = undefined;
        if (state !== 'idle') {
            this.#token = '';
            for (const lookup of this.#lookups) lookup.close();
            this.#lookups.clear();
        }
        const entries = [...this.#sources.values()];
        this.#sources.clear();
        for (const { feed } of entries) feed.retire();
        client?.close();
        this.#delay = 500;
        this.#setState(state);
    }

    #setState(state: SessionState) {
        if (this.#state === state) return;
        this.#state = state;
        this.dispatchEvent(new Event('statechange'));
    }
}
