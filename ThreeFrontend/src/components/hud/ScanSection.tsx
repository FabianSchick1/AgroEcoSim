import { h, Fragment } from "preact";
import { Signal, signal } from "@preact/signals";
import appstate from "../../appstate";
import { ObstacleCategory } from "../../helpers/EnvironmentLayer";
import { MAX_AREA_SIDE, ReconstructionReport, Scan, ScanSettings, isReconstructionFile, isWorking } from "../../helpers/Scans";

/**
 * Scans: point clouds, with or without photos, that the server turns into buildings, trees and ground.
 *
 * What comes out are ordinary layers of those three categories. Which source each category uses, the scan or
 * the city's data, is chosen in its own section.
 */

const dragging = signal(false);

const percent = (share: number | null | undefined) => typeof share === 'number' ? `${(100 * share).toFixed(0)} %` : undefined;

function size(bytes: number) {
    return bytes >= 1e9 ? `${(bytes / 1e9).toFixed(1)} GB` : bytes >= 1e6 ? `${(bytes / 1e6).toFixed(0)} MB` : `${Math.max(1, Math.round(bytes / 1e3))} kB`;
}

const duration = (seconds: number) => seconds < 90 ? `${seconds.toFixed(0)} s` : `${(seconds / 60).toFixed(0)} min`;

async function take(files: File[]) {
    const [finished, raw] = [files.filter(isReconstructionFile), files.filter(f => !isReconstructionFile(f))];
    for (const file of finished) await appstate.uploadReconstruction(file);
    await appstate.scans.add(raw);
}

function Files(props: { label: string; hint: string; onFiles: (files: File[]) => void }) {
    return <label class="envFile" title={props.hint}>{props.label}
        <input type="file" multiple onChange={e => {
            const files = Array.from(e.currentTarget.files ?? []);
            e.currentTarget.value = '';
            props.onFiles(files);
        }} />
    </label>;
}

/** What the user typed for a scan, until it is started. Empty fields show what is used without them. */
type Form = { crs: Signal<string | undefined>; easting: Signal<string | undefined>; northing: Signal<string | undefined>; side: Signal<string>; city: Signal<boolean> };

const forms = new Map<string, Form>();
function formOf(scan: Scan): Form {
    let form = forms.get(scan.id);
    if (!form) {
        const extent = scan.settings?.extent;
        form = {
            crs: signal<string | undefined>(undefined), easting: signal<string | undefined>(undefined), northing: signal<string | undefined>(undefined),
            side: signal(String(extent ? Math.round(extent[2] - extent[0]) : 500)), city: signal(true),
        };
        forms.set(scan.id, form);
    }
    return form;
}

/** The values a scan is started with if nothing is typed: those of the last time, or the place of the facade. */
function defaults(scan: Scan) {
    const place = scan.settings ? scan.settings.focus ?? undefined : appstate.facadePlace();
    return { crs: scan.settings?.crs ?? '', easting: place ? place[0].toFixed(1) : '', northing: place ? place[1].toFixed(1) : '' };
}

