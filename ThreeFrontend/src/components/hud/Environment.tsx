import { h, Fragment, ComponentChildren } from "preact";
import { Signal, signal } from "@preact/signals";
import appstate from "../../appstate";
import { Obstacles } from "./Obstacles";
import { EnvironmentLayer, EnvironmentObject, GeoReference, ObstacleCategory, categoryLabels } from "../../helpers/EnvironmentLayer";

/**
 * Everything in the scene that is not a plant or its soil: the imported surroundings, the facade
 * and the obstacles placed by hand. One section per category.
 *
 * Replaces the flat Obstacles tab. An imported dataset is a LAYER - shown or hidden and simulated
 * or not as a whole - made of OBJECTS that have the same two switches each. The categories without
 * an importer are listed too: they are where the next datasets will go, and a tab that hid them
 * would have to be relearned every time one arrives.
 */

/** More rows than this are not rendered; the filter narrows them. A city tile has eighty
 *  buildings, a city has a hundred thousand. */
const MAX_ROWS = 150;

/** The filter text of each layer's object list, by layer uid. */
const filters = new Map<number, Signal<string>>();
function filterOf(layer: EnvironmentLayer) {
    let result = filters.get(layer.uid);
    if (!result) { result = signal(""); filters.set(layer.uid, result); }
    return result;
}

const sections = new Map<string, Signal<boolean>>();
function sectionOf(key: string, open: boolean) {
    let result = sections.get(key);
    if (!result) { result = signal(open); sections.set(key, result); }
    return result;
}

function Section(props: { id: string; title: ComponentChildren; summary?: ComponentChildren; switches?: ComponentChildren; open?: boolean; children: ComponentChildren }) {
    const open = sectionOf(props.id, props.open ?? false);
    return <details class="envSection" open={open.value} onToggle={e => open.value = e.currentTarget.open}>
        <summary><b>{props.title}</b>{props.summary ? <span class="envSummary"> · {props.summary}</span> : <></>}
            {props.switches ? <span class="envSectionSwitches" onClick={e => e.stopPropagation()}>{props.switches}</span> : <></>}</summary>
        {open.value ? props.children : <></>}
    </details>;
}

const drops: Partial<Record<ObstacleCategory, { kind: string; label: string; hint: string }>> = {
    [ObstacleCategory.Building]: { kind: "buildings", label: "DROP BUILDINGS (CityGML)",
        hint: "A CityGML file (LOD1 or LOD2) of the surrounding buildings. It is uploaded to the simulation server, which keeps it for the session's runs; nothing is stored in the project. Several tiles can be dropped at once." },
    [ObstacleCategory.Tree]: { kind: "trees", label: "DROP TREES (GeoJSON)",
        hint: "A tree catalogue as GeoJSON points (Vienna's Baumkataster). Cut to the loaded buildings plus 50 m and set on the terrain, or on the nearest building plinth where there is none." },
    [ObstacleCategory.Terrain]: { kind: "terrain", label: "DROP TERRAIN (DXF TIN)",
        hint: "A triangulated terrain model as DXF 3DFACEs, in the buildings' coordinate system and height system. Cut to the loaded buildings plus 50 m, in 100 m cells." },
    [ObstacleCategory.Road]: { kind: "roads", label: "DROP FMZK (Shapefile ZIP)",
        hint: "The Flächen-Mehrzweckkarte of Stadt Wien as the ZIP it is downloaded in. One drop gives both the roads and the open-space surfaces, cut to the loaded buildings plus 50 m and laid 10 cm above the terrain." },
    [ObstacleCategory.Surface]: { kind: "surfaces", label: "DROP FMZK (Shapefile ZIP)",
        hint: "The Flächen-Mehrzweckkarte of Stadt Wien as the ZIP it is downloaded in. One drop gives both the roads and the open-space surfaces, cut to the loaded buildings plus 50 m and laid 10 cm above the terrain." },
};

const dragOver = new Map<ObstacleCategory, Signal<boolean>>();
function dragOf(category: ObstacleCategory) {
    let result = dragOver.get(category);
    if (!result) { result = signal(false); dragOver.set(category, result); }
    return result;
}

