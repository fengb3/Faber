import { createFile, DataStream, BoxParser } from 'mp4box';
import type { CameraFrame } from './camera-stream';

function nals(data: Uint8Array<ArrayBuffer>) {
    const units: Uint8Array<ArrayBuffer>[] = [];
    let start = -1;
    let zeros = 0;
    for (let i = 0; i < data.length; i++) {
        const byte = data[i];
        if (byte === 0) {
            zeros++;
            continue;
        }
        if (byte === 1 && zeros >= 2) {
            if (start >= 0) units.push(data.subarray(start, i - zeros));
            start = i + 1;
        }
        zeros = 0;
    }
    if (start >= 0) units.push(data.subarray(start, data.length - zeros));
    if (!units.length || units.some(unit => unit.length < 2)) throw new Error('无效 H.264 图像');
    return units;
}

// Read the coded size and crop from the H.264 sequence parameter set.
function dimensions(sps: Uint8Array) {
    let zeros = 0;
    const rbsp = sps.subarray(4).filter(byte => {
        const escaped = zeros >= 2 && byte === 3;
        zeros = byte === 0 ? zeros + 1 : 0;
        return !escaped;
    });
    let position = 0;
    const bit = () => {
        if (position >= rbsp.length * 8) throw new Error('H.264 参数不完整');
        const i = position++;
        return (rbsp[i >> 3]! >> (7 - (i & 7))) & 1;
    };
    const golomb = () => {
        let length = 0;
        while (!bit()) if (++length > 24) throw new Error('H.264 参数无效');
        let value = 1;
        while (length--) value = value * 2 + bit();
        return value - 1;
    };
    const signed = () => {
        const value = golomb();
        return value % 2 ? (value + 1) / 2 : -value / 2;
    };
    golomb(); // seq_parameter_set_id
    let chroma = 1;
    if ([44, 83, 86, 100, 110, 118, 122, 128, 134, 135, 138, 139, 144, 244].includes(sps[1]!)) {
        chroma = golomb();
        if (chroma > 3) throw new Error();
        if (chroma === 3 && bit()) chroma = 0;
        golomb(); // luma bit depth
        golomb(); // chroma bit depth
        bit();
        if (bit()) {
            for (let i = 0; i < (chroma === 3 ? 12 : 8); i++) {
                if (!bit()) continue;
                let previous = 8, next = 8;
                for (let j = 0; j < (i < 6 ? 16 : 64); j++) {
                    if (next) next = (previous + signed() + 256) & 255;
                    previous = next || previous;
                }
            }
        }
    }
    golomb(); // log2_max_frame_num_minus4
    const order = golomb();
    if (order === 0) golomb();
    if (order === 1) {
        bit();
        signed();
        signed();
        const cycle = golomb();
        if (cycle > 255) throw new Error();
        for (let i = 0; i < cycle; i++) signed();
    }
    golomb(); // max_num_ref_frames
    bit();
    let width = (golomb() + 1) * 16;
    let height = (golomb() + 1) * 16;
    const fieldFactor = 2 - bit();
    if (fieldFactor === 2) bit();
    height *= fieldFactor;
    bit();
    if (bit()) {
        width -= (golomb() + golomb()) * (chroma === 1 || chroma === 2 ? 2 : 1);
        height -= (golomb() + golomb()) * fieldFactor * (chroma === 1 ? 2 : 1);
    }
    if (width < 1 || height < 1 || width > 8192 || height > 8192) throw new Error('H.264 尺寸无效');
    return { width, height };
}

function configuration(sps: Uint8Array[], pps: Uint8Array[]) {
    const first = sps[0];
    if (!first || first.length < 4 || sps.length > 31 || !pps.length || pps.length > 255) throw new Error();
    const record = new DataStream();
    record.writeUint8Array(new Uint8Array([1, first[1]!, first[2]!, first[3]!, 255, 224 | sps.length]));
    for (const set of sps) writeSet(set);
    record.writeUint8(pps.length);
    for (const set of pps) writeSet(set);
    return record.buffer;

    function writeSet(set: Uint8Array) {
        if (set.length > 65535) throw new Error();
        record.writeUint16(set.length);
        record.mapUint8Array(set.length).set(set);
    }
}

