import { signal } from "@preact/signals";

/** What a reconstruction found, and how much of it is guessed. Mirrors `ReconstructionReport` on the server. */
export type ReconstructionReport = {
    files: string[];
    crs?: string | null;
    /** Min easting, northing, max easting, northing. */
    extent: number[];
    focus: number[];
    pointsRead: number;
    pointsUsed: number;
    /** The points were thinned this much more than planned, because there were too many. */
    cellFactor: number;
    coloured: boolean;
    photos: number;
    buildings: number;
    buildingTriangles: number;
    guessedWalls?: number | null;
    guessedRoofs?: number | null;
    reliefs: number;
    trees: number;
    treeTriangles: number;
    terrainTriangles: number;
    guessedGround?: number | null;
    leftOut?: number | null;
    /** "coordinates", or "fitted" to the city model. */
    placed: string;
    usedCityModel: boolean;
    offCityModel?: number | null;
    remark?: string | null;
};

/** What a reconstruction is started with. Mirrors `ScanStartRequest`. */
export type ScanSettings = { extent?: number[] | null; focus?: number[] | null; crs?: string | null; city?: string[] | null };

export type ScanState = 'open' | 'waiting' | 'running' | 'done' | 'failed' | 'cancelled';

/** The files of one scan on the server, and its reconstruction. Mirrors `ScanRecord`. */
export type Scan = {
    id: string;
    name: string;
    created: string;
    files: { name: string; size: number }[];
    state: ScanState;
    stage?: string | null;
    /** Finished share of the reconstruction, 0 to 1. */
    share: number;
    message?: string | null;
    seconds: number;
    settings?: ScanSettings | null;
    /** Hash of the last finished reconstruction. */
    result?: string | null;
    report?: ReconstructionReport | null;
};

export const isWorking = (scan: Scan) => scan.state === 'waiting' || scan.state === 'running';

/** A finished reconstruction, saved from the server or written by the command line. */
export const isReconstructionFile = (file: { name: string }) => /\.agrecon$/i.test(file.name);

/** The largest side of the area that is reconstructed at once, metres. Mirrors `ScanArea.MaxSide`. */
export const MAX_AREA_SIDE = 600;

/** The first cloud's name without its ending. */
export function scanName(files: readonly { name: string }[]) {
    const cloud = files.find(f => !/\.(json|prj|jpe?g|png)$/i.test(f.name) && !/(cameras|images)\.txt$/i.test(f.name)) ?? files[0];
    return cloud?.name.replace(/\.[^.]+$/, '') ?? 'Scan';
}

type Answer = { status: number; text: string };

/** Sends a file from disk. `fetch` cannot tell how far it is, and a scan takes minutes. */
function send(url: string, file: File, stop: AbortSignal, onShare: (share: number) => void): Promise<Answer> {
    return new Promise((resolve, reject) => {
        const request = new XMLHttpRequest();
        request.open('PUT', url);
        request.setRequestHeader('Content-Type', 'application/octet-stream');
        request.upload.onprogress = e => { if (e.lengthComputable && e.total > 0) onShare(e.loaded / e.total); };
        request.onload = () => resolve({ status: request.status, text: request.responseText });
        request.onerror = () => reject(new Error('The server does not answer.'));
        request.onabort = () => reject(new DOMException('Cancelled', 'AbortError'));
        stop.addEventListener('abort', () => request.abort());
        request.send(file);
    });
}

/**
 * The scans on the server: uploading them, reconstructing them, and following that.
 *
 * A reconstruction runs on the server and takes minutes. It belongs to the scan and not to this page, so a
 * page that was reloaded finds it again; whoever sees it finish gets the result.
 */
export class Scans {
    readonly list = signal<Scan[]>([]);
    readonly status = signal("");
    /** The file that is being sent. */
    readonly upload = signal<{ scan: string; name: string; share: number } | undefined>(undefined);

    private readonly url: string;
    private readonly finished: (scan: Scan) => void;
    private timer: ReturnType<typeof setTimeout> | undefined;
    private stopUpload: AbortController | undefined;