function Drop(props: { category: ObstacleCategory }) {
    const drop = drops[props.category];
    const active = dragOf(props.category);
    if (!drop) return <></>;
    return <div class={`dropdown-area${active.value ? ' active' : ''}`} title={drop.hint}
        onDragOver={e => e.preventDefault()}
        onDragEnter={() => active.value = true}
        onDragLeave={() => active.value = false}
        onDrop={async e => {
            e.preventDefault();
            active.value = false;
            const files = e.dataTransfer?.files;
            if (files) for (const file of Array.from(files)) await appstate.uploadEnvironment(file, drop.kind);
        }}>
        {drop.label}
    </div>;
}

function CategorySwitches(props: { category: ObstacleCategory }) {
    const switches = appstate.categorySwitches[props.category];
    return <>
        <label title="Draw every layer of this kind."><input type="checkbox" checked={switches.visible.value}
            onChange={e => appstate.setCategoryVisible(props.category, e.currentTarget.checked)} />show</label>
        <label title="Take every layer of this kind into the simulation: it shades the plants and stops them growing through it."><input type="checkbox" checked={switches.simulate.value}
            onChange={e => switches.simulate.value = e.currentTarget.checked} />sim</label>
    </>;
}

function CategorySection(props: { category: ObstacleCategory; open?: boolean }) {
    const { category } = props;
    const layers = appstate.layers.value.filter(layer => layer.category === category);
    const objects = layers.reduce((n, layer) => n + layer.objects.length, 0);
    return <Section id={`category-${category}`} open={props.open} title={categoryLabels[category]}
        summary={layers.length > 0 ? `${objects.toLocaleString()} objects` : 'none'}
        switches={<CategorySwitches category={category} />}>
        <Drop category={category} />
        {layers.map(layer => <LayerCard key={layer.uid} layer={layer} />)}
    </Section>;
}

function ReportLine(props: { layer: EnvironmentLayer }) {
    const report = props.layer.report.value;
    if (!report) return <></>;
    if (props.layer.category === ObstacleCategory.Tree)
        return <div class="envFacts" title="Where each tree's base height came from: the terrain where it covers the tree, otherwise the nearest building plinth.">
            on terrain {report.onTerrain} · on building plinths {report.onBuildings}{report.onNothing > 0 ? ` · on nothing ${report.onNothing}` : ''}{report.unknownSize > 0 ? ` · ${report.unknownSize} of unknown size` : ''}
        </div>;
    if (props.layer.category === ObstacleCategory.Road || props.layer.category === ObstacleCategory.Surface)
        return <div class="envFacts" title="Polygons laid on the terrain, and polygons outside it that take the median height of the nearest building plinths.">
            polygons on terrain {report.onTerrain} · at plinth height {report.onBuildings}{report.onNothing > 0 ? ` · at 0 ${report.onNothing}` : ''} · {report.triangles.toLocaleString()} triangles
        </div>;
    if (props.layer.category === ObstacleCategory.Terrain && report.median !== null)
        return <>
            <div class="envFacts" title={`Building plinths minus terrain, per building, over ${report.checkedBuildings} buildings it covers. Signed median ${report.signedMedian?.toFixed(2)} m.`}>
                plinths vs terrain: median {report.median.toFixed(2)} m, p90 {report.p90?.toFixed(2)} m ({report.checkedBuildings} buildings)
            </div>
            {report.median > 2 ? <div class="envWarning">The terrain does not meet the buildings. Different height system?</div> : <></>}
        </>;
    return <></>;
}

function objectFacts(layer: EnvironmentLayer, info: EnvironmentObject['info']) {
    switch (layer.category) {
        case ObstacleCategory.Terrain: return `relief ${info.height.toFixed(1)} m`;
        case ObstacleCategory.Tree: return `${info.height.toFixed(1)} m · ${info.roofType}`;
        case ObstacleCategory.Road:
        case ObstacleCategory.Surface: return `${info.parts} polygon${info.parts === 1 ? '' : 's'}`;
        default: return `${info.height.toFixed(1)} m`;
    }
}

