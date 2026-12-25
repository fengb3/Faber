const maxFrame = 8 * 1024 * 1024;
const maxHeader = 1024;
const ascii = new TextDecoder();

export interface CameraFrame {
    data: Uint8Array<ArrayBuffer>;
    key: boolean;
    observedAt: string;
}

// HTTP chunks can split a header, delimiter or access unit at any byte.
class Bytes {
    #chunk: Uint8Array = new Uint8Array();
    #offset = 0;
    readonly reader: ReadableStreamDefaultReader<Uint8Array>;

    constructor(response: Response) {
        if (!response.body) throw new Error();
        this.reader = response.body.getReader();
    }

    async #available() {
        while (this.#offset === this.#chunk.length) {
            const next = await this.reader.read();
            if (next.done) throw new Error('媒体连接已结束');
            this.#chunk = next.value;
            this.#offset = 0;
        }
    }

    async take(length: number) {
        const result = new Uint8Array(length);
        for (let offset = 0; offset < length;) {
            if (this.#offset === this.#chunk.length) await this.#available();
            const count = Math.min(this.#chunk.length - this.#offset, length - offset);
            result.set(this.#chunk.subarray(this.#offset, this.#offset + count), offset);
            this.#offset += count;
            offset += count;
        }
        return result;
    }

    async header() {
        const header = new Uint8Array(maxHeader);
        for (let i = 0; i < header.length; i++) {
            if (this.#offset === this.#chunk.length) await this.#available();
            header[i] = this.#chunk[this.#offset++]!;
            if (i >= 3 && header[i - 3] === 13 && header[i - 2] === 10 && header[i - 1] === 13 && header[i] === 10)
                return ascii.decode(header.subarray(0, i - 3)).split('\r\n');
        }
        throw new Error('媒体头无效');
    }

    async close() {
        try {
            await this.reader.cancel();
        } catch {
            // An aborted fetch may already have errored the stream.
        } finally {
            this.reader.releaseLock();
        }
    }
}

function frameSize(value: string | null | undefined, max = maxFrame) {
    const size = /^\d+$/.test(value ?? '') ? Number(value) : 0;
    if (size < 1 || size > max) throw new Error('媒体长度无效');
    return size;
}

function observation(value: string | null | undefined) {
    if (!value || !Number.isFinite(Date.parse(value))) throw new Error('媒体时间无效');
    return value;
}

export async function snapshotFrame(response: Response): Promise<CameraFrame> {
    const bytes = new Bytes(response);
    try {
        if (response.headers.get('Content-Type') !== 'video/h264') throw new Error();
        const observedAt = observation(response.headers.get('X-Observed-At'));
        return { data: await bytes.take(frameSize(response.headers.get('Content-Length'))), key: true, observedAt };
    } finally {
        await bytes.close();
    }
}

export async function* liveFrames(response: Response): AsyncGenerator<CameraFrame | null> {
    const bytes = new Bytes(response);
    try {
        const boundary = /^multipart\/mixed;\s*boundary=([\w-]{1,70})$/i.exec(response.headers.get('Content-Type') ?? '')?.[1];
        if (!boundary) throw new Error('媒体封装无效');
        while (true) {
            const [delimiter, ...lines] = await bytes.header();
            if (delimiter !== '--' + boundary) throw new Error('媒体边界无效');
            const headers = new Headers(lines.map((line): [string, string] => {
                const colon = line.indexOf(':');
                if (colon < 1) throw new Error('媒体头无效');
                return [line.slice(0, colon), line.slice(colon + 1).trim()];
            }));
            const type = headers.get('Content-Type');
            const data = await bytes.take(frameSize(headers.get('Content-Length'), type === 'application/json' ? 128 : maxFrame));
            if (ascii.decode(await bytes.take(2)) !== '\r\n') throw new Error('媒体边界无效');
            if (type === 'application/json' && JSON.parse(ascii.decode(data)).state === 'reconnecting') {
                yield null;
                continue;
            }
            const kind = headers.get('X-Frame-Type');
            if (type !== 'video/h264' || (kind !== 'key' && kind !== 'delta')) throw new Error('媒体类型无效');
            yield { data, key: kind === 'key', observedAt: observation(headers.get('X-Observed-At')) };
        }
    } finally {
        await bytes.close();
    }
}