function ScanSettingsForm(props: { scan: Scan }) {
    const { scan } = props;
    const form = formOf(scan);
    //Read for the subscription: aligning the facade moves the suggested place, and the city model may come later.
    const aligned = appstate.facadeAlignment.value !== undefined, layers = appstate.layers.value;
    const preset = defaults(scan);
    const city = layers.filter(l => l.category === ObstacleCategory.Building && !l.isMissing && !l.isScan);
    const crs = (form.crs.value ?? preset.crs).trim();
    const easting = parseFloat(form.easting.value ?? preset.easting), northing = parseFloat(form.northing.value ?? preset.northing);
    const centred = Number.isFinite(easting) && Number.isFinite(northing);
    const side = parseFloat(form.side.value);
    const sensible = !centred || (side >= 10 && side <= MAX_AREA_SIDE);
    const settings: ScanSettings = {
        crs: crs || undefined,
        focus: centred ? [easting, northing] : undefined,
        extent: centred ? [easting - side / 2, northing - side / 2, easting + side / 2, northing + side / 2] : undefined,
        city: form.city.value ? city.map(l => l.hash) : [],
    };
    const place = (label: string, value: Signal<string | undefined>, fallback: string, name: string, hint: string) => <div class="envField">
        <input type="number" step={1} name={name} placeholder="middle" title={hint} value={value.value ?? fallback} onChange={e => value.value = e.currentTarget.value} />
        <label for={name} title={hint}>{label}</label>
    </div>;
    const where = 'The middle of the area, in the scan\'s coordinate system. Around it the scan is used in most detail. Left empty, the whole scan is used, or the middle of it when it is larger than the largest area.';
    return <>
        <div class="envGrid">
            {place('easting', form.easting, preset.easting, 'scan-easting', where)}
            {place('northing', form.northing, preset.northing, 'scan-northing', where)}
            <div class="envField">
                <input type="number" min={10} max={MAX_AREA_SIDE} step={10} name="scan-side" disabled={!centred} value={form.side.value}
                    title={`Side of the square area, at most ${MAX_AREA_SIDE} m.`} onChange={e => form.side.value = e.currentTarget.value} />
                <label for="scan-side">side (m)</label>
            </div>
            <div class="envField">
                <input type="text" name="scan-crs" placeholder="from file" value={form.crs.value ?? preset.crs}
                    title="Coordinate system as an EPSG code, for example EPSG:31256. Only needed when the files do not name it."
                    onChange={e => form.crs.value = e.currentTarget.value} />
                <label for="scan-crs">system</label>
            </div>
        </div>
        {aligned && !scan.settings && form.easting.value === undefined ? <div class="envFacts">Centred on the facade.</div> : <></>}
        {!sensible ? <div class="envWarning">The side has to be between 10 and {MAX_AREA_SIDE} m.</div> : <></>}
        {city.length > 0
            ? <label title="Places a scan that has no map coordinates, checks one that has, and gives walls and roofs the scan did not see the city model's shape.">
                <input type="checkbox" name="scan-city" checked={form.city.value} onChange={e => form.city.value = e.currentTarget.checked} />use the loaded city model</label>
            : <div class="envFacts">No city model is loaded. A scan without map coordinates needs one to be placed.</div>}
        <div><button disabled={!sensible || appstate.scans.upload.value !== undefined} onClick={() => appstate.scans.start(scan, settings)}>{scan.result ? 'Reconstruct again' : 'Reconstruct'}</button></div>
    </>;
}

function Found(props: { report: ReconstructionReport; seconds: number }) {
    const { report: r, seconds } = props;
    const triangles = r.buildingTriangles + r.treeTriangles + r.terrainTriangles;
    const guessed = [['walls', percent(r.guessedWalls)], ['roofs', percent(r.guessedRoofs)], ['ground', percent(r.guessedGround)]].filter(([, share]) => share).map(([what, share]) => `${what} ${share}`);
    const points = (n: number) => n >= 1e6 ? `${(n / 1e6).toFixed(1)} million` : n.toLocaleString();
    const details = [
        `${points(r.pointsRead)} points read, ${points(r.pointsUsed)} used.`,
        r.cellFactor > 1.01 ? `They were thinned ${r.cellFactor.toFixed(1)} times more than planned, because there were too many. A smaller area shows more detail.` : '',
        `${r.reliefs.toLocaleString()} parts that stand out from walls.`,
        r.photos > 0 ? `Colours from ${r.photos} photos.` : r.coloured ? 'Colours from the point cloud.' : 'The scan has no colours.',
        typeof r.leftOut === 'number' ? `${percent(r.leftOut)} of what stands above the ground was left out: cars, people, poles.` : '',
        `Took ${duration(seconds)}.`,
    ].filter(x => x.length > 0).join('\n');
    return <>
        <div class="envFacts" title={details}>{r.buildings.toLocaleString()} buildings · {r.trees.toLocaleString()} trees · {triangles.toLocaleString()} triangles</div>
        {guessed.length > 0 ? <div class="envFacts" title="Shares of the surface the scan does not show. They were closed simply, or with the city model's shape.">guessed: {guessed.join(', ')}</div> : <></>}
        <div class="envFacts">{r.placed === 'fitted' ? 'Placed on the city model' : 'Placed by its coordinates'}{typeof r.offCityModel === 'number' ? ` · ${(100 * r.offCityModel).toFixed(0)} cm from the city model` : ''}</div>
        {r.remark ? <div class="envWarning">{r.remark}</div> : <></>}
    </>;
}