    constructor(url: string, finished: (scan: Scan) => void) {
        this.url = url;
        this.finished = finished;
    }

    /** Asks for the scans, and keeps asking while one is being worked on. */
    refresh = async () => {
        clearTimeout(this.timer);
        const before = this.list.peek();
        let wait = 1000;
        try {
            const res = await fetch(this.url);
            const list = res?.ok ? await res.json() : undefined;
            if (Array.isArray(list)) {
                this.list.value = list;
                for (const scan of list as Scan[])
                    if (scan.state === 'done' && scan.result && before.some(old => old.id === scan.id && isWorking(old))) this.finished(scan);
            }
        } catch (err) {
            console.warn('Could not list the scans:', err);
            wait = 5000;
        }
        clearTimeout(this.timer);
        if (this.list.peek().some(isWorking)) this.timer = setTimeout(this.refresh, wait);
    }

    /** Uploads files, as a scan of their own or in addition to those of a scan that is there. */
    add = async (files: File[], to?: Scan) => {
        if (files.length === 0 || this.upload.peek()) return;
        const stop = this.stopUpload = new AbortController();
        this.status.value = '';
        this.upload.value = { scan: to?.id ?? '', name: files[0].name, share: 0 };
        let id = to?.id, sent = 0;
        try {
            if (!id) {
                const created = await this.ask('', { method: 'post' }, `?name=${encodeURIComponent(scanName(files))}`);
                if (!created) return;
                id = (created as Scan).id;
            }
            for (const file of files) {
                const show = (share: number) => this.upload.value = { scan: id!, name: file.name, share };
                show(0);
                const answer = await send(`${this.url}/${id}/files?name=${encodeURIComponent(file.name)}`, file, stop.signal, show);
                if (answer.status >= 300) {
                    this.status.value = answer.text.trim() || `The server refused ${file.name} (HTTP ${answer.status}).`;
                    break;
                }
                ++sent;
            }
        } catch (err: any) {
            if (err?.name !== 'AbortError') {
                console.warn('Scan upload failed:', err);
                this.status.value = 'The upload failed. Is the simulation server running?';
            }
        } finally {
            //a scan without files is of no use to anyone
            if (id && !to && sent === 0) await this.ask(`/${id}`, { method: 'delete' }, '', true);
            this.upload.value = undefined;
            await this.refresh();
        }
    }

    cancelUpload = () => this.stopUpload?.abort();

    start = async (scan: Scan, settings: ScanSettings) => {
        this.status.value = '';
        const started = await this.ask(`/${scan.id}/start`, { method: 'post', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(settings) });
        //A small scan can be done before the next question; noted as waiting, it is seen to finish.
        if (started) this.list.value = this.list.peek().map(s => s.id === scan.id ? { ...s, state: 'waiting' } : s);
        await this.refresh();
    }

    cancel = async (scan: Scan) => {
        await this.ask(`/${scan.id}/cancel`, { method: 'post' });
        await this.refresh();
    }

    /** Deletes the files of a scan. Its finished reconstruction is a file of its own and stays. */
    remove = async (scan: Scan) => {
        this.status.value = '';
        await this.ask(`/${scan.id}`, { method: 'delete' });
        await this.refresh();
    }

    private ask = async (path: string, init: RequestInit, query = '', quiet = false): Promise<unknown> => {
        let problem: string;
        try {
            const res = await fetch(`${this.url}${path}${query}`, init);
            const text = await res.text();
            if (res.ok) {
                try { return JSON.parse(text); }
                catch { return {}; }
            }
            problem = text.trim() || (res.status === 404
                ? 'The running simulation server cannot reconstruct scans: it is an older build. Rebuild and restart it.'
                : `The server refused the request (HTTP ${res.status}).`);
        } catch (err) {
            console.warn('A scan request failed:', err);
            problem = 'The server does not answer.';
        }
        if (!quiet) this.status.value = problem;
        return undefined;
    }
}
