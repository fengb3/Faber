import type { ReadingSource } from './feed';

export interface CameraAccess {
    readonly ready: boolean;
    camera(printerId: string, lens: string, operation: 'snapshot' | 'live', signal: AbortSignal): Promise<Response>;
}

export interface PrinterContext {
    source: ReadingSource;
    camera: CameraAccess;
}

export class PrinterContextRequest extends Event {
    release?: () => void;

    constructor(readonly receive: (context: PrinterContext | undefined) => void) {
        super('faber-printer-context', { bubbles: true, composed: true });
    }
}