function track(units: ReturnType<typeof nals>) {
    const sps = units.filter(unit => (unit[0]! & 31) === 7);
    const pps = units.filter(unit => (unit[0]! & 31) === 8);
    const avcDecoderConfigRecord = configuration(sps, pps);
    return { ...dimensions(sps[0]!), timescale: 1000, avcDecoderConfigRecord };
}

function sample(units: ReturnType<typeof nals>) {
    const data = new DataStream();
    for (const unit of units) {
        data.writeUint32(unit.length);
        data.mapUint8Array(unit.length).set(unit);
    }
    return new Uint8Array(data.buffer);
}

// A standalone video element needs a seekable movie. Some mobile demuxers
// accept fragments through MediaSource but reject a one-fragment Blob.
export function snapshotMovie(frame: CameraFrame) {
    const units = nals(frame.data);
    if (!frame.key || !units.some(unit => (unit[0]! & 31) === 5)) throw new Error('截图缺少关键帧');
    const file = createFile();
    const id = file.addTrack({ ...track(units), type: 'avc1', brands: ['isom', 'avc1', 'mp42'],
        duration: 1000, media_duration: 1000 });
    // avc1 stores the parameter sets only in avcC. Exactly one chunk, one sync sample.
    const media = new BoxParser.box.mdat();
    media.data = sample(units.filter(unit => ![7, 8].includes(unit[0]! & 31)));
    const table = file.getTrackById(id).mdia.minf.stbl;
    file.moov.boxes = file.moov.boxes!.filter(box => box.type !== 'mvex');
    table.stts.sample_counts = [1];
    table.stts.sample_deltas = [1000];
    table.stsc.first_chunk = [1];
    table.stsc.samples_per_chunk = [1];
    table.stsc.sample_description_index = [1];
    table.stsz.sample_size = media.data.length;
    table.stsz.sample_sizes = [media.data.length];
    table.stco.chunk_offsets = [0];
    // Compute the offset with the complete table, then skip the mdat header.
    table.stco.chunk_offsets[0] = file.getBuffer().buffer.byteLength + 8;
    const stream = file.getBuffer();
    media.write(stream);
    return stream.buffer;
}

export class CameraMp4 {
    readonly type: string;
    readonly init: ArrayBuffer;
    #file = createFile();
    #description;
    #timestamp = 0;
    #track: number;

    constructor(first: CameraFrame) {
        if (!first.key) throw new Error();
        const parameterSets = nals(first.data);
        const sps = parameterSets.filter(unit => (unit[0]! & 31) === 7);
        // avc3 keeps later in-band SPS/PPS updates with the access units.
        this.#track = this.#file.addTrack({ ...track(parameterSets), type: 'avc3' });
        this.#description = this.#file.getTrackById(this.#track).mdia.minf.stbl.stsd.entries[0]!;
        this.type = 'video/mp4; codecs="avc3.' + Array.from(sps[0]!.subarray(1, 4),
            byte => byte.toString(16).padStart(2, '0')).join('') + '"';
        this.init = this.#file.getBuffer().buffer;
    }

    fragment(frame: CameraFrame, duration: number) {
        // Construct one fragment without keeping samples or growing MP4Box's file box list.
        const payload = sample(nals(frame.data));
        const moof = this.#file.createMoof([{
            number: 0, track_id: this.#track, timescale: 1000, description_index: 0, description: this.#description,
            size: payload.length, duration, offset: 0, dts: this.#timestamp, cts: this.#timestamp, is_sync: frame.key,
            is_leading: 0, depends_on: 0, is_depended_on: 0, has_redundancy: 0, degradation_priority: 0,
        }]);
        this.#timestamp += duration;
        moof.computeSize();
        moof.trafs[0]!.truns[0]!.data_offset = moof.size + 8;
        const mdat = new BoxParser.box.mdat();
        mdat.data = payload;
        const segment = new DataStream();
        moof.write(segment);
        mdat.write(segment);
        return segment.buffer;
    }
}
