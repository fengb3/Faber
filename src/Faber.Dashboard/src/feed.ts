import type { FaberClient, Readings } from './client';

export interface Display {
    loss?: 'service' | 'printer';
    connection?: string;
    sample?: Readings;
    removed?: boolean;
}

export type DisplayListener = (display: Display) => void;

export interface ReadingSource {
    readonly printerId: string;
    readonly topics: readonly string[];
    watch(listener: DisplayListener): () => void;
}

// Keep the last observation only for display. It never seeds a new subscription.
export class Feed {
    readonly printerId: string;
    readonly topics: string[];
    #client: FaberClient;
    #allPrinters: boolean;
    #listeners = new Set<DisplayListener>();
    #release?: () => void;
    #display: Display = {};
    #retired = false;
    #keepHistory: boolean;

    constructor(client: FaberClient, printerId: string, topics: string[], allPrinters = false, keepHistory = true) {
        this.#client = client;
        this.printerId = printerId;
        this.topics = topics;
        this.#allPrinters = allPrinters;
        this.#keepHistory = keepHistory;
    }

    reconnect(client: FaberClient) {
        this.#client = client;
        this.#subscribe();
    }

    retire() {
        this.#retired = true;
        this.#release?.();
        this.#release = undefined;
        this.#display = {};
        for (const notify of this.#listeners) notify(this.#display);
        this.#listeners.clear();
    }

    watch(listener: DisplayListener) {
        if (this.#retired) {
            listener({});
            return () => {};
        }
        const first = !this.#listeners.size;
        const notify: DisplayListener = value => listener(value);
        this.#listeners.add(notify);
        notify(this.#display);
        if (first) this.#subscribe();
        return () => {
            if (!this.#listeners.delete(notify) || this.#listeners.size) return;
            this.#release?.();
            this.#release = undefined;
            this.#display = {};
        };
    }

    #subscribe() {
        this.#release?.();
        if (!this.#listeners.size || !this.topics.length || !this.#client.ready) return;
        this.#release = this.#client.subscribe(this.printerId, this.topics, (data, snapshot) => {
            const connection = data?.connection?.state;
            const sample = this.#keepHistory ? this.#display.sample : undefined;
            if (data && snapshot && !Object.keys(data).length) {
                this.#display = { removed: true };
            } else if (!data && !this.#display.removed) {
                this.#display = { loss: 'service', sample };
            } else if (!data) {
                return;
            } else if (connection === 'offline' || connection === 'reconnecting' || connection === 'error') {
                // A disconnected browser may have missed a target change under the same ID.
                // Only a continuous subscription can tie a loss update to the last sample.
                this.#display = { loss: 'printer', connection, sample: snapshot ? undefined : sample };
            } else if (connection === 'online' && this.#display.loss && !snapshot) {
                // Recovery must start with a full sample, never a partial update.
                return;
            } else {
                // Unknown after a configuration change, removal and explicit nulls invalidate old data.
                this.#display = { connection, sample: data };
            }
            for (const notify of this.#listeners) notify(this.#display);
        }, this.#allPrinters);
    }
}