function ObjectRow(props: { layer: EnvironmentLayer; item: EnvironmentObject }) {
    const { layer, item } = props;
    const info = item.info;
    const selected = layer.selected.value === item.index;
    const hovered = layer.hovered.value === item.index;
    return <li class={`envObject${selected ? ' selected' : ''}${hovered ? ' hovered' : ''}`}
        onMouseEnter={() => layer.setHovered(item.index)}
        onMouseLeave={() => layer.setHovered(-1)}
        onClick={() => layer.setSelected(selected ? -1 : item.index)}>
        <span class="envObjectName" title={info.name !== info.id ? `${info.name} (${info.id})` : info.id}>{info.id}</span>
        <span class="envObjectFacts" title={info.roofType}>{objectFacts(layer, info)}</span>
        <span class="envSwitches" onClick={e => e.stopPropagation()}>
            <label title="Draw this object."><input type="checkbox" checked={item.visible.value}
                onChange={e => { item.visible.value = e.currentTarget.checked; layer.touch(); }} />show</label>
            <label title="Part of the simulated scene: shades the plants and stops them growing through it."><input type="checkbox" checked={item.simulate.value}
                onChange={e => { item.simulate.value = e.currentTarget.checked; layer.touch(); }} />sim</label>
            {layer.category === ObstacleCategory.Building
                ? <label title="The building that carries the green facade. It stays visible but leaves the simulation, because the facade's own model stands in for it."><input type="checkbox" checked={item.facade.value}
                    onChange={e => layer.setFacade(item, e.currentTarget.checked)} />facade</label>
                : <></>}
        </span>
    </li>;
}

function SelectedObject(props: { layer: EnvironmentLayer }) {
    const { layer } = props;
    const item = layer.objects[layer.selected.value];
    if (!item) return <></>;
    const info = item.info;
    const [wall, roof, ground, other] = info.indexCounts;
    return <div class="envSelected">
        <div title={`${(wall / 3).toLocaleString()} wall, ${(roof / 3).toLocaleString()} roof, ${((ground + other) / 3).toLocaleString()} other triangles · ${info.parts} part${info.parts === 1 ? '' : 's'}`}>
            <b>{info.id}</b> · {info.height.toFixed(1)} m{info.roofType ? ` · ${info.roofType.toLowerCase()}` : ''} · ground {info.groundHeight.toFixed(2)} m
        </div>
        <div>
            <button onClick={() => appstate.frameObject(layer, item)}>Frame</button>
            <button title="Puts the scene origin - where the field and a loaded facade model stand - at the middle of this building's footprint, on its ground."
                onClick={() => appstate.setOriginToObject(layer, item)}>Origin here</button>
            <button onClick={() => layer.setSelected(-1)}>x</button>
        </div>
    </div>;
}