function ScanCard(props: { scan: Scan }) {
    const { scan } = props;
    const working = isWorking(scan);
    const upload = appstate.scans.upload.value;
    const loaded = appstate.layers.value.filter(l => l.hash === scan.result && !l.isMissing);
    const busy = appstate.environmentBusy.value;
    return <div class="runCard envLayer" data-scan={scan.state}>
        <div class="envRow">
            <b class="envGrow" title={scan.files.map(f => `${f.name} (${size(f.size)})`).join('\n')}>{scan.name}</b>
            <span class="envObjectFacts">{scan.files.length} file{scan.files.length === 1 ? '' : 's'} · {size(scan.files.reduce((n, f) => n + f.size, 0))}</span>
            <button title="Delete the scan's files from the server. A finished reconstruction stays." disabled={working || upload?.scan === scan.id}
                onClick={() => { if (confirm(`Delete the files of "${scan.name}" from the server? This cannot be undone.`)) appstate.scans.remove(scan); }}>x</button>
        </div>
        {working
            ? <div class="envRow"><progress class="envGrow" max={1} value={scan.share} /><span class="envObjectFacts">{scan.stage ?? ''}</span>
                <button onClick={() => appstate.scans.cancel(scan)}>Cancel</button></div>
            : <></>}
        {scan.state === 'failed' ? <div class="envWarning">{scan.message}</div> : <></>}
        {scan.state === 'cancelled' ? <div class="envFacts">Cancelled.</div> : <></>}
        {scan.report ? <Found report={scan.report} seconds={scan.seconds} /> : <></>}
        {scan.result
            ? <div>{loaded.length > 0
                ? <><button onClick={() => appstate.frameLayer(loaded[0])}>Frame</button>
                    <button title="Take the buildings, trees and ground of this scan out of the scene." onClick={() => appstate.removeLayers(loaded)}>Take out</button></>
                : <button disabled={busy} onClick={() => appstate.openReconstruction(scan.result!, scan.name)}>Use in scene</button>}</div>
            : <></>}
        {working ? <></> : <details open={scan.state === 'open' || scan.state === 'failed'}>
            <summary class="envFacts">settings</summary>
            <Files label="add files" hint="More clouds of the same scan, its photos with cameras.txt and images.txt, a frame file or a .prj." onFiles={files => appstate.scans.add(files, scan)} />
            <ScanSettingsForm scan={scan} />
        </details>}
    </div>;
}

export function ScanSection() {
    const { list, status, upload } = appstate.scans;
    const sending = upload.value;
    const shown = appstate.layers.value.some(l => l.isScan);
    const hint = "A point cloud of the surroundings: LAS, LAZ, PLY, or text with x, y and z. The server turns it into buildings, trees and ground. "
        + "Clouds without colour can take it from photos (JPEG, PNG); drop those together with the cameras.txt and images.txt that COLMAP exports. "
        + "A frame file (.json) or .prj says where the scan belongs. All files of one drop are one scan. A finished reconstruction (.agrecon) is loaded as it is.";
    return <>
        <div class={`dropdown-area${dragging.value ? ' active' : ''}`} title={hint}
            onDragOver={e => e.preventDefault()}
            onDragEnter={() => dragging.value = true}
            onDragLeave={() => dragging.value = false}
            onDrop={e => {
                e.preventDefault();
                dragging.value = false;
                void take(Array.from(e.dataTransfer?.files ?? []));
            }}>
            DROP POINT CLOUD (LAZ, LAS, PLY, XYZ)
        </div>
        <Files label="choose files" hint={hint} onFiles={files => void take(files)} />
        {sending ? <div class="envRow"><progress class="envGrow" max={1} value={sending.share} /><span class="envObjectFacts">{sending.name}</span>
            <button onClick={() => appstate.scans.cancelUpload()}>Cancel</button></div> : <></>}
        {status.value ? <div class="envWarning">{status.value}</div> : <></>}
        {shown ? <label title="Colours the walls, roofs, crowns and ground that the scan did not see and whose shape is a guess.">
            <input type="checkbox" name="scan-guessed" checked={appstate.showGuessed.value} onChange={e => appstate.setShowGuessed(e.currentTarget.checked)} />mark guessed parts</label> : <></>}
        {list.value.map(scan => <ScanCard key={scan.id} scan={scan} />)}
    </>;
}
