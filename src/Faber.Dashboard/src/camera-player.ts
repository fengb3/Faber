import { CameraMp4 } from './camera-mp4';
import type { CameraFrame } from './camera-stream';

const Media = globalThis.MediaSource ?? (globalThis as typeof globalThis & {
    ManagedMediaSource?: typeof MediaSource;
}).ManagedMediaSource;

export const supportsLive = !!Media;
export class UnsupportedLive extends Error {}

function waitFor(target: EventTarget, event: string, signal: AbortSignal) {
    return new Promise<void>((resolve, reject) => {
        if (signal.aborted) return reject(signal.reason);
        const stop = new AbortController();
        const finish = (error?: unknown) => {
            stop.abort();
            if (error) reject(error);
            else resolve();
        };
        const options = { once: true, signal: stop.signal };
        target.addEventListener(event, () => finish(), options);
        target.addEventListener('error', () => finish(new Error('媒体无法播放')), options);
        signal.addEventListener('abort', () => finish(signal.reason), options);
    });
}

export function copyPicture(video: HTMLVideoElement, canvas: HTMLCanvasElement) {
    if (video.readyState < HTMLMediaElement.HAVE_CURRENT_DATA || !video.videoWidth || !video.videoHeight) return false;
    canvas.width = video.videoWidth;
    canvas.height = video.videoHeight;
    canvas.getContext('2d')!.drawImage(video, 0, 0);
    return true;
}

function detach(video: HTMLVideoElement, url: string) {
    video.pause();
    video.removeAttribute('src');
    video.load();
    URL.revokeObjectURL(url);
}

export async function showSnapshot(frame: CameraFrame, canvas: HTMLCanvasElement, signal: AbortSignal) {
    const file = new CameraMp4(frame);
    const video = document.createElement('video');
    video.muted = true;
    video.playsInline = true;
    video.preload = 'auto';
    const url = URL.createObjectURL(new Blob([file.init, file.fragment(frame, 1000)], { type: 'video/mp4' }));
    try {
        const loaded = waitFor(video, 'loadeddata', signal);
        video.src = url;
        await loaded;
        signal.throwIfAborted();
        if (!copyPicture(video, canvas)) throw new Error('截图无法解码');
    } finally {
        detach(video, url);
    }
}

// One instance per uninterrupted run. Awaiting each append applies backpressure to fetch.
export class CameraPlayer {
    #video: HTMLVideoElement;
    #file: CameraMp4;
    #source: MediaSource;
    #url: string;
    #buffer: Promise<SourceBuffer>;
    #signal: AbortSignal;
    #lastTimestamp?: number;
    #time = 0;
    #playing = false;
    #closed = false;
    #lifetime = new AbortController();
    #failed: () => void;
    #callback?: number;
    #observations: { time: number; observedAt: string }[] = [];
    #keyframes: number[] = [];

    constructor(video: HTMLVideoElement, first: CameraFrame, signal: AbortSignal,
        shown: (value: string) => void, failed: () => void) {
        this.#video = video;
        this.#signal = AbortSignal.any([signal, this.#lifetime.signal]);
        this.#failed = failed;
        this.#file = new CameraMp4(first);
        if (!Media?.isTypeSupported(this.#file.type)) throw new UnsupportedLive();
        this.#source = new Media();
        this.#url = URL.createObjectURL(this.#source);
        this.#buffer = this.#open();
        video.muted = true;
        video.disableRemotePlayback = true;
        video.src = this.#url;
        video.addEventListener('error', failed, { signal: this.#signal });
        const presented = (mediaTime: number) => {
            if (this.#closed) return;
            while (this.#observations.length > 1 && this.#observations[1]!.time <= mediaTime + 0.001)
                this.#observations.shift();
            if (this.#observations[0]) shown(this.#observations[0].observedAt);
        };
        if ('requestVideoFrameCallback' in video) {
            const next: VideoFrameRequestCallback = (_, metadata) => {
                presented(metadata.mediaTime);
                if (!this.#closed) this.#callback = video.requestVideoFrameCallback(next);
            };
            this.#callback = video.requestVideoFrameCallback(next);
        } else {
            const fallback = () => presented(this.#video.currentTime);
            this.#video.addEventListener('playing', fallback, { signal: this.#signal });
            this.#video.addEventListener('timeupdate', fallback, { signal: this.#signal });
        }
    }

    async #open() {
        await waitFor(this.#source, 'sourceopen', this.#signal);
        this.#signal.throwIfAborted();
        const buffer = this.#source.addSourceBuffer(this.#file.type);
        await this.#write(buffer, () => buffer.appendBuffer(this.#file.init));
        return buffer;
    }

    #write(buffer: SourceBuffer, write: () => void) {
        write();
        return waitFor(buffer, 'updateend', this.#signal);
    }

    async append(frame: CameraFrame) {
        const buffer = await this.#buffer;
        this.#signal.throwIfAborted();
        const timestamp = Date.parse(frame.observedAt);
        const duration = this.#lastTimestamp === undefined ? 67 : Math.max(10, Math.min(500, timestamp - this.#lastTimestamp));
        this.#lastTimestamp = timestamp;
        this.#observations.push({ time: this.#time / 1000, observedAt: frame.observedAt });
        if (this.#observations.length > 300) this.#observations.shift();
        if (frame.key) this.#keyframes.push(this.#time / 1000);
        this.#time += duration;
        await this.#write(buffer, () => buffer.appendBuffer(this.#file.fragment(frame, duration)));
        this.#signal.throwIfAborted();
        const ranges = buffer.buffered;
        if (ranges.length) {
            const end = ranges.end(ranges.length - 1);
            const start = ranges.start(ranges.length - 1);
            if (end - this.#video.currentTime > 1.5 || this.#video.currentTime < start)
                this.#video.currentTime = Math.max(start, end - 0.35);
            // SourceBuffer removal can extend to a random access point. Trim only
            // at a known keyframe behind the playhead to preserve its dependencies.
            while (this.#keyframes.length > 1 && this.#keyframes[1]! <= this.#video.currentTime - 6)
                this.#keyframes.shift();
            const trim = (this.#keyframes[0] ?? 0) - 0.001;
            if (trim - ranges.start(0) >= 3) await this.#write(buffer, () => buffer.remove(0, trim));
            else if (end - ranges.start(0) > 45) throw new Error('等待可用关键帧');
        }
        if (!this.#playing) {
            this.#playing = true;
            // Playback may wait for more buffered frames, so appending must continue.
            void this.#video.play().catch(() => {
                if (!this.#closed) this.#failed();
            });
        }
    }

    close() {
        if (this.#closed) return;
        this.#closed = true;
        this.#lifetime.abort();
        if (this.#callback !== undefined) this.#video.cancelVideoFrameCallback(this.#callback);
        detach(this.#video, this.#url);
    }
}