function LayerCard(props: { layer: EnvironmentLayer }) {
    const { layer } = props;
    //Read for the subscription: any switch of any object bumps it.
    const revision = layer.revision.value;
    const filter = filterOf(layer);
    const listOpen = sectionOf(`objects-${layer.uid}`, false);
    const needle = filter.value.trim().toLowerCase();
    const matches = needle.length === 0
        ? layer.objects
        : layer.objects.filter(o => o.info.id.toLowerCase().includes(needle) || o.info.name.toLowerCase().includes(needle)
            || o.info.roofType.toLowerCase().includes(needle));
    const shown = matches.length > MAX_ROWS ? matches.slice(0, MAX_ROWS) : matches;
    const simulated = layer.objects.reduce((n, o) => n + (o.simulate.peek() ? 1 : 0), 0);
    const hidden = layer.objects.reduce((n, o) => n + (o.visible.peek() ? 0 : 1), 0);
    const facades = layer.objects.filter(o => o.facade.peek()).map(o => o.info.id);
    const setAll = (apply: (o: EnvironmentObject) => void) => { matches.forEach(apply); layer.touch(); };

    if (layer.isMissing)
        return <div class="runCard envLayer" data-revision={revision}>
            <div><b>{layer.name}</b> <button onClick={() => appstate.removeLayer(layer)}>x</button></div>
            <div class="envWarning">Missing on the server. Drop the file again.</div>
        </div>;

    return <div class="runCard envLayer" data-revision={revision}>
        <div class="envRow">
            <b class="envGrow" title={`${layer.hash}\n${layer.triangleCount().toLocaleString()} triangles · ${layer.crs ? shortCrs(layer.crs) : 'no coordinate system'}`}>{layer.name}</b>
            <label title="Draw this layer."><input type="checkbox" checked={layer.visible.value}
                onChange={e => { layer.visible.value = e.currentTarget.checked; layer.touch(); }} />show</label>
            <label title="Part of the simulated scene. Off: the layer is drawn and nothing else."><input type="checkbox" checked={layer.simulate.value}
                onChange={e => { layer.simulate.value = e.currentTarget.checked; layer.touch(); }} />sim</label>
            <button onClick={() => appstate.frameLayer(layer)}>Frame</button>
            <button title="Remove this layer from the scene." onClick={() => appstate.removeLayer(layer)}>x</button>
        </div>
        <div class="envFacts">
            {layer.objects.length} objects · {!appstate.categorySwitches[layer.category].simulate.value ? 'not simulated (category off)' : layer.simulate.value ? `${simulated} simulated` : 'not simulated'}{hidden > 0 ? ` · ${hidden} hidden` : ''}{facades.length > 0 ? ` · facade ${facades.join(', ')}` : ''}
        </div>
        <ReportLine layer={layer} />
        <SelectedObject layer={layer} />
        <details open={listOpen.value} onToggle={e => listOpen.value = e.currentTarget.open}>
            <summary class="envFacts">objects</summary>
            {listOpen.value ? <>
                <div class="envRow">
                    <input class="envGrow" type="text" placeholder="filter" value={filter.value}
                        onInput={e => filter.value = e.currentTarget.value} />
                    <button title="Show every listed object." onClick={() => setAll(o => o.visible.value = true)}>show all</button>
                    <button title="Hide every listed object." onClick={() => setAll(o => o.visible.value = false)}>hide all</button>
                </div>
                <ul class="scrollable-listing envObjects">
                    {shown.map(item => <ObjectRow key={item.info.id} layer={layer} item={item} />)}
                </ul>
                {matches.length > shown.length
                    ? <div class="envFacts">{matches.length - shown.length} more - narrow the filter.</div>
                    : <></>}
            </> : <></>}
        </details>
    </div>;
}

/** "EPSG:31256" out of whichever of the half dozen spellings the file used. */
function shortCrs(crs: string) {
    const match = /EPSG[^0-9,]*(?:[0-9.]+[:/])?([0-9]+)(?:,|$)/i.exec(crs);
    return match ? `EPSG:${match[1]}` : crs;
}

function GeoReferencePanel() {
    const origin = appstate.geoReference.value;
    //Subscribes to the layers, which is where the position on the globe comes from.
    const layers = appstate.layers.value;
    if (!origin || layers.length === 0) return <div class="envFacts">Set by the first building layer.</div>;
    const position = appstate.originLatLon();

    const field = (label: string, key: keyof Omit<GeoReference, 'crs'>, hint: string) =>
        <div class="envField">
            <input type="number" step={0.01} name={`geo-${key}`} title={hint} value={origin[key] ?? 0}
                onChange={e => {
                    const v = parseFloat(e.currentTarget.value);
                    if (!Number.isFinite(v)) { e.currentTarget.value = String(origin[key] ?? 0); return; }
                    appstate.setGeoReference({ ...origin, [key]: v });
                }} />
            <label for={`geo-${key}`} title={hint}>{label}</label>
        </div>;

    const rotation = ((origin.rotation ?? 0) % 360 + 360) % 360;
    const sited = position
        && Math.abs(appstate.latitude.value - position.latitude) < 1e-5
        && Math.abs(appstate.longitude.value - position.longitude) < 1e-5
        && Math.abs(appstate.azimuth.value - rotation) < 1e-3;

    return <>
        <div class="envFacts">{origin.crs ? shortCrs(origin.crs) : 'no coordinate system'}{position ? ` · ${position.latitude.toFixed(5)}° N, ${position.longitude.toFixed(5)}° E` : ''}</div>
        <div class="envGrid">
            {field('easting', 'originE', 'Easting of the scene origin (0, 0, 0) in the coordinate system of the buildings.')}
            {field('northing', 'originN', 'Northing of the scene origin in the coordinate system of the buildings.')}
            {field('height', 'originH', 'Height, in the buildings\' height system, that becomes the scene\'s ground level (Y = 0).')}
            {field('rotation °', 'rotation', 'Grid bearing, clockwise from north, of the scene\'s -Z axis. 0 keeps the scene true to the grid; the facade alignment sets it.')}
            <div class="envField">
                <input type="number" step={0.01} name="geo-datum" value={appstate.verticalDatumOffset.value}
                    title="Added to the origin height to get metres above sea level for the site. Vienna's city model measures from Wiener Null, 156.68 m above the Adriatic."
                    onChange={e => {
                        const v = parseFloat(e.currentTarget.value);
                        if (Number.isFinite(v)) appstate.verticalDatumOffset.value = v;
                    }} />
                <label for="geo-datum">datum (m a.s.l.)</label>
            </div>
        </div>
        {position
            ? <div>
                <button title="Sets latitude, longitude and altitude from the origin, and the compass from the rotation."
                    disabled={!!sited} onClick={() => appstate.adoptSiteFromGeoReference()}>{sited ? 'Site follows' : 'Use as site location'}</button>
                <button onClick={() => appstate.frameField()}>Frame field</button>
            </div>
            : <div class="envWarning">Unknown coordinate system: set the site on the Terrain tab.</div>}
    </>;
}

function referenceField(label: string, key: 'latitude' | 'longitude' | 'facing', hint: string, step: number) {
    const reference = appstate.facadeReference.value;
    return <div class="envField">
        <input type="number" step={step} name={`facade-${key}`} title={hint} value={reference[key] ?? ''}
            onChange={e => {
                const text = e.currentTarget.value.trim();
                const v = parseFloat(text);
                appstate.facadeReference.value = { ...appstate.facadeReference.peek(), [key]: text.length > 0 && Number.isFinite(v) ? v : undefined };
            }} />
        <label for={`facade-${key}`} title={hint}>{label}</label>
    </div>;
}

function AlignmentReport() {
    const result = appstate.facadeAlignment.value;
    if (!result) return <></>;
    const details = [
        `Wall facing ${result.wallFacing.toFixed(1)}°, ${result.wallLength.toFixed(1)} m long; model ${result.facadeWidth.toFixed(1)} m.`,
        `Wall before the model ${result.gapStart.toFixed(2)} m, after it ${result.gapEnd.toFixed(2)} m.`,
        `Ground ${result.groundHeight.toFixed(2)} m becomes Y = 0 (assumes the model's Y = 0 is street level).`,
        result.hintDistance !== undefined ? `Reference ${Math.abs(result.hintDistance).toFixed(2)} m ${result.hintDistance < 0 ? 'inside' : 'in front of'} the wall, at x = ${result.hintAlong?.toFixed(2)} m.` : 'No reference position: centred on the longest matching wall.',
        result.facingError !== undefined ? `Reference facing is off by ${result.facingError.toFixed(1)}°.` : '',
    ].filter(x => x.length > 0).join('\n');
    return <div class="envFacts" title={details}>
        Aligned to <b>{result.buildingId}</b> · wall {result.wallFacing.toFixed(1)}° · rotation {(result.geoReference.rotation ?? 0).toFixed(2)}° · fit {(result.planeDeviation * 100).toFixed(0)} cm
    </div>;
}

function FacadeSection() {
    const facade = appstate.obstacles.value.filter(o => o.category === ObstacleCategory.Facade);
    const layers = appstate.layers.value.filter(layer => !layer.isMissing);
    const busy = appstate.facadeAlignBusy.value;
    const status = appstate.facadeAlignStatus.value;
    const rotation = appstate.geoReference.value?.rotation ?? 0;
    const aligned = appstate.facadeAlignment.value !== undefined || rotation !== 0;
    if (facade.length === 0)
        return <div class="envFacts">No facade model. Load one on the Terrain tab.</div>;
    return <>
        {facade.map(o => <div key={o.uid} class="envRow">
            <label title="Draw the facade model's obstacles: trays, panels, everything that is not soil."><input type="checkbox" checked={o.visible.value}
                onChange={e => { o.visible.value = e.currentTarget.checked; appstate.needsRender.value = true; }} />show</label>
            <span class="envGrow" title={`${(o.groups?.length ?? 0).toLocaleString()} named objects · ${(o.faces.length / 3).toLocaleString()} triangles`}>{appstate.fieldModelPath.value || 'facade model'}</span>
        </div>)}
        {layers.length > 0 && !aligned ? <div class="envWarning">Not aligned to the buildings yet.</div> : <></>}
        <div class="envRow">
            <label class="envFile" title="The site reference JSON exported with the facade model (georeference.latitude, longitude, azimuthDegrees).">
                load reference .json
                <input type="file" accept=".json,application/json" onChange={e => {
                    const file = e.currentTarget.files?.[0];
                    if (file) appstate.loadSiteReference(file);
                    e.currentTarget.value = '';
                }} />
            </label>
        </div>
        <div class="envGrid">
            {referenceField('lat °', 'latitude', 'A point on or near the facade, WGS84 latitude.', 0.000001)}
            {referenceField('lon °', 'longitude', 'A point on or near the facade, WGS84 longitude.', 0.000001)}
            {referenceField('faces °', 'facing', 'Rough compass direction the facade looks to. Only tells walls apart; the wall\'s own direction is applied.', 1)}
        </div>
        <div>
            <button disabled={busy || layers.length === 0}
                title="Turns and moves the buildings so that the facade building's wall lies on the model's wall. The model, the field and the plants keep their own axes."
                onClick={() => appstate.alignFacade()}>Align to buildings</button>
            <button onClick={() => appstate.frameField()}>Frame</button>
        </div>
        {status ? <div class="envFacts">{status}</div> : <></>}
        <AlignmentReport />
    </>;
}

export function Environment() {
    const facadeLoaded = appstate.obstacles.value.some(o => o.category === ObstacleCategory.Facade);
    const simple = appstate.obstacles.value.filter(o => o.category === ObstacleCategory.Generic).length;
    const origin = appstate.geoReference.value;
    const status = appstate.environmentStatus.value;

    return <div class="environment">
        <div>
            <input type="checkbox" name="envShowAll" checked={appstate.showObstacles}
                onChange={e => appstate.showObstacles.value = e.currentTarget.checked} />
            <label for="envShowAll" title="The master switch: hides every layer and obstacle below at once.">Show environment</label>
        </div>
        {status ? <div class="envFacts">{appstate.environmentBusy.value ? '... ' : ''}{status}</div> : <></>}

        <CategorySection category={ObstacleCategory.Building} open />
        <CategorySection category={ObstacleCategory.Tree} />
        <CategorySection category={ObstacleCategory.Terrain} />
        <CategorySection category={ObstacleCategory.Road} />
        <CategorySection category={ObstacleCategory.Surface} />

        <Section id="facade" open title={categoryLabels[ObstacleCategory.Facade]} summary={facadeLoaded ? (appstate.facadeAlignment.value ? `aligned to ${appstate.facadeAlignment.value.buildingId}` : 'loaded') : 'none'}>
            <FacadeSection />
        </Section>

        <Section id="georeference" title="Georeference" summary={origin ? `rotation ${(origin.rotation ?? 0).toFixed(1)}°` : 'none'}>
            <GeoReferencePanel />
        </Section>

        <Section id="simple" title={categoryLabels[ObstacleCategory.Generic]} summary={`${simple}`}>
            <Obstacles />
        </Section>

    </div>;
}
